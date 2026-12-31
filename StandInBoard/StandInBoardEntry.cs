// StandInBoardEntry - mod entry point for 0StandInBoard.dll.
//
// Ships without a damage control board or status display get a stand-in made from their own component list.
// Client side only: each player who wants it installs it. No Harmony patches, no network messages, no assets.
//
// How: the hull prefab has two slots, BaseHull._statusDisplayPrefab and _damageControlBoardPrefab. Vanilla creates a board
// from them only on the machine that shows it. After every scene load we fill the slots that are empty (in memory only)
// with our boards; ships spawned after that use them through the normal vanilla code. Filled slots are never changed,
// unless what is in there can't work: no board component on it, or a plain vanilla board without a single box.

using System;
using System.Reflection;
using Bundles;
using Game.UI;
using Modding;
using Ships;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace StandInBoard
{
    public class StandInBoardEntry : IModEntryPoint
    {
        public const string LogTag = "[StandInBoard]";

        private static bool _done;
        private static FieldInfo _statusSlot;
        private static FieldInfo _boardSlot;
        private static GameObject _statusPrefab;
        private static GameObject _boardPrefab;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(StandInBoardEntry).Assembly.GetName();
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.Log($"{LogTag} {name.Name} {name.Version}: no graphics (dedicated server), nothing to do.");
                return;
            }

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            _statusSlot = typeof(BaseHull).GetField("_statusDisplayPrefab", flags);
            _boardSlot = typeof(BaseHull).GetField("_damageControlBoardPrefab", flags);
            if (_statusSlot == null || _statusSlot.FieldType != typeof(GameObject)
                || _boardSlot == null || _boardSlot.FieldType != typeof(GameObject)
                || !StandInBuilder.FieldsFound)
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: a vanilla board field was not found (game update?). Mod does nothing.");
                return;
            }

            SceneManager.sceneLoaded += (scene, mode) => FillEmptySlots();
            if (StandInTabs.FieldsFound && TabListBoard.FieldsFound && BoardSearch.FieldsFound)
                SceneManager.sceneLoaded += (scene, mode) => AttachTabs(scene);
            else
                Debug.LogError($"{LogTag} A vanilla field needed for the tabs was not found (game update?). Stand-in boards work, without tabs and search.");
            Debug.Log($"{LogTag} Loaded: {name.Name} {name.Version}");
        }

        // Runs after each scene load, so hulls of mods loaded later (load order, lobby downloads) are covered too.
        private static void FillEmptySlots()
        {
            try
            {
                if (BundleManager.Instance == null) return;
                foreach (BaseHull hull in BundleManager.Instance.AllHulls)
                {
                    if (hull == null) continue;
                    bool status = NeedsStandIn<ShipStatusDisplay>((GameObject)_statusSlot.GetValue(hull));
                    bool board = NeedsStandIn<DamageControlBoard>((GameObject)_boardSlot.GetValue(hull));
                    if (!status && !board) continue;

                    if (status) _statusSlot.SetValue(hull, StatusPrefab);
                    if (board) _boardSlot.SetValue(hull, BoardPrefab);
                    Debug.Log($"{LogTag} {hull.SaveKey}: stand-in for{(status ? " status display" : "")}{(status && board ? " and" : "")}{(board ? " damage control board" : "")}");
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Filling empty board slots failed: {e}");
            }
        }

        private static void AttachTabs(Scene scene)
        {
            try
            {
                foreach (GameObject root in scene.GetRootGameObjects())
                    foreach (DamageControlBoardResources window in root.GetComponentsInChildren<DamageControlBoardResources>(true))
                        StandInTabs.Attach(window);
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Adding tabs failed: {e}");
            }
        }

        private static bool NeedsStandIn<TBoard>(GameObject prefab) where TBoard : ShipStatusDisplay
        {
            if (prefab == null) return true;
            TBoard board = prefab.GetComponent<TBoard>();
            if (board == null) return true;                              // vanilla refuses these with an error
            if (board.GetType() != typeof(TBoard)) return false;         // ours, or another mod's own board
            return prefab.GetComponent<ModularStatusDisplayBuilder>() == null
                   && prefab.GetComponentsInChildren<ShipStatusDisplayPart>(true).Length == 0;
        }

        private static GameObject StatusPrefab =>
            _statusPrefab != null ? _statusPrefab : _statusPrefab = MakePrefab<StandInStatusDisplay>("Stand-in Status Display");

        private static GameObject BoardPrefab =>
            _boardPrefab != null ? _boardPrefab : _boardPrefab = MakePrefab<StandInDamageControlBoard>("Stand-in Damage Control Board");

        // Hidden object that vanilla copies like a prefab. It stays inactive; vanilla switches the copies on when shown.
        private static GameObject MakePrefab<TBoard>(string name) where TBoard : ShipStatusDisplay
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.SetActive(false);
            go.layer = 5;    // UI
            RectTransform rect = (RectTransform)go.transform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            go.AddComponent<TBoard>();
            Object.DontDestroyOnLoad(go);
            return go;
        }
    }
}
