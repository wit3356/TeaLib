// HullSectionsUI - "Hull Sections" group in the fleet editor's Ship Components list, above Mounting.
//
// Verified in the decompile:
//   FleetEditor.ShipEditorPane.SetShip(EditorShipController ship): destroys every child of _scrollPaneContent,
//     then builds one group per HullSocketType from _socketGroupingPrefab (Accordion + HeaderItem) and fills it
//     with pooled SocketItem rows (_socketItemPrefab). Called on every active-ship change.
//   FleetEditor.SocketItem: row bound to a HullSocket. Left click -> ShipEditorPane.OpenPalette(socket) (component
//     palette), right click -> copy / paste / remove, hover -> socket outline. Fields used for looks only:
//     _bgColoring (Graphic), _icon (Image), _socketName / _componentName (TextMeshProUGUI), _noImageFound (Sprite),
//     _tooltip (TooltipTrigger), _settingsContent (RectTransform), _installedColor (GameColors.ColorName).
//   FleetEditor.PaletteItem : SelectableListItem - list entry of the component palette (_paletteItemPrefab).
//     Fields used for looks only: _image (Image), _componentName / _count (TextMeshProUGUI), _modBadge (Image).
//   UI.ModalListSelectDetailed opened with MenuController.Instance.OpenMenu<ModalListSelectDetailed>("List Select
//     Detailed") and ModalListSelect.Set(title, confirmText, items, confirm, cancel, initialSelection, destroyOnClear).
//
// NO LEAKING (Wit's rule):
//   - Section rows are COPIES of the SocketItem prefab with the SocketItem script removed before it ever wakes up
//     (built under an inactive holder). They never touch a HullSocket, never open the component palette, have no
//     copy/paste, and are created with Instantiate, never through vanilla's ObjectPooler (a modified row can
//     never be handed back to the mount list).
//   - Picker entries are copies of the PaletteItem prefab with PaletteItem removed; the list is built only from
//     this hull's own RandomModularHull piece lists. Sections are not HullComponents and are not registered
//     anywhere, so ComponentPalette never sees them, and components never get into our list.
//   - Sections are not HullSockets: point cost, fill %, outlines, warnings and clipboard never see them.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FleetEditor;
using HarmonyLib;
using Ships;
using Ships.Serialization;
using TMPro;
using UI;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Utility;
using Utility.Localization;

namespace AndrakeHullSections
{
    internal static class HullSectionsUI
    {
        public const string HeaderText = "$ANDRAKE_HULLSECTIONS_HEADER|Hull Sections|";

        // ShipEditorPane
        private static FieldInfo _pController, _pGroupPrefab, _pRowPrefab, _pPalettePrefab, _pScroll, _pCurrentShip;
        // SocketItem
        private static FieldInfo _sBg, _sIcon, _sSocketName, _sComponentName, _sNoImage, _sTooltip, _sSettings, _sInstalledColor;
        // PaletteItem
        private static FieldInfo _iImage, _iName, _iCount, _iModBadge;
        // SelectableListItem
        private static FieldInfo _lEffect, _lBorder, _lSelectable, _lColor;
        // EditorSubmodeController
        private static FieldInfo _eController;
        private static MethodInfo _eSetActiveShip;

        // Called once by the entry point. Throws if anything is missing -> the whole DLL unpatches.
        public static void ResolveMembers()
        {
            Type pane = typeof(ShipEditorPane);
            _pController = F(pane, "_controller");
            _pGroupPrefab = F(pane, "_socketGroupingPrefab");
            _pRowPrefab = F(pane, "_socketItemPrefab");
            _pPalettePrefab = F(pane, "_paletteItemPrefab");
            _pScroll = F(pane, "_scrollPaneContent");
            _pCurrentShip = F(pane, "_currentShip");

            Type row = typeof(SocketItem);
            _sBg = F(row, "_bgColoring");
            _sIcon = F(row, "_icon");
            _sSocketName = F(row, "_socketName");
            _sComponentName = F(row, "_componentName");
            _sNoImage = F(row, "_noImageFound");
            _sTooltip = F(row, "_tooltip");
            _sSettings = F(row, "_settingsContent");
            _sInstalledColor = F(row, "_installedColor");

            Type item = typeof(PaletteItem);
            _iImage = F(item, "_image");
            _iName = F(item, "_componentName");
            _iCount = F(item, "_count");
            _iModBadge = F(item, "_modBadge");

            Type list = typeof(SelectableListItem);
            _lEffect = F(list, "_selectionEffect");
            _lBorder = F(list, "_selectBorder");
            _lSelectable = F(list, "_selectable");
            _lColor = F(list, "_selectedColor");

            _eController = F(typeof(EditorSubmodeController), "_controller");
            _eSetActiveShip = AccessTools.Method(typeof(EditorSubmodeController), "SetActiveShip", new[] { typeof(EditorShipController) });
            if (_eSetActiveShip == null) throw new MissingMethodException("FleetEditor.EditorSubmodeController", "SetActiveShip(EditorShipController)");
        }

