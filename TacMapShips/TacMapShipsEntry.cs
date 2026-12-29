// TacMapShipsEntry - mod entry point for 0TacMapShips.dll. The mod has no Harmony patches: TacMapShips only reads the
// game's public list of ships.

using System.Reflection;
using Modding;
using UnityEngine;

namespace AndrakeTacMapShips
{
    public class TacMapShipsEntry : IModEntryPoint
    {
        public const string LogTag = "[TacMapShips]";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            GameObject runner = new GameObject("Tac Map Ships");
            Object.DontDestroyOnLoad(runner);
            runner.AddComponent<TacMapShips>();

            AssemblyName name = typeof(TacMapShipsEntry).Assembly.GetName();
            Debug.Log($"{LogTag} Loaded: {name.Name} {name.Version}");
        }
    }
}
