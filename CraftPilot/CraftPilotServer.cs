// CraftPilotServer - authority side of piloting. Runs only while NetworkServer.active (host, dedicated server).
//
// TEST BUILD rules (Wit 2026-12-17: fighters first, pilot the flight LEAD, AI wingmen follow, owner only):
//   - any craft whose Movement is FighterMovement can be piloted (no opt-in list yet: test build only),
//   - only the lead craft of its flight, only while flying (Flying or EvadeThreat state), only by a player who can
//     order the flight (SpacecraftGroup.PlayerCanOrder), never a spectator, one craft per connection.
//
// While piloted (verified paths, see CraftPilotAccess):
//   - order movement of that craft is blocked (FighterMovement nav/attack/idle/face prefixes), so the flight's order
//     still runs and still places the wingmen (SpacecraftGroup.Navigate* -> NavigatePositionOtherMembers);
//   - auto-evasion is blocked (Spacecraft.BeginEvasion prefix); an evasion already running is ended on take;
//   - fuel still burns (Spacecraft.StateFlying -> BurnFuel is untouched);
//   - the driver below turns the craft with vanilla FaceDirection (vanilla turn rate) and thrusts with vanilla
//     ThrustTowards along the nose, speed capped at throttle x MaxSpeed (MaxSpeed = vanilla flight-mode cap);
//   - NavTargetPos of the lead is kept ahead of its nose, so wingmen hold formation along the pilot's heading;
//   - SplineNetworkTransform.ServerSendInterval drops from vanilla 0.5 s to 0.05 s for this craft. The client uses the
//     same field for its buffer time and to rebuild velocity from the sent tangent, so every peer gets the value in
//     PilotStateMessage (re-sent every 2 s for late joiners).
// Lock + missiles (Wit 2026-12-18): X locks the enemy track nearest the aim (within LockCone, from the flight's
// sensor picture) and makes it the craft's vanilla attack target, so its targeting sensors try to lock it; X again
// (or with nothing near the aim) clears it. While piloted the AI cannot change that target and never launches
// missiles. RMB fires ONE missile at the locked track from the first enabled stores group (keys 2..9) that has a
// missile, is in range, is past the vanilla launch gap and within the vanilla command-guidance limit.
// TurretLock (Wit 2026-12-18): C marks the non-friendly track nearest the aim (same pick as X) as the craft's
// TurretLock, stored in PilotCraft.TurretLock where BaltazarPD reads it; C again (or nothing near the aim) clears it.
// Ships may be marked. Only on a craft with BaltazarPD (BaltazarPDCraft); elsewhere C does nothing. Separate from the
// X lock: it does not change the attack target, so fixed guns, missiles and vanilla sensor locks are not affected.
// Released automatically when the craft dies, lands, stops being the lead, the pilot disconnects, or sends nothing
// for 5 s. Missing input for a moment just holds the last aim and throttle; the gun trigger and the afterburner are
// let go after 0.5 s (real time) without input, so a lagging or vanished pilot does not keep firing.
// Afterburner (Wit 2026-12-18): Left Shift is the ONLY enabler, as a tap toggle on the client. Vanilla
// BaseCraftMovement.AfterburnerEnabled is true in Combat mode, or in Cruise with the group's afterburner setting.
// Combat comes from an X lock (SetAttackTargetInternal) or from the flight being on an attack order, so the lead's own
// movement mode is held in Cruise while piloted; then only the group setting (= the pilot's toggle) decides.
// Newtonian driver (Wit 2026-12-18): OPTIONAL, N toggles it (vanilla is the default again, Wit 2026-12-18 later; only a
// Viper Doctrine Newtonian Viper starts Newtonian). Earlier note: (N toggles the vanilla driver; a Viper Doctrine
// "Newtonian Viper" also gets Viper Doctrine hooked, CraftPilotViper, soft dependency). Viper Doctrine's physics: no drag (its NewtonianDrag), the craft keeps its
// momentum, the nose turns to the mouse aim at the vanilla turn rate (FaceDirection) without changing the velocity,
// W = main engine along the nose (MotorPower x Throttle / mass, so afterburner counts), Q/E/R/F = RCS left/right/up/
// down at Viper Doctrine's RcsLateralFraction of main thrust, S = flip-and-brake assist (nose turns against the motion,
// main engine burns once within BrakeCone, RCS trims sideways drift, stops at rest). Speed is still capped at MaxSpeed
// like Viper Doctrine (over the cap it bleeds at the vanilla slowdown rate). Fuel: vanilla time-based drain while
// piloted (Viper Doctrine's thrust-based fuel is off for the piloted craft). No throttle in this mode.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Game;
using Game.Sensors;
using Mirror;
using Networking;
using SmallCraft;
using UnityEngine;

namespace AndrakeCraftPilot
{
    internal static class CraftPilotServer
    {
        internal enum Command : byte
        {
            Lock = 1,        // X
            FireMissile = 2, // RMB
            ReturnToBase = 3, // B: hand the craft back to the AI with a vanilla RTB order
            ToggleNewtonian = 4, // N (Wit 2026-12-18): switch this craft between the vanilla (default) and Newtonian drivers
            TurretLock = 5,  // C (Wit 2026-12-18): mark / clear the TurretLock target for BaltazarPD turrets
        }

