// RuntimeWireCommandSeeker - the seeker on the flying missile.
//
// Inherits RuntimeMissileSeeker (not RuntimeCommandSeeker): vanilla's jam check lives in the
// private RuntimeCommandSeeker.UpdateTrack, so a subclass could not switch it off.
//
// Guidance while the wire is intact = vanilla command seeker behaviour:
//  - follow the launching ship's own sensor track of the target (+ synced aim offset)
//  - Visual / BearingOnly tracks are dropped, superseded tracks are followed to the new track
//  - Jammable mode only: comms path from the ship; jammed / connection closed drops the track,
//    and a missing or jammed path makes the missile veer off and count as softkilled.
//
// Wire (server-authoritative, checked every CheckInterval seconds of game time):
//  - cut if the launcher is gone or its Trackable.IsDestroyed
//  - cut if wire length is exceeded (straight line or along the drawn trail, per descriptor)
//  - cut if the wire hits something whose category is enabled
//  - cut by explosions, reported by the Harmony patches through WireRegistry
//  The wire is a trail: the missile drops a point every PointInterval seconds (fixed in world
//  space, at most MaxPoints, oldest dropped first). Wire = start -> trail points -> missile.
//  Every machine builds its own trail from the missile's movement (no network data); the
//  server's trail is the one used for cuts, clients' trails are only drawn.
//  Once cut, stays cut. The search then returns NotFound forever = vanilla "ship lost target",
//  except that it never reacquires.
//
// Networking without the Mirror Weaver: hand-written SerializeSyncVars / DeserializeSyncVars,
// same structure as vanilla's woven code. RuntimeMissileSeeker uses dirty bits 1, 2, 4.
// This class uses 8 (target offset), 16 (wire cut) and 32 (wire start point).
//
// Wire start point: the server sets it when a ship's MissileEjector spawns the missile
// (WireStartPatch): the center of all cells of that launcher, stored relative to the
// launching ship so it follows the ship. Without it (craft pylons, patch missing) the line
// starts at the launcher's center (for craft-fired missiles that is the craft itself).

using System.Collections.Generic;
using System.Xml;
using Game;
using Game.EWar;
using Game.Sensors;
using Mirror;
using Munitions;
using Munitions.ModularMissiles;
using Munitions.ModularMissiles.Descriptors;
using Munitions.ModularMissiles.Descriptors.Seekers;
using Munitions.ModularMissiles.Runtime;
using Munitions.ModularMissiles.Runtime.Seekers;
using Ships;
using Ships.Controls;
using UnityEngine;
using Utility;

namespace AndrakeWireSeeker
{
    public class RuntimeWireCommandSeeker : RuntimeMissileSeeker
    {
        private const ulong DirtyBitTargetOffset = 8UL;
        private const ulong DirtyBitWireCut = 16UL;
        private const ulong DirtyBitWireStart = 32UL;

        // 0 = ship hulls/parts, 9 = terrain / sight blockers, 19 = munitions.
        // Triggers are ignored (layer 11 component volumes, layer 22 fuze triggers).
        private const int WireLayerMask = (1 << 0) | (1 << 9) | (1 << 19);

        private static readonly RaycastHit[] _hitBuffer = new RaycastHit[32];

        [SerializeField] private WireCommandSeekerDescriptor _desc;
        [SerializeField] private Communicator _comms;          // jammable mode only
        [SerializeField] private SimpleCommsAntenna _antenna;  // jammable mode only
        [SerializeField] private float _wireLengthUnits;       // baked at pattern time, game units
        [SerializeField] private float _wireMaxHP;             // baked at pattern time (0 = explosions cut at once)
        private float _wireHP;                                 // server only, current HP

        // Synced state.
        private Vector3 _targetOffset = Vector3.zero;  // bit 8
        private bool _wireCut;                          // bit 16
        private bool _hasWireStart;                     // bit 32
        private Vector3 _wireStartLocal = Vector3.zero; // bit 32, in the launcher's local space

