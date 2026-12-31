// StandInTabs - tabs and part search for the stand-in board only. Ships with a board of their own keep plain vanilla buttons.
// Sits on the damage control window (same object as vanilla DamageControlBoardResources) and uses its four filter buttons.
//
//   Click a button            only that group is lit, the board is replaced by a list of that group's parts
//   Click the lit button      back to the full board, buttons as they were before the tab
//   Shift + click             vanilla: normal board, groups dimmed
//
// If the separate DCBoardTabs mod is installed it already covers every board, so this one stays out of its way.

using System;
using System.Collections.Generic;
using System.Reflection;
using Game;
using Game.UI;
using Game.Units;
using UnityEngine;
using UnityEngine.UI;

namespace StandInBoard
{
    public class StandInTabs : MonoBehaviour
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly FieldInfo _shipField = typeof(ShipStatusDisplay).GetField("_ship", Private);
        private static readonly KeyValuePair<DCBoardFilters, FieldInfo>[] _buttonFields =
        {
            Button(DCBoardFilters.Mounts, "_filterMounts"), Button(DCBoardFilters.Compartments, "_filterCompartments"),
            Button(DCBoardFilters.Modules, "_filterModules"), Button(DCBoardFilters.Basic, "_filterOther")
        };

        private readonly Dictionary<DCBoardFilters, Toggle> _buttons = new Dictionary<DCBoardFilters, Toggle>();
        private readonly Dictionary<DamageControlBoard, TabListBoard> _lists = new Dictionary<DamageControlBoard, TabListBoard>();
        private readonly HashSet<DamageControlBoard> _failed = new HashSet<DamageControlBoard>();

        private DCBoardFilters _tab = DCBoardFilters.None;    // None = the ship's own board
        private readonly Dictionary<DCBoardFilters, bool> _before = new Dictionary<DCBoardFilters, bool>();    // buttons before the tab
        private BoardSearch _search;
        private bool _settingButtons;
        private bool _dirty;

        private DamageControlBoard _hidden;       // the board we made invisible
        private CanvasGroup _hiddenGroup;
        private TabListBoard _shownList;
        private DamageControlBoard _lastBoard;

        internal static bool FieldsFound
        {
            get
            {
                if (_shipField == null || _shipField.FieldType != typeof(ShipController)) return false;
                foreach (KeyValuePair<DCBoardFilters, FieldInfo> pair in _buttonFields)
                    if (pair.Value == null || pair.Value.FieldType != typeof(Toggle)) return false;
                return true;
            }
        }

        private static KeyValuePair<DCBoardFilters, FieldInfo> Button(DCBoardFilters group, string field) =>
            new KeyValuePair<DCBoardFilters, FieldInfo>(group, typeof(DamageControlBoardResources).GetField(field, Private));

        internal static void Attach(DamageControlBoardResources window)
        {
            if (window.GetComponent<StandInTabs>() == null) window.gameObject.AddComponent<StandInTabs>();
        }

        // Runs when the window is first opened, after every mod had its turn at the scene load.
        private void Start()
        {
            if (HasTabsMod() || !FindButtons())
            {
                enabled = false;
                return;
            }

            foreach (KeyValuePair<DCBoardFilters, Toggle> pair in _buttons)
            {
                DCBoardFilters group = pair.Key;
                pair.Value.onValueChanged.AddListener(on => HandleClick(group));
            }
            try
            {
                _search = BoardSearch.Create(_buttons[DCBoardFilters.Mounts]);
                _search.Changed += () => _dirty = true;
                _search.gameObject.SetActive(false);
            }
            catch (Exception e)
            {
                Debug.LogError($"{StandInBoardEntry.LogTag} Making the search field failed, tabs still work: {e}");
            }
            Debug.Log($"{StandInBoardEntry.LogTag} Tabs ready on '{name}', used for stand-in boards only");
        }

        // By name, because the two mods don't reference each other.
        private bool HasTabsMod()
        {
            foreach (MonoBehaviour other in GetComponents<MonoBehaviour>())
            {
                if (other == null || other.GetType().FullName != "DCBoardTabs.BoardTabs") continue;
                Debug.Log($"{StandInBoardEntry.LogTag} DCBoardTabs found, it handles the tabs.");
                return true;
            }
            return false;
        }

        // False for windows without the four buttons (campaign travel repairs).
        private bool FindButtons()
        {
            DamageControlBoardResources window = GetComponent<DamageControlBoardResources>();
            foreach (KeyValuePair<DCBoardFilters, FieldInfo> pair in _buttonFields)
            {
                Toggle toggle = (Toggle)pair.Value.GetValue(window);
                if (toggle == null) return false;
                _buttons[pair.Key] = toggle;
            }
            return true;
        }

