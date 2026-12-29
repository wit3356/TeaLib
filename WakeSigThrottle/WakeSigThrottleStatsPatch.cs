using System.Collections.Generic;
using System.Linq;
using Game;
using Game.UI;
using HarmonyLib;
using Ships;
using UnityEngine;
using Utility;
using Utility.Localization;

namespace ThrottleWakeSignature
{
    /// <summary>
    /// Adds a "Wake by Throttle" block to the Signatures section of the ship stats
    /// (BaseHull.EditorFormatHullStats), below the vanilla "Wake Signature Strength" row,
    /// which is left untouched.
    ///
    /// Only for hulls with a WakeSigThrottle component. One row per throttle setting, e.g.
    ///     FQ      126 (-30%)
    /// = wake strength at that throttle with ALL current modifiers (drives, components, ...)
    ///   plus the throttle modifier; the bracket is the total modifier, formatted exactly
    ///   like the vanilla row (same colours, literal shown separately if any).
    ///
    /// The stat itself is never modified here: the value is computed from a copy of the
    /// stat's modifier list using StatValue's own CalculateModifier, and the same clamping
    /// as StatValue.Recalculate. So no OnStatChanged events fire and nothing can loop.
    /// </summary>
    [HarmonyPatch(typeof(BaseHull), nameof(BaseHull.EditorFormatHullStats))]
    internal static class WakeSigThrottleStatsPatch
    {
        private static readonly (string Label, MovementSpeed Speed)[] Rows =
        {
            ("$ANDRAKE_WAKESIG_ROW_FQ|FQ|", MovementSpeed.FlightQuarters),
            ("$ANDRAKE_WAKESIG_ROW_ONETHIRD|1/3|", MovementSpeed.OneThird),
            ("$ANDRAKE_WAKESIG_ROW_TWOTHIRDS|2/3|", MovementSpeed.TwoThirds),
            ("$ANDRAKE_WAKESIG_ROW_FULL|Full|", MovementSpeed.Full),
            ("$ANDRAKE_WAKESIG_ROW_FLANK|Flank|", MovementSpeed.Flank),
        };

        private const string HeaderLabel = "$ANDRAKE_WAKESIG_HEADER|Wake by Throttle|";
        private const string RowIndent = "   ";

        // Wake values at or above this are shown in red (the number, not just the bracket).
        private const float WarningThreshold = 175f;

        private static readonly AccessTools.FieldRef<StatValue, Dictionary<IModifierSource, StatModifier>> Modifiers =
            AccessTools.FieldRefAccess<StatValue, Dictionary<IModifierSource, StatModifier>>("_modifiers");

        private delegate void CalculateModifierFn(StatValue self, IEnumerable<StatModifier> modifiers,
                                                  out float totalModifier, out float totalLiteral);

        // StatValue's private CalculateModifier: the game's own stacking-penalty math.
        private static readonly CalculateModifierFn CalculateModifier =
            AccessTools.MethodDelegate<CalculateModifierFn>(
                AccessTools.Method(typeof(StatValue), "CalculateModifier"));

        private static void Postfix(BaseHull __instance, ref List<(string, string)> sigs)
        {
            if (sigs == null)
                return;

            WakeSigThrottle settings = __instance.GetComponent<WakeSigThrottle>();
            if (settings == null)
                return; // not one of our hulls -> vanilla display only

            StatValue stat = __instance.StatSigpowerWake;

            // All modifiers currently on the stat, except our own live throttle modifier
            // (present in battle) so it isn't counted twice.
            IModifierSource liveSource = null;
            if (WakeSigThrottlePatch.TryGetByHull(__instance, out WakeSigThrottlePatch.State live))
                liveSource = live.Source;

            List<StatModifier> baseMods = Modifiers(stat)
                .Where(kv => kv.Key != liveSource)
                .Select(kv => kv.Value)
                .ToList();

            sigs.Add((HeaderLabel.Localize(), ""));

            foreach ((string label, MovementSpeed speed) in Rows)
            {
                float throttleMod = WakeSigThrottlePatch.GetValue(settings, speed);

                var mods = new List<StatModifier>(baseMods);
                if (throttleMod != 0f)
                    mods.Add(new StatModifier(WakeSigThrottlePatch.WakeStat, 0f, throttleMod));

                Compute(stat, mods, out float value, out float literal, out float modifier);

                // Vanilla row formatter: "216 (+20%)", same colours/format as the vanilla row.
                (string rowLabel, string rowText) =
                    StatValue.FormatStatTextRow(RowIndent + label.Localize(), stat.Unit, value, literal, modifier, stat.Attribute);

                // Colour the number itself red when the wake is at or above the warning threshold.
                float shown = value * stat.Attribute.TextValueMultiplier;
                if (shown >= WarningThreshold)
                {
                    string number = StatValue.FormatValueOnly(stat.Unit, shown);
                    if (rowText.StartsWith(number))
                        rowText = $"<color={GameColors.RedTextColor}>{number}</color>{rowText.Substring(number.Length)}";
                }

                sigs.Add((rowLabel, rowText));
            }
        }

        /// <summary>Same result as StatValue.Recalculate would give with this modifier list.</summary>
        private static void Compute(StatValue stat, IEnumerable<StatModifier> mods,
                                    out float value, out float literal, out float modifier)
        {
            CalculateModifier(stat, mods, out float totalModifier, out float totalLiteral);

            ShipStatAttribute attr = stat.Attribute;
            float num = stat.BaseValue + totalLiteral;
            modifier = Mathf.Clamp(totalModifier - 1f,
                attr.AsymmetricModifierBound ? attr.MinModifier : -attr.MaxModifier,
                attr.MaxModifier);
            literal = totalLiteral;
            value = Mathf.Clamp(num + modifier * num, attr.MinValue, attr.MaxValue);
        }
    }
}
