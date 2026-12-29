// BaltazarPDNet - the one client-to-server message: "set this flight's BaltazarPD settings".
//
// No Mirror Weaver in this project, so the message's Writer<T>.write / Reader<T>.read delegates are assigned by
// hand in InstallSerializers() (what the Weaver would otherwise generate). Verified in ClaudeCode\Mirror:
//   Writer<T>.write (static Action<NetworkWriter, T>), Reader<T>.read (static Func<NetworkReader, T>),
//   NetworkWriter.Write<T> / NetworkReader.Read<T> use them, MessagePacking.GetId<T> = FullName stable hash,
//   NetworkClient.Send<T>(T, int channelId = 0), NetworkServer.ReplaceHandler<T>(Action<NetworkConnection, T>, bool),
//   NetworkServer.Shutdown() clears all handlers (so the director re-registers while a server runs),
//   NetworkServer.spawned (Dictionary<uint, NetworkIdentity>), NetworkConnection.identity.
//
// Server-side ownership check: the sender must be able to order the flight
// (SpacecraftGroup.PlayerCanOrder(IPlayer) = lead craft's OwnedBy == player, the same test CraftInfoBar uses).
// The sender's player is found through conn.identity (SkirmishPlayer component) or, failing that, by matching the
// flight owner's IPlayer.Connection with the sending connection. Spectators are refused.

using Game;
using Mirror;
using SmallCraft;
using UnityEngine;

namespace BaltazarPD
{
    public struct BaltazarPDSettingsRequest : NetworkMessage
    {
        public uint GroupNetId;
        public BaltazarPDSettings Settings;
    }

    internal static class BaltazarPDNet
    {
        internal static void InstallSerializers()
        {
            Writer<BaltazarPDSettingsRequest>.write = WriteRequest;
            Reader<BaltazarPDSettingsRequest>.read = ReadRequest;
        }

        private static void WriteRequest(NetworkWriter writer, BaltazarPDSettingsRequest msg)
        {
            writer.WriteUInt(msg.GroupNetId);
            msg.Settings.Write(writer);
        }

        private static BaltazarPDSettingsRequest ReadRequest(NetworkReader reader)
        {
            BaltazarPDSettingsRequest msg;
            msg.GroupNetId = reader.ReadUInt();
            msg.Settings = BaltazarPDSettings.Read(reader);
            return msg;
        }

        internal static void RegisterServerHandler()
        {
            NetworkServer.ReplaceHandler<BaltazarPDSettingsRequest>(OnServerRequest, true);
        }

        private static void OnServerRequest(NetworkConnection conn, BaltazarPDSettingsRequest msg)
        {
            if (!NetworkServer.spawned.TryGetValue(msg.GroupNetId, out NetworkIdentity identity) || identity == null)
                return;
            SpacecraftGroup group = identity.GetComponent<SpacecraftGroup>();
            if (group == null) return;

            IPlayer sender = FindSender(conn, group);
            if (sender == null || sender.IsSpectator || !group.PlayerCanOrder(sender))
            {
                Debug.LogWarning($"[BaltazarPD] Refused settings change for flight {msg.GroupNetId} from {conn}: sender does not command it.");
                return;
            }
            BaltazarPDDirector.ServerApplySettings(group, msg.Settings.Sanitized());
        }

        private static IPlayer FindSender(NetworkConnection conn, SpacecraftGroup group)
        {
            if (conn == null) return null;
            if (conn.identity != null)
            {
                SkirmishPlayer p = conn.identity.GetComponent<SkirmishPlayer>();
                if (p != null) return p;
            }
            IPlayer owner = group.OwnedBy;
            if (owner != null && owner.Connection != null && owner.Connection == conn)
                return owner;
            return null;
        }

        // Called by the panel on any machine with a UI.
        internal static void RequestChange(SpacecraftGroup group, IPlayer localPlayer, BaltazarPDSettings settings)
        {
            if (group == null) return;
            settings = settings.Sanitized();

            if (NetworkServer.active)
            {
                // Host or single player: apply directly, same ownership rule.
                if (localPlayer != null && group.PlayerCanOrder(localPlayer))
                    BaltazarPDDirector.ServerApplySettings(group, settings);
                return;
            }

            if (!NetworkClient.active) return;
            NetworkClient.Send(new BaltazarPDSettingsRequest { GroupNetId = group.netId, Settings = settings });
        }
    }
}
