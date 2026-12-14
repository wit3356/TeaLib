// ReactorBloomEntry - mod entry point for the 0ReactorBloom DLL.
//
// This DLL has NO Harmony patches. The entry point only checks, once, that the private vanilla
// fields DebuffFilter needs still exist. If a game update renamed them, the filter switches itself
// off (all-or-nothing): AndrakePowerplantComponent then behaves exactly like a vanilla
// PowerplantComponent (vanilla Reactor Overload AND your own debuffs both stay in the tables).
//
// Runs identically on dedicated server and clients; nothing here touches graphics.

using System.Reflection;
using Modding;
using UnityEngine;

namespace AndrakeReactorBloom
{
    public class ReactorBloomEntry : IModEntryPoint
    {
        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(ReactorBloomEntry).Assembly.GetName();
            if (DebuffFilter.Ready)
                Debug.Log($"[AndrakeReactorBloom] Loaded {name.Name} {name.Version}. Debuff filter ready.");
            else
                Debug.LogError($"[AndrakeReactorBloom] Loaded {name.Name} {name.Version}, but vanilla HullComponent debuff fields were not found. " +
                               "Filter disabled: custom reactors keep the vanilla catastrophic debuffs too.");
        }
    }
}
