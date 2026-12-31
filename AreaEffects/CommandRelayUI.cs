// CommandRelayUI.cs - fleet editor menu of the command relay: one short row per slot, click a row to pick a buff.
//
// The look comes from vanilla's slot hangar panel (Large Mounted Hangar): its panel and row prefabs are copied once,
// the vanilla scripts on the copies are replaced by ours and the rows are made shorter. Vanilla's own prefabs are not
// touched. The copies live on a hidden object and are only made when a relay is opened in the fleet editor, so never
// on a dedicated server.

#nullable enable

using System.Collections.Generic;
using System.Reflection;
using FleetEditor;
using FleetEditor.FleetCompHistory;
using HarmonyLib;
using Ships;
using TMPro;
using UI;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using Utility;

namespace CommandRelays
{
    internal static class CommandRelayTemplates
    {
        // Vanilla row: 80 high, 70 icon box, text size 20.
        private const float RowHeight = 44f;
        private const float IconSize = 36f;
        private const float FontSize = 16f;

        private static readonly FieldInfo? _paneSlotHangar = AccessTools.Field(typeof(ShipEditorPane), "_panelSlotHangar");
        private static readonly FieldInfo? _hangarContent = AccessTools.Field(typeof(SettingsSlotHangar), "_content");
        private static readonly FieldInfo? _hangarSlotPrefab = AccessTools.Field(typeof(SettingsSlotHangar), "_slotPrefab");
        private static readonly FieldInfo? _hangarListPrefab = AccessTools.Field(typeof(SettingsHangarBase), "_listPrefab");
        private static readonly FieldInfo? _slotButton = AccessTools.Field(typeof(HangarSlotItem), "_selectButton");
        private static readonly FieldInfo? _slotImage = AccessTools.Field(typeof(HangarSlotItem), "_buttonImage");
        private static readonly FieldInfo? _slotEmptySprite = AccessTools.Field(typeof(HangarSlotItem), "_emptySprite");
        private static readonly FieldInfo? _slotText = AccessTools.Field(typeof(HangarSlotItem), "_nameText");

        private static GameObject? _holder;
        private static GameObject? _panel;

        public static GameObject? Row { get; private set; }
        public static GameObject? ListItem { get; private set; }

        public static MethodInfo? PatchTarget => AccessTools.Method(typeof(ShipEditorPane), nameof(ShipEditorPane.GetSettingsPanelPrefab), new[] { typeof(SettingsPanelTypes) });

        /// <summary>False if a vanilla member this menu needs is gone (game update).</summary>
        public static bool MembersFound =>
            _paneSlotHangar != null && _hangarContent != null && _hangarSlotPrefab != null && _hangarListPrefab != null &&
            _slotButton != null && _slotImage != null && _slotEmptySprite != null && _slotText != null &&
            CommandRelayComponent.FireSocketsChanged != null;

        // Harmony postfix on ShipEditorPane.GetSettingsPanelPrefab.
        internal static void GetSettingsPanelPrefabPostfix(ShipEditorPane __instance, SettingsPanelTypes panelType, ref GameObject? __result)
        {
            if (panelType != CommandRelayComponent.PanelType)
            {
                return;
            }
            if (_panel == null || Row == null || ListItem == null)
            {
                Build(__instance);
            }
            __result = _panel;
        }

