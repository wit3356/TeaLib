// BaltazarPDFacing - PD facing for marked SKIFFS in close PD guard mode (panel row GRD). Server only.
//
// Problem: turret arcs. A skiff's turrets each cover only part of the sky (TurretController elevation limits and
// optional traverse limits), and vanilla decides the skiff's facing without looking at our PD targets, so often only
// one turret can reach the threat.
//
// What this does, every director tick (Wit, 2026-12-14: "face outward on idle but then rotate to threat"):
//   Threat in reach: pick the most urgent PD threat this craft can reach by range (same urgency as turret ranking,
//     BaltazarPDTargeting.Classify plus the GUARD missile rule; threats the closest skiff owns first, see PickThreat) and find where in the craft's own frame that threat
//     should sit so the most turrets can reach it.
//   Nothing in reach (or no turret could reach it at any facing): find the craft's best turret side (the spot in its
//     own frame most turrets reach) and point that side straight away from the guarded ship's centre, so the
//     turrets already face where threats come from.
// Two panel rows pick which of these run (Wit, 2026-12-14):
//   TURN YES (default) / NO: whether the threat facing runs at all. NO = the craft keeps its quiet facing in combat.
//   ROT OUT (default) / HDG / MOV: the quiet facing. OUT = best turret side away from the ship (above). HDG = nose and
//     top point the same way as the guarded ship's (ShipController.Trans.rotation, the ship's real orientation,
//     known to the server without sensors; not where the ship is turning to). MOV (Wit, 2026-12-15, replaces OUTL) =
//     nose along the guarded ship's movement (ShipController.Velocity, the ship rigidbody's velocity, server side);
//     when the ship stops, the last direction it moved in is kept. Before the ship has moved at all: its heading.
// The BaseCraftMovement.FaceDirection prefix (BaltazarPDPatches) then turns the craft that way, at vanilla turn
// rate. Only the facing changes, never the path.
//
// Verified in the decompile (ClaudeCode\Nebulous):
//   SkiffMovement: thrust and facing are separate. StrafeToPoint / OrbitPointInternal call
//     ThrustTowards(thrustVector, ..., maxOffAngleThrust: null) and, separately,
//     FaceDirection(heading, up, EffectiveTurnRate(_turnRate)). With no off-angle limit, the thrust direction does not
//     depend on where the skiff points, so changing the facing leaves the path as vanilla made it.
//   BaseCraftMovement.FaceDirection(Vector3 targetDirection, Vector3 up, float turnRate) (protected) rotates
//     transform.rotation with Quaternion.RotateTowards(..., LookRotation(targetDirection, up), turnRate * dt).
//   While the close station holds, SpacecraftGroup.NavigateHoldPosition -> SkiffMovement.IdleMovement(point, true)
//     -> StrafeToPoint(..., heading: transform.forward, ...), which calls FaceDirection every step (SkiffMovement
//     line 125). Vanilla just keeps the current facing there; the prefix swaps in the outward or threat facing.
//   Spacecraft.FlyingState: Stored, Landed, TakingOff, TakeoffFlyout, Landing, Flying, EvadeThreat. Landing approach
//     (Spacecraft line ~3038) and evasion also end up in FaceDirection, so facing only runs in state Flying.
//   TurretController.TargetWithinLimits(Vector3 worldPosition): elevation limits (_minElevation/_maxElevation) and
//     traverse limits, measured in the turret mount's own transform (the mount does not rotate, only _body/_barrel).
//   Rotation reaches clients through the craft's vanilla transform sync (SplineNetworkTransform snapshots carry
//     transform.rotation; Spacecraft also handles a Mirror NetworkTransform). We only change the server's rotation
//     target, so clients see it the same way they see vanilla turning.
//
// Only in close PD guard mode (Wit, 2026-12-14): the flight is guarding a ship with GRD set and MODE not OFF, and the
// craft is within the guard leash (BaltazarPDGuardStation.FacingAllowed).
//
// Not used (vanilla facing stays): any other order or GRD OFF, fighters and other non-skiff movement (they fly where
// they point), attack runs (AttackTarget set: nose guns need vanilla aim), landing, take-off, evasion, MODE OFF.

