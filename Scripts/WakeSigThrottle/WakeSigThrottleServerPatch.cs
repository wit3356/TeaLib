using System;
using Game.Units;
using HarmonyLib;
using Mirror;
using Ships;
using UnityEngine;
using Utility;

namespace ThrottleWakeSignature
{
    /// <summary>
    /// Dedicated server support for hulls with WakeSigThrottle.
    ///
    /// Vanilla only calls UpdateFlankWakeModifier from the _throttle SyncVar hook, and Mirror's
    /// generated setter only runs that hook on the server when a local client is active (host).
    /// On a dedicated server the hook never runs server-side, so the server's copy of the ship
    /// never gets the throttle wake modifiers.
    ///
    /// This postfix calls UpdateFlankWakeModifier after SetThrottle, but ONLY when:
    ///   - we are the server,
    ///   - there is no local client (dedicated server; on a host the hook already ran),
    ///   - the hull has a WakeSigThrottle component.
    /// Vanilla ships and hosted games are unaffected.
    /// </summary>
    [HarmonyPatch(typeof(ShipController), nameof(ShipController.SetThrottle))]
    internal static class WakeSigThrottleServerPatch
    {
        private static readonly Action<ShipController> UpdateFlankWakeModifier =
            AccessTools.MethodDelegate<Action<ShipController>>(
                AccessTools.Method(typeof(ShipController), "UpdateFlankWakeModifier"));

        private static void Postfix(ShipController __instance)
        {
            if (!__instance.isServer || NetworkServer.localClientActive)
                return;

            BaseHull hull = __instance.Ship?.Hull;
            if (hull == null || hull.GetComponent<WakeSigThrottle>() == null)
                return;

            // Runs the (patched) method: WakeSigThrottlePatch prefix + vanilla body.
            UpdateFlankWakeModifier(__instance);
        }
    }
}
