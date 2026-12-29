// VoicepackSelectorEntry - mod entry point for 0VoicepackSelector.dll (Andrake's local voice pack selector).
//
// Client-side only. Picks are stored in your fleet files and applied on your machine; the server and other players
// never see them, so it is safe to use on a dedicated server or someone else's lobby without them having the mod.
// On a headless build (dedicated server) it patches nothing.
//
// One entry point per DLL, own Harmony ID, all-or-nothing: if any target or private member is missing, nothing is
// patched; if patching throws, every patch of THIS ID is removed again.
//
// Patches (all verified in the game decompile, 0.6.2.6):
//   UI.MainMenu.OnFinishedLoading(BundleManager.ModLoadReport)      postfix  rescan voice/announcer packs after mods load
//   Ships.Fleet.ReadXMLFleet(FilePath)                               postfix  read <Voicepack> tags from the fleet file
//   Ships.Fleet.LoadFromBuffer(byte[])                               postfix  read them from the fleet bytes a match spawns from
//   Ships.Fleet(string, HullBadge, SerializedFleet, Guid)            postfix  pass the picks on to the match Fleet
//   Ships.Fleet(string, HullBadge, SerializedFleet, ShipSpawnCallback) postfix pass the picks on to the editor Fleet
//   Ships.Fleet.GetSerializable()                                    postfix  pass the picks on to the fleet being saved
//   Ships.Fleet.WriteFleetFile(string, string, SerializedFleet)      postfix  write <Voicepack> tags back after a save
//   (picks are kept per fleet file, see VoicepackFleetData)
//   FleetEditor.FleetCompositionSubmodeController.EditShipIdentity() prefix   remember which ship is being edited
//   FleetEditor.ModalShipIdentity.Set(...)                           postfix  add/fill the Voicepack dropdown
//   FleetEditor.ModalShipIdentity.Confirm()                          prefix   store the pick (before the window closes)
//   FleetEditor.ModalShipIdentity.Cancel()                           postfix  forget the edited ship
//   UI.ModalSettings.Init()                                          postfix  add/fill the Announcer dropdown
//   UI.ModalSettings.ApplyChanges()                                  postfix  save the announcer pick
//   UI.ModalSettings.Cancel()                                        postfix  reset the announcer dropdown
//   Game.Units.ShipController.Initialize(DynamicArmorManager)        prefix   give your ships their picked voice
//   Game.Units.ShipController.GetFullSaveState()                     postfix  keep our marker address out of saves
//   Game.SkirmishGameManager.Awake()                                 postfix  set the picked announcer
// No __args anywhere (HarmonyX 2.5.5); parameters are taken by their original names or __instance/__result.

using System;
using System.Collections.Generic;
using System.Reflection;
using FleetEditor;
using Game;
using Game.Units;
using HarmonyLib;
using Modding;
using Ships;
using Ships.SaveGame;
using Ships.Serialization;
using UI;
using UnityEngine;
using UnityEngine.Rendering;
using Utility;

namespace AndrakeVoicepack
{
    public class VoicepackSelectorEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.voicepackselector";
        public const string LogTag = "[VoicepackSelector]";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(VoicepackSelectorEntry).Assembly.GetName();

            if (Application.isBatchMode || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.Log($"{LogTag} {name.Name} {name.Version}: headless build, nothing patched (client-side mod).");
                return;
            }