using System.Collections.Generic;
using Game.Sensors;
using Game.Units;
using Ships;
using SmallCraft;
using SmallCraft.Components;
using SmallCraft.Components.Runtime;
using UnityEngine;

namespace BaltazarPD
{
    internal static class BaltazarPDFacing
    {
        // Candidate spots for the threat in the craft's own frame (even spread over a sphere, about 12 degrees apart).
        // 256 (Wit, 2026-12-15, was 64 at ~25 degrees, which left OUT up to ~12 degrees off). Cost per craft per
        // 0.25 s director tick: 256 x usable turrets TurretController.TargetWithinLimits calls (one
        // InverseTransformPoint and a few angles each), server only.
        private static readonly Vector3[] _directions = BuildDirections(256);

        // The director refreshes facing every 0.25 s; a pick older than this is ignored (e.g. the flight left the tick).
        private const float StaleAfter = 1f;

        // Outward facing: how far out (world units, 1 km) the test points sit when looking for the best turret side.
        // The arcs are angles, so any distance well past the craft's own size gives the same answer.
        private const float OutwardTestDistance = 100f;

        // Per-direction turret counts for the outward pick (reused, no garbage).
        private static readonly int[] _outwardCounts = new int[_directions.Length];

        private struct UsableTurret
        {
            public RuntimeCraftAmmoWeapon Weapon;
            public TurretController Control;
            public bool CanReachThreat;   // range + ammo recommendation for the chosen threat (arcs tested later)
        }

        private static readonly List<UsableTurret> _turrets = new List<UsableTurret>();

        // ROT MOV: below this speed (world units/s, 2 m/s) the ship counts as stopped and the last direction is kept.
        private const float ShipMovingSpeed = 0.2f;

        // Called by the director for every marked craft of an active flight (MODE not OFF, flight not landing).
        // Threat in reach: turn so the most turrets reach it. Nothing in reach: turn the best turret side away from
        // the guarded ship (Wit, 2026-12-14: "face outward on idle but then rotate to threat").
        internal static void UpdateCraft(
            BaltazarPDCraft marker,
            BaltazarPDSettings settings,
            bool craftActive,
            List<BaltazarPDCandidate> candidates,
            BaltazarPDZone effectiveZone,
            Vector3 zoneCentre,
            float zoneRadius,
            Vector3 protectPosition,
            Vector3 protectVelocity)
        {
            // The threat faced last tick (null if it was a quiet facing or is stale), kept unless another is clearly
            // more urgent (2026-12-25), so two similar threats do not flip the facing every tick.
            ITrack previousThreat = Time.time - marker.FaceSetTime <= StaleAfter ? marker.FaceTrack : null;
            marker.ClearFacing();
            if (!craftActive) return;

            Spacecraft craft = marker.Craft;
            if (craft == null) return;
            if (!(craft.Movement is SkiffMovement))
            {
                return;
            }
            if (!BaltazarPDGuardStation.FacingAllowed(craft))   // close PD guard mode only
            {
                return;
            }
            if (craft.FlyingState != Spacecraft.FlightState.Flying) return;
            if (craft.AttackTarget != null) return;

            IReadOnlyList<ICraftWeapon> weapons = craft.Weapons;
            if (weapons == null) return;

            _turrets.Clear();
            for (int w = 0; w < weapons.Count; w++)
            {
                RuntimeCraftAmmoWeapon weapon = weapons[w] as RuntimeCraftAmmoWeapon;
                if (!BaltazarPDAccess.IsTurret(weapon, out CraftGunTurretWeapon turret)) continue;
                if (weapon.Empty || !BaltazarPDAccess.TurretAllowed(craft, weapon)) continue;
                _turrets.Add(new UsableTurret { Weapon = weapon, Control = BaltazarPDAccess.TurretControl(turret) });
            }
            // Threat facing needs usable turrets (non-empty, not switched off by hand). HDG, MOV and OUT do not
            // (Wit, 2026-12-15: they work without ammo, like the rest of the skiff close guard).
            if (settings.Turn == BaltazarPDTurn.Yes && _turrets.Count > 0 &&
                TryFaceThreat(marker, craft, candidates, effectiveZone, zoneCentre, zoneRadius, protectPosition,
                    protectVelocity, previousThreat))
            {
                return;
            }

            if (settings.Rotate == BaltazarPDRotate.Heading)
            {
                // ROT HDG: copy the guarded ship's heading (read per physics step in TryGetFacing).
                marker.FaceTrack = null;
                marker.FaceOutward = false;
                marker.FaceHeading = true;
                marker.FaceMovement = false;
                marker.FaceSetTime = Time.time;
                return;
            }

            if (settings.Rotate == BaltazarPDRotate.Movement)
            {
                // ROT MOV (Wit, 2026-12-15): point along the guarded ship's movement (read per physics step in
                // TryGetFacing, which also remembers the last direction while the ship is stopped).
                marker.FaceTrack = null;
                marker.FaceOutward = false;
                marker.FaceHeading = false;
                marker.FaceMovement = true;
                marker.FaceSetTime = Time.time;
                return;
            }

            if (_turrets.Count == 0)
            {
                // ROT OUT with no usable turret (Wit, 2026-12-15): the nose points straight away from the guarded
                // ship; OutwardWithNose then rolls the craft so its top lines up with the ship's up.
                marker.FaceTrack = null;
                marker.FaceOutward = true;
                marker.FaceHeading = false;
                marker.FaceMovement = false;
                marker.FaceLocalDirection = Vector3.forward;
                marker.FaceSetTime = Time.time;
                return;
            }

            PickOutward(marker, craft);
        }

