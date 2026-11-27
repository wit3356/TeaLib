using System;
using Game.Orders.Tasks;
using Game.Sensors;
using Game.Units;

namespace MultiLock.Server
{
    /// <summary>
    /// Server-side Harmony patches. Every patch falls back to vanilla for ships without the module
    /// and on clients.
    /// </summary>
    internal static class LockPatches
    {
        // The LockTargetTask currently running CompleteInternal (it calls UnlockTarget with no arguments).
        private static LockTargetTask _completing;

        // ShipController.IWarshipOrderReceiver.SetLockOrder(LockTargetTask lockTask) : ITrack
        public static bool SetLockOrder_Prefix(ShipController __instance, LockTargetTask lockTask, ref ITrack __result)
        {
            if (ReferenceEquals(lockTask, null) || !__instance.isServer)
                return true;

            ShipLockState state = LockManager.GetState(__instance);
            if (state == null || !state.HasSlots)
                return true;

            try
            {
                __result = state.HandleLockOrder(lockTask);
                return false;
            }
            catch (Exception e)
            {
                MLLog.Error("SetLockOrder failed, falling back to vanilla: " + e);
                return true;
            }
        }

        // ShipController.IWarshipOrderReceiver.UnlockTarget()
        public static bool UnlockTarget_Prefix(ShipController __instance)
        {
            if (!__instance.isServer)
                return true;

            ShipLockState state = LockManager.GetState(__instance);
            if (state == null || !state.HasSlots)
                return true;

            try
            {
                state.HandleUnlock(_completing);
                return false;
            }
            catch (Exception e)
            {
                MLLog.Error("UnlockTarget failed, falling back to vanilla: " + e);
                return true;
            }
        }

        // LockTargetTask.CompleteInternal(): remember which order is completing.
        public static void CompleteInternal_Prefix(LockTargetTask __instance, out LockTargetTask __state)
        {
            __state = _completing;
            _completing = __instance;
        }

        public static Exception CompleteInternal_Finalizer(Exception __exception, LockTargetTask __state)
        {
            _completing = __state;
            return __exception;
        }

        // ShipController.CancelLockOrders(): docking and the full EMCON hotkey release ALL locks.
        public static bool CancelLockOrders_Prefix(ShipController __instance)
        {
            if (!__instance.isServer)
                return true;

            ShipLockState state = LockManager.GetState(__instance);
            if (state == null || !state.HasSlots)
                return true;

            try
            {
                state.CancelAll();
                return false;
            }
            catch (Exception e)
            {
                MLLog.Error("CancelLockOrders failed, falling back to vanilla: " + e);
                return true;
            }
        }

        // ShipController.FixedUpdate(): slow assignment tick (radar damage, power, arcs, retries).
        public static void FixedUpdate_Postfix(ShipController __instance)
        {
            // Client side (every machine): officer lock reports in chat.
            try
            {
                MultiLock.Client.LockReports.Tick(__instance);
            }
            catch (Exception e)
            {
                MLLog.Verbose("Lock reports failed: " + e.Message);
            }

            if (!__instance.isServer)
                return;

            ShipLockState state = LockManager.GetState(__instance);
            if (state == null)
                return;

            try
            {
                state.Tick();
            }
            catch (Exception e)
            {
                MLLog.Error("Tick failed: " + e);
            }
        }
    }
}
