// ShipHandoverEntry - mod entry point for 0ShipHandover.dll.
//
// Lets a player give ships to a teammate in multiplayer skirmish, using the vanilla campaign table (Game.UI.CampaignTACONTable).
// The transfer itself is all vanilla: table -> HumanSkirmishPlayer.CmdGiveShipsToTeammate -> SkirmishGameManager.HostTransferShipGroup.
// The game uses that same transfer for skirmish disconnects.
//
// Host lock: the table button only shows if the server (host or dedicated) runs this mod too. The server tells each
// player at match start with an EMPTY vanilla TransferShipGroupMessage (no owner, no ships). Vanilla never sends one like
// that, and a client without the mod ignores it (HandleShipGroupTransferMessage returns when the owner is null).
// A message type of our own would not do: Mirror disconnects a client that gets a message it has no handler for.
//
// Lobby: a host or dedicated server that runs this mod puts it in the multiplayer lobby's "Mods in Use" list. Vanilla does
// the rest, like for a map mod: players without it get the Load Mods button and can't ready up before it is loaded.
//
// One entry point per DLL, own Harmony ID, all-or-nothing: if a target is missing or patching fails,
// every patch of THIS ID is removed again and an error is logged. The campaign is never touched.
//
// Patches:
//   1. HumanSkirmishPlayer.StartGame (postfix)          - SERVER: announces the mod to that player.
//                                                         Client: shows the hidden table button if you have a human teammate
//                                                         and the server announced the mod.
//   2. UI.Pulldown.SetOpen (prefix, client)             - fills the table each time it opens (vanilla fills it only in campaign).
//   3. HumanSkirmishPlayer.UserCode_CmdGiveShipsToTeammate (prefix, SERVER) - vanilla checks owner and team only. We also
//      refuse transfers outside the running match and to players who surrendered or left, and skip dead ships.
//   4. SkirmishGameManager.HandleShipGroupTransferMessage (prefix, client) - picks up the server's announcement.
//   5. SkirmishLobbyManager.CollectNeededMods (postfix, SERVER) - adds this mod to the mods the lobby requires.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game;
using Game.UI;
using Game.Units;
using HarmonyLib;
using Mirror;
using Modding;
using Networking;
using UI;
using UnityEngine;
using UnityEngine.UI;

namespace AndrakeShipHandover
{
    public class ShipHandoverEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.shiphandover";
        public const string LogTag = "[ShipHandover]";

        private static bool _done;
        private static FieldInfo _taconButtonField;

        // Kept per match (the manager is a new object each match). The announcement can arrive before or after the start.
        private static SkirmishGameManager _announcedIn;
        private static SkirmishGameManager _startedIn;

        private static bool _requirementLogged;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(ShipHandoverEntry).Assembly.GetName();

            MethodBase startGame = AccessTools.DeclaredMethod(typeof(HumanSkirmishPlayer), "StartGame", new[] { typeof(bool) });
            MethodBase setOpen = AccessTools.DeclaredMethod(typeof(Pulldown), "SetOpen", new[] { typeof(bool) });
            MethodBase giveShips = AccessTools.DeclaredMethod(typeof(HumanSkirmishPlayer), "UserCode_CmdGiveShipsToTeammate",
                new[] { typeof(SkirmishPlayer), typeof(List<ShipController>) });
            MethodBase transferMessage = AccessTools.DeclaredMethod(typeof(SkirmishGameManager), "HandleShipGroupTransferMessage",
                new[] { typeof(TransferShipGroupMessage) });
            MethodBase neededMods = AccessTools.DeclaredMethod(typeof(SkirmishLobbyManager), "CollectNeededMods", Type.EmptyTypes);
            _taconButtonField = AccessTools.Field(typeof(SkirmishUIMain), "_taconButton");

