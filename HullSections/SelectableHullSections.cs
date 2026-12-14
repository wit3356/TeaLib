// SelectableHullSections - helper component placed NEXT TO vanilla Ships.RandomModularHull on a hull prefab.
//
// Its presence marks the hull as "player-chosen sections":
//   - new ships get a fixed default layout (first entry of each vanilla list) instead of a random roll,
//   - Duplicate and "new ship from template" keep the source ship's layout,
//   - the fleet editor shows a "Hull Sections" group above Mounting to pick bow / core / stern / tower.
// Hulls without this component (Marauder, every vanilla hull) behave exactly like vanilla.
//
// The pieces themselves stay in RandomModularHull's own lists (_bows, _cores, _sterns, _superstructures).
// This component only adds: which section carries the tower, whether "no tower" is allowed, and optional
// display info (name / description / pictures) per piece for the editor.
//
// IMPORTANT: never change a piece's Key (ModularHullPrimaryStructure / ModularHullSecondaryStructure "_key")
// after ships were saved with it. Vanilla silently replaces an unknown key with a RANDOM piece.

using System;
using Ships;
using UnityEngine;

namespace AndrakeHullSections
{
    public enum HullSectionSlot
    {
        Bow = 0,   // index 0 in RandomModularHull (_bowIndex)
        Core = 1,  // index 1 (_coreIndex)
        Stern = 2, // index 2 (_sternIndex)
    }

    [DisallowMultipleComponent]
    public class SelectableHullSections : MonoBehaviour
    {
        [Serializable]
        public class PieceInfo
        {
            [Tooltip("The section or tower prefab (the same prefab that is in RandomModularHull's list).")]
            public GameObject Piece;

            [Tooltip("Name shown in the editor. Use $ANDRAKE_..|English text| tokens. Empty = prefab name.")]
            public string DisplayName;

            [Tooltip("Description shown in the picker window. Use $ANDRAKE_..|English text| tokens.")]
            [TextArea(2, 6)]
            public string Description;

            [Tooltip("Small icon for the row and list entry (optional).")]
            public Sprite Icon;

            [Tooltip("Large picture for the picker window detail panel (optional).")]
            public Sprite Picture;
        }

        [Header("Tower (superstructure)")]
        [Tooltip("Section whose (single) superstructure snap point carries the tower. Every section prefab must have exactly one snap point.")]
        [SerializeField]
        private HullSectionSlot _towerSection = HullSectionSlot.Core;

        [Tooltip("If on, the player may choose 'no tower' (e.g. when the bridge is baked into a section).")]
        [SerializeField]
        private bool _allowNoTower = false;

        [Header("Row labels (optional, empty = Bow / Core / Stern / Tower)")]
        [Tooltip("e.g. $ANDRAKE_HULLSECTIONS_SPINAL|Spinal| for a hull where only the bow (spinal) changes.")]
        [SerializeField]
        private string _bowLabel = "";
        [SerializeField]
        private string _coreLabel = "";
        [SerializeField]
        private string _sternLabel = "";
        [SerializeField]
        private string _towerLabel = "";

        [Header("Editor display (optional)")]
        [SerializeField]
        private PieceInfo[] _pieceInfo = new PieceInfo[0];

        public HullSectionSlot TowerSection => _towerSection;

        // Returns the custom label for a slot, or null when none is set.
        public string GetSlotLabel(HullSectionSlot slot)
        {
            string s = slot == HullSectionSlot.Bow ? _bowLabel : slot == HullSectionSlot.Core ? _coreLabel : _sternLabel;
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        public string GetTowerLabel() => string.IsNullOrWhiteSpace(_towerLabel) ? null : _towerLabel;

        public bool AllowNoTower => _allowNoTower;

        public PieceInfo FindInfo(string key)
        {
            if (string.IsNullOrEmpty(key) || _pieceInfo == null) return null;
            foreach (PieceInfo info in _pieceInfo)
            {
                if (info == null || info.Piece == null) continue;
                if (HullSectionConfig.GetPieceKey(info.Piece) == key) return info;
            }
            return null;
        }
    }
}
