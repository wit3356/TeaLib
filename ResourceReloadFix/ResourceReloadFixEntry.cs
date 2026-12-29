// ResourceReloadFixEntry - mod entry point for 0ResourceReloadFix.dll.
//
// One entry point per DLL, own Harmony ID, all-or-nothing: if the target is missing or patching fails,
// every patch of THIS ID is removed again and an error is logged.
//
// Problem (vanilla): a mod bundle's <ResourceFile> is loaded with Dictionary.Add in ResourceDefinitions.LoadResources.
//   Unloading a mod never removes its resources (BundleManager.RemoveAllModEntries does not touch them), so the
//   ReloadLocalMods console command adds the same name again, Add throws, and the rest of the bundle is not loaded.
//
// Patch (prefix):
//   ResourceDefinitions.LoadResources(ResourceDefinitions.ResourceFile file)
//   Ours: names that are already registered are taken out of the file's list, then vanilla adds what is left.
//   The first registration always wins, so a mod can never overwrite a stock resource.
//   A changed Unit or ScheduleMode is therefore NOT picked up by a reload (a warning says so); restart the game for that.
//
// Data only, no graphics or network: runs the same on dedicated server, host and client.
// On a normal start no name is registered twice, so nothing changes.

using System;
using System.Collections.Generic;
using System.Reflection;
using Bundles;
using HarmonyLib;
using Modding;
using Ships;
using UnityEngine;

namespace AndrakeResourceReload
{
    public class ResourceReloadFixEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.resourcereloadfix";
        public const string LogTag = "[ResourceReloadFix]";

        private static bool _done;

        // PreLoad runs before the mod's bundles are read. A reload calls it again, hence _done.
        public void PreLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(ResourceReloadFixEntry).Assembly.GetName();

            MethodBase target = AccessTools.Method(typeof(ResourceDefinitions), nameof(ResourceDefinitions.LoadResources),
                new[] { typeof(ResourceDefinitions.ResourceFile) });
            FieldInfo resources = AccessTools.Field(typeof(ResourceDefinitions), "_resources");
            if (target == null || resources == null || resources.FieldType != typeof(Dictionary<string, ResourceType>))
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: ResourceDefinitions.LoadResources(ResourceFile) or field _resources not found. Nothing patched; mod reload stays vanilla.");
                return;
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(ResourceReloadFixEntry), nameof(LoadResourcesPrefix)));
                Debug.Log($"{LogTag} Patches applied: {name.Name} {name.Version}");
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Harmony patching failed: {e}");
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError($"{LogTag} Unpatch after failure also failed: {e2}"); }
            }
        }

        public void PostLoad() { }

        // Parameter name matches the original; no __args (HarmonyX 2.5.5).
        private static void LoadResourcesPrefix(ResourceDefinitions.ResourceFile file, Dictionary<string, ResourceType> ____resources)
        {
            if (file == null || file.Resources == null) return;

            for (int i = file.Resources.Count - 1; i >= 0; i--)
            {
                ResourceType incoming = file.Resources[i];
                if (incoming == null || incoming.Name == null) continue;
                if (!____resources.TryGetValue(incoming.Name, out ResourceType existing)) continue;

                file.Resources.RemoveAt(i);

                if (existing.Unit != incoming.Unit || existing.ScheduleMode != incoming.ScheduleMode)
                    Debug.LogWarning($"{LogTag} Resource '{incoming.Name}' is already registered with a different Unit or ScheduleMode. Keeping the first one; restart the game to use a changed definition.");
                else
                    Debug.Log($"{LogTag} Resource '{incoming.Name}' is already registered, skipped.");
            }
        }
    }
}
