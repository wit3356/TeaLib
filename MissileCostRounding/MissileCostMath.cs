// MissileCostMath - "sum first, round once" missile point cost for VLS (cell launchers) and bulk magazines.
//
// Vanilla (verified in decompile):
//   ModularMissile.PointCost      = Max(CeilToInt(_pointCost + sum socket.Installed.PointCost), 1)   <- per missile rounding
//   MunitionsHelpers.GetPointCost = item.PointCost * CeilToInt(qty / item.PointDivision)             <- per stack
//   BaseCellLauncherComponent / BulkMagazineComponent.GetPointCost add that per magazine entry.
//
// Ours (on a component or hull whose prefab root carries the SummedMissileCost marker):
//   every MISSILE entry in one launcher / magazine component is summed as an exact float
//   (modular missile = _pointCost + sum of part costs, no 1 pt floor; other missiles = PointCost / PointDivision),
//   then rounded up once, min 1 when the component holds any missile.
//   Shells and other non-missile ammo keep vanilla cost.
//
// The patches add (ours - vanilla) to the vanilla result, so the hull/base part of the cost is never touched.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Bundles;
using HarmonyLib;
using Munitions;
using Munitions.ModularMissiles;
using Ships;
using Ships.SaveGame;
using UnityEngine;
using Utility;

namespace AndrakeMissileCost
{
    internal static class MissileCostMath
    {
        public const string LogTag = "[MissileCostRounding]";

        // Float sums like 1.5 + 1.5 can land on 3.0000002; without this they would round up to 4.
        private const float Epsilon = 0.0001f;

        private static AccessTools.FieldRef<LookaheadMunition, int> _missileBodyCost;
        private static AccessTools.FieldRef<HullComponentCostCalculator, IHullSocket> _calcSocket;
        private static AccessTools.FieldRef<BaseCellLauncherComponent, ICellMissileMagazine> _cellMissiles;
        private static AccessTools.FieldRef<BulkMagazineComponent, MagazineCollection> _bulkMags;
        private static AccessTools.FieldRef<PointCalculateScopedCostItems, List<(ModularMissile.MissileSummary, ModularMissile)>> _scopedSummaries;

        // Exact (unrounded) cost per saved missile design, filled when vanilla verifies the design's cost.
        private static readonly ConditionalWeakTable<ModularMissile.MissileSummary, StrongBox<float>> _summaryExact =
            new ConditionalWeakTable<ModularMissile.MissileSummary, StrongBox<float>>();

        /// <summary>Returns the name of the first missing vanilla member, or null when all were found.</summary>
        public static string Init()
        {
            if (AccessTools.Field(typeof(LookaheadMunition), "_pointCost") == null) return "LookaheadMunition._pointCost";
            if (AccessTools.Field(typeof(HullComponentCostCalculator), "_socket") == null) return "HullComponentCostCalculator._socket";
            if (AccessTools.Field(typeof(BaseCellLauncherComponent), "_missiles") == null) return "BaseCellLauncherComponent._missiles";
            if (AccessTools.Field(typeof(BulkMagazineComponent), "_magCollection") == null) return "BulkMagazineComponent._magCollection";
            if (AccessTools.Field(typeof(PointCalculateScopedCostItems), "_missileSummaries") == null) return "PointCalculateScopedCostItems._missileSummaries";

            _missileBodyCost = AccessTools.FieldRefAccess<LookaheadMunition, int>("_pointCost");
            _calcSocket = AccessTools.FieldRefAccess<HullComponentCostCalculator, IHullSocket>("_socket");
            _cellMissiles = AccessTools.FieldRefAccess<BaseCellLauncherComponent, ICellMissileMagazine>("_missiles");
            _bulkMags = AccessTools.FieldRefAccess<BulkMagazineComponent, MagazineCollection>("_magCollection");
            _scopedSummaries = AccessTools.FieldRefAccess<PointCalculateScopedCostItems, List<(ModularMissile.MissileSummary, ModularMissile)>>("_missileSummaries");
            return null;
        }

        // ---------------- opt-in gate ----------------
        // On by a SummedMissileCost marker on the component prefab root OR on the hull prefab root.

        private static bool HasMarker(Component c) => c != null && c.GetComponent<SummedMissileCost>() != null;

        // HullSocket.MyHull is filled in HullSocket.Awake, which never runs on the bundle prefab used by the saved-fleet
        // check (fleet list, lobby, skirmish). So when it is null, walk up the socket's parents to find the BaseHull.
        // Manual walk: GetComponent works on prefab assets regardless of active state.
        private static bool HullHasMarker(IHullSocket socket)
        {
            if (!(socket is HullSocket hs) || hs == null) return false;
            BaseHull hull = hs.MyHull;
            if (hull == null)
            {
                for (Transform t = hs.transform; t != null; t = t.parent)
                {
                    hull = t.GetComponent<BaseHull>();
                    if (hull != null) break;
                }
            }
            return HasMarker(hull);
        }

        // Live ship (fleet editor, in game): the fitted component and its socket.
        public static bool AppliesLive(HullComponent component) =>
            component != null && (HasMarker(component) || HullHasMarker(component.Socket));

        // Saved fleet check: 'component' is the bundle prefab (HullComponentCostCalculator calls the prefab's GetPointCost),
        // the hull comes from the calculator's socket.
        public static bool AppliesSaved(HullComponent component, HullComponentCostCalculator saveData) =>
            component != null && saveData != null && (HasMarker(component) || HullHasMarker(_calcSocket(saveData)));

        // ---------------- exact unit cost ----------------

