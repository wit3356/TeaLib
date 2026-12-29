// CraftPilotViper - optional support for Viper Doctrine (the Newtonian physics mod, OMJ author; decompile permission
// given to Wit 2026-12-18). SOFT DEPENDENCY: no compile-time reference. CraftPilot works the same with or without it.
//
// Verified in the decompile (ClaudeCode\OMJ\ViperDoctrine, 2026-12-18):
//   - Only craft whose Spacecraft.FrameKey == "ViperDoctrine/Newtonian Viper" fly Newtonian, only on the server.
//   - internal static bool ViperDoctrine.Flight.IsOurs(BaseCraftMovement m, out Spacecraft craft) gates ALL its flight
//     prefixes (ThrustTowards solver, FaceDirection / FaceDirectionWithMaxAngleLimit look capture, nav patches via
//     Flight.IsActive) and its thrust-based fuel (Spacecraft.BurnFuel prefix).
//   - public static PilotState ViperDoctrine.PilotRegistry.Get(Spacecraft) gates ALL its pilot-skill AI (gun AimCheck
//     aim error / snap shots, survival retargeting, evasion styles, attack gating). null = vanilla behaviour.
//   - internal static class ViperDoctrine.FlightSettings: public static bool Enabled (NewtonianEnabled),
//     float NewtonianDrag, float RcsLateralFraction, bool OverCapBleed (values from its settings.cfg, reloaded per scene).
//
// What we do (server only, first time a Newtonian Viper is taken, so mod load order does not matter):
//   - postfix on Flight.IsOurs: false for a craft a player pilots -> Viper Doctrine's autopilot, look capture and fuel
//     hook leave it alone (vanilla fuel drain while piloted);
//   - prefix on PilotRegistry.Get: skipped for a piloted craft -> returns null -> no skill AI on it.
//   If either patch fails, both come off again and Newtonian Vipers cannot be piloted (Viper Doctrine untouched).
//   AI Vipers are never affected.

using System;
using System.Reflection;
using HarmonyLib;
using SmallCraft;
using UnityEngine;

namespace AndrakeCraftPilot
{
    internal static class CraftPilotViper
    {
        internal const string NewtonianFrameKey = "ViperDoctrine/Newtonian Viper";

        // Defaults = Viper Doctrine's own defaults, used if a setting cannot be read.
        private const float DefaultDrag = 0f;
        private const float DefaultRcs = 0.1f;

        private static bool _tried;
        private static bool _hooked;
        private static bool _settingsTried;
        private static FieldInfo _enabled, _drag, _rcs, _overCapBleed;

        // Craft built on the Newtonian frame (that frame only exists while Viper Doctrine is loaded). Client and server.
        internal static bool IsNewtonianFrame(Spacecraft craft)
        {
            if (craft == null) return false;
            try { return craft.FrameKey == NewtonianFrameKey; }
            catch { return false; }
        }

        // Viper Doctrine's master switch (NewtonianEnabled). Off = it flies the frame like a normal Viper.
        // The physics values come from its settings.cfg when it is installed, else its defaults (also used by the
        // N test key on any fighter, Wit 2026-12-18).
        internal static bool NewtonianEnabled { get { FindSettings(); return ReadBool(_enabled, true); } }
        internal static float Drag { get { FindSettings(); return Mathf.Max(0f, ReadFloat(_drag, DefaultDrag)); } }
        internal static float RcsFraction { get { FindSettings(); return Mathf.Clamp(ReadFloat(_rcs, DefaultRcs), 0f, 1f); } }
        internal static bool OverCapBleed { get { FindSettings(); return ReadBool(_overCapBleed, true); } }

        // Looks up Viper Doctrine's FlightSettings once (no patching). Missing = defaults.
        private static void FindSettings()
        {
            if (_settingsTried) return;
            _settingsTried = true;
            Type settings = AccessTools.TypeByName("ViperDoctrine.FlightSettings");
            if (settings == null) return;
            _enabled = StaticField(settings, "Enabled", typeof(bool));
            _drag = StaticField(settings, "NewtonianDrag", typeof(float));
            _rcs = StaticField(settings, "RcsLateralFraction", typeof(float));
            _overCapBleed = StaticField(settings, "OverCapBleed", typeof(bool));
        }

