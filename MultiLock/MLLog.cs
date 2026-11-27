using UnityEngine;

namespace MultiLock
{
    internal static class MLLog
    {
        private const string Prefix = "[MultiLock] ";

        public static void Info(string msg) => Debug.Log(Prefix + msg);
        public static void Warn(string msg) => Debug.LogWarning(Prefix + msg);
        public static void Error(string msg) => Debug.LogError(Prefix + msg);

        /// <summary>Only written when Verbose=true in MultiLock.cfg.</summary>
        public static void Verbose(string msg)
        {
            if (Settings.Verbose)
                Debug.Log(Prefix + msg);
        }
    }
}
