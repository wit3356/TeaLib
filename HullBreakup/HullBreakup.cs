// HullBreakup - the hull comes apart into pre-cut pieces once the ship is destroyed AND its structure is gone.
//
// Put it on the hull prefab root (the object with the BaseHull component).
// Only hulls that carry this component are affected.
//
// Making the pieces: open the hull prefab, right-click this component's header > "Make pieces from colliders"
// (HullBreakupBuilder.cs). You can also fill Intact Hull and Pieces by hand with your own cut meshes.
//
// Until the break the pieces are not drawn. At the break the intact hull stops being drawn, the pieces take its
// place and slowly drift apart. Mounts follow the piece they sit on.
//
// Where the signals come from (all vanilla):
//   ShipController.StatusSummary.Eliminated   SyncVar. Only "Destroyed" counts, not withdrawn / retired / evacuated.
//   BaseHull.StructureDestroyed               structure HP, sent to clients with the damage frames.
// The two can arrive in either order, and a wreck can lose its structure after the kill, so both are checked
// every frame instead of reacting to one event. A ship revived in the campaign goes back to its intact hull.
//
// Server and clients: the motion is the same on every machine (seeded with the ship's netId), including a dedicated
// server, because mounts carry the component colliders. Following the fog of war needs NetworkClient.active. The "do not
// draw" flags themselves are also set without a client: the fleet editor has none and must hide the pieces too, and on a
// dedicated server the flags do nothing.
//
// Pushable Debris off: the pieces are only visual. The hull and armor colliders stay where the ship was, because the
// armor lookup uses a fixed copy of them. Keep the drift small.
// Pushable Debris on: every piece is a physics body that ships push around, simulated by the server (HullDebris.cs).
// The biggest piece stays a part of the ship.

using System;
using System.Collections.Generic;
using System.Reflection;
using Game;
using Game.UI.Chessboard;
using Game.Units;
using HarmonyLib;
using Mirror;
using Ships;
using UnityEngine;
using UnityEngine.Rendering;
using Utility;

namespace AndrakeHullBreakup
{
    [DisallowMultipleComponent]
    public partial class HullBreakup : MonoBehaviour
    {
        private const float ShipSearchInterval = 1f;
        private static readonly FieldInfo _mapMaterial = AccessTools.Field(typeof(ChessboardManager), "_sensorObjectsMaterial");

        [Serializable]
        public class Piece
        {
            [Tooltip("Object with the mesh of this piece (its children move with it).")]
            public Transform Root;
            [Tooltip("Other objects that move with this piece and are not children of it: nozzles, windows, name plates, lights.")]
            public Transform[] AlsoMoves = new Transform[0];
            [Tooltip("Mounts forced onto this piece. Every mount not listed anywhere goes to the nearest piece.")]
            public HullSocket[] Mounts = new HullSocket[0];
            [Tooltip("Hull colliders of this piece, used by Pushable Debris. Filled in by Make pieces from colliders.")]
            public MeshCollider[] Colliders = new MeshCollider[0];
            [Tooltip("Only for pieces that are a part of their collider (Max Piece Size, separate blocks): their own collision shape, used instead of the shape of Colliders. Filled in by Make pieces from colliders.")]
            public Mesh Collision;
        }

        [Serializable]
        public class ColliderGroup
        {
            [Tooltip("Name of the piece. Empty = the name of the first collider.")]
            public string Name;
            [Tooltip("Colliders that stay together. Drag the objects here.")]
            public MeshCollider[] Colliders = new MeshCollider[0];
            [Tooltip("Same, but by collider mesh. Easier when many colliders sit on one object: drag the meshes from the FBX.")]
            public Mesh[] Meshes = new Mesh[0];
        }

        [Tooltip("Objects with the normal hull renderers. They stop being drawn at the break. Objects you add here yourself (hangar force fields) are only switched off, not cut into pieces.")]
        [SerializeField] private GameObject[] _intactHull = new GameObject[0];
        [SerializeField] private Piece[] _pieces = new Piece[0];