        private static FieldInfo F(Type t, string name)
        {
            FieldInfo f = AccessTools.Field(t, name);
            if (f == null) throw new MissingFieldException(t.FullName, name);
            return f;
        }

        // ---------------------------------------------------------------- group + rows

        public static void Build(ShipEditorPane pane)
        {
            EditorShipController editorShip = _pCurrentShip.GetValue(pane) as EditorShipController;
            RandomModularHull hull = editorShip != null && editorShip.Ship != null ? editorShip.Ship.Hull as RandomModularHull : null;
            if (hull == null) return;
            SelectableHullSections helper = hull.GetComponent<SelectableHullSections>();
            if (helper == null) return;
            RandomModularHull.RandomHullConfiguration config = hull.GetSerializedConfiguration() as RandomModularHull.RandomHullConfiguration;
            if (config == null) return;

            // Only slots with a real choice get a row (one option = constant section).
            List<HullSectionSlot> slots = new List<HullSectionSlot>();
            foreach (HullSectionSlot slot in new[] { HullSectionSlot.Bow, HullSectionSlot.Core, HullSectionSlot.Stern })
                if (HullSectionConfig.GetSections(hull, slot).Length > 1) slots.Add(slot);
            bool towerRow = HullSectionConfig.GetTowers(hull).Length + (helper.AllowNoTower ? 1 : 0) > 1;
            if (slots.Count == 0 && !towerRow) return;

            GameObject groupPrefab = _pGroupPrefab.GetValue(pane) as GameObject;
            GameObject rowPrefab = _pRowPrefab.GetValue(pane) as GameObject;
            RectTransform scroll = _pScroll.GetValue(pane) as RectTransform;
            if (groupPrefab == null || rowPrefab == null || scroll == null) return;

            GameObject group = UnityEngine.Object.Instantiate(groupPrefab, scroll);
            group.name = "AndrakeHullSections";
            group.transform.SetAsFirstSibling();
            Accordion accordion = group.GetComponent<Accordion>();
            HeaderItem header = group.GetComponentInChildren<HeaderItem>();
            if (header != null) header.SetText(HeaderText.Localize());
            Transform content = accordion != null ? (Transform)accordion.Content : group.transform;

            foreach (HullSectionSlot slot in slots)
            {
                string key = HullSectionConfig.CurrentKey(config, slot);
                ModularHullPrimaryStructure piece = HullSectionConfig.GetSections(hull, slot).FirstOrDefault(x => x.Key == key);
                CreateRow(rowPrefab, content, pane, editorShip, SlotLabel(helper, slot),
                    PieceName(helper, key, piece != null ? piece.gameObject : null),
                    helper.FindInfo(key)?.Icon,
                    () => OpenPicker(pane, editorShip, slot));
            }

            if (towerRow)
            {
                string key = HullSectionConfig.CurrentTowerKey(config);
                ModularHullSecondaryStructure piece = HullSectionConfig.GetTowers(hull).FirstOrDefault(x => x.Key == key);
                CreateRow(rowPrefab, content, pane, editorShip, TowerLabelFor(helper),
                    key == null ? NoTowerName : PieceName(helper, key, piece != null ? piece.gameObject : null),
                    helper.FindInfo(key)?.Icon,
                    () => OpenTowerPicker(pane, editorShip));
            }
        }

