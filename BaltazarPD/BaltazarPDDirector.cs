// BaltazarPDDirector - server-only brain. Every 0.25 s it walks the active flights, and for each flight that has
// at least one BaltazarPDCraft it picks a target for every turret of every marked craft. Unmarked craft are
// never touched, not even in a mixed flight.
//
// Rules (Wit's decisions):
//   - Turrets only: every CraftGunTurretWeapon on a marked craft. Fixed guns and missiles are left to vanilla.
//   - Targets: enemy missiles and small craft only, never ships; track Visual or better.
//   - GUARD: missiles closing on the shooting craft first (head-on, accuracy); missiles already past it but still
//     heading for the ship only as a last resort; others never (BaltazarPDTargeting.ApplyGuardMissileRule).
//   - Turrets fire in every stance; the manual defensive trigger is ignored; MODE OFF = hold fire (turrets idle).
//   - Weapon group authorisation: a group switched off BY HAND (CraftWeaponGroup.ManuallyDeAuthed) stays off.
//     Vanilla's automatic switch-off on a ship attack (SpacecraftGroup.AutoAuthWeaponsForTarget) is ignored for
//     our turrets (Wit, 2026-12-14): they keep doing PD during strike runs. BaltazarPD never writes Authorized;
//     the BaltazarPDCanFirePatch lets a turret fire at the PD target we gave it. Empty turrets are left idle.
//   - No PD candidate: the turret takes the craft's own AttackTarget only if that is a missile or craft,
//     otherwise it sits idle (never a ship).
//   - Craft that are not flying, dead, or landing (LandingClearance set) and flights that are landing
//     (UnitLanding) have their turrets idle.
//   - GRD (close PD guard, BaltazarPDGuardStation): on a ship guard order with a marked lead, the flight holds a
//     station close to the ship and keeps up with it. Skiff flights do not auto-chase and get a PD facing
//     (BaltazarPDFacing); other craft chase like vanilla guard and fly back to their spot. The director only supplies
//     the threat (and notes guard chases); GuardShipTask / facing patches do the flying.
//   - TurretLock (Wit 2026-12-18): on a craft a player pilots (CraftPilot), the pilot's C mark comes first. Every
//     turret of that craft that can reach it (range, limits, ammo recommended vs its type; ships allowed) shoots it;
//     the others do normal PD below. MODE OFF, landing, manual switch-off and empty turrets still win.
//   - Line of fire (BaltazarPDLineOfFire, Wit 2026-12-25): a turret with a wingman, friendly ship or obstacle in the way
//     takes another threat with a clear shot; with none it keeps aiming and holds fire.
//   - Radar lock (BaltazarPDRadarLock, Wit 2026-12-14): without an attack target, each marked craft's lock-capable
//     radars lock its most urgent turret target they can see. With an attack target, vanilla's lock stays.
//
// Verified vanilla members used here (ClaudeCode\Nebulous):
//   SpacecraftGroupPooler (SingletonMonobehaviour<T>.Instance).AllActiveGroups -> IReadOnlyList<SpacecraftGroup>
//   SpacecraftGroup: Members, OwnedBy, Context, GuardingUnit (ICraftGuardTarget, null without a guard order),
//     UnitLanding, AttackTarget, Position, PlayerCanOrder(IPlayer)
//   Spacecraft: Weapons, IsFlying, IsDead, LandingClearance, AttackTarget, Position, Velocity
//   ICraftGuardTarget.Position
//   RuntimeCraftAmmoWeapon: SetTargetTrack(ITrack), ClearTargetTrack(), Empty (public)
//   RuntimeCraftAmmoWeapon.FixedUpdate only turns the turret and fires on the server (returns when !isServer).

using System;
using System.Collections.Generic;
using Game.Sensors;
using Mirror;
using Ships;
using SmallCraft;
using SmallCraft.Components;
using SmallCraft.Components.Runtime;
using UnityEngine;
using Utility;

namespace BaltazarPD
{
    internal class BaltazarPDDirector : MonoBehaviour
    {
        private const float TickInterval = 0.25f;
        private const float HandlerRefreshInterval = 1f;

        private static BaltazarPDDirector _instance;

        private float _tickTimer;
        private float _handlerTimer;
        private bool _loggedTickError;

        private readonly List<BaltazarPDCraft> _markers = new List<BaltazarPDCraft>();
        private readonly List<BaltazarPDCandidate> _candidates = new List<BaltazarPDCandidate>();
        private readonly List<BaltazarPDTurretWork> _work = new List<BaltazarPDTurretWork>();
        private readonly List<BaltazarPDTurretWork> _workPool = new List<BaltazarPDTurretWork>();
        private readonly Dictionary<ITrack, int> _counts = new Dictionary<ITrack, int>();