        // ----------------------------------------------------------------- sharing threats between skiffs
        //
        // Wit, 2026-12-25: each skiff reacts on its own, and the closest skiff takes the threat. Urgency is measured to
        // the guarded ship, so without this every skiff of a flight picked the same threat. Now a threat belongs to the
        // closest skiff that can engage it (range, ammo, zone, GUARD missile rule; arcs are what turning is for). Each
        // skiff turns to the most urgent threat of its own; a skiff with none of its own helps with the most urgent
        // threat it can engage, so a single threat still gets every gun.

        // One skiff that can be turned to threats this tick.
        private sealed class Responder
        {
            public Spacecraft Craft;
            public Vector3 Position;
            public Vector3 Velocity;
            public Vector3 ZoneCentre;
            public ITrack Facing;      // threat it faced last tick
            public readonly List<RuntimeCraftAmmoWeapon> Weapons = new List<RuntimeCraftAmmoWeapon>();
        }

        private static readonly List<Responder> _responders = new List<Responder>();
        private static readonly List<Responder> _responderPool = new List<Responder>();

        // The skiff already facing a threat keeps it until another skiff is clearly closer (20 %), so two skiffs at
        // about the same distance do not swap it every tick.
        private const float KeepThreatDistanceFactor = 0.8f;

        // Director, once per flight and tick, before UpdateCraft runs for its craft.
        internal static void BeginFlight(List<BaltazarPDCraft> markers, BaltazarPDSettings settings,
            BaltazarPDZone effectiveZone, Vector3 sharedZoneCentre)
        {
            for (int i = 0; i < _responders.Count; i++)
            {
                _responders[i].Craft = null;
                _responders[i].Facing = null;
                _responders[i].Weapons.Clear();
                _responderPool.Add(_responders[i]);
            }
            _responders.Clear();
            if (settings.Turn != BaltazarPDTurn.Yes) return;

            for (int i = 0; i < markers.Count; i++)
            {
                BaltazarPDCraft marker = markers[i];
                Spacecraft craft = marker.Craft;
                // Same conditions as UpdateCraft / TryGetFacing: only craft BaltazarPD really turns may own a threat.
                if (craft == null || craft.IsDead || !craft.IsFlying || craft.LandingClearance != null) continue;
                if (!(craft.Movement is SkiffMovement) || craft.FlyingState != Spacecraft.FlightState.Flying) continue;
                if (craft.AttackTarget != null || BaltazarPDPilot.IsPiloted(craft)) continue;
                if (!BaltazarPDGuardStation.FacingAllowed(craft)) continue;
                IReadOnlyList<ICraftWeapon> weapons = craft.Weapons;
                if (weapons == null) continue;

                Responder r;
                if (_responderPool.Count > 0)
                {
                    r = _responderPool[_responderPool.Count - 1];
                    _responderPool.RemoveAt(_responderPool.Count - 1);
                }
                else r = new Responder();
                r.Craft = craft;
                r.Position = craft.Position;
                r.Velocity = craft.Velocity;
                r.ZoneCentre = effectiveZone == BaltazarPDZone.Self ? craft.Position : sharedZoneCentre;
                r.Facing = Time.time - marker.FaceSetTime <= StaleAfter ? marker.FaceTrack : null;
                for (int w = 0; w < weapons.Count; w++)
                {
                    RuntimeCraftAmmoWeapon weapon = weapons[w] as RuntimeCraftAmmoWeapon;
                    if (!BaltazarPDAccess.IsTurret(weapon, out _)) continue;
                    if (weapon.Empty || !BaltazarPDAccess.TurretAllowed(craft, weapon)) continue;
                    r.Weapons.Add(weapon);
                }
                _responders.Add(r);   // without usable turrets CanEngage is false, so it never owns a threat
            }
        }

