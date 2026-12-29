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

            // All-or-nothing per DLL: if anything goes wrong, every patch made with OUR id is
            // removed again (UnpatchAll with our id only - other mods' patches are untouched).
            Harmony harmony = null;
            try
            {
                harmony = new Harmony(HarmonyId);
                harmony.PatchAll(typeof(CustomEwarEntryPoint).Assembly);

                var baseMethod = AccessTools.Method(typeof(ActiveEWarEffect), "CanSeeTarget", new Type[] { typeof(IEWarTarget) });
                var info = baseMethod != null ? Harmony.GetPatchInfo(baseMethod) : null;
                CurvedPatchActive = info != null && info.Prefixes.Any(p => p.owner == HarmonyId);

                if (!CurvedPatchActive)
                {
                    TryUnpatchAll(harmony);
                    Debug.LogWarning("[CustomEwarComponent] CanSeeTarget patch not found - all patches of this DLL removed, curved jamming disabled, jammers use normal cones.");
                    return;
                }

                Debug.Log("[CustomEwarComponent] Harmony patches applied (curved jamming available).");
            }
            catch (Exception ex)
            {
                CurvedPatchActive = false;
                TryUnpatchAll(harmony);
                Debug.LogError("[CustomEwarComponent] Harmony patching failed - all patches of this DLL removed, curved jamming disabled, jammers use normal cones.\n" + ex);
            }
        }

        private static void TryUnpatchAll(Harmony harmony)
        {
            if (harmony == null)
                return;
            try
            {
                harmony.UnpatchAll(HarmonyId); // our id only
            }
            catch (Exception ex)
            {
                Debug.LogError("[CustomEwarComponent] UnpatchAll failed.\n" + ex);
            }
        }

        public void PostLoad()
        {
        }
    }
}
