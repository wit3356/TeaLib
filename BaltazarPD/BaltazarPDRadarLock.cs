// BaltazarPDRadarLock - the craft's own radars lock the most urgent turret target. Server only.
//
// Why: craft turrets have no sensor of their own. They aim at the flight's shared track (RuntimeCraftAmmoWeapon
// reads ITrack.KnownPosition / AbsoluteVelocity), so aim is only as good as that track. A radar lock makes it better.
//
// Rules (Wit, 2026-12-14):
//   - The craft has an attack target: vanilla keeps its lock on the attack target (we do nothing).
//   - No attack target: the craft's lock-capable radars lock the targets its own turrets were given this tick, most
//     urgent first, one radar per target (a radar keeps a target it already locks); a radar only takes a target it
//     tracks right now and that is inside its lock zone. More radars than targets: the spare ones double up.
//   - Always on for marked craft (no panel row). Only normal active radars: targeting pods are left alone.
//   - We only ever clear a lock that BaltazarPD set.
// Main case: the radar built into the craft prefab (Spacecraft._sensors). The skiff's is a CraftSphereActiveSensor
// "Puck Radar (Basic)": omni, 400 units (4 km) range, can lock, but Restrict Lock Zone with 200 units (2 km) lock range
// (Wit's inspector screenshot, 2026-12-14). So targets are picked inside the radar's lock zone.
//
// Verified in the decompile (ClaudeCode\Nebulous):
//   Spacecraft: private List<CraftBaseSensor> _runtimeSensors (prefab _sensors + pod sensors);
//     private void SetSensorLockTarget(ITrack) gives every runtime sensor the same target. Vanilla calls it from
//     __DoRpcSetAttackTarget and NavigateAttackCurrentTarget (every step of an attack run), never otherwise.
//   CraftBaseSensor: public abstract void SetCurrentTarget(ITrack); public bool Enabled.
//   CraftActiveSensor : CraftBaseSensor: protected bool _canLock; private DeltaSensor<IActiveSignature> _deltaSensor;
//     SetCurrentTarget(target) -> _deltaSensor.SetLockedTarget(target?.ID).
//     UpdateTrack: a locked sensor's position error is multiplied by _lockAccuracyMultiplier (default 0.05)
//     (SensorMath.UpdateActiveSensorTrack); SensorTrack.UpdateInternal keeps the lowest-error sensor's reading for
//     KnownPosition, so the lock tightens the shared track the turrets aim at, and the track's Mode becomes Locked.
//   DeltaSensor<T>: public SensorTrack FindTrack(ISensorTrackable) = the sensor is tracking it right now (its sweep
//     sees it; a cone radar only inside its FOV, CraftConeActiveSensor.CheckSignatureInView). A lock is only gained
//     and held on a track the sensor sees, so we only ask for one there.
//   CraftPassiveSensor builds its DeltaSensor with canLock false: passive sensors never lock (skipped).
//   CraftTargetingActiveSensor (targeting pod): SetCurrentTarget also sets _objectToLock and the pod then sees
//     ONLY that object, so it is skipped.
// Not traced: the lock reaches clients through vanilla's sensor delta (SensorDelta.LockTarget), same as vanilla.

using System.Collections.Generic;
using Game.Sensors;
using SmallCraft;
using UnityEngine;

namespace BaltazarPD
{
    internal static class BaltazarPDRadarLock
    {
        private struct Ranked
        {
            public ITrack Track;
            public int Band;
            public float Score;
        }

        private static readonly List<Ranked> _ranked = new List<Ranked>();
        private static readonly List<CraftBaseSensor> _release = new List<CraftBaseSensor>();
        private static readonly List<CraftActiveSensor> _radars = new List<CraftActiveSensor>();
        private static readonly List<ITrack> _picks = new List<ITrack>();
        private static readonly System.Comparison<Ranked> _byUrgency =
            (x, y) => x.Band != y.Band ? x.Band.CompareTo(y.Band) : x.Score.CompareTo(y.Score);

