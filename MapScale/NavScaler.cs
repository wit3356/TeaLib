// NavScaler - multiplies the coordinates in vanilla's two pathfinding files (Octree tree and graph, both XML text).
//
// Vanilla reads them as whole numbers. All numbers of one map are multiples of a common step (15 to 100 units), so the step
// is replaced by a new whole step: 30 -> 60 doubles everything without any rounding, and boxes keep touching each other.

using System;
using System.Text;

namespace MapScale
{
    public static class NavScaler
    {
        public struct Result
        {
            public string Tree;
            public string Graph;
            public float Factor; // the factor really used
        }

        // <x>..</x>, <y>..</y>, <z>..</z>, <Radius>..</Radius>
        private static readonly string[] TreeMarks = { "<x>", "<y>", "<z>", "<Radius>" };
        // x=".." y=".." z=".." on <vertex>
        private static readonly string[] GraphMarks = { " x=\"", " y=\"", " z=\"" };

        public static Result Scale(string tree, string graph, float wanted)
        {
            int step = 0;
            Walk(tree, TreeMarks, null, v => { step = Gcd(step, v); return v; });
            Walk(graph, GraphMarks, null, v => { step = Gcd(step, v); return v; });
            if (step == 0)
                throw new FormatException("MapScale: no coordinates in the pathfinding data.");

            int newStep = (int)Math.Round((double)step * wanted);
            float factor = (float)newStep / step;
            if (Math.Abs(factor / wanted - 1f) > 0.05f)
                throw new FormatException($"MapScale: pathfinding step {step} is too fine to scale by {wanted}.");

            return new Result
            {
                Tree = Rewrite(tree, TreeMarks, step, newStep),
                Graph = Rewrite(graph, GraphMarks, step, newStep),
                Factor = factor
            };
        }

        private static string Rewrite(string text, string[] marks, int step, int newStep)
        {
            StringBuilder sb = new StringBuilder(text.Length + text.Length / 8);
            Walk(text, marks, sb, v => checked(v / step * newStep));
            return sb.ToString();
        }

        private static int Gcd(int a, int b)
        {
            a = Math.Abs(a);
            b = Math.Abs(b);
            while (b != 0)
            {
                int t = a % b;
                a = b;
                b = t;
            }
            return a;
        }

        // Calls change() for every whole number that follows one of the marks; copies the text with the results into output.
        private static void Walk(string text, string[] marks, StringBuilder output, Func<int, int> change)
        {
            char first = marks[0][0]; // all marks of a set start with the same character
            int copied = 0;
            int pos = 0;
            while ((pos = text.IndexOf(first, pos)) >= 0)
            {
                int start = -1;
                foreach (string mark in marks)
                {
                    if (string.CompareOrdinal(text, pos, mark, 0, mark.Length) == 0)
                    {
                        start = pos + mark.Length;
                        break;
                    }
                }
                if (start < 0)
                {
                    pos++;
                    continue;
                }

                int end = start;
                bool negative = end < text.Length && text[end] == '-';
                if (negative) end++;
                int digits = end;
                int value = 0;
                while (end < text.Length && text[end] >= '0' && text[end] <= '9')
                    value = checked(value * 10 + (text[end++] - '0'));
                if (end == digits || end >= text.Length || (text[end] != '<' && text[end] != '"'))
                    throw new FormatException("MapScale: unexpected pathfinding data near position " + pos);

                int changed = change(negative ? -value : value);
                if (output != null)
                {
                    output.Append(text, copied, start - copied).Append(changed);
                    copied = end;
                }
                pos = end;
            }
            output?.Append(text, copied, text.Length - copied);
        }
    }
}
