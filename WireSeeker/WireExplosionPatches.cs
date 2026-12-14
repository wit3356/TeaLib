// WireExplosionPatches - Harmony prefixes that report explosions to WireRegistry.
//
// Covered (all verified in the decompiled vanilla code):
//   MunitionsHelpers.HitAllDamageableInArea  - modular frag warheads, splash shells, cluster shells (sphere)
//   AOEExplosionEffectModule.Play            - generic AoE effect                                (sphere)
//   MissileFragmentationWarhead.Detonate     - legacy frag warhead                               (sphere)
//   LightweightAirburstFragShell.Detonate    - airburst flak: cone along LastVelocity, _blastAngle
//   LightweightProximityShell.Detonate       - proximity shells: cone toward hit point, _expRayAngle
// Skipped on purpose (they explode inside the struck ship; the collision check covers wires
// through that ship): explosive cannon shells, kinetic penetrator warhead, legacy HE impact.
//
// Private targets are looked up by name in TargetMethod. If a game update renames anything,
// TargetMethod throws, PatchAll fails, and the entry point removes all of this DLL's patches.
// Every prefix is wrapped in try/catch so a wire bug can never break a vanilla explosion.
// Reports only do work on the server (checked in WireRegistry).

using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Munitions;
using UnityEngine;

namespace AndrakeWireSeeker
{
    internal static class WirePatchUtil
    {
        private static bool _errorLogged;

        public static MethodBase Require(MethodBase method, string what)
        {
            if (method == null)
                throw new MissingMethodException("[AndrakeWire] Patch target not found: " + what);
            return method;
        }

        public static MethodBase FindDeclared(string typeName, string methodName, int parameterCount)
        {
            Type type = AccessTools.TypeByName(typeName);
            if (type == null) return null;
            return AccessTools.GetDeclaredMethods(type)
                .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == parameterCount);
        }

        public static void LogOnce(Exception e)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            Debug.LogError("[AndrakeWire] Error while reporting an explosion (logged once): " + e);
        }
    }

    [HarmonyPatch]
    internal static class Patch_HitAllDamageableInArea
    {
        static MethodBase TargetMethod() => WirePatchUtil.Require(
            WirePatchUtil.FindDeclared("Munitions.MunitionsHelpers", "HitAllDamageableInArea", 5),
            "Munitions.MunitionsHelpers.HitAllDamageableInArea");

        static void Prefix(Vector3 position, float radius)
        {
            try { WireRegistry.ReportSphere(position, radius, WireExplosionType.Area); }
            catch (Exception e) { WirePatchUtil.LogOnce(e); }
        }
    }

    [HarmonyPatch]
    internal static class Patch_AOEExplosionEffectModule_Play
    {
        static MethodBase TargetMethod() => WirePatchUtil.Require(
            WirePatchUtil.FindDeclared("Munitions.AOEExplosionEffectModule", "Play", 0),
            "Munitions.AOEExplosionEffectModule.Play");

        static void Prefix(Component __instance, float ____blastRadius)
        {
            try
            {
                // Vanilla only explodes when the object is active (and on the host).
                if (__instance == null || !__instance.gameObject.activeInHierarchy) return;
                WireRegistry.ReportSphere(__instance.transform.position, ____blastRadius, WireExplosionType.AoEModule);
            }
            catch (Exception e) { WirePatchUtil.LogOnce(e); }
        }
    }

    [HarmonyPatch]
    internal static class Patch_MissileFragmentationWarhead_Detonate
    {
        static MethodBase TargetMethod() => WirePatchUtil.Require(
            WirePatchUtil.FindDeclared("Munitions.MissileFragmentationWarhead", "Detonate", 5),
            "Munitions.MissileFragmentationWarhead.Detonate");

        static void Prefix(Component __instance, float ____blastRadius)
        {
            try
            {
                if (__instance == null) return;
                WireRegistry.ReportSphere(__instance.transform.position, ____blastRadius, WireExplosionType.LegacyFrag);
            }
            catch (Exception e) { WirePatchUtil.LogOnce(e); }
        }
    }

    [HarmonyPatch]
    internal static class Patch_LightweightAirburstFragShell_Detonate
    {
        static MethodBase TargetMethod() => WirePatchUtil.Require(
            WirePatchUtil.FindDeclared("Munitions.LightweightAirburstFragShell", "Detonate", 1),
            "Munitions.LightweightAirburstFragShell.Detonate(attachedTo)");

        // Vanilla: fragments hit targets whose angle from the shell's LastVelocity is <= _blastAngle,
        // within _blastRadius. _blastAngle >= 180 means a full sphere.
        // LightweightKineticMunitionContainer is public; LastVelocity is a public property on its
        // base class LookaheadMunitionBase (verified in the decompile).
        static void Prefix(LightweightKineticMunitionContainer attachedTo, float ____blastRadius, float ____blastAngle)
        {
            try
            {
                if (attachedTo == null) return;
                Vector3 origin = attachedTo.transform.position;
                if (____blastAngle >= 180f)
                {
                    WireRegistry.ReportSphere(origin, ____blastRadius, WireExplosionType.AirburstFlak);
                    return;
                }
                WireRegistry.ReportCone(origin, attachedTo.LastVelocity, ____blastAngle, ____blastRadius, WireExplosionType.AirburstFlak);
            }
            catch (Exception e) { WirePatchUtil.LogOnce(e); }
        }
    }

    [HarmonyPatch]
    internal static class Patch_LightweightProximityShell_Detonate
    {
        static MethodBase TargetMethod() => WirePatchUtil.Require(
            WirePatchUtil.FindDeclared("Munitions.LightweightProximityShell", "Detonate", 6),
            "Munitions.LightweightProximityShell.Detonate(attachedTo, hitObject, hitInfo, out, out, out)");

        // Vanilla: _expRayCount rays from the shell position, in a cone of _expRayAngle
        // (half-angle, as for RandomRayInCone) toward hitInfo.Point, each _expRayLength long.
        // _expRayAngle / _expRayLength are protected fields declared in LightweightProximityShell.
        static void Prefix(LightweightKineticMunitionContainer attachedTo, MunitionHitInfo hitInfo, float ____expRayAngle, float ____expRayLength)
        {
            try
            {
                if (attachedTo == null || hitInfo == null) return;
                Vector3 origin = attachedTo.transform.position;
                WireRegistry.ReportCone(origin, hitInfo.Point - origin, ____expRayAngle, ____expRayLength, WireExplosionType.Proximity);
            }
            catch (Exception e) { WirePatchUtil.LogOnce(e); }
        }
    }
}
