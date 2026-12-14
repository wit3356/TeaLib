using System;
using System.Linq;
using Game.EWar;
using Game.Sensors;
using HarmonyLib;
using Modding;
using UnityEngine;

namespace CustomEwarComponent
{
    /// <summary>
    /// Mod entry point for 0FixedEwarComponent. Applies this DLL's Harmony patches once
    /// (guarded, in case the DLL is shipped in more than one mod).
    /// Patches only affect opt-in content (effects marked by HummingEWarFollowingMuzzle).
    /// </summary>
    public class CustomEwarEntryPoint : IModEntryPoint
    {
        public const string HarmonyId = "andrake.customewarcomponent";

        private static bool _patchAttempted;

        /// <summary>True when the curved-jamming CanSeeTarget prefix is really installed.</summary>
        public static bool CurvedPatchActive { get; private set; }

        public void PreLoad()
        {
            if (_patchAttempted)
                return;
            _patchAttempted = true;

            try
            {
                new Harmony(HarmonyId).PatchAll(typeof(CustomEwarEntryPoint).Assembly);

                var baseMethod = AccessTools.Method(typeof(ActiveEWarEffect), "CanSeeTarget", new Type[] { typeof(IEWarTarget) });
                var info = baseMethod != null ? Harmony.GetPatchInfo(baseMethod) : null;
                CurvedPatchActive = info != null && info.Prefixes.Any(p => p.owner == HarmonyId);

                Debug.Log(CurvedPatchActive
                    ? "[CustomEwarComponent] Harmony patches applied (curved jamming available)."
                    : "[CustomEwarComponent] CanSeeTarget patch not found - curved jamming disabled, jammers use normal cones.");
            }
            catch (Exception ex)
            {
                CurvedPatchActive = false;
                Debug.LogError("[CustomEwarComponent] Harmony patching failed - curved jamming disabled, jammers use normal cones.\n" + ex);
            }
        }

        public void PostLoad()
        {
        }
    }
}
