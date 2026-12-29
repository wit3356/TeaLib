// BaltazarPDGuardStation - close PD guard mode (panel row GRD). Server only.
//
// Problem: vanilla guard is built for fighters, not for close PD. GuardShipTask keeps the flight 750-1250 m from the
// guarded ship (interpose only toward enemy SHIPS, else a 1000 m orbit), and every second
// SpacecraftGroup.CheckStanceActions sends it after any missile or craft within 4 km of the ship.
//
// Close mode is on while ALL of these hold (TryGetCloseGuard):
//   - the flight's current order is a GuardShipTask (guarding a ship, not a craft);
//   - the flight LEAD is a marked craft (BaltazarPDCraft), and so is every other living craft in the flight
//     (2026-12-25: close mode flies the whole flight, so a mixed flight keeps vanilla guard; unmarked craft are never
//     placed, speed-capped or kept from chasing by BaltazarPD);
//   - GRD is not OFF and MODE is not OFF (hold fire = no PD = vanilla guard).
// Any order the player gives (attack, move, land, ...) replaces the guard order, so close mode ends at once.
//
// Skiff flights and other flights (Wit, 2026-12-15) share the station; they differ in what happens around it:
//   - Skiffs (lead has SkiffMovement): hover on the spot. No auto-chase (CheckStanceActions skipped), no
//     counterattack (HandleMemberAttacked skipped), PD facing (BaltazarPDFacing, ROT/TURN).
//   - Other craft (fighters etc.): they fly where they point, so no forced facing. Vanilla's own idle movement around
//     the spot (FighterMovement.IdleMovement orbits the point). Vanilla guard chase stays: CheckStanceGuarding starts an
//     AttackTargetTask with returnToGuard = the ship; when it ends, vanilla gives a NEW GuardShipTask for the same
//     ship (AttackTargetTask.CompleteInternal). The spot is kept across that chase (GuardChaseKeepsSpot), so the flight
//     flies back to its old post: beyond the leash vanilla's own fly-back, then the station.
//
// In close mode:
//   - Station: the lead holds GRD metres outside the ship's hull (ShipController.BoundingRadius + gap).
//     POS MAN (default, Wit 2026-12-14): on the side where the lead was when the guard order started (nearest
//     point on that ring), kept in the ship's own frame so it turns with the ship. Move the flight first to pick
//     the side. POS AUTO: on the side of the most urgent threat to the ship (same urgency as turret ranking, any
//     distance so the flight moves early; missiles not heading at the ship are ignored), back to the MAN spot
//     when nothing is coming. Further than 125 units (1250 m) from the ship (or station + 250 m for a ship so big
//     the station is past that), vanilla's own fly-back runs.
//   - Wingmen (Wit 2026-12-14/15), instead of vanilla formation, at the same distance from the ship:
//     LAYOUT RING: on a ring around the ship through the lead's spot (around the ship's up axis), alternating
//       left/right of the lead.
//     LAYOUT SPHERE: on the sphere around the ship, in circles around the lead's spot (first circle one gap away
//       from the lead, as many craft as fit with that gap, then the next circle).
//     SPACING 50/100/250 m = gap between neighbours; EVEN = the whole flight spread evenly around the ring or over the
//       sphere (the lead's spot is one of the even spots). A fixed gap that would not fit becomes EVEN.
//   - Speed (Wit 2026-12-15): keep up with the ship, and catch up at up to 1.5x its speed when behind. The flight
//     mode is picked so its speed limit covers that (Idle, else Cruise; never Combat, which is afterburner), and each craft's speed is
//     capped at max(Idle speed, 1.5x ship speed) after vanilla's own move. Vanilla's near branch sets Idle, whose
//     limit (e.g. 22 for the skiff) is below a moving ship's speed: that was why skiffs fell behind.
//   - PD facing (BaltazarPDFacing) runs only for skiffs in close mode, and only within that leash.
//
// Verified in the decompile (ClaudeCode\Nebulous):
//   Game.Orders.CraftTasks.GuardShipTask : CraftOrderTask
//     private SpacecraftGroup _group; public override ICraftGuardTarget GuardTarget => _target (ShipController);
//     public override void FixedUpdate(): distance(target, craft) > 125 -> FlightMode Cruise + NavigatePathfindToTarget;
//     else DiscardPathfindingRoute, FlightMode Idle, NavigateOrbitPoint (orbit 100 / interpose 75 or 125 units).
//   CraftOrderTask: public virtual ICraftGuardTarget GuardTarget (null by default). AttackTargetTask overrides it with
//     _returnToGuard; CompleteInternal (server, not cancelled) then runs new GuardShipTask(..., ship, false).
//   SpacecraftGroup.FixedUpdate: calls _currentOrder.FixedUpdate() only when isServer; CheckStanceActions every 1 s
//     (server). CheckStanceGuarding -> new AttackTargetTask(OwnedBy, this, target, GuardingUnit).ExecuteServer().
//     public OrderTask Network_currentOrder; public Spacecraft LeadCraft; FlightMode setter (server; sets every member
//     that is not IndependentMovement); DiscardPathfindingRoute(); GetFormationMovementSpeedForMode(mode) (slowest
//     member's GetMaxSpeedForMode).
//   BaseCraftMovement: MaxSpeed = SpeedForFlightMode(FlightMode) (formation speed for a grouped craft) * catch-up /
//     drop-back * afterburner; GetMaxSpeedForMode(Idle) = _modeSpeeds[Idle] (no Cruise fallback); ThrustTowards caps
//     the rigidbody speed at MaxSpeed; public Rigidbody Body; FlightMode setter (server).
//   SkiffMovement.IdleMovement(Vector3 idlePoint, bool useAvoider) -> StrafeToPoint(idlePoint, Vector3.up, null,
//     transform.forward, useAvoider, false): the skiff strafes to the point and holds there.
//   FighterMovement.IdleMovement(Vector3 idlePoint, bool useAvoider) -> OrbitPoint(idlePoint, null, IdleOrbitRadius, ...).
//   Spacecraft: public void NavigateHoldPosition(Vector3) (returns while EvadingThreat, else Movement.IdleMovement(p, true));
//     public bool EvadingThreat; public bool IndependentMovement (landing clearance, AttackTarget, or not Flying);
//     public int FormationIndex; public void DiscardPathfindingRoute(); public BaseCraftMovement Movement.
//   SpacecraftGroup.PositionSingleMemberInFormation (vanilla): slot = lead.transform.TransformPoint(formation offset),
//     so it turns with the lead. That is why close mode places wingmen itself.
//   ShipController: Position (= transform.position of the ship root, so transform.rotation is the ship's frame),
//     BoundingRadius (Ship.Hull.BoundingVolumeRadius, world units), Trans, Velocity (rigidbody velocity).

