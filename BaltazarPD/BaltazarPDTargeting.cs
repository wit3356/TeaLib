// BaltazarPDTargeting - candidate filter, per-turret ranking and turret assignment (SPLIT / FOCUS / SHARE).
// Pure decision logic for the server; it changes nothing in the game by itself (BaltazarPDDirector applies it).
//
// Verified vanilla members used here (ClaudeCode\Nebulous):
//   SensorContext.GetTrackList(bool includeFalse = true) -> IReadOnlyList<ITrack>
//   ITrack: Mode (TrackingMode), IsValid, IsSuperseded, Trackable, KnownPosition, AbsoluteVelocity, IsTaboo,
//           GetIFF(IPlayer) (via IBoardPiece, used the same way in TrackExtensions.IsTrackTaboo)
//   TrackingMode order: Lost, BearingOnly, Crossfix, Ping, Visual, Tracked, Locked
//   ISensorTrackable: ContactType, IsDecoy, IsDestroyed
//   RuntimeCraftAmmoWeapon: MinimumRange, MaximumRange, CurrentAmmoType, CheckRecommendedForTarget(ContactClassification);
//     AimCheck limits: distance to the lead point between 5 % of the ammo's MaxRange (_trueMinRange) and its full range
//   MathHelpers.EstimateLeadPosition(shotPos, shotVel, targetPos, targetVel, targetAccel, out flightTime, positionAge)
//   TurretController.TargetWithinLimits(Vector3 worldPosition): elevation + traverse limits

using System.Collections.Generic;
using Game;
using Game.Sensors;
using Munitions;
using Ships;
using SmallCraft;
using SmallCraft.Components;
using SmallCraft.Components.Runtime;
using UnityEngine;
using Utility;

namespace BaltazarPD
{
    internal struct BaltazarPDCandidate
    {
        public ITrack Track;
        public ContactClassification Type;
        public Vector3 Position;
        public Vector3 Velocity;
    }

    internal struct BaltazarPDOption
    {
        public int Candidate;   // index into the flight's candidate list
        public int Band;        // 0 = most urgent
        public float Score;     // seconds to arrival (lower = sooner)
        public float Range;     // distance from this turret's craft (SPLIT: closest craft gets the target first)
        public Vector3 Lead;    // where this turret has to aim to hit it
    }

    // One turret for one tick.
    internal sealed class BaltazarPDTurretWork
    {
        public BaltazarPDCraft Marker;
        public RuntimeCraftAmmoWeapon Weapon;
        public ITrack Previous;                                   // what we gave it last tick (non-fallback only)
        public readonly List<BaltazarPDOption> Options = new List<BaltazarPDOption>();
        public ITrack Held;                                       // no clear shot at anything: aim at this, don't fire, covers nothing
        public ITrack Result;
        public bool Assigned;
    }

    internal static class BaltazarPDTargeting
    {
        // Wit's rule: Visual or better (Visual, Tracked, Locked), same for missiles and craft.
        internal const TrackingMode MinimumMode = TrackingMode.Visual;

        // A missile counts as "closing" on the defended point above this closing speed (world units / s).
        private const float ClosingThreshold = 1f;

        // A new target must arrive at least this much sooner (same band) before a turret switches. Stops flicker.
        private const float SwitchScoreFactor = 0.75f;

        // Score of a target that is not closing = this + distance (Classify), so it sorts after every closing one.
        private const float NotClosingScore = 100000f;

        internal static void CollectCandidates(SpacecraftGroup group, BaltazarPDSettings settings, List<BaltazarPDCandidate> output)
        {
            output.Clear();
            SensorContext context = group.Context;
            IPlayer owner = group.OwnedBy;
            if (context == null || owner == null) return;

            IReadOnlyList<ITrack> tracks = context.GetTrackList(false);
            if (tracks == null) return;
            for (int i = 0; i < tracks.Count; i++)
            {
                ITrack t = tracks[i];
                if (t == null || !t.IsValid || t.IsSuperseded) continue;
                if (t.Mode < MinimumMode) continue;
                ISensorTrackable tr = t.Trackable;
                if (tr == null || tr.IsDestroyed || tr.IsDecoy) continue;
                ContactClassification type = tr.ContactType;
                if (!settings.Allows(type)) continue;
                if (t.GetIFF(owner) != IFF.Enemy) continue;
                if (t.IsTrackTaboo(owner)) continue;
                output.Add(new BaltazarPDCandidate
                {
                    Track = t,
                    Type = type,
                    Position = t.KnownPosition,
                    Velocity = t.AbsoluteVelocity,
                });
            }
        }