        internal static void Create()
        {
            if (_instance != null) return;
            GameObject go = new GameObject("BaltazarPDDirector");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<BaltazarPDDirector>();
        }

        private void FixedUpdate()
        {
            if (!NetworkServer.active)
            {
                _handlerTimer = 0f;
                return;
            }

            // NetworkServer.Shutdown() clears every handler, so (re)register ours while a server runs.
            _handlerTimer -= Time.fixedDeltaTime;
            if (_handlerTimer <= 0f)
            {
                _handlerTimer = HandlerRefreshInterval;
                BaltazarPDNet.RegisterServerHandler();
            }

            _tickTimer -= Time.fixedDeltaTime;
            if (_tickTimer > 0f) return;
            _tickTimer = TickInterval;

            SpacecraftGroupPooler pooler = SpacecraftGroupPooler.Instance;
            if (pooler == null) return;
            IReadOnlyList<SpacecraftGroup> groups = pooler.AllActiveGroups;
            if (groups == null) return;

            for (int i = 0; i < groups.Count; i++)
            {
                SpacecraftGroup group = groups[i];
                if (group == null) continue;
                try
                {
                    TickGroup(group);
                }
                catch (Exception e)
                {
                    if (!_loggedTickError)
                    {
                        _loggedTickError = true;
                        Debug.LogError("[BaltazarPD] Director tick failed (logged once): " + e);
                    }
                }
            }
        }

        // ----------------------------------------------------------------- one flight

