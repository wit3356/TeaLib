using Game.EWar;
using Game.Sensors;
using Game.UI;
using Game.Units;
using Munitions;
using UnityEngine;

namespace LegacyJammers
{
    /// <summary>
    /// The game's GuidedDecoy (same flight path, seduction reporting and stats),
    /// plus EWar host support so a LegacyJammerModule can attach a jamming effect to it.
    /// </summary>
    public class EWarGuidedDecoy : GuidedDecoy, IEWarHost, IEWarLaunchState
    {
        [Header("UI")]
        [Tooltip("Display only: replaces the mimic list in the short weapon summary, e.g. HOJ shows \"DECOY (HOJ)\". " +
                 "Rich text works, e.g. <color=#E8C840>HOJ</color>. Empty = the game's normal text from Decoy Info Mimics. " +
                 "Gameplay, point defence and the Scryer Mk II are not affected.")]
        [SerializeField] private string _summaryLabel = "";

        public override string GetWeaponSummary()
        {
            return string.IsNullOrEmpty(_summaryLabel) ? base.GetWeaponSummary() : "$MISSILESTAT_DECOY (" + _summaryLabel + ")";
        }

        Vector3 IEWarHost.Position => transform.position;

        ISensorTrackable IEWarHost.Trackable => _trackable;

        IBoardPieceGroup IEWarHost.LOBGroup => null;

        public bool IsLaunched { get; private set; }

        public ShipController LaunchedFromShip { get; private set; }

        protected override void OnUnpooled()
        {
            base.OnUnpooled(); // GuidedDecoy resets the seduction count
            IsLaunched = false;
            LaunchedFromShip = null;
        }

        protected override void LaunchInternal(ILaunchingPlatform platform, bool forceHotLaunch, bool immediateSearching)
        {
            base.LaunchInternal(platform, forceHotLaunch, immediateSearching);
            LaunchedFromShip = ShipFromPlatform(platform);
            IsLaunched = true;

            // Lure markers (ScryerDecoy) count as active for the Scryer Mk II, whoever fired this decoy.
            if (_lureMarkers == null)
                _lureMarkers = GetComponentsInChildren<ScryerDecoy>(true);
            if (isServer)
                DecoyRegistry.RegisterLureMarkers(LaunchedFromShip, _lureMarkers);
        }

        private ScryerDecoy[] _lureMarkers;

        // The ship itself is an ILaunchingPlatform; a launcher part would report the ship as its imbuing source.
        internal static ShipController ShipFromPlatform(ILaunchingPlatform platform)
        {
            if (platform == null)
                return null;
            return platform as ShipController ?? platform.ImbuingSource as ShipController;
        }

        private void MirrorProcessed()
        {
        }
    }
}
