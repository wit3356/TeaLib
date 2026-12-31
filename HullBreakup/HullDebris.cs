// HullDebris - the Pushable Debris option of HullBreakup: every piece becomes its own light physics body.
//
// Server (and Play mode test)   simulates the pieces. Ships, craft and shells push them. Sends their poses (HullDebrisNet).
// Clients                       have the same bodies, so a ship meets something solid there too, and steer them to the server's poses.
//
// Physics layers, read from the game's own settings (ripped TagManager / DynamicsManager):
//   0 Default              ship hulls; collides with itself. Shells, missiles and beams test it. The debris goes here.
//   9 / 10 Avoidance...    the only layers the autopilot looks at (Utility.Avoider, mask 1536). Debris is on neither.
// The wreck's own colliders on these layers are switched off, otherwise ships would still hit or avoid the old outline.
//
// The biggest piece (Setup.Core) stays a part of the ship: the ship keeps a collider of that piece's shape and gets
// the weight that piece would have as debris. So the wreck stops at rocks, can be pushed like the rest, and its marker stays
// on a piece one can see. Vanilla moves and syncs it. Its engines can't push it: every AddForce and AddTorque in
// ShipController checks IsEliminated first. Shots at it hit the ship as before; where the shape
// is a cut one the armor lookup does not know it, so they are stopped without damage.
//
// All bodies hang under one root object that stays at the world origin and has no NetworkIdentity. Munitions take
// collider.transform.root as the thing they hit and send the hit point relative to it, so effects show in the right place.
// Nothing there is IDamageable: debris stops shots (GenericImpact) and takes no damage.

using System;
using System.Collections.Generic;
using System.Reflection;
using Mirror;
using UnityEngine;
using UnityEngine.SceneManagement;
using Utility;

namespace AndrakeHullBreakup
{
    internal class HullDebris
    {
        private const int DefaultLayer = 0, ObstacleLayer = 9, ShipAvoidanceLayer = 10;

        private const float SendInterval = 0.1f;
        private const float RestInterval = 10f;         // full update at rest, for players who joined or lost a message
        private const float MinMove = 0.02f;            // Unity units, 20 cm
        private const float MinTurn = 0.5f;             // degrees
        private const float SnapDistance = 5f;
        private const float SeparateInterval = 0.5f;    // how often to look if pieces have come free of each other
        private const float SeparateSpeed = 0.1f;       // how fast overlapping pieces slide apart, Unity units per second (1 m/s)
        private const float FollowRate = 3f;            // how fast a client closes the gap to the server, per second

        private const float SleepThreshold = 0.000005f; // the slow drift must not count as standing still
        private const float MaxDepenetration = 2f;      // no catapult when a ship is already inside at the break
        private const float DestroyDelay = 10f;         // seconds, must be longer than an explosion collects its targets
        private const float SpinUpTime = 2f;            // seconds until a stopped piece turns at its own speed again

        internal class Setup
        {
            public Vector3 Center;                      // relative to the hull
            public float Volume;
            public Vector3 Drift;                       // relative to the hull, Unity units
            public Vector3 Turn;                        // relative to the hull, axis * degrees
            public Vector3 Spin;                        // relative to the hull, axis * degrees per second, zero = comes to rest
            public bool Core;                           // stays a part of the ship
            public MeshCollider[] Colliders;
            public Mesh Collision;                      // own shape of a piece that is only a part of Colliders, or null
            public Transform CollisionOwner;            // object whose space Collision is in
        }

        private class Body
        {
            public Rigidbody Rigidbody;                 // null for the core, which is the ship itself
            public Vector3 SentPosition;
            public Quaternion SentRotation;
            public Vector3 SpinAxis;                    // relative to the piece
            public float Spin;                          // radians per second

            public bool HasTarget;
            public ushort Sequence;
            public float ReceivedAt;
            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 Velocity;
            public Vector3 TurnAxis;
            public float TurnSpeed;                     // degrees per second
            public float TurnUntil;                     // age of the pose up to which the turn is carried on
        }

