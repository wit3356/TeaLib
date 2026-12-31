// BoardSearch - the text field left of the Mounts button. Parts whose name matches stay bright, all others go dark.
// Only there while a stand-in board (or one of its tabs) is shown; StandInTabs switches it on and off.
//
// Dimming uses CanvasGroups, so it never fights with the health colours that vanilla keeps updating.
// While typing, vanilla's UIKeyboardBlocker (the one the chat uses) keeps the game's hotkeys quiet.

using System;
using System.Collections.Generic;
using System.Reflection;
using Game;
using Game.UI;
using Ships;
using TMPro;
using UI;
using UnityEngine;
using UnityEngine.UI;
using Utility;
using Utility.Localization;

namespace StandInBoard
{
    public class BoardSearch : MonoBehaviour
    {
        private const float DarkAlpha = 0.15f;
        private const float Width = 190f;
        private const float Gap = 10f;
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly FieldInfo _rowPart = typeof(ShipStatusDetailPart).GetField("_part", Private);
        private static readonly FieldInfo _boxParts = typeof(ShipStatusDisplayPart).GetField("_parts", Private);

        internal event Action Changed;

        private TMP_InputField _input;
        private List<string> _words = new List<string>();
        private bool _wasTyping;
        private bool _chatWasOpen;

        internal static bool FieldsFound =>
            _rowPart != null && _rowPart.FieldType == typeof(HullPart)
            && _boxParts != null && _boxParts.FieldType == typeof(List<HullPart>);

        // Makes the field next to the given button, in the free space between the window title and the buttons.
        internal static BoardSearch Create(Toggle firstButton)
        {
            RectTransform button = (RectTransform)firstButton.transform;
            TextMeshProUGUI buttonText = firstButton.GetComponentInChildren<TextMeshProUGUI>(true);

            GameObject go = new GameObject("Part Search", typeof(RectTransform));
            go.SetActive(false);    // vanilla input fields need their text parts before they wake up
            go.layer = button.gameObject.layer;
            RectTransform rect = (RectTransform)go.transform;
            rect.SetParent(button.parent, false);
            rect.anchorMin = button.anchorMin;
            rect.anchorMax = button.anchorMax;
            rect.pivot = new Vector2(1f, button.pivot.y);
            rect.sizeDelta = new Vector2(Width, button.sizeDelta.y);
            rect.anchoredPosition = button.anchoredPosition - new Vector2(button.sizeDelta.x * button.pivot.x + Gap, 0f);
            go.AddComponent<LayoutElement>().ignoreLayout = true;

            Image back = go.AddComponent<Image>();
            back.color = new Color(0.12f, 0.12f, 0.12f, 1f);

            RectTransform area = Child("Text Area", rect);
            area.offsetMin = new Vector2(8f, 2f);
            area.offsetMax = new Vector2(-8f, -2f);
            area.gameObject.AddComponent<RectMask2D>();

            TextMeshProUGUI hint = Text("Placeholder", area, buttonText);
            hint.color = GameColors.ColorName.Gray.GetColor();
            hint.text = "$STANDIN_SEARCH|Search parts|".Localize();
            TextMeshProUGUI text = Text("Text", area, buttonText);
            text.color = GameColors.ColorName.LightGray.GetColor();
            text.richText = false;

            TMP_InputField input = go.AddComponent<TMP_InputField>();
            input.targetGraphic = back;
            input.textViewport = area;
            input.textComponent = text;
            input.placeholder = hint;
            if (buttonText != null) input.fontAsset = buttonText.font;
            input.pointSize = 18f;
            input.lineType = TMP_InputField.LineType.SingleLine;
            input.characterLimit = 40;
            input.richText = false;
            input.restoreOriginalTextOnEscape = false;
            input.customCaretColor = true;
            input.caretColor = Color.white;

            UIKeyboardBlocker blocker = go.AddComponent<UIKeyboardBlocker>();
            input.onSelect.AddListener(blocker.OnSelected);
            input.onDeselect.AddListener(blocker.OnDeselected);
            input.onEndEdit.AddListener(blocker.OnDeselected);

            BoardSearch search = go.AddComponent<BoardSearch>();
            search._input = input;
            input.onValueChanged.AddListener(search.HandleTyped);
            go.SetActive(true);
            return search;
        }

        private void HandleTyped(string typed)
        {
            _words = SearchText.Words(typed);
            Changed?.Invoke();
        }

        // Vanilla's chat key also works while another field has focus. If typing here opened the chat, close it and go on.
        private void LateUpdate()
        {
            ChatWindow chat = SkirmishGameManager.Instance != null && SkirmishGameManager.Instance.UI != null
                ? SkirmishGameManager.Instance.UI.Chat : null;
            bool chatOpen = chat != null && chat.IsOpen;
            if (_wasTyping && chatOpen && !_chatWasOpen)
            {
                chat.Close();
                chatOpen = chat.IsOpen;
                if (!Input.GetKey(KeyCode.Return) && !Input.GetKey(KeyCode.KeypadEnter))
                {
                    _input.onFocusSelectAll = false;
                    _input.ActivateInputField();
                }
            }
            _wasTyping = _input.isFocused;
            _chatWasOpen = chatOpen;
        }

        // Hidden for ships with a board of their own.
        private void OnDisable()
        {
            _wasTyping = false;
        }

        // Bright for matching parts, dark for the rest; everything bright when nothing is typed.
        internal void Apply(DamageControlBoard board)
        {
            if (board == null) return;
            foreach (ShipStatusDetailPart row in board.GetComponentsInChildren<ShipStatusDetailPart>(true))
                SetBright(row.gameObject, IsMatch((HullPart)_rowPart.GetValue(row)));

            foreach (ShipStatusDisplayPart box in board.GetComponentsInChildren<ShipStatusDisplayPart>(true))
            {
                bool match = _words.Count == 0;
                foreach (HullPart part in (List<HullPart>)_boxParts.GetValue(box)) match |= IsMatch(part);
                SetBright(box.gameObject, match);
            }
        }

        private bool IsMatch(HullPart part)
        {
            if (_words.Count == 0) return true;
            if (part == null) return false;
            string name = part is HullComponent component ? component.ComponentName : part.UIName;
            return SearchText.Matches($"{name.Localize()} {part.ShortUIName.Localize()}", _words);
        }

        private static void SetBright(GameObject go, bool bright)
        {
            if (!go.TryGetComponent(out CanvasGroup group))
            {
                if (bright) return;
                group = go.AddComponent<CanvasGroup>();
            }
            group.alpha = bright ? 1f : DarkAlpha;
        }

        private static RectTransform Child(string name, RectTransform parent)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            RectTransform rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            TabListBoard.Stretch(rect);
            return rect;
        }

        private static TextMeshProUGUI Text(string name, RectTransform parent, TextMeshProUGUI style)
        {
            TextMeshProUGUI text = Child(name, parent).gameObject.AddComponent<TextMeshProUGUI>();
            if (style != null) text.font = style.font;
            text.fontSize = 18f;
            text.enableWordWrapping = false;
            text.alignment = TextAlignmentOptions.MidlineLeft;
            text.raycastTarget = false;
            return text;
        }
    }
}