        // Band for missiles on the "blue line": heading for the guarded ship but already past this craft.
        internal const int LastResortBand = 3;

        // GUARD missile rule (Wit, 2026-12-14, for accuracy). Call after Classify; may lower the priority (raise band).
        //   - closing on the shooting craft itself (head-on, "red line"): keep the band from Classify;
        //   - past the craft but still closing on the guarded ship ("blue line"): LastResortBand, used only when this
        //     turret has nothing else (RankForTurret drops it if any better option exists);
        //   - closing on neither: return false, never engaged.
        // Craft targets, SELF and AREA are not affected.
        internal static bool ApplyGuardMissileRule(BaltazarPDCandidate c, BaltazarPDZone effectiveZone,
            Vector3 shooterPosition, Vector3 shooterVelocity, ref int band)
        {
            if (effectiveZone != BaltazarPDZone.Guard || c.Type != ContactClassification.Missile) return true;
            Vector3 toShooter = shooterPosition - c.Position;
            float distance = toShooter.magnitude;
            if (distance < 0.001f) return true;
            float closing = Vector3.Dot(c.Velocity - shooterVelocity, toShooter / distance);
            if (closing > ClosingThreshold) return true;   // red line
            if (band == 0)                                  // band 0 in GUARD = closing on the guarded ship
            {
                band = LastResortBand;                      // blue line
                return true;
            }
            return false;
        }

        // TurretLock (pilot's C mark, Wit 2026-12-18): usable at all = valid, not superseded, exists, not ours or friendly.
        // Hand-marked, so the PD filters (Visual mode, MODE missiles/craft, zone radius) do not apply; ships are allowed.
        internal static bool TurretLockUsable(ITrack t, IPlayer owner)
        {
            if (t == null || !t.IsValid || t.IsSuperseded) return false;
            ISensorTrackable tr = t.Trackable;
            if (tr == null || tr.IsDestroyed) return false;
            if (owner != null)
            {
                IFF iff = t.GetIFF(owner);
                if (iff == IFF.Mine || iff == IFF.Friendly) return false;
            }
            return true;
        }

        // TurretLock per turret: in this weapon's min..max range, inside the turret's traverse/elevation limits, and
        // its current ammo is recommended against the target's type (so only anti-ship ammo takes a ship mark).
        internal static bool CanTakeTurretLock(RuntimeCraftAmmoWeapon w, TurretController turretControl, Vector3 craftPosition, ITrack t)
        {
            Vector3 pos = t.KnownPosition;
            if (!InGunRange(w, Vector3.Distance(craftPosition, LeadPoint(w, pos, t.AbsoluteVelocity, t.Age)))) return false;
            if (!w.CheckRecommendedForTarget(t.Trackable.ContactType)) return false;
            if (turretControl != null && !turretControl.TargetWithinLimits(pos)) return false;
            return true;
        }

        // Where the gun has to aim: vanilla's own lead maths (RuntimeCraftAmmoWeapon.AimCheck) from this weapon's muzzle.
        internal static Vector3 LeadPoint(RuntimeCraftAmmoWeapon w, Vector3 position, Vector3 velocity, float age)
        {
            IMunition ammo = w.CurrentAmmoType;
            CraftGunWeapon gun = BaltazarPDAccess.WeaponComponent(w);
            if (ammo == null || gun == null || gun.AimCheckFrom == null) return position;
            return MathHelpers.EstimateLeadPosition(gun.AimCheckFrom.position, ammo.FlightSpeed, position, velocity,
                Vector3.zero, out float _, age);
        }

        // Range test on the distance to the lead point, like vanilla's AimCheck (2026-12-26). The short limit is the
        // one the gun really has (5 % of the ammo's range); MinimumRange is the attack-run break-off distance (inspector
        // Min Range, 500 m by default) and made turrets drop missiles that got close. The far limit stays MaximumRange.
        internal static bool InGunRange(RuntimeCraftAmmoWeapon w, float leadDistance)
        {
            IMunition ammo = w.CurrentAmmoType;
            if (ammo == null) return false;
            return leadDistance >= Mathf.Min(w.MinimumRange, ammo.MaxRange * 0.05f) && leadDistance <= w.MaximumRange;
        }

