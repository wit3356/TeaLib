using System;
using System.IO;
using UnityEngine;

namespace MultiLock
{
    /// <summary>
    /// Hotkey and debug settings. Key priority:
    ///   1. PlayerPrefs (set with the console command, survives Workshop updates)
    ///   2. MultiLock.cfg next to the DLL (shipped default)
    ///   3. Built-in default (F1)
    /// Client-only: the key never affects the server or other players.
    /// </summary>
    public static class Settings
    {
        public const KeyCode DefaultKey = KeyCode.F1;
        public const string CfgFileName = "MultiLock.cfg";
        private const string PrefsKey = "MultiLock.DropOldestKey";

        private static KeyCode? _cfgKey;

        public static KeyCode DropOldestKey { get; private set; } = DefaultKey;
        public static string KeySource { get; private set; } = "default";

        // Separate key for "radar off + drop all locks" (same as Ctrl + DropOldestKey). KeyCode.None = off.
        public const KeyCode DefaultRadarKey = KeyCode.F3;
        private const string PrefsRadarKey = "MultiLock.RadarOffKey";
        private static KeyCode? _cfgRadarKey;
        public static KeyCode RadarOffKey { get; private set; } = DefaultRadarKey;
        public static string RadarKeySource { get; private set; } = "default";
        public static bool Verbose { get; private set; }

        /// <summary>Debug: the host uses the remote-client lock list for the hotkey (tests the client path in single player).</summary>
        public static bool ForceClientHotkeyPath { get; private set; }

        // ---- Officer lock reports in chat (also gated by Features.AllowLockReports) ----
        private const string PrefsReports = "MultiLock.LockReports";
        private static string _cfgReports;   // "off" / "chat" / "box" / "both"
        private const string DefaultReports = "off"; // shipped off; players turn it on with multilock_reports or MultiLock.cfg
        public static bool ReportsToChat { get; private set; }
        public static bool ReportsToBox { get; private set; }
        public static string ReportsSource { get; private set; } = "default";

        // "Lock achieved" for every lock (true) or only after an "unable" report (false).
        private const string PrefsReportAll = "MultiLock.ReportAllLocks";
        private static bool? _cfgReportAll;
        public static bool ReportAllLocks { get; private set; } = true;

        // ---- Lock lines for locks waiting for a radar (client-side visual only) ----
        public const float DefaultWaitingLineOpacity = 0.35f;
        private const string PrefsLineOpacity = "MultiLock.WaitingLineOpacity";
        private const string PrefsLineColor = "MultiLock.WaitingLineColor";
        private static float? _cfgLineOpacity;
        private static Color? _cfgLineColor;

        /// <summary>0 = invisible, 1 = same as a held lock.</summary>
        public static float WaitingLineOpacity { get; private set; } = DefaultWaitingLineOpacity;
        /// <summary>Null = vanilla lock colour (only made fainter).</summary>
        public static Color? WaitingLineColor { get; private set; }

        // ---- Lock lines for locks a radar is aimed at but can't lock (jamming / stealth / blocked) ----
        public static readonly Color DefaultCantLockColor = new Color(1f, 0.5f, 0f); // #FF8000
        public const float DefaultCantLockOpacity = 0.6f;
        private const string PrefsCantColor = "MultiLock.CantLockLineColor";
        private const string PrefsCantOpacity = "MultiLock.CantLockLineOpacity";
        private static bool _cfgCantSet;
        private static Color? _cfgCantColor;      // null with _cfgCantSet = "off"
        private static float? _cfgCantOpacity;

        /// <summary>Null = off (can't-lock lines look like normal waiting lines).</summary>
        public static Color? CantLockLineColor { get; private set; } = DefaultCantLockColor;
        public static float CantLockLineOpacity { get; private set; } = DefaultCantLockOpacity;
        public static string LineSource { get; private set; } = "default";

        public static void Load()
        {
            ReadCfg();
            Resolve();
            ResolveRadarKey();
            ResolveLines();
            ResolveReports();
            MLLog.Info($"Lock reports: {DescribeReports()} (from {ReportsSource}).");
            MLLog.Info($"Lock lines: {DescribeLines()} (from {LineSource}).");
            MLLog.Info($"Drop-oldest key: {DropOldestKey} (from {KeySource}), Shift+key drops all, Ctrl+key radar off + drops all. Radar-off key: {DescribeRadarKey()} (from {RadarKeySource}). Verbose={Verbose}");
            if (ForceClientHotkeyPath)
                MLLog.Warn("DEBUG: ForceClientHotkeyPath=true - the host uses the remote-client lock list for the hotkey. Turn off for release.");
        }