        // The game cannot load Pieces: Unity leaves lists of a mod's own [Serializable] classes empty when the mod's DLL is
        // loaded while the game runs. References and numbers do load, so the editor saves a copy of Pieces in these lists
        // (PackPieces) and the game builds Pieces from them (UnpackPieces). The ...Piece lists hold the index of the piece.
        [HideInInspector] [SerializeField] private Transform[] _savedRoots = new Transform[0];
        [HideInInspector] [SerializeField] private Transform[] _savedAlsoMoves = new Transform[0];
        [HideInInspector] [SerializeField] private int[] _savedAlsoMovesPiece = new int[0];
        [HideInInspector] [SerializeField] private HullSocket[] _savedMounts = new HullSocket[0];
        [HideInInspector] [SerializeField] private int[] _savedMountsPiece = new int[0];
        [HideInInspector] [SerializeField] private MeshCollider[] _savedColliders = new MeshCollider[0];
        [HideInInspector] [SerializeField] private int[] _savedCollidersPiece = new int[0];
        [HideInInspector] [SerializeField] private Mesh[] _savedCollision = new Mesh[0];        // one per piece, or empty

        // Used only by the editor tools. Kept outside #if UNITY_EDITOR so the saved data matches the game DLL.
#pragma warning disable 0169, 0414, 0649
        [Header("Make pieces from colliders")]
        [Tooltip("On: cut the real hull mesh along the colliders, everything baked into it stays. Off: show the collider shapes themselves with the hull material.")]
        [SerializeField] private bool _cutHullMesh = true;
        [Tooltip("Colliders that should stay together as one piece. Every collider that is not in a group becomes its own piece.")]
        [SerializeField] private ColliderGroup[] _colliderGroups = new ColliderGroup[0];
        [Tooltip("Pieces longer than this are broken into smaller ones with uneven cuts, in Unity units (1 unit = 10 m). 0 = off, one piece per collider or group. Smaller pieces cost more performance.")]
        [Min(0f)] [SerializeField] private float _maxPieceSize = 0f;
        [Tooltip("Material for the sides that were inside the ship. Leave empty to get a new black one.")]
        [SerializeField] private Material _insideMaterial;
        [Tooltip("Colliders closer than this (Unity units) count as touching, so the side between them is inside.")]
        [Min(0.001f)] [SerializeField] private float _touchGap = 0.05f;
        [Header("Split objects into parts")]
        [Tooltip("Objects that hold several separate things in one mesh, such as all nozzles. Right-click the component header > Split objects into parts.")]
        [SerializeField] private MeshFilter[] _splitIntoParts = new MeshFilter[0];
#pragma warning restore 0169, 0414, 0649

        [Header("Motion")]
        [Tooltip("How far each piece drifts in the end, in Unity units (1 unit = 10 m).")]
        [Min(0f)] [SerializeField] private float _driftDistance = 0.5f;
        [Tooltip("How far each piece turns in the end, in degrees.")]
        [Min(0f)] [SerializeField] private float _driftAngle = 8f;
        [Tooltip("Seconds until the pieces come to rest. Not used by Pushable Debris, which slows down like the wreck itself.")]
        [Min(0.1f)] [SerializeField] private float _driftTime = 40f;

        [Tooltip("On: the pieces never stand still, each one keeps turning slowly around its own axis. Off: they come to rest.")]
        [SerializeField] private bool _keepRotating = false;
        [Tooltip("Keep Rotating: speed of the fastest pieces in degrees per second, the others are up to half as fast. 2 = one full turn in 3 minutes.")]
        [Range(0.1f, 20f)] [SerializeField] private float _rotationSpeed = 2f;

        [Header("Pushable debris")]
        [Tooltip("Off: the pieces are only visual and the wreck keeps its colliders. On: every piece is solid, ships push the pieces around and do not avoid them. The biggest piece stays the ship itself.")]
        [SerializeField] private bool _pushableDebris = false;
        [Tooltip("Weight of all pieces together compared to the ship. 0.1 = a tenth. Heavier pieces slow down the ships that push them.")]
        [Range(0.001f, 1f)] [SerializeField] private float _debrisWeight = 0.1f;

        [Header("Tactical map")]
        [Tooltip("On: the pieces are also drawn on the tactical map, in the same style as the asteroids. Only while the wreck itself is visible to the player.")]
        [SerializeField] private bool _showOnTacMap = true;

        [Header("Testing")]
        [Tooltip("For tests in the game, switch it off before you release the ship. Select this ship and press Ctrl+Shift+K: it is destroyed together with its structure and breaks apart.")]
        [SerializeField] private bool _testKillKey = false;

