// AreaEffectsEntry - mod entry point for the 0AreaEffects DLL.
//
// One entry point per DLL (project rule). This DLL has no Harmony patches, so there is nothing to
// patch or unpatch; the entry point only logs the loaded version so client and server logs can be
// compared. If patches are ever added, use HarmonyId below and UnpatchAll(HarmonyId) only.

using System.Reflection;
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
            AssemblyName name = typeof(AreaEffectsEntry).Assembly.GetName();
            Debug.Log($"[AndrakeAreaEffects] Loaded {name.Name} {name.Version} (no patches).");
        }
    }
}
