// RepairZone.cs - shipyard-style repair, as an effect on an EffectArea. No AGMLIB dependency.
// References: Nebulous.dll, Mirror.dll, UnityEngine.CoreModule.dll
//
// Put it next to an EffectArea on the module (the area decides radius, targets and when it is on).
// Every target gets the same repair boost a campaign shipyard berth gives
// (mirrors Campaign.Stations.StationDockingPoint):
//   - BaseHull.SetDockedStationRepairStat(cap)          -> raises how far DC can repair a part
//   - "damagecontrol-repairspeed" modifier              -> faster DC (RateStacking: strongest only or vanilla)
//   - DCDispatcher.ForceUpdate()
// The ship's own DC teams do the repairing, so health changes go through vanilla code.
// Optionally refills DC locker restores, free or for supplies (server only; vanilla syncs the count).
// Runs on every peer; only the server charges supplies and refills restores.
// The repair cap is decided by the server only and sent to every client (RepairCapSync), because part HP
// on clients is clamped to / restored at the client's own cap. The speed bonus modifier is applied on every
// peer like vanilla's (clients only use it for their UI).

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Units;
using Mirror;
using Munitions;
using Ships;
using UnityEngine;
using Utility;

namespace AreaEffects
{
    public class RepairZone : AreaEffect, IModifierSource
    {
        [Header("Repair (same meaning as a campaign station berth)")]
        [Range(0f, 1f)]
        [Tooltip("How far above a part's lowest HP damage control may repair it, as a fraction of max HP (vanilla ships ~0.1, campaign stations 0.5). Only applied if higher than the ship's own value. 0 = leave it alone.")]
        public float ComponentMaxRepair = 0.5f;

        [Range(0f, 1f)]
        [Tooltip("Additional damage-control repair speed: 0.75 means +75%.")]
        public float ComponentRepairRateBonus = 0.75f;

        [Tooltip("How the repair speed bonus combines with other area effects. StrongestOnly: only the strongest applies. VanillaStacking: stacks like any vanilla modifier. Read once when the module spawns.")]
        public AreaStacking RateStacking = AreaStacking.StrongestOnly;

        [Header("Restores")]
        [Tooltip("Seconds per restore added to each ship in the zone, into the working DC locker missing the most (never above its original count). If all of a ship's restore lockers are destroyed, one is rebuilt instead. 0 = off.")]
        public float SecondsPerRestore = 30f;

        [Tooltip("Supply units taken per restore added. 0 = restores are free. If the shipyard can't pay, the restore waits until it can.")]
        public int SupplyPerRestore = 0;

        [Tooltip("Ammo that pays for restores. Both restore lists empty = restores pay with the repair supply ammo below.")]
        public List<Object> RestoreSupplyMunitions = new List<Object>();

        [Tooltip("Or type munition names / save keys that pay for restores.")]
        public List<string> RestoreSupplyAmmo = new List<string>();

        [Header("Supply cost (optional). Both lists empty = repair is free.")]
        [Tooltip("Drag munition assets here (e.g. a LightweightKineticShell) to use them as repair supply.")]
        public List<Object> SupplyMunitions = new List<Object>();

        [Tooltip("Or type munition names / save keys usable as repair supply.")]
        public List<string> SupplyAmmo = new List<string>();

        [Tooltip("Supply units withdrawn per HP restored.")]
        public float SupplyPerHP = 1f;

        [Header("Debug")]
        public bool VerboseLog = false;

        [Tooltip("Shown in stat tooltips as the source of the repair speed bonus. Localization token with English fallback.")]
        public string ZoneName = "$AREAEFFECTS_REPAIRZONE_NAME|Repair gantry|";

        string IModifierSource.SourceName => ZoneName;

        private const string RateStat = "damagecontrol-repairspeed";

        // How the cap works (HullPart.MaxRepairedHP, not docked):
        //   limit = Max(threshold + bound, _repairFloor + bound), bound = MaxHealth * ComponentMaxRepair
        //   _repairFloor = lowest HP since the last undock.
        // Heals are clamped to this limit on the server AND again on every client (CallRpcDoHeal), and a
        // restored part is set straight to it on every peer (CallRpcUnDestroy), so clients must have exactly
        // the server's cap: RepairCapSync sends it.
        // We deliberately do NOT call HullPart.ResetRepairFloorFromCurrent on release (vanilla does on
        // undock): for a zone that would let ships gain another (zone - own) cap per enter/leave cycle.

