// AreaEffectsEntry - mod entry point for the 0AreaEffects DLL.
//
// One entry point per DLL, patches ONLY this assembly under its own Harmony ID (project rule).
// Two patches:
// 1. Postfix on Mirror's NetworkClient.RegisterSystemHandlers(bool), which Mirror calls at the start of every
//    NetworkClient.Connect / ConnectHost. It registers the client handler for RepairCapMessage
//    (RepairCapSync) before any data can arrive; without a handler Mirror would disconnect the client on that message.
//    NetworkClient.Shutdown clears all handlers, so registering once at load would not be enough.
// 2. Postfix on ShipEditorPane.GetSettingsPanelPrefab: gives the fleet editor the slot menu of the command relay
//    (CommandRelayUI). Does nothing for vanilla's own panels.
//
// All-or-nothing: if a target is missing or patching fails, every patch of THIS ID is removed again and an error
// is logged. RepairZone.Start still registers the handler as a fallback on clients.

using System;
using System.Reflection;
using CommandRelays;
using HarmonyLib;
using Mirror;
using Modding;
using UnityEngine;

namespace AreaEffects
{
    public class AreaEffectsEntry : IModEntryPoint
    {
        public const string HarmonyId = "tealib.areaeffects";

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
            MethodInfo relayTarget = CommandRelayTemplates.PatchTarget;
            if (target == null || relayTarget == null || !CommandRelayTemplates.MembersFound)
            {
                string missing = target == null ? "Mirror NetworkClient.RegisterSystemHandlers(bool)" : "a fleet editor member used by the command relay menu";
                Debug.LogError($"[AreaEffects] {name.Name} {name.Version}: {missing} not found. Nothing patched; repair zone caps rely on the RepairZone.Start fallback and command relays have no slot menu.");
            }
            else
            {
                Harmony harmony = new Harmony(HarmonyId);
                try
                {
                    harmony.Patch(target, postfix: new HarmonyMethod(typeof(AreaEffectsEntry), nameof(RegisterSystemHandlersPostfix)));
                    harmony.Patch(relayTarget, postfix: new HarmonyMethod(typeof(CommandRelayTemplates), nameof(CommandRelayTemplates.GetSettingsPanelPrefabPostfix)));
                    Debug.Log($"[AreaEffects] Patches applied: {name.Name} {name.Version}.");
                }
                catch (Exception e)
                {
                    Debug.LogError("[AreaEffects] Harmony patching failed: " + e);
                    // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                    try { harmony.UnpatchAll(HarmonyId); }
                    catch (Exception e2) { Debug.LogError("[AreaEffects] Unpatch after failure also failed: " + e2); }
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
            RepairCapSync.ClientResetPending();
            RepairCapSync.RegisterClientHandler();
        }
    }
}
