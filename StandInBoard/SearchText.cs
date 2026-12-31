// SearchText - text matching for the search field. Case, spaces and dashes don't matter: "mk65" finds "Mk-65 Cannon".

using System;
using System.Collections.Generic;
using System.Text;

namespace StandInBoard
{
    public static class SearchText
    {
        // Splits what was typed into words; all of them must be found. Empty list = no search.
        public static List<string> Words(string typed)
        {
            List<string> words = new List<string>();
            if (string.IsNullOrEmpty(typed)) return words;
            foreach (string raw in typed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string word = Simplify(raw);
                if (word.Length > 0) words.Add(word);
            }
            return words;
        }

        public static bool Matches(string name, List<string> words)
        {
            string simple = Simplify(name);
            foreach (string word in words)
                if (simple.IndexOf(word, StringComparison.Ordinal) < 0) return false;
            return true;
        }

        private static string Simplify(string text)
        {
            StringBuilder result = new StringBuilder();
            foreach (char c in text ?? "")
                if (char.IsLetterOrDigit(c)) result.Append(char.ToLowerInvariant(c));
            return result.ToString();
        }
    }
}