        // Index of the threat this craft should turn to, -1 = none it can engage.
        private static int PickThreat(Spacecraft craft, Vector3 craftPos, Vector3 craftVelocity,
            List<BaltazarPDCandidate> candidates, BaltazarPDZone effectiveZone, Vector3 zoneCentre, float zoneRadius,
            Vector3 protectPosition, Vector3 protectVelocity, ITrack previousThreat)
        {
            Responder self = null;
            for (int i = 0; i < _responders.Count; i++)
                if (ReferenceEquals(_responders[i].Craft, craft)) self = _responders[i];
            if (self == null) return -1;

            int bestIndex = -1, bestBand = 0, keepIndex = -1, keepBand = 0;
            float bestScore = 0f, keepScore = 0f;
            bool bestOwned = false, keepOwned = false;
            for (int i = 0; i < candidates.Count; i++)
            {
                BaltazarPDCandidate c = candidates[i];
                BaltazarPDTargeting.Classify(c, effectiveZone, protectPosition, protectVelocity, out int band, out float score);
                int rawBand = band;   // before the GUARD missile rule, which depends on the skiff
                if (!CanEngage(self, c, effectiveZone, zoneRadius, ref band)) continue;
                // A missile already past this skiff (last resort) is not its own to answer: poor shot from behind.
                bool owned = band < BaltazarPDTargeting.LastResortBand && IsClosest(self, c, rawBand, effectiveZone, zoneRadius);
                if (previousThreat != null && c.Track == previousThreat)
                {
                    keepIndex = i;
                    keepBand = band;
                    keepScore = score;
                    keepOwned = owned;
                }
                bool better = bestIndex < 0
                    || (owned != bestOwned ? owned : band != bestBand ? band < bestBand : score < bestScore);
                if (better)
                {
                    bestIndex = i;
                    bestBand = band;
                    bestScore = score;
                    bestOwned = owned;
                }
            }
            // Keep last tick's threat unless another is clearly more urgent, or this craft now has one of its own.
            if (keepIndex >= 0 && keepOwned == bestOwned
                && !BaltazarPDTargeting.ClearlyBetter(bestBand, bestScore, keepBand, keepScore))
                return keepIndex;
            return bestIndex;
        }

        // Could this skiff engage the threat if it turned? Range and ammo of any usable turret, zone, GUARD missile rule.
        private static bool CanEngage(Responder r, BaltazarPDCandidate c, BaltazarPDZone effectiveZone, float zoneRadius, ref int band)
        {
            if (!float.IsInfinity(zoneRadius) && (c.Position - r.ZoneCentre).sqrMagnitude > zoneRadius * zoneRadius) return false;
            bool reach = false;
            for (int w = 0; w < r.Weapons.Count && !reach; w++)
            {
                RuntimeCraftAmmoWeapon weapon = r.Weapons[w];
                reach = weapon.CheckRecommendedForTarget(c.Type) && BaltazarPDTargeting.InGunRange(weapon, r.Position, c);
            }
            return reach && BaltazarPDTargeting.ApplyGuardMissileRule(c, effectiveZone, r.Position, r.Velocity, ref band);
        }

