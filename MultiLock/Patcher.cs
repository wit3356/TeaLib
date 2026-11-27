using System;
using System.Linq;
using System.Reflection;
using Game.Orders.Tasks;
using Game.Units;
using HarmonyLib;
using MultiLock.Client;
using MultiLock.Server;

namespace MultiLock
{
    /// <summary>
    /// Applies all patches manually so each one logs success/failure separately.
    /// Every patch returns to vanilla behaviour for ships without the MultiLockMarker module.
    /// </summary>
    internal static class Patcher
    {
        public static void ApplyAll(Harmony harmony)
        {
            Type ship = typeof(ShipController);
            Type warshipReceiver = ship.GetInterfaces().FirstOrDefault(i => i.Name == "IWarshipOrderReceiver");
            if (warshipReceiver == null)
            {
                MLLog.Error("IWarshipOrderReceiver not found on ShipController. Lock patches NOT applied.");
            }
            else
            {
                // Explicit interface implementations: found through the interface map.
                Patch(harmony, FindInterfaceImpl(ship, warshipReceiver, "SetLockOrder"),
                    typeof(LockPatches), prefix: nameof(LockPatches.SetLockOrder_Prefix));

                Patch(harmony, FindInterfaceImpl(ship, warshipReceiver, "UnlockTarget"),
                    typeof(LockPatches), prefix: nameof(LockPatches.UnlockTarget_Prefix));
            }

            Patch(harmony, AccessTools.Method(typeof(LockTargetTask), "CompleteInternal"),
                typeof(LockPatches),
                prefix: nameof(LockPatches.CompleteInternal_Prefix),
                finalizer: nameof(LockPatches.CompleteInternal_Finalizer));

            Patch(harmony, AccessTools.Method(ship, "CancelLockOrders"),
                typeof(LockPatches), prefix: nameof(LockPatches.CancelLockOrders_Prefix));

            Patch(harmony, AccessTools.Method(ship, "FixedUpdate"),
                typeof(LockPatches), postfix: nameof(LockPatches.FixedUpdate_Postfix));

            // Client side
            Patch(harmony, AccessTools.Method(ship, "HandleOrderRecordsChanged"),
                typeof(ClientLockTracker), postfix: nameof(ClientLockTracker.OrderRecordsChanged_Postfix));

            Patch(harmony, AccessTools.Method(ship, "ProcessInputAsSelected"),
                typeof(LockHotkey), postfix: nameof(LockHotkey.ProcessInputAsSelected_Postfix));

            // Client side: one lock line per lock order (vanilla draws only the first).
            Patch(harmony, AccessTools.Method(ship, "GetLockEngagement"),
                typeof(LockLines), postfix: nameof(LockLines.GetLockEngagement_Postfix));

            // Client side: track links in our SYSTEM chat reports survive hover (vanilla system lines have no links).
            Patch(harmony, AccessTools.Method(typeof(global::UI.ChatWindow), "ClearHighlightedTrackLink"),
                typeof(ChatLinkPatches), prefix: nameof(ChatLinkPatches.ClearHighlightedTrackLink_Prefix));
        }

        private static MethodInfo FindInterfaceImpl(Type implementation, Type iface, string methodName)
        {
            InterfaceMapping map = implementation.GetInterfaceMap(iface);
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                if (map.InterfaceMethods[i].Name == methodName)
                    return map.TargetMethods[i];
            }
            return null;
        }

        private static void Patch(Harmony harmony, MethodBase original, Type patchClass,
            string prefix = null, string postfix = null, string finalizer = null)
        {
            string label = original == null ? "<null>" : original.DeclaringType?.Name + "." + original.Name;
            if (original == null)
            {
                MLLog.Error("Patch target not found: " + (prefix ?? postfix ?? finalizer));
                return;
            }

            try
            {
                harmony.Patch(original,
                    prefix: prefix != null ? new HarmonyMethod(AccessTools.Method(patchClass, prefix)) : null,
                    postfix: postfix != null ? new HarmonyMethod(AccessTools.Method(patchClass, postfix)) : null,
                    finalizer: finalizer != null ? new HarmonyMethod(AccessTools.Method(patchClass, finalizer)) : null);
                MLLog.Verbose("Patched " + label);
            }
            catch (Exception e)
            {
                MLLog.Error("Failed to patch " + label + ": " + e);
            }
        }
    }
}
