// StandInLayout - pure maths for the stand-in boards: which column and row each entry gets.
// Works in fractions of the board, so it fits any container size and any number of parts.

using System;
using System.Collections.Generic;

namespace StandInBoard
{
    public static class StandInLayout
    {
        public const int ComfortRows = 22;     // about 28 px per row in the skirmish board window
        public const int MinColumns = 4;
        public const int MaxColumns = 8;       // about 157 px per column in the skirmish board window

        public struct Cell
        {
            public int Column;
            public int Row;
        }

        // groupSizes = number of parts per group (empty groups allowed, they get no header).
        // headers[g] = cell of the group's title, parts = one cell per part in group order.
        public static void List(IReadOnlyList<int> groupSizes, out int columns, out int rows, out Cell[] headers, out List<Cell> parts)
        {
            for (columns = MinColumns; columns <= MaxColumns; columns++)
            {
                if (Flow(groupSizes, ComfortRows, out headers, out parts) <= columns)
                {
                    rows = ComfortRows;
                    return;
                }
            }

            // More parts than fit at the comfortable size: keep the widest column count and make the rows thinner.
            columns = MaxColumns;
            rows = ComfortRows + 1;
            while (Flow(groupSizes, rows, out headers, out parts) > columns) rows++;
        }

        // Fills columns top to bottom, left to right. Returns the number of columns used.
        private static int Flow(IReadOnlyList<int> groupSizes, int rows, out Cell[] headers, out List<Cell> parts)
        {
            headers = new Cell[groupSizes.Count];
            parts = new List<Cell>();
            int column = 0, row = 0;
            for (int g = 0; g < groupSizes.Count; g++)
            {
                if (groupSizes[g] <= 0) continue;
                if (row > 0 && row + 2 > rows) { column++; row = 0; }    // no title alone at the bottom
                headers[g] = new Cell { Column = column, Row = row++ };
                for (int i = 0; i < groupSizes[g]; i++)
                {
                    if (row >= rows) { column++; row = 0; }
                    parts.Add(new Cell { Column = column, Row = row++ });
                }
            }
            return column + (row > 0 ? 1 : 0);
        }

        // Square boxes in a panel that is 'aspect' times wider than high. Few parts don't become giant boxes.
        public static void Grid(int count, float aspect, out int columns, out int rows)
        {
            rows = 4;
            columns = (int)Math.Floor(rows * aspect);
            while (columns * rows < count)
            {
                rows++;
                columns = (int)Math.Floor(rows * aspect);
            }
        }
    }
}
