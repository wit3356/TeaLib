// CraftPilotAccess - every vanilla member this DLL reaches that is not plain public API, resolved ONCE at load.
// All-or-nothing: if anything is missing (game update), Init fails, nothing is patched, piloting is off.
//
// Verified in ClaudeCode\Nebulous (2026-12-17):
//   SmallCraft.BaseCraftMovement (abstract NetworkBehaviour):
//     protected void ThrustTowards(Vector3 thrustVector, float motor, float? speedLimit, float? maxOffAngleThrust)
//       AddForce(thrust * motor * fixedDeltaTime, Impulse), then clamps speed to min(MaxSpeed, speedLimit), slowing
//       down at _slowdownRate when above it.
//     public Vector3? NavTargetPos { get; protected set; }  - wingmen in formation steer toward the lead's NavTargetPos
//       (HoldFormationPosition), so the pilot driver keeps it pointing ahead of the lead.
//     public virtual void HoldFormationPosition(Spacecraft lead, Vector3 formPosition, Vector3 formRelPosition,
//       float tolerance, bool allowCatchup)
//     public abstract void FaceDirection(Vector3, Vector3); public float MaxSpeed, Throttle; abstract MotorPower.
//   SmallCraft.FighterMovement overrides (the ways orders move a fighter):
//     float StrafeToPoint(Vector3 target, Vector3 up, Vector3? idealPoint, Vector3 heading, bool useAvoider, bool limitTurning)
//     float NavigateToPoint(Vector3 target, Vector3 up, Vector3? idealPoint, Vector3? lookAt, bool useAvoider)
//     void OrbitPoint(Vector3 point, Vector3? planeNormal, float radius, Vector3? lookAt, bool useAvoider)
//     void IdleMovement(); void IdleMovement(Vector3 idlePoint, bool useAvoider); bool AttackTarget(ITrack target)
//     void FaceDirection(Vector3 targetDirection, Vector3 up)  (calls the protected 3-arg one at the craft turn rate)
//   SmallCraft.Spacecraft: [Server] private void BeginEvasion(IThreat threat) - started from StateFlying (server).
//   UI.Controls.Keymap: public bool IsControlLevel/IsControlDown/IsControlUp(BindableControls control)
//   Mirror.NetworkClient: internal static void RegisterSystemHandlers(bool hostMode) - runs on every connect.
//   Game.HumanSkirmishPlayer: private void SetSelected(ISelectable selector) - every selection path goes through it
//     (click, hotkey, Select(), HUD list); with nothing selected there is no info bar, no right-click order gizmo
//     (ProcessInputAsSelected / RightClickPiece need _selected) and no selection ring. (verified 2026-12-18)
//   SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon (fixed guns, server FixedUpdate):
//     fires when _currentAmmo > 0 && CanFire() && AimCheck() && craft alive; CanFire() = Authorized (protected virtual,
//     Burst override calls base), AimCheck() needs an AI target track (protected virtual, no overrides in vanilla
//     Continuous/Burst/Discrete). Fire() = Muzzle.Fire() along the muzzle. ICraftWeapon.Category = _weapon.Category.
//     (verified 2026-12-18)
//   Newtonian driver (verified 2026-12-18): BaseCraftMovement private Vector3 _lastLateralThrust (server: thrust
//     direction; Update turns it into the thruster FX sides, clients use the velocity), private float _lastSpeed (speed
//     after the last clamp; ThrustTowards bleeds from it at _slowdownRate when above the cap), protected float
//     _slowdownRate (3). public Rigidbody Body. Spacecraft.FrameKey (public, frame save key).
//   Networking.SplineNetworkTransform (verified 2026-12-18): [SerializeField] private int _bufferTimeMultiplier (1 in
//     code), private int _catchupThreshold (4); BufferTime => ServerSendInterval * _bufferTimeMultiplier.
//   Cameras.ImprovedOrbitCamera: [SerializeField] private Transform _pan (yaw) and _pivot (tilt); the camera sits at
//     -zoom along the pivot's forward. LateUpdate only rotates them on a left-mouse drag. (verified 2026-12-18)
//   Turrets (verified 2026-12-18, TurretLock): RuntimeCraftAmmoWeapon: protected CraftGunWeapon _weapon; the
//     component of a turret is SmallCraft.Components.CraftGunTurretWeapon : CraftGunWeapon (FaceTarget turns the
//     TurretController). Vanilla FixedUpdate: FaceTarget(_targetPIP), fires if CanFire() && AimCheck().
//   Timed fuzes (verified 2026-12-18): RuntimeCraftAmmoWeapon private float _currentFuzeTime is written ONLY by
//     vanilla AimCheck (the out time of MathHelpers.EstimateLeadPosition = flight time to the lead point); private
//     OnShotFired(shot): if shot is ITimeDelayFuzed with TimeFuzeActive -> SetFuzeTime(_currentFuzeTime +
//     _weapon.TimedFuzeAdjustment). CraftGunWeapon: public Transform AimCheckFrom; public float TimedFuzeAdjustment.
//     RuntimeCraftAmmoWeapon: public IMunition CurrentAmmoType; IMunition.Lifetime (= LightweightMunitionBase
//     _maxFlightTime, full flight time). Turrets keep vanilla AimCheck, so their fuze is already the intercept time.
//   Pilot lock + missiles (verified 2026-12-18):
//   SmallCraft.Spacecraft: [Server] public SetAttackTarget(ITrack, bool force) -> private SetAttackTargetInternal(ITrack)
//     -> RPC to every peer: AttackTarget (public get), weapons SetTargetTrack, SetSensorLockTarget (the craft's
//     targeting sensors try to lock it), movement FlightMode = Combat (null -> back to the group's mode).
//     AI orders (AttackTargetTask, group order change) call SetAttackTarget every tick.
//   SmallCraft.SpacecraftMissileManager (Spacecraft.MissileManager): private List<CraftMissilePool> _missilePools,
//     List<MissileInFlight> _inFlight, float _lastShotTime, _minimumTimeBetweenShots (5), _minimumTimeBetweenBombs
//     (0.5), int _maxCommandMissiles (<0 = unlimited), private TriggerSupportModules(IMissile). Its server FixedUpdate
//     is the AI launch: first pool with Authorized && timing && command limit && AimCheck(_target) -> Fire(_target),
//     add to _inFlight, TriggerSupportModules, _lastShotTime = Time.time.
//   private nested CraftMissilePool : ICraftWeapon: public AimCheck(ITrack), RangeCheckOnly(ITrack) (true position
//     within MaxRange), Fire(ITrack) -> MissileInFlight (null if no slot), Unguided, CommandMissile.
//   private nested MissileInFlight: public CommandMissile.
//   Return to base (verified 2026-12-18): SpacecraftGroup.CheckWeaponRTB() (public, server) starts the Skosh /
//     Winchester RTB when the standoff/direct weapon state flips (remembers _lastHasStandoffWeps/_lastHasDirectWeps);
//     private CheckFuelRTB() runs every server FixedUpdate (bingo RTB at 0 % fuel, cancels it when refuelled).
//     public OrderManualRTB() = the vanilla RTB button. BeginRTB runs LandOnShipTask(..., allowStuckTeleport: true). LandOnShipTask: private SpacecraftGroup _group;
//     private CheckStuckTeleport() teleports the whole flight next to the carrier when the lead is slower than
//     expected along its path (a piloted lead never follows that path).