        internal bool TestKillKey => _testKillKey;

        private class Follower
        {
            public Transform Target;
            public Vector3 LocalPosition;       // rest pose under its own parent, for the reset
            public Quaternion LocalRotation;
            public Vector3 HullPosition;        // rest pose relative to the hull
            public Quaternion HullRotation;
        }

        private class PieceState
        {
            public readonly List<Renderer> Renderers = new List<Renderer>();
            public readonly List<Follower> Followers = new List<Follower>();
            public Bounds Bounds;               // relative to the hull
            public Vector3 Direction;
            public Vector3 Axis;
            public float Spin;                  // degrees per second with Keep Rotating, otherwise 0
        }

        private readonly List<PieceState> _states = new List<PieceState>();
        private readonly List<Renderer> _intactRenderers = new List<Renderer>();
        private readonly List<Renderer> _mapRenderers = new List<Renderer>();       // only on clients, between break and restore

        private BaseHull _hull;
        private ShipController _ship;
        private float _nextShipSearch;

        private bool _broken;
        private bool _moving;
        private float _breakTime;
        private bool _piecesDrawn;
        private bool _testing;
        private bool _glowStopped;              // Drive Outage Effects started by the break
        private HullDebris _debris;             // only with Pushable Debris, between break and restore

        private void Start()
        {
            // Normally done by HullBreakupEntry. In case that patch failed.
            if (_pushableDebris && NetworkClient.active) HullDebrisNet.RegisterClientHandler();
            if (NetworkServer.active) HullBreakupTestKill.RegisterServerHandler();     // the handler checks the tick box
            _hull = GetComponent<BaseHull>();
            UnpackPieces();
            if (!Setup())
            {
                enabled = false;
                return;
            }
            Draw(false, false);                 // also hides the pieces in the fleet editor
        }

        private void Update()
        {
            if (_testing)
            {
                if (_moving) Move();
                return;
            }
            if (!FindShip()) return;
            if (_testKillKey && NetworkClient.active && !_ship.IsEliminated && HullBreakupTestKill.KeyPressed() && IsSelected())
                HullBreakupTestKill.Request(_ship);

            bool shouldBreak = _ship.StatusSummary.Eliminated == EliminationReason.Destroyed && _hull.StructureDestroyed;
            if (shouldBreak != _broken)
            {
                if (shouldBreak) Break(_ship.IsVisible);
                else Restore();
            }
            if (!_broken) return;

            if (_moving) Move();

            // Fog of war: the pieces follow the ship's own visibility.
            if (NetworkClient.active && _ship.IsVisible != _piecesDrawn)
                Draw(true, _ship.IsVisible);
        }

        private void FixedUpdate()
        {
            if (_debris != null) _debris.FixedUpdate();
        }

        // The ship object was switched off (reactor explosion) or destroyed. The debris is not its child.
        private void OnDisable()
        {
            if (_debris != null) Restore();
        }

        private void UnpackPieces()
        {
            if (_pieces == null) _pieces = new Piece[0];
            if (_pieces.Length > 0 || _savedRoots.Length == 0) return;
            _pieces = new Piece[_savedRoots.Length];
            for (int i = 0; i < _pieces.Length; i++)
            {
                _pieces[i] = new Piece
                {
                    Root = _savedRoots[i],
                    AlsoMoves = OfPiece(_savedAlsoMoves, _savedAlsoMovesPiece, i),
                    Mounts = OfPiece(_savedMounts, _savedMountsPiece, i),
                    Colliders = OfPiece(_savedColliders, _savedCollidersPiece, i),
                    Collision = i < _savedCollision.Length ? _savedCollision[i] : null
                };
            }
        }

        private static T[] OfPiece<T>(T[] all, int[] pieceOf, int piece)
        {
            List<T> result = new List<T>();
            for (int i = 0; i < all.Length && i < pieceOf.Length; i++)
                if (pieceOf[i] == piece) result.Add(all[i]);
            return result.ToArray();
        }

