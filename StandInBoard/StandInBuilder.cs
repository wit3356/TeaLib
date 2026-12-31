// StandInBuilder - makes the boxes of the stand-in boards in code. No Unity prefabs or pictures are needed:
// component rows, crew tokens and filter buttons are the game's own (DamageControlBoardResources on the board window).
//
// A box is a vanilla ShipStatusDisplayPart holding one part key, so colours, filters, flashing and clicks are vanilla.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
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
    internal static class StandInBuilder
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly FieldInfo _displays = typeof(ShipStatusDisplay).GetField("__displays", Private);
        private static readonly FieldInfo _graphic = typeof(ShipStatusDisplayPart).GetField("_graphic", Private);
        private static readonly FieldInfo _partKeys = typeof(ShipStatusDisplayPart).GetField("_partKeys", Private);
        private static readonly FieldInfo _tooltip = typeof(ShipStatusDisplayPart).GetField("_tooltip", Private);
        private static readonly FieldInfo _content = typeof(ShipStatusDetailGroup).GetField("_content", Private);

        // Group order on both boards.
        private static readonly DCBoardFilters[] _groups =
            { DCBoardFilters.Mounts, DCBoardFilters.Compartments, DCBoardFilters.Modules, DCBoardFilters.Basic };
        private static readonly string[] _titles =
        {
            "$STANDIN_MOUNTS|Mounts|", "$STANDIN_COMPARTMENTS|Compartments|",
            "$STANDIN_MODULES|Modules|", "$STANDIN_OTHER|Other|"
        };

        public static bool FieldsFound =>
            _displays != null && _displays.FieldType == typeof(List<ShipStatusDisplayPart>)
            && _graphic != null && _graphic.FieldType == typeof(Graphic)
            && _partKeys != null && _partKeys.FieldType == typeof(string[])
            && _tooltip != null && _tooltip.FieldType == typeof(TooltipTrigger)
            && _content != null && _content.FieldType == typeof(RectTransform);

        // Vanilla would look for boxes in the children on first use. We hand it the list instead, because that search
        // skips inactive objects and the boards are built while hidden.
        public static void SetDisplays(ShipStatusDisplay board, List<ShipStatusDisplayPart> boxes)
        {
            _displays.SetValue(board, boxes);
        }

        // Big board: titles plus one line per part. Returns the areas where vanilla will place the component rows.
        public static List<RectTransform> BuildList(RectTransform board, HullParts parts, List<ShipStatusDisplayPart> boxes)
        {
            List<RectTransform> rowAreas = new List<RectTransform>();
            StandInLayout.List(parts.GroupSizes, out int columns, out int rows, out StandInLayout.Cell[] headers, out List<StandInLayout.Cell> cells);

            TMP_FontAsset font = FindFont(board);
            StandInTitles titles = board.gameObject.AddComponent<StandInTitles>();    // one text size for all titles
            for (int g = 0; g < _groups.Length; g++)
            {
                if (parts.GroupSizes[g] == 0) continue;
                RectTransform title = MakeCell("Title", board, headers[g], columns, rows, 2f, 1f);
                TextMeshProUGUI text = title.gameObject.AddComponent<TextMeshProUGUI>();
                if (font != null) text.font = font;
                text.color = GameColors.ColorName.Orange.GetColor();
                text.enableWordWrapping = false;
                text.fontStyle = FontStyles.Bold;
                text.alignment = TextAlignmentOptions.BottomLeft;
                text.raycastTarget = false;
                text.text = $"{_titles[g].Localize()} ({parts.GroupSizes[g]})";
                titles.Add(text);
            }

            for (int i = 0; i < parts.Ordered.Count; i++)
            {
                RectTransform line = MakeCell("Part", board, cells[i], columns, rows, 2f, 1f);

                // Thin colour bar on the left = the vanilla status box. Crew icons travel between these.
                RectTransform bar = MakeRect("Status", line, new Vector2(0f, 0f), new Vector2(0f, 1f));
                bar.offsetMin = Vector2.zero;
                bar.offsetMax = new Vector2(6f, 0f);

                RectTransform rowArea = MakeRect("Row", line, Vector2.zero, Vector2.one);
                rowArea.offsetMin = new Vector2(8f, 0f);
                rowArea.offsetMax = Vector2.zero;
                ShipStatusDetailGroup group = rowArea.gameObject.AddComponent<ShipStatusDetailGroup>();
                _content.SetValue(group, rowArea);

                ShipStatusDisplayPart box = MakeBox(bar, parts.Ordered[i]);
                box.SetDetailBlock(group);
                boxes.Add(box);
                rowAreas.Add(rowArea);
            }
            return rowAreas;
        }

        // Vanilla rows have a fixed 150 x 20 size. Stretch them to our line and let long names shrink.
        public static void FitRows(List<RectTransform> rowAreas)
        {
            foreach (RectTransform area in rowAreas)
            {
                for (int i = 0; i < area.childCount; i++)
                {
                    RectTransform row = area.GetChild(i) as RectTransform;
                    if (row == null) continue;
                    row.anchorMin = Vector2.zero;
                    row.anchorMax = Vector2.one;
                    row.offsetMin = Vector2.zero;
                    row.offsetMax = Vector2.zero;
                    foreach (TextMeshProUGUI text in row.GetComponentsInChildren<TextMeshProUGUI>(true))
                    {
                        text.fontSizeMax = Mathf.Min(text.fontSize, 18f);
                        text.fontSizeMin = 8f;
                        text.enableAutoSizing = true;
                    }
                }
            }
        }

        // Small panel: one coloured box per part, with the part's name and health as a tooltip.
        public static void BuildGrid(RectTransform board, HullParts parts, List<ShipStatusDisplayPart> boxes)
        {
            StandInLayout.Grid(parts.Ordered.Count, 2f, out int columns, out int rows);    // the panel is 2:1
            for (int i = 0; i < parts.Ordered.Count; i++)
            {
                HullPart part = parts.Ordered[i];
                StandInLayout.Cell cell = new StandInLayout.Cell { Column = i % columns, Row = i / columns };
                RectTransform rect = MakeCell("Part", board, cell, columns, rows, 1f, 1f);
                ShipStatusDisplayPart box = MakeBox(rect, part);

                TooltipTrigger tooltip = rect.gameObject.AddComponent<TooltipTrigger>();
                tooltip.SetGetTextCallback(() => part == null ? "" : $"{part.UIName} ({Mathf.Round(part.HealthPercentage * 100f)}%)");
                _tooltip.SetValue(box, tooltip);
                boxes.Add(box);
            }
        }

        // Biggest first (component size, times the tiles it fills), then by name so equal parts stand together.
        // OrderBy keeps the hull's order for parts that are equal. Parts built into the hull have no size: last, by name.
        public static IEnumerable<HullPart> BySize(IEnumerable<HullPart> parts) =>
            parts.Where(part => part != null).OrderByDescending(Volume).ThenBy(SortName, StringComparer.Ordinal);

        // The shown name with numbers padded, so "Thruster 2" comes before "Thruster 10".
        private static string SortName(HullPart part) =>
            Regex.Replace(part.ShortUIName.Localize() ?? "", "[0-9]+", number => number.Value.PadLeft(6, '0'));

        private static int Volume(HullPart part) =>
            part is HullComponent component
                ? component.Size.x * component.Size.y * component.Size.z * Math.Max(1, component.TileSizeMultiplier)
                : 0;

        private static ShipStatusDisplayPart MakeBox(RectTransform rect, HullPart part)
        {
            Image image = rect.gameObject.AddComponent<Image>();
            ShipStatusDisplayPart box = rect.gameObject.AddComponent<ShipStatusDisplayPart>();
            _graphic.SetValue(box, image);
            _partKeys.SetValue(box, new[] { part.PartKey });
            return box;
        }

        private static RectTransform MakeCell(string name, RectTransform parent, StandInLayout.Cell cell, int columns, int rows, float gapX, float gapY)
        {
            RectTransform rect = MakeRect(name, parent,
                new Vector2((float)cell.Column / columns, 1f - (float)(cell.Row + 1) / rows),
                new Vector2((float)(cell.Column + 1) / columns, 1f - (float)cell.Row / rows));
            rect.offsetMin = new Vector2(gapX, gapY);
            rect.offsetMax = new Vector2(-gapX, -gapY);
            return rect;
        }

        private static RectTransform MakeRect(string name, RectTransform parent, Vector2 anchorMin, Vector2 anchorMax)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            RectTransform rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            return rect;
        }

        private static TMP_FontAsset FindFont(RectTransform board)
        {
            DamageControlBoardResources resources = board.parent != null ? board.parent.GetComponent<DamageControlBoardResources>() : null;
            if (resources == null || resources.DetailPrefab == null) return null;
            TextMeshProUGUI text = resources.DetailPrefab.GetComponentInChildren<TextMeshProUGUI>(true);
            return text != null ? text.font : null;
        }

        // Parts of one ship sorted into the board's groups. Biggest first inside a group.
        internal class HullParts
        {
            public readonly List<HullPart> Ordered = new List<HullPart>();
            public readonly int[] GroupSizes = new int[_groups.Length];

            public HullParts(BaseHull hull)
            {
                List<HullPart> sorted = BySize(hull.AllParts.Values).ToList();
                for (int g = 0; g < _groups.Length; g++)
                {
                    foreach (HullPart part in sorted)
                    {
                        if (part.DCFilter != _groups[g]) continue;
                        Ordered.Add(part);
                        GroupSizes[g]++;
                    }
                }
            }
        }
    }
}