        // Local state.
        private ITrack _targetedTrack;
        private ISensorTrackable _threatOn;
        private ISensorProvider _sensorProvider;
        private ICommPath _commPath;
        private bool _launched;
        private float _nextCheckTime;
        private LineRenderer _line;
        private bool _lineShownLastFrame;
        private Vector3 _lastLineStart;
        private float _looseEndTime = -1f;
        private Vector3 _looseOffset;
        // One dropped wire point. Its position drifts: Position + Drift * (now - DropTime).
        private struct WirePoint
        {
            public Vector3 Position;
            public Vector3 Drift;     // game units per second
            public float DropTime;
            public Vector3 Current(float now) => Position + Drift * (now - DropTime);
        }

        private readonly List<WirePoint> _trail = new List<WirePoint>();
        private float _nextPointTime;
        private int _pointCounter;
        private static readonly List<Vector3> _pathBuffer = new List<Vector3>(80);

        // ----------------------------------------------------------------- setup

        internal void SetBakedWireLength(float gameUnits) => _wireLengthUnits = gameUnits;
        internal void SetBakedWireHP(float hp) => _wireMaxHP = hp;
        internal float WireMaxHP => _wireMaxHP;

        internal bool WireCut => _wireCut;

        // Wire length in game units, baked at pattern time (also set on the pattern missile).
        internal float WireLengthUnits => _wireLengthUnits;

        public override void OnAdded(ModularMissile missile, MissileComponentDescriptor descriptor)
        {
            base.OnAdded(missile, descriptor);
            _desc = descriptor as WireCommandSeekerDescriptor;
            if (_desc != null && _desc.Jammable)
            {
                _comms = ((Component)missile).GetComponent<Communicator>();
                _antenna = missile.GameObj.AddComponent<SimpleCommsAntenna>();
            }
        }

        protected override void OnDestroy()
        {
            WireRegistry.Unregister(this);
            base.OnDestroy();
            _targetedTrack = null;
            _threatOn = null;
            _sensorProvider = null;
            _commPath = null;
        }

        // ----------------------------------------------------------------- seeker properties

        public override ICommsAntenna Antenna => _antenna != null ? (ICommsAntenna)_antenna : null;

        public override float TrackBackoff => _desc != null ? _desc.TerminalPhaseDistance : 0f;

        public override ISensorTrackable CurrentTarget => _wireCut ? null : _targetedTrack?.Trackable;

        public override ITrack CurrentTargetTrack => _wireCut ? null : _targetedTrack;

        public override bool CurrentlyJammed
        {
            get
            {
                if (_desc == null || !_desc.Jammable || _wireCut) return false;
                return _commPath == null || _commPath.DirectConnectionJammed;
            }
        }

        public override bool CheckTargetAspect(Vector3 firingPosition, ISensorTrackable target) => true;

        // ----------------------------------------------------------------- lifecycle

        public override void OnLaunched(ILaunchingPlatform platform, bool forceHotLaunch, bool immediateSearching)
        {
            // Vanilla command seeker passes "descriptor present" as immediateSearching.
            base.OnLaunched(platform, forceHotLaunch, _desc != null);
            RefreshProvider();

            _launched = true;
            _nextCheckTime = 0f;
            _trail.Clear();
            _pointCounter = 0;
            _nextPointTime = Time.time + (_desc != null ? Mathf.Max(0.05f, _desc.PointInterval) : 1f);
            _wireHP = _wireMaxHP;

            if (isServer && !_wireCut)
                WireRegistry.Register(this);
        }

        protected override void ResetSeeker()
        {
            base.ResetSeeker();
            ClearThreat();
            _targetedTrack = null;
            SyncTargetOffset = Vector3.zero;
            SyncWireCut = false;
            _sensorProvider = null;
            CloseCommPath();
            _launched = false;
            _nextCheckTime = 0f;
            SetWireStart(false, Vector3.zero);
            WireRegistry.Unregister(this);
            SetLineVisible(false);
            _lineShownLastFrame = false;
            _looseEndTime = -1f;
            _looseOffset = Vector3.zero;
            _trail.Clear();
            _pointCounter = 0;
            _nextPointTime = 0f;
            _wireHP = _wireMaxHP;
        }

