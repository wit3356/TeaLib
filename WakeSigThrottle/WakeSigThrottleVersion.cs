using System;
using System.IO;
using System.Reflection;
using UnityEngine;

// The "*" makes the compiler fill in <build> = days since 2000-01-01 and <revision> = seconds since
// midnight / 2, so the version goes up on every recompile. Bump the first two numbers for real releases.
// Needs Player Settings > Use Deterministic Compilation OFF, otherwise the compiler rejects the "*" (CS8357).
// No AssemblyFileVersion on purpose: a "*" is not allowed there, and the compiler copies AssemblyVersion
// into the file version resource (the report below then shows "file -").
[assembly: AssemblyVersion("1.0.*")]
[assembly: AssemblyInformationalVersion("1.0")]

namespace ThrottleWakeSignature
{
    /// <summary>
    /// Writes the mod's assembly version (and the game's) to Player.log / the server log.
    /// Call WakeSigThrottleVersion.Report() from the entry point's PreLoad.
    ///
    /// The MVID changes on EVERY build, even if you forget to bump the version, so comparing
    /// the MVID in the client and server logs tells you for sure whether both run the same DLL.
    /// </summary>
    internal static class WakeSigThrottleVersion
    {
        internal static void Report()
        {
            try
            {
                Assembly mod = typeof(WakeSigThrottleVersion).Assembly;
                Debug.Log("[WakeSigThrottle] ---- Version report ----");
                Debug.Log("[WakeSigThrottle] " + Describe("Mod ", mod));

                Assembly game = typeof(Ships.BaseHull).Assembly;
                Debug.Log("[WakeSigThrottle] " + Describe("Game", game));

                Assembly harmony = typeof(HarmonyLib.Harmony).Assembly;
                Debug.Log("[WakeSigThrottle] " + Describe("Harmony", harmony));
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WakeSigThrottle] Version report failed: " + ex);
            }
        }

        private static string Describe(string what, Assembly asm)
        {
            AssemblyName name = asm.GetName();
            string fileVersion = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? "-";
            string infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "-";
            string mvid = asm.ManifestModule.ModuleVersionId.ToString();

            // Location is empty if the game loaded the DLL from bytes instead of from a file.
            string location = string.IsNullOrEmpty(asm.Location) ? "(loaded from memory)" : asm.Location;
            string built = "-";
            if (!string.IsNullOrEmpty(asm.Location) && File.Exists(asm.Location))
                built = File.GetLastWriteTime(asm.Location).ToString("yyyy-MM-dd HH:mm:ss");

            return $"{what}: {name.Name} v{name.Version} (file {fileVersion}, info {infoVersion}) " +
                   $"MVID {mvid}, file date {built}, at {location}";
        }
    }
}
