using System.Collections.Generic;
using Game.EWar;
using Game.Sensors;
using Ships;
using Ships.Controls;
using UnityEngine;
using Utility;

/*
 * =====================================================================
 *  FixedEWarComponent - PREFAB SETUP (all values typed by hand)
 * =====================================================================
 *
 *  HOW IT WORKS
 *  - IWeapon.FixedAiming = true (explicit interface re-implementation)
 *    -> WeaponGroup (IFacingDriver) turns the SHIP to face the target,
 *       same as spinal guns / FixedActiveSensorComponent.
 *  - Show In EWar Tab = true -> WepType EWar -> EW tab. false -> WepType Fixed
 *    -> WEP tab. Ship turns in both cases.
 *  - One-time log warning if Aim From forward != component up (misaligned).
 *  - Jammer only emits while the ship's nose is within "On Target Angle"
 *    of the aim point (base AimCheck -> ContinuousWeapon OnTarget/OffTarget).
 *  - Cone effect follows the muzzle (FollowingInstanceMuzzle), isOmni = false.
 *
 *  START FROM: a copy of a vanilla TURRETED jammer prefab, then replace
 *  TurretedEWarComponent with FixedEWarComponent (or add fresh and copy
 *  values across). Remove turret traverse/elevation parts - no turret here.
 *
 *  WEAPON COMPONENT section
 *  - Muzzles ............... FollowingInstanceMuzzle + same jammer effect
 *                            prefab as the vanilla turreted jammer.
 *  - EW Type ............... same as vanilla turreted jammer (this is what
 *                            should put it in the EWAR menu, not weapon groups).
 *  - Role .................. Offensive ONLY. PD controller uses IEWarWeapon
 *                            weapons directly and never turns the ship, so a
 *                            defensive fixed jammer would just sit idle.
 *  - Allow Grouping ........ FALSE recommended (vanilla spinal radar default).
 *                            Never group with turreted weapons: vanilla
 *                            WeaponGroup facing code casts all members to
 *                            IFixedWeapon. Script fail-safe: mixed group ->
 *                            no ship turning + one log warning (no exceptions).
 *  - Grouping Name ......... unique (e.g. "Spinal Jammer") if grouping is on.
 *  - On Target Angle ....... 1-5 deg (strict) up to Cone Fov (starts jamming
 *                            earlier while ship is still turning).
 *  - Aim Check Range Mult .. 1 (or vanilla value).
 *  - Check Friendly Fire /
 *    Check Obstacles In Way  copy vanilla turreted jammer values.
 *  - Lead Targets .......... off.
 *
 *  CONTINUOUS WEAPON section
 *  - Burst Duration / Cooldown / Battleshort -> copy vanilla jammer values.
 *
 *  FIXED EWAR section
 *  - Aim From .............. Transform whose FORWARD (blue Z) points along
 *                            the spinal axis. Easiest: the muzzle transform,
 *                            so cone direction == aim line. Empty = this
 *                            component's own transform.
 *  - Sig Type .............. Radar / Comms / etc. (jammed signature).
 *  - Cone Fov .............. HALF-angle in deg (stats show 2x = beamwidth),
 *                            same meaning as on TurretedEWarComponent.
 *  - Max Range ............. game units (1 unit = 10 m).
 *  - Effect Area Ratio,
 *    Radiated Power, Gain,
 *    Edge Falloff, Show LOB  copy from vanilla jammer, then tune.
 *  - Needs Tight PID ....... false (wide cone). true = spinal-gun precision.
 *  - Show In EWar Tab ...... true (EW tab). Untick to fall back to WEP tab
 *                            without a DLL rebuild (bundle rebuild only).
 *  - Detail Type ........... e.g. "Radar Jamming Spinal" (UI subtitle).
 *
 *  ORIENTATION (important)
 *  - Component transform UP axis (green Y) relative to the hull decides
 *    which ship side it "faces" (same rule as FixedActiveSensorComponent).
 *    For a nose-mounted spinal: component up = hull forward.
 *  - Aim From forward and muzzle forward must point the same way.
 *
 *  REBUILD
 *  - Script change -> DLL rebuild. Prefab change -> bundle rebuild.
 *  - Changing namespace/class name breaks prefab refs ("Missing Script")
 *    -> remove and re-add the component.
 *
 *  TROUBLESHOOTING
 *  - Shows in weapon groups instead of EWAR menu -> check EW Type; if set
 *    correctly, need Find Usages of IWeaponGroup.EWType to see the filter.
 *  - Ship does not turn -> check Role (not defensive), and that order was
 *    given (track or position). WeaponGroup.NeedsFacing needs FixedAiming.
 *  - Ship turns but never jams -> On Target Angle too small, Aim From
 *    pointing wrong way, out of Max Range, or friendly-fire/obstacle check.
 *  - Compile error on ITuneableEWar -> remove it from the class line and
 *    send the interface.
 * =====================================================================
 */
