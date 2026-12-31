// RepairCapSync.cs - the server decides each ship's zone repair cap and tells every client.
//
// Why: HullPart.MaxRepairedHP uses BaseHull.ComponentMaxRepair on EVERY peer. Heals are clamped to it again on
// clients (HullPart.CallRpcDoHeal) and a restored part is set straight to it (HullPart.CallRpcUnDestroy), so a client
// whose cap differs from the server's ends up with different part HP. Clients therefore never pick a cap themselves:
// they only apply what the server sends.
//
// Ordering: the message goes over the reliable channel (0), the same channel the heal / undestroy ClientRpcs use
// (HullComponentRouter.RpcDoHeal / RpcUnDestroy). Mirror sends both through the same connection batcher, so a client
// always applies the cap before any heal the server did after setting it.
//
// Several zones on one ship: each RepairZone "claims" the ship with its cap; the ship gets the highest claim. When a
// zone lets go, the next best claim is applied in the same call (no gap with no cap). The ship's own stat is never
// lowered: a claim below it is not applied.
//
// Docked ships: vanilla owns the cap while docked (StationDockingPoint) and clears it on undock (ShipController
// docked-status change, every peer). RepairZone re-claims every tick, which puts ours back after an undock and sends
// it again.
//
// No Mirror Weaver: Writer<T>.write / Reader<T>.read are set by hand (InstallSerializers). The client handler is
// registered by a Harmony postfix on NetworkClient.RegisterSystemHandlers (AreaEffectsEntry), because Mirror disconnects
// a client that receives a message id it has no handler for (NetworkClient.UnpackAndInvoke / OnTransportData).
//
// Verified in ClaudeCode\Mirror: NetworkServer.SendToAll<T>(T, int channelId = 0, bool sendToReadyOnly = false),
// NetworkClient.ReplaceHandler<T>(Action<T>, bool), NetworkClient.spawned (Dictionary<uint, NetworkIdentity>),
// NetworkClient.Shutdown clears handlers, Connect/ConnectHost call RegisterSystemHandlers(bool) first,
// MessagePacking.GetId<T> = FullName stable hash, WriteUInt/WriteFloat/ReadUInt/ReadFloat.
// Verified in ClaudeCode\Nebulous: BaseHull.ComponentMaxRepair (docked stat ?? own stat),
// BaseHull.SetDockedStationRepairStat only sets that field, LiteralStatValue(ShipStatAttribute, float, float),
// StatTable.GetStatInfo, ShipController.DockedWith.

#nullable enable

using System.Collections.Generic;
using Game.Units;
using Mirror;
using Ships;
using UnityEngine;

namespace AreaEffects
{
    public struct RepairCapMessage : NetworkMessage
    {
        public uint ShipNetId;
        public float Cap; // 0 = remove our cap
    }

    internal static class RepairCapSync
    {
        private const string MaxRepairStatName = "hull-component-max-repair";

        // ---------------------------------------------------------------- setup

        internal static void InstallSerializers()
        {
            Writer<RepairCapMessage>.write = (writer, msg) =>
            {
                writer.WriteUInt(msg.ShipNetId);
                writer.WriteFloat(msg.Cap);
            };
            Reader<RepairCapMessage>.read = reader =>
            {
                RepairCapMessage msg;
                msg.ShipNetId = reader.ReadUInt();
                msg.Cap = reader.ReadFloat();
                return msg;
            };
        }

        // Called from the Harmony postfix on every connect (client and host), and again by RepairZone.Start on
        // clients as a fallback. ReplaceHandler is safe to call repeatedly.
        internal static void RegisterClientHandler()
        {
            // requireAuthentication = false: SendToAll also reaches a client that is still logging in, and Mirror
            // disconnects a client that gets an authenticated-only message before its login is done
            // (MessagePacking.WrapHandler). The message is harmless: it only sets a repair cap on this client.
            NetworkClient.ReplaceHandler<RepairCapMessage>(OnClientMessage, false);
        }

        /// <summary>Client: a new connection starts. Net ids start over with a new server, so a cap still waiting for a
        /// ship of the last match must not land on a ship of this one.</summary>
        internal static void ClientResetPending()
        {
            _pending.Clear();
        }

        // One stat object per cap value, shared by every ship (vanilla shares one per station berth the same way).
        private static readonly Dictionary<float, LiteralStatValue> _statByValue = new Dictionary<float, LiteralStatValue>();
        private static readonly HashSet<IReadOnlyStat> _ourStats = new HashSet<IReadOnlyStat>();

        private static LiteralStatValue? StatFor(float value)
        {
            if (_statByValue.TryGetValue(value, out LiteralStatValue stat))
            {
                return stat;
            }
            ShipStatAttribute info = StatTable.GetStatInfo(MaxRepairStatName, out string _);
            if (info == null)
            {
                Debug.LogError($"[RepairZone] Stat '{MaxRepairStatName}' not found; repair cap disabled.");
                return null;
            }
            stat = new LiteralStatValue(info, value, 0f);
            _statByValue[value] = stat;
            _ourStats.Add(stat);
            return stat;
        }

        private static bool IsOurs(IReadOnlyStat? stat) => stat != null && _ourStats.Contains(stat);

        // ---------------------------------------------------------------- server

        private static readonly Dictionary<Ship, Dictionary<RepairZone, float>> _claims = new Dictionary<Ship, Dictionary<RepairZone, float>>();
        private static readonly List<Ship> _deadShips = new List<Ship>();
        private static readonly List<RepairZone> _deadZones = new List<RepairZone>();