        internal static bool InGunRange(RuntimeCraftAmmoWeapon w, Vector3 craftPosition, BaltazarPDCandidate c)
        {
            return InGunRange(w, Vector3.Distance(craftPosition, LeadPoint(w, c.Position, c.Velocity, c.Track.Age)));
        }

        // Fills work.Options with every candidate this turret may engage, best first.
        internal static void RankForTurret(
            BaltazarPDTurretWork work,
            TurretController turretControl,
            Vector3 craftPosition,
            Vector3 craftVelocity,
            List<BaltazarPDCandidate> candidates,
            BaltazarPDZone effectiveZone,
            Vector3 zoneCentre,
            float zoneRadius,
            Vector3 protectPosition,
            Vector3 protectVelocity)
        {
            work.Options.Clear();
            RuntimeCraftAmmoWeapon w = work.Weapon;
            work.Held = null;
            bool checkZone = !float.IsInfinity(zoneRadius);
            float zoneRadiusSqr = zoneRadius * zoneRadius;

            for (int i = 0; i < candidates.Count; i++)
            {
                BaltazarPDCandidate c = candidates[i];
                if (checkZone && (c.Position - zoneCentre).sqrMagnitude > zoneRadiusSqr) continue;

                if (!w.CheckRecommendedForTarget(c.Type)) continue;
                Vector3 lead = LeadPoint(w, c.Position, c.Velocity, c.Track.Age);
                if (!InGunRange(w, Vector3.Distance(craftPosition, lead))) continue;
                if (turretControl != null && !turretControl.TargetWithinLimits(lead)) continue;

                Classify(c, effectiveZone, protectPosition, protectVelocity, out int band, out float score);
                if (!ApplyGuardMissileRule(c, effectiveZone, craftPosition, craftVelocity, ref band)) continue;
                work.Options.Add(new BaltazarPDOption
                {
                    Candidate = i, Band = band, Score = score, Range = Vector3.Distance(craftPosition, c.Position), Lead = lead,
                });
            }
            work.Options.Sort(CompareOptions);

            // Line of fire (Wit, 2026-12-25: "switch target, else hold"): targets with a wingman, a friendly ship or an
            // obstacle in the way are not options, so they do not count as covered and another turret can take them. If
            // nothing is left, the turret keeps aiming at its last blocked target (else the most urgent) without firing.
            for (int o = 0, tested = 0; o < work.Options.Count; tested++)
            {
                if (!BaltazarPDLineOfFire.Blocked(w, work.Options[o].Lead, tested < BaltazarPDLineOfFire.MaxRaysPerTurret))
                {
                    o++;
                    continue;
                }
                ITrack track = candidates[work.Options[o].Candidate].Track;
                if (work.Held == null || track == work.Previous) work.Held = track;
                work.Options.RemoveAt(o);
            }
            if (work.Options.Count > 0) work.Held = null;

            // Blue-line missiles only when this turret has nothing better, so a spare turret doubles up on a head-on
            // missile (SPLIT) instead of chasing one that is already past.
            bool hasBetter = false;
            for (int o = 0; o < work.Options.Count; o++)
            {
                if (work.Options[o].Band < LastResortBand)
                {
                    hasBetter = true;
                    break;
                }
            }
            if (hasBetter)
            {
                for (int o = work.Options.Count - 1; o >= 0; o--)
                    if (work.Options[o].Band >= LastResortBand) work.Options.RemoveAt(o);
            }
        }

        // Urgency of one candidate: lower band first, then lower score (seconds to arrival). Shared by turret ranking
        // and PD facing (BaltazarPDFacing) so both agree on what "most urgent" means.
        internal static void Classify(BaltazarPDCandidate c, BaltazarPDZone effectiveZone, Vector3 protectPosition,
            Vector3 protectVelocity, out int band, out float score)
        {
            Vector3 toProtect = protectPosition - c.Position;
            float distance = toProtect.magnitude;
            float closing = distance > 0.001f ? Vector3.Dot(c.Velocity - protectVelocity, toProtect / distance) : 0f;

            if (effectiveZone == BaltazarPDZone.Area)
            {
                // AREA: missiles before craft, no threat weighting.
                band = c.Type == ContactClassification.Missile ? 0 : 1;
            }
            else
            {
                // GUARD / SELF: missiles closing on the defended point first, then craft, then other missiles.
                if (c.Type == ContactClassification.Missile)
                    band = closing > ClosingThreshold ? 0 : 2;
                else
                    band = 1;
            }

            score = closing > ClosingThreshold ? Mathf.Min(distance / closing, NotClosingScore - 1f) : NotClosingScore + distance;
        }

