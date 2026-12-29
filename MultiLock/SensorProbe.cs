using System;
using System.Reflection;
using HarmonyLib;
using Ships;
using Game;
using Game.Sensors;
using Game.Units;
using Ships.Controls;
using UnityEngine;

namespace MultiLock.Server
{
    /// <summary>
    /// Reads radar data that vanilla keeps private:
    ///  - strength rank (radiated power, gain, aperture) and lock accuracy,
    ///  - the track the radar actually holds locked, for lock verification.
    ///
    /// Two radar families:
    ///  - BaseActiveSensorComponent (internal radars): lock in _deltaSensor.LockedTrack,
    ///    lock accuracy = _statMaxError * _statLockMultiplier.
    ///  - FireControlSensor / ActiveFireControlSensor (inside SensorTurretComponent as "_sensorPanel"):
    ///    lock in _currentLock, accuracy = _statMaxError (it only ever tracks its locked object).
    /// Everything is reflection with safe fallbacks: if something is missing, ranking/verification just switches off.
    /// </summary>
    internal sealed class SensorProbe
    {
        public bool IsTurret { get; private set; }

        /// <summary>Higher = stronger. Gain (dB) + 10*log10(power * aperture).</summary>
        public float StrengthDb { get; private set; } = -1000f;

        /// <summary>Lower = more accurate lock (max position error x lock multiplier).</summary>
        public float LockError { get; private set; } = float.MaxValue;

        public bool CanVerify { get; private set; }

        /// <summary>FireControlSensor family. SetLockedTarget silently keeps the old target if the ship has no track for the new one.</summary>
        public bool IsFireControl { get; private set; }

        private object _inner;

        // BaseActiveSensorComponent path
        private FieldInfo _deltaField;
        private PropertyInfo _lockedTrackProp;

        // FireControlSensor path (_currentLock may be a field or a property)
        private FieldInfo _currentLockField;
        private PropertyInfo _currentLockProp;

        /// <summary>Which member is used for lock verification (for the log).</summary>
        public string VerifySource { get; private set; } = "none";

        private MemberInfo _idMember;

        public static SensorProbe Create(ISensorComponent sensor)
        {
            var probe = new SensorProbe();
            object inner = sensor;

            try
            {
                FieldInfo panel = AccessTools.Field(sensor.GetType(), "_sensorPanel");
                if (panel != null)
                {
                    probe.IsTurret = true;
                    object value = panel.GetValue(sensor);
                    if (value != null)
                        inner = value;
                }

                probe._inner = inner;
                Type type = inner.GetType();

                float power = ReadStat(inner, "_statRadiatedPower");
                float gain = ReadStat(inner, "_statGain");
                float aperture = ReadStat(inner, "_statAperture");
                if (!float.IsNaN(power) && !float.IsNaN(gain) && !float.IsNaN(aperture))
                    probe.StrengthDb = gain + 10f * Mathf.Log10(Mathf.Max(power * aperture, 1e-6f));

                float maxError = ReadStat(inner, "_statMaxError");
                float lockMultiplier = ReadStat(inner, "_statLockMultiplier");
                if (!float.IsNaN(maxError))
                    probe.LockError = maxError * (float.IsNaN(lockMultiplier) ? 1f : lockMultiplier);

                probe._deltaField = AccessTools.Field(type, "_deltaSensor");
                if (probe._deltaField != null)
                {
                    probe.VerifySource = "_deltaSensor.LockedTrack";
                }
                else
                {
                    probe._currentLockField = AccessTools.Field(type, "_currentLock");
                    if (probe._currentLockField != null)
                    {
                        probe.VerifySource = "_currentLock (field)";
                    }
                    else
                    {
                        // FireControlSensor: "protected SensorTrack _currentLock { get; private set; }"
                        probe._currentLockProp = AccessTools.Property(type, "_currentLock");
                        if (probe._currentLockProp != null)
                        {
                            probe.IsFireControl = true;
                            probe.VerifySource = "_currentLock.Trackable";
                        }
                    }
                }

                probe.CanVerify = probe._deltaField != null || probe._currentLockField != null || probe._currentLockProp != null;
            }
            catch (Exception e)
            {
                MLLog.Verbose("SensorProbe failed for " + sensor + ": " + e.Message);
            }

            return probe;
        }

        private static readonly AccessTools.FieldRef<FireControlSensor, float> FovRef =
            AccessTools.FieldRefAccess<FireControlSensor, float>("_fov");

        /// <summary>
        /// Same angle test vanilla uses in ActiveFireControlSensor.CanSeeSignature: the target must be within _fov
        /// degrees of the panel's forward (_fov is measured to each side, so the cone is twice as wide).
        /// </summary>
        public static bool IsInCone(FireControlSensor panel, Vector3 targetPos)
        {
            Transform t = panel.transform;
            return Vector3.Angle(t.forward, targetPos - t.position) <= FovRef(panel);
        }

        /// <summary>Fire-control radars: is the target inside the radar's cone right now? Other radars have no cone here (always true).</summary>
        public bool HasInCone(Vector3 targetPos)
        {
            var panel = _inner as FireControlSensor;
            return panel == null || IsInCone(panel, targetPos);
        }

