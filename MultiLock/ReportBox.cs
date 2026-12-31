using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Game;
using Game.Sensors;
using Game.UI;
using Game.Units;
using HarmonyLib;
using Networking;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Utility.Localization;
using UI;

namespace MultiLock.Client
{
    /// <summary>
    /// Officer report box: a few lines just above the action bar (ShipInfoBar._orderList), fading out.
    /// Built at runtime (no prefab, no bundle): one TextMeshProUGUI under the HUD's root canvas, using the game's
    /// own font. Position follows the action bar's RectTransform every frame, so resolution, aspect ratio and
    /// UI scale are already applied by Unity. Falls back to a fixed screen position if the bar isn't found.
    ///
    /// Track numbers are links (same look as chat track links): click = HumanSkirmishPlayer.HookTrack, the same
    /// function a chat track link uses (camera moves to the track and highlights it).
    /// Ship names are links too: click = HumanSkirmishPlayer.Select(ship, doubleClick), the same call the fleet
    /// list makes (select; double-click on the selected ship = camera tracks it).
    ///
    /// The last MaxLines reports are kept after they fade. Hovering the box area (even fully faded) shows them
    /// again; they stay while hovered, then hold and fade as usual. A faded box doesn't block mouse clicks.
    /// Lines older than one normal display (HoldTime + FadeTime) are drawn as "old": half brightness and their
    /// age in grey, e.g. "(3m ago)", so they stand apart from new reports.
    /// </summary>
    internal sealed class ReportBox : MonoBehaviour
    {
        private const int MaxLines = 4;
        private const float HoldTime = 8f;
        private const float FadeTime = 2f;
        private const float LineSpacing = 1.25f;
        private const string LinkColor = "E04B00";   // vanilla chat track-link colour
        private const string TextColor = "E6E6E6";
        private const string ShipColor = "4CD94C";
        private const string AgeColor = "8C8C8C";
        private const float OldBrightness = 0.5f;

        private static ReportBox _instance;
        private static bool _warnedFallback;
        private static float _nextCreateTry;

        private static readonly FieldInfo OrderListField = AccessTools.Field(typeof(ShipInfoBar), "_orderList");
        private static readonly FieldInfo NameTextField = AccessTools.Field(typeof(ShipInfoBar), "_shipNameText");
        private static readonly FieldInfo SpeedTextField = AccessTools.Field(typeof(ShipInfoBar), "_speedText");
        private static readonly FieldInfo ChatWindowField = AccessTools.Field(typeof(ChatService), "_window");
        private static readonly FieldInfo TrackLinkHandlerField = AccessTools.Field(typeof(ChatWindow), "_onTrackLinkClicked");

        private const float DoubleClickTime = 0.5f;

        private sealed class Line
        {
            public ShipController Ship;
            public string ShipName;
            public string Before;   // text before the track number
            public TrackIdentifier TrackId;
            public ushort Track;
            public string After;    // text after the track number
            public float Time;
            public int Id;          // unique per report, so a replaced line changes the signature
        }

        private readonly List<Line> _lines = new List<Line>();
        private RectTransform _rect;
        private TextMeshProUGUI _text;
        private Canvas _canvas;
        private ShipInfoBar _infoBar;
        private RectTransform _anchor;
        private string _hoveredLink;
        private int _hoveredIndex = -1;
        private string _lastBuilt;

        // Allocation-free per frame: corners buffer and string builder are reused; the rich text is rebuilt only
        // when what it shows changes (line set, alpha step, hover, age label), checked through a cheap signature.
        private readonly Vector3[] _corners = new Vector3[4];
        private readonly StringBuilder _sb = new StringBuilder(512);
        private int _lastSignature = int.MinValue;
        private float _textWidth;
        private static int _nextLineId;
        private float _hoverRef = float.MinValue; // last time the mouse was over the box (restarts hold + fade)
        private ShipController _lastClickedShip;
        private float _lastShipClickTime = float.MinValue;

        /// <summary>Adds a report line. Creates the box on first use (needs the HUD to exist).</summary>
        public static void Add(ShipController ship, string before, TrackIdentifier trackId, string after)
        {
            ReportBox box = GetOrCreate();
            if (box == null)
                return;

            box._lines.Add(new Line
            {
                Ship = ship,
                ShipName = ship != null ? ship.ShipName : "?",
                Before = before,
                TrackId = trackId,
                Track = trackId.ID,
                After = after,
                Time = Time.unscaledTime,
                Id = ++_nextLineId,
            });
            while (box._lines.Count > MaxLines)
                box._lines.RemoveAt(0);
        }