        private static float OwnerDistance(Responder r, BaltazarPDCandidate c)
        {
            float d = Vector3.Distance(r.Position, c.Position);
            return r.Facing != null && r.Facing == c.Track ? d * KeepThreatDistanceFactor : d;
        }

        private static bool IsClosest(Responder self, BaltazarPDCandidate c, int rawBand, BaltazarPDZone effectiveZone, float zoneRadius)
        {
            float mine = OwnerDistance(self, c);
            bool before = true;   // responders listed before self win an exact tie, so there is always one owner
            for (int i = 0; i < _responders.Count; i++)
            {
                Responder o = _responders[i];
                if (ReferenceEquals(o, self))
                {
                    before = false;
                    continue;
                }
                float d = OwnerDistance(o, c);
                if (d > mine || (d == mine && !before)) continue;
                int band = rawBand;
                if (CanEngage(o, c, effectiveZone, zoneRadius, ref band) && band < BaltazarPDTargeting.LastResortBand) return false;
            }
            return true;
        }

        // Threat facing. Returns false when no threat is in reach or no turret could reach it at any facing, so the
        // caller falls back to outward facing.
        private static bool TryFaceThreat(
            BaltazarPDCraft marker,
            Spacecraft craft,
            List<BaltazarPDCandidate> candidates,
            BaltazarPDZone effectiveZone,
            Vector3 zoneCentre,
            float zoneRadius,
            Vector3 protectPosition,
            Vector3 protectVelocity,
            ITrack previousThreat)
        {
            if (candidates.Count == 0) return false;

            // 1. The threat this craft answers.
            Vector3 craftPos = craft.Position;
            int bestIndex = PickThreat(craft, craftPos, craft.Velocity, candidates, effectiveZone, zoneCentre, zoneRadius,
                protectPosition, protectVelocity, previousThreat);
            if (bestIndex < 0) return false;

            BaltazarPDCandidate threat = candidates[bestIndex];
            Vector3 toThreat = threat.Position - craftPos;
            float distance = toThreat.magnitude;
            if (distance < 0.01f) return false;

            for (int t = 0; t < _turrets.Count; t++)
            {
                UsableTurret u = _turrets[t];
                RuntimeCraftAmmoWeapon w = u.Weapon;
                u.CanReachThreat = w.CheckRecommendedForTarget(threat.Type) && BaltazarPDTargeting.InGunRange(w, craftPos, threat);
                _turrets[t] = u;
            }

            // 2. Where in the craft's frame should the threat sit? Start from where it is now; a spot only wins if
            //    more turrets reach it, ties go to the smallest turn. So a craft that is already well placed holds.
            Quaternion rotation = craft.transform.rotation;
            Vector3 currentLocal = Quaternion.Inverse(rotation) * (toThreat / distance);
            Vector3 bestLocal = currentLocal;
            int bestCount = CountReaching(craftPos, rotation, currentLocal, distance);
            float bestAngle = 0f;
            for (int d = 0; d < _directions.Length; d++)
            {
                Vector3 local = _directions[d];
                int count = CountReaching(craftPos, rotation, local, distance);
                if (count < bestCount) continue;
                float angle = Vector3.Angle(currentLocal, local);
                if (count > bestCount || angle < bestAngle)
                {
                    bestCount = count;
                    bestLocal = local;
                    bestAngle = angle;
                }
            }
            if (bestCount == 0) return false;

            marker.FaceTrack = threat.Track;
            marker.FaceOutward = false;
            marker.FaceHeading = false;
            marker.FaceMovement = false;
            marker.FaceLocalDirection = bestLocal;
            marker.FaceSetTime = Time.time;
            return true;
        }