using System;
using System.Collections;
using System.Reflection;
using Cameras;
using Game;
using Game.Sensors;
using HarmonyLib;
using Mirror;
using Networking;
using SmallCraft;
using UI.Controls;
using UnityEngine;

namespace AndrakeCraftPilot
{
    internal static class CraftPilotAccess
    {
        internal static MethodInfo FighterStrafeToPoint;
        internal static MethodInfo FighterNavigateToPoint;
        internal static MethodInfo FighterOrbitPoint;
        internal static MethodInfo FighterIdle0;
        internal static MethodInfo FighterIdle2;
        internal static MethodInfo FighterAttackTarget;
        internal static MethodInfo FighterFaceDirection;
        internal static MethodInfo BaseHoldFormation;
        internal static MethodInfo BeginEvasion;
        internal static MethodInfo KeyLevel;
        internal static MethodInfo KeyDown;
        internal static MethodInfo KeyUp;
        internal static MethodInfo ClientRegisterSystemHandlers;
        internal static MethodInfo PlayerSetSelected;
        internal static MethodInfo AmmoWeaponAimCheck;
        internal static MethodInfo AmmoWeaponCanFire;
        internal static MethodInfo SetAttackTargetInternal;
        internal static MethodInfo GroupCheckWeaponRTB;
        internal static MethodInfo LandStuckTeleport;
        internal static FieldInfo LandTaskGroup;
        internal static MethodInfo PoolAimCheck;
        private static FieldInfo _missilePools, _inFlight, _lastShotTime, _minShots, _minBombs, _maxCmd;
        private static MethodInfo _triggerSupport, _poolFire, _poolRange, _poolUnguided, _poolCommand, _inFlightCommand;
        internal static FieldInfo CameraPan;
        internal static FieldInfo CameraPivot;
        private static FieldInfo _ammoWeaponComponent; // RuntimeCraftAmmoWeapon._weapon (CraftGunWeapon): turret test
        private static FieldInfo _ammoWeaponFuzeTime;  // RuntimeCraftAmmoWeapon._currentFuzeTime (float): pilot gun fuze

