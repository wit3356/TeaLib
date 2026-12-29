// HullBreakupTestKill - the Test Kill Key option of HullBreakup: Ctrl+Shift+K destroys the selected ship and its structure.
//
// For testing only. It works only on hulls whose prefab has the box ticked:
//   Host / solo game      any selected ship.
//   Dedicated server      the client asks the server, which only does it for a ship of the player who asks.
//
// The ship dies through vanilla's own code, so everything after it (netcode, wreck, break-up) is the same as in battle:
//   HullStructure.DoDamage + ShipController.ApplyDamageFrame     structure HP to 0, vanilla sends it to the clients
//   ShipController.ForceEliminate(Destroyed)                     the kill, synced in vanilla's status summary
// Both ShipController methods are not public, so they are called by reflection.

using System.Reflection;
using Game;
using Game.Units;
using HarmonyLib;
using Mirror;
using Ships;
using UnityEngine;

namespace AndrakeHullBreakup
{
    public struct HullBreakupKillMessage : NetworkMessage
    {
        public uint ShipNetId;
    }

    internal static class HullBreakupTestKill
    {
        private static readonly MethodInfo _applyDamageFrame =
            AccessTools.Method(typeof(ShipController), "ApplyDamageFrame", new[] { typeof(DamageFrame) });
        private static readonly MethodInfo _forceEliminate =
            AccessTools.Method(typeof(ShipController), "ForceEliminate", new[] { typeof(EliminationReason) });

        private static bool _installed;

        internal static void InstallSerializers()
        {
            if (_installed) return;
            _installed = true;
            Writer<HullBreakupKillMessage>.write = (writer, message) => writer.WriteUInt(message.ShipNetId);
            Reader<HullBreakupKillMessage>.read = reader => new HullBreakupKillMessage { ShipNetId = reader.ReadUInt() };
        }

        // Called by every HullBreakup hull on a server, because Mirror forgets its handlers between matches. Also by hulls
        // with the box unticked: a server without a handler disconnects the client that sends the message (Mirror does
        // that for every unknown message), which would happen when client and server run different builds of a ship.
        internal static void RegisterServerHandler()
        {
            InstallSerializers();
            NetworkServer.ReplaceHandler<HullBreakupKillMessage>(Receive);
        }

        internal static bool KeyPressed()
        {
            return Input.GetKeyDown(KeyCode.K)
                && (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl))
                && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
        }

        internal static void Request(ShipController ship)
        {
            InstallSerializers();
            if (NetworkServer.active) Kill(ship);
            else NetworkClient.Send(new HullBreakupKillMessage { ShipNetId = ship.netId });
        }

        private static void Receive(NetworkConnection sender, HullBreakupKillMessage message)
        {
            if (!NetworkServer.spawned.TryGetValue(message.ShipNetId, out NetworkIdentity identity) || identity == null) return;
            ShipController ship = identity.GetComponent<ShipController>();
            if (ship == null || ship.OwnedBy == null || ship.OwnedBy.connectionToClient != sender) return;
            HullBreakup breakup = ship.GetComponentInChildren<HullBreakup>();
            if (breakup == null || !breakup.TestKillKey) return;
            Kill(ship);
        }

        private static void Kill(ShipController ship)
        {
            if (_applyDamageFrame == null || _forceEliminate == null)
            {
                Debug.LogError($"{HullBreakupEntry.LogTag} Test kill: ShipController.ApplyDamageFrame or ForceEliminate not found.");
                return;
            }
            BaseHull hull = ship.Ship.Hull;
            HullStructure structure = hull.Structure;
            if (structure == null)
            {
                Debug.LogWarning($"{HullBreakupEntry.LogTag} Test kill: {ship.name} has no hull structure, so it can die but never break apart.");
            }
            else if (!structure.IsDestroyed)
            {
                ((ISubDamageable)structure).DoDamage(structure.CurrentHealth + 1000f, null, default);
                _applyDamageFrame.Invoke(ship, new object[] { hull.CollectDamageFrame() });
            }
            _forceEliminate.Invoke(ship, new object[] { EliminationReason.Destroyed });
            Debug.Log($"{HullBreakupEntry.LogTag} Test kill: {ship.name}, status {ship.StatusSummary.Eliminated}, structure destroyed {hull.StructureDestroyed}");
        }
    }
}