        internal enum Feedback : byte
        {
            Locked = 1,
            Unlocked = 2,
            NothingToLock = 3,
            Fired = 4,
            NoLock = 5,
            OutOfRange = 6,
            NotReady = 7,
            NoMissiles = 8,
            CommandLimit = 9,
            NoGroups = 10,
            TurretLocked = 11,   // PilotFeedbackMessage.TrackId = the TurretLock track
            TurretUnlocked = 12,
            NoTurretPD = 13,     // C on a craft without BaltazarPD: nothing happens
        }

        // BaltazarPD's opt-in marker, found by class name on the craft root (no DLL reference, same soft link the other
        // way round as BaltazarPDPilot). Without it C does nothing (Wit 2026-12-18).
        private const string BaltazarMarkerName = "BaltazarPDCraft";

        internal const float LockCone = 8f; // degrees around the aim in which X finds a track

        internal enum DriveMode : byte
        {
            Vanilla = 0,   // vanilla FaceDirection + ThrustTowards with a throttle
            Newtonian = 1, // Viper Doctrine Newtonian Viper: momentum kept, W burn, S flip-and-brake, Q/E/R/F RCS
        }

        // PilotInputMessage.Keys (Newtonian driver), held keys.
        [Flags]
        internal enum NewtonKeys : byte
        {
            None = 0,
            Burn = 1,   // W
            Brake = 2,  // S
            Left = 4,   // Q
            Right = 8,  // E
            Up = 16,    // R
            Down = 32,  // F
        }

        private const float BrakeCone = 15f;       // degrees: the brake burn starts once the nose is this close to retrograde
        private const float BrakeStopSpeed = 0.05f; // game units/s (0.5 m/s): below this the brake assist stops the craft

        internal enum Reason : byte
        {
            None = 0,
            Released = 1,
            NotFound = 2,
            NotOwner = 3,
            NotFighter = 4,
            NotLead = 5,
            NotFlying = 6,
            TakenByOther = 7,
            CraftLost = 8,
            NoInput = 9,
            Disconnected = 10,
            GameOver = 11,
            ReturningToBase = 12, // pilot pressed the RTB key: AI flies home, the client keeps watching from the cockpit
            NewtonianUnavailable = 13, // Newtonian Viper, but Viper Doctrine could not be hooked (see the log)
        }

        // Match over (after-action screen) or broken: vanilla SkirmishGameManager.CurrentGameState, which clients get by
        // SkirmishGameStateMessage too, so server and client agree. Piloting ends and cannot start then.
        internal static bool GameOver()
        {
            SkirmishGameManager gm = SkirmishGameManager.Instance;
            if (gm == null) return false;
            SkirmishGameState s = gm.CurrentGameState;
            return s == SkirmishGameState.Finished || s == SkirmishGameState.Error;
        }

        internal const float PilotSendInterval = 0.05f;
        private const float InputTimeout = 5f;
        private const float HeldInputTimeout = 0.5f; // real seconds without input before trigger/afterburner let go
        private const float BroadcastInterval = 2f;
        private const float HandlerRefreshInterval = 2f;
        private const float NavLeadDistance = 50f; // game units (500 m) ahead of the nose, for the wingmen

        private sealed class PilotState
        {
            public Spacecraft Craft;
            public BaseCraftMovement Movement;
            public NetworkConnection Conn;
            public PilotCraft Marker;
            public SplineNetworkTransform Spline;
            public float VanillaInterval;
            public Vector3 Aim;
            public Vector3 Up;
            public float Throttle;
            public ushort LastSeq;
            public bool HasSeq;
            public float LastInputTime;
            public float LastInputReal;                            // Time.unscaledTime of the last input (held keys)
            public BaseCraftMovement.MovementMode? SavedGroupMode; // group mode before we lifted it out of Idle
            public bool Afterburner;                               // pilot's afterburner toggle (Left Shift) is on
            public bool Trigger;                                   // pilot holds the gun trigger (LMB)
            public bool GunsArmed = true;                          // fixed guns armed (key 1 toggles)
            public bool? SavedAfterburner;                         // group afterburner setting before we touched it
            public bool ReturnToBase;                              // release with a vanilla RTB order instead of a hold
            public ITrack Lock;                                    // pilot's locked track (X), also the craft's attack target
            public DriveMode Mode;                                 // which driver flies this craft
            public NewtonKeys Keys;                                // Newtonian driver: held keys
            public float? SavedDrag;                               // body drag before the Newtonian driver changed it
        }

        private static readonly Dictionary<BaseCraftMovement, PilotState> _byMovement = new Dictionary<BaseCraftMovement, PilotState>();
        private static readonly List<PilotState> _states = new List<PilotState>();
        private static readonly List<(PilotState st, Reason why)> _release = new List<(PilotState, Reason)>();
        private static float _handlerTimer;
        private static float _broadcastTimer;
        private static bool _wasActive;

        // ------------------------------------------------------------------ queries (patches)

        internal static bool IsPiloted(BaseCraftMovement movement)
        {
            return movement != null && _states.Count > 0 && _byMovement.ContainsKey(movement);
        }