        private static void ReadCfg()
        {
            _cfgKey = null;
            _cfgRadarKey = null;
            _cfgLineOpacity = null;
            _cfgLineColor = null;
            _cfgReports = null;
            _cfgReportAll = null;
            _cfgCantSet = false;
            _cfgCantColor = null;
            _cfgCantOpacity = null;
            try
            {
                string location = typeof(Settings).Assembly.Location;
                if (string.IsNullOrEmpty(location))
                {
                    MLLog.Warn("Assembly location unknown, cannot read " + CfgFileName + ". Using defaults.");
                    return;
                }

                string path = Path.Combine(Path.GetDirectoryName(location) ?? "", CfgFileName);
                if (!File.Exists(path))
                {
                    MLLog.Info("No " + CfgFileName + " at " + path + ", using defaults.");
                    return;
                }

                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//"))
                        continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;

                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();

                    if (key.Equals("DropOldestKey", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseKey(value, out KeyCode parsed))
                            _cfgKey = parsed;
                        else
                            MLLog.Warn($"Invalid DropOldestKey '{value}' in {CfgFileName}, ignoring.");
                    }
                    else if (key.Equals("RadarOffKey", StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsOffWord(value))
                            _cfgRadarKey = KeyCode.None;
                        else if (TryParseKey(value, out KeyCode parsed))
                            _cfgRadarKey = parsed;
                        else
                            MLLog.Warn($"Invalid RadarOffKey '{value}' in {CfgFileName} (use a key name, or leave empty for off), ignoring.");
                    }
                    else if (key.Equals("Verbose", StringComparison.OrdinalIgnoreCase))
                    {
                        Verbose = ParseBool(value);
                    }
                    else if (key.Equals("WaitingLineOpacity", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseOpacity(value, out float opacity))
                            _cfgLineOpacity = opacity;
                        else
                            MLLog.Warn($"Invalid WaitingLineOpacity '{value}' in {CfgFileName} (use 0 to 1), ignoring.");
                    }
                    else if (key.Equals("WaitingLineColor", StringComparison.OrdinalIgnoreCase))
                    {
                        if (value.Length == 0)
                            _cfgLineColor = null;
                        else if (TryParseColor(value, out Color color))
                            _cfgLineColor = color;
                        else
                            MLLog.Warn($"Invalid WaitingLineColor '{value}' in {CfgFileName} (use hex like #4080FF), ignoring.");
                    }
                    else if (key.Equals("LockReports", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseReports(value, out string mode))
                            _cfgReports = mode;
                        else
                            MLLog.Warn($"Invalid LockReports '{value}' in {CfgFileName} (use box, chat, both or off), ignoring.");
                    }
                    else if (key.Equals("ReportAllLocks", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseBool(value, out bool all))
                            _cfgReportAll = all;
                        else
                            MLLog.Warn($"Invalid ReportAllLocks '{value}' in {CfgFileName} (use on or off), ignoring.");
                    }
                    else if (key.Equals("CantLockLineColor", StringComparison.OrdinalIgnoreCase))
                    {
                        if (value.Length == 0 || value.Equals("off", StringComparison.OrdinalIgnoreCase))
                        {
                            _cfgCantSet = true;
                            _cfgCantColor = null;
                        }
                        else if (TryParseColor(value, out Color color))
                        {
                            _cfgCantSet = true;
                            _cfgCantColor = color;
                        }
                        else
                            MLLog.Warn($"Invalid CantLockLineColor '{value}' in {CfgFileName} (use hex like #FF8000, or off), ignoring.");
                    }
                    else if (key.Equals("CantLockLineOpacity", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseOpacity(value, out float opacity))
                            _cfgCantOpacity = opacity;
                        else
                            MLLog.Warn($"Invalid CantLockLineOpacity '{value}' in {CfgFileName} (use 0 to 1), ignoring.");
                    }
                    else if (key.Equals("ForceClientHotkeyPath", StringComparison.OrdinalIgnoreCase))
                    {
                        ForceClientHotkeyPath = ParseBool(value);
                    }
                }
            }
            catch (Exception e)
            {
                MLLog.Warn("Failed to read " + CfgFileName + ": " + e.Message);
            }
        }

