using System.Runtime.CompilerServices;
using Game.Sensors;
using HarmonyLib;
using Ships;
using UnityEngine;
using Utility;

namespace ThrottleWakeSignature
{
    /// <summary>
    /// Smooths changes in wake strength for ships whose hull has a WakeSigThrottle component.
    ///
    /// Vanilla TrailingPassiveSignature.Strength reads the wake stat live, so any modifier change
    /// (e.g. the Flank +33% being removed) changes strength instantly. Only wakes registered here
    /// (by WakeSigThrottlePatch) are affected; every other ship's wake is left untouched.
    ///
    /// The vanilla emission fade-out (when forward thrust stops) is kept exactly as it was.
    /// The stat breakdown keeps showing the real target value; only Strength is smoothed.
    /// </summary>
    internal static class WakeSigThrottleSmoothing
    {
        internal class Smoother
        {
            public WakeSigThrottle Settings;
            public float From;
            public float To;
            public float Start;
            public float Duration;

            public float Current(float now)
            {
                return Duration <= 0f ? To : Mathf.Lerp(From, To, (now - Start) / Duration);
            }
        }

        private static readonly ConditionalWeakTable<TrailingPassiveSignature, Smoother> Smoothers =
            new ConditionalWeakTable<TrailingPassiveSignature, Smoother>();

        internal static readonly AccessTools.FieldRef<TrailingPassiveSignature, IReadOnlyStat> StrengthStat =
            AccessTools.FieldRefAccess<TrailingPassiveSignature, IReadOnlyStat>("_strengthStat");

        internal static readonly AccessTools.FieldRef<TrailingPassiveSignature, bool> Emitting =
            AccessTools.FieldRefAccess<TrailingPassiveSignature, bool>("_emitting");

        internal static readonly AccessTools.FieldRef<TrailingPassiveSignature, float> LastEmittedTime =
            AccessTools.FieldRefAccess<TrailingPassiveSignature, float>("_lastEmittedTime");

        internal static readonly AccessTools.FieldRef<TrailingPassiveSignature, float> EmissionEndDelay =
            AccessTools.FieldRefAccess<TrailingPassiveSignature, float>("_rootEmissionEndDelay");

        /// <summary>Called once per ship, before the first throttle modifier change.</summary>
        internal static void Register(TrailingPassiveSignature wake, WakeSigThrottle settings)
        {
            if (wake == null || settings == null)
                return;
            if (Smoothers.TryGetValue(wake, out _))
                return;

            IReadOnlyStat stat = StrengthStat(wake);
            float value = stat != null ? stat.Value : 1f;
            Smoothers.Add(wake, new Smoother
            {
                Settings = settings,
                From = value,
                To = value,
                Start = Time.time,
                Duration = 0f
            });
        }

        internal static bool TryGet(TrailingPassiveSignature wake, out Smoother smoother)
        {
            return Smoothers.TryGetValue(wake, out smoother);
        }
    }

    [HarmonyPatch(typeof(TrailingPassiveSignature), nameof(TrailingPassiveSignature.Strength), MethodType.Getter)]
    internal static class WakeSigThrottleStrengthPatch
    {
        private static void Postfix(TrailingPassiveSignature __instance, ref float __result)
        {
            // Not one of our ships -> vanilla value, untouched.
            if (!WakeSigThrottleSmoothing.TryGet(__instance, out WakeSigThrottleSmoothing.Smoother s))
                return;

            IReadOnlyStat stat = WakeSigThrottleSmoothing.StrengthStat(__instance);
            float target = stat != null ? stat.Value : 1f;
            float now = Time.time;
            float current = s.Current(now);

            // Target changed (throttle change, damage, etc.) -> start a new ramp from where we are now.
            if (!Mathf.Approximately(target, s.To))
            {
                s.From = current;
                s.To = target;
                s.Start = now;
                s.Duration = target < current ? s.Settings.DecayTime : s.Settings.RiseTime;
                current = s.Current(now);
            }

            // Same emission fade-out as vanilla.
            float fade = WakeSigThrottleSmoothing.Emitting(__instance)
                ? 1f
                : 1f - Mathf.Clamp01((now - WakeSigThrottleSmoothing.LastEmittedTime(__instance))
                                     / WakeSigThrottleSmoothing.EmissionEndDelay(__instance));

            __result = current * fade;
        }
    }
}