namespace CustomEwarComponent
{
    /// <summary>
    /// Spinal / fixed cone jammer. Behaves like TurretedEWarComponent for jamming,
    /// but has no turret: WepType = Fixed, so WeaponGroup (IFacingDriver) turns the
    /// ship to face the target, exactly like spinal guns / FixedActiveSensorComponent.
    /// Opt-in: only affects hulls/parts that use this component. No Harmony.
    /// </summary>
    public class FixedEWarComponent :
        ContinuousWeaponComponent,
        IEWarWeapon,
        IWeapon,
        IHullComponent,
        ITuneableEWar,
        IFixedWeapon
    {
        [Header("Fixed EWar")]
        [Tooltip("Emitter direction. Forward (blue axis) must point along the spinal axis. Can be the muzzle transform. If empty, this component's transform is used.")]
        [SerializeField]
        protected Transform _aimFrom;

        [SerializeField]
        protected SignatureType _sigType = SignatureType.Radar;

        [Tooltip("Cone HALF-angle in degrees (stats show beamwidth = 2x this), same as TurretedEWarComponent.")]
        [SerializeField]
        protected float _coneFov = 15f;

        [SerializeField]
        protected float _maxRange = 500f;

        [SerializeField]
        protected float _effectAreaRatio = 0.4f;

        [SerializeField]
        protected float _radiatedPower = 2f;

        [SerializeField]
        protected float _gain = 1f;

        [SerializeField]
        protected float _edgeFalloff = 0.0f;

        [SerializeField]
        private bool _showLOB = true;

        [Tooltip("Tight facing PID (spinal guns). Jammer cone is wide, so normally false.")]
        [SerializeField]
        private bool _needsTightPID = false;

        [Tooltip("true = WepType EWar -> listed in the EW tab (like omni jammers / spinal radar). false = WepType Fixed -> listed in WEP tab. Ship turns either way.")]
        [SerializeField]
        private bool _showInEWarTab = true;

        private Direction _facingDirection = Direction.Forward;

        private static bool _loggedMisalignment;

        private Transform AimTransform => _aimFrom != null ? _aimFrom : transform;

        // UI tab selection. WeaponComponent.FixedAiming (WepType == Fixed) is NOT used for
        // facing anymore - see explicit IWeapon.FixedAiming below.
        public override WeaponType WepType => _showInEWarTab ? WeaponType.EWar : WeaponType.Fixed;

        // Interface re-implementation: WeaponGroup.IFacingDriver.NeedsFacing reads
        // IWeapon.FixedAiming, so the ship turns even though WepType is EWar.
        // Fail-safe: vanilla WeaponGroup.GetFacingForTargetInternal casts EVERY member to
        // IFixedWeapon. In a mixed group (e.g. with a turreted jammer) that throws
        // InvalidCastException every frame. So in a mixed group we report false -> group
        // does not drive facing -> no exception (ship just doesn't auto-turn).
        bool IWeapon.FixedAiming => !GroupHasNonFixedMembers();

        private static bool _loggedMixedGroup;

        private bool GroupHasNonFixedMembers()
        {
            WeaponGroup group = Group;
            if (group == null)
                return false;

            IReadOnlyList<IWeapon> members = group.Members;
            for (int i = 0; i < members.Count; i++)
            {
                if (!(members[i] is IFixedWeapon))
                {
                    if (!_loggedMixedGroup)
                    {
                        _loggedMixedGroup = true;
                        Debug.LogWarning($"[FixedEWarComponent] '{ComponentName}' is grouped with non-fixed weapon '{members[i].WepName}'. Group '{group.GroupName}' will not turn the ship. Keep fixed jammers in their own group.");
                    }
                    return true;
                }
            }
            return false;
        }

        public override float? MaxEffectiveRange => _maxRange;

        protected override Vector3 _aimPosition => AimTransform.position;

        protected override Vector3 _aimLook => AimTransform.forward;

        // ---- IFixedWeapon (IsFunctional comes from base) ----
        Direction IFixedWeapon.FacingDirection => _facingDirection;

        bool IFixedWeapon.NeedsTightPID => _needsTightPID;

        public override UnmaskVector UnmaskAxis
        {
            get
            {
                switch (_facingDirection)
                {
                    case Direction.Leftward:
                    case Direction.Rightward:
                        return UnmaskVector.Right;
                    case Direction.Upward:
                    case Direction.Downward:
                        return UnmaskVector.Up;
                    default:
                        return UnmaskVector.None;
                }
            }
        }

        public override UnmaskSide UnmaskSide
        {
            get
            {
                switch (_facingDirection)
                {
                    case Direction.Leftward:
                        return UnmaskSide.Negative;
                    case Direction.Rightward:
                        return UnmaskSide.Positive;
                    case Direction.Upward:
                        return UnmaskSide.Positive;
                    case Direction.Downward:
                        return UnmaskSide.Negative;
                    default:
                        return UnmaskSide.Either;
                }
            }
        }

        protected override void Awake()
        {
            base.Awake();
            foreach (Muzzle muzzle in _muzzles)
            {
                if (muzzle is FollowingInstanceMuzzle following)
                    following.OnInstanceSpawned += HandleInstanceSpawned;
            }
        }

        protected override void SocketSet()
        {
            base.SocketSet();
            // Same as FixedActiveSensorComponent: facing from component's up axis relative to hull.
            Vector3 local = Socket.RootTransform.InverseTransformDirection(transform.up);
            _facingDirection = local.normalized.RemoveTransients().ClosestSide();

            // Setup check: aim/cone axis must match the facing axis, otherwise the ship
            // turns forever and never gets "on target".
            if (!_loggedMisalignment && Vector3.Angle(AimTransform.forward, transform.up) > 5f)
            {
                _loggedMisalignment = true;
                Debug.LogWarning($"[FixedEWarComponent] '{ComponentName}': Aim From forward (blue Z) is {Vector3.Angle(AimTransform.forward, transform.up):0}° off the component up axis (green Y). Ship will turn but may never be on target. Rotate the Aim From / muzzle transform.");
            }
        }

        // No turret: the ship does the turning (WeaponGroup as IFacingDriver).
        protected override void BearToTarget(Vector3 aimPoint)
        {
        }

        // AimCheck is NOT overridden: base uses _onTargetAngle, range, friendly-fire
        // and obstacle checks from the inspector (same as the vanilla turreted jammer).

        public override void GetFormattedStats(List<(string, string)> rows, bool full, int groupSize = 1)
        {
            base.GetFormattedStats(rows, full, groupSize);
            rows.Add(("$SHIPSTAT_SIGNATURETYPE", _sigType.GetAbbrevWithColor()));
            rows.Add(("$SHIPSTAT_BEAMWIDTH", $"{_coneFov * 2f} $UNIT_DEGREES"));
            rows.Add(("$SHIPSTAT_RADIATEDPOWER", $"{_radiatedPower} $UNIT_KILOWATTS"));
            rows.Add(("$SHIPSTAT_GAIN", $"{_gain} $UNIT_DECIBELS"));
        }

        private void HandleInstanceSpawned(NetworkPoolable instance)
        {
            if (!(instance is ISettableEWarParameters settable))
                return;
            // isOmni = false -> cone, follows muzzle orientation.
            settable.SetParams(_sigType, false, _coneFov, _maxRange, _effectAreaRatio, _radiatedPower, _gain, _edgeFalloff, _showLOB);
        }

        public bool CanJamAny(int sigMask)
        {
            return (1 << (int)(_sigType & SignatureType.NoSignature) & sigMask) != 0;
        }

        public bool WillDrawARAD(int sigMask)
        {
            SignatureType passive = _sigType.ToPassiveEquivalent();
            return passive != SignatureType.NoSignature
                && (1 << (int)(passive & SignatureType.NoSignature) & sigMask) != 0;
        }
    }
}