        private static int CompareOptions(BaltazarPDOption a, BaltazarPDOption b)
        {
            if (a.Band != b.Band) return a.Band.CompareTo(b.Band);
            return a.Score.CompareTo(b.Score);
        }

        private static bool ClearlyBetter(BaltazarPDOption candidate, BaltazarPDOption current)
        {
            return ClearlyBetter(candidate.Band, candidate.Score, current.Band, current.Score);
        }

        // The one "is it worth switching" rule, shared by turrets, PD facing and the POS AUTO station: a more urgent
        // band, or the same band and arriving at least 25 % sooner. Two targets that are both not closing are compared
        // by distance (25 % nearer).
        internal static bool ClearlyBetter(int band, float score, int currentBand, float currentScore)
        {
            if (band != currentBand) return band < currentBand;
            return score < Sticky(currentScore);
        }

        // The score another target has to beat before a turret leaves the one it has.
        private static float Sticky(float score)
        {
            return score >= NotClosingScore
                ? NotClosingScore + (score - NotClosingScore) * SwitchScoreFactor
                : score * SwitchScoreFactor;
        }

        private static int FindOption(BaltazarPDTurretWork work, List<BaltazarPDCandidate> candidates, ITrack track)
        {
            if (track == null) return -1;
            for (int i = 0; i < work.Options.Count; i++)
            {
                if (candidates[work.Options[i].Candidate].Track == track)
                    return i;
            }
            return -1;
        }

        // Decides work.Result for every turret of one flight.
        internal static void Assign(
            List<BaltazarPDTurretWork> turrets,
            List<BaltazarPDCandidate> candidates,
            BaltazarPDCoherence coherence,
            ITrack shareTarget,
            Dictionary<ITrack, int> counts)
        {
            counts.Clear();
            for (int i = 0; i < turrets.Count; i++)
            {
                turrets[i].Result = null;
                turrets[i].Assigned = false;
            }

            if (coherence == BaltazarPDCoherence.Focus)
            {
                for (int i = 0; i < turrets.Count; i++)
                {
                    BaltazarPDTurretWork t = turrets[i];
                    if (t.Options.Count == 0) continue;
                    BaltazarPDOption best = t.Options[0];
                    int keep = FindOption(t, candidates, t.Previous);
                    BaltazarPDOption chosen = keep >= 0 && !ClearlyBetter(best, t.Options[keep]) ? t.Options[keep] : best;
                    Give(t, candidates[chosen.Candidate].Track, counts);
                }
                return;
            }

            if (coherence == BaltazarPDCoherence.Share && shareTarget != null)
            {
                for (int i = 0; i < turrets.Count; i++)
                {
                    BaltazarPDTurretWork t = turrets[i];
                    if (FindOption(t, candidates, shareTarget) >= 0)
                        Give(t, shareTarget, counts);
                }
            }

            // SPLIT (and the SHARE leftovers): one turret on every target before any target gets two, and so on.
            AssignSplit(turrets, candidates, counts);
        }

        // ----------------------------------------------------------------- SPLIT (2026-12-25)
        //
        // Rounds: in round "cap" every target that has fewer than cap turrets may get one more. Inside a round targets
        // are served most urgent first. If all turrets that reach a target are already taken in this round, one of them
        // is moved to another target it can reach, when that frees it (augmenting path). So a turret that reaches X and Y
        // makes room when another one reaches only X, and no reachable target is left out while a turret doubles up.
        // Before 2026-12-25 turrets simply picked in list order and could leave Y uncovered.
        // Stickiness: a target some turret already shoots counts as 25 % more urgent (same factor as ClearlyBetter), and
        // a target goes to the turret that already has it when possible.

        private struct SplitTarget
        {
            public int Candidate;
            public int Band;
            public float Score;
        }

        private static readonly List<SplitTarget> _targets = new List<SplitTarget>();
        private static readonly List<int> _pick = new List<int>();       // per turret: candidate picked this round, -1 = free
        private static readonly List<bool> _visited = new List<bool>();  // per turret: already tried for this target
        private static readonly System.Comparison<SplitTarget> _byUrgency = (a, b) =>
            a.Band != b.Band ? a.Band.CompareTo(b.Band)
            : a.Score != b.Score ? a.Score.CompareTo(b.Score)
            : a.Candidate.CompareTo(b.Candidate);