        // Called after PointCalculateScopedCostItems.ValidateModularMissileCosts: every (summary, built missile) pair of
        // the fleet/ship being checked. Patched there and not on the tiny MissileSummary.VerifyPointCost, which the JIT may inline.
        public static void RememberExact(PointCalculateScopedCostItems scoped)
        {
            List<(ModularMissile.MissileSummary, ModularMissile)> list = _scopedSummaries(scoped);
            if (list == null) return;
            foreach ((ModularMissile.MissileSummary summary, ModularMissile instance) in list)
                RememberExact(summary, instance);
        }

        private static void RememberExact(ModularMissile.MissileSummary summary, ModularMissile instance)
        {
            if (summary == null || instance == null) return;
            _summaryExact.Remove(summary);
            _summaryExact.Add(summary, new StrongBox<float>(ExactModular(instance)));
        }

        private static float ExactModular(ModularMissile m)
        {
            float sum = _missileBodyCost(m);
            foreach (MissileSocket socket in m.Sockets)
            {
                if (socket != null && socket.Installed != null)
                    sum += socket.Installed.PointCost;
            }
            return Mathf.Max(sum, 0f);
        }

        /// <summary>Exact cost of one unit. False when the item is not a missile (keeps vanilla cost).</summary>
        private static bool TryExactMissileUnit(IPointCostItem item, out float unit)
        {
            unit = 0f;
            switch (item)
            {
                case null:
                    return false;
                case ModularMissile mm:
                    unit = ExactModular(mm);
                    return true;
                case ModularMissile.MissileSummary summary:
                    unit = _summaryExact.TryGetValue(summary, out StrongBox<float> box) ? box.Value : summary.PointCost;
                    return true;
                case IMunition munition when munition.Type == MunitionType.Missile:
                    unit = item.PointDivision > 0 ? (float)item.PointCost / item.PointDivision : item.PointCost;
                    return true;
                default:
                    return false;
            }
        }

        // ---------------- delta ----------------

        /// <summary>(summed and rounded once) minus (vanilla per entry) for the missile entries. 0 when no missiles.</summary>
        public static int Delta(List<(IPointCostItem item, int qty)> entries)
        {
            int vanilla = 0;
            float exact = 0f;
            bool any = false;
            foreach ((IPointCostItem item, int qty) in entries)
            {
                if (qty <= 0 || !TryExactMissileUnit(item, out float unit)) continue;
                any = true;
                vanilla += item.GetPointCost(qty);
                exact += unit * qty;
            }
            if (!any) return 0;
            int summed = Mathf.Max(Mathf.CeilToInt(exact - Epsilon), 1);
            return summed - vanilla;
        }

        // ---------------- entry lists ----------------

        public static List<(IPointCostItem, int)> LiveEntries(IEnumerable<IMagazine> mags)
        {
            var list = new List<(IPointCostItem, int)>();
            if (mags == null) return list;
            foreach (IMagazine mag in mags)
            {
                if (mag?.AmmoType != null)
                    list.Add((mag.AmmoType, mag.Quantity));
            }
            return list;
        }

        public static IEnumerable<IMagazine> CellMagazines(BaseCellLauncherComponent launcher) => _cellMissiles(launcher)?.MissileTypes;

        public static IEnumerable<IMagazine> BulkMagazines(BulkMagazineComponent magazine) => _bulkMags(magazine)?.Magazines;

        /// <summary>Same reading as vanilla's saved-fleet branch of GetPointCost (load list, minus expended from a save state).</summary>
        public static List<(IPointCostItem, int)> SavedEntries(HullComponentCostCalculator saveData, IEnumerable<Magazine.MagSaveData> defaultLoad)
        {
            var list = new List<(IPointCostItem, int)>();
            SavedComponentMagazineState state = saveData.SavedState?.Components?.Read<SavedComponentMagazineState>(saveData.SocketKey);
            IEnumerable<Magazine.MagSaveData> mags = (IEnumerable<Magazine.MagSaveData>)state?.Mags ?? defaultLoad;
            if (mags == null) return list;
            foreach (Magazine.MagSaveData mag in mags)
            {
                IPointCostItem item = saveData.GetScopedCostItem(mag.MunitionKey) ?? BundleManager.Instance.GetMunition(mag.MunitionKey);
                if (item == null) continue;
                long qty = mag.Quantity;
                if (state != null)
                {
                    string magKey = mag.MagazineKey;
                    Magazine.MagStateData st = state.States.Find(x => x.MagazineKey == magKey);
                    qty -= st.Expended;
                }
                list.Add((item, (int)Math.Max(0L, qty)));
            }
            return list;
        }

        /// <summary>Puts the delta on the Missiles or Defenses row, whichever holds more vanilla cost, so the rows still add up to the ship cost.</summary>
        public static void ApplyBreakdownDelta(HullComponentCostBreakdownCalculator breakdown, IEnumerable<IMagazine> mags)
        {
            if (breakdown == null) return;
            List<(IPointCostItem, int)> entries = LiveEntries(mags);
            int delta = Delta(entries);
            if (delta == 0) return;

            int offensive = 0, defensive = 0;
            foreach (IMagazine mag in mags)
            {
                if (mag?.AmmoType == null || mag.AmmoType.Type != MunitionType.Missile) continue;
                int cost = mag.AmmoType.GetPointCost(mag.Quantity);
                if (mag.AmmoType.Role.IsDefensive()) defensive += cost; else offensive += cost;
            }
            breakdown.AddCost(defensive > offensive ? ComponentCostClass.Defenses : ComponentCostClass.Missiles, delta);
        }
    }
}
