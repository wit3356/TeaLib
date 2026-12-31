// TabLayout - pure maths: how many columns and rows a tab needs for its parts.

using System;

namespace StandInBoard
{
    public static class TabLayout
    {
        public const int MinColumns = 3;
        public const int MaxColumns = 8;       // about 157 px per column in the board window
        public const int ComfortRows = 18;     // about 35 px per row in the board window

        public static void Fit(int count, out int columns, out int rows)
        {
            columns = Math.Min(MaxColumns, Math.Max(MinColumns, CeilDiv(count, ComfortRows)));
            rows = Math.Max(ComfortRows, CeilDiv(count, columns));    // very many parts: thinner rows
        }

        private static int CeilDiv(int a, int b) => (a + b - 1) / b;
    }
}
