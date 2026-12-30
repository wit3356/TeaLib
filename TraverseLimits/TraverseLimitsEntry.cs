// TraverseLimitsEntry - mod entry point for 0TraverseLimits.dll.
//
// One entry point per DLL, own Harmony ID, all-or-nothing: if a target is missing or patching fails,
// every patch of THIS ID is removed again and an error is logged.
//
// Patches (postfix):
//   HullSocket.TraverseLimits (getter)
//   HullSocket.ForwardTraverseLimits (getter)
//   If the component fitted in the socket has a TraverseLimitsOverride, its limits are returned instead of the hull's.
//
// On ships, vanilla reads the limits only through these two getters: the turret components when they are fitted (SocketSet,
// after the socket has stored the new component) and the fleet editor when it draws the arcs. The fleet editor reads only
// TraverseLimits, it never draws the forward arc. Campaign stations use StationSocket, which has no limits and isn't patched.
//
// Must run on the server AND on every client: the server decides whether the turret may fire, clients turn the turret
// themselves. Nothing to sync, the values come from the prefab.

using System;
using System.Reflection;
using HarmonyLib;
using Modding;
using Ships;
using UnityEngine;
using Utility;

namespace AndrakeTraverseLimits
{
    public class TraverseLimitsEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.traverselimits";
        public const string LogTag = "[TraverseLimits]";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(TraverseLimitsEntry).Assembly.GetName();

            MethodBase traverse = AccessTools.PropertyGetter(typeof(HullSocket), nameof(HullSocket.TraverseLimits));
            MethodBase forward = AccessTools.PropertyGetter(typeof(HullSocket), nameof(HullSocket.ForwardTraverseLimits));
            if (traverse == null || forward == null)
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: HullSocket limit getters not found. Nothing patched; turrets keep the hull's limits.");
                return;
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.Patch(traverse, postfix: new HarmonyMethod(typeof(TraverseLimitsEntry), nameof(TraverseLimitsPostfix)));
                harmony.Patch(forward, postfix: new HarmonyMethod(typeof(TraverseLimitsEntry), nameof(ForwardTraverseLimitsPostfix)));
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

        private static void TraverseLimitsPostfix(HullSocket __instance, ref TraversalLimits? __result)
        {
            if (TryGetOverride(__instance, out TraverseLimitsOverride limits)) __result = limits.TraverseLimits;
        }

        private static void ForwardTraverseLimitsPostfix(HullSocket __instance, ref TraversalLimits? __result)
        {
            if (TryGetOverride(__instance, out TraverseLimitsOverride limits)) __result = limits.ForwardTraverseLimits;
        }

        private static bool TryGetOverride(HullSocket socket, out TraverseLimitsOverride limits)
        {
            limits = null;
            HullComponent component = socket.Component;
            return component != null && component.TryGetComponent(out limits);
        }
    }
}