        internal static bool IsPiloted(Spacecraft craft)
        {
            return craft != null && _states.Count > 0 && _byMovement.ContainsKey(craft.Movement);
        }

        // Fixed-gun trigger for a piloted craft: true = fire now (armed and trigger held). False if not piloted.
        internal static bool TryGetGunTrigger(Spacecraft craft, out bool fire)
        {
            fire = false;
            if (craft == null || _states.Count == 0) return false;
            if (!_byMovement.TryGetValue(craft.Movement, out PilotState st)) return false;
            fire = st.GunsArmed && st.Trigger;
            return true;
        }

        // Attack-target lock of a piloted craft (null = none). False if the craft is not piloted.
        internal static bool TryGetLock(Spacecraft craft, out ITrack lockTrack)
        {
            lockTrack = null;
            if (craft == null || _states.Count == 0) return false;
            if (!_byMovement.TryGetValue(craft.Movement, out PilotState st)) return false;
            lockTrack = st.Lock;
            return true;
        }

        // ------------------------------------------------------------------ messages

        internal static void OnRequest(NetworkConnection conn, PilotRequestMessage msg)
        {
            if (!NetworkServer.active) return;
            try
            {
                if (msg.Take) Take(conn, msg.CraftNetId);
                else
                {
                    PilotState st = Find(msg.CraftNetId);
                    if (st != null && st.Conn == conn) Release(st, Reason.Released);
                }
            }
            catch (Exception e)
            {
                Debug.LogError("[CraftPilot] Request failed: " + e);
            }
        }

        internal static void OnInput(NetworkConnection conn, PilotInputMessage msg)
        {
            PilotState st = Find(msg.CraftNetId);
            if (st == null || st.Conn != conn) return;

            // Unreliable channel: drop anything older than what we already have (16-bit wrap-safe).
            if (st.HasSeq && (short)(msg.Seq - st.LastSeq) <= 0) return;
            st.HasSeq = true;
            st.LastSeq = msg.Seq;
            st.LastInputTime = Time.time;
            st.LastInputReal = Time.unscaledTime;

            if (IsUsable(msg.Aim)) st.Aim = msg.Aim.normalized;
            if (IsUsable(msg.Up)) st.Up = msg.Up.normalized;
            st.Throttle = msg.Throttle / 255f;
            st.Afterburner = (msg.Flags & 1) != 0;
            st.Trigger = (msg.Flags & 2) != 0;
            st.GunsArmed = (msg.Flags & 4) != 0;
            st.Keys = (NewtonKeys)msg.Keys;
        }

        internal static void OnCommand(NetworkConnection conn, PilotCommandMessage msg)
        {
            if (!NetworkServer.active) return;
            PilotState st = Find(msg.CraftNetId);
            if (st == null || st.Conn != conn) return;
            try
            {
                Feedback result;
                switch ((Command)msg.Command)
                {
                    case Command.Lock: result = ToggleLock(st, IsUsable(msg.Aim) ? msg.Aim.normalized : st.Aim); break;
                    case Command.FireMissile: result = FireMissile(st, msg.MissileTypes); break;
                    case Command.TurretLock:
                        result = ToggleTurretLock(st, IsUsable(msg.Aim) ? msg.Aim.normalized : st.Aim);
                        conn.Send(new PilotFeedbackMessage { CraftNetId = msg.CraftNetId, Code = (byte)result, TrackId = TurretLockId(st) }, Channels.Reliable);
                        return;
                    case Command.ToggleNewtonian:
                        SetMode(st, st.Mode == DriveMode.Newtonian ? DriveMode.Vanilla : DriveMode.Newtonian);
                        return; // the state message tells every client the new mode
                    case Command.ReturnToBase:
                        st.ReturnToBase = true;
                        Release(st, Reason.ReturningToBase); // the state message tells the client
                        return;
                    default: return;
                }
                conn.Send(new PilotFeedbackMessage { CraftNetId = msg.CraftNetId, Code = (byte)result }, Channels.Reliable);
            }
            catch (Exception e)
            {
                Debug.LogError("[CraftPilot] Command failed: " + e);
            }
        }

        // X: nearest non-friendly track to the aim inside LockCone (flight's sensor picture, what the pilot's HUD
        // shows). The same track again, or nothing near the aim, clears the lock.
        private static Feedback ToggleLock(PilotState st, Vector3 aim)
        {
            ITrack best = PickNearAim(st.Craft, aim);
            if (best == null || best == st.Lock)
            {
                bool had = st.Lock != null;
                SetLock(st, null);
                return had ? Feedback.Unlocked : Feedback.NothingToLock;
            }
            SetLock(st, best);
            return Feedback.Locked;
        }

