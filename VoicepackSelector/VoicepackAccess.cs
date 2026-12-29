// VoicepackAccess - every private vanilla member this mod touches, looked up once in PostLoad.
// If any lookup fails, Init returns false and the entry point patches nothing (all-or-nothing).
//
// Verified in the game decompile (0.6.2.6):
//   Game.Units.ShipController : AssetAddress<VoiceCallbackSet> _voiceSetAddress, AsyncOperationHandle<VoiceCallbackSet> _voiceSetHandle,
//                               VoiceCallbackSet _voiceSet
//   Ships.Fleet               : bool _modified
//   Game.SkirmishGameManager  : AnnouncerVoiceSet _announcer ([SerializeField])
//   Modding.ModRecord         : List<AssetBundle> _loadedBundles
//   FleetEditor.ModalShipIdentity : TMP_Dropdown _hullSymbolSelect, TMP_InputField _nameInput
//   UI.ModalSettings          : GameObject _dropdownTemplate, Slider _audioMaster, Slider _audioDialog, bool __changed,
//                               private property bool _changed (setter also sets the Apply button interactable)
//   Sound.VoiceCallbackLine   : AudioClip[] _calm, _tense, _panicked

using System;
using System.Collections.Generic;
using System.Reflection;
using FleetEditor;
using Game;
using Game.Units;
using HarmonyLib;
using Modding;
using Ships;
using Sound;
using TMPro;
using UI;
using UnityEngine;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.UI;
using Utility;

namespace AndrakeVoicepack
{
    internal static class VoicepackAccess
    {
        internal static AccessTools.FieldRef<ShipController, AssetAddress<VoiceCallbackSet>> VoiceAddress;
        internal static AccessTools.FieldRef<ShipController, AsyncOperationHandle<VoiceCallbackSet>> VoiceHandle;
        internal static AccessTools.FieldRef<ShipController, VoiceCallbackSet> VoiceSet;
        internal static AccessTools.FieldRef<Fleet, bool> FleetModified;
        internal static AccessTools.FieldRef<SkirmishGameManager, AnnouncerVoiceSet> Announcer;
        internal static AccessTools.FieldRef<ModRecord, List<AssetBundle>> LoadedBundles;
        internal static AccessTools.FieldRef<ModalShipIdentity, TMP_Dropdown> HullSymbolSelect;
        internal static AccessTools.FieldRef<ModalShipIdentity, TMP_InputField> NameInput;
        internal static AccessTools.FieldRef<ModalSettings, GameObject> DropdownTemplate;
        internal static AccessTools.FieldRef<ModalSettings, Slider> AudioMaster;
        internal static AccessTools.FieldRef<ModalSettings, Slider> AudioDialog;
        internal static AccessTools.FieldRef<ModalSettings, bool> SettingsChangedField;
        internal static MethodInfo SettingsChangedSetter;
        internal static AccessTools.FieldRef<VoiceCallbackLine, AudioClip[]> LineCalm;
        internal static AccessTools.FieldRef<VoiceCallbackLine, AudioClip[]> LineTense;
        internal static AccessTools.FieldRef<VoiceCallbackLine, AudioClip[]> LinePanicked;

        internal static bool Init(out string error)
        {
            var missing = new List<string>();

            VoiceAddress = Ref<ShipController, AssetAddress<VoiceCallbackSet>>("_voiceSetAddress", missing);
            VoiceHandle = Ref<ShipController, AsyncOperationHandle<VoiceCallbackSet>>("_voiceSetHandle", missing);
            VoiceSet = Ref<ShipController, VoiceCallbackSet>("_voiceSet", missing);
            FleetModified = Ref<Fleet, bool>("_modified", missing);
            Announcer = Ref<SkirmishGameManager, AnnouncerVoiceSet>("_announcer", missing);
            LoadedBundles = Ref<ModRecord, List<AssetBundle>>("_loadedBundles", missing);
            HullSymbolSelect = Ref<ModalShipIdentity, TMP_Dropdown>("_hullSymbolSelect", missing);
            NameInput = Ref<ModalShipIdentity, TMP_InputField>("_nameInput", missing);
            DropdownTemplate = Ref<ModalSettings, GameObject>("_dropdownTemplate", missing);
            AudioMaster = Ref<ModalSettings, Slider>("_audioMaster", missing);
            AudioDialog = Ref<ModalSettings, Slider>("_audioDialog", missing);
            SettingsChangedField = Ref<ModalSettings, bool>("__changed", missing);
            LineCalm = Ref<VoiceCallbackLine, AudioClip[]>("_calm", missing);
            LineTense = Ref<VoiceCallbackLine, AudioClip[]>("_tense", missing);
            LinePanicked = Ref<VoiceCallbackLine, AudioClip[]>("_panicked", missing);

            SettingsChangedSetter = AccessTools.PropertySetter(typeof(ModalSettings), "_changed");
            if (SettingsChangedSetter == null) missing.Add("ModalSettings._changed (setter)");

            error = missing.Count == 0 ? null : string.Join(", ", missing);
            return missing.Count == 0;
        }

        private static AccessTools.FieldRef<T, F> Ref<T, F>(string field, List<string> missing) where T : class
        {
            try
            {
                return AccessTools.FieldRefAccess<T, F>(field);
            }
            catch (Exception)
            {
                missing.Add(typeof(T).Name + "." + field);
                return null;
            }
        }

        internal static void MarkSettingsChanged(ModalSettings settings)
        {
            try { SettingsChangedSetter.Invoke(settings, new object[] { true }); }
            catch (Exception e) { Debug.LogWarning($"{VoicepackSelectorEntry.LogTag} Could not enable the Apply button: {e.Message}"); }
        }

        // Depth-first search by GameObject name (includes inactive children).
        internal static Transform FindDeep(Transform root, string name)
        {
            if (root == null) return null;
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindDeep(root.GetChild(i), name);
                if (found != null) return found;
            }
            return null;
        }

        // The child of the shared container that holds 'item'. The container is the first ancestor of 'item'
        // that also contains 'sibling'. Falls back to item's parent when there is no sibling.
        internal static Transform RowOf(Transform item, Transform sibling)
        {
            if (item == null) return null;
            if (sibling == null) return item.parent != null ? item.parent : item;
            Transform t = item;
            while (t.parent != null && !sibling.IsChildOf(t.parent))
                t = t.parent;
            return t.parent != null ? t : item;
        }

        // Sets a row's label: the first TextMeshProUGUI in 'row' that is not inside 'exclude' (the dropdown).
        // Removes LocalizedUIString on that label, which would otherwise put the cloned row's old text back on a locale change.
        internal static TextMeshProUGUI SetRowLabel(GameObject row, Transform exclude, string text)
        {
            foreach (TextMeshProUGUI tmp in row.GetComponentsInChildren<TextMeshProUGUI>(true))
            {
                if (exclude != null && tmp.transform.IsChildOf(exclude)) continue;
                LocalizedUIString loc = tmp.GetComponent<LocalizedUIString>();
                if (loc != null) UnityEngine.Object.Destroy(loc);
                tmp.text = text;
                return tmp;
            }
            return null;
        }
    }
}