            if (!VoicepackAccess.Init(out string missingMembers))
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: vanilla members not found: {missingMembers}. Nothing patched; voices stay vanilla.");
                return;
            }

            var patches = new List<(MethodBase target, string label, string prefix, string postfix)>
            {
                (AccessTools.DeclaredMethod(typeof(MainMenu), "OnFinishedLoading"), "MainMenu.OnFinishedLoading", null, nameof(MainMenuFinishedLoadingPostfix)),
                (AccessTools.DeclaredMethod(typeof(Fleet), "ReadXMLFleet"), "Fleet.ReadXMLFleet", null, nameof(ReadXMLFleetPostfix)),
                (AccessTools.DeclaredMethod(typeof(Fleet), "LoadFromBuffer"), "Fleet.LoadFromBuffer", null, nameof(LoadFromBufferPostfix)),
                (AccessTools.DeclaredConstructor(typeof(Fleet), new[] { typeof(string), typeof(HullBadge), typeof(SerializedFleet), typeof(Guid) }), "Fleet(string, HullBadge, SerializedFleet, Guid)", null, nameof(FleetFromSerializedPostfix)),
                (AccessTools.DeclaredConstructor(typeof(Fleet), new[] { typeof(string), typeof(HullBadge), typeof(SerializedFleet), typeof(Fleet.ShipSpawnCallback) }), "Fleet(string, HullBadge, SerializedFleet, ShipSpawnCallback)", null, nameof(FleetFromSerializedPostfix)),
                (AccessTools.DeclaredMethod(typeof(Fleet), "GetSerializable"), "Fleet.GetSerializable", null, nameof(GetSerializablePostfix)),
                (AccessTools.DeclaredMethod(typeof(Fleet), "WriteFleetFile"), "Fleet.WriteFleetFile", null, nameof(WriteFleetFilePostfix)),
                (AccessTools.DeclaredMethod(typeof(FleetCompositionSubmodeController), "EditShipIdentity"), "FleetCompositionSubmodeController.EditShipIdentity", nameof(EditShipIdentityPrefix), null),
                (AccessTools.DeclaredMethod(typeof(ModalShipIdentity), "Set"), "ModalShipIdentity.Set", null, nameof(ShipIdentitySetPostfix)),
                (AccessTools.DeclaredMethod(typeof(ModalShipIdentity), "Confirm"), "ModalShipIdentity.Confirm", nameof(ShipIdentityConfirmPrefix), null),
                (AccessTools.DeclaredMethod(typeof(ModalShipIdentity), "Cancel"), "ModalShipIdentity.Cancel", null, nameof(ShipIdentityCancelPostfix)),
                (AccessTools.DeclaredMethod(typeof(ModalSettings), "Init"), "ModalSettings.Init", null, nameof(SettingsInitPostfix)),
                (AccessTools.DeclaredMethod(typeof(ModalSettings), "ApplyChanges"), "ModalSettings.ApplyChanges", null, nameof(SettingsApplyPostfix)),
                (AccessTools.DeclaredMethod(typeof(ModalSettings), "Cancel"), "ModalSettings.Cancel", null, nameof(SettingsCancelPostfix)),
                (AccessTools.DeclaredMethod(typeof(ShipController), "Initialize"), "ShipController.Initialize", nameof(ShipInitializePrefix), null),
                (AccessTools.DeclaredMethod(typeof(ShipController), "GetFullSaveState"), "ShipController.GetFullSaveState", null, nameof(GetFullSaveStatePostfix)),
                (AccessTools.DeclaredMethod(typeof(SkirmishGameManager), "Awake"), "SkirmishGameManager.Awake", null, nameof(SkirmishGameManagerAwakePostfix)),
            };

            var missing = new List<string>();
            foreach (var p in patches)
                if (p.target == null) missing.Add(p.label);
            if (missing.Count > 0)
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: methods not found: {string.Join(", ", missing)}. Nothing patched; voices stay vanilla.");
                return;
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                foreach (var p in patches)
                {
                    harmony.Patch(p.target,
                        prefix: p.prefix != null ? new HarmonyMethod(typeof(VoicepackSelectorEntry), p.prefix) : null,
                        postfix: p.postfix != null ? new HarmonyMethod(typeof(VoicepackSelectorEntry), p.postfix) : null);
                }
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

        // ---- patch methods: every one catches its own errors so vanilla always continues ----

        private static void MainMenuFinishedLoadingPostfix()
        {
            try { VoicepackRegistry.Rescan(); }
            catch (Exception e) { Debug.LogError($"{LogTag} Pack scan failed: {e}"); }
        }

        // Also runs on a worker thread (fleet lists load in Task.Run); VoicepackFleetData touches no Unity object here.
        private static void ReadXMLFleetPostfix(FilePath path, SerializedFleet __result)
        {
            if (__result == null) return;
            try { VoicepackFleetData.ReadFromFile(path, __result); }
            catch (Exception e) { Debug.LogWarning($"{LogTag} Could not read voice packs from {path}: {e.Message}"); }
        }

        private static void LoadFromBufferPostfix(byte[] buffer, SerializedFleet __result)
        {
            if (__result == null) return;
            try { VoicepackFleetData.ReadFromBuffer(buffer, __result); }
            catch (Exception e) { Debug.LogWarning($"{LogTag} Could not read voice packs from a fleet buffer: {e.Message}"); }
        }

        private static void FleetFromSerializedPostfix(Fleet __instance, SerializedFleet saved)
        {
            try { VoicepackFleetData.CopyToFleet(saved, __instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} Passing voice packs to a fleet failed: {e}"); }
        }

        private static void GetSerializablePostfix(Fleet __instance, SerializedFleet __result)
        {
            try { VoicepackFleetData.CopyToSerialized(__instance, __result); }
            catch (Exception e) { Debug.LogError($"{LogTag} Passing voice packs to a saved fleet failed: {e}"); }
        }

        private static void WriteFleetFilePostfix(string folder, string saveName, SerializedFleet fleet, bool __result)
        {
            if (!__result) return;
            try { VoicepackFleetData.WriteToFile(Fleet.FullLocalFleetPath(folder, saveName), fleet); }
            catch (Exception e) { Debug.LogError($"{LogTag} Could not save voice packs into fleet '{saveName}': {e}"); }
        }

        private static void EditShipIdentityPrefix(FleetCompositionSubmodeController __instance)
        {
            try { VoicepackShipUI.Arm(__instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} EditShipIdentity prefix failed: {e}"); }
        }

        private static void ShipIdentitySetPostfix(ModalShipIdentity __instance)
        {
            try { VoicepackShipUI.OnSet(__instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} Ship identity window setup failed: {e}"); }
        }

        private static void ShipIdentityConfirmPrefix(ModalShipIdentity __instance)
        {
            try { VoicepackShipUI.OnConfirm(__instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} Storing the voice pack pick failed: {e}"); }
        }

        private static void ShipIdentityCancelPostfix()
        {
            VoicepackShipUI.OnCancel();
        }

        private static void SettingsInitPostfix(ModalSettings __instance)
        {
            try { VoicepackAnnouncer.OnSettingsInit(__instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} Settings window setup failed: {e}"); }
        }

        private static void SettingsApplyPostfix(ModalSettings __instance)
        {
            try { VoicepackAnnouncer.OnSettingsApplied(__instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} Saving the announcer pick failed: {e}"); }
        }

        private static void SettingsCancelPostfix(ModalSettings __instance)
        {
            try { VoicepackAnnouncer.OnSettingsCancel(__instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} Settings cancel failed: {e}"); }
        }

        private static void ShipInitializePrefix(ShipController __instance)
        {
            try { VoicepackShipApply.BeforeInitialize(__instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} Setting a ship's voice failed: {e}"); }
        }

        private static void GetFullSaveStatePostfix(SavedShipState __result)
        {
            try { VoicepackShipApply.CleanSaveState(__result); }
            catch (Exception e) { Debug.LogError($"{LogTag} Save state cleanup failed: {e}"); }
        }

        private static void SkirmishGameManagerAwakePostfix(SkirmishGameManager __instance)
        {
            try { VoicepackAnnouncer.OnManagerAwake(__instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} Setting the announcer failed: {e}"); }
        }
    }
}
