// HullBreakupEntry - mod entry point for 0HullBreakup.dll.
//
// HullBreakup is a plain component on the hull prefab. The only patch is for its Pushable Debris option:
// a postfix on Mirror's NetworkClient.RegisterSystemHandlers(bool), which Mirror calls at the start of every
// NetworkClient.Connect / ConnectHost. It registers the client handler for HullDebrisMessage before any data arrives.
//
// All-or-nothing: if the target is missing or patching fails, every patch of THIS ID is removed and an error is logged.
// HullBreakup.Start still registers the handler on clients as a fallback.

using System;
using System.Reflection;
using HarmonyLib;
using Mirror;
using Modding;
using UnityEngine;

namespace AndrakeHullBreakup
{
    public class HullBreakupEntry : IModEntryPoint
    {
        public const string LogTag = "[HullBreakup]";
        public const string HarmonyId = "andrake.hullbreakup";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            HullDebrisNet.InstallSerializers();
            HullBreakupTestKill.InstallSerializers();

            AssemblyName name = typeof(HullBreakupEntry).Assembly.GetName();
            MethodInfo target = AccessTools.Method(typeof(NetworkClient), "RegisterSystemHandlers", new[] { typeof(bool) });
            if (target == null)
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: NetworkClient.RegisterSystemHandlers(bool) not found, nothing patched. Pushable debris relies on the fallback in HullBreakup.Start.");
            }
            else
            {
                Harmony harmony = new Harmony(HarmonyId);
                try
                {
                    harmony.Patch(target, postfix: new HarmonyMethod(typeof(HullBreakupEntry), nameof(RegisterSystemHandlersPostfix)));
                    Debug.Log($"{LogTag} Loaded: {name.Name} {name.Version}, patches applied");
                }
                catch (Exception e)
                {
                    Debug.LogError($"{LogTag} Harmony patching failed: {e}");
                    // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                    try { harmony.UnpatchAll(HarmonyId); }
                    catch (Exception e2) { Debug.LogError($"{LogTag} Unpatch after failure also failed: {e2}"); }
                }
            }

            if (NetworkClient.active) HullDebrisNet.RegisterClientHandler();
        }

        private static void RegisterSystemHandlersPostfix()
        {
            HullDebrisNet.RegisterClientHandler();
        }
    }
}