        public override void SetTrackTarget(TrackIdentifier target, Vector3 initialPosition)
        {
            base.SetTrackTarget(target, initialPosition);
            RefreshProvider();
            UpdateTrack();
        }

        public override Vector3? InitialTargetPosition()
        {
            RefreshProvider();
            ITrack track = _targetedTrack;
            return track != null ? new Vector3?(track.KnownPosition) : _trackTargetInitialPos;
        }

        public override WaypointPath CruisePathToTarget(Vector3? trackDoglegPoint)
        {
            if (!trackDoglegPoint.HasValue) return null;
            IImbuedObjectSource launcher = GetLauncher();
            if (launcher == null) return null;
            WaypointPath path = new WaypointPath(new List<Vector3> { launcher.Position, trackDoglegPoint.Value });
            path.NextWaypoint();
            return path;
        }

        // ----------------------------------------------------------------- guidance

        protected override SeekerSearchResult SearchForTargetInternal(
            IReadOnlyList<RuntimeMissileSeeker> validators,
            out Vector3 position,
            out Vector3 velocity,
            out Vector3 acceleration)
        {
            if (_wireCut || _desc == null)
            {
                if (_wireCut) DropTrackAfterCut();
                position = Vector3.zero;
                velocity = Vector3.zero;
                acceleration = Vector3.zero;
                return SeekerSearchResult.NotFound;
            }

            if (_sensorProvider == null || (_desc.Jammable && _commPath == null))
                RefreshProvider();
            UpdateTrack();

            if (_targetedTrack != null && _targetedTrack.IsValid)
            {
                position = _targetedTrack.KnownPosition + _targetedTrack.Trackable.Rotation * _targetOffset;
                velocity = _targetedTrack.AbsoluteVelocity;
                acceleration = _targetedTrack.Acceleration;

                // Miss turnaround, identical to vanilla (including vanilla's absolute
                // "direction * 200" aim point).
                Vector3 toAim = transform.position.To(position);
                if (Vector3.Dot(transform.forward, toAim) < 0f && toAim.magnitude < _desc.MissTurnaroundDistance)
                {
                    position = toAim.normalized * 200f;
                    velocity = Vector3.zero;
                }
                return SeekerSearchResult.Found;
            }

            if (_desc.Jammable && (_commPath == null || _commPath.DirectConnectionJammed))
            {
                GetVeerOffTarget(out position, out velocity);
                acceleration = Vector3.zero;
                WasSoftkilled = true;
                return SeekerSearchResult.Jammed;
            }

            position = Vector3.zero;
            velocity = Vector3.zero;
            acceleration = Vector3.zero;
            return SeekerSearchResult.NotFound;
        }

        public override SeekerValidationResult ValidateTargetInternal(ISensorTrackable target)
        {
            if (target == null || _wireCut || _desc == null)
                return SeekerValidationResult.NotEvaluated;
            if (_sensorProvider == null || (_desc.Jammable && _commPath == null))
                RefreshProvider();
            UpdateTrack();
            if (_targetedTrack == null)
                return SeekerValidationResult.NotEvaluated;
            return Vector3.Distance(target.Position, _targetedTrack.KnownPosition)
                   <= Vector3.Distance(_targetedTrack.KnownPosition, _targetedTrack.Trackable.Position)
                ? SeekerValidationResult.Pass
                : SeekerValidationResult.Fail;
        }

        private void RefreshProvider()
        {
            if (_desc == null) return;
            IImbuedObjectSource launcher = GetLauncher();
            if (launcher == null) return;
            if (_sensorProvider == null)
                _sensorProvider = launcher.Sensors;
            if (_desc.Jammable && _commPath == null)
                _commPath = launcher.GetCommsPath(_comms);
        }