        private class Tracked
        {
            // Per-part HP at the last tick (-1 = destroyed), for supply charging.
            public readonly Dictionary<HullPart, float> PartHealth = new Dictionary<HullPart, float>();
            public float RestoreTimer;
            public bool Boosted;                 // repair cap and speed bonus are applied
            public bool WaitingForRestoreSupply; // this zone can't pay for this ship's next restore
        }

        // Server: false while the shipyard has no repair supply. Clients ignore supplies.
        private bool _repairOn = true;

        private AreaStacking _rateMode; // fixed at Awake so removal always matches how it was applied

        private readonly Dictionary<Ship, Tracked> _tracked = new Dictionary<Ship, Tracked>();
        private readonly Dictionary<string, float> _residuals = new Dictionary<string, float>();

        // Names and save keys from the supply lists, built in Start.
        private readonly HashSet<string> _supplyKeys = new HashSet<string>();   // pays for repair
        private readonly HashSet<string> _restoreKeys = new HashSet<string>();  // pays for restores (empty = use _supplyKeys)

        private Ship? OwnShip => Area != null ? Area.OwnShip : null;

        // Awake, not Start: the area may tick before this component's Start.
        private void Awake()
        {
            _rateMode = RateStacking;
            FillKeys(_supplyKeys, SupplyAmmo, SupplyMunitions);
            FillKeys(_restoreKeys, RestoreSupplyAmmo, RestoreSupplyMunitions);
            if (VerboseLog && Game.SkirmishGameManager.Instance != null)
            {
                Debug.Log($"[RepairZone] {name}: repair supply = [{string.Join(", ", _supplyKeys)}], " +
                          $"restore supply = [{string.Join(", ", RestoreKeys)}], supply per restore = {SupplyPerRestore}, " +
                          $"seconds per restore = {SecondsPerRestore}");
            }
        }

        private void Start()
        {
            // Fallback: the Harmony postfix normally registers this on connect, before any message arrives.
            if (NetworkClient.active)
            {
                RepairCapSync.RegisterClientHandler();
            }
        }

        private void Update()
        {
            if (RepairCapSync.PendingCount > 0)
            {
                RepairCapSync.ClientFlushPending();
            }
        }

        private static void FillKeys(HashSet<string> keys, List<string>? names, List<Object>? assets)
        {
            keys.Clear();
            if (names != null)
            {
                foreach (string s in names)
                {
                    if (!string.IsNullOrEmpty(s))
                    {
                        keys.Add(s);
                    }
                }
            }
            if (assets != null)
            {
                foreach (Object asset in assets)
                {
                    if (asset == null)
                    {
                        continue;
                    }
                    IMunition? munition = asset as IMunition;
                    if (munition == null && asset is GameObject go)
                    {
                        munition = go.GetComponent<IMunition>();
                    }
                    if (munition == null)
                    {
                        Debug.LogWarning($"[RepairZone] '{asset.name}' in a supply list is not a munition; ignored.");
                        continue;
                    }
                    if (!string.IsNullOrEmpty(munition.SaveKey))
                    {
                        keys.Add(munition.SaveKey);
                    }
                    if (!string.IsNullOrEmpty(munition.MunitionName))
                    {
                        keys.Add(munition.MunitionName);
                    }
                }
            }
        }

        // ---------- effect hooks ----------

        // Called first in every area tick. Repairs and restores are paid separately: without repair supply only the
        // boost stops, ships stay in the zone and still get restores (and the other way round).
        protected override bool EffectActive()
        {
            _repairOn = !NetworkServer.active || HasSupplies();
            return true;
        }

        protected override void OnTargetEnter(Ship ship)
        {
            Tracked tracked = new Tracked();
            _tracked[ship] = tracked;
            SetBoost(ship, tracked, _repairOn);
            SnapshotHealth(ship, tracked);
            Log(ship, "entered zone");
        }