        private bool Setup()
        {
            if (_hull == null)
            {
                Debug.LogError($"{HullBreakupEntry.LogTag} {name}: must sit on the object with the hull component.", this);
                return false;
            }
            if (_pieces.Length == 0 || _intactHull.Length == 0)
            {
                Debug.LogError($"{HullBreakupEntry.LogTag} {name}: {_pieces.Length} Pieces, {_intactHull.Length} Intact Hull objects, neither may be empty. If they are filled in on the prefab, open it in Unity, save it and build the mod again.", this);
                HidePiecesOnly();
                return false;
            }

            HashSet<Renderer> notIntact = new HashSet<Renderer>();
            foreach (Piece piece in _pieces)
            {
                if (piece.Root == null)
                {
                    Debug.LogError($"{HullBreakupEntry.LogTag} {name}: a piece has no Root.", this);
                    HidePiecesOnly();
                    return false;
                }
                PieceState state = new PieceState();
                state.Renderers.AddRange(piece.Root.GetComponentsInChildren<Renderer>(true));
                notIntact.UnionWith(state.Renderers);
                foreach (Renderer r in state.Renderers)
                {
                    r.forceRenderingOff = true;
                    r.enabled = true;           // saved switched off, so they don't cover the hull in the prefab view
                }
                foreach (Transform extra in piece.AlsoMoves)    // stays drawn, also when it sits under the intact hull
                    if (extra != null) notIntact.UnionWith(extra.GetComponentsInChildren<Renderer>(true));
                state.Bounds = HullBounds(piece.Root);
                _states.Add(state);
            }

            foreach (GameObject intact in _intactHull)
            {
                if (intact == null) continue;
                foreach (Renderer r in intact.GetComponentsInChildren<Renderer>(true))
                {
                    if (!notIntact.Contains(r) && r.GetComponentInParent<HullSocket>() == null)
                        _intactRenderers.Add(r);
                }
            }
            return true;
        }

        private void HidePiecesOnly()
        {
            foreach (Piece piece in _pieces)
            {
                if (piece.Root == null) continue;
                foreach (Renderer r in piece.Root.GetComponentsInChildren<Renderer>(true))
                    r.forceRenderingOff = true;
            }
        }

        private bool FindShip()
        {
            if (_ship != null) return true;
            if (Time.time < _nextShipSearch) return false;
            _nextShipSearch = Time.time + ShipSearchInterval;
            _ship = GetComponentInParent<ShipController>();
            return _ship != null;
        }

        private bool IsSelected()
        {
            SkirmishGameManager game = SkirmishGameManager.Instance;
            HumanSkirmishPlayer player = game != null ? game.SkirmishLocalPlayer : null;
            return player != null && ReferenceEquals(player.Selected, _ship);
        }

        private void Break(bool visible)
        {
            CollectFollowers();
            int core = _pushableDebris ? BiggestPiece() : -1;
            PickDirections(core);
            _broken = true;
            _moving = true;
            _breakTime = Time.time;
            if (_pushableDebris) MakeDebris(core);
            if (_showOnTacMap && NetworkClient.active && _ship != null) MakeMapCopies();
            Draw(true, visible);
            StopEngineGlow();
        }

        // On the tactical map vanilla redraws every opaque object on the layers AvoidanceObstacles (the asteroids) and
        // TacticalOverlay with one flat material (custom passes switched on by ChessboardManager.SetTacticalViewOpen). The
        // normal camera does not draw TacticalOverlay, so a copy on that layer is seen on the map only.
        // The copies carry that map material themselves: with the hull material its colors flicker through the map look.
        private void MakeMapCopies()
        {
            SkirmishGameManager game = SkirmishGameManager.Instance;
            ChessboardManager map = game != null ? game.Chessboard : null;
            if (map == null) return;
            Material mapMaterial = _mapMaterial != null ? _mapMaterial.GetValue(map) as Material : null;
            if (mapMaterial == null)
            {
                Debug.LogWarning($"{HullBreakupEntry.LogTag} {name}: ChessboardManager._sensorObjectsMaterial not found, the debris is not shown on the tactical map.", this);
                return;
            }
            foreach (PieceState state in _states)
            {
                foreach (Renderer source in state.Renderers)
                {
                    MeshFilter filter = source != null ? source.GetComponent<MeshFilter>() : null;
                    if (filter == null || filter.sharedMesh == null) continue;
                    GameObject copy = new GameObject(source.name + " (tac map)");
                    copy.layer = SpecialLayers.TacticalOverlay;
                    copy.transform.SetParent(source.transform, false);
                    copy.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                    MeshRenderer renderer = copy.AddComponent<MeshRenderer>();
                    Material[] materials = new Material[filter.sharedMesh.subMeshCount];
                    for (int i = 0; i < materials.Length; i++) materials[i] = mapMaterial;
                    renderer.sharedMaterials = materials;
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                    _mapRenderers.Add(renderer);
                }
            }
        }

