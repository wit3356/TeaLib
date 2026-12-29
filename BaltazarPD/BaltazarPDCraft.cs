// BaltazarPDCraft - opt-in marker for craft turret point defence. Put it on the craft prefab ROOT, the same
// GameObject as Spacecraft. Craft without it are never touched by BaltazarPD.
//
// Why the root: Mirror NetworkIdentity.InitializeNetworkBehaviours() collects NetworkBehaviours with
// GetComponents<NetworkBehaviour>() on its own GameObject only (verified in ClaudeCode\Mirror), so a child
// component would never be synced. Vanilla puts the runtime weapons there too (Spacecraft.AddRuntimeBehaviour<T>
// does gameObject.AddComponent<T>() on the craft root), so a turret's ComponentIndex is the same on server and
// clients for the same craft pattern.
//
// Netcode (no Mirror Weaver in this project, so the sync code is hand-written like vanilla's woven code):
//   dirty bit 1 = turret targets: byte count, then per turret: byte weapon ComponentIndex, ushort track ID (0 = none)
//   dirty bit 2 = flight settings: 10 bytes (BaltazarPDSettings.Write)
// The server only marks a bit dirty when a value really changes, so nothing is sent while targets stay the same.

using System.Collections.Generic;
using Game.Sensors;
using Mirror;
using SmallCraft;
using SmallCraft.Components.Runtime;
using UnityEngine;

namespace BaltazarPD
{
    [DisallowMultipleComponent]
    public class BaltazarPDCraft : NetworkBehaviour
    {
        [Header("BaltazarPD flight defaults (panel starts with these)")]
        [SerializeField] private BaltazarPDMode _defaultMode = BaltazarPDMode.Both;
        [SerializeField] private BaltazarPDZone _defaultZone = BaltazarPDZone.Guard;
        [SerializeField] private BaltazarPDCoherence _defaultCoherence = BaltazarPDCoherence.Split;
        [SerializeField] private BaltazarPDRange _defaultRange = BaltazarPDRange.Max;
        [SerializeField] private BaltazarPDGuard _defaultGuard = BaltazarPDGuard.M250;
        [SerializeField] private BaltazarPDPosition _defaultPositioning = BaltazarPDPosition.Manual;
        [SerializeField] private BaltazarPDRotate _defaultRotate = BaltazarPDRotate.Outward;
        [SerializeField] private BaltazarPDTurn _defaultTurn = BaltazarPDTurn.Yes;
        [SerializeField] private BaltazarPDLayout _defaultLayout = BaltazarPDLayout.Ring;
        [SerializeField] private BaltazarPDSpacing _defaultSpacing = BaltazarPDSpacing.M100;

        public const ulong DirtyBitTargets = 1UL;
        public const ulong DirtyBitSettings = 2UL;

        // Spacecraft -> marker, so patches and the director never call GetComponent in hot paths.
        private static readonly Dictionary<Spacecraft, BaltazarPDCraft> _byCraft = new Dictionary<Spacecraft, BaltazarPDCraft>();

        private BaltazarPDSettings _settings;
        private bool _settingsInitialized;

        // Synced: weapon ComponentIndex -> track ID (0 = no target). Written on the server, read on clients.
        private readonly Dictionary<byte, ushort> _turretTargets = new Dictionary<byte, ushort>();

        // Server only, not synced: what the director last gave each turret.
        internal readonly Dictionary<RuntimeCraftAmmoWeapon, TurretAssignment> Assignments = new Dictionary<RuntimeCraftAmmoWeapon, TurretAssignment>();

        // Server only, not synced: radar locks BaltazarPD set (BaltazarPDRadarLock), so we only ever clear our own.
        internal readonly Dictionary<CraftBaseSensor, ITrack> RadarLocks = new Dictionary<CraftBaseSensor, ITrack>();