        private void TickGroup(SpacecraftGroup group)
        {
            CollectMarkers(group, _markers);
            if (_markers.Count == 0) return;

            // Flight settings = the first marked member's copy; keep the other copies equal (covers merged flights).
            BaltazarPDSettings settings = _markers[0].Settings;
            for (int i = 1; i < _markers.Count; i++)
                _markers[i].ServerSetSettings(settings);

            bool flightActive = settings.TurretsOn && !group.UnitLanding;

            ReturnWork();
            if (flightActive)
            {
                BaltazarPDTargeting.CollectCandidates(group, settings, _candidates);

                // GRD: most urgent threat to the guarded ship, used to place the close PD station.
                BaltazarPDGuardStation.UpdateFlight(group, _candidates);

                ICraftGuardTarget guard = settings.Zone == BaltazarPDZone.Guard ? group.GuardingUnit : null;
                BaltazarPDZone zone = settings.Zone == BaltazarPDZone.Guard
                    ? (guard != null ? BaltazarPDZone.Guard : BaltazarPDZone.Self)
                    : settings.Zone;
                float radius = settings.RangeWorldUnits;

                // Which skiffs share the threats out between them this tick (closest skiff reacts, Wit 2026-12-25).
                BaltazarPDFacing.BeginFlight(_markers, settings, zone, guard != null ? guard.Position : group.Position);

                for (int m = 0; m < _markers.Count; m++)
                {
                    BaltazarPDCraft marker = _markers[m];
                    Spacecraft craft = marker.Craft;
                    bool craftActive = CraftCanDefend(craft);

                    Vector3 zoneCentre, protectPos, protectVel;
                    switch (zone)
                    {
                        case BaltazarPDZone.Guard:
                            zoneCentre = protectPos = guard.Position;
                            protectVel = Vector3.zero;
                            break;
                        case BaltazarPDZone.Area:
                            zoneCentre = protectPos = group.Position;
                            protectVel = Vector3.zero;
                            break;
                        default:
                            zoneCentre = protectPos = craft.Position;
                            protectVel = craft.Velocity;
                            break;
                    }

                    // Close PD guard: marked skiffs turn so more turrets reach the most urgent threat in reach, or
                    // point their best turret side away from the guarded ship when nothing is (BaltazarPDFacing).
                    BaltazarPDFacing.UpdateCraft(marker, settings, craftActive, _candidates, zone, zoneCentre, radius,
                        protectPos, protectVel);

                    IReadOnlyList<ICraftWeapon> weapons = craft.Weapons;
                    if (weapons == null) continue;

                    ITrack turretLock = BaltazarPDPilot.TurretLock(craft);
                    if (!BaltazarPDTargeting.TurretLockUsable(turretLock, craft.OwnedBy)) turretLock = null;

                    for (int w = 0; w < weapons.Count; w++)
                    {
                        RuntimeCraftAmmoWeapon weapon = weapons[w] as RuntimeCraftAmmoWeapon;
                        if (!BaltazarPDAccess.IsTurret(weapon, out CraftGunTurretWeapon turret)) continue;

                        if (!craftActive || !BaltazarPDAccess.TurretAllowed(craft, weapon) || weapon.Empty)
                        {
                            Apply(marker, weapon, null, false);
                            continue;
                        }

                        // Pilot's TurretLock first; this turret then takes no part in PD assignment this tick.
                        // With a wingman or a friendly ship in the way it does PD instead, and goes back to the mark after.
                        bool lockBlocked = false;
                        if (turretLock != null && BaltazarPDTargeting.CanTakeTurretLock(weapon, BaltazarPDAccess.TurretControl(turret),
                                craft.Position, turretLock))
                        {
                            lockBlocked = BaltazarPDLineOfFire.Blocked(weapon, BaltazarPDTargeting.LeadPoint(weapon,
                                turretLock.KnownPosition, turretLock.AbsoluteVelocity, turretLock.Age), true);
                            if (!lockBlocked)
                            {
                                Apply(marker, weapon, turretLock, false);
                                continue;
                            }
                        }

                        BaltazarPDTurretWork work = RentWork();
                        work.Marker = marker;
                        work.Weapon = weapon;
                        work.Previous = marker.Assignments.TryGetValue(weapon, out BaltazarPDCraft.TurretAssignment a) && !a.Fallback ? a.Track : null;
                        BaltazarPDTargeting.RankForTurret(work, BaltazarPDAccess.TurretControl(turret), craft.Position,
                            craft.Velocity, _candidates, zone, zoneCentre, radius, protectPos, protectVel);
                        if (lockBlocked && work.Options.Count == 0) work.Held = turretLock;
                        _work.Add(work);
                    }
                }

                ITrack shareTarget = settings.Coherence == BaltazarPDCoherence.Share && BaltazarPDAccess.IsAirTarget(group.AttackTarget)
                    && settings.Allows(group.AttackTarget.Trackable.ContactType)
                    ? group.AttackTarget
                    : null;
                BaltazarPDTargeting.Assign(_work, _candidates, settings.Coherence, shareTarget, _counts);

                for (int i = 0; i < _work.Count; i++)
                {
                    BaltazarPDTurretWork work = _work[i];
                    if (work.Result != null)
                        Apply(work.Marker, work.Weapon, work.Result, false);
                    else if (work.Held != null)
                        Apply(work.Marker, work.Weapon, work.Held, false);   // no clear shot: aim, hold fire (AimCheck)
                    else
                        ApplyIdleRule(work.Marker, work.Weapon);
                }

                // Radar lock: each craft's lock-capable radars lock its most urgent turret target they can see
                // (only without an attack target; vanilla keeps the attack-target lock).
                for (int m = 0; m < _markers.Count; m++)
                {
                    BaltazarPDCraft marker = _markers[m];
                    Spacecraft craft = marker.Craft;
                    if (craft == null) continue;
                    Vector3 protectPos, protectVel;
                    switch (zone)
                    {
                        case BaltazarPDZone.Guard: protectPos = guard.Position; protectVel = Vector3.zero; break;
                        case BaltazarPDZone.Area: protectPos = group.Position; protectVel = Vector3.zero; break;
                        default: protectPos = craft.Position; protectVel = craft.Velocity; break;
                    }
                    BaltazarPDRadarLock.UpdateCraft(marker, CraftCanDefend(craft), _candidates, zone, protectPos, protectVel);
                }
            }
            else
            {
                // MODE OFF (hold fire) or the flight is landing: every turret of every marked craft idles.
                for (int m = 0; m < _markers.Count; m++)
                {
                    IdleAllTurrets(_markers[m]);
                    BaltazarPDRadarLock.Release(_markers[m]);
                }
            }

            ReturnWork();
            _candidates.Clear();
        }

        private static void CollectMarkers(SpacecraftGroup group, List<BaltazarPDCraft> output)
        {
            output.Clear();
            IEnumerable<Spacecraft> members = group.Members;
            if (members == null) return;
            foreach (Spacecraft craft in members)
            {
                if (BaltazarPDCraft.TryGet(craft, out BaltazarPDCraft marker))
                    output.Add(marker);
            }
        }

        private static bool CraftCanDefend(Spacecraft craft)
        {
            return craft != null && craft.IsFlying && !craft.IsDead && craft.LandingClearance == null;
        }

        // ----------------------------------------------------------------- applying targets (server)