        private static void CreateRow(GameObject rowPrefab, Transform parent, ShipEditorPane pane, EditorShipController ship,
            string slotLabel, string pieceName, Sprite icon, Action onClick)
        {
            GameObject holder = new GameObject("AndrakeHullSections_Holder");
            holder.SetActive(false);
            try
            {
                GameObject go = UnityEngine.Object.Instantiate(rowPrefab, holder.transform, false);
                go.name = "HullSectionRow";
                SocketItem vanilla = go.GetComponent<SocketItem>();

                Graphic bg = vanilla != null ? _sBg.GetValue(vanilla) as Graphic : null;
                Image iconImage = vanilla != null ? _sIcon.GetValue(vanilla) as Image : null;
                TextMeshProUGUI nameText = vanilla != null ? _sSocketName.GetValue(vanilla) as TextMeshProUGUI : null;
                TextMeshProUGUI valueText = vanilla != null ? _sComponentName.GetValue(vanilla) as TextMeshProUGUI : null;
                Sprite noImage = vanilla != null ? _sNoImage.GetValue(vanilla) as Sprite : null;
                TooltipTrigger tooltip = vanilla != null ? _sTooltip.GetValue(vanilla) as TooltipTrigger : null;
                RectTransform settings = vanilla != null ? _sSettings.GetValue(vanilla) as RectTransform : null;
                Color installed = vanilla != null ? ((GameColors.ColorName)_sInstalledColor.GetValue(vanilla)).GetColor() : Color.green;

                // Remove the socket script before it ever runs (object is inactive: no Awake yet).
                if (vanilla != null) UnityEngine.Object.DestroyImmediate(vanilla);

                if (settings != null) settings.gameObject.SetActive(false);
                if (nameText != null) nameText.text = slotLabel.Localize();
                if (valueText != null)
                {
                    valueText.text = pieceName.Localize();
                    valueText.color = Color.white;
                }
                if (bg != null) bg.color = installed;
                if (iconImage != null)
                {
                    iconImage.sprite = icon != null ? icon : noImage;
                    iconImage.color = icon != null ? Color.white : installed;
                }
                if (tooltip != null)
                {
                    string tip = "$ANDRAKE_HULLSECTIONS_ROWTIP|Click to choose this hull section.|".Localize();
                    tooltip.SetGetTextCallback(() => tip);
                }

                HullSectionRow rowScript = go.AddComponent<HullSectionRow>();
                rowScript.Init(onClick, HookButtons(go, rowScript.Click));

                go.transform.SetParent(parent, false);
            }
            finally
            {
                UnityEngine.Object.Destroy(holder);
            }
        }

        // Turns off the prefab's Inspector-wired click calls (they pointed at the removed vanilla script) and adds ours.
        // Returns true if a Button was found; otherwise the row uses IPointerClickHandler itself.
        private static bool HookButtons(GameObject go, UnityAction click)
        {
            Button[] buttons = go.GetComponentsInChildren<Button>(true);
            foreach (Button b in buttons)
            {
                for (int i = 0; i < b.onClick.GetPersistentEventCount(); i++)
                    b.onClick.SetPersistentListenerState(i, UnityEventCallState.Off);
            }
            // Explicit Unity null checks: GetComponent can return a "fake null" object, which ?? would not catch.
            Button main = go.GetComponent<Button>();
            if (main == null) main = buttons.Length > 0 ? buttons[0] : null;
            if (main == null) return false;
            main.onClick.AddListener(click);
            return true;
        }

        // ---------------------------------------------------------------- picker

        private static void OpenPicker(ShipEditorPane pane, EditorShipController ship, HullSectionSlot slot)
        {
            if (!StillCurrent(pane, ship, out RandomModularHull hull, out SelectableHullSections helper, out RandomModularHull.RandomHullConfiguration config)) return;
            string currentKey = HullSectionConfig.CurrentKey(config, slot);

            List<SelectableListItem> items = new List<SelectableListItem>();
            int initial = -1;
            foreach (ModularHullPrimaryStructure piece in HullSectionConfig.GetSections(hull, slot))
            {
                SelectableHullSections.PieceInfo info = helper.FindInfo(piece.Key);
                string name = PieceName(helper, piece.Key, piece.gameObject);
                string details = BuildDetails(info, HullSectionConfig.SocketSummary(piece), true);
                HullSectionListItem item = CreateListItem(pane, piece.Key, name, SlotLabel(helper, slot), details, info?.Icon, info?.Picture);
                if (item == null) continue;
                if (piece.Key == currentKey) initial = items.Count;
                items.Add(item);
            }

            OpenModal(SlotLabel(helper, slot), items, initial, selected =>
            {
                if (!(selected is HullSectionListItem pick) || pick.Key == currentKey) return;
                ModularHullPrimaryStructure prefab = HullSectionConfig.GetSections(hull, slot).FirstOrDefault(x => x.Key == pick.Key);
                if (prefab == null) return;
                Swap(pane, ship, HullSectionConfig.WithSection(config, slot, prefab));
            });
        }