        protected override void OnTargetTick(Ship ship, float elapsed)
        {
            if (!_tracked.TryGetValue(ship, out Tracked tracked))
            {
                OnTargetEnter(ship);
                return;
            }
            if (!NetworkServer.active)
            {
                return;
            }

            // Charge before the boost can change: this is for HP gained since the last tick.
            if (tracked.Boosted && IsRepairPayer(ship))
            {
                Charge(ship, tracked);
            }
            else
            {
                // Paused, or another zone charges for this ship: keep our baseline fresh in case we take over.
                SnapshotHealth(ship, tracked);
            }
            SetBoost(ship, tracked, _repairOn);

            if (SecondsPerRestore > 0f && IsRestorePayer(ship))
            {
                RefillRestores(ship, tracked, elapsed);
            }
        }

        protected override void OnTargetExit(Ship ship)
        {
            if (_tracked.TryGetValue(ship, out Tracked tracked))
            {
                SetBoost(ship, tracked, false);
                _tracked.Remove(ship);
            }
            StopPaying(_restorePayer, ship);
            if (ship != null)
            {
                Log(ship, "left zone");
            }
        }

        // Puts the repair cap and speed bonus on the ship or takes them off. The ship may be destroyed (Unity null).
        private void SetBoost(Ship ship, Tracked tracked, bool on)
        {
            if (on)
            {
                // Every tick: picks up an Inspector change and puts the cap back after vanilla
                // clears it on undock. Does nothing (and sends nothing) when the ship already has it.
                RepairCapSync.ServerClaim(ship, this, CapValue); // server only; clients get it by message
            }
            if (tracked.Boosted == on)
            {
                return;
            }
            tracked.Boosted = on;
            if (on)
            {
                if (ComponentRepairRateBonus > 0f)
                {
                    StrongestModifiers.Apply(ship, this, new StatModifier(RateStat, 0f, Mathf.Clamp01(ComponentRepairRateBonus)), _rateMode);
                }
            }
            else
            {
                StopPaying(_repairPayer, ship);
                // Server: drop our claim; the best other zone's cap (if any) takes over in the same call.
                RepairCapSync.ServerRelease(ship, this);
                StrongestModifiers.Unapply(ship, this, RateStat, _rateMode);
            }
            if (ship != null)
            {
                ForceDCUpdate(ship);
                Log(ship, on ? $"repair boost on (cap {CapValue:F2})" : "repair boost off");
            }
        }

        // ---------- repair cap ----------

        private float CapValue => Mathf.Clamp01(ComponentMaxRepair);

        // ShipController sets its DCDispatcher to null in its cleanup, so check before use.
        private static void ForceDCUpdate(Ship ship)
        {
            ShipController controller = ship.Controller;
            if (controller != null && controller.DCDispatcher != null)
            {
                controller.DCDispatcher.ForceUpdate();
            }
        }

        // ---------- one payer per ship ----------

        // With overlapping zones only one zone per target ship charges for repairs and only one refills restores,
        // so the ship isn't billed or refilled twice. They can be two different zones. A zone that costs supplies
        // takes over from a free one, so mixing a free and a paid zone can't make repair free by accident.
        // A zone that has run out of the supply in question lets another one take over.
        private static readonly Dictionary<Ship, RepairZone> _repairPayer = new Dictionary<Ship, RepairZone>();
        private static readonly Dictionary<Ship, RepairZone> _restorePayer = new Dictionary<Ship, RepairZone>();

        private bool IsRepairPayer(Ship ship)
        {
            if (OtherPayer(_repairPayer, ship, out RepairZone other, out Tracked theirs)
                && theirs.Boosted && (other.UsesSupplies || !UsesSupplies))
            {
                return false;
            }
            return StartPaying(_repairPayer, ship);
        }

        private bool IsRestorePayer(Ship ship)
        {
            if (OtherPayer(_restorePayer, ship, out RepairZone other, out Tracked theirs)
                && other.SecondsPerRestore > 0f && !theirs.WaitingForRestoreSupply
                && (other.RestoreCost > 0 || RestoreCost <= 0))
            {
                return false;
            }
            return StartPaying(_restorePayer, ship);
        }

        // True if a different zone that still covers the ship is the current payer.
        private bool OtherPayer(Dictionary<Ship, RepairZone> payers, Ship ship, out RepairZone other, out Tracked theirs)
        {
            theirs = null!;
            return payers.TryGetValue(ship, out other)
                && other != null && other != this
                && other.isActiveAndEnabled && other.IsApplied(ship)
                && other._tracked.TryGetValue(ship, out theirs);
        }

