// BaltazarPDEntry - mod entry point for the 0BaltazarPD DLL (craft turret point defence).
//
// One entry point per DLL, patches ONLY this assembly under its own Harmony ID.
// All-or-nothing: if any vanilla member we need is missing (game update), nothing is patched and the director is
// not started; if patching itself fails, every patch of THIS ID is removed again. Marked craft then simply behave
// like vanilla craft.
//
// Runs on dedicated servers too: the director only works while NetworkServer.active, the turret visuals and the
// panel only while NetworkClient.active.

using System;
using System.Reflection;
using HarmonyLib;
using Modding;
using UnityEngine;

namespace BaltazarPD
{
    public class BaltazarPDEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.baltazarpd";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            Assembly asm = typeof(BaltazarPDEntry).Assembly;
            AssemblyName name = asm.GetName();

            if (!BaltazarPDAccess.Init(out string error))
            {
                Debug.LogError($"[BaltazarPD] {name.Name} {name.Version}: a vanilla member is missing ({error}). Nothing patched; marked craft behave like vanilla.");
                return;
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.PatchAll(asm);
            }
            catch (Exception e)
            {
                Debug.LogError("[BaltazarPD] Harmony patching failed. Marked craft behave like vanilla: " + e);
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError("[BaltazarPD] Unpatch after failure also failed: " + e2); }
                return;
            }

            BaltazarPDNet.InstallSerializers();
            BaltazarPDDirector.Create();
            Debug.Log($"[BaltazarPD] Patches applied: {name.Name} {name.Version} (MVID {asm.ManifestModule.ModuleVersionId}).");
        }
    }
}
