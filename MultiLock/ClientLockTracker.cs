using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Game.Orders.Tasks;
using Game.Units;
using Mirror;
using MultiLock.Server;
using UnityEngine;

namespace MultiLock.Client
{
    /// <summary>
    /// Keeps the lock orders of each ship in the order they arrived (synced order dictionary),
    /// so the hotkey knows which lock is the oldest. On a host the exact server list is used instead.
    /// </summary>
    internal static class ClientLockTracker
    {
        private const float PendingTimeout = 5f;

        private static readonly ConditionalWeakTable<ShipController, List<string>> _order =
            new ConditionalWeakTable<ShipController, List<string>>();

        // Order keys already sent for cancelling (double-press guard).
        private static readonly Dictionary<string, float> _pending = new Dictionary<string, float>();

        // ShipController.HandleOrderRecordsChanged(op, itemKey, itemValue)
        public static void OrderRecordsChanged_Postfix(ShipController __instance,
            SyncIDictionary<string, OrderTask>.Operation op, string itemKey, OrderTask itemValue)
        {
            List<string> list = _order.GetOrCreateValue(__instance);

            switch (op)
            {
                case SyncIDictionary<string, OrderTask>.Operation.OP_ADD:
                    if (itemValue is LockTargetTask && itemKey != null && !list.Contains(itemKey))
                    {
                        list.Add(itemKey);
                        MLLog.Verbose($"Client tracker: lock order added on {__instance.ShipName} ({list.Count} tracked).");
                    }
                    break;

                case SyncIDictionary<string, OrderTask>.Operation.OP_REMOVE:
                    if (itemKey != null)
                    {
                        if (list.Remove(itemKey))
                            MLLog.Verbose($"Client tracker: lock order removed on {__instance.ShipName} ({list.Count} tracked).");
                        _pending.Remove(itemKey);
                    }
                    break;

                case SyncIDictionary<string, OrderTask>.Operation.OP_CLEAR:
                    foreach (string k in list)
                        _pending.Remove(k);
                    list.Clear();
                    MLLog.Verbose($"Client tracker: order list cleared on {__instance.ShipName}.");
                    break;
            }
        }

        /// <summary>Keys of the ship's active lock orders, oldest first, excluding ones already being cancelled.</summary>
        public static List<string> GetLockKeysOldestFirst(ShipController ship)
        {
            CleanPending();

            List<string> serverOrder = null;
            if (ship.isServer)
            {
                // Host: exact server-side order.
                ShipLockState state = LockManager.GetState(ship);
                serverOrder = state != null ? state.GetEntryKeysOldestFirst() : new List<string>();
            }

            List<string> result;
            if (serverOrder != null && !Settings.ForceClientHotkeyPath)
            {
                result = serverOrder;
            }
            else
            {
                var active = new HashSet<string>(ship.ActiveOrders
                    .OfType<LockTargetTask>()
                    .Where(t => !t.IsFinished)
                    .Select(t => t.Key));

                List<string> tracked = _order.GetOrCreateValue(ship);
                tracked.RemoveAll(k => !active.Contains(k));

                // Lock orders we never saw being added: their age is unknown, treat them as oldest.
                List<string> untracked = active.Where(k => !tracked.Contains(k)).ToList();
                result = new List<string>(untracked);
                result.AddRange(tracked);

                if (serverOrder != null)
                {
                    // Debug comparison on a host: does the client-side list match the server order?
                    bool match = serverOrder.SequenceEqual(result);
                    MLLog.Info($"DEBUG client path on {ship.ShipName}: {result.Count} lock(s), {tracked.Count} tracked by events, " +
                               $"{untracked.Count} untracked (unknown age). Order matches server: {(match ? "YES" : "NO")}.");
                    if (!match)
                        MLLog.Info($"DEBUG server order: {Describe(serverOrder)} | client order: {Describe(result)}");
                }
            }

            result.RemoveAll(k => _pending.ContainsKey(k));
            return result;
        }

        private static string Describe(List<string> keys)
        {
            return keys.Count == 0 ? "(none)" : string.Join(", ", keys.Select(k => k.Length > 6 ? k.Substring(0, 6) : k));
        }

        public static void MarkPending(string key)
        {
            _pending[key] = Time.unscaledTime;
        }

        private static void CleanPending()
        {
            if (_pending.Count == 0)
                return;

            float now = Time.unscaledTime;
            foreach (string k in _pending.Where(p => now - p.Value > PendingTimeout).Select(p => p.Key).ToList())
                _pending.Remove(k);
        }
    }
}