        private static ReportBox GetOrCreate()
        {
            if (_instance != null)
                return _instance;

            float now = Time.unscaledTime;
            if (now < _nextCreateTry)
                return null;
            _nextCreateTry = now + 2f;

            try
            {
                ShipInfoBar bar = UnityEngine.Object.FindObjectOfType<ShipInfoBar>(true);
                if (bar == null)
                    return null; // no HUD (menu, dedicated server)

                Canvas[] canvases = bar.GetComponentsInParent<Canvas>(true);
                if (canvases == null || canvases.Length == 0)
                    return null;
                Canvas canvas = canvases[canvases.Length - 1].rootCanvas;

                var go = new GameObject("MultiLock Report Box", typeof(RectTransform));
                go.transform.SetParent(canvas.transform, false);
                go.layer = canvas.gameObject.layer;

                ReportBox box = go.AddComponent<ReportBox>();
                box.Setup(bar, canvas);
                _instance = box;
                return box;
            }
            catch (Exception e)
            {
                MLLog.Warn("Report box could not be created: " + e.Message);
                return null;
            }
        }

        private void Setup(ShipInfoBar bar, Canvas canvas)
        {
            _infoBar = bar;
            _canvas = canvas;
            _rect = (RectTransform)transform;
            _rect.pivot = Vector2.zero;
            _rect.anchorMin = Vector2.zero;
            _rect.anchorMax = Vector2.zero;

            // Own sub-canvas + raycaster: the event system then knows the mouse is over UI, so the game's
            // world-click handling (select / deselect on mouse up) skips clicks on the box.
            Canvas sub = gameObject.AddComponent<Canvas>();
            sub.overrideSorting = false;
            gameObject.AddComponent<GraphicRaycaster>();

            _text = gameObject.AddComponent<TextMeshProUGUI>();
            _text.richText = true;
            _text.alignment = TextAlignmentOptions.BottomLeft;
            // One line per report, whatever the action bar's width (UI mods may make it narrow).
            // The box rectangle is widened to the text in Place(), so hover and clicks cover the whole line.
            _text.enableWordWrapping = false;
            _text.overflowMode = TextOverflowModes.Overflow;
            _text.raycastTarget = false;

            // Match the game's HUD font and size.
            TextMeshProUGUI style = SpeedTextField?.GetValue(bar) as TextMeshProUGUI
                                    ?? NameTextField?.GetValue(bar) as TextMeshProUGUI;
            if (style != null)
            {
                _text.font = style.font;
                _text.fontSharedMaterial = style.fontSharedMaterial;
                _text.fontSize = style.fontSize;
            }
            else
            {
                _text.fontSize = 18f;
            }

            Component orderList = OrderListField?.GetValue(bar) as Component;
            _anchor = orderList != null ? orderList.transform as RectTransform : null;
            if (_anchor == null)
                MLLog.Warn("Report box: action bar not found, using a fixed screen position.");
        }

        private void LateUpdate()
        {
            if (_text == null)
                return;

            float now = Time.unscaledTime;

            if (_lines.Count == 0)
            {
                if (_lastBuilt != "")
                {
                    _text.text = "";
                    _lastBuilt = "";
                    _textWidth = 0f;
                }
                _lastSignature = int.MinValue;
                _text.raycastTarget = false;
                _hoveredLink = null;
                _hoveredIndex = -1;
                return;
            }

            Place();

            // Hovering the box area (even when faded) brings the lines back and keeps them up.
            Camera cam = _canvas != null && _canvas.renderMode != RenderMode.ScreenSpaceOverlay ? _canvas.worldCamera : null;
            if (RectTransformUtility.RectangleContainsScreenPoint(_rect, Input.mousePosition, cam))
                _hoverRef = now;

            bool anyVisible = false;
            foreach (Line l in _lines)
            {
                if (Alpha(l, now) > 0f)
                {
                    anyVisible = true;
                    break;
                }
            }

            // Only catch the mouse while something is visible.
            _text.raycastTarget = anyVisible;
            if (anyVisible)
            {
                HandleMouse(cam);
            }
            else
            {
                _hoveredLink = null;
                _hoveredIndex = -1;
            }

            // Rebuild the text only when what it shows changed (no string work while lines just sit there).
            int signature = anyVisible ? Signature(now) : 0;
            if (signature != _lastSignature)
            {
                _lastSignature = signature;
                string built = anyVisible ? Build(now) : "";
                if (built != _lastBuilt)
                {
                    _text.text = built;
                    _lastBuilt = built;
                    // Width of the text (no wrapping), measured once per change; the rectangle (hover + clicks) covers it.
                    _textWidth = built.Length == 0 ? 0f : _text.preferredWidth + 8f;
                }
            }
        }

