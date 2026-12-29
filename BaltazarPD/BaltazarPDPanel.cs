// BaltazarPDPanel - ten rows in two columns of five (MODE, ZONE, COHR, RNG, GRD | POS, ROT, TURN, FORM, GAP; Wit
// 2026-12-15; label column fits 5 characters, so LAYOUT -> FORM, SPACING -> GAP) on the vanilla craft info bar, shown only when the
// selected flight has at least one BaltazarPDCraft. Client graphics only (guarded by NetworkClient.active).
//
// Built by copying the row of the vanilla _defensiveCountermeasures SequentialButton so it matches the game's look:
//   row = button.transform.parent, rows container = row.parent.
// The copy's vanilla click handler is thrown away by replacing SequentialButton._onValueChanged with a fresh event
// (a cloned UnityEvent keeps its persistent call to the ORIGINAL CraftInfoBar, which would change countermeasures).
//
// Verified (ClaudeCode\Nebulous): CraftInfoBar fields _defensiveCountermeasures, _group, _localPlayer,
// _actionLimiter; MatchAllButtons() / Close(); SequentialButton.SetOptions(IEnumerable<SequenceOption>, int),
// SetOptionWithoutNotify(int), SetEnabled(bool), OnValueChanged (UnityEvent<int>), SequenceOption {Text, TextColor};
// TooltipTrigger.Text / TriggerOnChildren / SetGetTextCallback; IPlayerActionAvailable.PointDefenseTurret;
// SpacecraftGroup.PlayerCanOrder(IPlayer); LocalizationCore.Localize handles "$TOKEN|fallback|".
//
// NOT verifiable from code (prefab layout): that the row container is a grid that fills 5 rows per column.
// The column padding below copies that assumption from One More Jump's panel (used as information only).
// If rows land in odd places, ColumnHeight is the value to check.

using System.Collections.Generic;
using Game;
using Game.UI;
using Mirror;
using SmallCraft;
using TMPro;
using UI;
using UnityEngine;
using UnityEngine.UI;
using Utility;
using Utility.Localization;

namespace BaltazarPD
{
    internal static class BaltazarPDPanel
    {
        private const int ColumnHeight = 5;
        private const float RefreshInterval = 0.5f;

        private enum RowKind { Mode, Zone, Coherence, Range, Guard, Positioning, Rotate, Turn, Layout, Spacing }

        private sealed class Row
        {
            public RowKind Kind;
            public SequentialButton Button;
        }

        private static CraftInfoBar _bar;
        private static float _holdRefreshUntil;   // after a click, give the server time to sync before re-reading
        // What we last asked the server for. Further clicks inside the hold window build on this, not on the synced
        // copy, which may not have the earlier click yet (review 2026-12-17: a quick 2nd click undid the 1st).
        private static BaltazarPDSettings _pendingSettings;
        private static SpacecraftGroup _pendingGroup;
        private static SpacecraftGroup _group;
        private static readonly List<GameObject> _spawned = new List<GameObject>();
        private static readonly List<Row> _rows = new List<Row>();

        // ----------------------------------------------------------------- hooks

        internal static void OnMatchAllButtons(CraftInfoBar bar)
        {
            if (!NetworkClient.active || bar == null) return;
            SpacecraftGroup group = BaltazarPDAccess.BarGroup(bar);
            BaltazarPDCraft marker = FindMarker(group);
            if (marker == null)
            {
                DestroyRows();
                return;
            }
            if (_bar != bar || _group != group || !RowsAlive())
            {
                DestroyRows();
                Build(bar, group, marker);
            }
            Refresh();
        }

        internal static void OnClose(CraftInfoBar bar)
        {
            if (bar == _bar) DestroyRows();
        }

        // ----------------------------------------------------------------- build / destroy