        // Same rules as vanilla RuntimeCommandSeeker.UpdateTrack, with the comms part only in
        // jammable mode.
        private void UpdateTrack()
        {
            if (_sensorProvider == null || _desc == null) return;

            if (_desc.Jammable)
            {
                if (_commPath == null) return;
                if (_commPath.DirectConnectionJammed || !_commPath.ConnectionOpen)
                {
                    _targetedTrack = null; // vanilla keeps the threat registered here
                    return;
                }
            }

            if (_targetedTrack == null)
            {
                if (_trackTargetID.HasValue)
                    _targetedTrack = _sensorProvider.GetSensorTrack(_trackTargetID.Value);
                if (isServer && _targetedTrack != null)
                {
                    SyncTargetOffset = (_targetedTrack.Trackable.RandomPointInBounds() ?? Vector3.zero) * 0.8f;
                    SetThreat(_targetedTrack.Trackable);
                }
                return;
            }

            if (_targetedTrack.Mode == TrackingMode.Visual || _targetedTrack.Mode == TrackingMode.BearingOnly)
            {
                _targetedTrack = null;
                return;
            }

            if (!_targetedTrack.IsValid)
            {
                if (_targetedTrack.IsSuperseded)
                {
                    _targetedTrack = _targetedTrack.NewTrack;
                }
                else
                {
                    ClearThreat();
                    _targetedTrack = null;
                }
            }
        }

        // Threat bookkeeping: added on the server when a track is acquired, removed when the
        // track is lost for good, the wire is cut, or the seeker resets. Only removes what it added.
        private void SetThreat(ISensorTrackable trackable)
        {
            if (trackable == _threatOn) return;
            ClearThreat();
            if (trackable == null || !isServer) return;
            trackable.AddThreat(Missile);
            _threatOn = trackable;
        }

        private void ClearThreat()
        {
            if (_threatOn == null) return;
            if (!WireUtil.IsGone(_threatOn) && !WireUtil.IsGone(Missile))
                _threatOn.RemoveThreat(Missile);
            _threatOn = null;
        }

        private void DropTrackAfterCut()
        {
            if (_targetedTrack == null && _threatOn == null) return;
            ClearThreat();
            _targetedTrack = null;
        }

        private void CloseCommPath()
        {
            if (_commPath == null) return;
            _commPath.Close();
            _commPath = null;
        }

        private IImbuedObjectSource GetLauncher()
        {
            ModularMissile missile = Missile;
            if (missile == null) return null;
            IImbuedObjectSource launcher = missile.LaunchedFrom;
            return WireUtil.IsGone(launcher) ? null : launcher;
        }

        // ----------------------------------------------------------------- wire (server)

        private void FixedUpdate()
        {
            if (!_launched || _wireCut || _desc == null) return;
            UpdateTrail(); // server and clients
            if (!isServer) return;
            if (Time.time < _nextCheckTime) return;
            _nextCheckTime = Time.time + Mathf.Max(0.02f, _desc.CheckInterval);

            // Safety net: make sure the explosion registry knows this wire even if OnLaunched
            // or a save load ran before the missile counted as server-side (Register dedupes).
            WireRegistry.Register(this);

            string reason = CheckWire();
            if (reason != null)
                CutWire(reason);
        }

        private void UpdateTrail()
        {
            if (Time.time < _nextPointTime) return;
            _nextPointTime = Time.time + Mathf.Max(0.05f, _desc.PointInterval);
            int max = Mathf.Max(0, _desc.MaxPoints);
            if (max == 0) { _trail.Clear(); return; } // 0 = straight wire, no trail
            _trail.Add(new WirePoint
            {
                Position = transform.position,
                Drift = PointDrift(_pointCounter),
                DropTime = Time.time
            });
            _pointCounter++;
            while (_trail.Count > max)
                _trail.RemoveAt(0); // oldest point goes: the wire runs straight from the start to the next one
        }

        // Slow random drift for point number "index". Seeded from the missile's network id and the
        // point number, so the server and every client give the same point the same drift
        // without sending anything over the network.
        private Vector3 PointDrift(int index)
        {
            float speed = _desc.PointDriftSpeed;
            if (speed <= 0f) return Vector3.zero;
            System.Random rng = new System.Random(unchecked((int)(netId * 73856093u) ^ (index * 19349663)));
            // Uniform direction on a sphere.
            float z = (float)(rng.NextDouble() * 2.0 - 1.0);
            float a = (float)(rng.NextDouble() * 2.0 * System.Math.PI);
            float r = Mathf.Sqrt(1f - z * z);
            Vector3 dir = new Vector3(r * Mathf.Cos(a), r * Mathf.Sin(a), z);
            float spread = Mathf.Clamp01(_desc.PointDriftSpread);
            float factor = 1f + spread * (float)(rng.NextDouble() * 2.0 - 1.0);
            return dir * speed * factor;
        }

