using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game;
using Game.Orders.Tasks;
using Game.Sensors;
using Game.Units;
using MultiLock.Server;
using Networking;
using UnityEngine;
using Utility.Localization;

namespace MultiLock.Client
{
    /// <summary>
    /// Officer lock reports (client side, local only).
    ///   "UE Althea C. Slemmer: Unable to lock Track 8070 - possible jamming."
    ///   "UE Althea C. Slemmer: Lock on Track 8070 achieved."
    ///      - first time each lock order gets a real lock (any target, craft included),
    ///        except after an automatic retarget (a flight lock moved to another craft because its craft died),
    ///      - and again after an "unable" report for that lock (any target).
    ///
    /// - Own ships with the module only (ship.OwnedBy == local player), selected or not.
    /// - State from LockObserver (same as the orange line), checked twice a second per ship.
    /// - One "unable" per lock order; again only after it was held and lost again.
    /// - Output (Settings.ReportsToChat / ReportsToBox):
    ///   chat: ChatService.PostLocalSystemMessage (system line on this player's screen only, nothing sent),
    ///         track number in vanilla chat-link markup (clickable, see ChatLinkPatches);
    ///   box:  ReportBox above the action bar, clickable track number.
    /// - Features.AllowLockReports (author switch) > Settings (cfg / console).
    /// </summary>
    internal static class LockReports
    {
        private const float CheckInterval = 0.5f;
        private const float FindChatInterval = 2f;

        // {track} = the clickable track number; a translation may put it anywhere in the sentence.
        private const string UnableText = "$MULTILOCK_REPORT_UNABLE|Unable to lock Track {track} - possible jamming.|";
        private const string AchievedText = "$MULTILOCK_REPORT_ACHIEVED|Lock on Track {track} achieved.|";
        private const string TrackSplit = "\u0001"; // stands in for the number while the text is split around it

        private sealed class ShipState
        {
            public float NextCheck;
            public readonly HashSet<string> ReportedUnable = new HashSet<string>();
            public readonly HashSet<string> Achieved = new HashSet<string>();
            public readonly Dictionary<string, TrackIdentifier> LastTarget = new Dictionary<string, TrackIdentifier>();
        }

        private static readonly ConditionalWeakTable<ShipController, ShipState> _ships =
            new ConditionalWeakTable<ShipController, ShipState>();

        private static ChatService _chat;
        private static float _nextChatFind;

        /// <summary>The match's chat service (also used by the report box for track clicks).</summary>
        public static ChatService Chat => GetChat();

        // Called from the ShipController.FixedUpdate postfix on every machine.
        public static void Tick(ShipController ship)
        {
            if (!Features.AllowLockReports || (!Settings.ReportsToChat && !Settings.ReportsToBox))
                return;

            ShipState state = _ships.GetOrCreateValue(ship);
            float now = Time.time;
            if (now < state.NextCheck)
                return;
            state.NextCheck = now + CheckInterval;

            if (!LockManager.IsOptedIn(ship))
                return;

            ChatService chat = GetChat();
            if (chat == null)
                return;

            IPlayer local = ((IChatService)chat).LocalPlayer;
            if (local == null || !ReferenceEquals(ship.OwnedBy, local))
                return; // own ships only (not allies, not on a dedicated server)

            var active = new HashSet<string>();
            foreach (OrderTask order in ship.ActiveOrders)
            {
                if (!(order is LockTargetTask task) || task.IsFinished)
                    continue;

                string key = task.Key;
                if (key == null)
                    continue;
                active.Add(key);

                // Same lock order, new target = automatic retarget (flight: its craft died). No "achieved" for that.
                if (state.LastTarget.TryGetValue(key, out TrackIdentifier last) && !(last == task.TargetID))
                {
                    state.Achieved.Add(key);
                    state.ReportedUnable.Remove(key);
                }
                state.LastTarget[key] = task.TargetID;

                LockObserver.State lockState = LockObserver.Evaluate(ship, task);
                if (lockState == LockObserver.State.CantLock)
                {
                    if (state.ReportedUnable.Add(key))
                        Post(chat, ship, UnableText, task.TargetID);
                }
                else if (lockState == LockObserver.State.Held)
                {
                    bool afterUnable = state.ReportedUnable.Remove(key);
                    bool first = state.Achieved.Add(key);
                    if (afterUnable || (first && Settings.ReportAllLocks))
                        Post(chat, ship, AchievedText, task.TargetID);
                }
            }

            // Ended lock orders: forget them.
            state.ReportedUnable.RemoveWhere(k => !active.Contains(k));
            state.Achieved.RemoveWhere(k => !active.Contains(k));
            foreach (string k in new List<string>(state.LastTarget.Keys))
            {
                if (!active.Contains(k))
                    state.LastTarget.Remove(k);
            }
        }

        private static void Post(ChatService chat, ShipController ship, string token, TrackIdentifier id)
        {
            string text = token.Localize(("track", TrackSplit));
            int split = text.IndexOf(TrackSplit, StringComparison.Ordinal);
            string before = split >= 0 ? text.Substring(0, split) : text + " "; // no {track} in a translation: number at the end
            string after = split >= 0 ? text.Substring(split + TrackSplit.Length) : "";
            string shipName = ship.ShipName;
            ushort track = id.ID;
            MLLog.Verbose($"Report: {shipName}: {before}{track}{after}");

            if (Settings.ReportsToChat)
            {
                try
                {
                    // Same markup ChatWindow uses for track links in player messages.
                    string link = $"<b><color=#E04B00><font=\"BOMBARD_ SDF\"><link=\"{track}\">{track}</link></font></color></b>";
                    chat.PostLocalSystemMessage($"{shipName.Replace("<", "<​")}: {before}{link}{after}");
                }
                catch (Exception e)
                {
                    MLLog.Verbose("Lock report (chat) failed: " + e.Message);
                }
            }

            if (Settings.ReportsToBox)
            {
                try
                {
                    ReportBox.Add(ship, before, id, after);
                }
                catch (Exception e)
                {
                    MLLog.Verbose("Lock report (box) failed: " + e.Message);
                }
            }
        }

        private static ChatService GetChat()
        {
            if (_chat != null)
                return _chat;

            float now = Time.unscaledTime;
            if (now < _nextChatFind)
                return null;
            _nextChatFind = now + FindChatInterval;

            _chat = UnityEngine.Object.FindObjectOfType<ChatService>();
            return _chat;
        }
    }
}
