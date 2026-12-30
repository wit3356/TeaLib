// ShipHandoverTest - test-only switch for checking 0ShipHandover alone on one PC. Off for everybody by default.
//
// Turned on by an empty file, read when a match starts (no rebuild needed, and it can't ship with the mod):
//   %USERPROFILE%\AppData\LocalLow\Eridanus Industries\Nebulous\ShipHandoverTest.txt
// Delete the file to turn it off.
//
// While on, and only on the machine that hosts the match:
//   - the ship table button also shows without a human teammate (see ShipHandoverEntry.StartGamePostfix)
//   - F9  gives the selected ship to the first bot on your team
//   - F10 takes the selected bot ship, or the last one you gave
// Both keys call SkirmishGameManager.HostTransferShipGroup, the vanilla transfer the table ends in.
// They skip the network command and its server check, so those still need a second player.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game;
using Game.Units;
using Mirror;
using SmallCraft;
using UI;
using UnityEngine;

namespace AndrakeShipHandover
{
    public class ShipHandoverTest : MonoBehaviour
    {
        public const string FileName = "ShipHandoverTest.txt";

        private ShipController _lastGiven;

        // Host only: clients and dedicated servers never get test mode.
        public static bool Enabled =>
            NetworkServer.active && NetworkClient.active && File.Exists(Path.Combine(Application.persistentDataPath, FileName));

        // Lives in the match scene, so it goes away with the match.
        public static void Begin()
        {
            new GameObject("ShipHandoverTest").AddComponent<ShipHandoverTest>();
            Debug.LogWarning($"{ShipHandoverEntry.LogTag} TEST MODE is on. F9 = give the selected ship to a bot teammate, F10 = take it back. Delete {FileName} to turn it off.");
        }

        private void Update()
        {
            bool give = Input.GetKeyDown(KeyCode.F9);
            bool take = Input.GetKeyDown(KeyCode.F10);
            if ((!give && !take) || UIKeyboardBlocker.KeyboardBlocked) return;

            try
            {
                SkirmishGameManager manager = SkirmishGameManager.Instance;
                if (!NetworkServer.active || manager == null || manager.InCampaign
                    || manager.CurrentGameState != SkirmishGameState.Running) return;
                HumanSkirmishPlayer local = manager.SkirmishLocalPlayer;
                if (local == null || local.Team == null || local.HasRetired) return;

                ShipController selected = local.Selected as ShipController;
                if (give) Give(manager, local, selected);
                else Take(manager, local, selected);
            }
            catch (Exception e)
            {
                Debug.LogError($"{ShipHandoverEntry.LogTag} TEST transfer failed: {e}");
            }
        }

        private void Give(SkirmishGameManager manager, HumanSkirmishPlayer local, ShipController ship)
        {
            if (ship == null || ship.OwnedBy != local || ship.IsEliminated)
            {
                Say("select one of your own living ships first.");
                return;
            }
            BotSkirmishPlayer bot = local.Team.BotPlayers.FirstOrDefault(b => b != null && !b.HasRetired);
            if (bot == null)
            {
                Say("there is no bot on your team.");
                return;
            }
            Transfer(manager, bot, ship);
            _lastGiven = ship;
        }

        private void Take(SkirmishGameManager manager, HumanSkirmishPlayer local, ShipController ship)
        {
            if (ship == null || ship.OwnedBy == local) ship = _lastGiven;
            if (ship == null || ship.IsEliminated || !(ship.OwnedBy is BotSkirmishPlayer) || ship.OwnedBy.TeamId != local.TeamId)
            {
                Say("select a living ship of a bot on your team first.");
                return;
            }
            Transfer(manager, local, ship);
        }

        private static void Transfer(SkirmishGameManager manager, SkirmishPlayer to, ShipController ship)
        {
            string from = ship.OwnedBy.PlayerName;
            manager.HostTransferShipGroup(to, new List<ShipController> { ship }, new List<SpacecraftGroup>());
            bool ok = ship.OwnedBy == to && to.PlayerFleet.FleetShips.Contains(ship.Ship);
            Say($"{ship.Ship.ShipDisplayName}: {from} -> {to.PlayerName}, {(ok ? "OK" : "FAILED, the owner or fleet did not change")}.");
        }

        private static void Say(string text) => Debug.Log($"{ShipHandoverEntry.LogTag} TEST: {text}");
    }
}
