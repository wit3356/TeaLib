// NestedSocketsEntry - mod entry point for the 0NestedSockets DLL (components that carry sockets, e.g. PD on a C5 roof).
//
// One entry point per DLL, own Harmony ID, all-or-nothing: if any target or reflected member is missing, or any
// patch fails, every patch of THIS ID is removed again and an error is logged.
//
// Patches (all act only on components with our NestedSocketHost marker; vanilla ships run the original code):
//   1. BaseHull.SetSocketComponent(HullSocket, HullComponent)  prefix: clear + hide the old host's sockets
//                                                              postfix: expose the new host's sockets
//   2. HullPartResourceConnected.UpdateWorkingState()          prefix: parts on a DESTROYED host stop working
//   3. ShipStatusDisplay.LinkShip(ShipController)              prefix: roof parts shown on the host's DC board piece
//      ShipStatusDisplay.LinkShipCampaignEditor(Ship)          prefix: same for the campaign editor
//   4. FleetCompositionSubmodeController.HandleCurrentShipConfigChanged(Ship)  postfix: refresh editor socket list
//
// No new network messages or sync: clients load the same SocketMap and run the same working-state check.

using System;
using System.Collections.Generic;
using System.Reflection;
using FleetEditor;
using Game.UI;
using Game.Units;
using HarmonyLib;
using Modding;
using Ships;
using UnityEngine;

namespace AndrakeNestedSockets
{
    public class NestedSocketsEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.nestedsockets";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(NestedSocketsEntry).Assembly.GetName();

            string missing = NestedSocketRegistry.FindMissingMember();
            if (missing != null)
            {
                Debug.LogError($"{NestedSocketRegistry.LogTag} {name.Name} {name.Version}: vanilla member {missing} not found. Nothing patched; turret roof sockets stay hidden.");
                return;
            }

            var targets = new List<(MethodBase target, string prefix, string postfix)>
            {
                (AccessTools.Method(typeof(BaseHull), nameof(BaseHull.SetSocketComponent), new[] { typeof(HullSocket), typeof(HullComponent) }),
                    nameof(SetSocketComponentPrefix), nameof(SetSocketComponentPostfix)),
                (AccessTools.Method(typeof(HullPartResourceConnected), nameof(HullPartResourceConnected.UpdateWorkingState), Type.EmptyTypes),
                    nameof(UpdateWorkingStatePrefix), null),
                (AccessTools.Method(typeof(ShipStatusDisplay), nameof(ShipStatusDisplay.LinkShip), new[] { typeof(ShipController) }),
                    nameof(LinkShipPrefix), null),
                (AccessTools.Method(typeof(ShipStatusDisplay), nameof(ShipStatusDisplay.LinkShipCampaignEditor), new[] { typeof(Ship) }),
                    nameof(LinkShipCampaignEditorPrefix), null),
                (AccessTools.Method(typeof(FleetCompositionSubmodeController), "HandleCurrentShipConfigChanged", new[] { typeof(Ship) }),
                    null, nameof(HandleCurrentShipConfigChangedPostfix)),
            };

            foreach (var t in targets)
            {
                if (t.target == null)
                {
                    Debug.LogError($"{NestedSocketRegistry.LogTag} {name.Name} {name.Version}: a patch target was not found (prefix {t.prefix}, postfix {t.postfix}). Nothing patched.");
                    return;
                }
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                foreach (var t in targets)
                {
                    harmony.Patch(t.target,
                        prefix: t.prefix != null ? new HarmonyMethod(typeof(NestedSocketsEntry), t.prefix) : null,
                        postfix: t.postfix != null ? new HarmonyMethod(typeof(NestedSocketsEntry), t.postfix) : null);
                }
                Debug.Log($"{NestedSocketRegistry.LogTag} Patches applied: {name.Name} {name.Version}.");
            }
            catch (Exception e)
            {
                Debug.LogError($"{NestedSocketRegistry.LogTag} Harmony patching failed: {e}");
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError($"{NestedSocketRegistry.LogTag} Unpatch after failure also failed: {e2}"); }
            }
        }

        // ---- 1. fit / remove ----
        // Parameter names match the original (socket, component); no __args (HarmonyX 2.5.5).

        private static void SetSocketComponentPrefix(BaseHull __instance, HullSocket socket)
        {
            try { NestedSocketRegistry.Unregister(__instance, socket); }
            catch (Exception e) { Debug.LogError($"{NestedSocketRegistry.LogTag} Unregister failed: {e}"); }
        }

        private static void SetSocketComponentPostfix(BaseHull __instance, HullSocket socket, HullComponent __result)
        {
            try { NestedSocketRegistry.Register(__instance, socket, __result); }
            catch (Exception e) { Debug.LogError($"{NestedSocketRegistry.LogTag} Register failed: {e}"); }
        }

        // ---- 2. destroyed host ----

        private static bool UpdateWorkingStatePrefix(HullPartResourceConnected __instance)
        {
            return !NestedSocketRegistry.ForceOffIfHostDestroyed(__instance);
        }

        // ---- 3. DC board ----

        private static void LinkShipPrefix(ShipStatusDisplay __instance, ShipController ship)
        {
            if (ship == null || ship.Ship == null) return;
            try { NestedSocketRegistry.AddNestedKeysToBoard(__instance, ship.Ship.Hull); }
            catch (Exception e) { Debug.LogError($"{NestedSocketRegistry.LogTag} DC board keys failed: {e}"); }
        }

        private static void LinkShipCampaignEditorPrefix(ShipStatusDisplay __instance, Ship ship)
        {
            if (ship == null) return;
            try { NestedSocketRegistry.AddNestedKeysToBoard(__instance, ship.Hull); }
            catch (Exception e) { Debug.LogError($"{NestedSocketRegistry.LogTag} DC board keys failed: {e}"); }
        }

        // ---- 4. fleet editor ----

        private static void HandleCurrentShipConfigChangedPostfix(FleetCompositionSubmodeController __instance, Ship ship)
        {
            try { NestedSocketRegistry.RefreshEditorIfNeeded(__instance, ship); }
            catch (Exception e) { Debug.LogError($"{NestedSocketRegistry.LogTag} Editor refresh failed: {e}"); }
        }
    }
}