        private static void Build(CraftInfoBar bar, SpacecraftGroup group, BaltazarPDCraft marker)
        {
            SequentialButton template = BaltazarPDAccess.BarCountermeasureButton(bar);
            if (template == null) return;
            Transform templateRow = template.transform.parent;
            Transform container = templateRow != null ? templateRow.parent : null;
            if (templateRow == null || container == null) return;

            _bar = bar;
            _group = group;

            // Start our rows in a fresh column.
            int pad = SpacerCountForNextColumn(container);
            for (int i = 0; i < pad; i++)
                AddSpacer(templateRow.gameObject, container);

            AddRow(templateRow.gameObject, container, RowKind.Mode, "$ANDRAKE_BALTAZARPD_MODE|MODE|",
                "$ANDRAKE_BALTAZARPD_MODE_TIP|<b>Turret Point Defence</b>\nWhat this flight's turrets pick as targets on their own.\nBOTH: missiles and small craft.\nMSL: missiles only.\nCRFT: small craft only.\nOFF: hold fire, turrets stay idle and close guard is off.\nShips are never targeted.|",
                Options(Opt("$ANDRAKE_BALTAZARPD_BOTH|BOTH|", GameColors.ColorName.Green),
                        Opt("$ANDRAKE_BALTAZARPD_MSL|MSL|", GameColors.ColorName.Orange),
                        Opt("$ANDRAKE_BALTAZARPD_CRFT|CRFT|", GameColors.ColorName.Yellow),
                        Opt("$ANDRAKE_BALTAZARPD_OFF|OFF|", GameColors.ColorName.Gray)));

            AddRow(templateRow.gameObject, container, RowKind.Zone, "$ANDRAKE_BALTAZARPD_ZONE|ZONE|",
                "$ANDRAKE_BALTAZARPD_ZONE_TIP|<b>Defence Zone</b>\nGUARD: with a guard order, defend the guarded unit; with any other order, behave like SELF.\nSELF: defend this craft.\nAREA: engage threats around the flight, missiles first.|",
                Options(Opt("$ANDRAKE_BALTAZARPD_GUARD|GUARD|", GameColors.ColorName.LightBlue),
                        Opt("$ANDRAKE_BALTAZARPD_SELF|SELF|", GameColors.ColorName.Green),
                        Opt("$ANDRAKE_BALTAZARPD_AREA|AREA|", GameColors.ColorName.Yellow)));

            AddRow(templateRow.gameObject, container, RowKind.Coherence, "$ANDRAKE_BALTAZARPD_COHR|COHR|",
                "$ANDRAKE_BALTAZARPD_COHR_TIP|<b>Turret Coherence</b>\nSPLIT: one turret per threat, most urgent first. Turrets only double up when there are more turrets than threats.\nFOCUS: every turret fires at the most urgent threat it can reach, so turrets usually stack on one target.\nSHARE: turrets join the flight's attack target (missiles and craft only). Turrets that can't reach it, or when there is no such target, act like SPLIT.|",
                Options(Opt("$ANDRAKE_BALTAZARPD_SPLIT|SPLIT|", GameColors.ColorName.Green),
                        Opt("$ANDRAKE_BALTAZARPD_FOCUS|FOCUS|", GameColors.ColorName.Orange),
                        Opt("$ANDRAKE_BALTAZARPD_SHARE|SHARE|", GameColors.ColorName.LightBlue)));

            AddRow(templateRow.gameObject, container, RowKind.Range, "$ANDRAKE_BALTAZARPD_RNG|RNG|",
                "$ANDRAKE_BALTAZARPD_RNG_TIP|<b>Defence Range</b>\nHow far from the defended point turrets look for targets. MAX: limited only by weapon range.|",
                Options(Opt("$ANDRAKE_BALTAZARPD_RNG800|800 m|", GameColors.ColorName.White),
                        Opt("$ANDRAKE_BALTAZARPD_RNG1200|1200 m|", GameColors.ColorName.White),
                        Opt("$ANDRAKE_BALTAZARPD_RNG1600|1600 m|", GameColors.ColorName.White),
                        Opt("$ANDRAKE_BALTAZARPD_RNGMAX|MAX|", GameColors.ColorName.Orange)));

            AddRow(templateRow.gameObject, container, RowKind.Guard, "$ANDRAKE_BALTAZARPD_GRD|GRD|",
                "$ANDRAKE_BALTAZARPD_GRD_TIP|<b>Close PD Guard</b> (flights guarding a ship)\nThe flight holds this far outside the guarded ship's hull, on the side set by POS, and keeps up with the ship. Skiffs do not chase or counterattack; ROT and TURN set how they face. Other craft chase like normal guard, then fly back to their spot. Your own orders still work. Needs every craft in the flight to support it.\nOFF: normal guard (keeps its distance and chases threats).|",
                Options(Opt("$ANDRAKE_BALTAZARPD_OFF|OFF|", GameColors.ColorName.Gray),
                        Opt("$ANDRAKE_BALTAZARPD_GRD100|100 m|", GameColors.ColorName.White),
                        Opt("$ANDRAKE_BALTAZARPD_GRD250|250 m|", GameColors.ColorName.White),
                        Opt("$ANDRAKE_BALTAZARPD_GRD500|500 m|", GameColors.ColorName.White)));

            AddRow(templateRow.gameObject, container, RowKind.Positioning, "$ANDRAKE_BALTAZARPD_POS|POS|",
                "$ANDRAKE_BALTAZARPD_POS_TIP|<b>Guard Position</b> (with GRD on)\nMAN: the flight takes the nearest spot at the GRD distance to where it was when you gave the guard order, and keeps that spot as the ship turns. Move the flight first to pick the side.\nAUTO: the flight moves to the side of the most urgent threat, and back to its spot when nothing is coming.|",
                Options(Opt("$ANDRAKE_BALTAZARPD_MAN|MAN|", GameColors.ColorName.Green),
                        Opt("$ANDRAKE_BALTAZARPD_AUTO|AUTO|", GameColors.ColorName.Yellow)));

            AddRow(templateRow.gameObject, container, RowKind.Rotate, "$ANDRAKE_BALTAZARPD_ROT|ROT|",
                "$ANDRAKE_BALTAZARPD_ROT_TIP|<b>Guard Facing</b> (skiffs, with GRD on)\nHow the skiffs face when they are not turned toward a threat.\nOUT: the side where most turrets reach faces away from the ship.\nHDG: the skiffs point the same way as the guarded ship.\nMOV: the skiffs point where the guarded ship is moving, and keep its last direction when it stops.|",
                Options(Opt("$ANDRAKE_BALTAZARPD_OUT|OUT|", GameColors.ColorName.Green),
                        Opt("$ANDRAKE_BALTAZARPD_HDG|HDG|", GameColors.ColorName.LightBlue),
                        Opt("$ANDRAKE_BALTAZARPD_MOV|MOV|", GameColors.ColorName.Yellow)));

            AddRow(templateRow.gameObject, container, RowKind.Turn, "$ANDRAKE_BALTAZARPD_TURN|TURN|",
                "$ANDRAKE_BALTAZARPD_TURN_TIP|<b>Turn to Threats</b> (skiffs, with GRD on)\nYES: when a threat comes within turret range, the skiffs turn so more turrets reach it, then go back to their ROT facing.\nNO: the skiffs keep their ROT facing and only the turrets turn.|",
                Options(Opt("$ANDRAKE_BALTAZARPD_NO|NO|", GameColors.ColorName.Gray),
                        Opt("$ANDRAKE_BALTAZARPD_YES|YES|", GameColors.ColorName.Green)));

            AddRow(templateRow.gameObject, container, RowKind.Layout, "$ANDRAKE_BALTAZARPD_LAYOUT|FORM|",
                "$ANDRAKE_BALTAZARPD_LAYOUT_TIP|<b>Wingman Layout</b> (with GRD on)\nRING: wingmen sit on a ring around the ship at the GRD distance, beside the lead.\nSPHERE: wingmen sit on a sphere around the ship at the GRD distance, in circles around the lead.|",
                Options(Opt("$ANDRAKE_BALTAZARPD_RING|RING|", GameColors.ColorName.Green),
                        Opt("$ANDRAKE_BALTAZARPD_SPHERE|SPHERE|", GameColors.ColorName.LightBlue)));

            AddRow(templateRow.gameObject, container, RowKind.Spacing, "$ANDRAKE_BALTAZARPD_SPACING|GAP|",
                "$ANDRAKE_BALTAZARPD_SPACING_TIP|<b>Wingman Spacing</b> (with GRD on)\nGap between neighbouring craft on the ring or sphere.\nEVEN: spread the whole flight evenly around the ring or over the sphere.|",
                Options(Opt("$ANDRAKE_BALTAZARPD_SP50|50 m|", GameColors.ColorName.White),
                        Opt("$ANDRAKE_BALTAZARPD_SP100|100 m|", GameColors.ColorName.White),
                        Opt("$ANDRAKE_BALTAZARPD_SP250|250 m|", GameColors.ColorName.White),
                        Opt("$ANDRAKE_BALTAZARPD_EVEN|EVEN|", GameColors.ColorName.LightBlue)));

            // One refresher keeps the buttons in step with the synced settings (server can refuse or merge flights).
            if (_spawned.Count > 0 && _spawned[_spawned.Count - 1] != null)
                _spawned[_spawned.Count - 1].AddComponent<BaltazarPDPanelRefresher>();

            RectTransform rect = container as RectTransform;
            if (rect != null) LayoutRebuilder.MarkLayoutForRebuild(rect);
        }

