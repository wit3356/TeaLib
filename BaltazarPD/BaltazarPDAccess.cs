// BaltazarPDAccess - every non-public vanilla member BaltazarPD reads, resolved once at load.
//
// Verified in the decompile (ClaudeCode\Nebulous):
//   SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon
//     protected CraftGunWeapon _weapon;        the CraftComponent this runtime weapon belongs to
//     private ITrack _target;                   current target, set by SetTargetTrack / ClearTargetTrack
//     private Vector3 _muzzleAimOffset;         set once in Awake, added to the PIP in vanilla AimCheck
//   SmallCraft.Components.CraftGunTurretWeapon
//     private TurretController _turretControl;  FaceTarget(Vector3) forwards to it
//   Game.UI.CraftInfoBar
//     private SpacecraftGroup _group; private HumanSkirmishPlayer _localPlayer;
//     private IPlayerActionAvailable _actionLimiter; private SequentialButton _defensiveCountermeasures;
//   UI.SequentialButton
//     private SequentialButton.SequentialButtonEvent _onValueChanged;
//   SmallCraft.CraftWeaponGroup
//     private List<ICraftWeapon> _members;      public bool ManuallyDeAuthed;
//   SmallCraft.BaseCraftMovement
//     protected Spacecraft _craft;              [SerializeField], the craft this movement drives
//     protected void FaceDirection(Vector3 targetDirection, Vector3 up, float turnRate)   (PD facing prefix)
//   Game.Orders.CraftTasks.GuardShipTask
//     private SpacecraftGroup _group;           the flight running the guard order
//     public override void FixedUpdate()        (close PD guard station prefix)
//   SmallCraft.SpacecraftGroup
//     private void CheckStanceActions(); private void HandleMemberAttacked(Spacecraft member)   (close PD: no chase)
//   SmallCraft.Spacecraft
//     private List<CraftBaseSensor> _runtimeSensors;   prefab radars + pod sensors (radar lock)
//     private Vector3? _subsystemTargetLocalPosition;  [SyncVar], set by UpdateSubsystemAimpoint (PD aim fix)
//   SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon
//     protected virtual bool AimCheck()  (no override in Discrete/Burst/Continuous)  (PD aim fix)
//   Ships.AccuracyMuzzle: protected float _accuracy { get; }   half angle in degrees handed to MathHelpers.RandomRayInCone
//   Munitions.LightweightClusterShell: private float _lookaheadSphereRadius;   (line of fire: shell width)
//   Munitions.LightweightProximityShell: private float _triggerRadius;         (line of fire: shell width)
//   SmallCraft.CraftActiveSensor
//     protected bool _canLock; private DeltaSensor<IActiveSignature> _deltaSensor;   (radar lock)
//   SmallCraft.CraftSphereActiveSensor: private bool _restrictLockZone; private float _restrictedLockRange;
//   SmallCraft.CraftConeActiveSensor: private Vector3 _localDirection; private bool _restrictLockZone;
//     private float _restrictedLockRange; private float _restrictedLockAngle;   (lock zone, CanMaintainLock)
//
// If any of these is missing after a game update, Init() fails and the entry point patches nothing.

using System;
using System.Collections.Generic;
using System.Reflection;
using Game;
using Game.Orders.CraftTasks;
using Game.Sensors;
using Game.UI;
using HarmonyLib;
using Munitions;
using Ships;
using SmallCraft;
using SmallCraft.Components;
using SmallCraft.Components.Runtime;
using UI;
using UnityEngine;

namespace BaltazarPD
{
    internal static class BaltazarPDAccess
    {
        internal static AccessTools.FieldRef<RuntimeCraftAmmoWeapon, CraftGunWeapon> WeaponComponent;
        internal static AccessTools.FieldRef<RuntimeCraftAmmoWeapon, ITrack> WeaponTarget;
        internal static AccessTools.FieldRef<RuntimeCraftAmmoWeapon, Vector3> MuzzleAimOffset;
        internal static AccessTools.FieldRef<CraftGunTurretWeapon, TurretController> TurretControl;

        internal static AccessTools.FieldRef<CraftInfoBar, SpacecraftGroup> BarGroup;
        internal static AccessTools.FieldRef<CraftInfoBar, HumanSkirmishPlayer> BarLocalPlayer;
        internal static AccessTools.FieldRef<CraftInfoBar, IPlayerActionAvailable> BarActionLimiter;
        internal static AccessTools.FieldRef<CraftInfoBar, SequentialButton> BarCountermeasureButton;

        internal static AccessTools.FieldRef<SequentialButton, SequentialButton.SequentialButtonEvent> ButtonEvent;

