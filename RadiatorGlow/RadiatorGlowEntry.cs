// RadiatorGlowEntry - mod entry point for 0RadiatorGlow.dll.
//
// There is nothing to patch: RadiatorGlow is a plain component on the hull prefab, so no Harmony is used.
// This class only writes one log line, so you can see in Player.log which version is loaded.

using System.Reflection;
using Modding;
using UnityEngine;

namespace AndrakeRadiatorGlow
{
    public class RadiatorGlowEntry : IModEntryPoint
    {
        public const string LogTag = "[RadiatorGlow]";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(RadiatorGlowEntry).Assembly.GetName();
            Debug.Log($"{LogTag} Loaded: {name.Name} {name.Version} (no patches)");
        }
    }
}