        // Server, at take: hooks Viper Doctrine once. True = it is present and both patches are on.
        internal static bool EnsureHooked()
        {
            if (_tried) return _hooked;
            _tried = true;

            Type flight = AccessTools.TypeByName("ViperDoctrine.Flight");
            Type registry = AccessTools.TypeByName("ViperDoctrine.PilotRegistry");
            FindSettings();
            MethodInfo isOurs = flight != null ? AccessTools.DeclaredMethod(flight, "IsOurs", new[] { typeof(BaseCraftMovement), typeof(Spacecraft).MakeByRefType() }) : null;
            MethodInfo getPilot = registry != null ? AccessTools.DeclaredMethod(registry, "Get", new[] { typeof(Spacecraft) }) : null;
            if (isOurs == null || isOurs.ReturnType != typeof(bool) || getPilot == null)
            {
                Debug.LogError($"[CraftPilot] Viper Doctrine found a Newtonian Viper but its members are missing (Flight.IsOurs {(isOurs != null)}, PilotRegistry.Get {(getPilot != null)}). Newtonian Vipers cannot be piloted.");
                return false;
            }

            Harmony harmony = CraftPilotEntry.Harmony;
            if (harmony == null) return false;
            try
            {
                harmony.Patch(isOurs, postfix: new HarmonyMethod(typeof(CraftPilotViper).GetMethod(nameof(IsOurs_Postfix), BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(getPilot, prefix: new HarmonyMethod(typeof(CraftPilotViper).GetMethod(nameof(GetPilot_Prefix), BindingFlags.Static | BindingFlags.NonPublic)));
                _hooked = true;
                Debug.Log($"[CraftPilot] Viper Doctrine hooked (drag {Drag}, RCS {RcsFraction}, Newtonian {(NewtonianEnabled ? "on" : "off")}{(_drag == null ? ", settings not found: defaults" : "")}).");
            }
            catch (Exception e)
            {
                Debug.LogError("[CraftPilot] Hooking Viper Doctrine failed, Newtonian Vipers cannot be piloted: " + e);
                try
                {
                    harmony.Unpatch(isOurs, HarmonyPatchType.All, CraftPilotEntry.HarmonyId);
                    harmony.Unpatch(getPilot, HarmonyPatchType.All, CraftPilotEntry.HarmonyId);
                }
                catch (Exception e2) { Debug.LogError("[CraftPilot] Removing the Viper Doctrine hooks also failed: " + e2); }
                _hooked = false;
            }
            return _hooked;
        }

        // Both patches take the first argument as __0, never object[] __args: HarmonyX 2.5.5 (Workshop, may load first)
        // does not support __args and patching would fail.
        // Postfix (runs whatever other patches do): a piloted craft is never "ours" for Viper Doctrine.
        private static void IsOurs_Postfix(BaseCraftMovement __0, ref bool __result)
        {
            if (__result && CraftPilotServer.IsPiloted(__0))
                __result = false;
        }

        // Skipping the original leaves its result at default = null = no skill AI for this craft.
        private static bool GetPilot_Prefix(Spacecraft __0)
        {
            return !CraftPilotServer.IsPiloted(__0);
        }

        private static FieldInfo StaticField(Type t, string name, Type type)
        {
            FieldInfo f = AccessTools.DeclaredField(t, name);
            return f != null && f.IsStatic && f.FieldType == type ? f : null;
        }

        private static float ReadFloat(FieldInfo f, float fallback)
        {
            try { return f != null ? (float)f.GetValue(null) : fallback; }
            catch { return fallback; }
        }

        private static bool ReadBool(FieldInfo f, bool fallback)
        {
            try { return f != null ? (bool)f.GetValue(null) : fallback; }
            catch { return fallback; }
        }
    }
}