        private void Place()
        {
            float scale = _canvas != null ? _canvas.transform.lossyScale.x : 1f;
            if (scale <= 0f)
                scale = 1f;

            float lineHeight = _text.fontSize * LineSpacing;
            float height = lineHeight * _lines.Count;

            float textWidth = _textWidth;

            if (_anchor != null)
            {
                // Top edge of the action bar, in world space (already includes resolution and UI scale).
                Vector3[] corners = _corners;
                _anchor.GetWorldCorners(corners); // 0 bottom-left, 1 top-left, 2 top-right, 3 bottom-right
                float width = (corners[2] - corners[1]).magnitude / scale;
                Vector3 up = _anchor.up;
                transform.position = corners[1] + up * (4f * scale);
                transform.rotation = _anchor.rotation;
                _rect.sizeDelta = new Vector2(Mathf.Max(width, 300f, textWidth), height);
            }
            else
            {
                if (!_warnedFallback)
                {
                    _warnedFallback = true;
                    MLLog.Info("Report box uses the fallback position.");
                }

                // Fallback: bottom middle-right of the screen, above where the action bar normally is.
                var screen = new Vector3(Screen.width * 0.465f, Screen.height * 0.21f, 0f);
                if (_canvas != null && _canvas.renderMode != RenderMode.ScreenSpaceOverlay && _canvas.worldCamera != null)
                {
                    RectTransformUtility.ScreenPointToWorldPointInRectangle((RectTransform)_canvas.transform, screen, _canvas.worldCamera, out Vector3 world);
                    transform.position = world;
                }
                else
                {
                    transform.position = screen;
                }
                _rect.sizeDelta = new Vector2(Mathf.Max(Screen.width * 0.28f / scale, textWidth), height);
            }
        }

        private void HandleMouse(Camera cam)
        {
            int index = TMP_TextUtilities.FindIntersectingLink(_text, Input.mousePosition, cam);
            if (index < 0 || index >= _text.textInfo.linkCount)
            {
                _hoveredLink = null;
                _hoveredIndex = -1;
                return;
            }

            // GetLinkID allocates a string: only when the hovered link changes. Link order in the text is fixed
            // (s0, t0, s1, t1, ...), so an index always maps to the same ID.
            if (index != _hoveredIndex || _hoveredLink == null)
            {
                _hoveredIndex = index;
                _hoveredLink = _text.textInfo.linkInfo[index].GetLinkID();
            }
            // React on mouse UP, in LateUpdate: runs after the game's own click handling of this frame
            // (which selects whatever is hovered in the world on mouse up), so our selection is the last word.
            if (!Input.GetMouseButtonUp(0) || string.IsNullOrEmpty(_hoveredLink) || _hoveredLink.Length < 2)
                return;

            // Link IDs: "t<line>" = track number, "s<line>" = ship name.
            if (!int.TryParse(_hoveredLink.Substring(1), out int lineIndex) || lineIndex < 0 || lineIndex >= _lines.Count)
                return;

            Line line = _lines[lineIndex];
            if (_hoveredLink[0] == 't')
                OnTrackClicked(line);
            else if (_hoveredLink[0] == 's')
                OnShipClicked(line);
        }

        private static void OnTrackClicked(Line line)
        {
            try
            {
                HumanSkirmishPlayer player = SkirmishGameManager.Instance?.SkirmishLocalPlayer;
                if (player != null)
                {
                    player.HookTrack(line.TrackId);
                    return;
                }

                // Fallback: the chat window's track-link handler (same thing).
                ChatService chat = LockReports.Chat;
                ChatWindow window = chat != null ? ChatWindowField?.GetValue(chat) as ChatWindow : null;
                var handler = window != null ? TrackLinkHandlerField?.GetValue(window) as ChatWindow.TrackLinkSelected : null;
                handler?.Invoke(line.Track);
            }
            catch (Exception e)
            {
                MLLog.Verbose("Report box track click failed: " + e.Message);
            }
        }

        private void OnShipClicked(Line line)
        {
            try
            {
                if (line.Ship == null || line.Ship.IsEliminated)
                    return;

                HumanSkirmishPlayer player = SkirmishGameManager.Instance?.SkirmishLocalPlayer;
                if (player == null)
                    return;

                float now = Time.unscaledTime;
                bool doubleClick = line.Ship == _lastClickedShip && now - _lastShipClickTime <= DoubleClickTime;
                _lastClickedShip = line.Ship;
                _lastShipClickTime = doubleClick ? float.MinValue : now;

                // Same as the fleet list: select; double-click on the selected ship makes the camera track it.
                player.Select(line.Ship, doubleClick);
            }
            catch (Exception e)
            {
                MLLog.Verbose("Report box ship click failed: " + e.Message);
            }
        }

