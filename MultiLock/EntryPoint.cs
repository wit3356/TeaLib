using System;
using HarmonyLib;
using Modding;

namespace MultiLock
{
    /// <summary>
    /// Mod entry point. Verify the interface name/methods in dotPeek (namespace Modding):
    /// expected IModEntryPoint with PreLoad() and PostLoad().
    /// </summary>
    public class EntryPoint : IModEntryPoint
    {
        public const string HarmonyId = "andrake.multilock";

        /// <summary>Changes with every delivered code update, so the log shows which build is running.</summary>
        public const string BuildTag = "2026-11-26x";
        private static bool _loaded;

        public void PreLoad()
        {
        }

        public void PostLoad()
        {
            if (_loaded)
                return;
            _loaded = true;

            try
            {
                Version modVersion = typeof(EntryPoint).Assembly.GetName().Version;
                Version harmonyVersion = typeof(Harmony).Assembly.GetName().Version;
                MLLog.Info($"Loading MultiLock {modVersion} build {BuildTag} (Harmony {harmonyVersion}).");

                Settings.Load();
                Patcher.ApplyAll(new Harmony(HarmonyId));
                ConsoleCommands.TryRegister(force: true);

                MLLog.Info("Loaded.");
            }
            catch (Exception e)
            {
                MLLog.Error("Failed to load: " + e);
            }
        }
    }
}