        private static FieldInfo _lastLateralThrust, _lastSpeed, _slowdownRate;
        private static FieldInfo _splineBufferMult, _splineCatchup;
        private static MethodInfo _thrustTowards;
        private static MethodInfo _navTargetSetter;
        private static readonly object[] _thrustArgs = new object[4];
        private static readonly object[] _navArgs = new object[1];

        internal static bool Init(out string error)
        {
            Type f = typeof(FighterMovement);
            Type b = typeof(BaseCraftMovement);
            Type v3 = typeof(Vector3);
            Type nv3 = typeof(Vector3?);

            FighterStrafeToPoint = AccessTools.DeclaredMethod(f, "StrafeToPoint", new[] { v3, v3, nv3, v3, typeof(bool), typeof(bool) });
            FighterNavigateToPoint = AccessTools.DeclaredMethod(f, "NavigateToPoint", new[] { v3, v3, nv3, nv3, typeof(bool) });
            FighterOrbitPoint = AccessTools.DeclaredMethod(f, "OrbitPoint", new[] { v3, nv3, typeof(float), nv3, typeof(bool) });
            FighterIdle0 = AccessTools.DeclaredMethod(f, "IdleMovement", Type.EmptyTypes);
            FighterIdle2 = AccessTools.DeclaredMethod(f, "IdleMovement", new[] { v3, typeof(bool) });
            FighterAttackTarget = AccessTools.DeclaredMethod(f, "AttackTarget", new[] { typeof(ITrack) });
            FighterFaceDirection = AccessTools.DeclaredMethod(f, "FaceDirection", new[] { v3, v3 });
            BaseHoldFormation = AccessTools.DeclaredMethod(b, "HoldFormationPosition", new[] { typeof(Spacecraft), v3, v3, typeof(float), typeof(bool) });
            BeginEvasion = AccessTools.DeclaredMethod(typeof(Spacecraft), "BeginEvasion", new[] { typeof(IThreat) });
            KeyLevel = AccessTools.DeclaredMethod(typeof(Keymap), "IsControlLevel", new[] { typeof(BindableControls) });
            KeyDown = AccessTools.DeclaredMethod(typeof(Keymap), "IsControlDown", new[] { typeof(BindableControls) });
            KeyUp = AccessTools.DeclaredMethod(typeof(Keymap), "IsControlUp", new[] { typeof(BindableControls) });
            ClientRegisterSystemHandlers = AccessTools.DeclaredMethod(typeof(NetworkClient), "RegisterSystemHandlers", new[] { typeof(bool) });

            PlayerSetSelected = AccessTools.DeclaredMethod(typeof(HumanSkirmishPlayer), "SetSelected", new[] { typeof(ISelectable) });
            AmmoWeaponAimCheck = AccessTools.DeclaredMethod(typeof(SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon), "AimCheck", Type.EmptyTypes);
            AmmoWeaponCanFire = AccessTools.DeclaredMethod(typeof(SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon), "CanFire", Type.EmptyTypes);
            _ammoWeaponComponent = AccessTools.DeclaredField(typeof(SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon), "_weapon");
            if (_ammoWeaponComponent != null && _ammoWeaponComponent.FieldType != typeof(SmallCraft.Components.CraftGunWeapon)) _ammoWeaponComponent = null;
            _ammoWeaponFuzeTime = AccessTools.DeclaredField(typeof(SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon), "_currentFuzeTime");
            if (_ammoWeaponFuzeTime != null && _ammoWeaponFuzeTime.FieldType != typeof(float)) _ammoWeaponFuzeTime = null;
            CameraPan = AccessTools.DeclaredField(typeof(ImprovedOrbitCamera), "_pan");
            CameraPivot = AccessTools.DeclaredField(typeof(ImprovedOrbitCamera), "_pivot");
            if (CameraPan != null && CameraPan.FieldType != typeof(Transform)) CameraPan = null;
            if (CameraPivot != null && CameraPivot.FieldType != typeof(Transform)) CameraPivot = null;

            _thrustTowards = AccessTools.DeclaredMethod(b, "ThrustTowards", new[] { v3, typeof(float), typeof(float?), typeof(float?) });
            _navTargetSetter = AccessTools.PropertySetter(b, "NavTargetPos");
            _lastLateralThrust = AccessTools.DeclaredField(b, "_lastLateralThrust");
            _lastSpeed = AccessTools.DeclaredField(b, "_lastSpeed");
            _slowdownRate = AccessTools.DeclaredField(b, "_slowdownRate");
            if (_lastLateralThrust != null && _lastLateralThrust.FieldType != typeof(Vector3)) _lastLateralThrust = null;
            if (_lastSpeed != null && _lastSpeed.FieldType != typeof(float)) _lastSpeed = null;
            if (_slowdownRate != null && _slowdownRate.FieldType != typeof(float)) _slowdownRate = null;
            _splineBufferMult = AccessTools.DeclaredField(typeof(SplineNetworkTransform), "_bufferTimeMultiplier");
            _splineCatchup = AccessTools.DeclaredField(typeof(SplineNetworkTransform), "_catchupThreshold");
            if (_splineBufferMult != null && _splineBufferMult.FieldType != typeof(int)) _splineBufferMult = null;
            if (_splineCatchup != null && _splineCatchup.FieldType != typeof(int)) _splineCatchup = null;

            Type mm = typeof(SpacecraftMissileManager);
            Type pool = AccessTools.Inner(mm, "CraftMissilePool");
            Type flight = AccessTools.Inner(mm, "MissileInFlight");
            SetAttackTargetInternal = AccessTools.DeclaredMethod(typeof(Spacecraft), "SetAttackTargetInternal", new[] { typeof(ITrack) });
            GroupCheckWeaponRTB = AccessTools.DeclaredMethod(typeof(SpacecraftGroup), "CheckWeaponRTB", Type.EmptyTypes);
            LandStuckTeleport = AccessTools.DeclaredMethod(typeof(Game.Orders.CraftTasks.LandOnShipTask), "CheckStuckTeleport", Type.EmptyTypes);
            LandTaskGroup = AccessTools.DeclaredField(typeof(Game.Orders.CraftTasks.LandOnShipTask), "_group");
            if (LandTaskGroup != null && LandTaskGroup.FieldType != typeof(SpacecraftGroup)) LandTaskGroup = null;
            _missilePools = AccessTools.DeclaredField(mm, "_missilePools");
            _inFlight = AccessTools.DeclaredField(mm, "_inFlight");
            _lastShotTime = AccessTools.DeclaredField(mm, "_lastShotTime");
            _minShots = AccessTools.DeclaredField(mm, "_minimumTimeBetweenShots");
            _minBombs = AccessTools.DeclaredField(mm, "_minimumTimeBetweenBombs");
            _maxCmd = AccessTools.DeclaredField(mm, "_maxCommandMissiles");
            _triggerSupport = AccessTools.DeclaredMethod(mm, "TriggerSupportModules", new[] { typeof(Munitions.IMissile) });
            if (pool != null)
            {
                PoolAimCheck = AccessTools.DeclaredMethod(pool, "AimCheck", new[] { typeof(ITrack) });
                _poolFire = AccessTools.DeclaredMethod(pool, "Fire", new[] { typeof(ITrack) });
                _poolRange = AccessTools.DeclaredMethod(pool, "RangeCheckOnly", new[] { typeof(ITrack) });
                _poolUnguided = AccessTools.DeclaredPropertyGetter(pool, "Unguided");
                _poolCommand = AccessTools.DeclaredPropertyGetter(pool, "CommandMissile");
            }
            if (flight != null) _inFlightCommand = AccessTools.DeclaredPropertyGetter(flight, "CommandMissile");
            if (_lastShotTime != null && _lastShotTime.FieldType != typeof(float)) _lastShotTime = null;
            if (_minShots != null && _minShots.FieldType != typeof(float)) _minShots = null;
            if (_minBombs != null && _minBombs.FieldType != typeof(float)) _minBombs = null;
            if (_maxCmd != null && _maxCmd.FieldType != typeof(int)) _maxCmd = null;
            if (_missilePools != null && !typeof(IList).IsAssignableFrom(_missilePools.FieldType)) _missilePools = null;
            if (_inFlight != null && !typeof(IList).IsAssignableFrom(_inFlight.FieldType)) _inFlight = null;

            error = Missing(
                (FighterStrafeToPoint, "FighterMovement.StrafeToPoint"),
                (FighterNavigateToPoint, "FighterMovement.NavigateToPoint"),
                (FighterOrbitPoint, "FighterMovement.OrbitPoint"),
                (FighterIdle0, "FighterMovement.IdleMovement()"),
                (FighterIdle2, "FighterMovement.IdleMovement(Vector3,bool)"),
                (FighterAttackTarget, "FighterMovement.AttackTarget"),
                (FighterFaceDirection, "FighterMovement.FaceDirection"),
                (BaseHoldFormation, "BaseCraftMovement.HoldFormationPosition"),
                (BeginEvasion, "Spacecraft.BeginEvasion"),
                (KeyLevel, "Keymap.IsControlLevel"),
                (KeyDown, "Keymap.IsControlDown"),
                (KeyUp, "Keymap.IsControlUp"),
                (ClientRegisterSystemHandlers, "NetworkClient.RegisterSystemHandlers"),
                (_thrustTowards, "BaseCraftMovement.ThrustTowards"),
                (_navTargetSetter, "BaseCraftMovement.NavTargetPos setter"),
                (PlayerSetSelected, "HumanSkirmishPlayer.SetSelected"),
                (AmmoWeaponAimCheck, "RuntimeCraftAmmoWeapon.AimCheck"),
                (AmmoWeaponCanFire, "RuntimeCraftAmmoWeapon.CanFire"),
                (SetAttackTargetInternal, "Spacecraft.SetAttackTargetInternal"),
                (GroupCheckWeaponRTB, "SpacecraftGroup.CheckWeaponRTB"),
                (LandStuckTeleport, "LandOnShipTask.CheckStuckTeleport"),
                (PoolAimCheck, "CraftMissilePool.AimCheck"),
                (_poolFire, "CraftMissilePool.Fire"),
                (_poolRange, "CraftMissilePool.RangeCheckOnly"),
                (_poolUnguided, "CraftMissilePool.Unguided"),
                (_poolCommand, "CraftMissilePool.CommandMissile"),
                (_inFlightCommand, "MissileInFlight.CommandMissile"),
                (_triggerSupport, "SpacecraftMissileManager.TriggerSupportModules"));
            if (_ammoWeaponComponent == null) error = (error == null ? "" : error + ", ") + "RuntimeCraftAmmoWeapon._weapon";
            if (_ammoWeaponFuzeTime == null) error = (error == null ? "" : error + ", ") + "RuntimeCraftAmmoWeapon._currentFuzeTime";
            if (LandTaskGroup == null) error = (error == null ? "" : error + ", ") + "LandOnShipTask._group";
            foreach (var (fi, fname) in new[] { (_missilePools, "_missilePools"), (_inFlight, "_inFlight"), (_lastShotTime, "_lastShotTime"),
                         (_minShots, "_minimumTimeBetweenShots"), (_minBombs, "_minimumTimeBetweenBombs"), (_maxCmd, "_maxCommandMissiles") })
            {
                if (fi == null) error = (error == null ? "" : error + ", ") + "SpacecraftMissileManager." + fname;
            }
            foreach (var (fi, fname) in new[] { (_lastLateralThrust, "_lastLateralThrust"), (_lastSpeed, "_lastSpeed"), (_slowdownRate, "_slowdownRate") })
            {
                if (fi == null) error = (error == null ? "" : error + ", ") + "BaseCraftMovement." + fname;
            }
            if (_splineBufferMult == null) error = (error == null ? "" : error + ", ") + "SplineNetworkTransform._bufferTimeMultiplier";
            if (_splineCatchup == null) error = (error == null ? "" : error + ", ") + "SplineNetworkTransform._catchupThreshold";
            if (CameraPan == null) error = (error == null ? "" : error + ", ") + "ImprovedOrbitCamera._pan";
            if (CameraPivot == null) error = (error == null ? "" : error + ", ") + "ImprovedOrbitCamera._pivot";
            return error == null;
        }

