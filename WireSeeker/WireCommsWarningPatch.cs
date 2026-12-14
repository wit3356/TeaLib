// WireCommsWarningPatch - OPTIONAL, cosmetic, client UI only. Safe to delete this file.
//
// Wire missiles keep RequiresCommunicator = true (so small craft treat them as command
// missiles). Side effect: the ship weapon panel blinks "comms off" when the ship's comms are
// down, even for NON-JAMMABLE wire missiles that don't need comms. This postfix stops that
// blinking warning for non-jammable wire missiles only.
//
// Vanilla source: Game.UI.BaseWeaponItem.UpdateDetailText starts the warning coroutine when
//   _validTargetingMode && _group.RequiresCommunicator && !SelectedShip.Comms.EnabledAndFunctional
// Known limitation: in that exact situation vanilla skips its range / "ineffective" warnings,
// so after we stop the comms warning those are not shown either (the normal detail text is).
//
// Uses reflection (Traverse) for protected/private members so it compiles without depending
// on their exact declarations.

using System;
using HarmonyLib;
using UnityEngine;

namespace AndrakeWireSeeker
{
    [HarmonyPatch]
    internal static class Patch_BaseWeaponItem_UpdateDetailText
    {
        private static bool _errorLogged;

        static System.Reflection.MethodBase TargetMethod() => WirePatchUtil.Require(
            WirePatchUtil.FindDeclared("Game.UI.BaseWeaponItem", "UpdateDetailText", 0),
            "Game.UI.BaseWeaponItem.UpdateDetailText");

        static void Postfix(MonoBehaviour __instance, ref Coroutine ____warningCoroutine)
        {
            if (____warningCoroutine == null) return;
            try
            {
                Traverse item = Traverse.Create(__instance);
                if (!item.Property("_validTargetingMode").GetValue<bool>()) return;

                object group = item.Property("_group").GetValue();
                if (group == null) return;
                Traverse groupT = Traverse.Create(group);
                if (!groupT.Property("RequiresCommunicator").GetValue<bool>()) return;
                if (!WireUtil.IsNonJammableWireMissile(groupT.Property("SelectedAmmoType").GetValue())) return;

                object wepList = item.Property("_wepList").GetValue();
                if (wepList == null) return;
                object ship = Traverse.Create(wepList).Property("SelectedShip").GetValue();
                if (ship == null) return;
                object comms = Traverse.Create(ship).Property("Comms").GetValue();
                if (comms == null) return;
                if (Traverse.Create(comms).Property("EnabledAndFunctional").GetValue<bool>()) return; // warning was something else

                __instance.StopCoroutine(____warningCoroutine);
                ____warningCoroutine = null;
                item.Method("UpdateDetailTextInternal").GetValue(); // restore the normal detail text
            }
            catch (Exception e)
            {
                if (_errorLogged) return;
                _errorLogged = true;
                Debug.LogError("[AndrakeWire] Comms-warning UI patch error (logged once): " + e);
            }
        }
    }
}