        private static void Build(ShipEditorPane pane)
        {
            if (_holder != null)
            {
                Object.Destroy(_holder);
            }
            _panel = null;
            Row = null;

            SettingsSlotHangar? hangar = _paneSlotHangar!.GetValue(pane) as SettingsSlotHangar;
            GameObject? slotPrefab = hangar != null ? _hangarSlotPrefab!.GetValue(hangar) as GameObject : null;
            ListItem = hangar != null ? _hangarListPrefab!.GetValue(hangar) as GameObject : null;
            if (hangar == null || slotPrefab == null || ListItem == null)
            {
                Debug.LogError("[CommandRelay] Vanilla slot hangar menu not found; the relay has no slot menu.");
                return;
            }

            // Inactive holder: nothing on the copies runs.
            _holder = new GameObject("CommandRelay UI Templates");
            _holder.SetActive(false);
            Object.DontDestroyOnLoad(_holder);

            GameObject panel = Object.Instantiate(hangar.gameObject, _holder.transform);
            panel.name = "Component Settings - Command Relay";
            SettingsSlotHangar oldPanel = panel.GetComponent<SettingsSlotHangar>();
            RectTransform content = (RectTransform)_hangarContent!.GetValue(oldPanel);
            Object.DestroyImmediate(oldPanel);
            panel.AddComponent<CommandRelayPanel>().Content = content;

            GameObject row = Object.Instantiate(slotPrefab, _holder.transform);
            row.name = "Command Relay Slot";
            HangarSlotItem oldRow = row.GetComponent<HangarSlotItem>();
            Button button = (Button)_slotButton!.GetValue(oldRow);
            Image image = (Image)_slotImage!.GetValue(oldRow);
            Sprite empty = (Sprite)_slotEmptySprite!.GetValue(oldRow);
            TextMeshProUGUI text = (TextMeshProUGUI)_slotText!.GetValue(oldRow);

            // Switch off only the call to the vanilla row; the click sound on the same button stays.
            for (int i = 0; i < button.onClick.GetPersistentEventCount(); i++)
            {
                if (button.onClick.GetPersistentTarget(i) == oldRow)
                {
                    button.onClick.SetPersistentListenerState(i, UnityEventCallState.Off);
                }
            }
            Object.DestroyImmediate(oldRow);

            LayoutElement rowLayout = row.GetComponent<LayoutElement>();
            if (rowLayout != null)
            {
                rowLayout.minHeight = RowHeight;
            }
            LayoutElement iconLayout = button.GetComponent<LayoutElement>();
            if (iconLayout != null)
            {
                iconLayout.minWidth = iconLayout.preferredWidth = IconSize;
                iconLayout.minHeight = iconLayout.preferredHeight = IconSize;
            }
            text.fontSize = FontSize;
            image.preserveAspect = true;

            CommandRelaySlotRow newRow = row.AddComponent<CommandRelaySlotRow>();
            newRow.SelectButton = button;
            newRow.IconImage = image;
            newRow.EmptySprite = empty;
            newRow.NameText = text;

            _panel = panel;
            Row = row;
        }
    }

    /// <summary>The list of slot rows under the relay in the ship's mount list.</summary>
    public class CommandRelayPanel : SettingsPanel
    {
        public RectTransform? Content;

        private readonly List<CommandRelaySlotRow> _rows = new List<CommandRelaySlotRow>();
        private CommandRelayComponent? _relay;

        public override void Set(EditorShipController ship, HullSocket socket, HullComponent component)
        {
            base.Set(ship, socket, component);
            Clear();
            _relay = component as CommandRelayComponent;
            if (_relay == null || CommandRelayTemplates.Row == null)
            {
                return;
            }
            for (int i = 0; i < _relay.SlotCount; i++)
            {
                CommandRelaySlotRow row = ObjectPooler.Instance.GetNextOrNew<CommandRelaySlotRow>(CommandRelayTemplates.Row, Content);
                row.Set(this, i);
                _rows.Add(row);
            }
            _relay.OnPicksChanged += Refresh; // also covers undo, paste and fleet loading
            Refresh();
        }

        public override void OnRepooled()
        {
            Clear();
            base.OnRepooled();
        }

        private void OnDestroy()
        {
            if (_relay != null)
            {
                _relay.OnPicksChanged -= Refresh;
            }
        }

        private void Clear()
        {
            if (!ReferenceEquals(_relay, null))
            {
                _relay.OnPicksChanged -= Refresh;
                _relay = null;
            }
            foreach (CommandRelaySlotRow row in _rows)
            {
                if (row != null)
                {
                    row.RepoolSelf();
                }
            }
            _rows.Clear();
        }

        private void Refresh()
        {
            if (_relay == null)
            {
                return;
            }
            for (int i = 0; i < _rows.Count; i++)
            {
                _rows[i].Show(_relay.GetPick(i));
            }
        }