            if (startGame == null || setOpen == null || giveShips == null || transferMessage == null || neededMods == null
                || _taconButtonField == null || _taconButtonField.FieldType != typeof(Button))
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: vanilla target not found (StartGame: {startGame != null}, SetOpen: {setOpen != null}, "
                    + $"CmdGiveShipsToTeammate: {giveShips != null}, HandleShipGroupTransferMessage: {transferMessage != null}, CollectNeededMods: {neededMods != null}, _taconButton: {_taconButtonField != null}). Nothing patched.");
                return;
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.Patch(startGame, postfix: new HarmonyMethod(typeof(ShipHandoverEntry), nameof(StartGamePostfix)));
                harmony.Patch(setOpen, prefix: new HarmonyMethod(typeof(ShipHandoverEntry), nameof(SetOpenPrefix)));
                harmony.Patch(giveShips, prefix: new HarmonyMethod(typeof(ShipHandoverEntry), nameof(GiveShipsPrefix)));
                harmony.Patch(transferMessage, prefix: new HarmonyMethod(typeof(ShipHandoverEntry), nameof(TransferMessagePrefix)));
                harmony.Patch(neededMods, postfix: new HarmonyMethod(typeof(ShipHandoverEntry), nameof(NeededModsPostfix)));
                Debug.Log($"{LogTag} Patches applied: {name.Name} {name.Version}");
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Harmony patching failed: {e}");
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError($"{LogTag} Unpatch after failure also failed: {e2}"); }
            }
        }

        // ---------- server: lobby ----------

        private static void NeededModsPostfix(SkirmishLobbyManager __instance, HashSet<ulong> __result)
        {
            try
            {
                if (!NetworkServer.active || __instance.IsSoloGame || __result == null) return;

                // The mod folder this DLL was loaded from, so the ID is right however the mod is packaged.
                ModRecord self = ModDatabase.Instance.LoadedMods.FirstOrDefault(m => m.ContainsAssembly(typeof(ShipHandoverEntry).Assembly));
                // A local copy (Mods folder) has a made-up ID that players can't download, so nobody could ready up.
                bool canRequire = !ReferenceEquals(self, null) && self.Info.DownloadedFromWorkshop;
                if (canRequire) __result.Add(self.Info.UniqueIdentifier);

                if (_requirementLogged) return;
                _requirementLogged = true;
                if (canRequire) Debug.Log($"{LogTag} Lobby requires '{self.Info.ModName}' ({self.Info.UniqueIdentifier}).");
                else Debug.LogWarning($"{LogTag} Not loaded from the Steam Workshop, so the lobby can't require this mod.");
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Adding the mod to the lobby's list failed: {e}");
            }
        }

        // ---------- match start ----------

        // Vanilla runs this for every player on the server, and for the local player on a client.
        private static void StartGamePostfix(HumanSkirmishPlayer __instance)
        {
            try
            {
                SkirmishGameManager manager = SkirmishGameManager.Instance;
                if (manager.InCampaign) return;                             // campaign handles its own button

                if (NetworkServer.active && !__instance.isLocalPlayer) Announce(__instance);

                if (!NetworkClient.active || !__instance.isLocalPlayer) return;
                _startedIn = manager;
                if (NetworkServer.active) _announcedIn = manager;           // we are the host, so the host has the mod
                ShowButton(manager);
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Match start failed: {e}");
            }
        }

        // ---------- server ----------

        // Tells one player that this server runs the mod. Harmless for players without it, see the top of the file.
        private static void Announce(HumanSkirmishPlayer player)
        {
            if (player.IsSpectator || player.connectionToClient == null) return;
            player.connectionToClient.Send(new TransferShipGroupMessage { NewOwner = null, Ships = null });
        }

        // ---------- client ----------

        // false = our announcement, nothing for vanilla to do.
        private static bool TransferMessagePrefix(SkirmishGameManager __instance, TransferShipGroupMessage message)
        {
            if (message.NewOwner != null || message.Ships != null) return true;
            _announcedIn = __instance;
            Debug.Log($"{LogTag} The server runs this mod.");
            ShowButton(__instance);
            return false;
        }

        // Shows the table button once the match has started AND the server is known to run the mod.
        private static void ShowButton(SkirmishGameManager manager)
        {
            try
            {
                if (manager == null || _startedIn != manager || _announcedIn != manager || manager.InCampaign) return;
                HumanSkirmishPlayer local = manager.SkirmishLocalPlayer;
                if (local == null || local.IsSpectator) return;
                if (ShipHandoverTest.Enabled) ShipHandoverTest.Begin();     // test only, see ShipHandoverTest.cs
                else if (manager.IsSoloGame || Teammates(local).Count < 2) return;    // nobody to give ships to

                Button button = _taconButtonField.GetValue(manager.UI) as Button;
                if (button == null)
                {
                    Debug.LogError($"{LogTag} Ship table button is missing from the skirmish UI.");
                    return;
                }
                button.gameObject.SetActive(true);
                Debug.Log($"{LogTag} Ship table button shown (visible in the UI: {button.gameObject.activeInHierarchy}).");
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Showing the ship table button failed: {e}");
            }
        }

        // Runs before the table is switched on, the same state vanilla fills it in.
        private static void SetOpenPrefix(Pulldown __instance, bool open)
        {
            if (!open || !(__instance is CampaignTACONTable table)) return;
            try
            {
                SkirmishGameManager manager = SkirmishGameManager.Instance;
                if (!NetworkClient.active || manager == null || manager.InCampaign) return;
                HumanSkirmishPlayer local = manager.SkirmishLocalPlayer;
                if (local == null || local.IsSpectator) return;

                List<HumanSkirmishPlayer> players = Teammates(local);
                List<ShipController> ships = players
                    .Where(p => p.PlayerFleet != null)
                    .SelectMany(p => p.PlayerFleet.FleetShipControllers)
                    .Where(s => s != null && !s.IsEliminated)
                    .ToList();
                table.SetShips(players, null, ships);       // no flagship in skirmish; the sorter accepts null
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Filling the ship table failed: {e}");
            }
        }

        // Human players on the same team who are still playing, including the player.
        private static List<HumanSkirmishPlayer> Teammates(HumanSkirmishPlayer player)
        {
            if (player.Team == null) return new List<HumanSkirmishPlayer>();
            return player.Team.Players.OfType<HumanSkirmishPlayer>()
                .Where(p => p != null && !p.IsSpectator && !p.HasRetired)
                .ToList();
        }

        // ---------- server: checking a transfer ----------

        // false = refuse the whole request. Vanilla still checks owner and team after us.
        private static bool GiveShipsPrefix(HumanSkirmishPlayer __instance, SkirmishPlayer transferTo, List<ShipController> ships)
        {
            try
            {
                if (!NetworkServer.active) return true;
                SkirmishGameManager manager = SkirmishGameManager.Instance;
                if (manager.InCampaign) return true;

                if (manager.CurrentGameState != SkirmishGameState.Running) return false;
                if (transferTo == null || ships == null) return false;
                if (transferTo.IsBot || transferTo.IsSpectator || transferTo.HasRetired || !transferTo.IsConnected) return false;
                if (__instance.HasRetired) return false;

                ships.RemoveAll(s => s == null || s.IsEliminated);
                return ships.Count > 0;
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Ship transfer check failed, transfer refused: {e}");
                return false;
            }
        }
    }
}
