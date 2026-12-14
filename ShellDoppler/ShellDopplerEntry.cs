// ShellDopplerEntry - mod entry point for the 0ShellDoppler DLL.
//
// One entry point per DLL, patches ONLY this assembly under its own Harmony ID.
// All-or-nothing: if the patch target is missing after a game update, every patch of this DLL is
// removed. Custom-Doppler shells then still fly and fight normally; only their howl keeps vanilla Doppler.
//
// Applied on the dedicated server too (harmless); the patch itself does nothing unless NetworkClient.active.

using System;
using System.Reflection;
using HarmonyLib;
using Modding;
using UnityEngine;

namespace AndrakeShellDoppler
{
    public class ShellDopplerEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.shelldoppler";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            Assembly asm = typeof(ShellDopplerEntry).Assembly;
            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.PatchAll(asm);
                AssemblyName name = asm.GetName();
                Debug.Log($"[AndrakeShellDoppler] Patches applied: {name.Name} {name.Version} (MVID {asm.ManifestModule.ModuleVersionId}).");
            }
            catch (Exception e)
            {
                Debug.LogError("[AndrakeShellDoppler] Harmony patching failed. Custom-Doppler shells keep the vanilla howl Doppler: " + e);
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError("[AndrakeShellDoppler] Unpatch after failure also failed: " + e2); }
            }
        }
    }
}