        private bool StartPaying(Dictionary<Ship, RepairZone> payers, Ship ship)
        {
            PurgeDeadPayers(payers);
            payers[ship] = this;
            return true;
        }

        private void StopPaying(Dictionary<Ship, RepairZone> payers, Ship ship)
        {
            if (payers.TryGetValue(ship, out RepairZone payer) && payer == this)
            {
                payers.Remove(ship);
            }
        }

        private static readonly List<Ship> _deadPayers = new List<Ship>();

        // Entries of destroyed ships or zones (e.g. from the last match) are dropped.
        private static void PurgeDeadPayers(Dictionary<Ship, RepairZone> payers)
        {
            _deadPayers.Clear();
            foreach (KeyValuePair<Ship, RepairZone> kv in payers)
            {
                if (kv.Key == null || kv.Value == null)
                {
                    _deadPayers.Add(kv.Key!);
                }
            }
            foreach (Ship ship in _deadPayers)
            {
                payers.Remove(ship);
            }
        }

        // ---------- restores (server only; vanilla syncs the count to clients) ----------

        private void RefillRestores(Ship ship, Tracked tracked, float elapsed)
        {
            tracked.RestoreTimer = Mathf.Min(tracked.RestoreTimer + elapsed, SecondsPerRestore);
            if (tracked.RestoreTimer < SecondsPerRestore)
            {
                return;
            }

            // Only lockers that can actually hold restores count. Lockers with no restore storage,
            // or with storage built to hold 0, are ignored for refilling and for rebuilding.
            DCLockerComponent? best = null;          // working locker missing the most restores
            DCLockerComponent? toRebuild = null;     // destroyed locker, used only if none work
            bool anyWorking = false;
            int bestMissing = 0;
            foreach (DCLockerComponent locker in ship.Hull.AllParts.Values.OfType<DCLockerComponent>())
            {
                if (locker.RestoreStorage == null || locker.RestoreCapacity <= 0)
                {
                    continue;
                }
                if (locker.IsDestroyed)
                {
                    // Prefer the destroyed locker with the most restores still stored in it.
                    if (toRebuild == null || locker.RestoresRemaining > toRebuild.RestoresRemaining)
                    {
                        toRebuild = locker;
                    }
                    continue;
                }
                anyWorking = true;
                int missing = locker.RestoreCapacity - locker.RestoresRemaining;
                if (missing > bestMissing)
                {
                    best = locker;
                    bestMissing = missing;
                }
            }
            // With at least one working restore locker, damage control can restore the others itself.
            if (anyWorking)
            {
                toRebuild = null;
            }
            if (best == null && toRebuild == null)
            {
                tracked.RestoreTimer = 0f; // lockers full: don't bank time; after a restore is used, wait a full interval
                tracked.WaitingForRestoreSupply = false;
                return;
            }

            // Pay first if restores cost supplies. Can't pay -> keep the timer full and retry next tick.
            HashSet<string> keys = RestoreKeys;
            int cost = RestoreCost;
            IMagazine? source = null;
            if (cost > 0)
            {
                source = GetSupplySource(keys, cost); // any supply type that can cover the full cost
                if (source == null)
                {
                    if (!tracked.WaitingForRestoreSupply)
                    {
                        tracked.WaitingForRestoreSupply = true;
                        Log(ship, $"restore waiting: shipyard has less than {cost} of [{string.Join(", ", keys)}] in its magazines");
                    }
                    return;
                }
            }

            string done;
            if (toRebuild != null)
            {
                // Every restore locker is destroyed, so damage control can't restore anything.
                // Rebuild one directly with the same call vanilla's restore job uses
                // (HullPart.UnDestroy -> RPC to all clients). It comes back at its repair limit.
                toRebuild.UnDestroy();
                ForceDCUpdate(ship); // let DC see the working locker again
                done = $"rebuilt destroyed {toRebuild.name}";
            }
            else
            {
                // RestoreStorage wraps a SingleItemContainer. DepositQuantity is public, stops at
                // capacity and fires OnDirty, which makes the host send the new count to clients.
                // No DCDispatcher.ForceUpdate(): vanilla doesn't force one when restore counts change.
                if (!(best!.RestoreStorage is Game.InventoryManagement.SingleItemContainer storage)
                    || storage.DepositQuantity(1) <= 0)
                {
                    return;
                }
                done = $"restore added to {best.name} ({best.RestoresRemaining}/{best.RestoreCapacity})";
            }
            if (source != null)
            {
                source.Withdraw((uint)cost);
            }
            tracked.RestoreTimer = 0f;
            tracked.WaitingForRestoreSupply = false;
            Log(ship, $"{done}, cost {cost} supply");
        }