        private static void Resolve()
        {
            string pref = PlayerPrefs.GetString(PrefsKey, "");
            if (!string.IsNullOrEmpty(pref) && TryParseKey(pref, out KeyCode prefKey))
            {
                DropOldestKey = prefKey;
                KeySource = "player setting";
                return;
            }

            if (_cfgKey.HasValue)
            {
                DropOldestKey = _cfgKey.Value;
                KeySource = CfgFileName;
                return;
            }

            DropOldestKey = DefaultKey;
            KeySource = "default";
        }

        private static bool ParseBool(string value)
        {
            return value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1";
        }

        private static void ResolveLines()
        {
            LineSource = "default";
            WaitingLineOpacity = _cfgLineOpacity ?? DefaultWaitingLineOpacity;
            WaitingLineColor = _cfgLineColor;
            if (_cfgLineOpacity.HasValue || _cfgLineColor.HasValue)
                LineSource = CfgFileName;

            string prefOpacity = PlayerPrefs.GetString(PrefsLineOpacity, "");
            if (!string.IsNullOrEmpty(prefOpacity) && TryParseOpacity(prefOpacity, out float opacity))
            {
                WaitingLineOpacity = opacity;
                LineSource = "player setting";
            }

            string prefColor = PlayerPrefs.GetString(PrefsLineColor, "");
            if (prefColor == "vanilla")
            {
                WaitingLineColor = null;
                LineSource = "player setting";
            }
            else if (!string.IsNullOrEmpty(prefColor) && TryParseColor(prefColor, out Color color))
            {
                WaitingLineColor = color;
                LineSource = "player setting";
            }

            ResolveCantLock();
        }

        private static string _reportsMode = DefaultReports;

        private static void ResolveReports()
        {
            string mode = _cfgReports ?? DefaultReports;
            ReportsSource = _cfgReports != null ? CfgFileName : "default";

            string pref = PlayerPrefs.GetString(PrefsReports, "");
            if (!string.IsNullOrEmpty(pref) && TryParseReports(pref, out string prefMode))
            {
                mode = prefMode;
                ReportsSource = "player setting";
            }

            _reportsMode = mode;
            ReportsToChat = mode == "chat" || mode == "both";
            ReportsToBox = mode == "box" || mode == "both";

            ReportAllLocks = _cfgReportAll ?? true;
            string prefAll = PlayerPrefs.GetString(PrefsReportAll, "");
            if (!string.IsNullOrEmpty(prefAll) && TryParseBool(prefAll, out bool all))
                ReportAllLocks = all;
        }

        public static bool SetPlayerReportAll(string text, out string message)
        {
            if (!Features.AllowLockReports)
            {
                message = "Lock reports are disabled in this build.";
                return false;
            }

            string t = text?.Trim() ?? "";
            if (t.Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                PlayerPrefs.DeleteKey(PrefsReportAll);
            }
            else if (TryParseBool(t, out bool all))
            {
                PlayerPrefs.SetString(PrefsReportAll, all ? "on" : "off");
            }
            else
            {
                message = $"'{text}' is not valid. Use on, off or reset.";
                return false;
            }

            PlayerPrefs.Save();
            ResolveReports();
            message = $"Lock reports: {DescribeReports()}.";
            return true;
        }

        private static bool TryParseBool(string text, out bool value)
        {
            string t = text?.Trim().ToLowerInvariant() ?? "";
            switch (t)
            {
                case "on":
                case "true":
                case "1":
                case "yes":
                    value = true;
                    return true;
                case "off":
                case "false":
                case "0":
                case "no":
                    value = false;
                    return true;
                default:
                    value = false;
                    return false;
            }
        }

        public static string DescribeReports()
        {
            if (!Features.AllowLockReports)
                return "disabled in this build";
            return _reportsMode + (ReportAllLocks ? ", achieved: all locks" : ", achieved: only after unable");
        }

        public static bool SetPlayerReports(string text, out string message)
        {
            if (!Features.AllowLockReports)
            {
                message = "Lock reports are disabled in this build.";
                return false;
            }

            string t = text?.Trim() ?? "";
            if (t.Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                PlayerPrefs.DeleteKey(PrefsReports);
                PlayerPrefs.DeleteKey(PrefsReportAll);
                PlayerPrefs.Save();
                ResolveReports();
                message = $"Lock reports reset. Now: {DescribeReports()} (from {ReportsSource}).";
                return true;
            }

            if (!TryParseReports(t, out string mode))
            {
                message = $"'{text}' is not valid. Use box, chat, both, off or reset.";
                return false;
            }

            PlayerPrefs.SetString(PrefsReports, mode);
            PlayerPrefs.Save();
            ResolveReports();
            message = $"Lock reports: {DescribeReports()}.";
            return true;
        }

