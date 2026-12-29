// CraftPilotNet - the three pilot messages. No Mirror Weaver here, so Writer<T>.write / Reader<T>.read are set by hand
// (what the Weaver would generate). Verified in ClaudeCode\Mirror: Writer<T>.write (static Action<NetworkWriter,T>),
// Reader<T>.read (static Func<NetworkReader,T>), NetworkClient.Send<T>(T, int channelId = 0),
// NetworkServer.SendToAll<T>(T, int channelId = 0, bool sendToReadyOnly = false), NetworkConnection.Send<T>,
// NetworkServer/NetworkClient.ReplaceHandler<T>, Channels.Reliable = 0 / Unreliable = 1.
//
// An unknown message id makes the receiver DISCONNECT the sender (server: UnpackAndInvoke false -> Disconnect;
// client: same). So handlers are registered on every peer: server while NetworkServer.active (Shutdown clears them),
// client by a postfix on NetworkClient.RegisterSystemHandlers (every connect) plus a periodic refresh.
//
//   client -> server  PilotRequestMessage  (reliable)   take / release control of one craft
//   client -> server  PilotInputMessage    (unreliable, ~30 Hz) aim direction, up, throttle, held keys, sequence
//   server -> clients PilotStateMessage    (reliable)   piloted on/off + transform send interval + drive mode (+ refusal reason)
//   client -> server  PilotCommandMessage  (reliable)   one-shot actions: X lock / unlock, C TurretLock, RMB fire a missile
//   server -> client  PilotFeedbackMessage (reliable)   result of a command (locked, fired, out of range...) for the HUD,
//                                                        + TurretLock track ID (2026-12-18: wire format changed, all
//                                                        peers need the same CraftPilot build)

using Mirror;
using UnityEngine;

namespace AndrakeCraftPilot
{
    public struct PilotRequestMessage : NetworkMessage
    {
        public uint CraftNetId;
        public bool Take;
    }

    public struct PilotInputMessage : NetworkMessage
    {
        public uint CraftNetId;
        public ushort Seq;
        public Vector3 Aim;      // world direction the nose should point at
        public Vector3 Up;       // world up for the craft (roll)
        public byte Throttle;    // 0..255 = 0..100 % of the current max speed
        public byte Flags;       // bit 0 = afterburner on (Shift toggle), bit 1 = gun trigger held (LMB), bit 2 = guns armed (key 1)
        public byte Keys;        // Newtonian driver, held keys: CraftPilotServer.NewtonKeys bits (W burn, S brake, Q/E/R/F RCS)
    }

    public struct PilotStateMessage : NetworkMessage
    {
        public uint CraftNetId;
        public bool Piloted;
        public float SendInterval; // SplineNetworkTransform.ServerSendInterval every peer must use for this craft
        public byte Reason;        // CraftPilotServer.Reason, for a refusal or a release
        public byte Mode;          // CraftPilotServer.DriveMode the server flies this craft with (client picks its keys)
    }

    public struct PilotCommandMessage : NetworkMessage
    {
        public uint CraftNetId;
        public byte Command;        // CraftPilotServer.Command
        public Vector3 Aim;         // aim direction when the key was pressed (lock picks the track nearest to it)
        public string[] MissileTypes; // fire: missile SaveKeys of the ENABLED groups, in key order 2..9 (first usable fires)
    }

    public struct PilotFeedbackMessage : NetworkMessage
    {
        public uint CraftNetId;
        public byte Code;           // CraftPilotServer.Feedback
        public ushort TrackId;      // TurretLocked: the TurretLock track's ID (HUD marker), else 0
    }

    internal static class CraftPilotNet
    {
        internal static void InstallSerializers()
        {
            Writer<PilotRequestMessage>.write = (w, m) => { w.WriteUInt(m.CraftNetId); w.WriteBool(m.Take); };
            Reader<PilotRequestMessage>.read = r => new PilotRequestMessage { CraftNetId = r.ReadUInt(), Take = r.ReadBool() };

            Writer<PilotInputMessage>.write = (w, m) =>
            {
                w.WriteUInt(m.CraftNetId);
                w.WriteUShort(m.Seq);
                w.WriteVector3(m.Aim);
                w.WriteVector3(m.Up);
                w.WriteByte(m.Throttle);
                w.WriteByte(m.Flags);
                w.WriteByte(m.Keys);
            };
            Reader<PilotInputMessage>.read = r => new PilotInputMessage
            {
                CraftNetId = r.ReadUInt(),
                Seq = r.ReadUShort(),
                Aim = r.ReadVector3(),
                Up = r.ReadVector3(),
                Throttle = r.ReadByte(),
                Flags = r.ReadByte(),
                Keys = r.ReadByte(),
            };

            Writer<PilotStateMessage>.write = (w, m) =>
            {
                w.WriteUInt(m.CraftNetId);
                w.WriteBool(m.Piloted);
                w.WriteFloat(m.SendInterval);
                w.WriteByte(m.Reason);
                w.WriteByte(m.Mode);
            };
            Reader<PilotStateMessage>.read = r => new PilotStateMessage
            {
                CraftNetId = r.ReadUInt(),
                Piloted = r.ReadBool(),
                SendInterval = r.ReadFloat(),
                Reason = r.ReadByte(),
                Mode = r.ReadByte(),
            };

            Writer<PilotCommandMessage>.write = (w, m) =>
            {
                w.WriteUInt(m.CraftNetId);
                w.WriteByte(m.Command);
                w.WriteVector3(m.Aim);
                int n = m.MissileTypes != null ? Mathf.Min(m.MissileTypes.Length, 16) : 0;
                w.WriteByte((byte)n);
                for (int i = 0; i < n; i++) w.WriteString(m.MissileTypes[i]);
            };
            Reader<PilotCommandMessage>.read = r =>
            {
                var m = new PilotCommandMessage { CraftNetId = r.ReadUInt(), Command = r.ReadByte(), Aim = r.ReadVector3() };
                int n = Mathf.Min(r.ReadByte(), 16);
                m.MissileTypes = new string[n];
                for (int i = 0; i < n; i++) m.MissileTypes[i] = r.ReadString();
                return m;
            };

            Writer<PilotFeedbackMessage>.write = (w, m) => { w.WriteUInt(m.CraftNetId); w.WriteByte(m.Code); w.WriteUShort(m.TrackId); };
            Reader<PilotFeedbackMessage>.read = r => new PilotFeedbackMessage { CraftNetId = r.ReadUInt(), Code = r.ReadByte(), TrackId = r.ReadUShort() };
        }

        internal static void RegisterServerHandlers()
        {
            NetworkServer.ReplaceHandler<PilotRequestMessage>(CraftPilotServer.OnRequest, true);
            NetworkServer.ReplaceHandler<PilotInputMessage>(CraftPilotServer.OnInput, true);
            NetworkServer.ReplaceHandler<PilotCommandMessage>(CraftPilotServer.OnCommand, true);
        }

        internal static void RegisterClientHandler()
        {
            NetworkClient.ReplaceHandler<PilotStateMessage>(CraftPilotClient.OnState, true);
            NetworkClient.ReplaceHandler<PilotFeedbackMessage>(CraftPilotClient.OnFeedback, true);
        }
    }
}
