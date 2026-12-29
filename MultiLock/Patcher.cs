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
    ///
    /// All-or-nothing: the patches depend on each other (e.g. UnlockTarget needs the CompleteInternal
    /// prefix to know which order ends). If ANY patch fails, every patch with our Harmony ID is removed
    /// and the whole mod stays off (pure vanilla).
    /// </summary>
    internal static class Patcher
    {
        /// <summary>Returns true if every patch was applied. On false, nothing of ours stays patched.</summary>
        public static bool ApplyAll(Harmony harmony)
        {
            bool ok;
            try
            {
                ok = ApplyAllInternal(harmony);
            }
            catch (Exception e)
            {
                MLLog.Error("Patching threw: " + e);
                ok = false;
            }

            if (ok)
                return true;

            MLLog.Error("At least one patch failed. Removing all MultiLock patches; the mod is OFF (vanilla locks).");
            // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
            try { harmony.UnpatchAll(EntryPoint.HarmonyId); }
            catch (Exception e) { MLLog.Error("Unpatch after failure also failed: " + e); }
            return false;
        }

        private static bool ApplyAllInternal(Harmony harmony)
        {
            bool ok = true;
            Type ship = typeof(ShipController);
            Type warshipReceiver = ship.GetInterfaces().FirstOrDefault(i => i.Name == "IWarshipOrderReceiver");
            if (warshipReceiver == null)
            {
                MLLog.Error("IWarshipOrderReceiver not found on ShipController.");
                return false;
            }

            // Explicit interface implementations: found through the interface map.
            ok &= Patch(harmony, FindInterfaceImpl(ship, warshipReceiver, "SetLockOrder"),
                typeof(LockPatches), prefix: nameof(LockPatches.SetLockOrder_Prefix));

            ok &= Patch(harmony, FindInterfaceImpl(ship, warshipReceiver, "UnlockTarget"),
                typeof(LockPatches), prefix: nameof(LockPatches.UnlockTarget_Prefix));

            ok &= Patch(harmony, AccessTools.Method(typeof(LockTargetTask), "CompleteInternal"),
                typeof(LockPatches),
                prefix: nameof(LockPatches.CompleteInternal_Prefix),
                finalizer: nameof(LockPatches.CompleteInternal_Finalizer));

            ok &= Patch(harmony, AccessTools.Method(ship, "CancelLockOrders"),
                typeof(LockPatches), prefix: nameof(LockPatches.CancelLockOrders_Prefix));

            ok &= Patch(harmony, AccessTools.Method(ship, "FixedUpdate"),
                typeof(LockPatches), postfix: nameof(LockPatches.FixedUpdate_Postfix));

            // Client side
            ok &= Patch(harmony, AccessTools.Method(ship, "HandleOrderRecordsChanged"),
                typeof(ClientLockTracker), postfix: nameof(ClientLockTracker.OrderRecordsChanged_Postfix));

            ok &= Patch(harmony, AccessTools.Method(ship, "ProcessInputAsSelected"),
                typeof(LockHotkey), postfix: nameof(LockHotkey.ProcessInputAsSelected_Postfix));

            // Client side: one lock line per lock order (vanilla draws only the first).
            ok &= Patch(harmony, AccessTools.Method(ship, "GetLockEngagement"),
                typeof(LockLines), postfix: nameof(LockLines.GetLockEngagement_Postfix));

            // Client side: track links in our SYSTEM chat reports survive hover (vanilla system lines have no links).
            ok &= Patch(harmony, AccessTools.Method(typeof(global::UI.ChatWindow), "ClearHighlightedTrackLink"),
                typeof(ChatLinkPatches), prefix: nameof(ChatLinkPatches.ClearHighlightedTrackLink_Prefix));

            return ok;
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

        private static bool Patch(Harmony harmony, MethodBase original, Type patchClass,
            string prefix = null, string postfix = null, string finalizer = null)
        {
            string name = prefix ?? postfix ?? finalizer;
            if (original == null)
            {
                MLLog.Error("Patch target not found for: " + name);
                return false;
            }

            string label = original.DeclaringType?.Name + "." + original.Name;
            try
            {
                MethodInfo pre = Resolve(patchClass, prefix);
                MethodInfo post = Resolve(patchClass, postfix);
                MethodInfo fin = Resolve(patchClass, finalizer);
                if ((prefix != null && pre == null) || (postfix != null && post == null) || (finalizer != null && fin == null))
                {
                    MLLog.Error("Patch method not found in " + patchClass.Name + " for " + label);
                    return false;
                }

                harmony.Patch(original,
                    prefix: pre != null ? new HarmonyMethod(pre) : null,
                    postfix: post != null ? new HarmonyMethod(post) : null,
                    finalizer: fin != null ? new HarmonyMethod(fin) : null);
                MLLog.Verbose("Patched " + label);
                return true;
            }
            catch (Exception e)
            {
                MLLog.Error("Failed to patch " + label + ": " + e);
                return false;
            }
        }

        private static MethodInfo Resolve(Type patchClass, string methodName)
        {
            return methodName != null ? AccessTools.Method(patchClass, methodName) : null;
        }
    }
}
