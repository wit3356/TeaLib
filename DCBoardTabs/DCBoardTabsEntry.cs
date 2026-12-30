// DCBoardTabsEntry - mod entry point for 0DCBoardTabs.dll.
//
// Client side only: each player who wants it installs it. No Harmony patches, no network messages, no assets, no other
// mod needed. After each scene load it finds the game's damage control window and adds BoardTabs to it.

using System;
using System.Reflection;
using Game.UI;
using Modding;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace DCBoardTabs
{
    public class DCBoardTabsEntry : IModEntryPoint
    {
        public const string LogTag = "[DCBoardTabs]";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(DCBoardTabsEntry).Assembly.GetName();
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.Log($"{LogTag} {name.Name} {name.Version}: no graphics (dedicated server), nothing to do.");
                return;
            }
            if (!BoardTabs.FieldsFound || !TabListBoard.FieldsFound || !BoardSearch.FieldsFound)
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: a vanilla board field was not found (game update?). Mod does nothing.");
                return;
            }

            SceneManager.sceneLoaded += (scene, mode) => AttachTabs(scene);
            Debug.Log($"{LogTag} Loaded: {name.Name} {name.Version}");
        }

        private static void AttachTabs(Scene scene)
        {
            try
            {
                foreach (GameObject root in scene.GetRootGameObjects())
                    foreach (DamageControlBoardResources window in root.GetComponentsInChildren<DamageControlBoardResources>(true))
                        if (BoardTabs.Attach(window)) Debug.Log($"{LogTag} Tabs added to '{window.name}'");
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Adding tabs failed: {e}");
            }
        }
    }
}