using System;
using System.Collections.Generic;
using Game.Orders.CraftTasks;
using Game.Sensors;
using Game.Units;
using Mirror;
using SmallCraft;
using UnityEngine;

namespace BaltazarPD
{
    internal static class BaltazarPDGuardStation
    {
        // GuardShipTask's own fly-back distance (world units). Beyond it vanilla brings the flight back.
        internal const float LeashWorldUnits = 125f;

        // Extra room past the station before vanilla's fly-back takes over (world units, 250 m).
        private const float LeashMargin = 25f;

        // The director refreshes the station threat every 0.25 s; a pick older than this is ignored.
        private const float ThreatStaleAfter = 1f;

        // Is this flight in close PD guard mode right now? Cheap enough to call every physics step.
        internal static bool TryGetCloseGuard(SpacecraftGroup group, out ShipController ship, out BaltazarPDCraft leadMarker)
        {
            ship = null;
            leadMarker = null;
            if (group == null) return false;
            if (!(group.Network_currentOrder is GuardShipTask task)) return false;
            ship = task.GuardTarget as ShipController;
            if (ship == null) return false;

            Spacecraft lead = group.LeadCraft;
            if (!BaltazarPDCraft.TryGet(lead, out leadMarker)) return false;
            BaltazarPDSettings s = leadMarker.Settings;
            if (s.Guard == BaltazarPDGuard.Off || !s.TurretsOn) return false;

            float now = Time.time;
            if (leadMarker.AllMarkedTime != now || !ReferenceEquals(leadMarker.AllMarkedGroup, group))
            {
                leadMarker.AllMarkedTime = now;
                leadMarker.AllMarkedGroup = group;
                leadMarker.AllMarked = AllMembersMarked(group);
            }
            return leadMarker.AllMarked;
        }