        // Fills buf with the wire's points: start, trail (oldest first), missile.
        private void BuildPath(Vector3 start, List<Vector3> buf)
        {
            buf.Clear();
            buf.Add(start);
            float now = Time.time;
            for (int i = 0; i < _trail.Count; i++)
                buf.Add(_trail[i].Current(now));
            buf.Add(transform.position);
        }

        // Returns why the wire is cut, or null if it is intact.
        private string CheckWire()
        {
            IImbuedObjectSource launcher = GetLauncher();
            if (launcher == null)
                return "launcher gone";

            ISensorTrackable launcherTrackable = launcher.Trackable;
            if (!WireUtil.IsGone(launcherTrackable) && launcherTrackable.IsDestroyed)
                return "launcher destroyed";

            Vector3 start = GetWireStartWorld(launcher);
            Vector3 end = transform.position;

            float length;
            BuildPath(start, _pathBuffer);
            if (_desc.LengthMode == WireLengthMode.Trail)
            {
                length = 0f;
                for (int i = 0; i < _pathBuffer.Count - 1; i++)
                    length += Vector3.Distance(_pathBuffer[i], _pathBuffer[i + 1]);
            }
            else
            {
                length = Vector3.Distance(start, end);
            }

            if (length > _wireLengthUnits)
                return $"too long ({length * 10f:N0} m > {_wireLengthUnits * 10f:N0} m)";

            for (int i = 0; i < _pathBuffer.Count - 1; i++)
            {
                string blocker;
                if (FindBlockingHit(launcher, _pathBuffer[i], _pathBuffer[i + 1], out blocker))
                    return $"blocked by {blocker} (segment {i + 1} of {_pathBuffer.Count - 1})";
            }

            return null;
        }

        private bool FindBlockingHit(IImbuedObjectSource launcher, Vector3 start, Vector3 end, out string description)
        {
            description = null;
            Vector3 delta = end - start;
            float distance = delta.magnitude;
            if (distance < 0.01f) return false;

            int count = Physics.RaycastNonAlloc(start, delta / distance, _hitBuffer, distance,
                WireLayerMask, QueryTriggerInteraction.Ignore);

            Transform launcherTransform = launcher.transform;
            Transform launcherRoot = launcherTransform != null ? launcherTransform.root : null;
            Transform ownRoot = transform.root;

            for (int i = 0; i < count; i++)
            {
                Collider col = _hitBuffer[i].collider;
                if (col == null) continue;
                Transform root = col.transform.root;
                if (root == launcherRoot || root == ownRoot) continue;

                WireHitCategory category = Classify(root);
                bool cuts = _desc.CutsWire(category);

                if (_desc.DebugLogHits)
                    Debug.Log($"[AndrakeWire] {name}: wire touches '{root.name}' (collider '{col.name}', layer {col.gameObject.layer}) = {category}, cuts: {cuts}");

                if (cuts)
                {
                    description = $"{category} '{root.name}'";
                    return true;
                }
            }
            return false;
        }

        // Same lookups vanilla uses: transform.root -> ISensorTrackable (what it is),
        // IOwned.GetIFF (friend or foe, as in Missile.ProcessCollision).
        private WireHitCategory Classify(Transform root)
        {
            ISensorTrackable trackable = root.GetComponent<ISensorTrackable>();
            if (trackable == null)
                return WireHitCategory.Terrain;

            bool friendly = false;
            IOwned owned = root.GetComponent<IOwned>();
            if (owned != null)
            {
                IFF iff = owned.GetIFF(OwnedBy);
                friendly = iff == IFF.Friendly || iff == IFF.Mine;
            }

            ContactClassification type = trackable.ContactType;
            bool small = type == ContactClassification.Missile
                         || type == ContactClassification.SmallCraft
                         || type == ContactClassification.Lifeboat;

            if (small)
                return friendly ? WireHitCategory.FriendlyMissileOrCraft : WireHitCategory.EnemyMissileOrCraft;
            return friendly ? WireHitCategory.FriendlyShip : WireHitCategory.EnemyShip;
        }