        // C: same pick as X, stored as the TurretLock for BaltazarPD. The same track again, or nothing near the aim,
        // clears it. Craft without BaltazarPD: nothing happens.
        private static Feedback ToggleTurretLock(PilotState st, Vector3 aim)
        {
            if (st.Marker == null) return Feedback.NoTurretPD;
            if (st.Craft.GetComponent(BaltazarMarkerName) == null)
            {
                st.Marker.TurretLock = null;
                return Feedback.NoTurretPD;
            }
            ITrack best = PickNearAim(st.Craft, aim);
            if (best == null || best == st.Marker.TurretLock)
            {
                bool had = st.Marker.TurretLock != null;
                st.Marker.TurretLock = null;
                return had ? Feedback.TurretUnlocked : Feedback.NothingToLock;
            }
            st.Marker.TurretLock = best;
            return Feedback.TurretLocked;
        }

        private static ushort TurretLockId(PilotState st)
        {
            ITrack t = st.Marker != null ? st.Marker.TurretLock : null;
            return t != null ? t.ID.ID : (ushort)0;
        }

        // Nearest non-friendly track to the aim inside LockCone, from the flight's sensor picture. Null = none.
        private static ITrack PickNearAim(Spacecraft craft, Vector3 aim)
        {
            SpacecraftGroup g = craft.Group;
            ITrack best = null;
            float bestAngle = LockCone;
            IReadOnlyList<ITrack> tracks = g != null && g.Context != null ? g.Context.GetTrackList() : null;
            if (tracks != null)
            {
                Vector3 from = craft.transform.position;
                for (int i = 0; i < tracks.Count; i++)
                {
                    ITrack t = tracks[i];
                    if (t == null || !t.IsValid || t.Trackable == null || t.Trackable.IsDestroyed) continue;
                    IFF iff = t.Trackable.GetIFF(craft.OwnedBy);
                    if (iff == IFF.Mine || iff == IFF.Friendly) continue;
                    // TruePosition = where vanilla draws the track's square (BaseHUDMarker.LateUpdate, verified 2026-12-18);
                    // the small dot is KnownPosition. Wit aims at the square, so the pick measures against it.
                    Vector3 to = t.TruePosition - from;
                    if (to.sqrMagnitude < 1e-4f) continue;
                    float a = Vector3.Angle(aim, to);
                    if (a < bestAngle) { bestAngle = a; best = t; }
                }
            }
            return best;
        }

        // Vanilla attack target = our lock: weapons get the track, targeting sensors lock it, every peer gets it by RPC.
        private static void SetLock(PilotState st, ITrack track)
        {
            st.Lock = track;
            Spacecraft craft = st.Craft;
            if (craft == null || craft.IsDead || craft.AttackTarget == track) return;
            CraftPilotPatches.Targeting = true;
            try { craft.SetAttackTarget(track, true); }
            finally { CraftPilotPatches.Targeting = false; }
        }

        // RMB: one missile at the lock, from the first enabled group (client order = keys 2..9) that can launch now.
        private static Feedback FireMissile(PilotState st, string[] types)
        {
            ITrack target = st.Lock;
            if (target == null || !target.IsValid || target.Trackable == null || target.Trackable.IsDestroyed) return Feedback.NoLock;
            if (types == null || types.Length == 0) return Feedback.NoGroups;
            SpacecraftMissileManager mgr = st.Craft.MissileManager;
            IList pools = mgr != null ? CraftPilotAccess.MissilePools(mgr) : null;
            if (pools == null) return Feedback.NoMissiles;

            Feedback why = Feedback.NoMissiles;
            float dist = Vector3.Distance(target.KnownPosition, st.Craft.transform.position);
            foreach (string type in types)
            {
                if (string.IsNullOrEmpty(type)) continue;
                foreach (object pool in pools)
                {
                    if (!(pool is ICraftWeapon w) || w.WeaponType != type || w.WeaponCount <= 0) continue;
                    if (!CraftPilotAccess.PoolInRange(pool, target) || dist < w.MinimumRange) { if (why == Feedback.NoMissiles) why = Feedback.OutOfRange; continue; }
                    if (CraftPilotAccess.ReadyIn(mgr, pool) > 0f) { why = Feedback.NotReady; continue; }
                    if (CraftPilotAccess.CommandLimitReached(mgr, pool)) { why = Feedback.CommandLimit; continue; }
                    if (CraftPilotAccess.FirePool(mgr, pool, target, w.CurrentAmmoType as Munitions.IMissile))
                        return Feedback.Fired;
                }
            }
            return why;
        }

        // TEST (N key): any fighter can be flown Newtonian (no Viper Doctrine needed: its settings are used if it is
        // installed, else its defaults). Leaving Newtonian puts the body drag back. Viper Doctrine itself still only
        // flies its own Newtonian Vipers when nobody pilots them.
        private static void SetMode(PilotState st, DriveMode mode)
        {
            if (st.Mode == mode) return;
            if (mode != DriveMode.Newtonian) RestoreDrag(st);
            st.Mode = mode;
            st.Keys = NewtonKeys.None;
            Broadcast(st, true, Reason.None);
            Debug.Log($"[CraftPilot] {st.Craft.name} now flies with the {mode} driver.");
        }

        private static void RestoreDrag(PilotState st)
        {
            if (!st.SavedDrag.HasValue) return;
            Rigidbody body = st.Movement != null ? st.Movement.Body : null;
            if (body != null) body.drag = st.SavedDrag.Value;
            st.SavedDrag = null;
        }

        private static bool IsUsable(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z) && v.sqrMagnitude > 1e-6f;
        }