        // Does every living craft of the flight carry BaltazarPDCraft? Also used by the panel (client side).
        internal static bool AllMembersMarked(SpacecraftGroup group)
        {
            IEnumerable<Spacecraft> members = group != null ? group.Members : null;
            if (members == null) return false;
            foreach (Spacecraft m in members)
            {
                if (m == null || m.IsDead) continue;
                if (!BaltazarPDCraft.TryGet(m, out _)) return false;
            }
            return true;
        }

        // Skiff flights in close mode stay on station: no guard chase, no counterattack. Other craft keep vanilla's.
        internal static bool SkipsChase(SpacecraftGroup group)
        {
            if (!TryGetCloseGuard(group, out _, out BaltazarPDCraft lead)) return false;
            Spacecraft craft = lead.Craft;
            return craft != null && craft.Movement is SkiffMovement;
        }

        // How far from the ship close mode keeps flying the flight itself. Normally vanilla's 125 units; for a ship so
        // big that the station would sit past that, station + margin, so close mode and vanilla's fly-back never
        // fight over the flight.
        internal static float Leash(ShipController ship, BaltazarPDCraft lead)
        {
            return Mathf.Max(LeashWorldUnits, ship.BoundingRadius + lead.Settings.GuardGapWorldUnits + LeashMargin);
        }

        // PD facing is allowed for this craft: its flight is in close mode and the craft is within the leash.
        internal static bool FacingAllowed(Spacecraft craft)
        {
            if (craft == null) return false;
            if (!TryGetCloseGuard(craft.Group, out ShipController ship, out BaltazarPDCraft lead)) return false;
            float leash = Leash(ship, lead);
            return (craft.Position - ship.Position).sqrMagnitude <= leash * leash;
        }

        // Director tick (server, flight active): remember the most urgent threat to the guarded ship on the lead's
        // marker. Any distance, so the flight starts moving to the right side before the threat is in range.
        internal static void UpdateFlight(SpacecraftGroup group, List<BaltazarPDCandidate> candidates)
        {
            NoteGuardChase(group);
            if (!TryGetCloseGuard(group, out ShipController ship, out BaltazarPDCraft lead)) return;

            Vector3 shipPos = ship.Position;
            // The threat the station already answers is kept until another one is clearly more urgent (same rule as the
            // turrets), so two similar threats do not send the flight back and forth (2026-12-25).
            ITrack previous = Time.time - lead.GuardThreatTime <= ThreatStaleAfter ? lead.GuardThreatTrack : null;
            int keepIndex = -1, keepBand = 0;
            float keepScore = 0f;
            int bestIndex = -1, bestBand = int.MaxValue;
            float bestScore = float.MaxValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                BaltazarPDTargeting.Classify(candidates[i], BaltazarPDZone.Guard, shipPos, Vector3.zero, out int band, out float score);
                // Missiles not heading at the ship (band 2) do not move the station: they are no threat to it.
                if (band == 2) continue;
                if (previous != null && candidates[i].Track == previous)
                {
                    keepIndex = i;
                    keepBand = band;
                    keepScore = score;
                }
                if (band < bestBand || (band == bestBand && score < bestScore))
                {
                    bestIndex = i;
                    bestBand = band;
                    bestScore = score;
                }
            }

            if (keepIndex >= 0 && !BaltazarPDTargeting.ClearlyBetter(bestBand, bestScore, keepBand, keepScore))
                bestIndex = keepIndex;

            lead.GuardThreatTrack = bestIndex >= 0 ? candidates[bestIndex].Track : null;
            lead.GuardThreatTime = Time.time;
        }