        // Two pieces that pass through each other until they are apart for the first time.
        private class Pair
        {
            public Rigidbody BodyA;
            public Rigidbody BodyB;
            public List<MeshCollider> A;
            public List<MeshCollider> B;
        }

        private static readonly Dictionary<uint, HullDebris> _byShip = new Dictionary<uint, HullDebris>();
        // Vanilla Utility.Avoider: the ship's own avoidance volume, switched off and on again around each of its checks.
        private static readonly FieldInfo _avoiderOwnVolume =
            typeof(Avoider).GetField("_disableForCheck", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly uint _shipNetId;               // 0 = Play mode test, nothing is sent
        private GameObject _root;
        private Rigidbody _wreck;                       // the ship's body while it is as light as the core, else null
        private float _wreckMass, _wreckSleep, _wreckDepenetration;
        private Vector3 _wreckInertia;
        private GameObject _coreShape;                  // on the ship, when the core needs a shape of its own
        private readonly List<Body> _bodies = new List<Body>();
        private readonly List<Pair> _touching = new List<Pair>();
        private readonly List<Collider> _switchedOff = new List<Collider>();
        private readonly List<KeyValuePair<Avoider, Collider>> _avoiders = new List<KeyValuePair<Avoider, Collider>>();
        private readonly List<HullDebrisPose> _poses = new List<HullDebrisPose>();
        private ushort _sequence;
        private float _nextSend, _nextRestSend, _nextSeparate;

        // hull: root of the hull. ship: root of the ship, or the hull itself in the Play mode test.
        // Throws if something goes wrong; everything done up to then is undone first.
        internal HullDebris(Transform hull, Transform ship, uint shipNetId, List<Setup> pieces, float weightShare)
        {
            _shipNetId = shipNetId;
            try
            {
                Build(hull, ship, pieces, weightShare);
            }
            catch
            {
                Remove();
                throw;
            }
        }

        private void Build(Transform hull, Transform ship, List<Setup> pieces, float weightShare)
        {
            Rigidbody wreck = ship.GetComponentInParent<Rigidbody>();
            float wreckMass = wreck != null ? wreck.mass : 1000f;
            float drag = wreck != null ? wreck.drag : 0.05f;
            if (drag < 0.001f) drag = 0.05f;

            _root = new GameObject(ship.name + " debris");
            SceneManager.MoveGameObjectToScene(_root, ship.gameObject.scene);

            // The Play mode test has no ship body. There the core is a body of its own.
            Setup core = wreck != null ? pieces.Find(x => x.Core) : null;
            SwitchOffWreck(ship, wreck, core != null && core.Collision == null ? core.Colliders : new MeshCollider[0]);

            float volume = 0f;
            foreach (Setup piece in pieces) volume += piece.Volume;
            Func<Setup, float> mass = piece => Mathf.Max(0.01f, wreckMass * weightShare * (volume > 0f ? piece.Volume / volume : 1f / pieces.Count));

            List<List<MeshCollider>> colliders = new List<List<MeshCollider>>();
            List<Rigidbody> rigidbodies = new List<Rigidbody>();
            foreach (Setup piece in pieces)
            {
                if (piece == core)
                {
                    colliders.Add(MakeCore(piece, ship));
                    MakeLight(wreck, mass(piece));
                    rigidbodies.Add(wreck);
                    _bodies.Add(new Body());
                    continue;
                }
                GameObject body = new GameObject("piece " + _bodies.Count);
                body.layer = DefaultLayer;
                body.transform.SetParent(_root.transform, false);
                body.transform.SetPositionAndRotation(hull.TransformPoint(piece.Center), hull.rotation);

                List<MeshCollider> own = new List<MeshCollider>();
                if (piece.Collision != null)
                    own.Add(CopyCollider(piece.Colliders[0], piece.CollisionOwner, piece.Collision, body.transform));
                else
                    foreach (MeshCollider source in piece.Colliders)
                        if (source != null && source.sharedMesh != null)
                            own.Add(CopyCollider(source, source.transform, source.sharedMesh, body.transform));
                colliders.Add(own);

                Rigidbody rigidbody = body.AddComponent<Rigidbody>();
                rigidbody.useGravity = false;
                rigidbody.mass = mass(piece);
                // Same drag as the wreck, so the debris and the ship's marker keep gliding together.
                rigidbody.drag = drag;
                rigidbody.angularDrag = drag;
                rigidbody.sleepThreshold = SleepThreshold;
                rigidbody.maxDepenetrationVelocity = MaxDepenetration;
                rigidbody.interpolation = RigidbodyInterpolation.Interpolate;
                // Speed that drag brings to a stop after exactly the wanted drift.
                rigidbody.velocity = (wreck != null ? wreck.GetPointVelocity(body.transform.position) : Vector3.zero)
                                     + hull.rotation * piece.Drift * drag;
                rigidbody.angularVelocity = (wreck != null ? wreck.angularVelocity : Vector3.zero)
                                            + hull.rotation * piece.Turn * (Mathf.Deg2Rad * drag);
                rigidbodies.Add(rigidbody);
                _bodies.Add(new Body
                {
                    Rigidbody = rigidbody,
                    SentPosition = body.transform.position,
                    SentRotation = body.transform.rotation,
                    SpinAxis = piece.Spin.normalized,
                    Spin = piece.Spin.magnitude * Mathf.Deg2Rad
                });
            }

            // The convex hull colliders overlap, which would blow the wreck apart. Pieces start to collide with each other
            // once they are apart; until then Separate slides them out of each other slowly.
            for (int a = 0; a < colliders.Count; a++)
                for (int b = a + 1; b < colliders.Count; b++)
                {
                    Pair pair = new Pair
                    {
                        BodyA = rigidbodies[a], BodyB = rigidbodies[b],
                        A = colliders[a], B = colliders[b]
                    };
                    IgnoreCollision(pair, true);
                    _touching.Add(pair);
                }
            _nextSeparate = Time.time + SeparateInterval;

            if (_shipNetId != 0) _byShip[_shipNetId] = this;
        }

        // Undoes everything. Also used when the ship object is switched off or destroyed.
        internal void Remove()
        {
            if (_shipNetId != 0 && _byShip.TryGetValue(_shipNetId, out HullDebris current) && current == this)
                _byShip.Remove(_shipNetId);
            foreach (Collider collider in _switchedOff)
                if (collider != null) collider.enabled = true;
            foreach (KeyValuePair<Avoider, Collider> avoider in _avoiders)
                if (avoider.Key != null) _avoiderOwnVolume.SetValue(avoider.Key, avoider.Value);
            _switchedOff.Clear();
            _avoiders.Clear();
            // Off now, destroyed later: vanilla's explosions (AOEExplosionEffectModule.CoroutineExplode) collect colliders for
            // several fixed frames and then use them all without a check. A destroyed one ends the blast with an exception,
            // before it has damaged the ships that come later in its list.
            if (_root != null)
            {
                _root.SetActive(false);
                UnityEngine.Object.Destroy(_root, DestroyDelay);
                _root = null;
            }
            if (_coreShape != null)
            {
                // Only the collider: the ship above it may be in the middle of being switched off.
                foreach (Collider collider in _coreShape.GetComponents<Collider>()) collider.enabled = false;
                UnityEngine.Object.Destroy(_coreShape, DestroyDelay);
                _coreShape = null;
            }
            if (_wreck != null)
            {
                _wreck.mass = _wreckMass;
                _wreck.inertiaTensor = _wreckInertia;
                _wreck.sleepThreshold = _wreckSleep;
                _wreck.maxDepenetrationVelocity = _wreckDepenetration;
                _wreck = null;
            }
        }

        // Null for the core: it stays where it is on the ship.
        internal Transform GetBody(int piece)
        {
            Rigidbody rigidbody = _bodies[piece].Rigidbody;
            return rigidbody != null ? rigidbody.transform : null;
        }

        internal void FixedUpdate()
        {
            if (_root == null) return;
            if (_touching.Count > 0 && Time.time >= _nextSeparate)
            {
                _nextSeparate = Time.time + SeparateInterval;
                // Clients only follow the server's poses, so the push is given by the server (or the Play mode test).
                bool push = _shipNetId == 0 || NetworkServer.active;
                _touching.RemoveAll(pair => Separate(pair, push));
            }
            if (_shipNetId == 0 || NetworkServer.active) KeepSpinning();
            if (_shipNetId == 0) return;
            if (NetworkServer.active) Send();
            else if (NetworkClient.active) Follow();
        }

        // Drag and collisions slow the pieces down. Speeds up those that turn slower than they should, in the way they turn now.
        private void KeepSpinning()
        {
            foreach (Body body in _bodies)
            {
                if (body.Spin <= 0f || body.Rigidbody == null) continue;
                Vector3 turning = body.Rigidbody.angularVelocity;
                float speed = turning.magnitude;
                if (speed >= body.Spin) continue;
                Vector3 axis = speed > body.Spin * 0.1f ? turning / speed : body.Rigidbody.rotation * body.SpinAxis;
                body.Rigidbody.angularVelocity = turning + axis * Mathf.Min(body.Spin - speed, body.Spin * Time.fixedDeltaTime / SpinUpTime);
            }
        }

        // True once the two pieces are apart. Until then gives them a slow speed away from each other.
        private static bool Separate(Pair pair, bool push)
        {
            if (pair.BodyA == null || pair.BodyB == null) return true;
            float deepest = -1f;
            Vector3 away = Vector3.zero;                    // the way A has to move to get out of B
            foreach (MeshCollider a in pair.A)
                foreach (MeshCollider b in pair.B)
                {
                    if (!a.bounds.Intersects(b.bounds)) continue;
                    if (!Physics.ComputePenetration(a, a.transform.position, a.transform.rotation,
                        b, b.transform.position, b.transform.rotation, out Vector3 direction, out float distance)) continue;
                    if (distance <= deepest) continue;
                    deepest = distance;
                    away = direction;
                }
            if (deepest < 0f)
            {
                IgnoreCollision(pair, false);
                return true;
            }

            if (push)
            {
                float missing = SeparateSpeed - Vector3.Dot(pair.BodyA.velocity - pair.BodyB.velocity, away);
                if (missing > 0f)
                {
                    // The lighter piece gives way; together they keep their momentum.
                    float shareA = pair.BodyB.mass / (pair.BodyA.mass + pair.BodyB.mass);
                    pair.BodyA.velocity += away * (missing * shareA);
                    pair.BodyB.velocity -= away * (missing * (1f - shareA));
                }
            }
            return false;
        }

        private static void IgnoreCollision(Pair pair, bool ignore)
        {
            foreach (MeshCollider a in pair.A)
                foreach (MeshCollider b in pair.B)
                    Physics.IgnoreCollision(a, b, ignore);
        }

        // The ship's colliders for the core: its own ones, which were left on, or a new one for a piece that was cut smaller.
        private List<MeshCollider> MakeCore(Setup piece, Transform ship)
        {
            if (piece.Collision == null)
                return new List<MeshCollider>(Array.FindAll(piece.Colliders, x => x != null && x.enabled));
            MeshCollider collider = CopyCollider(piece.Colliders[0], piece.CollisionOwner, piece.Collision, ship);
            _coreShape = collider.gameObject;
            return new List<MeshCollider> { collider };
        }

        // Vanilla sets the weight and the inertia of a ship once, at the spawn (ShipController.CalculatePhysics).
        private void MakeLight(Rigidbody wreck, float mass)
        {
            _wreck = wreck;
            _wreckMass = wreck.mass;
            _wreckInertia = wreck.inertiaTensor;
            _wreckSleep = wreck.sleepThreshold;
            _wreckDepenetration = wreck.maxDepenetrationVelocity;
            wreck.mass = mass;
            wreck.inertiaTensor = _wreckInertia * (mass / _wreckMass);
            wreck.sleepThreshold = SleepThreshold;
            wreck.maxDepenetrationVelocity = MaxDepenetration;
        }

        private void SwitchOffWreck(Transform ship, Rigidbody wreck, MeshCollider[] keep)
        {
            // Mounts move with the pieces but their colliders belong to the wreck's body. Keep its centre where it is.
            if (wreck != null) wreck.centerOfMass = wreck.centerOfMass;

            foreach (Collider collider in ship.GetComponentsInChildren<Collider>(true))
            {
                int layer = collider.gameObject.layer;
                // Play mode test: a mod project does not have the game's layer settings, so there the click volume around the
                // hull (SelectVolume, layer 8) would push the pieces out. In the game that layer touches nothing.
                bool solid = !collider.isTrigger && (layer == DefaultLayer || _shipNetId == 0);
                if (!solid && layer != ObstacleLayer && layer != ShipAvoidanceLayer) continue;
                if (!collider.enabled || Array.IndexOf(keep, collider) >= 0) continue;
                // Docked craft are bodies of their own.
                if (wreck != null && collider.GetComponentInParent<Rigidbody>() != wreck) continue;
                collider.enabled = false;
                _switchedOff.Add(collider);
            }

            // A wreck whose drives still work can go on checking for obstacles (evasive hold position). Its Avoider would
            // switch its own avoidance volume back on after every check, and other ships would avoid the old outline again.
            if (_avoiderOwnVolume == null) return;
            foreach (Avoider avoider in ship.GetComponentsInChildren<Avoider>(true))
            {
                Collider own = _avoiderOwnVolume.GetValue(avoider) as Collider;
                if (own == null || !_switchedOff.Contains(own)) continue;
                _avoiderOwnVolume.SetValue(avoider, null);
                _avoiders.Add(new KeyValuePair<Avoider, Collider>(avoider, own));
            }
        }

        // source: gives the settings. shape, owner: the mesh and the object it sits on.
        private static MeshCollider CopyCollider(MeshCollider source, Transform owner, Mesh shape, Transform body)
        {
            GameObject copy = new GameObject(source.name);
            copy.layer = DefaultLayer;
            copy.tag = source.tag;                          // the tag picks the impact effect
            copy.transform.SetParent(body, false);
            copy.transform.SetPositionAndRotation(owner.position, owner.rotation);
            copy.transform.localScale = owner.lossyScale;
            MeshCollider collider = copy.AddComponent<MeshCollider>();
            collider.cookingOptions = source.cookingOptions;
            collider.convex = true;                         // moving bodies can't use other mesh colliders
            collider.sharedMaterial = source.sharedMaterial;
            collider.sharedMesh = shape;
            return collider;
        }

        // ---------------------------------------------------------------- server

        private void Send()
        {
            if (Time.time < _nextSend) return;
            _nextSend = Time.time + SendInterval;
            bool all = Time.time >= _nextRestSend;
            if (all) _nextRestSend = Time.time + RestInterval;

            _poses.Clear();
            for (int i = 0; i < _bodies.Count; i++)
            {
                Body body = _bodies[i];
                if (body.Rigidbody == null) continue;
                Vector3 position = body.Rigidbody.position;
                Quaternion rotation = body.Rigidbody.rotation;
                if (!all && (position - body.SentPosition).sqrMagnitude < MinMove * MinMove
                         && Quaternion.Angle(rotation, body.SentRotation) < MinTurn) continue;
                body.SentPosition = position;
                body.SentRotation = rotation;
                _poses.Add(new HullDebrisPose { Piece = (byte)i, Position = position, Rotation = rotation });
            }
            if (_poses.Count == 0) return;
            HullDebrisNet.Send(_shipNetId, ref _sequence, _poses, all ? Channels.Reliable : Channels.Unreliable);
        }

        // ---------------------------------------------------------------- clients

        internal static void Receive(HullDebrisMessage message)
        {
            // Not found: this client has not seen the break yet. The next message brings the pieces to their place.
            if (NetworkServer.active || message.Poses == null) return;
            if (!_byShip.TryGetValue(message.ShipNetId, out HullDebris debris)) return;

            foreach (HullDebrisPose pose in message.Poses)
            {
                if (pose.Piece >= debris._bodies.Count) continue;
                Body body = debris._bodies[pose.Piece];
                // Unreliable messages can overtake each other.
                if (body.HasTarget && unchecked((short)(message.Sequence - body.Sequence)) <= 0) continue;

                float elapsed = Time.time - body.ReceivedAt;
                body.Velocity = body.HasTarget && elapsed > 0.02f && elapsed < 0.5f ? (pose.Position - body.Position) / elapsed : Vector3.zero;
                // Slowly turning pieces send a pose only every MinTurn degrees. Carrying the turn on in between keeps it smooth.
                body.TurnSpeed = 0f;
                if (body.HasTarget && elapsed > 0.02f && elapsed < 2f)
                {
                    ToAngleAxis(pose.Rotation * Quaternion.Inverse(body.Rotation), out float angle, out body.TurnAxis);
                    body.TurnSpeed = angle / elapsed;
                    body.TurnUntil = elapsed * 2f;
                }
                body.HasTarget = true;
                body.Sequence = message.Sequence;
                body.ReceivedAt = Time.time;
                body.Position = pose.Position;
                body.Rotation = pose.Rotation;
            }
        }

        private void Follow()
        {
            foreach (Body body in _bodies)
            {
                if (!body.HasTarget || body.Rigidbody == null) continue;
                float age = Time.time - body.ReceivedAt;
                Vector3 velocity = age < 0.5f ? body.Velocity : Vector3.zero;
                Vector3 target = body.Position + velocity * age;
                Quaternion targetRotation = body.Rotation;
                float turnSpeed = age < body.TurnUntil ? body.TurnSpeed : 0f;
                if (turnSpeed != 0f) targetRotation = Quaternion.AngleAxis(turnSpeed * age, body.TurnAxis) * targetRotation;
                Vector3 gap = target - body.Rigidbody.position;
                if (gap.sqrMagnitude > SnapDistance * SnapDistance)
                {
                    body.Rigidbody.position = target;
                    body.Rigidbody.rotation = targetRotation;
                    body.Rigidbody.velocity = velocity;
                    body.Rigidbody.angularVelocity = Vector3.zero;
                    continue;
                }

                ToAngleAxis(targetRotation * Quaternion.Inverse(body.Rigidbody.rotation), out float angle, out Vector3 axis);
                Vector3 carryOn = turnSpeed != 0f ? body.TurnAxis * (turnSpeed * Mathf.Deg2Rad) : Vector3.zero;
                bool turned = Mathf.Abs(angle) > 0.05f || turnSpeed != 0f;
                bool arrived = velocity == Vector3.zero && gap.sqrMagnitude < 0.000001f && !turned;
                if (arrived && body.Rigidbody.IsSleeping()) continue;
                body.Rigidbody.velocity = velocity + gap * FollowRate;
                body.Rigidbody.angularVelocity = turned ? carryOn + axis * (angle * Mathf.Deg2Rad * FollowRate) : Vector3.zero;
            }
        }

        // The short way round, and a zero angle when there is no turn at all.
        private static void ToAngleAxis(Quaternion rotation, out float angle, out Vector3 axis)
        {
            rotation.ToAngleAxis(out angle, out axis);
            if (angle > 180f) angle -= 360f;
            if (!float.IsInfinity(axis.x) && !float.IsNaN(axis.x)) return;
            angle = 0f;
            axis = Vector3.up;
        }
    }
}