        // ------------------------------------------------------------------ take / release

        private static void Take(NetworkConnection conn, uint netId)
        {
            if (!NetworkServer.spawned.TryGetValue(netId, out NetworkIdentity identity) || identity == null)
            {
                Refuse(conn, netId, Reason.NotFound);
                return;
            }
            Spacecraft craft = identity.GetComponent<Spacecraft>();
            SpacecraftGroup group = craft != null ? craft.Group : null;
            if (craft == null || group == null)
            {
                Refuse(conn, netId, Reason.NotFound);
                return;
            }

            IPlayer sender = FindSender(conn, group);
            if (sender == null || sender.IsSpectator || !group.PlayerCanOrder(sender))
            {
                Refuse(conn, netId, Reason.NotOwner);
                return;
            }
            if (GameOver())
            {
                Refuse(conn, netId, Reason.GameOver);
                return;
            }
            if (group.RTBStatus.Returning && group.RTBStatus.Bingo)
            {
                Refuse(conn, netId, Reason.ReturningToBase); // bingo fuel: vanilla flies it home
                return;
            }
            if (!(craft.Movement is FighterMovement))
            {
                Refuse(conn, netId, Reason.NotFighter);
                return;
            }
            if (group.LeadCraft != craft)
            {
                Refuse(conn, netId, Reason.NotLead);
                return;
            }
            if (craft.IsDead || !craft.IsFlying)
            {
                Refuse(conn, netId, Reason.NotFlying);
                return;
            }

            // Wit 2026-12-18 (later): the VANILLA driver is the default again; N switches to Newtonian. Exception: a
            // Viper Doctrine Newtonian Viper (with Viper Doctrine's Newtonian switch on) starts Newtonian, since that
            // frame is built to fly that way. It also needs Viper Doctrine hooked (first time only), so its own
            // autopilot lets go of the craft in EITHER driver; if that fails the craft cannot be piloted.
            bool newtonViper = CraftPilotViper.IsNewtonianFrame(craft);
            if (newtonViper && !CraftPilotViper.EnsureHooked())
            {
                Refuse(conn, netId, Reason.NewtonianUnavailable);
                return;
            }
            DriveMode mode = newtonViper && CraftPilotViper.NewtonianEnabled ? DriveMode.Newtonian : DriveMode.Vanilla;

            PilotState existing = Find(netId);
            if (existing != null)
            {
                if (existing.Conn != conn) Refuse(conn, netId, Reason.TakenByOther);
                else Broadcast(existing, true, Reason.None);
                return;
            }

            // One craft per connection: drop the old one first.
            for (int i = _states.Count - 1; i >= 0; i--)
            {
                if (_states[i].Conn == conn) Release(_states[i], Reason.Released);
            }

            if (craft.EvadingThreat) craft.ForceEndEvasion();

            BaseCraftMovement movement = craft.Movement;
            var st = new PilotState
            {
                Craft = craft,
                Movement = movement,
                Conn = conn,
                Aim = craft.transform.forward,
                Up = craft.transform.up,
                Throttle = movement.MaxSpeed > 0.01f ? Mathf.Clamp01(movement.Velocity.magnitude / movement.MaxSpeed) : 0f,
                LastInputTime = Time.time,
                LastInputReal = Time.unscaledTime,
                Mode = mode,
            };

            st.Marker = craft.GetComponent<PilotCraft>();
            if (st.Marker == null) st.Marker = craft.gameObject.AddComponent<PilotCraft>();
            st.Marker.IsPiloted = true;
            st.Marker.TurretLock = null;

            string sync = DescribeSync(craft); // before we change the interval
            st.Spline = craft.GetComponent<SplineNetworkTransform>();
            if (st.Spline != null)
            {
                st.VanillaInterval = st.Spline.ServerSendInterval;
                st.Spline.ServerSendInterval = PilotSendInterval;
            }

            _states.Add(st);
            _byMovement[movement] = st;
            SetLock(st, null); // drop the AI's attack target: only the pilot's lock from now on
            Broadcast(st, true, Reason.None);

            Debug.Log($"[CraftPilot] {conn} took control of {craft.name} (net id {netId}, {mode} driver). Transform sync on the craft root: {sync}.");
        }

