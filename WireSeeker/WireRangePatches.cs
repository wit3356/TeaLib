// WireRangePatches - shows the wire length as the missile's range.
//
// Verified in the decompiled vanilla code:
//   ModularMissile.MaxRange (public override float, getter) = engine-only range. Used by
//   Missile.GetTooltipText ("Range: ..."), BaseCellLauncherComponent / BaseTubeLauncherComponent
//   .MaxEffectiveRange (range rings, AI firing distance) and the turreted launcher in-range check.
//   ModularMissile.GetTooltipText (public override string) = base text + guidance + support list.
//   RuntimeMissileSeeker.Mode (public SeekerMode), set from the descriptor in OnAdded.
//
// 1. MaxRange postfix: if the missile's wire seeker is a TARGETING seeker, range becomes the
//    shorter of the engine range and the wire length. As a validator the wire does not stop
//    guidance, so the range stays vanilla.
// 2. Tooltip postfix: adds a "Wire Length" line after the Speed line (or at the end).
//
// Only missiles carrying RuntimeWireCommandSeeker are touched. Each postfix is wrapped in
// try/catch so a wire bug can never break vanilla range or tooltip code.

using System;
using System.Reflection;
using HarmonyLib;
using Munitions.ModularMissiles;
using Munitions.ModularMissiles.Descriptors.Seekers;
using UnityEngine;

namespace AndrakeWireSeeker
{
    [HarmonyPatch]
    internal static class Patch_ModularMissileMaxRange
    {
        static MethodBase TargetMethod() => WirePatchUtil.Require(
            AccessTools.DeclaredPropertyGetter(typeof(ModularMissile), "MaxRange"),
            "Munitions.ModularMissiles.ModularMissile.MaxRange (getter)");

        static void Postfix(ModularMissile __instance, ref float __result)
        {
            try
            {
                if (__instance == null) return;
                RuntimeWireCommandSeeker seeker = __instance.GetComponent<RuntimeWireCommandSeeker>();
                if (seeker == null || seeker.Mode != SeekerMode.Targeting) return;
                float wire = seeker.WireLengthUnits;
                if (wire > 0f && wire < __result)
                    __result = wire;
            }
            catch (Exception e)
            {
                WireRangeUtil.LogOnce(e);
            }
        }
    }

    [HarmonyPatch]
    internal static class Patch_ModularMissileTooltip
    {
        static MethodBase TargetMethod() => WirePatchUtil.Require(
            AccessTools.DeclaredMethod(typeof(ModularMissile), "GetTooltipText", Type.EmptyTypes),
            "Munitions.ModularMissiles.ModularMissile.GetTooltipText");

        static void Postfix(ModularMissile __instance, ref string __result)
        {
            try
            {
                if (__instance == null || __result == null) return;
                RuntimeWireCommandSeeker seeker = __instance.GetComponent<RuntimeWireCommandSeeker>();
                if (seeker == null) return;

                string line = $"\n$ANDRAKE_WIRE_TOOLTIP_LENGTH|Wire Length|: {(seeker.WireLengthUnits * 10f).ToString("N0")} $UNIT_METERS";
                if (seeker.WireMaxHP > 0f)
                    line += $"\n$ANDRAKE_WIRE_TOOLTIP_HP|Wire HP|: {seeker.WireMaxHP.ToString("N0")}";

                // Put it right after vanilla's Speed line if we can find it.
                int speed = __result.IndexOf("$MISSILESTAT_SPEED", StringComparison.Ordinal);
                int lineEnd = speed >= 0 ? __result.IndexOf('\n', speed) : -1;
                if (speed >= 0 && lineEnd >= 0)
                    __result = __result.Insert(lineEnd, line);
                else
                    __result += line;
            }
            catch (Exception e)
            {
                WireRangeUtil.LogOnce(e);
            }
        }
    }

    internal static class WireRangeUtil
    {
        private static bool _errorLogged;

        public static void LogOnce(Exception e)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            Debug.LogError("[AndrakeWire] Error in the wire range/tooltip patch (logged once): " + e);
        }
    }
}
