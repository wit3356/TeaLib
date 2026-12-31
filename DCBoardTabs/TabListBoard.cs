// TabListBoard - a second, code-made damage control board for one ship: one row per part, one group shown at a time.
// It is a normal vanilla DamageControlBoard, so health colours, debuff icons, crews and repair priority clicks are vanilla.
// Rows are the game's own prefab (DamageControlBoardResources on the window).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Game.UI;
using Game.Units;
using Ships;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Utility.Localization;

namespace DCBoardTabs
{
    public class TabListBoard : DamageControlBoard
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly FieldInfo _displaysField = typeof(ShipStatusDisplay).GetField("__displays", Private);
        private static readonly FieldInfo _tokensField = typeof(DamageControlBoard).GetField("_teamTokens", Private);
        private static readonly FieldInfo _graphicField = typeof(ShipStatusDisplayPart).GetField("_graphic", Private);
        private static readonly FieldInfo _keysField = typeof(ShipStatusDisplayPart).GetField("_partKeys", Private);
        private static readonly FieldInfo _contentField = typeof(ShipStatusDetailGroup).GetField("_content", Private);

        internal static bool FieldsFound =>
            _displaysField != null && _displaysField.FieldType == typeof(List<ShipStatusDisplayPart>)
            && _tokensField != null && _tokensField.FieldType == typeof(List<DCTeamPiece>)
            && _graphicField != null && _graphicField.FieldType == typeof(Graphic)
            && _keysField != null && _keysField.FieldType == typeof(string[])
            && _contentField != null && _contentField.FieldType == typeof(RectTransform);

        private struct Line
        {
            public DCBoardFilters Group;
            public RectTransform Rect;
            public RectTransform RowArea;
        }

        private readonly List<Line> _lines = new List<Line>();

        public override void LinkShip(ShipController ship)
        {
            List<ShipStatusDisplayPart> boxes = new List<ShipStatusDisplayPart>();
            foreach (HullPart part in BySize(ship.Ship.Hull.AllParts.Values)) _lines.Add(MakeLine(part, boxes));
            // Vanilla's own search skips inactive objects, so hand it the boxes.
            _displaysField.SetValue(this, boxes);

            base.LinkShip(ship);

            foreach (Line line in _lines) FitRow(line.RowArea);
            CatchUp(ship);
        }

        // Vanilla makes its boards at the start of the match. This one is made on the first tab click, so bring it up to date.
        private void CatchUp(ShipController ship)
        {
            // Crews already lost: vanilla removes their icon at the moment they die, which we missed.
            List<DCTeamPiece> tokens = (List<DCTeamPiece>)_tokensField.GetValue(this);
            int i = 0;
            foreach (DamageControlTeam team in ship.DCDispatcher.AllTeams)    // same order as base.LinkShip made the icons
            {
                if (i < tokens.Count && team.IsDead && tokens[i] != null) Destroy(tokens[i].gameObject);
                i++;
            }

            // Repair priorities set earlier: rows only draw the frame when the record reports a change.
            foreach (DamagedPartRecord record in ship.DCDispatcher.DamagedParts) record.TriggerChanged();
        }

        // Shows one group and lays it out over the whole board. The other rows are parked, hidden, on their group's button,
        // so a crew leaving for another tab is seen moving towards that button.
        internal void ShowGroup(DCBoardFilters group, IReadOnlyDictionary<DCBoardFilters, Toggle> buttons)
        {
            int count = 0;
            foreach (Line line in _lines) if (line.Group == group) count++;
            TabLayout.Fit(count, out int columns, out int rows);

            int index = 0;
            foreach (Line line in _lines)
            {
                bool shown = line.Group == group;
                line.Rect.gameObject.SetActive(shown);
                if (shown)
                {
                    int column = index / rows, row = index % rows;
                    line.Rect.anchorMin = new Vector2((float)column / columns, 1f - (float)(row + 1) / rows);
                    line.Rect.anchorMax = new Vector2((float)(column + 1) / columns, 1f - (float)row / rows);
                    line.Rect.offsetMin = new Vector2(3f, 2f);
                    line.Rect.offsetMax = new Vector2(-3f, -2f);
                    index++;
                }
                else if (buttons.TryGetValue(line.Group, out Toggle button) && button != null)
                {
                    line.Rect.position = button.transform.position;
                }
            }
        }

        // Biggest first (component size, times the tiles it fills), then by name so equal parts stand together.
        // OrderBy keeps the hull's order for parts that are equal. Parts built into the hull have no size: last, by name.
        private static IEnumerable<HullPart> BySize(IEnumerable<HullPart> parts) =>
            parts.Where(part => part != null).OrderByDescending(Volume).ThenBy(SortName, StringComparer.Ordinal);

        // The shown name with numbers padded, so "Thruster 2" comes before "Thruster 10".
        private static string SortName(HullPart part) =>
            Regex.Replace(part.ShortUIName.Localize() ?? "", "[0-9]+", number => number.Value.PadLeft(6, '0'));

        private static int Volume(HullPart part) =>
            part is HullComponent component
                ? component.Size.x * component.Size.y * component.Size.z * Math.Max(1, component.TileSizeMultiplier)
                : 0;

        private Line MakeLine(HullPart part, List<ShipStatusDisplayPart> boxes)
        {
            RectTransform rect = MakeRect("Part", (RectTransform)transform);

            // Thin colour bar on the left = the vanilla status box; crew icons travel between these.
            RectTransform bar = MakeRect("Status", rect);
            bar.anchorMax = new Vector2(0f, 1f);
            bar.offsetMax = new Vector2(6f, 0f);

            RectTransform rowArea = MakeRect("Row", rect);
            rowArea.offsetMin = new Vector2(8f, 0f);
            ShipStatusDetailGroup group = rowArea.gameObject.AddComponent<ShipStatusDetailGroup>();
            _contentField.SetValue(group, rowArea);

            Image image = bar.gameObject.AddComponent<Image>();
            ShipStatusDisplayPart box = bar.gameObject.AddComponent<ShipStatusDisplayPart>();
            _graphicField.SetValue(box, image);
            _keysField.SetValue(box, new[] { part.PartKey });
            box.SetDetailBlock(group);
            boxes.Add(box);

            return new Line { Group = part.DCFilter, Rect = rect, RowArea = rowArea };
        }

        // Vanilla rows are 150 x 20. Stretch them to our line and let long names shrink.
        private static void FitRow(RectTransform area)
        {
            for (int i = 0; i < area.childCount; i++)
            {
                RectTransform row = area.GetChild(i) as RectTransform;
                if (row == null) continue;
                Stretch(row);
                foreach (TextMeshProUGUI text in row.GetComponentsInChildren<TextMeshProUGUI>(true))
                {
                    text.fontSizeMax = Mathf.Min(text.fontSize, 20f);
                    text.fontSizeMin = 8f;
                    text.enableAutoSizing = true;
                }
            }
        }

        private static RectTransform MakeRect(string name, RectTransform parent)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            RectTransform rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            Stretch(rect);
            return rect;
        }

        internal static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
        }
    }
}
