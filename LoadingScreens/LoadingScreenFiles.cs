// LoadingScreenFiles - reads the "LoadingScreens" folder next to the DLL.
// Read again every time a loading screen opens, so files can be changed while the game is running.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AndrakeLoadingScreens
{
    public static class LoadingScreenFiles
    {
        private static string _root = "";

        public static void SetFolder(string dllPath)
        {
            _root = Path.Combine(Path.GetDirectoryName(dllPath) ?? "", "LoadingScreens");
        }

        public static List<string> ListPictures(out bool replace)
        {
            replace = IsReplace("pictures");
            string folder = Path.Combine(_root, "Pictures");
            if (!Directory.Exists(folder)) return new List<string>();
            return Directory.GetFiles(folder)
                .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<string> ReadTips(out bool replace)
        {
            replace = IsReplace("tips");
            return ReadLines("tips.txt");
        }

        public static string Describe()
        {
            int pictures = ListPictures(out bool replacePictures).Count;
            int tips = ReadTips(out bool replaceTips).Count;
            return $"Pictures: {pictures} ({(replacePictures ? "replace" : "add")}), tips: {tips} ({(replaceTips ? "replace" : "add")}). Folder: {_root}";
        }

        /// <summary>"name = replace" in settings.txt. Anything else, or no file, means add.</summary>
        private static bool IsReplace(string name)
        {
            foreach (string line in ReadLines("settings.txt"))
            {
                string[] parts = line.Split('=');
                if (parts.Length == 2 && parts[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return parts[1].Trim().Equals("replace", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        private static List<string> ReadLines(string file)
        {
            string path = Path.Combine(_root, file);
            if (!File.Exists(path)) return new List<string>();
            return File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#').ToList();
        }
    }
}