        /// <summary>box / chat / both / off (also on = box, false/0 = off).</summary>
        private static bool TryParseReports(string text, out string mode)
        {
            string t = text?.Trim().ToLowerInvariant() ?? "";
            switch (t)
            {
                case "box":
                case "on":
                case "true":
                case "1":
                    mode = "box";
                    return true;
                case "chat":
                    mode = "chat";
                    return true;
                case "both":
                    mode = "both";
                    return true;
                case "off":
                case "false":
                case "0":
                    mode = "off";
                    return true;
                default:
                    mode = null;
                    return false;
            }
        }

        private static void ResolveCantLock()
        {
            CantLockLineColor = _cfgCantSet ? _cfgCantColor : DefaultCantLockColor;
            CantLockLineOpacity = _cfgCantOpacity ?? DefaultCantLockOpacity;
            if (_cfgCantSet || _cfgCantOpacity.HasValue)
                LineSource = LineSource == "player setting" ? LineSource : CfgFileName;

            string prefColor = PlayerPrefs.GetString(PrefsCantColor, "");
            if (prefColor == "off")
            {
                CantLockLineColor = null;
                LineSource = "player setting";
            }
            else if (!string.IsNullOrEmpty(prefColor) && TryParseColor(prefColor, out Color color))
            {
                CantLockLineColor = color;
                LineSource = "player setting";
            }

            string prefOpacity = PlayerPrefs.GetString(PrefsCantOpacity, "");
            if (!string.IsNullOrEmpty(prefOpacity) && TryParseOpacity(prefOpacity, out float opacity))
            {
                CantLockLineOpacity = opacity;
                LineSource = "player setting";
            }
        }

