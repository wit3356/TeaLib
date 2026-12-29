// HullSectionPatches - stops the random roll for hulls that carry SelectableHullSections.
//
// Verified in the decompile:
//   Ships.RandomModularHull.OnShipSet(Ship ship, BaseHull.HullConfiguration config) - protected override.
//     config is RandomHullConfiguration -> builds those keys; otherwise -> BuildRandomLayout() (random).
//     Called from BaseHull.SetShip <- Ship.SetHull, on the server, every client and in the fleet editor.
//   FleetEditor.FleetCompositionSubmodeController.DuplicateShip(EditorShipController ship)
//     sets serializable.HullConfig = null, then FleetEditorController.CreateNewShip(...) -> re-roll.
//   FleetEditor.FleetEditorController.CreateNewShipFromBlueprint(Ship.ShipSummary template)
//     sets template.Ship.HullConfig = null, then CreateNewShip(...) -> re-roll.
//
// Duplicate / template: a prefix remembers the source layout ("pending"), the OnShipSet prefix uses it when the
// config arrives null, and a finalizer always clears it. All of this is editor-only (single thread, synchronous).
//
// Hulls WITHOUT SelectableHullSections are never touched: vanilla random behaviour stays as it is.

using System;
using FleetEditor;
using HarmonyLib;
using Ships;
using UnityEngine;

namespace AndrakeHullSections
{
    internal static class PendingHullConfig
    {
        private static RandomModularHull.RandomHullConfiguration _config;
        private static string _hullType;

        public static void Set(BaseHull.HullConfiguration config, string hullType)
        {
            _config = HullSectionConfig.Clone(config as RandomModularHull.RandomHullConfiguration);
            _hullType = hullType;
        }

        public static RandomModularHull.RandomHullConfiguration TakeFor(string hullType)
        {
            RandomModularHull.RandomHullConfiguration c = (_config != null && _hullType == hullType) ? _config : null;
            Clear();
            return c;
        }

        public static void Clear()
        {
            _config = null;
            _hullType = null;
        }
    }

    [HarmonyPatch(typeof(RandomModularHull), "OnShipSet")]
    internal static class Patch_RandomModularHull_OnShipSet
    {
        static void Prefix(RandomModularHull __instance, ref BaseHull.HullConfiguration config)
        {
            try
            {
                if (__instance == null) return;
                SelectableHullSections helper = __instance.GetComponent<SelectableHullSections>();
                if (helper == null) return; // vanilla hull: leave it alone

                HullSectionConfig.CheckKeysOnce(__instance);

                // Saved layout: a repaired copy is built (unknown keys, bad tower snap points and short dressing lists
                // are fixed the same way on every machine; the caller's object is never changed).
                RandomModularHull.RandomHullConfiguration repaired =
                    HullSectionConfig.Repair(__instance, helper, config as RandomModularHull.RandomHullConfiguration);
                if (repaired != null)
                {
                    config = repaired;
                    return;
                }

                // Duplicate / template in the fleet editor: the source ship's layout.
                repaired = HullSectionConfig.Repair(__instance, helper, PendingHullConfig.TakeFor(__instance.SaveKey));
                if (repaired != null)
                {
                    config = repaired;
                    return;
                }

                // New ship: fixed default layout (Repair drops the tower if its section has no snap point).
                RandomModularHull.RandomHullConfiguration def = HullSectionConfig.BuildDefault(__instance, helper);
                config = HullSectionConfig.Repair(__instance, helper, def) ?? def;
            }
            catch (Exception e)
            {
                // Falling through leaves the config as it came in (vanilla builds it, random roll if null) - never fatal.
                Debug.LogError("[AndrakeHullSections] Could not set the hull layout, vanilla handling used: " + e);
            }
        }
    }

    [HarmonyPatch(typeof(FleetCompositionSubmodeController), nameof(FleetCompositionSubmodeController.DuplicateShip))]
    internal static class Patch_DuplicateShip
    {
        static void Prefix(EditorShipController ship)
        {
            PendingHullConfig.Clear();
            try
            {
                BaseHull hull = ship != null && ship.Ship != null ? ship.Ship.Hull : null;
                if (hull == null || hull.GetComponent<SelectableHullSections>() == null) return;
                PendingHullConfig.Set(hull.GetSerializedConfiguration(), hull.SaveKey);
            }
            catch (Exception e)
            {
                Debug.LogError("[AndrakeHullSections] Duplicate: could not keep the hull layout: " + e);
            }
        }

        static Exception Finalizer(Exception __exception)
        {
            PendingHullConfig.Clear();
            return __exception;
        }
    }

    [HarmonyPatch(typeof(FleetEditorController), nameof(FleetEditorController.CreateNewShipFromBlueprint))]
    internal static class Patch_CreateNewShipFromBlueprint
    {
        static void Prefix(Ship.ShipSummary template)
        {
            PendingHullConfig.Clear();
            try
            {
                if (template == null || template.Ship == null) return;
                // Only kept if the hull built later has SelectableHullSections (checked in the OnShipSet prefix).
                PendingHullConfig.Set(template.Ship.HullConfig, template.Ship.HullType);
            }
            catch (Exception e)
            {
                Debug.LogError("[AndrakeHullSections] Template: could not keep the hull layout: " + e);
            }
        }

        static Exception Finalizer(Exception __exception)
        {
            PendingHullConfig.Clear();
            return __exception;
        }
    }
}
