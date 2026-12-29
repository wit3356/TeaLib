// CraftPilotEntry - mod entry point for 0CraftPilot.dll (first-person / direct craft piloting). STEERING TEST BUILD.
//
// One entry point per DLL, its own Harmony ID. All-or-nothing: if a vanilla member is missing nothing is patched;
// if patching fails every patch of THIS ID is removed again (UnpatchAll with our ID only).
// Runs on dedicated servers too: server code only while NetworkServer.active, input/camera/HUD only while
// NetworkClient.active.

using System;
using System.Reflection;
using HarmonyLib;
using Modding;
using UnityEngine;

namespace AndrakeCraftPilot
{
    public class CraftPilotEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.craftpilot";

        // Our Harmony instance, kept for the optional Viper Doctrine hooks made later (CraftPilotViper).
        internal static Harmony Harmony;

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            Assembly asm = typeof(CraftPilotEntry).Assembly;
            AssemblyName name = asm.GetName();

            if (!CraftPilotAccess.Init(out string error))
            {
                Debug.LogError($"[CraftPilot] {name.Name} {name.Version}: vanilla member(s) missing ({error}). Nothing patched; piloting is off.");
                return;
            }

            // Serializers and the runner are inside the same try: if any step fails, every patch comes off again.
            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                CraftPilotPatches.Apply(harmony);
                CraftPilotNet.InstallSerializers();
                CraftPilotRunner.Create();
                Harmony = harmony;
            }
            catch (Exception e)
            {
                Debug.LogError("[CraftPilot] Start-up failed, piloting is off: " + e);
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError("[CraftPilot] Unpatch after failure also failed: " + e2); }
                return;
            }
            Debug.Log($"[CraftPilot] Patches applied: {name.Name} {name.Version} (MVID {asm.ManifestModule.ModuleVersionId}). TEST BUILD: F7 pilots the selected flight's lead fighter.");
        }
    }

    // One persistent object drives the server tick and the local pilot.
    internal sealed class CraftPilotRunner : MonoBehaviour
    {
        private static CraftPilotRunner _instance;
        private bool _loggedFixed, _loggedUpdate, _loggedGui;

        internal static void Create()
        {
            if (_instance != null) return;
            var go = new GameObject("CraftPilotRunner");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<CraftPilotRunner>();
        }

        private void FixedUpdate()
        {
            try { CraftPilotServer.FixedTick(); }
            catch (Exception e) { if (!_loggedFixed) { _loggedFixed = true; Debug.LogError("[CraftPilot] Server tick failed (logged once): " + e); } }
        }

        private void Update()
        {
            try { CraftPilotClient.Update(); CraftPilotStores.Tick(); }
            catch (Exception e) { if (!_loggedUpdate) { _loggedUpdate = true; Debug.LogError("[CraftPilot] Client update failed (logged once): " + e); } }
        }

        private void OnGUI()
        {
            try { CraftPilotClient.OnGUI(); }
            catch (Exception e) { if (!_loggedGui) { _loggedGui = true; Debug.LogError("[CraftPilot] HUD failed (logged once): " + e); } }
        }
    }
}
