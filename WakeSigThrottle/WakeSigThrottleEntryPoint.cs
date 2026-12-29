using System;
using HarmonyLib;
using Modding;
using UnityEngine;

namespace ThrottleWakeSignature
{
    /// <summary>
    /// Nebulous calls this when the mod's assembly is loaded (Modding.IModEntryPoint: PreLoad, PostLoad).
    /// Patching is all-or-nothing: if any patch fails, every patch with OUR Harmony ID is removed
    /// again and hulls with WakeSigThrottle behave like vanilla.
    /// </summary>
    public class WakeSigThrottleEntryPoint : IModEntryPoint
    {
        public const string HarmonyId = "andrake.throttlewakesignature";

        public void PreLoad()
        {
            WakeSigThrottleVersion.Report();
            Debug.Log("[WakeSigThrottle] Entry point PreLoad called, applying Harmony patches...");

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.PatchAll(typeof(WakeSigThrottleEntryPoint).Assembly);
                Debug.Log("[WakeSigThrottle] Harmony patches applied.");
            }
            catch (Exception ex)
            {
                Debug.LogError("[WakeSigThrottle] Harmony patching failed. Hulls with WakeSigThrottle behave like vanilla: " + ex);
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception ex2) { Debug.LogError("[WakeSigThrottle] Unpatch after failure also failed: " + ex2); }
            }
        }

        public void PostLoad()
        {
        }
    }
}