        private void CutWire(string reason)
        {
            if (_wireCut) return;
            SyncWireCut = true;
            DropTrackAfterCut();
            CloseCommPath();
            WireRegistry.Unregister(this);
            if (_desc != null && _desc.DebugLogHits)
                Debug.Log($"[AndrakeWire] {name}: wire CUT - {reason}");
        }

        // Called by WireRegistry (server only) for every reported explosion.
        // Damage = type damage x (1 - distance / radius), distance to the NEAREST point of the
        // wire, so one explosion damages the wire once. Wire HP 0 = any reaching explosion cuts.
        internal void TestExplosionSphere(Vector3 center, float radius, WireExplosionType type)
        {
            if (!BuildExplosionPath()) return;
            float r = radius * _desc.ExplosionRadiusFactor;
            if (r <= 0f) return;
            float nearest = float.MaxValue;
            for (int i = 0; i < _pathBuffer.Count - 1; i++)
                nearest = Mathf.Min(nearest, WireUtil.DistancePointToSegment(center, _pathBuffer[i], _pathBuffer[i + 1]));
            if (nearest > r) return;
            ApplyExplosion(type, nearest, r, $"{type} at {center} (radius {r * 10f:N0} m, wire {nearest * 10f:N0} m away)");
        }

        internal void TestExplosionCone(Vector3 apex, Vector3 direction, float halfAngleDeg, float length, WireExplosionType type)
        {
            if (!BuildExplosionPath()) return;
            float l = length * _desc.ExplosionRadiusFactor;
            if (l <= 0f) return;
            float nearest = float.MaxValue;
            for (int i = 0; i < _pathBuffer.Count - 1; i++)
            {
                if (WireUtil.ConeTouchesSegment(apex, direction, halfAngleDeg, l, _pathBuffer[i], _pathBuffer[i + 1]))
                    nearest = Mathf.Min(nearest, WireUtil.DistancePointToSegment(apex, _pathBuffer[i], _pathBuffer[i + 1]));
            }
            if (nearest > l) return;
            ApplyExplosion(type, nearest, l, $"{type} burst at {apex} (length {l * 10f:N0} m, half-angle {halfAngleDeg:N0}, wire {nearest * 10f:N0} m away)");
        }

        private void ApplyExplosion(WireExplosionType type, float distance, float reach, string what)
        {
            if (_wireMaxHP <= 0f)
            {
                CutWire(what);
                return;
            }
            float falloff = _desc.DamageFalloff ? Mathf.Clamp01(1f - distance / reach) : 1f;
            float damage = _desc.DamageFor(type) * falloff;
            if (damage <= 0f) return;
            _wireHP -= damage;
            if (_desc.DebugLogHits)
                Debug.Log($"[AndrakeWire] {name}: wire hit by {what}: {damage:N1} damage, HP {Mathf.Max(0f, _wireHP):N1}/{_wireMaxHP:N1}");
            if (_wireHP <= 0f)
                CutWire("destroyed by " + what);
        }

        private bool BuildExplosionPath()
        {
            if (!_launched || _wireCut || _desc == null || !_desc.CutByExplosions || !isServer) return false;
            IImbuedObjectSource launcher = GetLauncher();
            if (launcher == null) return false;
            BuildPath(GetWireStartWorld(launcher), _pathBuffer);
            return true;
        }

        // ----------------------------------------------------------------- visual (clients)

