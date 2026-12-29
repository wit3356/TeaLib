// MissileCostRoundingEntry - mod entry point for 0MissileCostRounding.dll.
//
// One entry point per DLL, own Harmony ID, all-or-nothing: if any target or reflected member is missing, or any
// patch fails, every patch of THIS ID is removed again and an error is logged.
//
// Patches (all postfixes; they act only where a SummedMissileCost marker sits on the component or hull prefab):
//   1. PointCalculateScopedCostItems.ValidateModularMissileCosts()   remember the unrounded cost of each saved missile design
//   2. BaseCellLauncherComponent.GetPointCost(int, HullComponentCostCalculator)   VLS: sum missiles, round once
//   3. BaseCellLauncherComponent.GetPointCostBreakdown(int, HullComponentCostBreakdownCalculator)  same for the cost rows
//   4. BulkMagazineComponent.GetPointCost(int, HullComponentCostCalculator)       magazine: sum missiles, round once
//   5. BulkMagazineComponent.GetPointCostBreakdown(int, HullComponentCostBreakdownCalculator)
//
// Point cost is computed locally by each game (fleet editor, fleet list, lobby). No network code.
// Every player in a lobby needs the same version of this DLL, or their fleets show different totals.

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Modding;
using Munitions;
using Munitions.ModularMissiles;
using Ships;
using UnityEngine;

namespace AndrakeMissileCost
{
    public class MissileCostRoundingEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.missilecostrounding";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(MissileCostRoundingEntry).Assembly.GetName();
            string tag = MissileCostMath.LogTag;

            string missing = MissileCostMath.Init();
            if (missing != null)
            {
                Debug.LogError($"{tag} {name.Name} {name.Version}: vanilla member {missing} not found. Nothing patched; missile costs stay vanilla.");
                return;
            }

            Type[] costArgs = { typeof(int), typeof(HullComponentCostCalculator) };
            Type[] breakdownArgs = { typeof(int), typeof(HullComponentCostBreakdownCalculator) };

            var targets = new List<(MethodBase target, string postfix)>
            {
                (AccessTools.Method(typeof(PointCalculateScopedCostItems), nameof(PointCalculateScopedCostItems.ValidateModularMissileCosts), Type.EmptyTypes),
                    nameof(ValidateModularMissileCostsPostfix)),
                (AccessTools.Method(typeof(BaseCellLauncherComponent), nameof(BaseCellLauncherComponent.GetPointCost), costArgs),
                    nameof(CellGetPointCostPostfix)),
                (AccessTools.Method(typeof(BaseCellLauncherComponent), nameof(BaseCellLauncherComponent.GetPointCostBreakdown), breakdownArgs),
                    nameof(CellBreakdownPostfix)),
                (AccessTools.Method(typeof(BulkMagazineComponent), nameof(BulkMagazineComponent.GetPointCost), costArgs),
                    nameof(BulkGetPointCostPostfix)),
                (AccessTools.Method(typeof(BulkMagazineComponent), nameof(BulkMagazineComponent.GetPointCostBreakdown), breakdownArgs),
                    nameof(BulkBreakdownPostfix)),
            };

            foreach (var t in targets)
            {
                if (t.target == null)
                {
                    Debug.LogError($"{tag} {name.Name} {name.Version}: patch target for {t.postfix} not found. Nothing patched.");
                    return;
                }
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                foreach (var t in targets)
                    harmony.Patch(t.target, postfix: new HarmonyMethod(typeof(MissileCostRoundingEntry), t.postfix));
                Debug.Log($"{tag} Patches applied: {name.Name} {name.Version}.");
            }
            catch (Exception e)
            {
                Debug.LogError($"{tag} Harmony patching failed: {e}");
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError($"{tag} Unpatch after failure also failed: {e2}"); }
            }
        }

        // Parameter names match the originals; no __args (HarmonyX 2.5.5).

        // ---- 1. saved missile designs ----

        private static void ValidateModularMissileCostsPostfix(PointCalculateScopedCostItems __instance)
        {
            try { MissileCostMath.RememberExact(__instance); }
            catch (Exception e) { Debug.LogError($"{MissileCostMath.LogTag} ValidateModularMissileCosts postfix failed: {e}"); }
        }

        // ---- 2/3. VLS (cell launchers) ----

        private static void CellGetPointCostPostfix(BaseCellLauncherComponent __instance, HullComponentCostCalculator saveData, ref int __result)
        {
            try
            {
                if (__instance.NeedsExternalAmmoFeed) return;   // vanilla counts no missiles here; they sit in a magazine
                if (saveData == null)
                {
                    if (!MissileCostMath.AppliesLive(__instance)) return;
                    __result += MissileCostMath.Delta(MissileCostMath.LiveEntries(MissileCostMath.CellMagazines(__instance)));
                }
                else if (saveData.ComponentData is BaseCellLauncherComponent.CellLauncherData data)
                {
                    if (!MissileCostMath.AppliesSaved(__instance, saveData)) return;
                    __result += MissileCostMath.Delta(MissileCostMath.SavedEntries(saveData, data.MissileLoad));
                }
            }
            catch (Exception e) { Debug.LogError($"{MissileCostMath.LogTag} VLS cost postfix failed: {e}"); }
        }

        private static void CellBreakdownPostfix(BaseCellLauncherComponent __instance, HullComponentCostBreakdownCalculator breakdown)
        {
            try
            {
                if (__instance.NeedsExternalAmmoFeed || !MissileCostMath.AppliesLive(__instance)) return;
                MissileCostMath.ApplyBreakdownDelta(breakdown, MissileCostMath.CellMagazines(__instance));
            }
            catch (Exception e) { Debug.LogError($"{MissileCostMath.LogTag} VLS breakdown postfix failed: {e}"); }
        }

        // ---- 4/5. bulk magazines ----

        private static void BulkGetPointCostPostfix(BulkMagazineComponent __instance, HullComponentCostCalculator saveData, ref int __result)
        {
            try
            {
                if (saveData == null)
                {
                    if (!MissileCostMath.AppliesLive(__instance)) return;
                    __result += MissileCostMath.Delta(MissileCostMath.LiveEntries(MissileCostMath.BulkMagazines(__instance)));
                }
                else if (saveData.ComponentData is BulkMagazineComponent.BulkMagazineData data)
                {
                    if (!MissileCostMath.AppliesSaved(__instance, saveData)) return;
                    __result += MissileCostMath.Delta(MissileCostMath.SavedEntries(saveData, data.Load));
                }
            }
            catch (Exception e) { Debug.LogError($"{MissileCostMath.LogTag} magazine cost postfix failed: {e}"); }
        }

        private static void BulkBreakdownPostfix(BulkMagazineComponent __instance, HullComponentCostBreakdownCalculator breakdown)
        {
            try
            {
                if (!MissileCostMath.AppliesLive(__instance)) return;
                MissileCostMath.ApplyBreakdownDelta(breakdown, MissileCostMath.BulkMagazines(__instance));
            }
            catch (Exception e) { Debug.LogError($"{MissileCostMath.LogTag} magazine breakdown postfix failed: {e}"); }
        }
    }
}
