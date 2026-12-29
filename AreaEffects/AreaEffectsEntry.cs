// AreaEffectsEntry - mod entry point for the 0AreaEffects DLL.
//
// One entry point per DLL, patches ONLY this assembly under its own Harmony ID (project rule).
// One patch: a postfix on Mirror's NetworkClient.RegisterSystemHandlers(bool), which Mirror calls at the start of
// every NetworkClient.Connect / ConnectHost. It registers the client handler for AndrakeRepairCapMessage
// (RepairCapSync) before any data can arrive; without a handler Mirror would disconnect the client on that message.
// NetworkClient.Shutdown clears all handlers, so registering once at load would not be enough.
//
// All-or-nothing: if the target is missing or patching fails, every patch of THIS ID is removed again and an error
// is logged. RepairZone.Start still registers the handler as a fallback on clients.

using System;
using System.Reflection;
using HarmonyLib;
using Mirror;
using Modding;
using UnityEngine;

namespace AndrakeAreaEffects
{
    public class AreaEffectsEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.areaeffects";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            Assembly asm = typeof(AreaEffectsEntry).Assembly;
            AssemblyName name = asm.GetName();

            RepairCapSync.InstallSerializers();

            MethodInfo target = AccessTools.Method(typeof(NetworkClient), "RegisterSystemHandlers", new[] { typeof(bool) });
            if (target == null)
            {
                Debug.LogError($"[AndrakeAreaEffects] {name.Name} {name.Version}: Mirror NetworkClient.RegisterSystemHandlers(bool) not found. Nothing patched; repair zone caps rely on the RepairZone.Start fallback.");
            }
            else
            {
                Harmony harmony = new Harmony(HarmonyId);
                try
                {
                    harmony.Patch(target, postfix: new HarmonyMethod(typeof(AreaEffectsEntry), nameof(RegisterSystemHandlersPostfix)));
                    Debug.Log($"[AndrakeAreaEffects] Patches applied: {name.Name} {name.Version}.");
                }
                catch (Exception e)
                {
                    Debug.LogError("[AndrakeAreaEffects] Harmony patching failed: " + e);
                    // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                    try { harmony.UnpatchAll(HarmonyId); }
                    catch (Exception e2) { Debug.LogError("[AndrakeAreaEffects] Unpatch after failure also failed: " + e2); }
                }
            }

            // Already connected when the mod loaded (unlikely): register now.
            if (NetworkClient.active)
            {
                RepairCapSync.RegisterClientHandler();
            }
        }

        private static void RegisterSystemHandlersPostfix()
        {
            RepairCapSync.RegisterClientHandler();
        }
    }
}