        private void RemoveMapCopies()
        {
            foreach (Renderer r in _mapRenderers)
                if (r != null) Destroy(r.gameObject);
            _mapRenderers.Clear();
        }

        // Nozzles that float away should not glow, but vanilla starts the hull's Drive Outage Effects only once no drive works.
        // The pieces use the same material copies as the hull, so the effects reach them too.
        private void StopEngineGlow()
        {
            if (!NetworkClient.active || _ship == null || _ship.DrivesDisabled || _hull.DriveOutageEffects == null) return;
            _glowStopped = true;
            foreach (OutageEffect effect in _hull.DriveOutageEffects)
                if (effect != null) effect.OutageOccured();
        }

        private void RestoreEngineGlow()
        {
            if (!_glowStopped) return;
            _glowStopped = false;
            if (_ship == null || _ship.DrivesDisabled) return;      // vanilla does it when the drives work again
            foreach (OutageEffect effect in _hull.DriveOutageEffects)
                if (effect != null) effect.OutageResolved();
        }

        // Pushable Debris: this piece stays a part of the ship (HullDebris). It must be the same one on every machine, so the
        // sizes are read from the meshes. PieceState.Bounds depends a little on where the ship was (rounding), and the
        // left and right side of a ship are often equally big.
        private int BiggestPiece()
        {
            int best = 0;
            float bestVolume = -1f;
            for (int i = 0; i < _pieces.Length; i++)
            {
                float volume = 0f;
                foreach (MeshFilter filter in _pieces[i].Root.GetComponentsInChildren<MeshFilter>(true))
                    if (filter.sharedMesh != null) volume += BoxVolume(filter.sharedMesh.bounds);
                if (volume <= bestVolume) continue;
                best = i;
                bestVolume = volume;
            }
            return best;
        }

        private static float BoxVolume(Bounds bounds)
        {
            return bounds.size.x * bounds.size.y * bounds.size.z;
        }

        private void MakeDebris(int core)
        {
            List<HullDebris.Setup> setups = new List<HullDebris.Setup>();
            for (int i = 0; i < _pieces.Length; i++)
            {
                MeshCollider[] colliders = Array.FindAll(_pieces[i].Colliders, x => x != null && x.sharedMesh != null);
                if (colliders.Length == 0 || _pieces.Length > byte.MaxValue)
                {
                    Debug.LogError($"{HullBreakupEntry.LogTag} {name}: Pushable Debris needs Colliders on every piece and at most 255 pieces. Run Make pieces from colliders again. Using visual pieces for now.", this);
                    return;
                }
                PieceState state = _states[i];
                setups.Add(new HullDebris.Setup
                {
                    Center = state.Bounds.center,
                    Volume = BoxVolume(state.Bounds),
                    Core = i == core,
                    Drift = state.Direction * _driftDistance,
                    Turn = state.Axis * _driftAngle,
                    Spin = state.Axis * state.Spin,
                    Colliders = colliders,
                    Collision = _pieces[i].Collision,
                    CollisionOwner = _pieces[i].Root
                });
            }
            Transform ship = _ship != null ? _ship.transform : transform;
            try
            {
                _debris = new HullDebris(transform, ship, _ship != null ? _ship.netId : 0u, setups, _debrisWeight);
            }
            catch (Exception e)
            {
                Debug.LogError($"{HullBreakupEntry.LogTag} {name}: Pushable Debris failed, using visual pieces for now. {e}", this);
            }
        }

        // Test in the Unity Editor without the game: put the hull prefab in an empty scene, press Play,
        // then right-click this component. Nothing is saved, stopping Play mode undoes it.
        [ContextMenu("Test break (Play mode)")]
        private void TestBreak()
        {
            if (!CanTest()) return;
            if (_broken) Restore();
            _testing = true;
            Break(true);
        }

        [ContextMenu("Test reset (Play mode)")]
        private void TestReset()
        {
            if (!CanTest()) return;
            if (_broken) Restore();
            _testing = false;
        }