        /// <summary>Cheap hash of everything Build() shows: lines, alpha steps, hover, age labels.</summary>
        private int Signature(float now)
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + _lines.Count;
                h = h * 31 + (_hoveredLink != null ? _hoveredLink.GetHashCode() : 0);
                for (int i = 0; i < _lines.Count; i++)
                {
                    Line l = _lines[i];
                    float age = now - l.Time;
                    bool old = age > HoldTime + FadeTime;
                    float alpha = Alpha(l, now) * (old ? OldBrightness : 1f);
                    h = h * 31 + l.Id;
                    h = h * 31 + (int)(alpha * 255f);
                    h = h * 31 + (old ? AgeKey(age) : -1);
                }
                return h;
            }
        }

        /// <summary>Changes exactly when the FormatAge label changes.</summary>
        private static int AgeKey(float seconds)
        {
            if (seconds < 60f)
                return (int)seconds;
            if (seconds < 3600f)
                return 1000 + (int)(seconds / 60f);
            return 100000 + (int)(seconds / 3600f);
        }

        private string Build(float now)
        {
            StringBuilder sb = _sb;
            sb.Clear();
            for (int i = 0; i < _lines.Count; i++)
            {
                Line l = _lines[i];
                bool old = now - l.Time > HoldTime + FadeTime; // already shown once and faded
                float alpha = Alpha(l, now) * (old ? OldBrightness : 1f);
                string a = ((int)(alpha * 255f)).ToString("X2");
                string id = l.Track.ToString();
                string trackLink = "t" + i;
                string shipLink = "s" + i;
                bool hovered = _hoveredLink == trackLink;
                bool shipHovered = _hoveredLink == shipLink;

                if (i > 0)
                    sb.Append('\n');

                // Ship name link (select the ship); highlighted while hovered.
                sb.Append("<link=\"").Append(shipLink).Append("\"><b>");
                if (shipHovered)
                    sb.Append("<mark=#").Append(ShipColor).Append("><color=black>").Append(Escape(l.ShipName)).Append("</color></mark>");
                else
                    sb.Append("<color=#").Append(ShipColor).Append(a).Append('>').Append(Escape(l.ShipName)).Append("</color>");
                sb.Append("</b></link>");
                sb.Append("<color=#").Append(TextColor).Append(a).Append(">: ").Append(Escape(l.Before)).Append("</color>");

                // Track link: exactly the vanilla chat track-link markup (font + colour), and the vanilla hover
                // highlight (orange mark, black number) so the number stays readable while hovered.
                sb.Append("<b><font=\"BOMBARD_ SDF\"><link=\"").Append(trackLink).Append("\">");
                if (hovered)
                    sb.Append("<mark=#").Append(LinkColor).Append("><color=black>").Append(id).Append("</color></mark>");
                else
                    sb.Append("<color=#").Append(LinkColor).Append(a).Append('>').Append(id).Append("</color>");
                sb.Append("</link></font></b>");

                sb.Append("<color=#").Append(TextColor).Append(a).Append('>').Append(Escape(l.After)).Append("</color>");

                if (old)
                    sb.Append("<color=#").Append(AgeColor).Append(a).Append("> (").Append(FormatAge(now - l.Time)).Append(")</color>");
            }
            return sb.ToString();
        }

        private static string FormatAge(float seconds)
        {
            if (seconds < 60f)
                return "$MULTILOCK_AGO_SECONDS|{n}s ago|".Localize(("n", (int)seconds));
            if (seconds < 3600f)
                return "$MULTILOCK_AGO_MINUTES|{n}m ago|".Localize(("n", (int)(seconds / 60f)));
            return "$MULTILOCK_AGO_HOURS|{n}h ago|".Localize(("n", (int)(seconds / 3600f)));
        }

        /// <summary>1 while new or recently hovered, then fades out over FadeTime.</summary>
        private float Alpha(Line l, float now)
        {
            float start = Mathf.Max(l.Time, _hoverRef);
            float age = now - start;
            return age <= HoldTime ? 1f : Mathf.Clamp01(1f - (age - HoldTime) / FadeTime);
        }

        private static string Escape(string s)
        {
            // Ship names come from players: keep them from being read as rich text.
            return string.IsNullOrEmpty(s) ? "" : s.Replace("<", "<​");
        }

        private void OnDestroy()
        {
            if (_instance == this)
                _instance = null;
        }
    }
}