        // Server only, not synced: PD facing picked by the director (BaltazarPDFacing).
        // FaceTrack set = turn for that threat; FaceOutward = no threat, turn the best turret side away from the
        // guarded ship; FaceHeading = no threat, match the guarded ship's heading (ROT HDG); none = vanilla facing.
        // FaceLocalDirection = the spot in the craft's own frame that should point at the threat (or outward).
        internal ITrack FaceTrack;
        internal bool FaceOutward;
        internal bool FaceHeading;
        internal bool FaceMovement;      // no threat, face the guarded ship's movement direction (ROT MOV)
        internal Vector3 FaceLocalDirection;
        internal float FaceSetTime;      // Time.time of the director tick that set it; stale picks are ignored

        internal void ClearFacing()
        {
            FaceTrack = null;
            FaceOutward = false;
            FaceHeading = false;
            FaceMovement = false;
        }

        // Server only, not synced: close PD guard (BaltazarPDGuardStation). Set on the flight LEAD's marker by the
        // director: the most urgent threat to the guarded ship, used to place the station. Null = no threat seen.
        internal ITrack GuardThreatTrack;
        internal float GuardThreatTime;  // Time.time of the director tick that set it; stale picks are ignored

        // Server only, not synced: on the flight LEAD's marker, "every living member is marked", looked up once per
        // physics step (BaltazarPDGuardStation.TryGetCloseGuard is called several times per craft per step).
        internal float AllMarkedTime = -1f;
        internal SpacecraftGroup AllMarkedGroup;
        internal bool AllMarked;

        // Server only, not synced: the guard spot (POS MAN) on the flight LEAD's marker. GuardSpotOrder = the guard
        // order it was taken for (a new order takes a new spot); GuardSpotLocal = unit direction from the ship to the
        // lead at that moment, in the ship's own frame, so the spot turns with the ship.
        internal object GuardSpotOrder;
        internal Vector3 GuardSpotLocal;

        // Server only, not synced: the ship the spot was taken for, and whether the flight left the guard order only
        // for vanilla's guard chase (an attack order that returns to guarding that ship). Then the new guard order
        // vanilla gives after the chase keeps the old spot, so non-skiff flights fly back to their post (Wit, 2026-12-15).
        internal object GuardSpotShip;
        internal bool GuardChaseKeepsSpot;

        // Server only, not synced: last direction the guarded ship moved in (ROT MOV), world space. Zero = never seen moving.
        internal Vector3 LastShipMoveDirection;
        internal object LastShipMoveShip;

        internal struct TurretAssignment
        {
            public ITrack Track;     // null = idle
            public bool Fallback;    // true = Track is the craft's own attack target (no PD candidate was found)
        }

        public Spacecraft Craft { get; private set; }

        public BaltazarPDSettings Settings
        {
            get
            {
                EnsureSettings();
                return _settings;
            }
        }

        public BaltazarPDSettings PrefabDefaults => new BaltazarPDSettings
        {
            Mode = _defaultMode,
            Zone = _defaultZone,
            Coherence = _defaultCoherence,
            Range = _defaultRange,
            Guard = _defaultGuard,
            Positioning = _defaultPositioning,
            Rotate = _defaultRotate,
            Turn = _defaultTurn,
            Layout = _defaultLayout,
            Spacing = _defaultSpacing,
        }.Sanitized();

        public static bool TryGet(Spacecraft craft, out BaltazarPDCraft marker)
        {
            if (craft == null)
            {
                marker = null;
                return false;
            }
            if (_byCraft.TryGetValue(craft, out marker) && marker != null)
                return true;
            marker = null;
            return false;
        }

        private void Awake()
        {
            EnsureSettings();
            Craft = GetComponent<Spacecraft>();
            if (Craft == null)
            {
                Debug.LogWarning($"[BaltazarPD] {name}: BaltazarPDCraft must be on the craft root next to Spacecraft. Ignored.");
                return;
            }
            _byCraft[Craft] = this;
        }

