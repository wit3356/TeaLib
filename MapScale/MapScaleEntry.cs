// MapScaleEntry - mod entry point for 0MapScale.dll.
//
// Adds a "<map> (custom size)" copy of every stock skirmish map to the map list. The stock maps stay as they are.
// Picking a copy gives the host a "Map Size" slider (see MapPatches).
//   - The copies are normal entries in BundleManager._maps, owned by this mod. Vanilla CollectNeededMods adds the selected
//     map's SourceModId, so the lobby asks for this mod when (and only when) a custom size map is picked.
//   - Vanilla BundleManager.RemoveAllModEntries removes the entries again when this mod is unloaded.
// Maps from other mods are skipped (SourceModId is set on those).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Bundles;
using Game.Map;
using HarmonyLib;
using Modding;
using UnityEngine;

namespace MapScale
{
    public class MapScaleEntry : IModEntryPoint
    {
        public const string LogTag = "[MapScale]";
        public const string HarmonyId = "mapscale";

        private static bool _patched;

        // Size of the stock maps in km across, by map name. Vanilla only knows it once a map is loaded, the slider needs it before.
        private static readonly Dictionary<string, int> StockSizes = new Dictionary<string, int>
        {
            { "Abyssal", 25 },
            { "Caltrop", 22 },
            { "Canyon", 45 },
            { "The Cliff", 17 },
            { "Nyx's Eye", 35 },
            { "Pillars", 25 },
            { "Seven Sisters", 36 },
            { "Small Testing Range", 13 },
            { "Tumbleweed", 26 },
        };

        public void PreLoad() { }

        public void PostLoad()
        {
            AssemblyName name = typeof(MapScaleEntry).Assembly.GetName();
            try
            {
                string missing = MapFields.FindMissing() ?? MapPatches.FindMissing();
                FieldInfo mapsField = typeof(BundleManager).GetField("_maps", BindingFlags.Instance | BindingFlags.NonPublic);
                var maps = mapsField?.GetValue(BundleManager.Instance) as Dictionary<string, ISkirmishBattlespaceInfo>;
                if (maps == null)
                    missing = "BundleManager._maps";
                if (missing != null)
                {
                    Debug.LogError($"{LogTag} {name.Name} {name.Version}: {missing} not found, the game has changed. No maps added.");
                    return;
                }

                ModRecord ownMod = ModDatabase.Instance.AllMods.FirstOrDefault(r => r.ContainsAssembly(typeof(MapScaleEntry).Assembly));
                if (ownMod == null)
                {
                    // Without an owner the lobby could not ask clients for this mod.
                    Debug.LogError($"{LogTag} {name.Name} {name.Version}: own mod record not found. No maps added.");
                    return;
                }

                if (!Patch())
                    return;

                int added = 0;
                foreach (ISkirmishBattlespaceInfo map in maps.Values.ToList())
                {
                    if (map == null || map is ScaledMap || map.SourceModId.HasValue)
                        continue;
                    if (!StockSizes.TryGetValue(map.MapName ?? "", out int stockKm))
                    {
                        Debug.LogWarning($"{LogTag} Unknown stock map '{map.MapName}', no custom size version added.");
                        continue;
                    }
                    ScaledMap scaled = new ScaledMap(map, stockKm, ownMod.Info.UniqueIdentifier);
                    if (maps.ContainsKey(scaled.MapKey))
                        continue;
                    maps.Add(scaled.MapKey, scaled);
                    added++;
                }
                Debug.Log($"{LogTag} {name.Name} {name.Version}: added {added} custom size maps.");
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: could not add maps: {e}");
            }
        }

        // All or nothing: without every patch the size could differ between players, so then no maps are added at all.
        private static bool Patch()
        {
            if (_patched)
                return true;
            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                MapPatches.Apply(harmony);
                _patched = true;
                return true;
            }
            catch (Exception e)
            {
                harmony.UnpatchAll(HarmonyId);
                Debug.LogError($"{LogTag} Patching failed, all patches removed and no maps added: {e}");
                return false;
            }
        }
    }
}