        private static void AddRow(GameObject templateRow, Transform container, RowKind kind, string label, string tooltip,
            SequentialButton.SequenceOption[] options)
        {
            GameObject go = Object.Instantiate(templateRow, container, false);
            go.name = "BaltazarPD_" + kind;
            _spawned.Add(go);

            SequentialButton button = go.GetComponentInChildren<SequentialButton>(true);
            if (button == null) return;

            // Drop the cloned vanilla listener (it points at the original bar's countermeasure handler).
            BaltazarPDAccess.ButtonEvent(button) = new SequentialButton.SequentialButtonEvent();

            foreach (TextMeshProUGUI text in go.GetComponentsInChildren<TextMeshProUGUI>(true))
            {
                if (!text.transform.IsChildOf(button.transform))
                {
                    text.text = label.Localize();
                    break;
                }
            }

            string tip = tooltip.Localize();
            foreach (TooltipTrigger trigger in go.GetComponentsInChildren<TooltipTrigger>(true))
            {
                trigger.SetGetTextCallback(null);
                trigger.Text = tip;
                trigger.TriggerOnChildren = true;
            }

            button.SetOptions(options, 0);
            RowKind captured = kind;
            button.OnValueChanged.AddListener(option => OnRowClicked(captured, option));
            _rows.Add(new Row { Kind = kind, Button = button });
        }

