using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Game.Orders.Tasks;
using Game.Sensors;
using Game.Units;
using HarmonyLib;
using MultiLock.Server;
using Ships;
using UnityEngine;

namespace MultiLock.Client
{
    /// <summary>
    /// Client-side view of one lock order: held / waiting / can't lock. Shared by lock lines and lock reports,
    /// so they always agree. Uses only data every client has:
    ///  - the lock order (synced order list) and its target track,
    ///  - the track mode (Locked = some radar holds it, same check as the target diamond),
    ///  - SensorTurretComponent._targetTrack (set on every client by vanilla's RpcPointSensorTurretAtTrack).
    /// "Can't lock" = a turreted radar of the ship has had the target inside its cone for CantLockAfter seconds and the
    /// track is still not Locked (jamming / stealth / blocked line of sight), or the radar was ordered onto the target
    /// but could not turn to it within ConeTimeout. While it is still turning the lock is "waiting". Internal radars send no aim RPC.
    /// </summary>
    internal static class LockObserver
    {
        /// <summary>
        /// Seconds a radar must have the target inside its cone without a lock before it counts as "can't lock"
        /// (orange line + chat report). Display only; the server's own verification time is separate.
        /// </summary>
        public const float CantLockAfter = 4f;
        /// <summary>Same limit as the server: a radar that still can't get the target into its cone.</summary>
        private const float ConeTimeout = 16f;
        private const float StateForgetAfter = 5f;

        public enum State
        {
            Held,
            Waiting,
            CantLock,
        }

        private static readonly AccessTools.FieldRef<LockTargetTask, ITrack> TaskTargetRef =
            AccessTools.FieldRefAccess<LockTargetTask, ITrack>("_target");

        private static readonly AccessTools.FieldRef<SensorTurretComponent, ITrack> TurretTargetRef =
            AccessTools.FieldRefAccess<SensorTurretComponent, ITrack>("_targetTrack");

        private static readonly AccessTools.FieldRef<SensorTurretComponent, ActiveFireControlSensor> TurretPanelRef =
            AccessTools.FieldRefAccess<SensorTurretComponent, ActiveFireControlSensor>("_sensorPanel");

        private static readonly ConditionalWeakTable<ShipController, List<SensorTurretComponent>> _turrets =
            new ConditionalWeakTable<ShipController, List<SensorTurretComponent>>();

        private sealed class AimState
        {
            public float AimedSince;
            public float ConeSince = -1f; // target inside an aimed radar's cone since (-1 = still turning)
            public float LastSeen;
        }

        // Per lock order key: since when a radar is ordered onto its target, and has it in its cone, without the track being Locked.
        private static readonly Dictionary<string, AimState> _aim = new Dictionary<string, AimState>();

        public static ITrack GetTarget(LockTargetTask task) => TaskTargetRef(task);

        public static State Evaluate(ShipController ship, LockTargetTask task)
        {
            return Evaluate(ship, TaskTargetRef(task), task.TargetID, task.Key);
        }

        public static State Evaluate(ShipController ship, ITrack target, TrackIdentifier targetId, string key)
        {
            try
            {
                if (target != null && target.IsValid && target.Mode == TrackingMode.Locked)
                {
                    if (key != null)
                        _aim.Remove(key);
                    return State.Held;
                }

                if (key == null || !AnyTurretAimedAt(ship, target, targetId, out bool inCone))
                {
                    if (key != null)
                        _aim.Remove(key);
                    return State.Waiting;
                }

                float now = Time.time;
                if (!_aim.TryGetValue(key, out AimState state))
                {
                    state = new AimState { AimedSince = now };
                    _aim[key] = state;
                }
                state.LastSeen = now;

                if (!inCone)
                {
                    state.ConeSince = -1f;
                    return now - state.AimedSince >= ConeTimeout ? State.CantLock : State.Waiting;
                }

                if (state.ConeSince < 0f)
                    state.ConeSince = now;
                return now - state.ConeSince >= CantLockAfter ? State.CantLock : State.Waiting;
            }
            catch (Exception)
            {
                return State.Held; // unknown: behave like vanilla
            }
        }

        /// <summary>Drops timers of lock orders that are no longer looked at (ended orders).</summary>
        public static void ForgetOldStates()
        {
            if (_aim.Count == 0)
                return;

            float now = Time.time;
            foreach (string key in _aim.Where(p => now - p.Value.LastSeen > StateForgetAfter).Select(p => p.Key).ToList())
                _aim.Remove(key);
        }

        /// <summary>True if a radar is ordered onto the target. inCone = one of those radars has turned far enough to see it.</summary>
        private static bool AnyTurretAimedAt(ShipController ship, ITrack target, TrackIdentifier targetId, out bool inCone)
        {
            inCone = false;
            bool any = false;
            foreach (SensorTurretComponent turret in GetTurrets(ship))
            {
                if (turret == null)
                    continue;

                ITrack aimed = TurretTargetRef(turret);
                if (aimed == null || aimed.ID != targetId)
                    continue;

                any = true;
                ActiveFireControlSensor panel = TurretPanelRef(turret);
                if (panel == null || SensorProbe.IsInCone(panel, (target ?? aimed).TruePosition))
                {
                    inCone = true;
                    return true;
                }
            }
            return any;
        }

        private static List<SensorTurretComponent> GetTurrets(ShipController ship)
        {
            if (_turrets.TryGetValue(ship, out List<SensorTurretComponent> cached))
                return cached;

            var list = new List<SensorTurretComponent>();
            try
            {
                foreach (SensorTurretComponent t in ship.Ship.Hull.CollectComponents<SensorTurretComponent>())
                {
                    if (t != null && t.CanOrderLock)
                        list.Add(t);
                }
            }
            catch (Exception)
            {
                return list; // hull not ready: don't cache, try again next time
            }

            _turrets.Add(ship, list);
            return list;
        }
    }
}