        /// <summary>Server: this zone wants the ship to have at least this cap (0 = no cap from this zone).</summary>
        internal static void ServerClaim(Ship ship, RepairZone zone, float cap)
        {
            if (!NetworkServer.active || ship == null)
            {
                return;
            }
            PurgeDestroyedShips();
            if (!_claims.TryGetValue(ship, out Dictionary<RepairZone, float> zones))
            {
                zones = new Dictionary<RepairZone, float>();
                _claims[ship] = zones;
            }
            zones[zone] = cap;
            ServerApply(ship);
        }

        /// <summary>Server: this zone no longer covers the ship. The next best claim (if any) is applied at once.</summary>
        internal static void ServerRelease(Ship ship, RepairZone zone)
        {
            if (!NetworkServer.active || !_claims.TryGetValue(ship, out Dictionary<RepairZone, float> zones))
            {
                return;
            }
            zones.Remove(zone);
            if (zones.Count == 0)
            {
                _claims.Remove(ship);
            }
            if (ship != null)
            {
                ServerApply(ship);
            }
        }

        private static void ServerApply(Ship ship)
        {
            BaseHull hull = ship.Hull;
            ShipController controller = ship.Controller;
            if (hull == null || controller == null)
            {
                return;
            }

            float best = 0f;
            if (_claims.TryGetValue(ship, out Dictionary<RepairZone, float> zones))
            {
                _deadZones.Clear();
                foreach (KeyValuePair<RepairZone, float> kv in zones)
                {
                    if (kv.Key == null)
                    {
                        _deadZones.Add(kv.Key!);
                        continue;
                    }
                    best = Mathf.Max(best, kv.Value);
                }
                foreach (RepairZone dead in _deadZones)
                {
                    zones.Remove(dead);
                }
            }

            IReadOnlyStat current = hull.ComponentMaxRepair;
            bool oursOn = IsOurs(current);

            // Docked: the station (or vanilla) owns the cap. Leave it; the next re-claim puts ours back after undock.
            if (controller.DockedWith != null && !oursOn)
            {
                return;
            }

            // Read the ship's own stat by clearing the docked-stat field for a moment, then put back what was
            // there (SetDockedStationRepairStat only sets that field; nothing runs in between).
            hull.SetDockedStationRepairStat(null);
            IReadOnlyStat ownStat = hull.ComponentMaxRepair;
            IReadOnlyStat? field = ReferenceEquals(ownStat, current) ? null : current;
            hull.SetDockedStationRepairStat(field);
            if (field != null && !oursOn)
            {
                return; // someone else's cap (a station berth) is on the hull: don't touch it
            }
            float own = ownStat != null ? ownStat.Value : 0f;

            LiteralStatValue? want = best > own ? StatFor(best) : null;
            if (want != null)
            {
                if (ReferenceEquals(current, want))
                {
                    return; // already on, client already has it
                }
                hull.SetDockedStationRepairStat(want);
                Send(controller, best);
            }
            else if (oursOn)
            {
                hull.SetDockedStationRepairStat(null);
                Send(controller, 0f);
            }
        }

        private static void Send(ShipController controller, float cap)
        {
            if (NetworkServer.active)
            {
                NetworkServer.SendToAll(new RepairCapMessage { ShipNetId = controller.netId, Cap = cap }, Channels.Reliable);
            }
        }

        private static void PurgeDestroyedShips()
        {
            _deadShips.Clear();
            foreach (Ship ship in _claims.Keys)
            {
                if (ship == null)
                {
                    _deadShips.Add(ship!);
                }
            }
            foreach (Ship ship in _deadShips)
            {
                _claims.Remove(ship);
            }
        }

        // ---------------------------------------------------------------- client

        // Messages for ships this client hasn't spawned yet. Applied by ClientFlushPending.
        private static readonly Dictionary<uint, float> _pending = new Dictionary<uint, float>();
        private static readonly List<uint> _flushed = new List<uint>();

        internal static int PendingCount => _pending.Count;

        private static void OnClientMessage(RepairCapMessage msg)
        {
            if (NetworkServer.active)
            {
                return; // host: the server side already set it on this same hull
            }
            if (!ClientApply(msg.ShipNetId, msg.Cap))
            {
                _pending[msg.ShipNetId] = msg.Cap;
            }
            else
            {
                _pending.Remove(msg.ShipNetId);
            }
        }

        /// <summary>Client: applies messages that arrived before their ship existed here.</summary>
        internal static void ClientFlushPending()
        {
            if (_pending.Count == 0 || NetworkServer.active)
            {
                return;
            }
            if (!NetworkClient.active)
            {
                _pending.Clear();
                return;
            }
            _flushed.Clear();
            foreach (KeyValuePair<uint, float> kv in _pending)
            {
                if (ClientApply(kv.Key, kv.Value))
                {
                    _flushed.Add(kv.Key);
                }
            }
            foreach (uint id in _flushed)
            {
                _pending.Remove(id);
            }
        }

        // Returns false if the ship isn't on this client yet.
        private static bool ClientApply(uint netId, float cap)
        {
            if (!NetworkClient.spawned.TryGetValue(netId, out NetworkIdentity identity) || identity == null)
            {
                return false;
            }
            ShipController controller = identity.GetComponent<ShipController>();
            Ship? ship = controller != null ? controller.Ship : null;
            BaseHull? hull = ship != null ? ship.Hull : null;
            if (hull == null)
            {
                return false;
            }
            IReadOnlyStat current = hull.ComponentMaxRepair;
            if (cap > 0f)
            {
                LiteralStatValue? stat = StatFor(cap);
                if (stat != null)
                {
                    hull.SetDockedStationRepairStat(stat);
                }
            }
            else if (IsOurs(current))
            {
                hull.SetDockedStationRepairStat(null);
            }
            return true;
        }
    }
}