        private static void OpenTowerPicker(ShipEditorPane pane, EditorShipController ship)
        {
            if (!StillCurrent(pane, ship, out RandomModularHull hull, out SelectableHullSections helper, out RandomModularHull.RandomHullConfiguration config)) return;
            string currentKey = HullSectionConfig.CurrentTowerKey(config);

            List<SelectableListItem> items = new List<SelectableListItem>();
            int initial = -1;
            if (helper.AllowNoTower)
            {
                HullSectionListItem none = CreateListItem(pane, null, NoTowerName, TowerLabelFor(helper),
                    "$ANDRAKE_HULLSECTIONS_NOTOWER_DESC|No separate tower.|", null, null);
                if (none != null)
                {
                    if (currentKey == null) initial = 0;
                    items.Add(none);
                }
            }
            foreach (ModularHullSecondaryStructure tower in HullSectionConfig.GetTowers(hull))
            {
                SelectableHullSections.PieceInfo info = helper.FindInfo(tower.Key);
                HullSectionListItem item = CreateListItem(pane, tower.Key, PieceName(helper, tower.Key, tower.gameObject), TowerLabelFor(helper),
                    BuildDetails(info, null, false), info?.Icon, info?.Picture);
                if (item == null) continue;
                if (tower.Key == currentKey) initial = items.Count;
                items.Add(item);
            }

            OpenModal(TowerLabelFor(helper), items, initial, selected =>
            {
                if (!(selected is HullSectionListItem pick) || pick.Key == currentKey) return;
                Swap(pane, ship, HullSectionConfig.WithTower(config, pick.Key, helper));
            });
        }

        private static void OpenModal(string title, List<SelectableListItem> items, int initial, Action<SelectableListItem> onConfirm)
        {
            if (items.Count == 0) return;
            ModalListSelectDetailed modal = MenuController.Instance.OpenMenu<ModalListSelectDetailed>("List Select Detailed");
            if (modal == null)
            {
                foreach (SelectableListItem i in items) if (i != null) UnityEngine.Object.Destroy(i.gameObject);
                return;
            }
            modal.Set(
                ("$ANDRAKE_HULLSECTIONS_PICKTITLE|Choose section|".Localize() + ": " + title.Localize()),
                "$ANDRAKE_HULLSECTIONS_CONFIRM|Install Section|".Localize(),
                items,
                selected =>
                {
                    try { onConfirm(selected); }
                    catch (Exception e) { Debug.LogError("[AndrakeHullSections] Section swap failed: " + e); }
                },
                null,
                initial,
                true); // destroyOnClear: our items are thrown away with the window
        }

