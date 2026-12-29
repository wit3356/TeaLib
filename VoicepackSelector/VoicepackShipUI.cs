// VoicepackShipUI - "Voicepack" dropdown in the fleet editor's Ship Identity window.
//
// Verified in the game decompile (0.6.2.6):
//  - FleetCompositionSubmodeController.EditShipIdentity() opens ModalShipIdentity and calls Set(...) for
//    ActiveShip.Ship (EditorSubmodeController.ActiveShip -> EditorShipController.Ship).
//  - ModalShipIdentity.Confirm() closes the window and calls the confirm callback (EditorShipController.SetIdentity);
//    Cancel() closes it without changes.
//  - Fleet.AddShip subscribes HandleShipChanged (sets _modified) to OnShipIdentityChanged; we also set Fleet._modified
//    ourselves when only the voice changed, so the editor asks to save.
// The row is a clone of the hull symbol row (_hullSymbolSelect's row), made once per window and then reused.

using System.Collections.Generic;
using FleetEditor;
using Ships;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Utility.Localization;

namespace AndrakeVoicepack
{
    internal static class VoicepackShipUI
    {
        private const string RowName = "Andrake Voicepack Row";

        private static Ship _armedShip;     // set by the EditShipIdentity prefix, taken by the next Set
        private static Ship _editingShip;   // ship whose identity window is open
        private static readonly List<string> _optionIds = new List<string>();   // index 0 = null (random)

        public static void Arm(FleetCompositionSubmodeController controller)
        {
            EditorShipController active = controller != null ? controller.ActiveShip : null;
            _armedShip = active != null ? active.Ship : null;
        }

        public static void OnSet(ModalShipIdentity modal)
        {
            _editingShip = _armedShip;      // null when the window was opened by anything but the fleet editor
            _armedShip = null;

            GameObject row = FindOrCreateRow(modal);
            if (row == null) return;
            row.SetActive(_editingShip != null);
            if (_editingShip == null) return;

            TMP_Dropdown dropdown = row.GetComponentInChildren<TMP_Dropdown>(true);
            if (dropdown == null) return;

            var labels = new List<string>();
            _optionIds.Clear();
            _optionIds.Add(null);
            labels.Add("$ANDRAKE_VPS_RANDOM|Random|".Localize());
            foreach (VoicepackEntry pack in VoicepackRegistry.AllVoicepacks())
            {
                _optionIds.Add(pack.Id);
                labels.Add(pack.Display);
            }

            string current = VoicepackFleetData.Get(_editingShip);
            int index = 0;
            if (current != null)
            {
                VoicepackEntry found = VoicepackRegistry.Find(current);
                index = found != null ? _optionIds.IndexOf(found.Id) : -1;
                if (index < 0)
                {
                    // Pick saved in the fleet but that pack is not loaded: keep it selectable so it isn't lost on save.
                    _optionIds.Add(current);
                    labels.Add(current + " " + "$ANDRAKE_VPS_MISSING|(not loaded)|".Localize());
                    index = _optionIds.Count - 1;
                }
            }

            dropdown.ClearOptions();
            dropdown.AddOptions(labels);
            dropdown.SetValueWithoutNotify(index);
            dropdown.RefreshShownValue();
        }

        public static void OnConfirm(ModalShipIdentity modal)
        {
            Ship ship = _editingShip;
            _editingShip = null;
            if (ship == null) return;

            Transform row = VoicepackAccess.FindDeep(modal.transform, RowName);
            if (row == null || !row.gameObject.activeSelf) return;
            TMP_Dropdown dropdown = row.GetComponentInChildren<TMP_Dropdown>(true);
            if (dropdown == null) return;

            int value = dropdown.value;
            string id = value >= 0 && value < _optionIds.Count ? _optionIds[value] : null;
            if (VoicepackFleetData.Get(ship) == id) return;

            if (VoicepackFleetData.Set(ship, id))
                VoicepackAccess.FleetModified(ship.Fleet) = true;
        }

        // Plays one line of the picked pack (only on user changes: Set uses SetValueWithoutNotify).
        private static void PreviewSelected(int value)
        {
            try
            {
                if (value <= 0 || value >= _optionIds.Count) return;
                VoicepackPreview.PlayVoice(VoicepackRegistry.Find(_optionIds[value]));
            }
            catch (System.Exception e) { Debug.LogWarning($"{VoicepackSelectorEntry.LogTag} Preview failed: {e.Message}"); }
        }

        public static void OnCancel()
        {
            _editingShip = null;
        }

        private static GameObject FindOrCreateRow(ModalShipIdentity modal)
        {
            Transform existing = VoicepackAccess.FindDeep(modal.transform, RowName);
            if (existing != null) return existing.gameObject;

            TMP_Dropdown symbol = VoicepackAccess.HullSymbolSelect(modal);
            TMP_InputField name = VoicepackAccess.NameInput(modal);
            if (symbol == null) return null;

            Transform template = VoicepackAccess.RowOf(symbol.transform, name != null ? name.transform : null);
            if (template == null || template.parent == null) return null;

            GameObject row = Object.Instantiate(template.gameObject, template.parent, false);
            row.name = RowName;
            row.transform.SetSiblingIndex(template.GetSiblingIndex() + 1);

            TMP_Dropdown dropdown = row.GetComponentInChildren<TMP_Dropdown>(true);
            if (dropdown == null)
            {
                Object.Destroy(row);
                return null;
            }
            // New event object: drops the cloned inspector (persistent) listeners of the hull symbol dropdown.
            dropdown.onValueChanged = new TMP_Dropdown.DropdownEvent();
            dropdown.onValueChanged.AddListener(PreviewSelected);
            TextMeshProUGUI label = VoicepackAccess.SetRowLabel(row, dropdown.transform, "$ANDRAKE_VPS_VOICEPACK|Voicepack|".Localize());

            // The hull symbol row also holds the "-" and the hull number box (seen in game 2026-12-19).
            // Keep only the children that hold the label or the dropdown.
            if (row.transform != dropdown.transform)
            {
                for (int i = row.transform.childCount - 1; i >= 0; i--)
                {
                    Transform child = row.transform.GetChild(i);
                    bool keep = dropdown.transform.IsChildOf(child) || (label != null && label.transform.IsChildOf(child));
                    if (!keep)
                    {
                        child.gameObject.SetActive(false);   // hide now; Destroy only happens at frame end
                        Object.Destroy(child.gameObject);
                    }
                }
            }

            // Use the freed space for the dropdown (375 is what the old Voicepack Selector used in this window).
            LayoutElement layout = dropdown.GetComponent<LayoutElement>();
            if (layout != null && layout.preferredWidth < 375f) layout.preferredWidth = 375f;
            return row;
        }
    }
}