        // Called by the director after turret targets are applied for this tick.
        internal static void UpdateCraft(
            BaltazarPDCraft marker,
            bool craftActive,
            List<BaltazarPDCandidate> candidates,
            BaltazarPDZone zone,
            Vector3 protectPosition,
            Vector3 protectVelocity)
        {
            Spacecraft craft = marker.Craft;
            if (craft == null) return;

            // Attack target: vanilla's lock wins (it re-locks every attack step anyway). Forget ours.
            if (craft.AttackTarget != null)
            {
                marker.RadarLocks.Clear();
                return;
            }

            if (!craftActive)
            {
                Release(marker);
                return;
            }

            // The craft's turret targets this tick, most urgent first (same urgency as turret ranking).
            _ranked.Clear();
            foreach (BaltazarPDCraft.TurretAssignment a in marker.Assignments.Values)
            {
                if (a.Fallback || a.Track == null || !a.Track.IsValid || a.Track.IsSuperseded) continue;
                if (Contains(a.Track)) continue;
                int index = FindCandidate(candidates, a.Track);
                if (index < 0) continue;
                BaltazarPDCandidate c = candidates[index];
                BaltazarPDTargeting.Classify(c, zone, protectPosition, protectVelocity, out int band, out float score);
                if (!BaltazarPDTargeting.ApplyGuardMissileRule(c, zone, craft.Position, craft.Velocity, ref band))
                    band = int.MaxValue;
                _ranked.Add(new Ranked { Track = a.Track, Band = band, Score = score });
            }
            _ranked.Sort(_byUrgency);

            List<CraftBaseSensor> sensors = BaltazarPDAccess.RuntimeSensors(craft);
            if (sensors == null) return;

            // Lock-capable radars of this craft.
            _radars.Clear();
            _picks.Clear();
            for (int s = 0; s < sensors.Count; s++)
            {
                CraftActiveSensor radar = sensors[s] as CraftActiveSensor;
                if (radar == null || radar is CraftTargetingActiveSensor) continue;
                if (!BaltazarPDAccess.RadarCanLock(radar)) continue;
                _radars.Add(radar);
                _picks.Add(null);
            }

            // Spread (Wit, 2026-12-14, several radars): targets in urgency order, one radar each. A radar that already
            // locks a target keeps it, and a radar busy with another wanted target is used last (a lock takes an
            // acquisition cycle, about 1 s, to gain, so radars should not swap targets).
            for (int r = 0; r < _ranked.Count; r++)
            {
                ITrack t = _ranked[r].Track;
                // Best radar: one already locking t (2), else one not locking another target still wanted (1), else
                // any free radar that can lock t (0).
                int chosen = -1, chosenRank = -1;
                for (int i = 0; i < _radars.Count; i++)
                {
                    if (_picks[i] != null || !CanLock(_radars[i], t)) continue;
                    int rank = 0;
                    if (marker.RadarLocks.TryGetValue(_radars[i], out ITrack held) && held != null)
                    {
                        if (held == t) rank = 2;
                        else if (!IsRanked(held)) rank = 1;
                    }
                    else rank = 1;
                    if (rank > chosenRank) { chosen = i; chosenRank = rank; }
                }
                if (chosen >= 0) _picks[chosen] = t;
            }

            // Radars left over (more radars than targets): double up, keeping their own lock if still good, else the
            // most urgent target they can lock.
            for (int i = 0; i < _radars.Count; i++)
            {
                if (_picks[i] != null) continue;
                if (marker.RadarLocks.TryGetValue(_radars[i], out ITrack held) && IsRanked(held) && CanLock(_radars[i], held))
                {
                    _picks[i] = held;
                    continue;
                }
                for (int r = 0; r < _ranked.Count; r++)
                {
                    if (CanLock(_radars[i], _ranked[r].Track)) { _picks[i] = _ranked[r].Track; break; }
                }
            }

            for (int i = 0; i < _radars.Count; i++)
            {
                CraftActiveSensor radar = _radars[i];
                ITrack pick = _picks[i];
                if (pick != null)
                {
                    radar.SetCurrentTarget(pick);
                    marker.RadarLocks[radar] = pick;
                }
                else if (marker.RadarLocks.Remove(radar))
                {
                    radar.SetCurrentTarget(null);
                }
            }
            _radars.Clear();
        }

        // The radar is tracking the target right now and it is inside the radar's lock zone.
        private static bool CanLock(CraftActiveSensor radar, ITrack t)
        {
            if (t == null || !radar.Enabled) return false;
            DeltaSensor<IActiveSignature> delta = BaltazarPDAccess.RadarDelta(radar);
            ISensorTrackable trackable = t.Trackable;
            return delta != null && trackable != null && delta.FindTrack(trackable) != null && InLockZone(radar, t.KnownPosition);
        }

        private static bool IsRanked(ITrack t)
        {
            for (int r = 0; r < _ranked.Count; r++)
                if (_ranked[r].Track == t) return true;
            return false;
        }

        // Clear only the locks BaltazarPD set, and only while there is no attack target (vanilla owns those).
        internal static void Release(BaltazarPDCraft marker)
        {
            if (marker.RadarLocks.Count == 0) return;
            Spacecraft craft = marker.Craft;
            if (craft == null || craft.AttackTarget != null)
            {
                marker.RadarLocks.Clear();
                return;
            }
            _release.Clear();
            _release.AddRange(marker.RadarLocks.Keys);
            marker.RadarLocks.Clear();
            for (int i = 0; i < _release.Count; i++)
                if (_release[i] != null) _release[i].SetCurrentTarget(null);
            _release.Clear();
        }

        // Restricted lock zone (vanilla CanMaintainLock): the radar sees further than it can lock. Skip targets it
        // could never lock so it takes one it can, e.g. the skiff's Puck Radar sees 4 km but locks only within 2 km.
        //   CraftSphereActiveSensor: distance <= _restrictedLockRange.
        //   CraftConeActiveSensor: distance <= _restrictedLockRange and angle from _localDirection <= _restrictedLockAngle.
        private static bool InLockZone(CraftActiveSensor radar, Vector3 targetPosition)
        {
            Transform t = radar.transform;
            Vector3 to = targetPosition - t.position;
            if (radar is CraftSphereActiveSensor sphere)
            {
                if (!BaltazarPDAccess.SphereRestrictLock(sphere)) return true;
                return to.magnitude <= BaltazarPDAccess.SphereLockRange(sphere);
            }
            if (radar is CraftConeActiveSensor cone)
            {
                if (!BaltazarPDAccess.ConeRestrictLock(cone)) return true;
                Vector3 local = t.InverseTransformDirection(to);
                return local.magnitude <= BaltazarPDAccess.ConeLockRange(cone)
                    && Vector3.Angle(BaltazarPDAccess.ConeLocalDirection(cone), local.normalized) <= BaltazarPDAccess.ConeLockAngle(cone);
            }
            return true;
        }

        private static bool Contains(ITrack track)
        {
            for (int i = 0; i < _ranked.Count; i++)
                if (_ranked[i].Track == track) return true;
            return false;
        }

        private static int FindCandidate(List<BaltazarPDCandidate> candidates, ITrack track)
        {
            for (int i = 0; i < candidates.Count; i++)
                if (candidates[i].Track == track) return i;
            return -1;
        }
    }
}
