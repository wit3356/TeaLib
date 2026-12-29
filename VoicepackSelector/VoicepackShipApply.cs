// VoicepackShipApply - gives your own ships their picked voice pack when they spawn.
//
// Verified in the game decompile (0.6.2.6), ShipController.Initialize(DynamicArmorManager):
//  - runs on every machine for every ship (Ship.SyncroutineSpawnShipForPlayer is started with
//    StartNewSyncroutineClient; saved games go through SkirmishGameManager), after SetInitialOwner set OwnedBy.
//  - it asks AddressableResourceCollection<VoiceCallbackSet>("VoiceCallbackSet") for a random voice, and the callback
//    returns at once if _voiceSetAddress is already valid. Nothing syncs the voice over the network.
// So a prefix that fills _voiceSetAddress (+ _voiceSet / _voiceSetHandle) before vanilla runs makes vanilla keep our pick,
// on this machine only. Other players and the server keep their own random voice for your ships, as in vanilla.
//
// Bundle packs have no Addressables address. We give them a marker address so vanilla skips its random pick, and the
// GetFullSaveState postfix removes that marker from save states (a host save would otherwise try to load it on reload).

using Game;
using Game.Units;
using Mirror;
using Ships;
using Ships.SaveGame;
using Sound;
using UnityEngine;
using UnityEngine.ResourceManagement.AsyncOperations;
using Utility;

namespace AndrakeVoicepack
{
    internal static class VoicepackShipApply
    {
        public const string MarkerPrefix = "andrake.voicepackselector/";

        public static void BeforeInitialize(ShipController controller)
        {
            if (!NetworkClient.active) return;                 // dedicated server: nothing to hear
            SkirmishPlayer owner = controller.OwnedBy;
            if (owner == null || !owner.IsLocalPlayer) return; // only your own ships talk to you
            Ship ship = controller.Ship;
            if (ship == null) return;

            string id = VoicepackFleetData.Get(ship);   // picks of the fleet file this match was launched with
            if (id == null) return;
            if (VoicepackAccess.VoiceAddress(controller).IsValid) return;   // already has one

            VoicepackEntry pack = VoicepackRegistry.Find(id);
            if (pack == null)
            {
                Debug.LogWarning($"{VoicepackSelectorEntry.LogTag} {ship.ShipName}: voice pack '{id}' is not loaded; the game picks a random voice.");
                return;
            }

            if (pack.Asset != null)
            {
                VoicepackAccess.VoiceAddress(controller) = new AssetAddress<VoiceCallbackSet>(MarkerPrefix + pack.Id);
                VoicepackAccess.VoiceSet(controller) = pack.Asset;
            }
            else if (pack.Location != null)
            {
                AssetAddress<VoiceCallbackSet> address = pack.Location.ToAddress<VoiceCallbackSet>();
                if (!address.IsValid) return;
                VoicepackAccess.VoiceAddress(controller) = address;
                AsyncOperationHandle<VoiceCallbackSet> handle = address.Load();
                VoicepackAccess.VoiceHandle(controller) = handle;
                handle.Completed += op =>
                {
                    // Same as vanilla's own callback; skip if the ship is gone or got another voice meanwhile.
                    if (controller != null && VoicepackAccess.VoiceAddress(controller) == address)
                        VoicepackAccess.VoiceSet(controller) = op.Result;
                };
            }
            else return;

            Debug.Log($"{VoicepackSelectorEntry.LogTag} {ship.ShipName}: voice pack '{pack.Id}'.");
        }

        public static void CleanSaveState(SavedShipState state)
        {
            if (state == null || !state.VoiceAddress.IsValid) return;
            if (state.VoiceAddress.Address != null && state.VoiceAddress.Address.StartsWith(MarkerPrefix))
                state.VoiceAddress = AssetAddress<VoiceCallbackSet>.Empty;
        }
    }
}
