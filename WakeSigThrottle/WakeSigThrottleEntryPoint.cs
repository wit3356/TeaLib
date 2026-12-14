using HarmonyLib;
using Modding;
using UnityEngine;

namespace ThrottleWakeSignature
{
    /// <summary>
    /// Nebulous calls this when the mod's assembly is loaded.
    /// Check Modding.IModEntryPoint in dotPeek: if its methods have different
    /// names or signatures, rename these to match.
    /// </summary>
    public class WakeSigThrottleEntryPoint : IModEntryPoint
    {
        private const string HarmonyId = "andrake.throttlewakesignature";

        public void PreLoad()
        {
            WakeSigThrottleVersion.Report();
            Debug.Log("[WakeSigThrottle] Entry point PreLoad called, applying Harmony patches...");
            try
            {
                var harmony = new Harmony(HarmonyId);
                harmony.PatchAll(typeof(WakeSigThrottleEntryPoint).Assembly);
                Debug.Log("[WakeSigThrottle] Harmony patches applied.");
            }
            catch (System.Exception ex)
            {
                Debug.LogError("[WakeSigThrottle] Harmony patching failed: " + ex);
            }
        }

        public void PostLoad()
        {
        }
    }
}