        private void LateUpdate()
        {
            if (!NetworkClient.active) return; // never on a headless server

            // Own team always sees its wires. Everyone else (enemies, spectators) only if the
            // descriptor allows it AND the missile itself is visible to this player
            // (vanilla Missile.IsVisible, from TargetableLookaheadMunition), so the line never
            // reveals a missile the player has not detected.
            bool ownTeam = OwnedBy != null && OwnedBy.IsOnLocalPlayerTeam;
            ModularMissile missile = Missile;
            bool allowed = _launched && _desc != null && _desc.WireMaterial != null
                           && (ownTeam || (_desc.ShowWireToEnemies && missile != null && missile.IsVisible));
            if (!allowed)
            {
                _lineShownLastFrame = false;
                SetLineVisible(false);
                return;
            }

            if (!_wireCut)
            {
                IImbuedObjectSource launcher = GetLauncher();
                if (launcher == null)
                {
                    // Launcher gone: the server cuts the wire on its next check.
                    // Keep the last start point so the loose piece can still be shown.
                    SetLineVisible(false);
                    return;
                }
                Vector3 start = GetWireStartWorld(launcher);
                BuildPath(start, _pathBuffer);
                DrawPath(_pathBuffer, 1f);
                // The loose piece after a cut points back to the newest trail point (or the start).
                _lastLineStart = _trail.Count > 0 ? _trail[_trail.Count - 1].Current(Time.time) : start;
                _lineShownLastFrame = true;
                return;
            }

            // Wire cut: a loose piece stays on the missile, pointing back where the wire ran,
            // and fades out. Only if this client actually saw the intact wire.
            if (_lineShownLastFrame && _looseEndTime < 0f)
            {
                Vector3 back = _lastLineStart - transform.position;
                float length = Mathf.Min(back.magnitude, _desc.LoosePieceLengthUnits);
                _looseOffset = back.sqrMagnitude > 1e-6f ? back.normalized * length : Vector3.zero;
                _looseEndTime = Time.time + Mathf.Max(0f, _desc.LoosePieceSeconds);
            }
            _lineShownLastFrame = false;

            if (_looseEndTime > 0f && Time.time < _looseEndTime && _looseOffset != Vector3.zero)
            {
                float fade = (_looseEndTime - Time.time) / Mathf.Max(0.01f, _desc.LoosePieceSeconds);
                Vector3 missilePos = transform.position;
                DrawLine(missilePos + _looseOffset, missilePos, fade);
                return;
            }
            SetLineVisible(false);
        }

        private void DrawLine(Vector3 start, Vector3 end, float alphaFactor)
        {
            _pathBuffer.Clear();
            _pathBuffer.Add(start);
            _pathBuffer.Add(end);
            DrawPath(_pathBuffer, alphaFactor);
        }

        private void DrawPath(List<Vector3> points, float alphaFactor)
        {
            if (_line == null) CreateLine();
            Color c = _desc.WireColor;
            c.a *= Mathf.Clamp01(alphaFactor);
            _line.startColor = _line.endColor = c;
            _line.enabled = true;
            if (_line.positionCount != points.Count)
                _line.positionCount = points.Count;
            for (int i = 0; i < points.Count; i++)
                _line.SetPosition(i, points[i]);
        }

        // Start of the wire: launcher cell center if the server set one, else the launcher's center.
        private Vector3 GetWireStartWorld(IImbuedObjectSource launcher)
        {
            Transform t = launcher.transform;
            if (_hasWireStart && t != null)
                return t.TransformPoint(_wireStartLocal);
            return launcher.Position;
        }

        // Server: called by WireStartPatch with the world-space center of the launcher's cells.
        internal void SetWireStartWorld(Vector3 worldPoint)
        {
            if (!isServer) return;
            IImbuedObjectSource launcher = GetLauncher();
            Transform t = launcher != null ? launcher.transform : null;
            if (t == null) return;
            SetWireStart(true, t.InverseTransformPoint(worldPoint));
            if (_desc != null && _desc.DebugLogHits)
                Debug.Log($"[AndrakeWire] {name}: wire start set at launcher-local {_wireStartLocal}");
        }

        private void SetWireStart(bool has, Vector3 local)
        {
            // Both values travel under one dirty bit.
            if (_hasWireStart == has && _wireStartLocal == local) return;
            _hasWireStart = has;
            _wireStartLocal = local;
            SetSyncVarDirtyBit(DirtyBitWireStart);
        }

        private void CreateLine()
        {
            GameObject go = new GameObject("WireLine");
            go.transform.SetParent(transform, false);
            _line = go.AddComponent<LineRenderer>();
            _line.useWorldSpace = true;
            _line.positionCount = 2;
            _line.material = _desc.WireMaterial;
            _line.startWidth = _line.endWidth = _desc.WireWidth;
            _line.startColor = _line.endColor = _desc.WireColor;
            _line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _line.receiveShadows = false;
        }