        private static float ReadStat(object owner, string fieldName)
        {
            try
            {
                FieldInfo field = AccessTools.Field(owner.GetType(), fieldName);
                object stat = field?.GetValue(owner);
                if (stat == null)
                    return float.NaN;

                PropertyInfo valueProp = stat.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
                if (valueProp == null)
                    return float.NaN;

                return Convert.ToSingle(valueProp.GetValue(stat));
            }
            catch (Exception)
            {
                return float.NaN;
            }
        }

        /// <summary>
        /// Returns true if the lock state could be read. locked = the radar really holds a lock on <paramref name="target"/>.
        /// </summary>
        public bool TryIsLockedOn(TrackIdentifier target, out bool locked)
        {
            locked = false;
            if (!CanVerify || _inner == null)
                return false;

            try
            {
                object track = ReadLockedTrack();
                if (track == null)
                    return CanVerify; // readable, just no lock (or became unreadable)

                // Fire-control radars: compare the locked object itself (SensorTrack.Trackable)
                // with the object behind the ship's track for the target.
                if (_deltaField == null)
                    return TryCompareTrackable(track, target, out locked);

                // Internal radars: DeltaSensor.LockedTrack carries the ship-level track ID.
                if (_idMember == null)
                {
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _idMember = (MemberInfo)track.GetType().GetProperty("ID", flags) ?? track.GetType().GetField("ID", flags);
                }

                object lockedId;
                switch (_idMember)
                {
                    case PropertyInfo p:
                        lockedId = p.GetValue(track);
                        break;
                    case FieldInfo f:
                        lockedId = f.GetValue(track);
                        break;
                    default:
                        CanVerify = false;
                        return false;
                }

                locked = lockedId != null && lockedId.Equals(target);
                return true;
            }
            catch (Exception)
            {
                CanVerify = false;
                return false;
            }
        }

        // FireControlSensor members (protected auto-properties): _currentLock, _objectToLock, _provider.
        private PropertyInfo _trackableProp;      // SensorTrack.Trackable
        private PropertyInfo _providerProp;       // FireControlSensor._provider
        private PropertyInfo _objectToLockProp;   // FireControlSensor._objectToLock
        private MethodInfo _getSensorTrack;       // ISensorProvider.GetSensorTrack(TrackIdentifier)
        private PropertyInfo _itrackTrackableProp;// ITrack.Trackable
        private bool _fcMembersResolved;

        private bool TryCompareTrackable(object currentLock, TrackIdentifier target, out bool locked)
        {
            locked = false;
            if (!_fcMembersResolved)
            {
                _fcMembersResolved = true;
                Type t = _inner.GetType();
                _providerProp = AccessTools.Property(t, "_provider");
                _objectToLockProp = AccessTools.Property(t, "_objectToLock");
                _trackableProp = AccessTools.Property(currentLock.GetType(), "Trackable");
            }

            if (_trackableProp == null)
            {
                CanVerify = false;
                return false;
            }

            object lockedObject = _trackableProp.GetValue(currentLock);
            if (lockedObject == null)
                return true;

            // Preferred: resolve the target through the ship's sensor provider (same as SetLockedTarget does).
            object provider = _providerProp?.GetValue(_inner);
            if (provider != null)
            {
                if (_getSensorTrack == null)
                {
                    // Look on the interface first (ShipController may implement it explicitly), then on the class.
                    foreach (Type i in provider.GetType().GetInterfaces())
                    {
                        if (i.Name != "ISensorProvider")
                            continue;
                        _getSensorTrack = i.GetMethod("GetSensorTrack", new[] { typeof(TrackIdentifier) });
                        break;
                    }
                    if (_getSensorTrack == null)
                        _getSensorTrack = AccessTools.Method(provider.GetType(), "GetSensorTrack", new[] { typeof(TrackIdentifier) });
                }

                if (_getSensorTrack != null)
                {
                    object shipTrack = _getSensorTrack.Invoke(provider, new object[] { target });
                    if (shipTrack == null)
                        return true; // ship has no track on it: cannot be locked

                    if (_itrackTrackableProp == null)
                        _itrackTrackableProp = AccessTools.Property(shipTrack.GetType(), "Trackable");

                    if (_itrackTrackableProp != null)
                    {
                        locked = ReferenceEquals(_itrackTrackableProp.GetValue(shipTrack), lockedObject);
                        return true;
                    }
                }
            }

            // Fallback: locked on the object it was told to lock (we always clear it before retargeting).
            if (_objectToLockProp != null)
            {
                object wanted = _objectToLockProp.GetValue(_inner);
                locked = wanted != null && ReferenceEquals(wanted, lockedObject);
                return true;
            }

            CanVerify = false;
            return false;
        }

        private object ReadLockedTrack()
        {
            if (_deltaField != null)
            {
                object delta = _deltaField.GetValue(_inner);
                if (delta == null)
                    return null;

                if (_lockedTrackProp == null)
                    _lockedTrackProp = delta.GetType().GetProperty("LockedTrack", BindingFlags.Public | BindingFlags.Instance);
                if (_lockedTrackProp == null)
                {
                    CanVerify = false;
                    return null;
                }

                return _lockedTrackProp.GetValue(delta);
            }

            if (_currentLockField != null)
                return _currentLockField.GetValue(_inner);

            if (_currentLockProp != null)
                return _currentLockProp.GetValue(_inner);

            return null;
        }
    }
}
