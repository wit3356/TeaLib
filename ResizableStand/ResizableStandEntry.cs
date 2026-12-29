// ResizableStandEntry - mod entry point for 0ResizableStand.dll.
//
// There is nothing to patch: ResizableStand is a plain component on the turret prefab, so no Harmony is used.
// This class only writes one log line, so you can see in Player.log which version is loaded.

using System.Reflection;
using Modding;
using UnityEngine;

namespace AndrakeResizableStand
{
    public class ResizableStandEntry : IModEntryPoint
    {
        public const string LogTag = "[ResizableStand]";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(ResizableStandEntry).Assembly.GetName();
            Debug.Log($"{LogTag} Loaded: {name.Name} {name.Version} (no patches)");
        }
    }
}