        // Throws a ball the size of a small ship through the middle of the hull.
        [ContextMenu("Test push (Play mode, Pushable Debris)")]
        private void TestPush()
        {
            if (!CanTest()) return;
            if (!_testing || _debris == null) TestBreak();
            if (_debris == null)
            {
                Debug.LogWarning($"{HullBreakupEntry.LogTag} Tick Pushable Debris first.", this);
                return;
            }
            Bounds all = _states[0].Bounds;
            foreach (PieceState state in _states) all.Encapsulate(state.Bounds);
            float radius = Mathf.Max(0.1f, Mathf.Min(all.size.x, all.size.y) * 0.4f);
            float distance = all.extents.x + radius * 3f;

            GameObject ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            ball.name = "Test push ball";
            ball.transform.position = transform.TransformPoint(all.center + Vector3.right * distance);
            ball.transform.localScale = Vector3.one * radius * 2f;
            Rigidbody body = ball.AddComponent<Rigidbody>();
            body.useGravity = false;
            body.mass = 1000f;
            body.velocity = transform.TransformDirection(Vector3.left) * distance / 4f;
            Destroy(ball, 20f);
        }

        private bool CanTest()
        {
            if (Application.isPlaying && _states.Count > 0 && _states.Count == _pieces.Length && enabled) return true;
            Debug.LogWarning($"{HullBreakupEntry.LogTag} The test needs Play mode, a hull in the scene, and pieces made first.", this);
            return false;
        }

        private void Restore()
        {
            _broken = false;
            _moving = false;
            if (_debris != null) _debris.Remove();
            _debris = null;
            foreach (PieceState state in _states)
            {
                foreach (Follower f in state.Followers)
                {
                    if (f.Target == null) continue;
                    f.Target.localPosition = f.LocalPosition;
                    f.Target.localRotation = f.LocalRotation;
                }
                state.Followers.Clear();
            }
            RemoveMapCopies();
            Draw(false, false);
            RestoreEngineGlow();
        }

        // forceRenderingOff is separate from Renderer.enabled and LOD groups, which vanilla uses for fog of war.
        private void Draw(bool broken, bool visible)
        {
            _piecesDrawn = broken && visible;
            foreach (Renderer r in _intactRenderers)
                if (r != null) r.forceRenderingOff = broken;
            foreach (PieceState state in _states)
                foreach (Renderer r in state.Renderers)
                    if (r != null) r.forceRenderingOff = !_piecesDrawn;
            foreach (Renderer r in _mapRenderers)
                if (r != null) r.forceRenderingOff = !_piecesDrawn;
        }

        // Done at the break, when all mounts are in place.
        private void CollectFollowers()
        {
            Dictionary<HullSocket, int> forced = new Dictionary<HullSocket, int>();
            for (int i = 0; i < _pieces.Length; i++)
            {
                _states[i].Followers.Clear();
                AddFollower(_states[i], _pieces[i].Root);
                foreach (Transform extra in _pieces[i].AlsoMoves)
                    if (extra != null) AddFollower(_states[i], extra);
                foreach (HullSocket socket in _pieces[i].Mounts)
                    if (socket != null) forced[socket] = i;
            }

            List<Bounds> bounds = _states.ConvertAll(x => x.Bounds);
            foreach (HullSocket socket in _hull.GetComponentsInChildren<HullSocket>(true))
            {
                // A mount on top of another mount already moves with it.
                Transform parent = socket.transform.parent;
                if (parent != null && parent.GetComponentInParent<HullSocket>() != null) continue;

                if (!forced.TryGetValue(socket, out int index))
                    index = NearestPiece(bounds, transform.InverseTransformPoint(socket.transform.position));
                AddFollower(_states[index], socket.transform);
            }
        }

        private static int NearestPiece(List<Bounds> pieces, Vector3 hullPoint)
        {
            int best = 0;
            float bestOutside = float.MaxValue, bestCenter = float.MaxValue;
            for (int i = 0; i < pieces.Count; i++)
            {
                float outside = pieces[i].SqrDistance(hullPoint);
                float center = (pieces[i].center - hullPoint).sqrMagnitude;
                if (outside < bestOutside || (outside == bestOutside && center < bestCenter))
                {
                    best = i;
                    bestOutside = outside;
                    bestCenter = center;
                }
            }
            return best;
        }