        // Outward facing: find the craft's best turret side (the spot in its own frame that the most turrets reach,
        // all usable turrets counted, range and ammo ignored) and mark it to be turned away from the guarded ship.
        // Several spots usually tie (the overlap of the arcs), so take the tied spot nearest their average: the middle
        // of the shared coverage. The answer depends only on the turret layout, so it does not flicker tick to tick.
        // If every spot ties (turrets cover the whole sky) there is no best side and vanilla facing stays.
        private static void PickOutward(BaltazarPDCraft marker, Spacecraft craft)
        {
            for (int t = 0; t < _turrets.Count; t++)
            {
                UsableTurret u = _turrets[t];
                u.CanReachThreat = true;
                _turrets[t] = u;
            }

            Vector3 craftPos = craft.Position;
            Quaternion rotation = craft.transform.rotation;
            int bestCount = 0;
            for (int d = 0; d < _directions.Length; d++)
            {
                int count = CountReaching(craftPos, rotation, _directions[d], OutwardTestDistance);
                _outwardCounts[d] = count;
                if (count > bestCount) bestCount = count;
            }
            if (bestCount == 0) return;

            Vector3 sum = Vector3.zero;
            for (int d = 0; d < _directions.Length; d++)
                if (_outwardCounts[d] == bestCount) sum += _directions[d];
            if (sum.sqrMagnitude < 0.01f) return;   // no preferred side

            Vector3 bestLocal = Vector3.zero;
            float bestDot = float.MinValue;
            for (int d = 0; d < _directions.Length; d++)
            {
                if (_outwardCounts[d] != bestCount) continue;
                float dot = Vector3.Dot(_directions[d], sum);
                if (dot > bestDot)
                {
                    bestDot = dot;
                    bestLocal = _directions[d];
                }
            }

            marker.FaceTrack = null;
            marker.FaceOutward = true;
            marker.FaceHeading = false;
            marker.FaceMovement = false;
            marker.FaceLocalDirection = bestLocal;
            marker.FaceSetTime = Time.time;
        }

        // Called from the BaseCraftMovement.FaceDirection prefix (server, every physics step while facing is active).
        // Returns false to leave vanilla's facing alone.
        internal static bool TryGetFacing(BaltazarPDCraft marker, Transform craftTransform, out Vector3 forward, out Vector3 up)
        {
            forward = Vector3.zero;
            up = Vector3.up;
            if (Time.time - marker.FaceSetTime > StaleAfter) return false;   // director stopped refreshing it

            Spacecraft craft = marker.Craft;
            if (craft == null || craft.IsDead) return false;
            // Conditions that can change between director ticks: hand back to vanilla at once.
            if (craft.FlyingState != Spacecraft.FlightState.Flying || craft.AttackTarget != null) return false;
            if (!BaltazarPDGuardStation.FacingAllowed(craft)) return false;   // new order, GRD OFF, or left the leash

            Vector3 craftPos = craftTransform.position;
            Vector3 wantedDirection;
            ITrack track = marker.FaceTrack;
            if (track != null)
            {
                // Threat facing: the chosen spot of the craft's frame points at the threat.
                if (!track.IsValid || track.IsSuperseded) return false;
                wantedDirection = track.KnownPosition - craftPos;
            }
            else if (marker.FaceOutward)
            {
                // Outward facing: the best turret side points straight away from the guarded ship's centre, and the
                // nose turns as close to the ship's heading as that allows (Wit, 2026-12-15: before, only the side was
                // pinned and the nose sat anywhere around it, different per craft).
                if (!BaltazarPDGuardStation.TryGetCloseGuard(craft.Group, out ShipController ship, out _)) return false;
                Vector3 outward = craftPos - ship.Position;
                if (outward.sqrMagnitude < 0.0001f) return false;
                Transform shipTransform = ship.Trans;
                Quaternion outwardRotation = OutwardWithNose(craftTransform.rotation, marker.FaceLocalDirection,
                    outward.normalized, shipTransform.forward, shipTransform.up);
                forward = outwardRotation * Vector3.forward;
                up = outwardRotation * Vector3.up;
                return true;
            }
            else if (marker.FaceHeading)
            {
                // Ship heading: nose and top match the guarded ship's.
                if (!BaltazarPDGuardStation.TryGetCloseGuard(craft.Group, out ShipController ship, out _)) return false;
                Transform shipTransform = ship.Trans;
                forward = shipTransform.forward;
                up = shipTransform.up;
                return true;
            }
            else if (marker.FaceMovement)
            {
                // Ship movement: nose along the guarded ship's velocity; while it is stopped, the last direction it
                // moved in (kept per craft, reset when the guarded ship changes). Never moved yet: the ship's heading.
                if (!BaltazarPDGuardStation.TryGetCloseGuard(craft.Group, out ShipController ship, out _)) return false;
                if (!ReferenceEquals(marker.LastShipMoveShip, ship))
                {
                    marker.LastShipMoveShip = ship;
                    marker.LastShipMoveDirection = Vector3.zero;
                }
                Vector3 velocity = ship.Velocity;
                if (velocity.sqrMagnitude > ShipMovingSpeed * ShipMovingSpeed)
                    marker.LastShipMoveDirection = velocity.normalized;
                Transform shipTransform = ship.Trans;
                forward = marker.LastShipMoveDirection.sqrMagnitude > 0.5f ? marker.LastShipMoveDirection : shipTransform.forward;
                up = shipTransform.up;
                if (Mathf.Abs(Vector3.Dot(forward, up)) > 0.99f) up = shipTransform.forward;   // moving straight up/down
                return true;
            }
            else
            {
                return false;
            }
            if (wantedDirection.sqrMagnitude < 0.0001f) return false;

            // Smallest rotation that moves the chosen spot of the craft's frame onto the wanted direction.
            Quaternion rotation = craftTransform.rotation;
            Quaternion wanted = Quaternion.FromToRotation(rotation * marker.FaceLocalDirection, wantedDirection.normalized) * rotation;
            forward = wanted * Vector3.forward;
            up = wanted * Vector3.up;
            return true;
        }