        private static string Missing(params (MethodInfo m, string name)[] list)
        {
            string missing = null;
            foreach (var (m, name) in list)
            {
                if (m == null)
                    missing = missing == null ? name : missing + ", " + name;
            }
            return missing;
        }

        // Few piloted craft per match, so a reflection Invoke per physics tick is cheap enough for the test build.
        internal static void ThrustTowards(BaseCraftMovement movement, Vector3 thrust, float motor, float? speedLimit)
        {
            _thrustArgs[0] = thrust;
            _thrustArgs[1] = motor;
            _thrustArgs[2] = speedLimit;
            _thrustArgs[3] = null;
            _thrustTowards.Invoke(movement, _thrustArgs);
        }

        // ---- turrets. True for a craft gun TURRET (its CraftComponent is a CraftGunTurretWeapon). Turrets share
        // Category Gun with fixed guns, so the gun gate and the gun-lead HUD use this to leave them out.
        internal static bool IsTurret(ICraftWeapon w)
        {
            return w is SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon ammo
                && _ammoWeaponComponent.GetValue(ammo) is SmallCraft.Components.CraftGunTurretWeapon;
        }

        internal static SmallCraft.Components.CraftGunWeapon WeaponComponent(SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon w)
            => _ammoWeaponComponent.GetValue(w) as SmallCraft.Components.CraftGunWeapon;