        private static void Release(PilotState st, Reason reason)
        {
            _states.Remove(st);
            if (st.Movement != null) _byMovement.Remove(st.Movement);
            else PruneDeadKeys();

            if (st.Marker != null) { st.Marker.IsPiloted = false; st.Marker.TurretLock = null; } // TurretLock only lives while piloted
            if (st.Spline != null) st.Spline.ServerSendInterval = st.VanillaInterval;
            RestoreDrag(st); // Viper Doctrine sets its own drag again on its next tick for its Newtonian Vipers
            if (st.Lock != null && st.Craft != null && !st.Craft.IsDead)
            {
                try { SetLock(st, null); }
                catch (Exception e) { Debug.LogError("[CraftPilot] Clearing the lock on release failed: " + e); }
            }
            SpacecraftGroup g = st.Craft != null ? st.Craft.Group : null;
            if (g != null && st.SavedAfterburner.HasValue) g.AfterburnerEnabled = st.SavedAfterburner.Value;
            if (g != null && g.LeadCraft != null && !g.LeadCraft.IsDead)
            {
                // Wit 2026-12-18: leaving the craft must not send the flight back to its old order. Vanilla
                // SpacecraftGroup.SetHoldingPosition() (public, server) runs a HoldPositionTask built from the group's
                // current position and heading; it also sets the flight mode to Idle, as a vanilla hold order does.
                //
                // Wit 2026-12-18: RTB only starts when the pilot leaves or presses the RTB key (automatic weapon and
                // fuel RTB are held off while piloted, see CraftPilotPatches). RTB key: vanilla OrderManualRTB()
                // (public, server; does nothing without a carrier to return to -> then hold). Leaving: hold, then one
                // vanilla CheckWeaponRTB() so an empty flight goes home as vanilla would (it remembers the weapon
                // state from before the pilot took over); bingo fuel is picked up by vanilla's own per-tick check.
                try
                {
                    if (st.ReturnToBase) g.OrderManualRTB();
                    if (!g.RTBStatus.Returning)
                    {
                        g.SetHoldingPosition();
                        g.CheckWeaponRTB();
                    }
                }
                catch (Exception e) { Debug.LogError("[CraftPilot] Hold / RTB on release failed: " + e); }
            }
            else if (g != null && st.SavedGroupMode.HasValue && g.FlightMode == BaseCraftMovement.MovementMode.Cruise)
            {
                g.FlightMode = st.SavedGroupMode.Value;
            }

            Broadcast(st, false, reason);
            Debug.Log($"[CraftPilot] Control released ({reason}).");
        }

        private static void PruneDeadKeys()
        {
            var dead = new List<BaseCraftMovement>();
            foreach (var kv in _byMovement)
            {
                if (kv.Key == null) dead.Add(kv.Key);
            }
            foreach (var k in dead) _byMovement.Remove(k);
        }

        private static void Refuse(NetworkConnection conn, uint netId, Reason reason)
        {
            Debug.Log($"[CraftPilot] Refused control of net id {netId} for {conn}: {reason}.");
            conn?.Send(new PilotStateMessage { CraftNetId = netId, Piloted = false, SendInterval = 0f, Reason = (byte)reason }, Channels.Reliable);
        }

        private static void Broadcast(PilotState st, bool piloted, Reason reason)
        {
            uint netId = st.Craft != null ? st.Craft.netId : 0u;
            if (netId == 0u) return;
            float interval = piloted ? PilotSendInterval : st.VanillaInterval;
            NetworkServer.SendToAll(new PilotStateMessage { CraftNetId = netId, Piloted = piloted, SendInterval = interval, Reason = (byte)reason, Mode = (byte)st.Mode }, Channels.Reliable);
        }

        private static PilotState Find(uint netId)
        {
            for (int i = 0; i < _states.Count; i++)
            {
                Spacecraft c = _states[i].Craft;
                if (c != null && c.netId == netId) return _states[i];
            }
            return null;
        }

        // Same sender lookup BaltazarPD uses: the connection's player object, else the flight owner's connection.
        private static IPlayer FindSender(NetworkConnection conn, SpacecraftGroup group)
        {
            if (conn == null) return null;
            if (conn.identity != null)
            {
                SkirmishPlayer p = conn.identity.GetComponent<SkirmishPlayer>();
                if (p != null) return p;
            }
            IPlayer owner = group.OwnedBy;
            if (owner != null && owner.Connection != null && owner.Connection == conn) return owner;
            return null;
        }