        private void OnDestroy()
        {
            if (Craft != null && _byCraft.TryGetValue(Craft, out BaltazarPDCraft m) && m == this)
                _byCraft.Remove(Craft);
        }

        private void EnsureSettings()
        {
            if (_settingsInitialized) return;
            _settings = PrefabDefaults;
            _settingsInitialized = true;
        }

        // ----------------------------------------------------------------- server API

        internal void ServerSetSettings(BaltazarPDSettings s)
        {
            if (!isServer) return;
            EnsureSettings();
            s = s.Sanitized();
            if (s.Equals(_settings)) return;
            _settings = s;
            SetSyncVarDirtyBit(DirtyBitSettings);
        }

        internal void ServerSetTurretTarget(RuntimeCraftAmmoWeapon weapon, ITrack track)
        {
            if (!isServer || weapon == null) return;
            int index = weapon.ComponentIndex;
            if (index < 0 || index > byte.MaxValue) return;
            byte key = (byte)index;
            ushort id = track != null ? track.ID.ID : (ushort)0;
            if (_turretTargets.TryGetValue(key, out ushort old) && old == id) return;
            if (!_turretTargets.ContainsKey(key) && id == 0)
            {
                // Never had a target and still has none: nothing to send.
                _turretTargets[key] = 0;
                return;
            }
            _turretTargets[key] = id;
            SetSyncVarDirtyBit(DirtyBitTargets);
        }

        // ----------------------------------------------------------------- client API

        public bool TryGetTurretTarget(int componentIndex, out ushort trackId)
        {
            trackId = 0;
            if (componentIndex < 0 || componentIndex > byte.MaxValue) return false;
            return _turretTargets.TryGetValue((byte)componentIndex, out trackId) && trackId != 0;
        }

        // ----------------------------------------------------------------- hand-written sync (no Weaver)

        // NetworkBehaviour declares these "protected virtual" (ClaudeCode\Mirror\NetworkBehaviour.cs).
        // If the compiler reports CS0507 (access modifier mismatch), change both to "public override".
        protected override bool SerializeSyncVars(NetworkWriter writer, bool initialState)
        {
            bool changed = base.SerializeSyncVars(writer, initialState);
            EnsureSettings();
            if (initialState)
            {
                WriteTargets(writer);
                _settings.Write(writer);
                return true;
            }
            writer.WriteULong(syncVarDirtyBits);
            if ((syncVarDirtyBits & DirtyBitTargets) != 0UL)
            {
                WriteTargets(writer);
                changed = true;
            }
            if ((syncVarDirtyBits & DirtyBitSettings) != 0UL)
            {
                _settings.Write(writer);
                changed = true;
            }
            return changed;
        }

        protected override void DeserializeSyncVars(NetworkReader reader, bool initialState)
        {
            base.DeserializeSyncVars(reader, initialState);
            EnsureSettings();
            if (initialState)
            {
                ReadTargets(reader);
                _settings = BaltazarPDSettings.Read(reader);
                return;
            }
            ulong dirty = reader.ReadULong();
            if ((dirty & DirtyBitTargets) != 0UL)
                ReadTargets(reader);
            if ((dirty & DirtyBitSettings) != 0UL)
                _settings = BaltazarPDSettings.Read(reader);
        }

        private void WriteTargets(NetworkWriter writer)
        {
            int count = Mathf.Min(_turretTargets.Count, byte.MaxValue);
            writer.WriteByte((byte)count);
            int written = 0;
            foreach (KeyValuePair<byte, ushort> kv in _turretTargets)
            {
                if (written >= count) break;
                writer.WriteByte(kv.Key);
                writer.WriteUShort(kv.Value);
                written++;
            }
        }

        private void ReadTargets(NetworkReader reader)
        {
            _turretTargets.Clear();
            int count = reader.ReadByte();
            for (int i = 0; i < count; i++)
            {
                byte key = reader.ReadByte();
                ushort id = reader.ReadUShort();
                _turretTargets[key] = id;
            }
        }
    }
}