        private void SetLineVisible(bool visible)
        {
            if (_line != null && _line.enabled != visible)
                _line.enabled = visible;
        }

        // ----------------------------------------------------------------- sync (no Weaver)

        public Vector3 SyncTargetOffset
        {
            get => _targetOffset;
            set
            {
                if (SyncVarEqual(value, ref _targetOffset)) return;
                SetSyncVar(value, ref _targetOffset, DirtyBitTargetOffset);
            }
        }

        public bool SyncWireCut
        {
            get => _wireCut;
            set
            {
                if (SyncVarEqual(value, ref _wireCut)) return;
                SetSyncVar(value, ref _wireCut, DirtyBitWireCut);
            }
        }

        // Must be "public override" to match RuntimeMissileSeeker's woven override.
        // If the compiler reports an access-modifier error (CS0507), change both to "protected override".
        public override bool SerializeSyncVars(NetworkWriter writer, bool forceAll)
        {
            bool changed = base.SerializeSyncVars(writer, forceAll);
            if (forceAll)
            {
                writer.WriteVector3(_targetOffset);
                writer.WriteBool(_wireCut);
                writer.WriteBool(_hasWireStart);
                writer.WriteVector3(_wireStartLocal);
                return true;
            }
            writer.WriteULong(syncVarDirtyBits);
            if ((syncVarDirtyBits & DirtyBitTargetOffset) != 0UL)
            {
                writer.WriteVector3(_targetOffset);
                changed = true;
            }
            if ((syncVarDirtyBits & DirtyBitWireCut) != 0UL)
            {
                writer.WriteBool(_wireCut);
                changed = true;
            }
            if ((syncVarDirtyBits & DirtyBitWireStart) != 0UL)
            {
                writer.WriteBool(_hasWireStart);
                writer.WriteVector3(_wireStartLocal);
                changed = true;
            }
            return changed;
        }

        public override void DeserializeSyncVars(NetworkReader reader, bool initialState)
        {
            base.DeserializeSyncVars(reader, initialState);
            if (initialState)
            {
                _targetOffset = reader.ReadVector3();
                _wireCut = reader.ReadBool();
                _hasWireStart = reader.ReadBool();
                _wireStartLocal = reader.ReadVector3();
                return;
            }
            ulong dirty = reader.ReadULong();
            if ((dirty & DirtyBitTargetOffset) != 0UL)
                _targetOffset = reader.ReadVector3();
            if ((dirty & DirtyBitWireCut) != 0UL)
                _wireCut = reader.ReadBool();
            if ((dirty & DirtyBitWireStart) != 0UL)
            {
                _hasWireStart = reader.ReadBool();
                _wireStartLocal = reader.ReadVector3();
            }
        }

        // ----------------------------------------------------------------- save / load

        // Like vanilla RuntimeCommandSeeker, base is not called here.
        protected override void WriteSaveStateInternal(XmlElement self)
        {
            _targetOffset.AppendToDocument(self, "TargetOffset");
            _wireCut.AppendToDocument(self, "WireCut");
            _hasWireStart.AppendToDocument(self, "WireHasStart");
            _wireStartLocal.AppendToDocument(self, "WireStartLocal");
        }

        protected override void LoadSaveStateInternal(XmlElement self)
        {
            SyncTargetOffset = self.ReadFromDocumentParent<Vector3>("TargetOffset", _targetOffset);
            SyncWireCut = self.ReadFromDocumentParent<bool>("WireCut", _wireCut);
            SetWireStart(self.ReadFromDocumentParent<bool>("WireHasStart", _hasWireStart),
                         self.ReadFromDocumentParent<Vector3>("WireStartLocal", _wireStartLocal));

            // A saved missile is in flight. Wire HP is not saved: it starts full again.
            _launched = true;
            _wireHP = _wireMaxHP;
            if (isServer && !_wireCut)
                WireRegistry.Register(this);
        }
    }
}