        private static void AssignSplit(List<BaltazarPDTurretWork> turrets, List<BaltazarPDCandidate> candidates,
            Dictionary<ITrack, int> counts)
        {
            int remaining = 0;
            _pick.Clear();
            _visited.Clear();
            for (int i = 0; i < turrets.Count; i++)
            {
                _pick.Add(-1);
                _visited.Add(false);
                if (!turrets[i].Assigned && turrets[i].Options.Count > 0) remaining++;
            }
            if (remaining == 0) return;

            // Every target a free turret can reach, with the best urgency any of those turrets gives it.
            _targets.Clear();
            for (int c = 0; c < candidates.Count; c++)
            {
                SplitTarget target = new SplitTarget { Candidate = c, Band = int.MaxValue, Score = float.MaxValue };
                for (int i = 0; i < turrets.Count; i++)
                {
                    if (turrets[i].Assigned) continue;
                    int o = OptionFor(turrets[i], c);
                    if (o < 0) continue;
                    BaltazarPDOption option = turrets[i].Options[o];
                    float score = turrets[i].Previous == candidates[c].Track ? Sticky(option.Score) : option.Score;
                    if (option.Band < target.Band || (option.Band == target.Band && score < target.Score))
                    {
                        target.Band = option.Band;
                        target.Score = score;
                    }
                }
                if (target.Band != int.MaxValue) _targets.Add(target);
            }
            _targets.Sort(_byUrgency);

            for (int cap = 1; remaining > 0 && cap <= turrets.Count; cap++)
            {
                for (int t = 0; t < _targets.Count && remaining > 0; t++)
                {
                    int c = _targets[t].Candidate;
                    if (Count(counts, candidates[c].Track) >= cap) continue;
                    for (int i = 0; i < _visited.Count; i++) _visited[i] = false;
                    if (TryCover(c, turrets, candidates)) remaining--;
                }
                // Round done: these picks are final.
                for (int i = 0; i < turrets.Count; i++)
                {
                    if (_pick[i] < 0) continue;
                    Give(turrets[i], candidates[_pick[i]].Track, counts);
                    _pick[i] = -1;
                }
            }
        }

        // Find a turret for target c in this round. Free turrets first (the one already on it, then one without a target
        // worth keeping, then any; the closest craft wins a tie, Wit 2026-12-25); else move a turret picked this round to another target of its own.
        private static bool TryCover(int c, List<BaltazarPDTurretWork> turrets, List<BaltazarPDCandidate> candidates)
        {
            int chosen = -1, chosenRank = -1;
            float chosenRange = float.MaxValue;
            for (int i = 0; i < turrets.Count; i++)
            {
                BaltazarPDTurretWork w = turrets[i];
                if (w.Assigned || _pick[i] >= 0) continue;
                int o = OptionFor(w, c);
                if (o < 0) continue;
                float range = w.Options[o].Range;
                int rank = w.Previous == candidates[c].Track ? 2 : FindOption(w, candidates, w.Previous) < 0 ? 1 : 0;
                if (rank > chosenRank || (rank == chosenRank && range < chosenRange))
                {
                    chosen = i;
                    chosenRank = rank;
                    chosenRange = range;
                }
            }
            if (chosen >= 0)
            {
                _pick[chosen] = c;
                return true;
            }

            for (int i = 0; i < turrets.Count; i++)
            {
                if (_pick[i] < 0 || _visited[i] || OptionFor(turrets[i], c) < 0) continue;
                _visited[i] = true;
                if (TryCover(_pick[i], turrets, candidates))   // its old target found another turret
                {
                    _pick[i] = c;
                    return true;
                }
            }
            return false;
        }

        private static int OptionFor(BaltazarPDTurretWork work, int candidate)
        {
            for (int o = 0; o < work.Options.Count; o++)
                if (work.Options[o].Candidate == candidate) return o;
            return -1;
        }

        private static int Count(Dictionary<ITrack, int> counts, ITrack track)
        {
            return track != null && counts.TryGetValue(track, out int n) ? n : 0;
        }

        private static void Give(BaltazarPDTurretWork t, ITrack track, Dictionary<ITrack, int> counts)
        {
            t.Result = track;
            t.Assigned = true;
            counts[track] = Count(counts, track) + 1;
        }
    }
}