        internal static AccessTools.FieldRef<CraftWeaponGroup, List<ICraftWeapon>> GroupMembers;

        internal static AccessTools.FieldRef<BaseCraftMovement, Spacecraft> MovementCraft;

        internal static AccessTools.FieldRef<GuardShipTask, SpacecraftGroup> GuardTaskGroup;

        internal static AccessTools.FieldRef<Spacecraft, List<CraftBaseSensor>> RuntimeSensors;
        internal static AccessTools.FieldRef<Spacecraft, Vector3?> SubsystemAimPoint;
        internal static AccessTools.FieldRef<CraftActiveSensor, bool> RadarCanLock;
        internal static AccessTools.FieldRef<CraftActiveSensor, DeltaSensor<IActiveSignature>> RadarDelta;
        internal static AccessTools.FieldRef<CraftSphereActiveSensor, bool> SphereRestrictLock;
        internal static AccessTools.FieldRef<CraftSphereActiveSensor, float> SphereLockRange;
        internal static AccessTools.FieldRef<CraftConeActiveSensor, bool> ConeRestrictLock;
        internal static AccessTools.FieldRef<CraftConeActiveSensor, float> ConeLockRange;
        internal static AccessTools.FieldRef<CraftConeActiveSensor, float> ConeLockAngle;
        internal static AccessTools.FieldRef<CraftConeActiveSensor, Vector3> ConeLocalDirection;

        internal static AccessTools.FieldRef<LightweightClusterShell, float> ClusterRadius;
        internal static AccessTools.FieldRef<LightweightProximityShell, float> ProximityRadius;
        internal static Func<AccuracyMuzzle, float> MuzzleSpread;