        // Vanilla's own handler on the button runs too and updates the dimming, so the lit button is the open tab.
        private void HandleClick(DCBoardFilters group)
        {
            if (_settingButtons || !(FindOpenBoard() is StandInDamageControlBoard)) return;
            _dirty = true;

            // Vanilla tests the same key (KeyCode 304 = LeftShift).
            if (Input.GetKey(KeyCode.LeftShift))
            {
                _tab = DCBoardFilters.None;
                return;
            }

            if (_tab == DCBoardFilters.None)
            {
                // The clicked button has already flipped. (Vanilla starts with Other unlit, so "all lit" is not the default.)
                foreach (KeyValuePair<DCBoardFilters, Toggle> pair in _buttons)
                    _before[pair.Key] = pair.Key == group ? !pair.Value.isOn : pair.Value.isOn;
            }
            _tab = _tab == group ? DCBoardFilters.None : group;
            SetButtons();
        }

        private void SetButtons()
        {
            _settingButtons = true;
            try
            {
                foreach (KeyValuePair<DCBoardFilters, Toggle> pair in _buttons)
                    pair.Value.isOn = _tab == DCBoardFilters.None ? _before[pair.Key] : pair.Key == _tab;
            }
            finally
            {
                _settingButtons = false;
            }
        }

        // After vanilla has switched boards this frame. Only runs while the window is open.
        private void LateUpdate()
        {
            DamageControlBoard board = FindOpenBoard();
            if (!_dirty && ReferenceEquals(board, _lastBoard)) return;
            _dirty = false;
            _lastBoard = board;

            Restore();
            RemoveOldLists();

            bool standIn = board is StandInDamageControlBoard;
            if (_search != null) _search.gameObject.SetActive(standIn);
            if (!standIn)
            {
                // A ship with its own board was selected: close the tab, so that board has its normal buttons.
                if (board != null && _tab != DCBoardFilters.None)
                {
                    _tab = DCBoardFilters.None;
                    SetButtons();
                }
                return;
            }

            // No tab open, or its list failed before: the ship's own board stays visible.
            TabListBoard list = _tab == DCBoardFilters.None ? null : GetList(board);
            if (_search != null) _search.Apply(list != null ? list : board);
            if (list == null) return;

            list.ShowGroup(_tab, _buttons);     // before switching on: moving crew icons read their positions then
            list.gameObject.SetActive(true);
            _shownList = list;

            // Invisible, not inactive: vanilla keeps switching this board on and off as ships are selected.
            _hidden = board;
            _hiddenGroup = board.GetComponent<CanvasGroup>();
            if (_hiddenGroup == null) _hiddenGroup = board.gameObject.AddComponent<CanvasGroup>();
            _hiddenGroup.alpha = 0f;
            _hiddenGroup.blocksRaycasts = false;
        }

        private DamageControlBoard FindOpenBoard()
        {
            for (int i = 0; i < transform.childCount; i++)
            {
                Transform child = transform.GetChild(i);
                if (!child.gameObject.activeSelf) continue;
                if (child.TryGetComponent(out DamageControlBoard board) && !(board is TabListBoard)) return board;
            }
            return null;
        }

        private void Restore()
        {
            if (_shownList != null) _shownList.gameObject.SetActive(false);
            _shownList = null;
            if (_hidden != null && _hiddenGroup != null)
            {
                _hiddenGroup.alpha = 1f;
                _hiddenGroup.blocksRaycasts = true;
            }
            _hidden = null;
            _hiddenGroup = null;
        }

        private TabListBoard GetList(DamageControlBoard board)
        {
            if (_lists.TryGetValue(board, out TabListBoard list) && list != null) return list;
            if (_failed.Contains(board)) return null;

            ShipController ship = (ShipController)_shipField.GetValue(board);
            if (ship == null) return null;

            GameObject go = new GameObject("DC Board Tab List", typeof(RectTransform));
            go.SetActive(false);
            go.layer = gameObject.layer;
            go.transform.SetParent(transform, false);
            TabListBoard.Stretch((RectTransform)go.transform);
            try
            {
                list = go.AddComponent<TabListBoard>();
                list.LinkShip(ship);
                if (SkirmishGameManager.Instance != null && SkirmishGameManager.Instance.LocalPlayer != null
                    && SkirmishGameManager.Instance.LocalPlayer.IsSpectator)
                    list.SetSpectatorMode();
                _lists[board] = list;
                return list;
            }
            catch (Exception e)
            {
                Debug.LogError($"{StandInBoardEntry.LogTag} Building the tab list failed, keeping the normal board: {e}");
                _failed.Add(board);
                if (list != null) list.Clear();
                Destroy(go);
                return null;
            }
        }

        // The ship's own board is gone, so its list goes too.
        private void RemoveOldLists()
        {
            List<DamageControlBoard> gone = null;
            foreach (KeyValuePair<DamageControlBoard, TabListBoard> pair in _lists)
            {
                if (pair.Key != null) continue;
                if (pair.Value != null) Destroy(pair.Value.gameObject);
                (gone = gone ?? new List<DamageControlBoard>()).Add(pair.Key);
            }
            if (gone != null) foreach (DamageControlBoard key in gone) _lists.Remove(key);
        }
    }
}
