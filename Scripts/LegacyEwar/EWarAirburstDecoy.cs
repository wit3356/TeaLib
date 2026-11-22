using Game;
using Game.EWar;
using Game.Sensors;
using Game.UI;
using Munitions;
using UnityEngine;

namespace LegacyJammers
{
    /// <summary>
    /// Airburst decoy rocket that can host an EWar effect (via LegacyJammerModule).
    /// Note: the rocket is the EWar host, so jamming stops when the rocket bursts/dies;
    /// the DecoyCloud spawned on burst does not jam.
    /// </summary>
    public class EWarAirburstDecoy : AirburstDecoy, IEWarHost, IEWarLaunchState
    {
        Vector3 IEWarHost.Position => transform.position;

        ISensorTrackable IEWarHost.Trackable => _trackable;

        IBoardPieceGroup IEWarHost.LOBGroup => null;

        public bool IsLaunched { get; private set; }

        public override bool SupportsPositionTargeting => true;

        public override bool SupportsTrackTargeting => true;

        public override bool PositionTargetingNoInput => true;

        protected override void OnUnpooled()
        {
            base.OnUnpooled();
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
