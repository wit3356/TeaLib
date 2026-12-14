// HullSectionsEntry - mod entry point for the 0HullSections DLL.
//
// One entry point per DLL, own Harmony ID, patches only this assembly.
// All-or-nothing: if any vanilla member we need is missing (game update) or any patch fails, every patch of
// this DLL is removed with OUR ID only. Hulls with SelectableHullSections then fall back to vanilla behaviour
// (random layout on new ships; saved layouts still load, because that part is vanilla).
//
// Server / dedicated server: only the OnShipSet prefix matters there (default layout when a ship arrives with no
// config). It is deterministic (first entry of each list, fixed tint), so server and clients build the same hull.
// The editor patches never run on a dedicated server. No networking is added: the layout travels inside the
// ship XML that vanilla already sends to every client.

using System;
using System.Reflection;
using HarmonyLib;
using Modding;
using UnityEngine;

namespace AndrakeHullSections
{
    public class HullSectionsEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.hullsections";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            Assembly asm = typeof(HullSectionsEntry).Assembly;
            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                HullSectionConfig.ResolveFields();
                HullSectionsUI.ResolveMembers();
                harmony.PatchAll(asm);
                AssemblyName name = asm.GetName();
                Debug.Log($"[AndrakeHullSections] Patches applied: {name.Name} {name.Version} (MVID {asm.ManifestModule.ModuleVersionId}).");
            }
            catch (Exception e)
            {
                Debug.LogError("[AndrakeHullSections] Setup failed. Selectable hull sections are OFF: new ships roll a random layout and the Hull Sections editor group is hidden. Saved layouts still load: " + e);
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError("[AndrakeHullSections] Unpatch after failure also failed: " + e2); }
            }
        }
    }
}