        private static void AddSpacer(GameObject templateRow, Transform container)
        {
            GameObject go = Object.Instantiate(templateRow, container, false);
            go.name = "BaltazarPD_Spacer";
            _spawned.Add(go);
            SequentialButton button = go.GetComponentInChildren<SequentialButton>(true);
            if (button != null)
                BaltazarPDAccess.ButtonEvent(button) = new SequentialButton.SequentialButtonEvent();
            foreach (Graphic g in go.GetComponentsInChildren<Graphic>(true))
                g.enabled = false;
            foreach (Selectable s in go.GetComponentsInChildren<Selectable>(true))
                s.interactable = false;
            foreach (TooltipTrigger t in go.GetComponentsInChildren<TooltipTrigger>(true))
                t.enabled = false;
        }

        private static int SpacerCountForNextColumn(Transform container)
        {
            int used = 0;
            foreach (Transform child in container)
            {
                if (!child.gameObject.activeSelf) continue;
                LayoutElement le = child.GetComponent<LayoutElement>();
                if (le != null && le.ignoreLayout) continue;
                used++;
            }
            int rest = used % ColumnHeight;
            return rest == 0 ? 0 : ColumnHeight - rest;
        }

        private static void DestroyRows()
        {
            for (int i = 0; i < _spawned.Count; i++)
            {
                if (_spawned[i] == null) continue;
                // Object.Destroy only takes effect at the end of the frame. Deactivate first so a rebuild in the same
                // frame (selecting another flight) does not count the old rows as used grid slots and pad too much.
                _spawned[i].SetActive(false);
                Object.Destroy(_spawned[i]);
            }
            _spawned.Clear();
            _rows.Clear();
            _bar = null;
            _group = null;
            _pendingGroup = null;
        }

        private static bool RowsAlive()
        {
            if (_rows.Count == 0) return false;
            for (int i = 0; i < _rows.Count; i++)
                if (_rows[i].Button == null) return false;
            return true;
        }

        // ----------------------------------------------------------------- state

        internal static void Refresh()
        {
            if (_bar == null || _group == null) return;
            BaltazarPDCraft marker = FindMarker(_group);
            if (marker == null)
            {
                DestroyRows();
                return;
            }
            // Inside the hold window after a click, show what we asked for (the synced copy may still be old).
            BaltazarPDSettings s = _pendingGroup == _group && Time.unscaledTime < _holdRefreshUntil ? _pendingSettings : marker.Settings;
            bool canEdit = CanLocalEdit(_bar, _group);
            Spacecraft lead = _group.LeadCraft;
            bool skiffLead = lead != null && lead.Movement is SkiffMovement;
            bool allMarked = BaltazarPDGuardStation.AllMembersMarked(_group);
            for (int i = 0; i < _rows.Count; i++)
            {
                Row row = _rows[i];
                if (row.Button == null) continue;
                row.Button.SetEnabled(canEdit && RowUsed(s, row.Kind, skiffLead, allMarked));
                row.Button.SetOptionWithoutNotify(Value(s, row.Kind));
            }
        }