        private static HullSectionListItem CreateListItem(ShipEditorPane pane, string key, string name, string subtitle,
            string details, Sprite icon, Sprite picture)
        {
            GameObject prefab = _pPalettePrefab.GetValue(pane) as GameObject;
            if (prefab == null) return null;

            GameObject holder = new GameObject("AndrakeHullSections_Holder");
            holder.SetActive(false);
            try
            {
                GameObject go = UnityEngine.Object.Instantiate(prefab, holder.transform, false);
                go.name = "HullSectionListItem";
                PaletteItem vanilla = go.GetComponent<PaletteItem>();
                if (vanilla == null) { UnityEngine.Object.DestroyImmediate(go); return null; }

                Image image = _iImage.GetValue(vanilla) as Image;
                TextMeshProUGUI nameText = _iName.GetValue(vanilla) as TextMeshProUGUI;
                TextMeshProUGUI count = _iCount.GetValue(vanilla) as TextMeshProUGUI;
                Image modBadge = _iModBadge.GetValue(vanilla) as Image;
                object effect = _lEffect.GetValue(vanilla);
                GameObject border = _lBorder.GetValue(vanilla) as GameObject;
                Selectable selectable = _lSelectable.GetValue(vanilla) as Selectable;
                object color = _lColor.GetValue(vanilla);

                UnityEngine.Object.DestroyImmediate(vanilla);

                HullSectionListItem item = go.AddComponent<HullSectionListItem>();
                _lEffect.SetValue(item, effect);
                _lBorder.SetValue(item, border);
                _lSelectable.SetValue(item, selectable);
                _lColor.SetValue(item, color);
                item.Set(key, name.Localize(), subtitle.Localize(), details.Localize(), picture);

                if (nameText != null) nameText.text = name.Localize();
                if (count != null) count.gameObject.SetActive(false);
                if (modBadge != null) modBadge.gameObject.SetActive(false);
                if (image != null)
                {
                    image.gameObject.SetActive(icon != null);
                    image.sprite = icon;
                }

                bool hasButton = HookButtons(go, item.Clicked);
                item.UseOwnClickHandler = !hasButton;

                go.transform.SetParent(null, false); // modal.Set -> Attach() parents it into the list
                return item;
            }
            finally
            {
                UnityEngine.Object.Destroy(holder);
            }
        }

        // ---------------------------------------------------------------- swap

        // Rebuilds the ship with the new layout: copy to XML, create the new ship, delete the old one, put the new one
        // back at the old fleet position, make it active. Fit, name, callsign, weapon groups come from the XML;
        // components on sockets that no longer exist are dropped by vanilla ("Socket with key ... not found").
        private static void Swap(ShipEditorPane pane, EditorShipController oldEditorShip, RandomModularHull.RandomHullConfiguration newConfig)
        {
            FleetCompositionSubmodeController comp = _pController.GetValue(pane) as FleetCompositionSubmodeController;
            FleetEditorController fleetCtrl = comp != null ? _eController.GetValue(comp) as FleetEditorController : null;
            Ship oldShip = oldEditorShip != null ? oldEditorShip.Ship : null;
            if (fleetCtrl == null || oldShip == null || fleetCtrl.Fleet == null) return;

            Fleet fleet = fleetCtrl.Fleet;
            int index = oldShip.IndexNumber;
            SerializedShip saved = oldShip.GetSerializable(false, false);
            saved.HullConfig = newConfig;

            Ship created = fleetCtrl.CreateNewShip(saved.HullType, saved);
            if (created == null)
            {
                Debug.LogError("[AndrakeHullSections] Could not create the rebuilt ship; old ship kept.");
                return;
            }

            EditorShipController createdEditor = created.GetComponent<EditorShipController>();

            // Same order as vanilla FleetCompositionSubmodeController.DeleteShip: delete first, then make the new ship
            // active, so OnActiveShipSet updates the fleet stats with only one copy of the ship in the fleet.
            oldShip.Hull.RemoveAllPaintableSegmentsFromBaker();
            if (fleetCtrl.DeleteShip(oldEditorShip) < 0)
                Debug.LogError("[AndrakeHullSections] Could not delete the old ship after the section swap.");

            List<Ship> order = fleet.FleetShips.ToList();
            order.Remove(created);
            order.Insert(Mathf.Clamp(index, 0, order.Count), created);
            fleet.ReorderShips(order);

            _eSetActiveShip.Invoke(comp, new object[] { createdEditor });

            FastNameplateBaker baker = SingletonMonobehaviour<FastNameplateBaker>.Instance;
            if (baker != null) baker.BakeAll();
            comp.FlashEventText("$ANDRAKE_HULLSECTIONS_SWAPPED|Hull section changed. Undo history for this ship was reset.|".Localize());
        }

        // ---------------------------------------------------------------- helpers

        private static bool StillCurrent(ShipEditorPane pane, EditorShipController ship, out RandomModularHull hull,
            out SelectableHullSections helper, out RandomModularHull.RandomHullConfiguration config)
        {
            hull = null; helper = null; config = null;
            if (pane == null || ship == null || !ReferenceEquals(_pCurrentShip.GetValue(pane), ship) || ship.Ship == null) return false;
            hull = ship.Ship.Hull as RandomModularHull;
            helper = hull != null ? hull.GetComponent<SelectableHullSections>() : null;
            config = hull != null ? hull.GetSerializedConfiguration() as RandomModularHull.RandomHullConfiguration : null;
            return hull != null && helper != null && config != null;
        }