        internal static void SetFuzeTime(SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon w, float seconds)
            => _ammoWeaponFuzeTime.SetValue(w, seconds);

        // ---- missiles (server only). Pools come back as ICraftWeapon (the private pool class implements it).

        internal static IList MissilePools(SpacecraftMissileManager mgr) => _missilePools.GetValue(mgr) as IList;

        internal static bool PoolInRange(object pool, ITrack target) => (bool)_poolRange.Invoke(pool, new object[] { target });

        // Vanilla launch timing: the same _lastShotTime gate the AI uses (bombs use the shorter bomb gap).
        internal static float ReadyIn(SpacecraftMissileManager mgr, object pool)
        {
            bool unguided = (bool)_poolUnguided.Invoke(pool, null);
            float gap = (float)(unguided ? _minBombs.GetValue(mgr) : _minShots.GetValue(mgr));
            return (float)_lastShotTime.GetValue(mgr) + gap - Time.time;
        }

        // Vanilla command-guidance limit: command missiles in flight < _maxCommandMissiles (negative = no limit).
        internal static bool CommandLimitReached(SpacecraftMissileManager mgr, object pool)
        {
            if (!(bool)_poolCommand.Invoke(pool, null)) return false;
            int max = (int)_maxCmd.GetValue(mgr);
            if (max < 0) return false;
            int n = 0;
            if (_inFlight.GetValue(mgr) is IList list)
                foreach (object f in list)
                    if (f != null && (bool)_inFlightCommand.Invoke(f, null)) n++;
            return n >= max;
        }