        // GuardShipTask.FixedUpdate prefix body. Returns true when close mode flew this step (skip vanilla),
        // false to let vanilla's guard run (not close mode, or beyond the leash so vanilla flies back).
        internal static bool RunStation(GuardShipTask task, SpacecraftGroup group)
        {
            if (task == null || group == null || !NetworkServer.active) return false;
            if (!TryGetCloseGuard(group, out ShipController ship, out BaltazarPDCraft lead)) return false;
            if (!ReferenceEquals(task.GuardTarget, ship)) return false;   // not the flight's current guard order

            Spacecraft leadCraft = lead.Craft;
            if (leadCraft == null) return false;
            if (BaltazarPDPilot.IsPiloted(leadCraft)) return false;   // a player flies the lead (pilot mod): vanilla guard

            // POS MAN spot: taken once per guard order, on the first step close mode sees it (even before the leash
            // check, so a flight ordered from far away still comes in on the side it started from).
            EnsureSpot(task, ship, lead, leadCraft);

            Vector3 shipPos = ship.Position;
            float leash = Leash(ship, lead);
            if ((leadCraft.Position - shipPos).sqrMagnitude > leash * leash) return false;   // vanilla flies it back

            Vector3 direction = StationDirection(ship, lead, leadCraft);
            float gap = lead.Settings.GuardGapWorldUnits;
            Vector3 station = shipPos + direction * (ship.BoundingRadius + gap);

            // Same steps as vanilla's near branch, but hold a point instead of orbiting, at a speed that keeps up.
            float speedCap = SpeedCap(group, ship);
            group.DiscardPathfindingRoute();
            group.FlightMode = ModeFor(group, speedCap);

            // Lead holds the station. Wingmen do NOT use vanilla formation here (its slots sit in the lead's own frame
            // and swing with our PD facing, so wingmen chase a point next to the lead). Each wingman gets its own
            // spot at the same distance from the ship (LAYOUT / SPACING), in the ship's frame so the spots stay put
            // while skiffs turn.
            Hold(leadCraft, station, speedCap);
            PlaceWingmen(group, leadCraft, ship, direction, ship.BoundingRadius + gap, lead.Settings, speedCap);
            return true;
        }

        // ----------------------------------------------------------------- speed

        // Catch-up speed relative to the guarded ship (Wit, 2026-12-15: "1.5x ship speed if they can").
        private const float CatchUpFactor = 1.5f;

        // Highest speed (world units/s) a close-guard craft may fly: 1.5x the ship's speed, never below Idle speed
        // (so a stopped ship's guard flies as vanilla's near branch did).
        private static float SpeedCap(SpacecraftGroup group, ShipController ship)
        {
            float idle = group.GetFormationMovementSpeedForMode(BaseCraftMovement.MovementMode.Idle);
            return Mathf.Max(idle, ship.Velocity.magnitude * CatchUpFactor);
        }

        // Idle while its speed limit reaches the cap, else Cruise, so the craft are not held below the cap by MaxSpeed.
        // Never Combat (Wit, 2026-12-15: no afterburner when the ship goes flank): BaseCraftMovement.AfterburnerEnabled
        // is true in Combat (and in Cruise only when the player switched the flight's afterburner on), and MaxSpeed /
        // fuel burn then use the afterburner values. If Cruise is still slower than the cap, they fly at Cruise speed.
        private static BaseCraftMovement.MovementMode ModeFor(SpacecraftGroup group, float speedCap)
        {
            if (group.GetFormationMovementSpeedForMode(BaseCraftMovement.MovementMode.Idle) >= speedCap)
                return BaseCraftMovement.MovementMode.Idle;
            return BaseCraftMovement.MovementMode.Cruise;
        }

        // Vanilla hold (skiff: strafe to the point and stop there; fighter: orbit it), then cap the speed. Skipped
        // while the craft evades (vanilla's NavigateHoldPosition does nothing then, and we leave its speed alone).
        private static void Hold(Spacecraft craft, Vector3 point, float speedCap)
        {
            craft.NavigateHoldPosition(point);
            if (craft.EvadingThreat) return;
            Rigidbody body = craft.Movement != null ? craft.Movement.Body : null;
            if (body == null) return;
            Vector3 v = body.velocity;
            if (v.sqrMagnitude > speedCap * speedCap)
                body.velocity = v.normalized * speedCap;
        }

        private static readonly List<Spacecraft> _wingmen = new List<Spacecraft>();
        private static readonly Comparison<Spacecraft> _byFormationIndex = (a, b) => a.FormationIndex.CompareTo(b.FormationIndex);