        private static float PartHP(HullPart part) => part.IsDestroyed ? -1f : part.CurrentHealth;

        private static void SnapshotHealth(Ship ship, Tracked tracked)
        {
            tracked.PartHealth.Clear();
            foreach (HullPart part in ship.Hull.AllParts.Values)
            {
                tracked.PartHealth[part] = PartHP(part);
            }
        }

        // ---------- supplies ----------

        private bool UsesSupplies => _supplyKeys.Count > 0;

        // Ammo that pays for restores: its own list if set, otherwise the repair supplies.
        private HashSet<string> RestoreKeys => _restoreKeys.Count > 0 ? _restoreKeys : _supplyKeys;

        // Supply units per restore; 0 = free.
        private int RestoreCost => RestoreKeys.Count > 0 ? Mathf.Max(0, SupplyPerRestore) : 0;

        private static bool IsInKeys(HashSet<string> keys, IMunition ammo)
        {
            return ammo != null && (keys.Contains(ammo.MunitionName) || keys.Contains(ammo.SaveKey));
        }

        // First magazine pool of a supply type in the keys that holds at least minAmount.
        private IMagazine? GetSupplySource(HashSet<string> keys, int minAmount = 1)
        {
            Ship? own = OwnShip;
            AmmoFeeder? feed = own != null ? own.AmmoFeed : null;
            if (feed == null || keys.Count == 0)
            {
                return null;
            }
            foreach (IMunition ammo in feed.AllAmmoTypes)
            {
                if (!IsInKeys(keys, ammo))
                {
                    continue;
                }
                IMagazine source = feed.GetAmmoSource(ammo);
                if (source != null && ((IQuantityHolder)source).QuantityAvailable >= minAmount)
                {
                    return source;
                }
            }
            return null;
        }

        private bool HasSupplies()
        {
            return !UsesSupplies || GetSupplySource(_supplyKeys) != null;
        }

        // Charges for HP gained per part since the last tick. Per part (not a ship total) so damage
        // elsewhere doesn't cancel out repair; parts that were destroyed last tick are skipped, so HP
        // from a restore is free.
        private void Charge(Ship ship, Tracked tracked)
        {
            float gained = 0f;
            foreach (HullPart part in ship.Hull.AllParts.Values)
            {
                float now = PartHP(part);
                if (tracked.PartHealth.TryGetValue(part, out float before) && before >= 0f && now > before)
                {
                    gained += now - before;
                }
                tracked.PartHealth[part] = now;
            }
            if (gained <= 0f || !UsesSupplies || SupplyPerHP <= 0f)
            {
                return;
            }
            IMagazine? source = GetSupplySource(_supplyKeys);
            if (source == null)
            {
                return;
            }
            uint taken = Withdraw(source, gained * SupplyPerHP);
            Log(ship, $"restored {gained:F1} HP, withdrew {taken} supply");
        }

        // Whole units only; the fractional remainder carries over to the next tick.
        private uint Withdraw(IMagazine source, float amount)
        {
            string key = source.AmmoType.SaveKey;
            if (_residuals.TryGetValue(key, out float carried))
            {
                amount += carried;
            }
            uint whole = (uint)amount;
            _residuals[key] = amount - whole;
            // Never ask for more than is there; the shortfall is simply not charged.
            uint available = (uint)Mathf.Max(0, ((IQuantityHolder)source).QuantityAvailable);
            if (whole > available)
            {
                whole = available;
                _residuals[key] = 0f;
            }
            if (whole > 0)
            {
                source.Withdraw(whole);
            }
            return whole;
        }

        // ---------- debug ----------

        private void Log(Ship ship, string message)
        {
            if (VerboseLog)
            {
                Debug.Log($"[RepairZone] {ship.name}: {message} (server={NetworkServer.active})");
            }
        }
    }
}