        // ROT OUT rotation: the craft's local spot `local` points along `outward`, and the craft is twisted around that
        // axis so its nose lies as close as possible to the ship's heading (`shipForward`). If the heading is along the
        // outward axis (no twist can help), the ship's up is used instead; if the spot is the nose itself (or its back),
        // the twist only rolls the craft, and the craft's top is then brought as close as possible to the ship's up.
        private static Quaternion OutwardWithNose(Quaternion current, Vector3 local, Vector3 outward, Vector3 shipForward, Vector3 shipUp)
        {
            // Any rotation that puts the spot on the outward axis (smallest turn from now).
            Quaternion r0 = Quaternion.FromToRotation(current * local, outward) * current;

            Vector3 craftRef = r0 * Vector3.forward;
            Vector3 target = shipForward;
            if (Mathf.Abs(Vector3.Dot(local.normalized, Vector3.forward)) > 0.98f)
            {
                craftRef = r0 * Vector3.up;   // spot is the nose: only roll is free, line the top up with the ship's
                target = shipUp;
            }
            else if (Mathf.Abs(Vector3.Dot(shipForward, outward)) > 0.98f)
            {
                target = shipUp;              // ship heading is along the outward axis: use its up instead
            }

            Vector3 a = Vector3.ProjectOnPlane(craftRef, outward);
            Vector3 b = Vector3.ProjectOnPlane(target, outward);
            if (a.sqrMagnitude < 0.0001f || b.sqrMagnitude < 0.0001f) return r0;
            float twist = Vector3.SignedAngle(a, b, outward);
            return Quaternion.AngleAxis(twist, outward) * r0;
        }

        // How many turrets could reach the threat if the craft were turned so the threat sat at localDirection.
        // The turret mounts are rigid on the craft, so testing the point that sits at localDirection NOW gives the
        // same answer as turning the craft and testing the real threat.
        private static int CountReaching(Vector3 craftPos, Quaternion rotation, Vector3 localDirection, float distance)
        {
            Vector3 point = craftPos + rotation * localDirection * distance;
            int count = 0;
            for (int t = 0; t < _turrets.Count; t++)
            {
                UsableTurret u = _turrets[t];
                if (!u.CanReachThreat) continue;
                if (u.Control == null || u.Control.TargetWithinLimits(point))
                    count++;
            }
            return count;
        }

        private static Vector3[] BuildDirections(int n)
        {
            Vector3[] dirs = new Vector3[n];
            float golden = Mathf.PI * (3f - Mathf.Sqrt(5f));
            for (int i = 0; i < n; i++)
            {
                float y = 1f - (i + 0.5f) * 2f / n;
                float r = Mathf.Sqrt(1f - y * y);
                float a = golden * i;
                dirs[i] = new Vector3(Mathf.Cos(a) * r, y, Mathf.Sin(a) * r);
            }
            return dirs;
        }
    }
}
