// HullDebrisNet - one message from the server with the poses of a wreck's pushable pieces.
//
// 21 bytes per piece. Only pieces that moved are sent, at most 10 times a second; at rest a full set every 10 seconds.
//
// No Mirror Weaver: Writer<T>.write / Reader<T>.read are set by hand (InstallSerializers).
// The client handler is registered by a Harmony postfix on NetworkClient.RegisterSystemHandlers (HullBreakupEntry),
// because Mirror disconnects a client that gets a message it has no handler for, and clears all handlers on Shutdown.

using System.Collections.Generic;
using Mirror;
using UnityEngine;

namespace AndrakeHullBreakup
{
    public struct HullDebrisPose
    {
        public byte Piece;
        public Vector3 Position;        // world
        public Quaternion Rotation;     // world
    }

    public struct HullDebrisMessage : NetworkMessage
    {
        public uint ShipNetId;
        public ushort Sequence;
        public HullDebrisPose[] Poses;
    }

    internal static class HullDebrisNet
    {
        private const int MaxPosesPerMessage = 45;      // about 950 bytes, must fit in one unreliable packet

        private static bool _installed;

        // Normally called by HullBreakupEntry. Also by everything below that needs it, in case the entry point did not run.
        internal static void InstallSerializers()
        {
            if (_installed) return;
            _installed = true;
            Writer<HullDebrisMessage>.write = Write;
            Reader<HullDebrisMessage>.read = Read;
        }

        internal static void RegisterClientHandler()
        {
            InstallSerializers();
            NetworkClient.ReplaceHandler<HullDebrisMessage>(HullDebris.Receive);
        }

        internal static void Send(uint shipNetId, ref ushort sequence, List<HullDebrisPose> poses, int channel)
        {
            InstallSerializers();
            for (int start = 0; start < poses.Count; start += MaxPosesPerMessage)
            {
                unchecked { sequence++; }
                NetworkServer.SendToReady(new HullDebrisMessage
                {
                    ShipNetId = shipNetId,
                    Sequence = sequence,
                    Poses = poses.GetRange(start, Mathf.Min(MaxPosesPerMessage, poses.Count - start)).ToArray()
                }, channel);
            }
        }

        private static void Write(NetworkWriter writer, HullDebrisMessage message)
        {
            writer.WriteUInt(message.ShipNetId);
            writer.WriteUShort(message.Sequence);
            writer.WriteByte((byte)message.Poses.Length);
            foreach (HullDebrisPose pose in message.Poses)
            {
                writer.WriteByte(pose.Piece);
                writer.WriteVector3(pose.Position);
                writer.WriteShort(Pack(pose.Rotation.x));
                writer.WriteShort(Pack(pose.Rotation.y));
                writer.WriteShort(Pack(pose.Rotation.z));
                writer.WriteShort(Pack(pose.Rotation.w));
            }
        }

        private static HullDebrisMessage Read(NetworkReader reader)
        {
            HullDebrisMessage message = new HullDebrisMessage { ShipNetId = reader.ReadUInt(), Sequence = reader.ReadUShort() };
            message.Poses = new HullDebrisPose[reader.ReadByte()];
            for (int i = 0; i < message.Poses.Length; i++)
            {
                HullDebrisPose pose = new HullDebrisPose { Piece = reader.ReadByte(), Position = reader.ReadVector3() };
                float x = Unpack(reader.ReadShort()), y = Unpack(reader.ReadShort());
                float z = Unpack(reader.ReadShort()), w = Unpack(reader.ReadShort());
                pose.Rotation = Quaternion.Normalize(new Quaternion(x, y, z, w));
                message.Poses[i] = pose;
            }
            return message;
        }

        private static short Pack(float value)
        {
            return (short)Mathf.RoundToInt(Mathf.Clamp(value, -1f, 1f) * short.MaxValue);
        }

        private static float Unpack(short value)
        {
            return value / (float)short.MaxValue;
        }
    }
}