        private static void PlaceWingmen(SpacecraftGroup group, Spacecraft leadCraft, ShipController ship, Vector3 direction,
            float radius, BaltazarPDSettings settings, float speedCap)
        {
            _wingmen.Clear();
            IEnumerable<Spacecraft> members = group.Members;
            if (members == null) return;
            foreach (Spacecraft m in members)
            {
                // Same skip as vanilla PositionSingleMemberInFormation: craft vanilla flies on its own
                // (IndependentMovement = landing clearance, attack target, or not in state Flying).
                if (m == null || ReferenceEquals(m, leadCraft) || m.IsDead || m.IndependentMovement) continue;
                if (BaltazarPDPilot.IsPiloted(m)) continue;   // a player flies it (pilot mod): no spot, no speed cap
                _wingmen.Add(m);
            }
            if (_wingmen.Count == 0) return;
            _wingmen.Sort(_byFormationIndex);   // stable order, so spots do not swap between wingmen

            // A frame around the lead's spot: forward = from the ship to the lead's spot, up = the ship's up (or its
            // forward when the spot is straight above/below). The ring turns around that up axis.
            Transform shipT = ship.Trans;
            Vector3 axis = Vector3.ProjectOnPlane(shipT.up, direction);
            if (axis.sqrMagnitude < 0.01f) axis = Vector3.ProjectOnPlane(shipT.forward, direction);
            axis.Normalize();
            Quaternion frame = Quaternion.LookRotation(direction, axis);
            float r = Mathf.Max(radius, 1f);
            float gap = settings.SpacingWorldUnits;   // 0 = EVEN
            int flightSize = _wingmen.Count + 1;
            Vector3 shipPos = ship.Position;

            for (int i = 0; i < _wingmen.Count; i++)
            {
                Vector3 local = settings.Layout == BaltazarPDLayout.Sphere
                    ? SphereSpot(i, flightSize, gap, r)
                    : RingSpot(i, flightSize, gap, r);
                Vector3 spot = shipPos + frame * local * r;

                Spacecraft w = _wingmen[i];
                w.DiscardPathfindingRoute();
                Hold(w, spot, speedCap);   // flight mode was set for the whole flight in RunStation
            }
            _wingmen.Clear();
        }

        // RING: wingman i (0-based) in the lead frame (z = towards the lead's spot, y = ring axis), unit length.
        // Alternating left/right of the lead, one step per neighbour. A fixed gap that would wrap past the far side
        // of the ring becomes EVEN.
        private static Vector3 RingSpot(int i, int flightSize, float gap, float radius)
        {
            float evenStep = 360f / flightSize;
            float step = gap > 0f ? Mathf.Min(Mathf.Rad2Deg * gap / radius, evenStep) : evenStep;
            int n = i / 2 + 1;                       // 1, 1, 2, 2, 3, ...
            float sign = (i % 2 == 0) ? -1f : 1f;    // left, right, left, ...
            return Quaternion.AngleAxis(n * step * sign, Vector3.up) * Vector3.forward;
        }

        // SPHERE: wingman i in the lead frame, unit length. EVEN: the whole flight spread evenly over the sphere
        // (golden spiral from the lead's spot, spot 0, to the far side). Fixed gap: circles around the lead's spot,
        // circle k at k gaps (arc) from it, each holding as many craft as fit around it with that gap; past the far
        // side it falls back to EVEN.
        private static Vector3 SphereSpot(int i, int flightSize, float gap, float radius)
        {
            if (gap > 0f)
            {
                float stepAngle = gap / radius;      // radians of arc per gap
                int remaining = i;
                for (int k = 1; k * stepAngle < Mathf.PI; k++)
                {
                    float polar = k * stepAngle;
                    int fit = Mathf.Max(1, Mathf.FloorToInt(2f * Mathf.PI * Mathf.Sin(polar) / stepAngle));
                    if (remaining < fit)
                        return FromPolar(polar, 2f * Mathf.PI * remaining / fit);
                    remaining -= fit;
                }
            }
            // EVEN (or the fixed gap ran out of sphere): spot i + 1 of flightSize golden-spiral spots, spot 0 = lead.
            int j = i + 1;
            float z = flightSize > 1 ? 1f - 2f * j / (flightSize - 1) : -1f;
            float golden = Mathf.PI * (3f - Mathf.Sqrt(5f));
            return FromPolar(Mathf.Acos(Mathf.Clamp(z, -1f, 1f)), golden * j);
        }

