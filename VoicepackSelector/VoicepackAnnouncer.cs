// VoicepackAnnouncer - announcer pack picker in Settings > Audio, and applying it in matches.
//
// Verified in the game decompile (0.6.2.6):
//  - SkirmishGameManager has [SerializeField] AnnouncerVoiceSet _announcer. It is only read locally (time warnings in
//    StateRunning, objective lines) and played with VoiceCallbackManager.PlayAnnouncerLine, so changing it is client-only.
//  - ModalSettings: Init() runs on Start and on every OnOpen (body guarded by _initialized); rows are built from
//    _dropdownTemplate the same way BuildGameSettings does (Instantiate, SetParent(list, false), label = first
//    TextMeshProUGUI, TooltipTrigger.Text). The private _changed setter enables the Apply button.
//    ApplyChanges() sets _changed = false only when it really applied (it returns early on control conflicts).
//    Cancel() closes without applying.
//  - PlayerPreferencesWrapper.SaveString / RetrieveString.

using System.Collections.Generic;
using Game;
using Sound;
using TMPro;
using UI;
using UnityEngine;
using UnityEngine.UI;
using Utility;
using Utility.Localization;

namespace AndrakeVoicepack
{
    internal static class VoicepackAnnouncer
    {
        private const string PrefKey = "andrake.voicepackselector.announcer";
        private const string RowName = "Andrake Announcer Row";

        private static SkirmishGameManager _manager;
        private static AnnouncerVoiceSet _vanillaAnnouncer;
        private static readonly List<string> _optionIds = new List<string>();  // index 0 = null (game default)

        public static string ChosenId
        {
            get
            {
                string id = PlayerPreferencesWrapper.RetrieveString(PrefKey, "");
                return string.IsNullOrEmpty(id) ? null : id;
            }
            set => PlayerPreferencesWrapper.SaveString(PrefKey, value ?? "");
        }

        // ---- match ----

        public static void OnManagerAwake(SkirmishGameManager manager)
        {
            _manager = manager;
            _vanillaAnnouncer = VoicepackAccess.Announcer(manager);
            ApplyToMatch();
        }

        public static void ApplyToMatch()
        {
            if (_manager == null) return;    // Unity null: no match scene loaded
            AnnouncerEntry chosen = VoicepackRegistry.FindAnnouncer(ChosenId);
            VoicepackAccess.Announcer(_manager) = chosen != null ? chosen.Asset : _vanillaAnnouncer;
            if (chosen != null) Debug.Log($"{VoicepackSelectorEntry.LogTag} Announcer set to '{chosen.Id}'.");
        }

        // ---- settings window ----

        public static void OnSettingsInit(ModalSettings settings)
        {
            TMP_Dropdown dropdown = FindOrCreateDropdown(settings);
            if (dropdown == null) return;

            var labels = new List<string>();
            _optionIds.Clear();
            _optionIds.Add(null);
            labels.Add("$ANDRAKE_VPS_ANNOUNCER_DEFAULT|Default|".Localize());
            foreach (AnnouncerEntry a in VoicepackRegistry.Announcers)
            {
                _optionIds.Add(a.Id);
                labels.Add(a.Display);
            }

            dropdown.ClearOptions();
            dropdown.AddOptions(labels);
            SelectSaved(dropdown);
        }

        public static void OnSettingsApplied(ModalSettings settings)
        {
            if (VoicepackAccess.SettingsChangedField(settings)) return;   // vanilla did not apply (control conflict)
            TMP_Dropdown dropdown = FindDropdown(settings);
            if (dropdown == null) return;

            int value = dropdown.value;
            string id = value >= 0 && value < _optionIds.Count ? _optionIds[value] : null;
            if (id == ChosenId) return;
            ChosenId = id;
            ApplyToMatch();
        }

        public static void OnSettingsCancel(ModalSettings settings)
        {
            TMP_Dropdown dropdown = FindDropdown(settings);
            if (dropdown != null) SelectSaved(dropdown);
        }

        private static void SelectSaved(TMP_Dropdown dropdown)
        {
            int index = _optionIds.IndexOf(ChosenId);
            dropdown.SetValueWithoutNotify(index < 0 ? 0 : index);   // saved pack not loaded now: show Default
            dropdown.RefreshShownValue();
        }

        private static TMP_Dropdown FindDropdown(ModalSettings settings)
        {
            Transform row = VoicepackAccess.FindDeep(settings.transform, RowName);
            return row != null ? row.GetComponentInChildren<TMP_Dropdown>(true) : null;
        }

        private static TMP_Dropdown FindOrCreateDropdown(ModalSettings settings)
        {
            TMP_Dropdown existing = FindDropdown(settings);
            if (existing != null) return existing;

            GameObject template = VoicepackAccess.DropdownTemplate(settings);
            Slider master = VoicepackAccess.AudioMaster(settings);
            Slider dialog = VoicepackAccess.AudioDialog(settings);
            if (template == null || master == null) return null;

            // The audio list = the container that holds both the Master and the Dialog slider rows.
            Transform masterRow = VoicepackAccess.RowOf(master.transform, dialog != null ? dialog.transform : null);
            Transform list = masterRow != null ? masterRow.parent : null;
            if (list == null) return null;

            GameObject row = Object.Instantiate(template);
            row.name = RowName;
            row.transform.SetParent(list, false);
            row.transform.localPosition = Vector3.zero;
            row.transform.localScale = new Vector3(1f, 1f, 1f);

            TMP_Dropdown dropdown = row.GetComponentInChildren<TMP_Dropdown>(true);
            if (dropdown == null)
            {
                Object.Destroy(row);
                return null;
            }
            dropdown.onValueChanged.AddListener(value =>
            {
                VoicepackAccess.MarkSettingsChanged(settings);
                try
                {
                    if (value > 0 && value < _optionIds.Count)
                        VoicepackPreview.PlayAnnouncer(VoicepackRegistry.FindAnnouncer(_optionIds[value]));
                }
                catch (System.Exception e) { Debug.LogWarning($"{VoicepackSelectorEntry.LogTag} Preview failed: {e.Message}"); }
            });
            VoicepackAccess.SetRowLabel(row, dropdown.transform, "$ANDRAKE_VPS_ANNOUNCER|Announcer Voice|".Localize());

            TooltipTrigger tooltip = row.GetComponentInChildren<TooltipTrigger>(true);
            if (tooltip != null)
            {
                tooltip.Text = "$ANDRAKE_VPS_ANNOUNCER_TIP|Announcer voice for matches. Packs come from enabled mods. Only you hear it.|".Localize();
                tooltip.enabled = true;
            }
            return dropdown;
        }
    }
}