        // Greyed out when the row does nothing right now (Wit, 2026-12-15): the guard rows while GRD is OFF, and the
        // skiff facing rows (ROT, TURN) when the flight lead is not a skiff (other craft fly where they point).
        // Every guard row, GRD included, is greyed for a flight with unmarked craft: close guard does not run there.
        private static bool RowUsed(BaltazarPDSettings s, RowKind kind, bool skiffLead, bool allMarked)
        {
            switch (kind)
            {
                case RowKind.Guard:
                    return allMarked;
                case RowKind.Positioning:
                case RowKind.Layout:
                case RowKind.Spacing:
                    return allMarked && s.Guard != BaltazarPDGuard.Off;
                case RowKind.Rotate:
                case RowKind.Turn:
                    return allMarked && s.Guard != BaltazarPDGuard.Off && skiffLead;
                default:
                    return true;
            }
        }

        private static void OnRowClicked(RowKind kind, int option)
        {
            if (_bar == null || _group == null) return;
            BaltazarPDCraft marker = FindMarker(_group);
            if (marker == null || !CanLocalEdit(_bar, _group)) return;

            bool pending = _pendingGroup == _group && Time.unscaledTime < _holdRefreshUntil;
            BaltazarPDSettings s = pending ? _pendingSettings : marker.Settings;
            switch (kind)
            {
                case RowKind.Mode: s.Mode = (BaltazarPDMode)option; break;
                case RowKind.Zone: s.Zone = (BaltazarPDZone)option; break;
                case RowKind.Coherence: s.Coherence = (BaltazarPDCoherence)option; break;
                case RowKind.Range: s.Range = (BaltazarPDRange)option; break;
                case RowKind.Guard: s.Guard = (BaltazarPDGuard)option; break;
                case RowKind.Positioning: s.Positioning = (BaltazarPDPosition)option; break;
                case RowKind.Rotate: s.Rotate = (BaltazarPDRotate)option; break;
                case RowKind.Turn: s.Turn = (BaltazarPDTurn)option; break;
                case RowKind.Layout: s.Layout = (BaltazarPDLayout)option; break;
                case RowKind.Spacing: s.Spacing = (BaltazarPDSpacing)option; break;
            }
            _holdRefreshUntil = Time.unscaledTime + 1f;
            _pendingSettings = s;
            _pendingGroup = _group;
            BaltazarPDNet.RequestChange(_group, BaltazarPDAccess.BarLocalPlayer(_bar), s);
        }

        private static int Value(BaltazarPDSettings s, RowKind kind)
        {
            switch (kind)
            {
                case RowKind.Mode: return (int)s.Mode;
                case RowKind.Zone: return (int)s.Zone;
                case RowKind.Coherence: return (int)s.Coherence;
                case RowKind.Guard: return (int)s.Guard;
                case RowKind.Positioning: return (int)s.Positioning;
                case RowKind.Rotate: return (int)s.Rotate;
                case RowKind.Turn: return (int)s.Turn;
                case RowKind.Layout: return (int)s.Layout;
                case RowKind.Spacing: return (int)s.Spacing;
                default: return (int)s.Range;
            }
        }

        private static bool CanLocalEdit(CraftInfoBar bar, SpacecraftGroup group)
        {
            HumanSkirmishPlayer player = BaltazarPDAccess.BarLocalPlayer(bar);
            IPlayerActionAvailable limiter = BaltazarPDAccess.BarActionLimiter(bar);
            if (player == null || group == null) return false;
            if (((IPlayer)player).IsSpectator) return false;
            if (limiter != null && !limiter.PointDefenseTurret) return false;
            return group.PlayerCanOrder(player);
        }

        private static BaltazarPDCraft FindMarker(SpacecraftGroup group)
        {
            if (group == null) return null;
            IEnumerable<Spacecraft> members = group.Members;
            if (members == null) return null;
            foreach (Spacecraft craft in members)
            {
                if (BaltazarPDCraft.TryGet(craft, out BaltazarPDCraft marker))
                    return marker;
            }
            return null;
        }

        private static SequentialButton.SequenceOption Opt(string token, GameColors.ColorName color)
        {
            return new SequentialButton.SequenceOption { Text = token.Localize(), TextColor = color };
        }

        private static SequentialButton.SequenceOption[] Options(params SequentialButton.SequenceOption[] options) => options;

        // Lives on our last row; destroyed with the rows.
        private sealed class BaltazarPDPanelRefresher : MonoBehaviour
        {
            private float _timer;

            private void Update()
            {
                _timer -= Time.unscaledDeltaTime;
                if (_timer > 0f) return;
                _timer = RefreshInterval;
                if (Time.unscaledTime < _holdRefreshUntil) return;
                Refresh();
            }
        }
    }
}