        internal static bool Init(out string error)
        {
            try
            {
                WeaponComponent = Ref<RuntimeCraftAmmoWeapon, CraftGunWeapon>("_weapon");
                WeaponTarget = Ref<RuntimeCraftAmmoWeapon, ITrack>("_target");
                MuzzleAimOffset = Ref<RuntimeCraftAmmoWeapon, Vector3>("_muzzleAimOffset");
                TurretControl = Ref<CraftGunTurretWeapon, TurretController>("_turretControl");

                BarGroup = Ref<CraftInfoBar, SpacecraftGroup>("_group");
                BarLocalPlayer = Ref<CraftInfoBar, HumanSkirmishPlayer>("_localPlayer");
                BarActionLimiter = Ref<CraftInfoBar, IPlayerActionAvailable>("_actionLimiter");
                BarCountermeasureButton = Ref<CraftInfoBar, SequentialButton>("_defensiveCountermeasures");

                ButtonEvent = Ref<SequentialButton, SequentialButton.SequentialButtonEvent>("_onValueChanged");
                GroupMembers = Ref<CraftWeaponGroup, List<ICraftWeapon>>("_members");
                MovementCraft = Ref<BaseCraftMovement, Spacecraft>("_craft");
                GuardTaskGroup = Ref<GuardShipTask, SpacecraftGroup>("_group");
                RuntimeSensors = Ref<Spacecraft, List<CraftBaseSensor>>("_runtimeSensors");
                SubsystemAimPoint = Ref<Spacecraft, Vector3?>("_subsystemTargetLocalPosition");
                RadarCanLock = Ref<CraftActiveSensor, bool>("_canLock");
                RadarDelta = Ref<CraftActiveSensor, DeltaSensor<IActiveSignature>>("_deltaSensor");
                SphereRestrictLock = Ref<CraftSphereActiveSensor, bool>("_restrictLockZone");
                SphereLockRange = Ref<CraftSphereActiveSensor, float>("_restrictedLockRange");
                ConeRestrictLock = Ref<CraftConeActiveSensor, bool>("_restrictLockZone");
                ConeLockRange = Ref<CraftConeActiveSensor, float>("_restrictedLockRange");
                ConeLockAngle = Ref<CraftConeActiveSensor, float>("_restrictedLockAngle");
                ConeLocalDirection = Ref<CraftConeActiveSensor, Vector3>("_localDirection");

                ClusterRadius = Ref<LightweightClusterShell, float>("_lookaheadSphereRadius");
                ProximityRadius = Ref<LightweightProximityShell, float>("_triggerRadius");
                MethodInfo spread = AccessTools.PropertyGetter(typeof(AccuracyMuzzle), "_accuracy");
                Need(spread, "AccuracyMuzzle._accuracy");
                MuzzleSpread = (Func<AccuracyMuzzle, float>)Delegate.CreateDelegate(typeof(Func<AccuracyMuzzle, float>), spread);

                // Methods we patch. Harmony would also throw on a missing target, this gives a clearer log line.
                Need(AccessTools.Method(typeof(RuntimeCraftAmmoWeapon), "FixedUpdate"), "RuntimeCraftAmmoWeapon.FixedUpdate");
                Need(AccessTools.Method(typeof(RuntimeCraftAmmoWeapon), "CanFire"), "RuntimeCraftAmmoWeapon.CanFire");
                Need(AccessTools.Method(typeof(RuntimeCraftAmmoWeapon), "AimCheck"), "RuntimeCraftAmmoWeapon.AimCheck");
                Need(AccessTools.Method(typeof(Spacecraft), "__DoRpcSetAttackTarget"), "Spacecraft.__DoRpcSetAttackTarget");
                Need(AccessTools.Method(typeof(Spacecraft), nameof(Spacecraft.AttackTargetPIP)), "Spacecraft.AttackTargetPIP");
                Need(AccessTools.Method(typeof(CraftInfoBar), "MatchAllButtons"), "CraftInfoBar.MatchAllButtons");
                Need(AccessTools.Method(typeof(CraftInfoBar), nameof(CraftInfoBar.Close)), "CraftInfoBar.Close");
                Need(AccessTools.Method(typeof(BaseCraftMovement), "FaceDirection", new[] { typeof(Vector3), typeof(Vector3), typeof(float) }),
                    "BaseCraftMovement.FaceDirection(Vector3, Vector3, float)");
                Need(AccessTools.DeclaredMethod(typeof(GuardShipTask), nameof(GuardShipTask.FixedUpdate)), "GuardShipTask.FixedUpdate");
                Need(AccessTools.Method(typeof(SpacecraftGroup), "CheckStanceActions"), "SpacecraftGroup.CheckStanceActions");
                Need(AccessTools.Method(typeof(SpacecraftGroup), "HandleMemberAttacked", new[] { typeof(Spacecraft) }),
                    "SpacecraftGroup.HandleMemberAttacked(Spacecraft)");

                error = null;
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        private static AccessTools.FieldRef<T, F> Ref<T, F>(string name) where T : class
        {
            FieldInfo f = AccessTools.Field(typeof(T), name);
            if (f == null)
                throw new MissingFieldException(typeof(T).FullName, name);
            if (f.FieldType != typeof(F))
                throw new MissingFieldException($"{typeof(T).FullName}.{name} is {f.FieldType.FullName}, expected {typeof(F).FullName}");
            return AccessTools.FieldRefAccess<T, F>(name);
        }

        private static void Need(MethodInfo m, string what)
        {
            if (m == null)
                throw new MissingMethodException(what);
        }

        // ------------------------------------------------------------------ small helpers used everywhere

        // True for a craft weapon that is a turret gun (CraftGunTurretWeapon). Fixed guns and missiles are ignored.
        internal static bool IsTurret(RuntimeCraftAmmoWeapon w, out CraftGunTurretWeapon turret)
        {
            turret = w != null ? WeaponComponent(w) as CraftGunTurretWeapon : null;
            return turret != null;
        }

        // Wit's rule: a weapon group switched off BY HAND stays off. Vanilla also switches groups off by itself when
        // the flight attacks something their ammo is not recommended for (SpacecraftGroup.AutoAuthWeaponsForTarget:
        // auth = !ManuallyDeAuthed && CheckRecommendedForTarget(type)); that automatic switch-off is ignored for
        // BaltazarPD turrets so they keep doing PD during ship attacks. The player's button calls
        // SetWeaponGroupAuthorized(key, auth, manual: true) (HumanSkirmishPlayer), which sets ManuallyDeAuthed.
        // If the turret's group cannot be found, fall back to the weapon's own Authorized flag.
        internal static bool TurretAllowed(Spacecraft craft, RuntimeCraftAmmoWeapon weapon)
        {
            SpacecraftGroup group = craft != null ? craft.Group : null;
            IReadOnlyList<CraftWeaponGroup> groups = group != null ? group.WeaponGroups : null;
            if (groups != null)
            {
                for (int i = 0; i < groups.Count; i++)
                {
                    CraftWeaponGroup wg = groups[i];
                    List<ICraftWeapon> members = wg != null ? GroupMembers(wg) : null;
                    if (members != null && members.Contains(weapon))
                        return !wg.ManuallyDeAuthed;
                }
            }
            return weapon.Authorized;
        }

        // Missile or small craft track that still exists. Used for the "hand back to attack target" rule.
        internal static bool IsAirTarget(ITrack t)
        {
            if (t == null || !t.IsValid) return false;
            ISensorTrackable tr = t.Trackable;
            if (tr == null || tr.IsDestroyed) return false;
            ContactClassification c = tr.ContactType;
            return c == ContactClassification.Missile || c == ContactClassification.SmallCraft;
        }
    }
}
