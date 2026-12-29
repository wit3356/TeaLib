using System.Runtime.CompilerServices;
using Game.Sensors;
using Game.Units;
using HarmonyLib;
using Ships;
using UnityEngine;
using Utility;
using Utility.Localization;

namespace ThrottleWakeSignature
{
    /// <summary>
    /// For ships whose hull has a WakeSigThrottle component, replaces vanilla's Flank-only wake
    /// modifier with ONE modifier of our own that covers every throttle setting (Flank included)
    /// and fades its percentage over time towards the new target.
    ///
    /// Because the stat modifier itself fades, everything stays consistent:
    ///   - the hover tooltip shows the current, fading percentage (e.g. +33% -> +20% -> ... -> -50%),
    ///   - TrailingPassiveSignature.Strength (vanilla code, untouched) reads the same live stat,
    ///   - passive missile seekers and craft sensors see that same value.
    ///
    /// Vanilla hulls: the prefix returns true immediately and vanilla runs as before.
    /// Our hulls: the prefix does the work and returns false, so vanilla's Flank modifier is never
    /// added for them (our modifier carries the Flank value instead).
    ///
    /// The fade is ticked from TrailingPassiveSignature.FixedUpdate (see WakeSigThrottleTickPatch).
    /// </summary>
    [HarmonyPatch(typeof(ShipController), "UpdateFlankWakeModifier")]
    internal static class WakeSigThrottlePatch
    {
        // Set to false once everything works.
        internal const bool DebugLog = false;

        internal const string WakeStat = "hull-sigpower-wake";

        // How often (seconds) the fading modifier is re-applied while a fade is running.
        // Smaller = smoother tooltip, more stat recalculations. 0.25s is plenty.
        internal const float UpdateInterval = 0.25f;

        private static readonly AccessTools.FieldRef<ShipController, FreeModifierSource> FlankMod =
            AccessTools.FieldRefAccess<ShipController, FreeModifierSource>("_flankWakeModifier");

        private static readonly AccessTools.FieldRef<ShipController, MovementSpeed> Throttle =
            AccessTools.FieldRefAccess<ShipController, MovementSpeed>("_throttle");

        private static readonly AccessTools.FieldRef<ShipController, TrailingPassiveSignature> WakeSig =
            AccessTools.FieldRefAccess<ShipController, TrailingPassiveSignature>("_wake");

        // Backing field of the OnSignatureSizeChanged event, so we can raise it ourselves
        // (vanilla raises it at the end of UpdateFlankWakeModifier, which we skip for our hulls).
        private static readonly AccessTools.FieldRef<ShipController, ShipController.GenericShipChanged> SigChangedEvent =
            AccessTools.FieldRefAccess<ShipController, ShipController.GenericShipChanged>("OnSignatureSizeChanged");

        internal class State
        {
            public ShipController Controller;
            public BaseHull Hull;
            public WakeSigThrottle Settings;      // null -> vanilla hull
            public FreeModifierSource Source;     // our single wake modifier

            public float Applied;                 // percentage currently on the stat
            public float From;                    // fade start percentage
            public float To;                      // fade target percentage
            public float Start;                   // fade start time
            public float Duration;                // fade length (0 = instant)
            public float LastApplyTime;

            public bool Fading => !Mathf.Approximately(Applied, To);

            public float ValueAt(float now)
            {
                return Duration <= 0f ? To : Mathf.Lerp(From, To, (now - Start) / Duration);
            }
        }

        private static readonly ConditionalWeakTable<ShipController, State> States =
            new ConditionalWeakTable<ShipController, State>();

        // Lets the FixedUpdate tick find the state from the wake signature.
        private static readonly ConditionalWeakTable<TrailingPassiveSignature, State> ByWake =
            new ConditionalWeakTable<TrailingPassiveSignature, State>();

        internal static void Log(string msg)
        {
            if (DebugLog) Debug.Log("[WakeSigThrottle] " + msg);
        }

        // Lets the stats display find the live state from the hull (in battle).
        private static readonly ConditionalWeakTable<BaseHull, State> ByHull =
            new ConditionalWeakTable<BaseHull, State>();

        internal static bool TryGetByWake(TrailingPassiveSignature wake, out State state)
        {
            return ByWake.TryGetValue(wake, out state);
        }

        internal static bool TryGetByHull(BaseHull hull, out State state)
        {
            return ByHull.TryGetValue(hull, out state);
        }

        internal static float GetValue(WakeSigThrottle o, MovementSpeed throttle)
        {
            switch (throttle)
            {
                case MovementSpeed.FlightQuarters: return o.FlightQuarters;
                case MovementSpeed.OneThird:       return o.OneThird;
                case MovementSpeed.TwoThirds:      return o.TwoThirds;
                case MovementSpeed.Full:           return o.Full;
                case MovementSpeed.Flank:          return o.Flank;
                default:                           return 0f;
            }
        }