        private void AddFollower(PieceState state, Transform target)
        {
            state.Followers.Add(new Follower
            {
                Target = target,
                LocalPosition = target.localPosition,
                LocalRotation = target.localRotation,
                HullPosition = transform.InverseTransformPoint(target.position),
                HullRotation = Quaternion.Inverse(transform.rotation) * target.rotation
            });
        }

        // Away from the middle of the ship. Own random generator: same result everywhere, UnityEngine.Random untouched.
        // core: piece that stays with the ship and does not move, or -1. The others drift away from it.
        private void PickDirections(int core)
        {
            System.Random random = new System.Random(_ship != null ? unchecked((int)_ship.netId) : 1);
            Vector3 middle = Vector3.zero;
            foreach (PieceState state in _states) middle += state.Bounds.center;
            middle /= _states.Count;
            if (core >= 0) middle = _states[core].Bounds.center;

            foreach (PieceState state in _states)
            {
                Vector3 jitter = RandomVector(random);
                Vector3 outward = state.Bounds.center - middle;
                Vector3 direction = (outward.sqrMagnitude > 0.0001f ? outward.normalized : Vector3.zero) + jitter * 0.3f;
                state.Direction = direction.sqrMagnitude > 0.0001f ? direction.normalized : Vector3.up;
                Vector3 axis = RandomVector(random);
                state.Axis = axis.sqrMagnitude > 0.0001f ? axis.normalized : Vector3.right;
                float share = 0.5f + 0.5f * (float)random.NextDouble();
                state.Spin = _keepRotating ? _rotationSpeed * share : 0f;
            }
            if (core < 0) return;
            _states[core].Direction = _states[core].Axis = Vector3.zero;
            _states[core].Spin = 0f;
        }

        private static Vector3 RandomVector(System.Random random)
        {
            return new Vector3((float)random.NextDouble() * 2f - 1f, (float)random.NextDouble() * 2f - 1f, (float)random.NextDouble() * 2f - 1f);
        }

        private void Move()
        {
            if (_debris != null)
            {
                FollowDebris();
                return;
            }

            float elapsed = Time.time - _breakTime;
            float t = Mathf.Clamp01(elapsed / _driftTime);
            float amount = 1f - (1f - t) * (1f - t);    // starts at full speed, slows to a stop

            foreach (PieceState state in _states)
            {
                Vector3 center = state.Bounds.center;
                Vector3 offset = state.Direction * (_driftDistance * amount);
                Quaternion turn = Quaternion.AngleAxis((_driftAngle * amount + state.Spin * elapsed) % 360f, state.Axis);
                foreach (Follower f in state.Followers)
                {
                    if (f.Target == null) continue;
                    f.Target.position = transform.TransformPoint(center + turn * (f.HullPosition - center) + offset);
                    f.Target.rotation = transform.rotation * turn * f.HullRotation;
                }
            }
            if (t >= 1f && !_keepRotating) _moving = false;
        }

        // The renderers and mounts stay children of the ship and are placed on the physics bodies every frame.
        private void FollowDebris()
        {
            Vector3 scale = transform.lossyScale;
            for (int i = 0; i < _states.Count; i++)
            {
                Transform body = _debris.GetBody(i);
                if (body == null) continue;
                Vector3 position = body.position;
                Quaternion rotation = body.rotation;
                foreach (Follower f in _states[i].Followers)
                {
                    if (f.Target == null) continue;
                    f.Target.SetPositionAndRotation(
                        position + rotation * Vector3.Scale(f.HullPosition - _states[i].Bounds.center, scale),
                        rotation * f.HullRotation);
                }
            }
        }

        private Bounds HullBounds(Transform root)
        {
            Bounds result = new Bounds();
            bool any = false;
            foreach (MeshFilter filter in root.GetComponentsInChildren<MeshFilter>(true))
            {
                if (filter.sharedMesh == null) continue;
                Bounds mesh = filter.sharedMesh.bounds;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = mesh.center + Vector3.Scale(mesh.extents,
                        new Vector3((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f, (i & 4) == 0 ? -1f : 1f));
                    Vector3 point = transform.InverseTransformPoint(filter.transform.TransformPoint(corner));
                    if (any) result.Encapsulate(point);
                    else { result = new Bounds(point, Vector3.zero); any = true; }
                }
            }
            return any ? result : new Bounds(transform.InverseTransformPoint(root.position), Vector3.zero);
        }
    }
}
