using System.Runtime.CompilerServices;
using Game.Sensors;
using Game.Units;
using HarmonyLib;
using Ships;
using UnityEngine;
using Utility;

namespace ThrottleWakeSignature
{
    /// <summary>
    /// Wake spool-up for hulls with a WakeSigThrottle component.
    ///
    /// Vanilla TrailingPassiveSignature.Strength:
    ///     stat * (emitting ? 1 : 1 - clamp01((now - lastEmitted) / rootEmissionEndDelay))
    /// i.e. the wake jumps to full strength the moment forward thrust starts, and only the
    /// fade-out after thrust stops is gradual.
    ///
    /// For our hulls the emission factor instead:
    ///   - rises from its current level to 1 over SpoolUpTime when thrust starts
    ///     (from 0 when cold, or from wherever a fade-out had got to);
    ///   - when thrust stops, fades from its current level to 0 over the vanilla
    ///     rootEmissionEndDelay (same timing as vanilla, but starting from the current level
    ///     if thrust stopped mid-spool-up, so there's no jump).
    ///
    /// Only Strength is affected (what passive missile seekers, craft sensors and the
    /// signature summary read). Root visibility timing in CanSeeSignature/CanValidateSignature
    /// is vanilla. Wakes of other hulls are untouched.
    /// </summary>
    internal static class WakeSigThrottleSpoolUp
    {
        internal class SpoolState
        {
            public WakeSigThrottle Settings;   // null -> not our hull, vanilla
            public bool WasEmitting;
            public float RampFrom;             // emission factor when the current spool-up started
            public float RampStart;            // time the current spool-up started
            public float StopLevel = 1f;       // emission factor when thrust last stopped
            public float LastFactor;           // last computed factor
        }

        private static readonly ConditionalWeakTable<TrailingPassiveSignature, SpoolState> States =
            new ConditionalWeakTable<TrailingPassiveSignature, SpoolState>();

        internal static readonly AccessTools.FieldRef<TrailingPassiveSignature, bool> Emitting =
            AccessTools.FieldRefAccess<TrailingPassiveSignature, bool>("_emitting");

        internal static readonly AccessTools.FieldRef<TrailingPassiveSignature, float> LastEmittedTime =
            AccessTools.FieldRefAccess<TrailingPassiveSignature, float>("_lastEmittedTime");

        internal static readonly AccessTools.FieldRef<TrailingPassiveSignature, float> EmissionEndDelay =
            AccessTools.FieldRefAccess<TrailingPassiveSignature, float>("_rootEmissionEndDelay");

        internal static readonly AccessTools.FieldRef<TrailingPassiveSignature, IReadOnlyStat> StrengthStat =
            AccessTools.FieldRefAccess<TrailingPassiveSignature, IReadOnlyStat>("_strengthStat");

        /// <summary>
        /// Gets (or creates, once per wake) the spool state. Returns false for wakes that aren't
        /// on one of our hulls, or whose ship isn't fully set up yet.
        /// </summary>
        internal static bool TryGet(TrailingPassiveSignature wake, out SpoolState state)
        {
            if (States.TryGetValue(wake, out state))
                return state.Settings != null;

            ShipController controller = wake.GetComponentInParent<ShipController>();
            if (controller == null)
            {
                // Not on a ship at all: remember that, so we never look it up again.
                state = new SpoolState { Settings = null };
                States.Add(wake, state);
                return false;
            }

            BaseHull hull = controller.Ship?.Hull;
            if (hull == null)
            {
                state = null;
                return false; // ship not set up yet; try again next time (nothing cached)
            }

            bool emitting = Emitting(wake);
            state = new SpoolState
            {
                Settings = hull.GetComponent<WakeSigThrottle>(),
                WasEmitting = emitting,
                // If we only notice the wake while it's already emitting, treat it as fully spooled
                // rather than suddenly dropping it to 0. If it isn't emitting, it's cold: 0.
                RampFrom = emitting ? 1f : 0f,
                RampStart = Time.time,
                StopLevel = emitting ? 1f : 0f,
                LastFactor = emitting ? 1f : 0f
            };
            States.Add(wake, state);

            // Our hull: make sure the throttle modifier is initialised now (applies the current
            // throttle's value from spawn, also on dedicated servers).
            if (state.Settings != null)
                WakeSigThrottlePatch.GetOrCreate(controller);

            return state.Settings != null;
        }

        /// <summary>Emission factor (0..1) for our hulls, replacing vanilla's.</summary>
        internal static float Factor(TrailingPassiveSignature wake, SpoolState s, float now)
        {
            bool emitting = Emitting(wake);

            // Detect start/stop of forward thrust (works whether called from FixedUpdate or Strength).
            if (emitting && !s.WasEmitting)
            {
                s.RampFrom = s.LastFactor;   // continue from the current fade-out level
                s.RampStart = now;
            }
            else if (!emitting && s.WasEmitting)
            {
                s.StopLevel = s.LastFactor;  // fade out from where the spool-up had got to
            }
            s.WasEmitting = emitting;

            float factor;
            if (emitting)
            {
                float spool = s.Settings.SpoolUpTime;
                factor = spool <= 0f ? 1f : Mathf.Lerp(s.RampFrom, 1f, (now - s.RampStart) / spool);
            }
            else
            {
                float delay = EmissionEndDelay(wake);
                float t = delay <= 0f ? 1f : Mathf.Clamp01((now - LastEmittedTime(wake)) / delay);
                factor = s.StopLevel * (1f - t);
            }

            s.LastFactor = factor;
            return factor;
        }
    }

    /// <summary>Replaces the emission factor in Strength for our hulls.</summary>
    [HarmonyPatch(typeof(TrailingPassiveSignature), nameof(TrailingPassiveSignature.Strength), MethodType.Getter)]
    internal static class WakeSigThrottleSpoolUpStrengthPatch
    {
        private static void Postfix(TrailingPassiveSignature __instance, ref float __result)
        {
            if (!WakeSigThrottleSpoolUp.TryGet(__instance, out WakeSigThrottleSpoolUp.SpoolState s))
                return; // vanilla

            IReadOnlyStat stat = WakeSigThrottleSpoolUp.StrengthStat(__instance);
            float statValue = stat != null ? stat.Value : 1f;   // same fallback as vanilla
            __result = statValue * WakeSigThrottleSpoolUp.Factor(__instance, s, Time.time);
        }
    }

    /// <summary>
    /// Also updates the spool state every physics tick, so start/stop of thrust is noticed even
    /// if nothing reads Strength for a while (and so registration happens early, not only when
    /// something first looks at the wake).
    /// </summary>
    [HarmonyPatch(typeof(TrailingPassiveSignature), "FixedUpdate")]
    internal static class WakeSigThrottleSpoolUpTickPatch
    {
        private static void Postfix(TrailingPassiveSignature __instance)
        {
            if (!WakeSigThrottleSpoolUp.TryGet(__instance, out WakeSigThrottleSpoolUp.SpoolState s))
                return;
            WakeSigThrottleSpoolUp.Factor(__instance, s, Time.time);
        }
    }
}
