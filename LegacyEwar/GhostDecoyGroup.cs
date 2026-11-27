using System;
using System.Collections.Generic;
using Game;
using Game.EWar;
using Game.Orders;
using Game.Orders.Tasks;
using Game.Sensors;
using Game.Units;
using Munitions;
using Ships;
using Ships.Controls;
using UnityEngine;
using Utility;

namespace LegacyJammers
{
    /// <summary>
    /// A decoy "launcher" that only exists in point defence's list, so the ship's DECOY menu (MAN / LEAST / BEST /
    /// AUTO) stays available when the Scryer Mk II has taken every real decoy launcher.
    /// It reports 1 ammo (that's all the menu checks). CheckCanFire is always TRUE and every fire call does nothing,
    /// so a player Shift+Z order (FireDecoyTask) or a point defence launch on the ghost finishes instantly with no
    /// decoy launched, instead of waiting forever and then firing the real launchers when they are given back on MAN.
    /// It reports 1 working member (value 0), so point defence's "functioning weapons" share isn't lowered by it.
    /// It is not part of the ship's weapon list, so it never shows in the UI, the fleet editor or save files. Used by ScryerMk2Controller (Ghost Decoy Menu option).
    /// </summary>
    public class GhostDecoyGroup : IWeaponGroup
    {
        private readonly Ship _ship;
        private readonly IMunition _ammo;

        public GhostDecoyGroup(Ship ship, IMunition ammo)
        {
            _ship = ship;
            _ammo = ammo;
        }

        public IMunition Ammo => _ammo;

        // IOrderAssignable / ICycled
        public OrderTask ActiveOrder { get; set; }
        public bool Finished => true;
        public float CyclePercent => 1f;

        // Identity
        public Ship OnShip => _ship;
        public string GroupKey => "ScryerMk2.GhostDecoy";
        public string GroupName => "Scryer Mk II";
        public string UIGroupName => "Scryer Mk II";
        public Sprite Icon => null;
        public string WeaponName => "Scryer Mk II decoy control";

        // No real members, but reports 1 working member so point defence's "functioning weapons" share stays 100%.
        public int MemberCount => 0;
        public int FunctioningMemberCount => 1;   // counts as working, so point defence health isn't lowered
        public int WorkingMemberCount => 0;
        public int MemberValue => 0;
        public int FunctioningMemberValue => 0;
        public int IndividualMemberValue => 0;

        public WeaponType WepType => WeaponType.Decoy;
        public WeaponRole WepRole => default(WeaponRole);
        public EWarWeaponType EWType => default(EWarWeaponType);
        public UtilityWeaponType UtilityType => default(UtilityWeaponType);

        public bool UseGenericAckCallback => false;
        public bool Offensive => false;
        public bool OffensiveOnly => false;
        public bool Defensive => true;
        public bool DefensiveOnly => true;
        public bool CurrentlyFiring => false;
        public WeightClass OptimalTargetWeight => default(WeightClass);
        public Vector3? UnmaskAxis => null;
        public bool ShowInWeaponList => false;
        public bool NeedsExternalAmmoFeed => false;
        public bool SupportsAmmoSelection => false;
        public float FlightSpeed => 0f;
        public bool SupportsPositionTargeting => false;
        public bool PositionTargetingNoInput => false;
        public bool SupportsTrackTargeting => false;
        public bool SupportsVisualTargeting => false;
        public bool SupportsWaypoints => false;
        public bool SupportsMixedSalvos => false;
        public bool RequiresCommunicator => false;
        public bool PositionTargetingIsDirectional => false;
        public bool FireLastPositionOnLostTrack => false;
        public bool SupportsImmediateAmmoSwitch => false;
        public bool AllowShotQueueing => false;
        public bool ShotIsSalvo => false;
        public int NaturalSalvoSize => 0;
        public bool RequireMissileProgramming => false;
        public float MissileProgrammingTime => 0f;
        public bool CounterJamming => false;
        public bool CounterJammingOnly => false;
        public bool HasCycleTimer => false;
        public bool InUseByPDController => true;
        public TargetingMode CurrentTargetingMode => TargetingMode.None;

        public string GetDetailText(bool includeCount) => WeaponName;

        // Always "ready"; every fire call below is a no-op, so nothing is ever launched.
        public bool CheckCanFire(bool playerOrder) => true;   // "ready" so queued launches resolve at once (fire calls are no-ops)

        // "Has ammo": what keeps the DECOY menu available.
        public int AmmoQuantityRemaining() => 1;
        public int AmmoQuantityRemaining(IMunition ammoType) => ammoType == _ammo ? 1 : 0;

        public ConeDescriptor? GetAimingConeAssist() => null;
        public IMunition SelectedAmmoType => _ammo;
        public bool MixedAmmo => false;
        public List<IMagazine> GetAvailableAmmoSources() => new List<IMagazine>();
        public bool IsAmmoCompatible(IMunition ammo) => false;
        public bool ChangeAmmoType(IMunition ammo) => false;
        public bool SetProspectiveAmmoChange(IMunition ammo) => false;
        public void ReloadAll() { }
        public string[] GetKeyList() => new string[0];
        public bool IsCompatible(IWeapon weapon) => false;
        public bool AddMember(IWeapon weapon) => false;
        public bool RemoveMember(IWeapon weapon) => false;
        public IWeapon GetHighestPriorityRestoreCandidate() => null;
        public float? GetMinimumRange() => null;
        public float? GetMaxEffectiveRange() => null;
        public List<IWeaponGroup> GetSubGroups() => new List<IWeaponGroup>();
        public void MarkSingleShotWeaponsActive() { }
        public void ClearSingleShotWeaponsActive() { }
        public void SetNextMissileLaunchCallback(Action<IMissile> onLaunch) { }
        public bool FirePosition(Vector3 position, int salvoId, bool playerOrder = true) => false;
        public bool FirePath(List<Vector3> path, int salvoId, bool playerOrder = true) => false;
        public bool FireTrack(ITrack track, int salvoId, Vector3? doglegPoint = null, bool playerOrder = true) => false;
        public void CeaseFire(bool targetLost) { }

        public void CheckFangless(out bool anyWorking, out bool allDestroyed, out bool anyAmmo, bool accessibleAmmoOnly)
        {
            anyWorking = false;
            allDestroyed = false;
            anyAmmo = true;
        }

        public ITrack CurrentlyTargetedTrack() => null;
        public Vector3? CurrentAimPoint() => null;
        public string GetWeaponListTooltip() => WeaponName;
    }
}
