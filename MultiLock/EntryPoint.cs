using System;
using HarmonyLib;
using Modding;

namespace MultiLock
{
    /// <summary>
    /// Mod entry point (Modding.IModEntryPoint: PreLoad(), PostLoad(); verified in the decompile).
    /// </summary>
    public class EntryPoint : IModEntryPoint
    {
        public const string HarmonyId = "andrake.multilock";

        /// <summary>Changes with every delivered code update, so the log shows which build is running.</summary>
        public const string BuildTag = "2026-12-27a";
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
                if (!Patcher.ApplyAll(new Harmony(HarmonyId)))
                    return; // all-or-nothing: nothing of ours is patched, the error is already logged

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
