// MSDMOverrideEntry - mod entry point for 0MSDMOverride.dll. Private testing range tool.
//
// Replaces the baked Model Space Damage Map textures (position + normal) of any hull, vanilla included,
// with files from the "MSDMOverride" folder next to this DLL:
//
//   MSDMOverride/<hull>/<segment>_PositionMap.msdm
//   MSDMOverride/<hull>/<segment>_NormalMap.msdm      (either file may be missing: that map stays vanilla)
//
//   <hull>    = hull prefab name ("Axford Heavy Cruiser") or the last part of its save key
//   <segment> = name of the hull segment object ("Segment 1", "Hull", ...)
//
// The files are made in Unity with Tools > Nebulous > MSDM Override. They are read again when they change on disk,
// so new maps only need a new testing range launch, not a game restart.
//
// Patch (prefix): BaseHull.MakeDynamicArmor(DynamicArmorManager). Just before vanilla builds the armor of a spawned
// ship, the map fields of THAT ship's segments are pointed at our textures. Prefabs and bundles are not touched.
//
// Active in the fleet editor's testing range only (SkirmishGameManager._fleetTestOptions is set only there).
// In every other game nothing is changed: the maps decide which armor is lost, so they are gameplay, not only looks.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Game;
using Game.Armor;
using HarmonyLib;
using Modding;
using Ships;
using UnityEngine;

namespace AndrakeMSDMOverride
{
    public class MSDMOverrideEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.msdmoverride";
        public const string LogTag = "[MSDMOverride]";

        private static bool _done;
        private static string _root;
        private static FieldInfo _positionField;
        private static FieldInfo _normalField;
        private static FieldInfo _testOptionsField;
        private static MethodInfo _getZones;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            Assembly self = typeof(MSDMOverrideEntry).Assembly;
            AssemblyName name = self.GetName();
            _root = Path.Combine(Path.GetDirectoryName(self.Location) ?? "", "MSDMOverride");

            MethodInfo target = AccessTools.Method(typeof(BaseHull), "MakeDynamicArmor", new[] { typeof(DynamicArmorManager) });
            _getZones = AccessTools.Method(typeof(BaseHull), "GetDynamicArmorZones", Type.EmptyTypes);
            _positionField = AccessTools.Field(typeof(HullSegmentBasic), "_modelSpacePositionMap");
            _normalField = AccessTools.Field(typeof(HullSegmentBasic), "_modelSpaceNormalMap");
            _testOptionsField = AccessTools.Field(typeof(SkirmishGameManager), "_fleetTestOptions");

            if (target == null || _getZones == null || _getZones.ReturnType != typeof(BaseHull.ArmorZone[])
                || _positionField == null || _positionField.FieldType != typeof(Texture2D)
                || _normalField == null || _normalField.FieldType != typeof(Texture2D)
                || _testOptionsField == null)
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: a vanilla member was not found. Nothing patched; armor maps stay vanilla.");
                return;
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(MSDMOverrideEntry), nameof(MakeDynamicArmorPrefix)));
                Debug.Log($"{LogTag} Patches applied: {name.Name} {name.Version}. Maps folder: {_root}" +
                          (Directory.Exists(_root) ? "" : " (does not exist yet)"));
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Harmony patching failed: {e}");
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError($"{LogTag} Unpatch after failure also failed: {e2}"); }
            }
        }

        private static void MakeDynamicArmorPrefix(BaseHull __instance)
        {
            try
            {
                if (!InTestingRange() || !Directory.Exists(_root)) return;

                string folder = FindHullFolder(__instance, out string hullName);
                if (folder == null) return;

                if (__instance.HullArmorType != BaseHull.ArmorSystem.ModelSpaceDamageMap)
                {
                    Debug.LogWarning($"{LogTag} '{hullName}' uses Legacy armor, which has no MSDM maps. Folder ignored.");
                    return;
                }

                var zones = (BaseHull.ArmorZone[])_getZones.Invoke(__instance, null);
                if (zones == null) return;

                int replaced = 0;
                var names = new List<string>();
                foreach (BaseHull.ArmorZone zone in zones)
                {
                    HullSegmentBasic segment = zone?.HullSeg;
                    if (segment == null) continue;
                    names.Add(segment.name);
                    if (Replace(segment, _positionField, folder, "_PositionMap")) replaced++;
                    if (Replace(segment, _normalField, folder, "_NormalMap")) replaced++;
                }

                string summary = $"{LogTag} '{hullName}': {replaced} map(s) replaced. Segments on this hull: {string.Join(", ", names)}";
                if (replaced > 0) Debug.Log(summary);
                else Debug.LogWarning(summary + $". No matching .msdm files in {folder}");
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Override failed, this ship keeps the maps it has: {e}");
            }
        }

        private static bool InTestingRange()
        {
            SkirmishGameManager game = SkirmishGameManager.Instance;
            return game != null && _testOptionsField.GetValue(game) != null;
        }

        private static string FindHullFolder(BaseHull hull, out string hullName)
        {
            hullName = hull.gameObject.name.Replace("(Clone)", "").Trim();
            string folder = Path.Combine(_root, hullName);
            if (Directory.Exists(folder)) return folder;

            if (!string.IsNullOrEmpty(hull.SaveKey))
            {
                string key = hull.SaveKey.Substring(hull.SaveKey.LastIndexOf('/') + 1);
                folder = Path.Combine(_root, key);
                if (Directory.Exists(folder)) { hullName = key; return folder; }
            }

            Debug.Log($"{LogTag} No folder for this hull (object name '{hullName}', save key '{hull.SaveKey}'), vanilla maps kept.");
            return null;
        }

        private static bool Replace(HullSegmentBasic segment, FieldInfo field, string folder, string suffix)
        {
            Texture2D map = MSDMFile.LoadCached(Path.Combine(folder, segment.name + suffix + MSDMFile.Extension));
            if (map == null) return false;
            field.SetValue(segment, map);
            return true;
        }
    }
}
