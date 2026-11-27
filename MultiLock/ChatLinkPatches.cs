using System;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UI;

namespace MultiLock.Client
{
    /// <summary>
    /// Makes track links work in SYSTEM chat lines (our officer reports).
    ///
    /// Vanilla ChatWindow only creates track links in player lines, but hover/click works on any line that has a
    /// &lt;link&gt;. After a hover, ChatWindow.ClearHighlightedTrackLink rebuilds the line in PLAYER format
    /// ("{Preamble} &lt;noparse&gt;{Message}&lt;/noparse&gt;"), which would show our markup as raw text and drop the
    /// "SYSTEM:" formatting. This prefix rebuilds system lines in their own format instead.
    ///
    /// Vanilla system lines never contain links (they can't be hovered), so vanilla behaviour is unchanged.
    /// </summary>
    internal static class ChatLinkPatches
    {
        private static readonly FieldInfo CurrentLineField = AccessTools.Field(typeof(ChatWindow), "_currentHoveredLinkLine");
        private static readonly FieldInfo CurrentTnField = AccessTools.Field(typeof(ChatWindow), "_currentHoveredTN");
        private static readonly FieldInfo CurrentLinkIdField = AccessTools.Field(typeof(ChatWindow), "_currentHoveredLinkID");

        // ChatWindow.ClearHighlightedTrackLink()
        public static bool ClearHighlightedTrackLink_Prefix(ChatWindow __instance)
        {
            try
            {
                object line = CurrentLineField?.GetValue(__instance);
                if (line == null)
                    return true;

                Traverse t = Traverse.Create(line);
                string preamble = t.Field("Preamble").GetValue<string>();
                string message = t.Field("Message").GetValue<string>();
                TextMeshProUGUI text = t.Field("Text").GetValue<TextMeshProUGUI>();
                if (text == null || preamble == null)
                    return true;

                string systemStart = "<b>" + preamble + ":</b>";
                if (text.text == null || !text.text.StartsWith(systemStart, StringComparison.Ordinal))
                    return true; // player line: vanilla

                text.text = $"{systemStart} {message}";
                CurrentLineField.SetValue(__instance, null);
                CurrentTnField?.SetValue(__instance, null);
                CurrentLinkIdField?.SetValue(__instance, null);
                return false;
            }
            catch (Exception e)
            {
                MLLog.Verbose("Chat link fix failed: " + e.Message);
                return true;
            }
        }
    }
}