        // Unit vector at the given angle from the lead's spot (polar, radians) and turned around it (azimuth, radians,
        // 0 = towards the ring axis).
        private static Vector3 FromPolar(float polar, float azimuth)
        {
            float s = Mathf.Sin(polar);
            return new Vector3(s * Mathf.Sin(azimuth), s * Mathf.Cos(azimuth), Mathf.Cos(polar));
        }

        // Remember which side of the ship the lead is on, in the ship's own frame, the first time close mode runs for
        // this guard order (or after the lead changed). A new guard order takes a new spot.
        private static void EnsureSpot(GuardShipTask task, ShipController ship, BaltazarPDCraft lead, Spacecraft leadCraft)
        {
            bool haveSpot = lead.GuardSpotLocal.sqrMagnitude > 0.5f;
            if (ReferenceEquals(lead.GuardSpotOrder, task) && haveSpot) return;

            // The guard order vanilla gives back after its guard chase (non-skiff flights): keep the old post.
            if (haveSpot && lead.GuardChaseKeepsSpot && ReferenceEquals(lead.GuardSpotShip, ship))
            {
                lead.GuardSpotOrder = task;
                lead.GuardChaseKeepsSpot = false;
                return;
            }

            Vector3 offset = leadCraft.Position - ship.Position;
            Vector3 world = offset.sqrMagnitude > 0.01f ? offset.normalized : ship.transform.forward;
            lead.GuardSpotLocal = Quaternion.Inverse(ship.transform.rotation) * world;
            lead.GuardSpotOrder = task;
            lead.GuardSpotShip = ship;
            lead.GuardChaseKeepsSpot = false;
        }

        // Director tick (server): while the flight is away on vanilla's guard chase of the ship its spot belongs to
        // (an order other than GuardShipTask whose GuardTarget is that ship, i.e. AttackTargetTask with returnToGuard),
        // remember it, so the guard order given back afterwards keeps the spot. Any other order forgets the spot.
        private static void NoteGuardChase(SpacecraftGroup group)
        {
            if (group == null || !BaltazarPDCraft.TryGet(group.LeadCraft, out BaltazarPDCraft lead)) return;
            if (lead.GuardSpotShip == null) return;
            object order = group.Network_currentOrder;
            if (order is GuardShipTask) return;   // EnsureSpot handles guard orders
            CraftOrderTask craftOrder = order as CraftOrderTask;
            if (craftOrder != null && ReferenceEquals(craftOrder.GuardTarget, lead.GuardSpotShip))
            {
                lead.GuardChaseKeepsSpot = true;
                return;
            }
            // Player gave another order (move, attack without return, land, ...): next guard order takes a new spot.
            lead.GuardChaseKeepsSpot = false;
            lead.GuardSpotLocal = Vector3.zero;
            lead.GuardSpotShip = null;
        }

        private static Vector3 StationDirection(ShipController ship, BaltazarPDCraft lead, Spacecraft leadCraft)
        {
            // AUTO: the side of the most urgent threat to the ship while there is one.
            if (lead.Settings.Positioning == BaltazarPDPosition.Auto)
            {
                ITrack threat = lead.GuardThreatTrack;
                if (threat != null && threat.IsValid && !threat.IsSuperseded && Time.time - lead.GuardThreatTime <= ThreatStaleAfter)
                {
                    Vector3 toThreat = threat.KnownPosition - ship.Position;
                    if (toThreat.sqrMagnitude > 0.01f) return toThreat.normalized;
                }
            }

            // MAN, or AUTO with nothing coming: the spot taken at the guard order, turning with the ship.
            Vector3 spot = ship.transform.rotation * lead.GuardSpotLocal;
            if (spot.sqrMagnitude > 0.5f) return spot.normalized;

            Vector3 current = leadCraft.Position - ship.Position;
            return current.sqrMagnitude > 0.01f ? current.normalized : ship.transform.forward;
        }
    }
}