        // Same steps as the vanilla AI launch, minus its aim/AimCheck gate: Fire, track it, support modules, timing.
        internal static bool FirePool(SpacecraftMissileManager mgr, object pool, ITrack target, Munitions.IMissile type)
        {
            object inFlight = _poolFire.Invoke(pool, new object[] { target });
            if (inFlight == null) return false;
            if (_inFlight.GetValue(mgr) is IList list) list.Add(inFlight);
            _triggerSupport.Invoke(mgr, new object[] { type });
            _lastShotTime.SetValue(mgr, Time.time);
            return true;
        }

        // ---- Newtonian driver (server)
        internal static float LastSpeed(BaseCraftMovement m) => (float)_lastSpeed.GetValue(m);
        internal static float SlowdownRate(BaseCraftMovement m) => (float)_slowdownRate.GetValue(m);

        // What vanilla ThrustTowards leaves behind: thrust direction (thruster FX) and the speed after the clamp.
        internal static void SetThrustState(BaseCraftMovement m, Vector3 thrustDir, float speed)
        {
            _lastLateralThrust.SetValue(m, thrustDir);
            _lastSpeed.SetValue(m, speed);
        }

        // ---- snapshot buffer of the piloted craft (remote clients)
        internal static int GetSplineBufferMultiplier(SplineNetworkTransform s) => (int)_splineBufferMult.GetValue(s);
        internal static int GetSplineCatchup(SplineNetworkTransform s) => (int)_splineCatchup.GetValue(s);
        internal static void SetSplineBuffer(SplineNetworkTransform s, int multiplier, int catchup)
        {
            _splineBufferMult.SetValue(s, multiplier);
            _splineCatchup.SetValue(s, catchup);
        }

        internal static void SetNavTargetPos(BaseCraftMovement movement, Vector3? pos)
        {
            _navArgs[0] = pos;
            _navTargetSetter.Invoke(movement, _navArgs);
        }
    }
}