        private static string BuildDetails(SelectableHullSections.PieceInfo info, string socketSummary, bool warnRefit)
        {
            List<string> parts = new List<string>();
            if (info != null && !string.IsNullOrEmpty(info.Description)) parts.Add(info.Description.TrimEnd());
            if (socketSummary != null) parts.Add("<b>$ANDRAKE_HULLSECTIONS_SOCKETS|Sockets|:</b>\n" + socketSummary);
            if (warnRefit) parts.Add("<i>$ANDRAKE_HULLSECTIONS_REFITWARN|Changing a section removes the components fitted in its sockets.|</i>");
            return string.Join("\n\n", parts);
        }

        private static string PieceName(SelectableHullSections helper, string key, GameObject piece)
        {
            SelectableHullSections.PieceInfo info = helper != null ? helper.FindInfo(key) : null;
            if (info != null && !string.IsNullOrEmpty(info.DisplayName)) return info.DisplayName;
            return piece != null ? piece.name : (key ?? "?");
        }

        private static string SlotLabel(SelectableHullSections helper, HullSectionSlot slot)
        {
            string custom = helper != null ? helper.GetSlotLabel(slot) : null;
            if (custom != null) return custom;
            switch (slot)
            {
                case HullSectionSlot.Bow: return "$ANDRAKE_HULLSECTIONS_BOW|Bow|";
                case HullSectionSlot.Core: return "$ANDRAKE_HULLSECTIONS_CORE|Core|";
                default: return "$ANDRAKE_HULLSECTIONS_STERN|Stern|";
            }
        }

        private const string TowerLabel = "$ANDRAKE_HULLSECTIONS_TOWER|Tower|";

        private static string TowerLabelFor(SelectableHullSections helper) => helper?.GetTowerLabel() ?? TowerLabel;
        private const string NoTowerName = "$ANDRAKE_HULLSECTIONS_NOTOWER|No Tower|";
    }

    // Row script on the copied SocketItem prefab. Only ever opens the section picker.
    public class HullSectionRow : MonoBehaviour, IPointerClickHandler
    {
        private Action _onClick;
        private bool _useOwnHandler;

        internal void Init(Action onClick, bool hasButton)
        {
            _onClick = onClick;
            _useOwnHandler = !hasButton;
        }

        internal void Click() => _onClick?.Invoke();

        public void OnPointerClick(PointerEventData eventData)
        {
            if (_useOwnHandler && eventData != null && eventData.button == PointerEventData.InputButton.Left) Click();
        }
    }

    // List entry in the picker window (copy of the PaletteItem prefab). Data is the piece key, never a HullComponent.
    public class HullSectionListItem : SelectableListItem, IPointerClickHandler
    {
        private string _key;
        private string _name;
        private string _subtitle;
        private string _details;
        private Sprite _picture;

        internal bool UseOwnClickHandler;

        public string Key => _key;

        public override object Data => this; // never a HullComponent

        public override string Name => _name;

        internal void Set(string key, string name, string subtitle, string details, Sprite picture)
        {
            _key = key;
            _name = name;
            _subtitle = subtitle;
            _details = details;
            _picture = picture;
        }

        public override void GetDetails(out string title, out string subtitle, out Sprite image, out string details)
        {
            title = _name;
            subtitle = _subtitle;
            image = _picture;
            details = _details;
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (!UseOwnClickHandler || eventData == null || _parentList == null) return;
            if (eventData.button == PointerEventData.InputButton.Left) Clicked();
            else if (eventData.button == PointerEventData.InputButton.Right) RightClicked();
        }
    }

    [HarmonyPatch(typeof(ShipEditorPane), nameof(ShipEditorPane.SetShip))]
    internal static class Patch_ShipEditorPane_SetShip
    {
        static void Postfix(ShipEditorPane __instance)
        {
            try
            {
                HullSectionsUI.Build(__instance);
            }
            catch (Exception e)
            {
                Debug.LogError("[AndrakeHullSections] Could not build the Hull Sections group: " + e);
            }
        }
    }
}