        private static void Apply(BaltazarPDCraft marker, RuntimeCraftAmmoWeapon weapon, ITrack target, bool fallback)
        {
            ITrack current = BaltazarPDAccess.WeaponTarget(weapon);
            if (target == null)
            {
                if (current != null) weapon.ClearTargetTrack();
            }
            else if (current != target)
            {
                weapon.SetTargetTrack(target);
            }
            marker.Assignments[weapon] = new BaltazarPDCraft.TurretAssignment { Track = target, Fallback = fallback };
            marker.ServerSetTurretTarget(weapon, target);
        }

        // No PD candidate: the craft's own attack target if it is a missile or craft, else idle (never a ship).
        private static void ApplyIdleRule(BaltazarPDCraft marker, RuntimeCraftAmmoWeapon weapon)
        {
            ITrack attack = marker.Craft != null ? marker.Craft.AttackTarget : null;
            if (BaltazarPDAccess.IsAirTarget(attack))
                Apply(marker, weapon, attack, true);
            else
                Apply(marker, weapon, null, false);
        }

        private static void IdleAllTurrets(BaltazarPDCraft marker)
        {
            marker.ClearFacing();
            IReadOnlyList<ICraftWeapon> weapons = marker.Craft != null ? marker.Craft.Weapons : null;
            if (weapons == null) return;
            for (int w = 0; w < weapons.Count; w++)
            {
                RuntimeCraftAmmoWeapon weapon = weapons[w] as RuntimeCraftAmmoWeapon;
                if (BaltazarPDAccess.IsTurret(weapon, out _))
                    Apply(marker, weapon, null, false);
            }
        }

        // Called from the Spacecraft.__DoRpcSetAttackTarget postfix on the server. Vanilla has just pointed every
        // weapon at the new attack target; put our turrets straight back so they do not snap over until next tick.
        internal static void ReapplyAfterAttackTargetChange(Spacecraft craft, BaltazarPDCraft marker)
        {
            IReadOnlyList<ICraftWeapon> weapons = craft.Weapons;
            if (weapons == null) return;

            SpacecraftGroup group = craft.Group;
            BaltazarPDSettings settings = marker.Settings;
            bool active = settings.TurretsOn
                && (group == null || !group.UnitLanding)
                && CraftCanDefend(craft);

            for (int w = 0; w < weapons.Count; w++)
            {
                RuntimeCraftAmmoWeapon weapon = weapons[w] as RuntimeCraftAmmoWeapon;
                if (!BaltazarPDAccess.IsTurret(weapon, out _)) continue;

                if (!active || !BaltazarPDAccess.TurretAllowed(craft, weapon) || weapon.Empty)
                {
                    Apply(marker, weapon, null, false);
                    continue;
                }

                if (marker.Assignments.TryGetValue(weapon, out BaltazarPDCraft.TurretAssignment a)
                    && !a.Fallback && a.Track != null && a.Track.IsValid && !a.Track.IsSuperseded)
                {
                    Apply(marker, weapon, a.Track, false);   // keep our PD pick
                }
                else
                {
                    ApplyIdleRule(marker, weapon);           // re-evaluate the fallback against the new attack target
                }
            }
        }

        // ----------------------------------------------------------------- settings (server)

        // The only place settings change on the server. Ownership is checked by the caller.
        internal static void ServerApplySettings(SpacecraftGroup group, BaltazarPDSettings settings)
        {
            if (group == null || !NetworkServer.active) return;
            IEnumerable<Spacecraft> members = group.Members;
            if (members == null) return;
            foreach (Spacecraft craft in members)
            {
                if (BaltazarPDCraft.TryGet(craft, out BaltazarPDCraft marker))
                    marker.ServerSetSettings(settings);
            }
            if (_instance != null) _instance._tickTimer = 0f; // react on the next physics step
        }

        // ----------------------------------------------------------------- work object pool

        private BaltazarPDTurretWork RentWork()
        {
            if (_workPool.Count == 0) return new BaltazarPDTurretWork();
            BaltazarPDTurretWork w = _workPool[_workPool.Count - 1];
            _workPool.RemoveAt(_workPool.Count - 1);
            return w;
        }

        private void ReturnWork()
        {
            for (int i = 0; i < _work.Count; i++)
            {
                BaltazarPDTurretWork w = _work[i];
                w.Marker = null;
                w.Weapon = null;
                w.Previous = null;
                w.Held = null;
                w.Result = null;
                w.Assigned = false;
                w.Options.Clear();
                _workPool.Add(w);
            }
            _work.Clear();
        }
    }
}
