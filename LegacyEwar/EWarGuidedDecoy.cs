using Game.EWar;
using Game.Sensors;
using Game.UI;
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
        Vector3 IEWarHost.Position => transform.position;

        ISensorTrackable IEWarHost.Trackable => _trackable;

        IBoardPieceGroup IEWarHost.LOBGroup => null;

        public bool IsLaunched { get; private set; }

        protected override void OnUnpooled()
        {
            base.OnUnpooled(); // GuidedDecoy resets the seduction count
            IsLaunched = false;
        }

        protected override void LaunchInternal(ILaunchingPlatform platform, bool forceHotLaunch, bool immediateSearching)
        {
            base.LaunchInternal(platform, forceHotLaunch, immediateSearching);
            IsLaunched = true;
        }

        private void MirrorProcessed()
        {
        }
    }
}