        internal void OpenPicker(int slot)
        {
            CommandRelayComponent? relay = _relay;
            if (relay == null || CommandRelayTemplates.ListItem == null)
            {
                return;
            }
            HullSocket socket = _socket;
            EditorShipController editor = _editor;
            int current = relay.GetPickId(slot);
            int selected = 0;

            List<SelectableListItem> items = new List<SelectableListItem>();
            DoubleTextIconListItem none = Object.Instantiate(CommandRelayTemplates.ListItem).GetComponent<DoubleTextIconListItem>();
            none.Set(CommandRelaySlotRow.EmptyText, "", "", null);
            items.Add(none);

            // With repeats off, buffs already in another slot are left out.
            foreach (RelayBuff buff in relay.Buffs)
            {
                if (!relay.CanPick(slot, buff.Id))
                {
                    continue;
                }
                if (buff.Id == current)
                {
                    selected = items.Count;
                }
                DoubleTextIconListItem item = Object.Instantiate(CommandRelayTemplates.ListItem).GetComponent<DoubleTextIconListItem>();
                item.Set(buff.Icon, buff.Title, CostText(buff), null, buff);
                item.SetDetailsCallback(GetBuffDetails);
                items.Add(item);
            }

            MenuController.Instance.OpenMenu<ModalListSelectDetailed>("List Select Detailed").Set(
                "$AREAEFFECTS_RELAY_SELECT|Select Buff|",
                "$UI_BUTTON_CONFIRM",
                items,
                chosen =>
                {
                    RelayBuff? buff = chosen != null ? chosen.Data as RelayBuff : null;
                    int id = buff != null ? buff.Id : 0;
                    if (relay == null || id == current)
                    {
                        return;
                    }
                    relay.EditorSetPick(slot, id);
                    editor.RecordHistoryEvent(new ChangeRelayBuffEvent(socket, slot, current, id));
                },
                null,
                selected);
        }

        internal static string CostText(RelayBuff buff) => $"{buff.PointCost} $GEN_POINTS_ABBREV";

        private static void GetBuffDetails(object subject, out string? title, out string? subtitle, out Sprite? image, out string? details)
        {
            RelayBuff? buff = subject as RelayBuff;
            title = buff != null ? buff.Title : null;
            subtitle = buff != null ? CostText(buff) : null;
            image = null; // the icon is already in the list; the big picture area would only stretch it
            details = buff != null ? buff.GetDetails() : null;
        }
    }

    /// <summary>One slot row: icon box and buff name, or "- - - EMPTY - - -".</summary>
    public class CommandRelaySlotRow : Poolable
    {
        internal const string EmptyText = "- - - $UI_FLTED_SOCKET_EMPTY - - -"; // as in vanilla's hangar rows

        public Button? SelectButton;
        public Image? IconImage;
        public Sprite? EmptySprite;
        public TextMeshProUGUI? NameText;

        private CommandRelayPanel? _parent;
        private int _slot;
        private bool _listening;

        internal void Set(CommandRelayPanel parent, int slot)
        {
            _parent = parent;
            _slot = slot;
            // Not in Awake: vanilla fills the panel while it is still hidden, before Awake runs.
            if (!_listening)
            {
                _listening = true;
                SelectButton!.onClick.AddListener(Clicked);
            }
        }

        public override void OnRepooled()
        {
            _parent = null;
            base.OnRepooled();
        }

        private void Clicked()
        {
            if (_parent != null)
            {
                _parent.OpenPicker(_slot);
            }
        }

        internal void Show(RelayBuff? buff)
        {
            if (buff != null)
            {
                NameText!.text = buff.PointCost != 0 ? $"{buff.Title} <size=13><color=grey>({CommandRelayPanel.CostText(buff)})</color></size>" : buff.Title;
                NameText.color = Color.white;
                IconImage!.sprite = buff.Icon != null ? buff.Icon : EmptySprite;
            }
            else
            {
                NameText!.text = EmptyText;
                NameText.color = GameColors.Red;
                IconImage!.sprite = EmptySprite;
            }
        }
    }

    /// <summary>Undo/redo of one slot change. Looks the relay up through its socket, as vanilla does.</summary>
    public class ChangeRelayBuffEvent : FleetCompositionHistoryEvent
    {
        private readonly HullSocket _socket;
        private readonly int _slot;
        private readonly int _oldId;
        private readonly int _newId;

        public override string EventName => "$AREAEFFECTS_RELAY_CHANGE|Change relay buff|";

        public ChangeRelayBuffEvent(HullSocket socket, int slot, int oldId, int newId)
        {
            _socket = socket;
            _slot = slot;
            _oldId = oldId;
            _newId = newId;
        }

        public override void Undo() => Apply(_oldId);

        public override void Redo() => Apply(_newId);

        private void Apply(int id)
        {
            if (_socket != null && _socket.Component is CommandRelayComponent relay)
            {
                relay.EditorSetPick(_slot, id);
            }
        }
    }
}
