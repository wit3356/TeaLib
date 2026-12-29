// CapacitorSync - the server owns every capacitor's charge and sends it to all clients.
//
// Why: Ship.RunResourceTick runs on clients too and decides their local component working states (UI, status
// icons). Clients add capacitor power from the charge they know, so they need the server's charge. They never
// change it themselves (CapacitorPower postfix returns early when !NetworkServer.active).
//
// When: after a server power tick, if any capacitor of that ship moved by more than 0.5 % of its capacity (or hit
// empty/full) since the last send, at most once per tick; and every 5 s anyway, so late joiners and spectators
// catch up. Reliable channel. Ships not spawned on a client yet are skipped; the 5 s resend covers them.
//
// Capacitors are matched by HullPart.RpcKey: HullComponentRouter.RegisterPart gives each part its index in the
// router's list, and vanilla uses that key to route damage/heal RPCs, so it is the same on every peer.
//
// No Mirror Weaver: Writer<T>.write / Reader<T>.read are set by hand (InstallSerializers). The client handler is
// registered by a Harmony postfix on NetworkClient.RegisterSystemHandlers (ReactorCapacitorEntry), because Mirror
// disconnects a client that receives a message id it has no handler for; NetworkClient.Shutdown clears handlers.
//
// Verified in Mirror.dll (0AndrakeLib\Assets\Lib): NetworkMessage, Writer<T>.write, Reader<T>.read,
// NetworkServer.SendToAll<T>(T, int, bool), NetworkClient.ReplaceHandler<T>(Action<T>, bool),
// NetworkClient.spawned, NetworkClient.RegisterSystemHandlers(bool) (internal), Channels.Reliable,
// WriteUInt/WriteUShort/WriteFloat + ReadUInt/ReadUShort/ReadFloat, NetworkBehaviour.netId.

#nullable enable

using System.Collections.Generic;
using Mirror;
using Ships;
using UnityEngine;

namespace AndrakeCapacitor
{
    public struct AndrakeCapacitorMessage : NetworkMessage
    {
        public uint ShipNetId;
        public ushort[] Keys;
        public float[] Charges;
    }

    internal static class CapacitorSync
    {
        private const float ResendSeconds = 5f;
        private const float ChangeFraction = 0.005f;
        private const int MaxEntries = 1024;

        // ------------------------------------------------------------------ setup

        internal static void InstallSerializers()
        {
            Writer<AndrakeCapacitorMessage>.write = (writer, msg) =>
            {
                int count = msg.Keys != null && msg.Charges != null ? Mathf.Min(msg.Keys.Length, msg.Charges.Length) : 0;
                writer.WriteUInt(msg.ShipNetId);
                writer.WriteUShort((ushort)count);
                for (int i = 0; i < count; i++)
                {
                    writer.WriteUShort(msg.Keys![i]);
                    writer.WriteFloat(msg.Charges![i]);
                }
            };
            Reader<AndrakeCapacitorMessage>.read = reader =>
            {
                AndrakeCapacitorMessage msg;
                msg.ShipNetId = reader.ReadUInt();
                int count = reader.ReadUShort();
                if (count > MaxEntries)
                {
                    throw new System.IO.InvalidDataException($"{ReactorCapacitorEntry.LogTag} capacitor message too large ({count})");
                }
                msg.Keys = new ushort[count];
                msg.Charges = new float[count];
                for (int i = 0; i < count; i++)
                {
                    msg.Keys[i] = reader.ReadUShort();
                    msg.Charges[i] = reader.ReadFloat();
                }
                return msg;
            };
        }

        internal static void RegisterClientHandler()
        {
            NetworkClient.ReplaceHandler<AndrakeCapacitorMessage>(OnClientMessage);
        }

        // ------------------------------------------------------------------ server

        internal static void ServerMaybeSend(CapacitorBank bank, float now)
        {
            if (!NetworkServer.active || bank.Ship == null)
            {
                return;
            }
            bool changed = false;
            for (int i = 0; i < bank.Caps.Count; i++)
            {
                CapacitorComponent c = bank.Caps[i];
                if (c == null)
                {
                    continue;
                }
                float last = bank.LastSent[i];
                float diff = Mathf.Abs(c.Charge - last);
                bool edge = (c.Charge <= 0f || c.Charge >= c.Capacity) && diff > 0f;
                if (last < 0f || edge || diff > c.Capacity * ChangeFraction)
                {
                    changed = true;
                    break;
                }
            }
            if (!changed && now - bank.LastSendTime < ResendSeconds)
            {
                return;
            }

            int n = bank.Caps.Count;
            var msg = new AndrakeCapacitorMessage
            {
                ShipNetId = bank.Ship.netId,
                Keys = new ushort[n],
                Charges = new float[n],
            };
            for (int i = 0; i < n; i++)
            {
                CapacitorComponent c = bank.Caps[i];
                msg.Keys[i] = c != null ? c.RpcKey : ushort.MaxValue;
                msg.Charges[i] = c != null ? c.Charge : 0f;
                bank.LastSent[i] = msg.Charges[i];
            }
            bank.LastSendTime = now;
            NetworkServer.SendToAll(msg, Channels.Reliable);
        }

        // ------------------------------------------------------------------ client

        private static readonly Dictionary<ushort, CapacitorComponent> _byKey = new Dictionary<ushort, CapacitorComponent>();

        private static void OnClientMessage(AndrakeCapacitorMessage msg)
        {
            if (NetworkServer.active)
            {
                return; // host: the server side already set the charge on these same components
            }
            if (msg.Keys == null || msg.Charges == null)
            {
                return;
            }
            if (!NetworkClient.spawned.TryGetValue(msg.ShipNetId, out NetworkIdentity identity) || identity == null)
            {
                return; // ship not here yet; the periodic resend will catch it
            }
            Ship ship = identity.GetComponent<Ship>();
            BaseHull? hull = ship != null ? ship.Hull : null;
            if (hull == null)
            {
                return;
            }
            _byKey.Clear();
            foreach (CapacitorComponent c in hull.CollectComponents<CapacitorComponent>())
            {
                _byKey[c.RpcKey] = c;
            }
            int count = Mathf.Min(msg.Keys.Length, msg.Charges.Length);
            for (int i = 0; i < count; i++)
            {
                if (_byKey.TryGetValue(msg.Keys[i], out CapacitorComponent c))
                {
                    c.SetCharge(msg.Charges[i]);
                }
            }
            _byKey.Clear();
        }
    }
}
