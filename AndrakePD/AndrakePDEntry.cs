// AndrakePDEntry - Harmony entry point for the DLL that contains PDNoOverkill.cs.
//
// Multi-DLL mod pattern: one entry point per DLL. It patches ONLY the assembly it lives in,
// under its own Harmony ID, so each DLL can be loaded, updated or left out independently.
// Copy this file into every DLL that has [HarmonyPatch] classes, and give each copy its own
// class name and HarmonyId.
//
// Do NOT add this if another IModEntryPoint in this same assembly already calls PatchAll() -
// the patches would be applied twice.
//
// Runs on the dedicated server too (the game calls mod entry points there as well); nothing
// here touches UI, so it is safe headless.

using System;
using System.Reflection;
using HarmonyLib;
using Modding;
using UnityEngine;

namespace AndrakePD
{
    public class AndrakePDEntry : IModEntryPoint
    {
        // Unique per DLL. Only labels this DLL's patches (and lets us remove exactly those).
        public const string HarmonyId = "andrake.pd";

        // Guard: if the loader ever calls PostLoad twice, don't patch twice.
        private static bool _patched;

        public void PreLoad() { }

        // PostLoad: everything (incl. asset bundles) is loaded; the patched methods only run
        // in battle, so patching here is early enough.
        public void PostLoad()
        {
            if (_patched) return;
            _patched = true;

            Assembly asm = typeof(AndrakePDEntry).Assembly;
            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.PatchAll(asm);
                AssemblyName name = asm.GetName();
                Debug.Log($"[AndrakePD] Patches applied: {name.Name} {name.Version} (MVID {asm.ManifestModule.ModuleVersionId}).");
            }
            catch (Exception e)
            {
                // All-or-nothing: if one patch target is gone (game update), remove the ones that
                // did apply, so the game runs fully vanilla instead of half-patched.
                // IMPORTANT: always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                Debug.LogError("[AndrakePD] Harmony patching failed, PDNoOverkill inactive (stock PD used): " + e);
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError("[AndrakePD] Unpatch after failure also failed: " + e2); }
            }
        }
    }
}