        /// <summary>Colour for can't-lock lines: hex, or "off". Optional opacity 0..1.</summary>
        public static bool SetPlayerCantLock(string colorText, string opacityText, out string message)
        {
            string t = colorText?.Trim() ?? "";
            string colorPref;
            if (t.Equals("off", StringComparison.OrdinalIgnoreCase))
                colorPref = "off";
            else if (TryParseColor(t, out Color color))
                colorPref = "#" + ColorUtility.ToHtmlStringRGB(color);
            else
            {
                message = $"'{colorText}' is not a colour. Use hex like #FF8000, or 'off'.";
                return false;
            }

            float opacity = 0f;
            if (opacityText != null && !TryParseOpacity(opacityText, out opacity))
            {
                message = $"'{opacityText}' is not a number from 0 to 1.";
                return false;
            }

            PlayerPrefs.SetString(PrefsCantColor, colorPref);
            if (opacityText != null)
                PlayerPrefs.SetString(PrefsCantOpacity, opacity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            PlayerPrefs.Save();
            ResolveLines();
            message = $"Lock lines: {DescribeLines()}.";
            return true;
        }

        public static string DescribeLines()
        {
            string color = WaitingLineColor.HasValue
                ? "#" + ColorUtility.ToHtmlStringRGB(WaitingLineColor.Value)
                : "vanilla colour";
            string cant = CantLockLineColor.HasValue
                ? $"#{ColorUtility.ToHtmlStringRGB(CantLockLineColor.Value)} at opacity {CantLockLineOpacity:0.##}"
                : "off";
            return $"waiting: opacity {WaitingLineOpacity:0.##}, {color}; can't lock: {cant}";
        }

        public static bool SetPlayerLineOpacity(string text, out string message)
        {
            if (!TryParseOpacity(text, out float opacity))
            {
                message = $"'{text}' is not a number from 0 to 1 (0 = hidden, 1 = same as a held lock).";
                return false;
            }

            PlayerPrefs.SetString(PrefsLineOpacity, opacity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            PlayerPrefs.Save();
            ResolveLines();
            message = $"Lock lines: {DescribeLines()}.";
            return true;
        }

        /// <summary>Hex colour, or "vanilla" for the vanilla lock colour.</summary>
        public static bool SetPlayerLineColor(string text, out string message)
        {
            string t = text?.Trim() ?? "";
            if (t.Equals("vanilla", StringComparison.OrdinalIgnoreCase))
            {
                PlayerPrefs.SetString(PrefsLineColor, "vanilla");
            }
            else if (TryParseColor(t, out Color color))
            {
                PlayerPrefs.SetString(PrefsLineColor, "#" + ColorUtility.ToHtmlStringRGB(color));
            }
            else
            {
                message = $"'{text}' is not a colour. Use hex like #4080FF, or 'vanilla'.";
                return false;
            }

            PlayerPrefs.Save();
            ResolveLines();
            message = $"Lock lines: {DescribeLines()}.";
            return true;
        }

        public static void ResetPlayerLines()
        {
            PlayerPrefs.DeleteKey(PrefsLineOpacity);
            PlayerPrefs.DeleteKey(PrefsLineColor);
            PlayerPrefs.DeleteKey(PrefsCantColor);
            PlayerPrefs.DeleteKey(PrefsCantOpacity);
            PlayerPrefs.Save();
            ResolveLines();
        }

        private static bool TryParseOpacity(string text, out float opacity)
        {
            opacity = 0f;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            // Accept both "0.5" and "0,5".
            string t = text.Trim().Replace(',', '.');
            if (!float.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float value))
                return false;
            if (value < 0f || value > 1f)
                return false;

            opacity = value;
            return true;
        }

        private static bool TryParseColor(string text, out Color color)
        {
            color = Color.white;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string t = text.Trim();
            if (!t.StartsWith("#"))
                t = "#" + t;
            return ColorUtility.TryParseHtmlString(t, out color);
        }

        public static bool TryParseKey(string text, out KeyCode key)
        {
            key = KeyCode.None;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            text = text.Trim();
            if (text == "`")
            {
                key = KeyCode.BackQuote;
                return true;
            }

            // Reject plain numbers ("42") so only real key names are accepted.
            if (int.TryParse(text, out _))
                return false;

            return Enum.TryParse(text, true, out key)
                   && key != KeyCode.None
                   && Enum.IsDefined(typeof(KeyCode), key);
        }

        public static bool SetPlayerKey(string text, out string message)
        {
            if (!TryParseKey(text, out KeyCode key))
            {
                message = $"'{text}' is not a valid Unity KeyCode name (examples: BackQuote, F7, Backslash, Keypad5).";
                return false;
            }

            PlayerPrefs.SetString(PrefsKey, key.ToString());
            PlayerPrefs.Save();
            Resolve();
            message = $"Drop-oldest key set to {DropOldestKey}.";
            return true;
        }

        // ---- Radar-off key ----

        private static bool IsOffWord(string text)
        {
            string t = text?.Trim() ?? "";
            return t.Length == 0
                   || t.Equals("off", StringComparison.OrdinalIgnoreCase)
                   || t.Equals("none", StringComparison.OrdinalIgnoreCase);
        }

        public static string DescribeRadarKey() => RadarOffKey == KeyCode.None ? "off" : RadarOffKey.ToString();

        private static void ResolveRadarKey()
        {
            string pref = PlayerPrefs.GetString(PrefsRadarKey, "");
            if (pref == "off")
            {
                RadarOffKey = KeyCode.None;
                RadarKeySource = "player setting";
                return;
            }
            if (!string.IsNullOrEmpty(pref) && TryParseKey(pref, out KeyCode prefKey))
            {
                RadarOffKey = prefKey;
                RadarKeySource = "player setting";
                return;
            }

            RadarOffKey = _cfgRadarKey ?? DefaultRadarKey;
            RadarKeySource = _cfgRadarKey.HasValue ? CfgFileName : "default";
        }

        /// <summary>Key name, "off" or "reset".</summary>
        public static bool SetPlayerRadarKey(string text, out string message)
        {
            string t = text?.Trim() ?? "";
            if (t.Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                PlayerPrefs.DeleteKey(PrefsRadarKey);
            }
            else if (IsOffWord(t))
            {
                PlayerPrefs.SetString(PrefsRadarKey, "off");
            }
            else if (TryParseKey(t, out KeyCode key))
            {
                PlayerPrefs.SetString(PrefsRadarKey, key.ToString());
            }
            else
            {
                message = $"'{text}' is not a valid Unity KeyCode name (examples: F8, Keypad0, Backslash), or use off / reset.";
                return false;
            }

            PlayerPrefs.Save();
            ResolveRadarKey();
            message = $"Radar-off key: {DescribeRadarKey()} (from {RadarKeySource}).";
            if (RadarOffKey != KeyCode.None && RadarOffKey == DropOldestKey)
                message += " Warning: same as the drop-oldest key, so that key now only does radar off.";
            return true;
        }

        public static void ResetPlayerKey()
        {
            PlayerPrefs.DeleteKey(PrefsKey);
            PlayerPrefs.Save();
            Resolve();
        }
    }
}
