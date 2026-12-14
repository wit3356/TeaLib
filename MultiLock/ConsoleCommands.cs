using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace MultiLock
{
    /// <summary>
    /// Quantum Console commands (game console, F2):
    ///   multilock_key          -> show current key and its source
    ///   multilock_key F7       -> set key (saved in PlayerPrefs)
    ///   multilock_key reset    -> clear player setting (back to cfg / default)
    ///
    /// Quantum Console captures its assembly list once at startup (before mods load), so it never scans
    /// this DLL. TryRegister() calls its private LoadCommandsFromType(Type) via reflection, which reads the
    /// [Command] attributes below and adds them through the public TryAddCommand.
    /// It re-checks now and then, in case the console rebuilt its table (forceReload clears it).
    /// </summary>
    public static class ConsoleCommands
    {
        private const string CommandName = "multilock_key";
        private const float RecheckInterval = 10f;

        private static Type _processor;
        private static MethodInfo _loadCommandsFromType;
        private static MethodInfo _getAllCommands;
        private static object _commandTable;
        private static bool _gaveUp;
        private static bool _apiResolved;
        private static bool _apiMissing;
        private static float _nextCheck;

        // ------------------------------------------------------------------ help
        // multilock_help / multilock / multilock help        -> overview
        // multilock key | lines | reports                     -> one topic

        [QFSW.QC.Command("multilock_help")]
        public static string Help() => HelpText(null);

        [QFSW.QC.Command("multilock")]
        public static string HelpShort() => HelpText(null);

        [QFSW.QC.Command("multilock")]
        public static string HelpTopic(string topic) => HelpText(topic);

        private static string HelpText(string topic)
        {
            string t = topic?.Trim().ToLowerInvariant() ?? "";
            switch (t)
            {
                case "key":
                case "keys":
                case "hotkey":
                    return HelpKey();
                case "lines":
                case "line":
                    return HelpLines();
                case "reports":
                case "report":
                    return HelpReports();
                case "":
                case "help":
                case "all":
                    return $"MultiLock {typeof(ConsoleCommands).Assembly.GetName().Version} (build {EntryPoint.BuildTag}) - commands:\n"
                           + HelpKey() + "\n" + HelpLines() + "\n" + HelpReports()
                           + "\nAll settings are saved and override MultiLock.cfg. Topics: multilock key | lines | reports";
                default:
                    return $"Unknown topic '{topic}'. Use: multilock key | lines | reports (or multilock_help for all).";
            }
        }

        private static string HelpKey()
        {
            return "HOTKEY (now: " + Settings.DropOldestKey + ")\n"
                   + "  key = drop oldest lock | Shift+key = drop all | Ctrl+key = radar off + drop all (jammers stay on)\n"
                   + "  multilock_key              show key\n"
                   + "  multilock_key F1           set key (Unity key name: F7, BackQuote, Backslash, Keypad5...)\n"
                   + "  multilock_key reset        back to cfg / default\n"
                   + "RADAR-OFF KEY (now: " + Settings.DescribeRadarKey() + ") = same as Ctrl+key, on its own key\n"
                   + "  multilock_key_radar        show\n"
                   + "  multilock_key_radar F8     set key | off = disable | reset = back to cfg / default (F3)";
        }

        // multilock_key_radar            -> show
        // multilock_key_radar F8/off/reset
        [QFSW.QC.Command("multilock_key_radar")]
        public static string ShowRadarKey()
        {
            return $"MultiLock radar-off key: {Settings.DescribeRadarKey()} (from {Settings.RadarKeySource}). Same as Ctrl+{Settings.DropOldestKey}: radar off + drop all locks.";
        }

        [QFSW.QC.Command("multilock_key_radar")]
        public static string SetRadarKey(string key)
        {
            Settings.SetPlayerRadarKey(key, out string message);
            return message;
        }

        private static string HelpLines()
        {
            return "LOCK LINES (now: " + Settings.DescribeLines() + ")\n"
                   + "  multilock_lines                     show\n"
                   + "  multilock_lines 0.5                 waiting-lock line opacity 0..1 (0 = hidden)\n"
                   + "  multilock_lines_color #4080FF       waiting-lock line colour (or: vanilla)\n"
                   + "  multilock_lines_cantlock #FF8000 0.6   can't-lock (jammed) line colour [+ opacity] (or: off)\n"
                   + "  multilock_lines reset               reset all line settings";
        }

        private static string HelpReports()
        {
            return "OFFICER REPORTS (now: " + Settings.DescribeReports() + ")\n"
                   + "  multilock_reports                   show\n"
                   + "  multilock_reports box|chat|both|off where reports appear (box = above the action bar)\n"
                   + "  multilock_reports_all on|off        'Lock achieved' for every lock (on) or only after 'Unable to lock' (off)\n"
                   + "  multilock_reports reset             back to cfg / default (also resets _all)\n"
                   + "  Click a track number = camera to track | click ship name = select, double-click = centre";
        }

        [QFSW.QC.Command(CommandName)]
        public static string ShowKey()
        {
            return $"MultiLock drop-oldest key: {Settings.DropOldestKey} (from {Settings.KeySource}). Shift+key drops all locks, Ctrl+key turns radar off and drops all locks.";
        }

        [QFSW.QC.Command(CommandName)]
        public static string SetKey(string key)
        {
            if (key != null && key.Trim().Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                Settings.ResetPlayerKey();
                return $"MultiLock key reset. Now: {Settings.DropOldestKey} (from {Settings.KeySource}).";
            }

            Settings.SetPlayerKey(key, out string message);
            return message;
        }

        // multilock_lines            -> show waiting-lock line settings
        // multilock_lines 0.5        -> opacity of lines for locks waiting for a radar (0..1, saved)
        // multilock_lines reset      -> back to cfg / default (opacity and colour)
        [QFSW.QC.Command("multilock_lines")]
        public static string ShowLines()
        {
            return $"MultiLock lock lines: {Settings.DescribeLines()} (from {Settings.LineSource}).";
        }

        [QFSW.QC.Command("multilock_lines")]
        public static string SetLines(string opacity)
        {
            if (opacity != null && opacity.Trim().Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                Settings.ResetPlayerLines();
                return $"MultiLock lock lines reset. Now: {Settings.DescribeLines()} (from {Settings.LineSource}).";
            }

            Settings.SetPlayerLineOpacity(opacity, out string message);
            return message;
        }

        // multilock_lines_color #4080FF / vanilla
        [QFSW.QC.Command("multilock_lines_color")]
        public static string SetLinesColor(string color)
        {
            Settings.SetPlayerLineColor(color, out string message);
            return message;
        }

        // multilock_reports            -> show
        // multilock_reports box/chat/both/off/reset
        [QFSW.QC.Command("multilock_reports")]
        public static string ShowReports()
        {
            return $"MultiLock lock reports: {Settings.DescribeReports()} (from {Settings.ReportsSource}).";
        }

        [QFSW.QC.Command("multilock_reports")]
        public static string SetReports(string mode)
        {
            Settings.SetPlayerReports(mode, out string message);
            return message;
        }

        // multilock_reports_all on/off/reset  -> "Lock achieved" for every lock, or only after "Unable to lock"
        [QFSW.QC.Command("multilock_reports_all")]
        public static string SetReportAll(string value)
        {
            Settings.SetPlayerReportAll(value, out string message);
            return message;
        }

        // multilock_lines_cantlock #FF8000 [0.6] / off
        // Lines of locks a radar is aimed at but can't lock (jamming / stealth / blocked line of sight).
        [QFSW.QC.Command("multilock_lines_cantlock")]
        public static string SetCantLock(string color)
        {
            Settings.SetPlayerCantLock(color, null, out string message);
            return message;
        }

        [QFSW.QC.Command("multilock_lines_cantlock")]
        public static string SetCantLock(string color, string opacity)
        {
            Settings.SetPlayerCantLock(color, opacity, out string message);
            return message;
        }

        /// <summary>Registers the commands if they are not in the console table. Throttled; safe to call often.</summary>
        public static void TryRegister(bool force = false)
        {
            if (_apiMissing || _gaveUp)
                return;

            float now = Time.unscaledTime;
            if (!force && now < _nextCheck)
                return;
            _nextCheck = now + RecheckInterval;

            try
            {
                if (!ResolveApi())
                    return;

                if (IsRegistered())
                    return;

                _loadCommandsFromType.Invoke(null, new object[] { typeof(ConsoleCommands) });

                if (IsRegistered())
                {
                    MLLog.Info("Console command '" + CommandName + "' registered (game console, F2).");
                }
                else
                {
                    // Can't confirm (check failed, not necessarily the command): stop retrying to avoid duplicate warnings.
                    _gaveUp = true;
                    MLLog.Warn("Could not confirm console command '" + CommandName + "'; not retrying. Try it in the console (F2).");
                }
            }
            catch (Exception e)
            {
                MLLog.Warn("Could not register console command: " + (e.InnerException?.Message ?? e.Message));
            }
        }

        private static bool ResolveApi()
        {
            if (_apiResolved)
                return true;

            _processor = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("QFSW.QC.QuantumConsoleProcessor", false))
                .FirstOrDefault(t => t != null);

            if (_processor == null)
            {
                _apiMissing = true;
                MLLog.Warn("Quantum Console not found; console command unavailable (use MultiLock.cfg).");
                return false;
            }

            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            _loadCommandsFromType = _processor.GetMethod("LoadCommandsFromType", anyStatic, null, new[] { typeof(Type) }, null);
            _getAllCommands = _processor.GetMethod("GetAllCommands", anyStatic, null, Type.EmptyTypes, null);
            _commandTable = _processor.GetField("_commandTable", anyStatic)?.GetValue(null);

            if (_loadCommandsFromType == null)
            {
                _apiMissing = true;
                MLLog.Warn("QuantumConsoleProcessor.LoadCommandsFromType not found; console command unavailable (use MultiLock.cfg).");
                return false;
            }

            _apiResolved = true;
            return true;
        }

        private static bool IsRegistered()
        {
            // Preferred: the console's own table, keyed "name(paramCount)".
            if (_commandTable is IDictionary table)
                return table.Contains(CommandName + "(0)") && table.Contains(CommandName + "(1)");

            // Fallback: scan all commands; CommandName may be a field or a property.
            if (_getAllCommands == null)
                return false;

            if (!(_getAllCommands.Invoke(null, null) is IEnumerable commands))
                return false;

            foreach (object cmd in commands)
            {
                if (cmd == null)
                    continue;

                Type t = cmd.GetType();
                object name = t.GetProperty("CommandName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(cmd)
                              ?? t.GetField("CommandName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(cmd);
                if ((name as string) == CommandName)
                    return true;
            }

            return false;
        }
    }
}
