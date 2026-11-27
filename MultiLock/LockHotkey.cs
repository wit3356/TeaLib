using System;
using System.Collections.Generic;
using System.Reflection;
using Game;
using Game.Units;
using HarmonyLib;
using Mirror;
using MultiLock.Server;
using UnityEngine;
using Utility;

namespace MultiLock.Client
{
    /// <summary>
    /// Drop-oldest hotkey on the selected ship (client only).
    ///   key         -> cancel the oldest lock order
    ///   Shift + key -> cancel all lock orders
    ///   Ctrl + key  -> radar off + cancel all lock orders (jammers untouched). Does nothing if the radar is already off.
    /// Uses vanilla commands only (SkirmishPlayer.CmdCancelShipOrder, HumanSkirmishPlayer.CmdChangeEMCON),
    /// so nothing new goes over the network.
    /// </summary>
    internal static class LockHotkey
    {
        private static readonly MethodInfo CmdCancelShipOrder =
            AccessTools.Method(typeof(SkirmishPlayer), "CmdCancelShipOrder", new[] { typeof(NetworkIdentity), typeof(string) });

        private static bool _warnedMissingCmd;

        // ShipController.ProcessInputAsSelected(HumanSkirmishPlayer localPlayer, bool orderInputActive)
        // Vanilla only calls this for the selected ship when chat/console/keyboard blockers are closed.
        public static void ProcessInputAsSelected_Postfix(ShipController __instance, HumanSkirmishPlayer localPlayer, bool orderInputActive)
        {
            // Throttled (every 10 s): re-adds the console command if the console table was rebuilt.
            ConsoleCommands.TryRegister();

            if (orderInputActive || localPlayer == null)
                return;

            if (!Input.GetKeyDown(Settings.DropOldestKey))
                return;

            // The postfix also runs when vanilla returned early, so re-check its conditions.
            if (!__instance.IsSelected || !__instance.PlayerCanOrder(localPlayer) || __instance.CommandDisabled)
                return;

            if (!localPlayer.ActionLimiter.LockTarget)
                return;

            if (!LockManager.IsOptedIn(__instance))
                return;

            try
            {
                bool radarOff = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                bool all = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

                if (radarOff)
                {
                    RadarOffAndDropAll(localPlayer, __instance);
                    return;
                }

                List<string> keys = ClientLockTracker.GetLockKeysOldestFirst(__instance);
                if (keys.Count == 0)
                    return;

                if (all)
                {
                    foreach (string key in keys)
                        Cancel(localPlayer, __instance, key);
                    MLLog.Verbose($"Hotkey: cancelling all {keys.Count} lock(s) on {__instance.ShipName}.");
                }
                else
                {
                    Cancel(localPlayer, __instance, keys[0]);
                    MLLog.Verbose($"Hotkey: cancelling oldest lock on {__instance.ShipName}.");
                }
            }
            catch (Exception e)
            {
                MLLog.Error("Hotkey failed: " + e);
            }
        }

        /// <summary>Same as the player dropping all locks and clicking RADAR OFF in the ship panel.</summary>
        private static void RadarOffAndDropAll(HumanSkirmishPlayer player, ShipController ship)
        {
            if ((ship.EMCONStatus & EmissionStatus.RadarOn) == 0)
            {
                MLLog.Verbose($"Hotkey: radar already off on {ship.ShipName}, nothing to do.");
                return;
            }

            // Locks first (like the vanilla full-EMCON command), then the radar.
            List<string> keys = ClientLockTracker.GetLockKeysOldestFirst(ship);
            foreach (string key in keys)
                Cancel(player, ship, key);

            player.CmdChangeEMCON(ship, EmissionStatus.RadarOn, false);
            MLLog.Verbose($"Hotkey: radar off and {keys.Count} lock(s) cancelled on {ship.ShipName}.");
        }

        private static void Cancel(HumanSkirmishPlayer player, ShipController ship, string orderKey)
        {
            if (CmdCancelShipOrder == null)
            {
                if (!_warnedMissingCmd)
                {
                    _warnedMissingCmd = true;
                    MLLog.Error("SkirmishPlayer.CmdCancelShipOrder(NetworkIdentity, string) not found; hotkey disabled.");
                }
                return;
            }

            ClientLockTracker.MarkPending(orderKey);
            CmdCancelShipOrder.Invoke(player, new object[] { ship.netIdentity, orderKey });
        }
    }
}