        // Open item from the handoff: which transform component craft prefabs carry. Logged on every take.
        private static string DescribeSync(Spacecraft craft)
        {
            var sb = new StringBuilder();
            foreach (NetworkBehaviour nb in craft.GetComponents<NetworkBehaviour>())
            {
                string n = nb.GetType().Name;
                if (n.IndexOf("Transform", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(nb.GetType().FullName);
                if (nb is SplineNetworkTransform s) sb.Append(" (ServerSendInterval ").Append(s.ServerSendInterval).Append(')');
            }
            return sb.Length > 0 ? sb.ToString() : "none found";
        }

        // ------------------------------------------------------------------ tick

        internal static void FixedTick()
        {
            if (!NetworkServer.active)
            {
                if (_wasActive) ClearAll();
                _handlerTimer = 0f;
                return;
            }
            _wasActive = true;

            _handlerTimer -= Time.fixedDeltaTime;
            if (_handlerTimer <= 0f)
            {
                _handlerTimer = HandlerRefreshInterval;
                CraftPilotNet.RegisterServerHandlers();
            }

            if (_states.Count == 0) return;

            bool broadcast = false;
            _broadcastTimer -= Time.fixedDeltaTime;
            if (_broadcastTimer <= 0f)
            {
                _broadcastTimer = BroadcastInterval;
                broadcast = true;
            }

            _release.Clear();
            for (int i = 0; i < _states.Count; i++)
            {
                PilotState st = _states[i];
                Reason why = Check(st);
                if (why != Reason.None)
                {
                    _release.Add((st, why));
                    continue;
                }
                try
                {
                    Drive(st);
                }
                catch (Exception e)
                {
                    Debug.LogError("[CraftPilot] Drive failed, releasing: " + e);
                    _release.Add((st, Reason.CraftLost));
                    continue;
                }
                if (broadcast) Broadcast(st, true, Reason.None);
            }
            for (int i = 0; i < _release.Count; i++)
                Release(_release[i].st, _release[i].why);
            _release.Clear();
        }

        private static Reason Check(PilotState st)
        {
            Spacecraft craft = st.Craft;
            if (craft == null || st.Movement == null || craft.IsDead || !craft.gameObject.activeInHierarchy) return Reason.CraftLost;
            if (GameOver()) return Reason.GameOver;
            // Wit 2026-12-18: bingo fuel forces RTB even while piloted. Vanilla's per-tick CheckFuelRTB starts it
            // (ReturnToBaseStatus.Returning + Bingo); the AI takes over and the pilot rides along.
            SpacecraftGroup.ReturnToBaseStatus rtb = craft.Group != null ? craft.Group.RTBStatus : default;
            if (rtb.Returning && rtb.Bingo) return Reason.ReturningToBase;
            if (!craft.IsFlying) return Reason.NotFlying;
            if (craft.Group == null || craft.Group.LeadCraft != craft) return Reason.NotLead;
            if (st.Conn == null || !NetworkServer.connections.ContainsKey(st.Conn.connectionId)) return Reason.Disconnected;
            if (Time.time - st.LastInputTime > InputTimeout) return Reason.NoInput;
            return Reason.None;
        }

        private static void Drive(PilotState st)
        {
            BaseCraftMovement m = st.Movement;
            Transform t = st.Craft.transform;

            // Held inputs (gun trigger, afterburner) are let go when the pilot's packets stop.
            if (Time.unscaledTime - st.LastInputReal > HeldInputTimeout)
            {
                st.Trigger = false;
                st.Afterburner = false;
                st.Keys = NewtonKeys.None; // no burning on with a vanished pilot (momentum is kept)
            }

            CraftPilotPatches.Driving = true;
            try
            {
                // Vanilla orders pick the flight mode; with orders blocked the flight sits in Idle (idle speed cap).
                // Lift it to Cruise so 100 % throttle = cruise speed; checked every tick because an order ending can
                // drop it back. SpacecraftGroup.FlightMode setter is server-only and pushes the mode to the wingmen.
                SpacecraftGroup g = st.Craft.Group;
                if (g != null && g.FlightMode == BaseCraftMovement.MovementMode.Idle)
                {
                    if (!st.SavedGroupMode.HasValue) st.SavedGroupMode = g.FlightMode;
                    g.FlightMode = BaseCraftMovement.MovementMode.Cruise;
                }

                // Afterburner: vanilla BaseCraftMovement.AfterburnerEnabled = (Combat, or Cruise with
                // SpacecraftGroup.AfterburnerEnabled) and not at bingo fuel; it raises MaxSpeed and Throttle.
                // The group setter is [Server] and a SyncVar, so the wingmen and every client follow it.
                if (g != null && g.Network_afterburnerEnabled != st.Afterburner)
                {
                    if (!st.SavedAfterburner.HasValue) st.SavedAfterburner = g.Network_afterburnerEnabled;
                    g.AfterburnerEnabled = st.Afterburner;
                }

                // Hold the lead in Cruise: Combat (from a lock or an attack order) would mean afterburner always on.
                // In Cruise only the group setting above, i.e. the pilot's Shift toggle, turns it on.
                // BaseCraftMovement.FlightMode: public, setter server-only SyncVar (verified 2026-12-18).
                if (m.FlightMode != BaseCraftMovement.MovementMode.Cruise) m.FlightMode = BaseCraftMovement.MovementMode.Cruise;

                Vector3 heading = t.forward;
                if (st.Mode == DriveMode.Newtonian)
                {
                    DriveNewtonian(st);
                    // Wingmen follow where the lead is GOING (it may fly sideways or backwards).
                    Vector3 v = m.Velocity;
                    if (v.sqrMagnitude > 1f) heading = v.normalized;
                }
                else
                {
                    m.FaceDirection(st.Aim, st.Up); // vanilla turn rate (FighterMovement -> protected FaceDirection)
                    float limit = st.Throttle * m.MaxSpeed;
                    Vector3 thrust = st.Throttle > 0.01f ? t.forward : Vector3.zero; // zero: vanilla clamp slows us down
                    CraftPilotAccess.ThrustTowards(m, thrust, m.MotorPower * m.Throttle, limit);
                }

                CraftPilotAccess.SetNavTargetPos(m, t.position + heading * NavLeadDistance);

                // Lock upkeep: a lost track ends the lock (vanilla then clears the attack target itself); anything
                // else that changed the attack target is put back.
                if (st.Lock != null && (!st.Lock.IsValid || st.Lock.Trackable == null || st.Lock.Trackable.IsDestroyed))
                {
                    st.Lock = null;
                    if (st.Conn != null) st.Conn.Send(new PilotFeedbackMessage { CraftNetId = st.Craft.netId, Code = (byte)Feedback.Unlocked }, Channels.Reliable);
                }
                else if (st.Lock != null && st.Craft.AttackTarget != st.Lock) SetLock(st, st.Lock);

                // TurretLock upkeep: a lost or destroyed track ends it.
                ITrack tl = st.Marker != null ? st.Marker.TurretLock : null;
                if (tl != null && (!tl.IsValid || tl.IsSuperseded || tl.Trackable == null || tl.Trackable.IsDestroyed))
                {
                    st.Marker.TurretLock = null;
                    if (st.Conn != null) st.Conn.Send(new PilotFeedbackMessage { CraftNetId = st.Craft.netId, Code = (byte)Feedback.TurretUnlocked }, Channels.Reliable);
                }
            }
            finally
            {
                CraftPilotPatches.Driving = false;
            }
        }

        // Newtonian driver, one physics tick (server). Same model as Viper Doctrine's solver (verified in its
        // FlightSteering.Solve / Turn): velocity changed directly on the body, drag = its NewtonianDrag, nose turned
        // by vanilla FaceDirection (RotateTowards at the craft's effective turn rate, sets the attitude thruster FX),
        // over-cap bleed like vanilla ThrustTowards, _lastLateralThrust / _lastSpeed left as ThrustTowards would.
        private static void DriveNewtonian(PilotState st)
        {
            BaseCraftMovement m = st.Movement;
            Transform t = st.Craft.transform;
            Rigidbody body = m.Body;
            float dt = Time.fixedDeltaTime;
            if (body == null || body.isKinematic || dt <= 0f)
            {
                m.FaceDirection(st.Aim, st.Up);
                return;
            }

            float drag = CraftPilotViper.Drag;
            if (!st.SavedDrag.HasValue) st.SavedDrag = body.drag;
            if (body.drag != drag) body.drag = drag;
            float accel = body.mass > 0f ? Mathf.Max(0f, m.MotorPower * m.Throttle) / body.mass : 0f; // main engine, u/s^2
            float rcs = accel * CraftPilotViper.RcsFraction;
            NewtonKeys k = st.Keys;

            Vector3 vel = body.velocity;
            Vector3 before = vel;
            Vector3 thrust = Vector3.zero; // acceleration this tick, world space

            if ((k & NewtonKeys.Brake) != 0)
            {
                // S: flip and kill velocity. Mouse aim is ignored while S is held.
                float speed = vel.magnitude;
                if (speed > BrakeStopSpeed)
                {
                    Vector3 retro = -vel / speed;
                    Vector3 up = Vector3.ProjectOnPlane(st.Up, retro);
                    if (up.sqrMagnitude < 1e-4f) up = Vector3.ProjectOnPlane(t.up, retro);
                    if (up.sqrMagnitude < 1e-4f) up = t.forward;
                    m.FaceDirection(retro, up.normalized);

                    Vector3 fwd = t.forward;
                    if (Vector3.Angle(fwd, retro) <= BrakeCone)
                    {
                        float along = Mathf.Max(0f, Vector3.Dot(vel, -fwd)); // what the main engine can take off
                        thrust += fwd * Mathf.Min(accel, along / dt);
                    }
                    Vector3 side = Vector3.ProjectOnPlane(vel, fwd);
                    thrust += Vector3.ClampMagnitude(-side / dt, rcs);
                }
                else vel = Vector3.zero;
            }
            else
            {
                m.FaceDirection(st.Aim, st.Up);
                if ((k & NewtonKeys.Burn) != 0) thrust += t.forward * accel;
                Vector3 strafe = Vector3.zero;
                if ((k & NewtonKeys.Left) != 0) strafe -= t.right;
                if ((k & NewtonKeys.Right) != 0) strafe += t.right;
                if ((k & NewtonKeys.Up) != 0) strafe += t.up;
                if ((k & NewtonKeys.Down) != 0) strafe -= t.up;
                if (strafe.sqrMagnitude > 1e-4f) thrust += strafe.normalized * rcs;
            }

            vel += thrust * dt;

            float cap = Mathf.Max(0f, m.MaxSpeed);
            float spd = vel.magnitude;
            if (spd > cap && spd > 1e-4f)
            {
                float allowed = cap;
                float last = CraftPilotAccess.LastSpeed(m);
                if (CraftPilotViper.OverCapBleed && last > cap)
                    allowed = Mathf.Max(cap, last * (1f - dt * CraftPilotAccess.SlowdownRate(m)));
                if (allowed < spd)
                {
                    vel *= allowed / spd;
                    spd = allowed;
                }
            }
            if (vel != before) body.velocity = vel;
            CraftPilotAccess.SetThrustState(m, thrust.sqrMagnitude > 1e-8f ? thrust.normalized : Vector3.zero, spd);
        }

        private static void ClearAll()
        {
            _wasActive = false;
            for (int i = 0; i < _states.Count; i++)
            {
                PilotState st = _states[i];
                if (st.Marker != null) { st.Marker.IsPiloted = false; st.Marker.TurretLock = null; } // TurretLock only lives while piloted
                if (st.Spline != null) st.Spline.ServerSendInterval = st.VanillaInterval;
            }
            _states.Clear();
            _byMovement.Clear();
        }
    }
}
