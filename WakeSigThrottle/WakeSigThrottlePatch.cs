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
    /// For ships whose hull has a WakeSigThrottle component, applies a wake signature
    /// modifier for every throttle setting, not just Flank.
    ///
    /// How it fits with vanilla:
    ///  - Flank still uses vanilla's own _flankWakeModifier; we only change its value.
    ///    The original method keeps adding and removing it as before.
    ///  - Every other throttle uses our own modifier source per ship, so the original
    ///    method's RemoveModifier(_flankWakeModifier) can't remove it.
    ///  - The original method still runs afterwards and fires OnSignatureSizeChanged,
    ///    so the UI and sensors refresh.
    /// </summary>
    [HarmonyPatch(typeof(ShipController), "UpdateFlankWakeModifier")]
    internal static class WakeSigThrottlePatch
    {
        // Set to false once everything works.
        private const bool DebugLog = true;

        private const string WakeStat = "hull-sigpower-wake";

        private static readonly AccessTools.FieldRef<ShipController, FreeModifierSource> FlankMod =
            AccessTools.FieldRefAccess<ShipController, FreeModifierSource>("_flankWakeModifier");

        private static readonly AccessTools.FieldRef<ShipController, MovementSpeed> Throttle =
            AccessTools.FieldRefAccess<ShipController, MovementSpeed>("_throttle");

        private static readonly AccessTools.FieldRef<ShipController, TrailingPassiveSignature> WakeSig =
            AccessTools.FieldRefAccess<ShipController, TrailingPassiveSignature>("_wake");

        private class State
        {
            public WakeSigThrottle Override;   // null -> vanilla hull, do nothing
            public FreeModifierSource ThrottleSource;
        }

        private static readonly ConditionalWeakTable<ShipController, State> States =
            new ConditionalWeakTable<ShipController, State>();

        private static void Log(string msg)
        {
            if (DebugLog) Debug.Log("[WakeSigThrottle] " + msg);
        }

        private static void Prefix(ShipController __instance)
        {
            MovementSpeed throttle = Throttle(__instance);
            BaseHull hull = __instance.Ship?.Hull;
            Log($"Prefix called. Throttle={throttle}, hull={(hull != null ? hull.ClassName : "NULL")}");

            if (hull == null)
                return; // hull not set yet; try again on the next throttle change

            if (!States.TryGetValue(__instance, out State state))
            {
                state = new State { Override = hull.GetComponent<WakeSigThrottle>() };
                Log($"First call for {hull.ClassName} ({hull.SaveKey}). WakeSigThrottle found: {state.Override != null}");

                if (state.Override != null)
                {
                    // Register this ship's wake for smoothing BEFORE any modifier changes,
                    // so the smoothing starts from the current (unchanged) strength.
                    WakeSigThrottleSmoothing.Register(WakeSig(__instance), state.Override);

                    string label = string.IsNullOrEmpty(state.Override.ModifierLabel)
                        ? "$SHIPSTAT_MOD_FLANKSPEED"
                        : state.Override.ModifierLabel;
                    state.ThrottleSource = new FreeModifierSource(label, new StatModifier(WakeStat, 0f, 0f));

                    // Set Flank to our value. Remove first in case it's already applied;
                    // the original method re-adds it right after this if we're at Flank.
                    FreeModifierSource flank = FlankMod(__instance);
                    hull.StatSigpowerWake.RemoveModifier(flank);
                    flank.Modifier = new StatModifier(WakeStat, 0f, state.Override.Flank);
                }
                States.Add(__instance, state);
            }

            if (state.Override == null)
                return; // vanilla hull

            float before = hull.StatSigpowerWake.Value;

            // Non-Flank throttles: always remove, then add again with the current value if non-zero.
            hull.StatSigpowerWake.RemoveModifier(state.ThrottleSource);

            if (throttle == MovementSpeed.Flank)
            {
                Log($"Flank: our throttle modifier removed, vanilla code adds Flank modifier ({state.Override.Flank}).");
                return;
            }

            float value = GetValue(state.Override, throttle);
            if (value != 0f)
            {
                state.ThrottleSource.Modifier = new StatModifier(WakeStat, 0f, value);
                hull.StatSigpowerWake.AddModifier(state.ThrottleSource, state.ThrottleSource.Modifier);
            }

            Log($"{throttle}: modifier {value}. Wake stat {before} -> {hull.StatSigpowerWake.Value}");
        }

        private static float GetValue(WakeSigThrottle o, MovementSpeed throttle)
        {
            switch (throttle)
            {
                case MovementSpeed.FlightQuarters: return o.FlightQuarters;
                case MovementSpeed.OneThird:       return o.OneThird;
                case MovementSpeed.TwoThirds:      return o.TwoThirds;
                case MovementSpeed.Full:           return o.Full;
                default:                           return 0f;
            }
        }
    }
}