        /// <summary>
        /// Creates the per-ship state once. For our hulls it also applies the CURRENT throttle's
        /// value immediately (no fade), so the wake is right from spawn, not only after the first
        /// throttle change. Called from the prefix and from the first wake FixedUpdate
        /// (via WakeSigThrottleSpoolUp.TryGet), whichever comes first.
        /// Returns null if the ship isn't set up yet.
        /// </summary>
        internal static State GetOrCreate(ShipController controller)
        {
            if (States.TryGetValue(controller, out State state))
                return state;

            BaseHull hull = controller.Ship?.Hull;
            if (hull == null)
                return null; // not ready yet; try again later

            state = new State
            {
                Controller = controller,
                Hull = hull,
                Settings = hull.GetComponent<WakeSigThrottle>()
            };
            Log($"Init {hull.ClassName} ({hull.SaveKey}). WakeSigThrottle found: {state.Settings != null}");

            if (state.Settings != null)
            {
                // Label: "$TOKEN|English|" or plain text from the prefab; empty = vanilla Flank label.
                string label = string.IsNullOrEmpty(state.Settings.ModifierLabel)
                    ? "$SHIPSTAT_MOD_FLANKSPEED"
                    : state.Settings.ModifierLabel;
                state.Source = new FreeModifierSource(label.Localize(), new StatModifier(WakeStat, 0f, 0f));

                // Current throttle's target, applied below without fading.
                float now = Time.time;
                float target = GetValue(state.Settings, Throttle(controller));
                state.Applied = 0f;
                state.From = state.To = target;
                state.Start = state.LastApplyTime = now;
                state.Duration = 0f;
            }

            // Register BEFORE anything below raises stat/ship events, so a re-entrant call
            // (an event handler reaching UpdateFlankWakeModifier) finds this state instead of
            // creating a second one and hitting "key already exists" in the tables.
            States.Add(controller, state);
            if (state.Settings == null)
                return state;

            TrailingPassiveSignature wake = WakeSig(controller);
            if (wake != null)
                ByWake.Add(wake, state);
            ByHull.Add(hull, state);

            // Our modifier replaces vanilla's Flank modifier on this hull.
            hull.StatSigpowerWake.RemoveModifier(FlankMod(controller));

            Apply(state, Time.time);
            return state;
        }

        private static bool Prefix(ShipController __instance)
        {
            MovementSpeed throttle = Throttle(__instance);
            State state = GetOrCreate(__instance);

            if (state == null)
                return true; // hull not set yet; let vanilla handle this call
            if (state.Settings == null)
                return true; // vanilla hull -> run vanilla

            float now = Time.time;
            float target = GetValue(state.Settings, throttle);

            // Same target as already applied/fading to (e.g. SetThrottle called again with the same
            // value, or GetOrCreate just applied it): don't restart the fade, just keep vanilla off.
            if (Mathf.Approximately(target, state.To))
                return false;

            // Start a fade from wherever we are now to the new throttle's value.
            float current = state.ValueAt(now);

            state.From = current;
            state.To = target;
            state.Start = now;
            state.Duration = target < current ? state.Settings.DecayTime : state.Settings.RiseTime;

            Log($"{throttle}: fading wake modifier {current:+0.##;-0.##;0} -> {target:+0.##;-0.##;0} over {state.Duration}s");

            Apply(state, now); // applies immediately (instant if Duration is 0)
            return false;      // skip vanilla for our hulls
        }

        /// <summary>Puts the current fade value on the stat and notifies listeners.</summary>
        internal static void Apply(State state, float now)
        {
            float value = state.ValueAt(now);
            if ((now - state.Start) >= state.Duration)
                value = state.To; // snap exactly to the target at the end

            state.LastApplyTime = now;
            if (Mathf.Approximately(value, state.Applied))
                return; // nothing visible changed

            StatValue stat = state.Hull.StatSigpowerWake;
            if (Mathf.Approximately(value, 0f))
            {
                stat.RemoveModifier(state.Source);
            }
            else
            {
                // AddModifier replaces the existing entry for the same source (one recalculation).
                state.Source.Modifier = new StatModifier(WakeStat, 0f, value);
                stat.AddModifier(state.Source, state.Source.Modifier);
            }
            state.Applied = value;

            // Same as vanilla: each listener runs in its own try/catch (Utility.EventHelpers).
            SigChangedEvent(state.Controller).SafeInvokeEvent(state.Controller);
        }

    }

    /// <summary>
    /// Advances running fades. Piggybacks on TrailingPassiveSignature.FixedUpdate, which every
    /// ship's wake already runs; wakes that aren't ours return immediately.
    /// </summary>
    [HarmonyPatch(typeof(TrailingPassiveSignature), "FixedUpdate")]
    internal static class WakeSigThrottleTickPatch
    {
        private static void Postfix(TrailingPassiveSignature __instance)
        {
            if (!WakeSigThrottlePatch.TryGetByWake(__instance, out WakeSigThrottlePatch.State state))
                return;
            if (!state.Fading)
                return;

            float now = Time.time;
            bool finished = (now - state.Start) >= state.Duration;
            if (!finished && now - state.LastApplyTime < WakeSigThrottlePatch.UpdateInterval)
                return;

            WakeSigThrottlePatch.Apply(state, now);
        }
    }
}
