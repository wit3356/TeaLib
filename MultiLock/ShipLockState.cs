using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Game;
using Game.Orders.Tasks;
using Game.Sensors;
using Game.Units;
using HarmonyLib;
using Ships;
using Ships.Controls;
using UnityEngine;

namespace MultiLock.Server
{
    /// <summary>
    /// Server-side multi-lock state of one opted-in ship.
    ///
    /// Model:
    ///  - Entries: the ship's lock orders in the order they were given (index 0 = oldest).
    ///  - Slots: lock slots on the ship's lock-capable radars (weapon-integrated radars excluded),
    ///    sorted strongest first (signal strength, then lock accuracy).
    ///    v1: one slot per radar. v2 will give some radars more slots (see GetSlotCount).
    ///  - Cap = number of slots fitted (damaged radars count), so damage never deletes orders.
    ///
    /// Assignment (newest -> oldest):
    ///  - A NEW lock takes the strongest radar that can serve it (option C). The lock that was there
    ///    moves to another radar (one shift of a third lock allowed); if that is impossible the new lock
    ///    tries the next radar instead, so nothing is lost.
    ///  - Otherwise a lock keeps its radar; else takes a free radar (preferring one already locked on its
    ///    target, e.g. a backup = zero gap); else shifts another lock to make room; else takes the radar of
    ///    the oldest lock that holds one (that lock waits).
    ///  - Spare radars back up the newest locks.
    ///  - Hull marker (MultiLockMarker on the hull prefab root): multi-lock is always on, the module rule below is skipped.
    ///  - Module: multi-lock needs at least one functional marked module (2 s grace). While none works,
    ///    only the newest lock holds radars (all of them, vanilla-like); the others wait and come back on repair.
    ///  - Lock verification: if a radar does not really hold its assigned lock after a few seconds
    ///    (stealth, weak signal, jamming), that radar+target pair is blocked for a while and the lock moves.
    ///    Turreted radars: the time counts only while the target is inside the radar's cone, so a turret that is still
    ///    turning is not given up on (unless it can't get there within ConeTimeout). A dropped lock restarts the time.
    ///    Jammed locks: (A) a lock that failed verification ("struggling") only uses free radars, never takes or
    ///    shifts radars of other locks; (B) spare radars keep backing it up despite the block (they keep trying,
    ///    vanilla-like burn-through) and a spare radar that really gets the lock is promoted at once.
    /// </summary>
    internal sealed class ShipLockState
    {
        private const float TickInterval = 0.5f;          // assignment pass rate
        private const float Grace = 2.5f;                 // seconds a slot may be unable to serve before it is reassigned
        private const float RetryInterval = 3f;           // re-request locks (after weak signal / radar back on)
        private const float RangeMargin = 1.05f;
        private const float VerifyTimeFixed = 6f;         // time a fixed radar gets to acquire its lock
        private const float VerifyTimeTurret = 10f;       // same for a turreted radar, counted while the target is inside its cone
        private const float ConeTimeout = 16f;            // turreted radar that still hasn't got the target into its cone
        private const float CantLockCooldown = 12f;       // how long a failed radar+target pair is avoided
        private const float ModuleGrace = 2f;             // module must stay up/down this long before the mode switches
        private const float StrengthTieDb = 0.5f;         // radars within this many dB count as equally strong
        private const float LockErrorTie = 1.05f;         // and within 5% lock error

        // Lock verification only acts once a real lock has been observed at least once (proves LockedTrack is tracked on the server).
        private static bool _verificationProven;

        private static readonly AccessTools.FieldRef<ShipController, List<ISensorComponent>> LockingSensorsRef =
            AccessTools.FieldRefAccess<ShipController, List<ISensorComponent>>("_lockingSensors");

        private static readonly AccessTools.FieldRef<ShipController, LockTargetTask> ActiveLockOrderRef =
            AccessTools.FieldRefAccess<ShipController, LockTargetTask>("_activeLockOrder");

        private static readonly AccessTools.FieldRef<LockTargetTask, TrackIdentifier> TaskTargetIdRef =
            AccessTools.FieldRefAccess<LockTargetTask, TrackIdentifier>("_targetId");

        private static readonly AccessTools.FieldRef<LockTargetTask, ITrack> TaskTargetRef =
            AccessTools.FieldRefAccess<LockTargetTask, ITrack>("_target");

        private sealed class Entry
        {
            public LockTargetTask Task;
            public bool Dead;
            public bool WantsBest; // new lock: claim the strongest radar once
            // Failed lock verification since its last real lock (jamming / stealth / weak signal).
            // Such a lock never takes or shifts radars from other locks; it only uses free radars (rule A).
            public bool Struggling;
        }

        private sealed class Slot
        {
            public ISensorComponent Sensor;
            public SensorProbe Probe;
            public string Name;
            public Entry Holder;
            public bool Backup;
            public float BadSince = -1f;
            public TrackIdentifier? Applied;
            public bool AppliedSet;
            public float VerifySince;     // unlocked since: lock requested, radar assigned, or lock last seen
            public float ConeSince = -1f; // target inside the radar's cone since (-1 = it is outside)
            public readonly Dictionary<TrackIdentifier, float> CantLockUntil = new Dictionary<TrackIdentifier, float>();
        }

        private readonly ShipController _ship;
        private readonly List<HullComponent> _modules;
        private readonly bool _hullMarked; // marker on the hull prefab root: multi-lock always on (no module to lose)
        private readonly List<Entry> _entries = new List<Entry>();
        private readonly List<Entry> _active = new List<Entry>(); // entries allowed to hold radars this pass
        private readonly List<Slot> _slots = new List<Slot>();
        private readonly Dictionary<Entry, ITrack> _tracks = new Dictionary<Entry, ITrack>();
        private int _knownLockingSensorCount = -1;
        private int _batchDepth;
        private float _nextTick;
        private float _nextRetry;

        // Module state: multi-lock only works while at least one marked module is functional.
        private bool _moduleActive = true;
        private bool _moduleRaw = true;
        private float _moduleRawSince;

        public ShipLockState(ShipController ship, List<HullComponent> modules, bool hullMarked)
        {
            _ship = ship;
            _modules = modules ?? new List<HullComponent>();
            _hullMarked = hullMarked;
            _moduleRaw = _moduleActive = AnyModuleWorking();
            _moduleRawSince = Time.time;
        }

        public bool HasSlots
        {
            get
            {
                EnsureSlots();
                return _slots.Count > 0;
            }
        }

        private int Cap => _slots.Count;

        /// <summary>Lock order keys, oldest first (used by the hotkey on a host).</summary>
        public List<string> GetEntryKeysOldestFirst()
        {
            Prune();
            return _entries.Select(e => e.Task.Key).ToList();
        }

        // ------------------------------------------------------------------ order handling

        /// <summary>Replacement for ShipController.SetLockOrder on opted-in ships. Returns the track the order should hold, or null (order completes itself).</summary>
        public ITrack HandleLockOrder(LockTargetTask task)
        {
            EnsureSlots();
            Prune();

            ITrack track = SafeGetTrack(task.TargetID);
            Entry existing = Find(task);

            // Same order calling again = vanilla group retarget (its craft died, it picked a random member).
            if (existing != null)
                return HandleRetarget(existing, track);

            if (track == null)
                return null; // vanilla also returns null here; the order completes itself

            Entry sameTarget = FindByTarget(task.TargetID, null);
            if (sameTarget != null)
            {
                if (track.MemberOf == null)
                {
                    // Toggle: lock order on an already-locked track releases that lock.
                    MLLog.Verbose($"{ShipName}: toggle off {task.TargetID}.");
                    CompleteEntry(sameTarget);
                    return null;
                }

                // Flight: add a lock on a different, unlocked craft of the same flight.
                ITrack alternative = PickUnlockedGroupMember(track, null);
                if (alternative == null)
                {
                    // Every craft of that flight is already locked: release the oldest lock on it.
                    object group = track.MemberOf;
                    Entry oldestInGroup = _entries.FirstOrDefault(e => !e.Dead && IsInGroup(e, group));
                    MLLog.Verbose($"{ShipName}: flight fully locked, releasing oldest lock on it.");
                    if (oldestInGroup != null)
                        CompleteEntry(oldestInGroup);
                    return null;
                }

                SetTaskTarget(task, alternative);
                track = alternative;
            }

            _entries.Add(new Entry { Task = task, WantsBest = true });
            MLLog.Verbose($"{ShipName}: new lock {task.TargetID} ({_entries.Count}/{Cap}).");

            // Over the cap: drop the oldest.
            _batchDepth++;
            try
            {
                int guard = 0;
                while (_entries.Count > Cap && guard++ < 32)
                {
                    Entry oldest = _entries[0];
                    MLLog.Verbose($"{ShipName}: cap reached, dropping oldest lock {oldest.Task.TargetID}.");
                    CompleteEntry(oldest);
                    _entries.Remove(oldest); // in case completion did not come back through UnlockTarget
                }
            }
            finally
            {
                _batchDepth--;
            }

            UpdateActiveLockOrder();
            Reassign();
            return track;
        }

        private ITrack HandleRetarget(Entry entry, ITrack track)
        {
            if (track != null && FindByTarget(entry.Task.TargetID, entry) != null)
            {
                // The random pick landed on a craft another lock already holds: pick an unlocked one.
                ITrack alternative = PickUnlockedGroupMember(track, entry);
                if (alternative == null)
                {
                    // Nothing left to lock: end this lock and free its radar.
                    MLLog.Verbose($"{ShipName}: no unlocked craft left for retarget, ending lock.");
                    entry.Dead = true;
                    _entries.Remove(entry);
                    UpdateActiveLockOrder();
                    Reassign();
                    return null; // the order completes itself on its next update
                }

                SetTaskTarget(entry.Task, alternative);
                track = alternative;
            }

            entry.Struggling = false; // new craft: give it a fair try
            MLLog.Verbose($"{ShipName}: lock retargeted to {entry.Task.TargetID}.");
            UpdateActiveLockOrder();
            Reassign();
            return track;
        }

        /// <summary>Replacement for ShipController.UnlockTarget on opted-in ships.</summary>
        public void HandleUnlock(LockTargetTask completing)
        {
            if (completing == null)
            {
                // Unknown caller: vanilla semantics = release everything.
                CancelAll();
                return;
            }

            Entry entry = Find(completing);
            if (entry != null)
            {
                _entries.Remove(entry);
                MLLog.Verbose($"{ShipName}: lock {completing.TargetID} released ({_entries.Count} left).");
            }

            UpdateActiveLockOrder();
            Reassign();
        }

        /// <summary>Replacement for ShipController.CancelLockOrders (docking, full EMCON hotkey).</summary>
        public void CancelAll()
        {
            _batchDepth++;
            try
            {
                foreach (Entry e in _entries.ToList())
                {
                    CompleteEntry(e);
                    _entries.Remove(e);
                }
            }
            finally
            {
                _batchDepth--;
            }

            UpdateActiveLockOrder();
            Reassign();
        }

        public void Tick()
        {
            float now = Time.time;
            if (now < _nextTick)
                return;
            _nextTick = now + TickInterval;

            bool modeChanged = UpdateModuleState(now);

            if (_entries.Count == 0)
                return;

            if (modeChanged)
                MLLog.Verbose(_moduleActive
                    ? $"{ShipName}: multi-lock module working again, restoring all locks."
                    : $"{ShipName}: no working multi-lock module, holding only the newest lock.");

            Reassign();

            if (now >= _nextRetry)
            {
                _nextRetry = now + RetryInterval;
                RetryLocks();
            }
        }

        // ------------------------------------------------------------------ assignment

        private void Reassign()
        {
            if (_batchDepth > 0)
                return; // deferred: the batch owner calls Reassign() when done

            EnsureSlots();
            Prune();

            if (_entries.Count == 0)
            {
                ReleaseAllSlots();
                return;
            }

            float now = Time.time;

            // Radar EMCON off: main radars are off, fire-control radars ignore EMCON and keep working.
            // No freeze: CanServe skips radars switched off by EMCON (RadarOn), so new locks go straight to the FCRs.
            bool frozen = false; // kept so the passes below stay unchanged

            _tracks.Clear();
            foreach (Entry e in _entries)
                _tracks[e] = SafeGetTrack(e.Task.TargetID);

            // Module down: only the newest lock may hold radars (vanilla-like), the others wait.
            _active.Clear();
            if (_moduleActive)
                _active.AddRange(_entries);
            else
                _active.Add(_entries[_entries.Count - 1]);

            // 1. Backups are recomputed every pass (their Applied state is kept, so a backup can be promoted with no gap).
            foreach (Slot s in _slots)
            {
                if (s.Backup)
                {
                    s.Holder = null;
                    s.Backup = false;
                }
            }

            // 2. Drop holders that are gone, holders their radar can't serve (after grace), and failed lock verifications.
            foreach (Slot s in _slots)
            {
                if (s.Holder == null)
                    continue;

                if (!_active.Contains(s.Holder))
                {
                    s.Holder = null;
                    s.BadSince = -1f;
                    continue;
                }

                if (frozen)
                    continue;

                ITrack t = _tracks[s.Holder];
                if (!CanServe(s, t))
                {
                    if (s.BadSince < 0f)
                        s.BadSince = now;
                    else if (now - s.BadSince >= Grace)
                    {
                        MLLog.Verbose($"{ShipName}: radar '{s.Name}' can't serve lock {s.Holder.Task.TargetID}, freeing it.");
                        s.Holder = null;
                        s.BadSince = -1f;
                    }
                    continue;
                }

                s.BadSince = -1f;

                if (VerificationFailed(s, s.Holder, t, now))
                {
                    TrackIdentifier id = s.Holder.Task.TargetID;
                    s.CantLockUntil[id] = now + CantLockCooldown;
                    if (!s.Holder.Struggling)
                    {
                        s.Holder.Struggling = true;
                        MLLog.Verbose($"{ShipName}: lock {id} can't get a real lock (jamming / stealth?); it will only use free radars until it locks.");
                    }
                    MLLog.Verbose($"{ShipName}: radar '{s.Name}' could not lock {id}, trying another radar.");
                    s.Holder = null;
                }
            }

            if (!frozen)
            {
                // 3. Newest -> oldest.
                for (int i = _active.Count - 1; i >= 0; i--)
                {
                    Entry e = _active[i];
                    ITrack t = _tracks[e];
                    if (t == null)
                        continue;

                    if (e.WantsBest)
                    {
                        e.WantsBest = false;
                        if (TryTakeBest(e, t))
                            continue;
                    }

                    if (HoldsPrimary(e))
                        continue;

                    // B: a spare radar that kept trying and really got the lock is promoted at once (burn-through).
                    Slot free = e.Struggling ? LockedSpareSlot(e, t) : null;
                    if (free == null)
                        free = BestFreeSlot(e, t, null);
                    if (free != null)
                    {
                        Take(free, e);
                        continue;
                    }

                    // A: a lock that can't get a real lock never disturbs locks that work.
                    if (e.Struggling)
                        continue;

                    if (TryShiftFor(e, t))
                        continue;

                    // Last resort: the oldest lock that holds a radar able to serve this one gives it up (it waits).
                    for (int j = 0; j < i; j++)
                    {
                        Entry older = _active[j];
                        Slot stolen = _slots.FirstOrDefault(s => s.Holder == older && !s.Backup && CanServe(s, t));
                        if (stolen != null)
                        {
                            MLLog.Verbose($"{ShipName}: lock {e.Task.TargetID} takes radar '{stolen.Name}' from older lock {older.Task.TargetID} (it waits).");
                            Take(stolen, e);
                            break;
                        }
                    }
                }

                // 4. Spare radars back up the newest locks they can serve (strongest spare first).
                foreach (Slot s in _slots)
                {
                    if (s.Holder != null || !s.Sensor.IsWorking || !RadarOn(s.Sensor))
                        continue;

                    for (int i = _active.Count - 1; i >= 0; i--)
                    {
                        Entry e = _active[i];
                        // B: spare radars keep trying even a blocked target (vanilla-like burn-through attempts).
                        if (CanServe(s, _tracks[e], ignoreCooldown: true))
                        {
                            s.Holder = e;
                            s.Backup = true;
                            break;
                        }
                    }
                }
            }

            // 5. Apply only what changed (SensorTurretComponent sends an RPC on every call).
            bool changed = false;
            foreach (Slot s in _slots)
            {
                TrackIdentifier? desired = s.Holder?.Task.TargetID;
                if (s.AppliedSet && Nullable.Equals(s.Applied, desired))
                    continue;

                // Fire-control radars ignore a target the ship has no track for and keep the OLD one.
                // Clear first so a radar never keeps locking a released or reassigned target.
                if (desired.HasValue && s.Probe != null && s.Probe.IsFireControl && s.AppliedSet && s.Applied.HasValue)
                    s.Sensor.SetLockedTarget(null);

                s.Sensor.SetLockedTarget(desired);
                s.Applied = desired;
                s.AppliedSet = true;
                RestartVerify(s, now);
                changed = true;
            }

            if (changed && Settings.Verbose)
                MLLog.Verbose(DescribeState());
        }

        /// <summary>Option C: the new lock takes the strongest radar that can serve it, moving the lock that was there without losing it.</summary>
        private bool TryTakeBest(Entry e, ITrack t)
        {
            // Top tier = radars as strong as the strongest one that can serve this target.
            // A free radar in that tier is taken first, so equal radars never displace each other.
            Slot top = _slots.FirstOrDefault(s => CanServe(s, t));
            if (top == null)
                return false;

            Slot freeInTier = null;
            foreach (Slot s in _slots)
            {
                if (s.Holder != null || !SameTier(s, top) || !CanServe(s, t))
                    continue;

                if (s.AppliedSet && Nullable.Equals(s.Applied, (TrackIdentifier?)e.Task.TargetID))
                {
                    freeInTier = s;
                    break;
                }

                if (freeInTier == null)
                    freeInTier = s;
            }

            if (freeInTier != null)
            {
                Take(freeInTier, e);
                return true;
            }

            foreach (Slot c in _slots) // strongest first
            {
                if (!CanServe(c, t))
                    continue;

                if (c.Holder == null)
                {
                    Take(c, e);
                    return true;
                }

                if (c.Holder == e)
                    return true;

                Entry displaced = c.Holder;
                var excluded = new HashSet<Slot> { c };
                if (TryRehome(displaced, excluded, 1))
                {
                    MLLog.Verbose($"{ShipName}: new lock {e.Task.TargetID} takes strongest radar '{c.Name}', lock {displaced.Task.TargetID} moved.");
                    Take(c, e);
                    return true;
                }
                // Moving the holder would lose a lock: try the next strongest radar.
            }

            return false;
        }

        private static bool SameTier(Slot a, Slot top)
        {
            if (a.Probe.StrengthDb < top.Probe.StrengthDb - StrengthTieDb)
                return false;

            float topErr = top.Probe.LockError;
            if (topErr >= float.MaxValue || a.Probe.LockError >= float.MaxValue)
                return topErr >= float.MaxValue || a.Probe.LockError <= topErr * LockErrorTie;

            return a.Probe.LockError <= topErr * LockErrorTie;
        }

        /// <summary>Make room for an entry without a radar by shifting another lock to a free radar.</summary>
        private bool TryShiftFor(Entry e, ITrack t)
        {
            foreach (Slot s in _slots)
            {
                if (s.Holder == null || s.Holder == e || s.Backup || !CanServe(s, t))
                    continue;

                Entry other = s.Holder;
                var excluded = new HashSet<Slot> { s };
                if (TryRehome(other, excluded, 0))
                {
                    MLLog.Verbose($"{ShipName}: lock {other.Task.TargetID} shifted to make room for {e.Task.TargetID}.");
                    Take(s, e);
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Move an entry to another radar (not in excluded). depth 1 allows shifting one more lock to make room.
        /// Free radars already locked on the target (backups) are preferred: zero-gap move.
        /// </summary>
        private bool TryRehome(Entry x, HashSet<Slot> excluded, int depth)
        {
            if (!_tracks.TryGetValue(x, out ITrack tx) || tx == null)
                return false;

            Slot free = BestFreeSlot(x, tx, excluded);
            if (free != null)
            {
                Take(free, x);
                return true;
            }

            if (depth <= 0)
                return false;

            foreach (Slot s in _slots)
            {
                if (excluded.Contains(s) || s.Holder == null || s.Holder == x || s.Backup || !CanServe(s, tx))
                    continue;

                Entry y = s.Holder;
                var deeper = new HashSet<Slot>(excluded) { s };
                if (TryRehome(y, deeper, depth - 1))
                {
                    Take(s, x);
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// B: a free radar (spare / former backup) that is already requested on this entry's target and really holds
        /// the lock, even if the pair is blocked by a failed verification. Clears the block.
        /// </summary>
        private Slot LockedSpareSlot(Entry e, ITrack t)
        {
            TrackIdentifier id = e.Task.TargetID;
            foreach (Slot s in _slots)
            {
                if (s.Holder != null || !s.AppliedSet || !Nullable.Equals(s.Applied, (TrackIdentifier?)id))
                    continue;
                if (s.Probe == null || !s.Probe.CanVerify || !CanServe(s, t, ignoreCooldown: true))
                    continue;
                if (!s.Probe.TryIsLockedOn(id, out bool locked) || !locked)
                    continue;

                s.CantLockUntil.Remove(id);
                e.Struggling = false;
                MLLog.Verbose($"{ShipName}: spare radar '{s.Name}' burned through on {id}, it takes the lock.");
                return s;
            }
            return null;
        }

        /// <summary>Best free radar for an entry: one already locked/requested on its target first, then strongest.</summary>
        private Slot BestFreeSlot(Entry e, ITrack t, HashSet<Slot> excluded)
        {
            TrackIdentifier? target = e.Task.TargetID;
            Slot best = null;

            foreach (Slot s in _slots) // strongest first
            {
                if (s.Holder != null || (excluded != null && excluded.Contains(s)) || !CanServe(s, t))
                    continue;

                if (s.AppliedSet && Nullable.Equals(s.Applied, target))
                    return s;

                if (best == null)
                    best = s;
            }

            return best;
        }

        private bool VerificationFailed(Slot s, Entry holder, ITrack track, float now)
        {
            if (s.Backup || s.Probe == null || !s.Probe.CanVerify)
                return false;

            TrackIdentifier? target = holder.Task.TargetID;
            if (!s.AppliedSet || !Nullable.Equals(s.Applied, target))
                return false; // not requested yet

            if (!s.Sensor.Enabled)
                return false;

            if (!s.Probe.TryIsLockedOn(target.Value, out bool locked))
                return false;

            if (locked)
            {
                RestartVerify(s, now); // if this lock drops later, the radar gets the full time to get it back

                if (holder.Struggling)
                {
                    holder.Struggling = false;
                    MLLog.Verbose($"{ShipName}: lock {target.Value} is locked again, back to normal.");
                }

                if (!_verificationProven)
                {
                    _verificationProven = true;
                    MLLog.Verbose("Lock verification active (real lock observed on the server).");
                }
                return false;
            }

            if (!s.Probe.IsTurret)
            {
                if (now - s.VerifySince < VerifyTimeFixed)
                    return false;
            }
            else if (s.Probe.HasInCone(track.TruePosition))
            {
                if (s.ConeSince < 0f)
                    s.ConeSince = now;
                if (now - s.ConeSince < VerifyTimeTurret)
                    return false;
            }
            else
            {
                s.ConeSince = -1f; // still turning
                if (now - s.VerifySince < ConeTimeout)
                    return false;
            }

            // Safety: only act once we have seen at least one real lock, which proves LockedTrack is maintained on the server.
            return _verificationProven;
        }

        private static void RestartVerify(Slot s, float now)
        {
            s.VerifySince = now;
            s.ConeSince = -1f;
        }

        /// <summary>Updates the debounced module state. Returns true if the effective mode changed.</summary>
        private bool UpdateModuleState(float now)
        {
            bool raw = AnyModuleWorking();
            if (raw != _moduleRaw)
            {
                _moduleRaw = raw;
                _moduleRawSince = now;
            }

            if (_moduleRaw == _moduleActive || now - _moduleRawSince < ModuleGrace)
                return false;

            _moduleActive = _moduleRaw;
            return true;
        }

        private bool AnyModuleWorking()
        {
            if (_hullMarked)
                return true;

            foreach (HullComponent m in _modules)
            {
                if (m != null && m.IsFunctional)
                    return true;
            }
            return false;
        }

        private void RetryLocks()
        {
            // Re-request held locks: a sensor drops its lock request by itself after a weak signal.
            // DeltaSensor ignores the call if it already holds that lock.
            foreach (Slot s in _slots)
            {
                if (s.Holder != null && s.Sensor.IsWorking && RadarOn(s.Sensor))
                    s.Sensor.SetLockedTarget(s.Holder.Task.TargetID);
            }
        }

        private void ReleaseAllSlots()
        {
            foreach (Slot s in _slots)
            {
                if (!s.AppliedSet || s.Applied.HasValue)
                    s.Sensor.SetLockedTarget(null);

                s.Holder = null;
                s.Backup = false;
                s.BadSince = -1f;
                s.Applied = null;
                // Not "set": the next lock re-applies every slot (PD may have used the radars meanwhile).
                s.AppliedSet = false;
            }
        }

        private bool HoldsPrimary(Entry e)
        {
            foreach (Slot s in _slots)
            {
                if (s.Holder == e && !s.Backup)
                    return true;
            }
            return false;
        }

        private static void Take(Slot slot, Entry entry)
        {
            slot.Holder = entry;
            slot.Backup = false;
            slot.BadSince = -1f;

            // A backup radar may have been requested on this target long ago: its time as main radar starts now.
            // Struggling locks don't get this, so they never hold a free radar longer than needed.
            if (!entry.Struggling)
                RestartVerify(slot, Time.time);
        }

        /// <summary>
        /// Same rule vanilla uses in ShipController.UpdateModuleEMCONStatus: an active sensor is on when it ignores
        /// EMCON (fire-control radars) or the ship's radar is on. Not ISensorComponent.Enabled: a fire-control
        /// radar may report Enabled only while it has a target, which would stop it from ever being assigned one.
        /// </summary>
        private bool RadarOn(ISensorComponent sensor)
        {
            return sensor.IgnoreEMCON || _ship.SensorsEnabled;
        }

        private bool CanServe(Slot slot, ITrack track, bool ignoreCooldown = false)
        {
            if (track == null || !track.IsValid)
                return false;

            ISensorComponent sensor = slot.Sensor;
            if (!sensor.IsWorking || !RadarOn(sensor))
                return false;

            if (!ignoreCooldown && slot.CantLockUntil.Count > 0 && slot.CantLockUntil.TryGetValue(track.ID, out float until))
            {
                if (Time.time < until)
                    return false;
                slot.CantLockUntil.Remove(track.ID);
            }

            float distance = Vector3.Distance(_ship.Position, track.KnownPosition);
            if (distance > sensor.MaxRange * RangeMargin)
                return false;

            return sensor.CanTrainOnTarget(track.KnownPosition);
        }

        // ------------------------------------------------------------------ slots

        private void EnsureSlots()
        {
            List<ISensorComponent> locking = LockingSensorsRef(_ship);
            int count = locking?.Count ?? 0;
            if (count == _knownLockingSensorCount)
                return;
            _knownLockingSensorCount = count;

            _slots.Clear();
            if (locking == null)
                return;

            // Radars built into weapons (PD turret fire control etc.) are never used.
            var integrated = new HashSet<ISensorComponent>();
            foreach (IHasIntegratedSensor w in _ship.Ship.Hull.CollectComponents<IHasIntegratedSensor>())
            {
                if (w?.Sensor != null)
                    integrated.Add(w.Sensor);
            }

            foreach (ISensorComponent sensor in locking)
            {
                if (sensor == null || integrated.Contains(sensor))
                    continue;

                SensorProbe probe = SensorProbe.Create(sensor);
                string name = (sensor as Component) != null ? ((Component)sensor).name : sensor.ToString();

                int slots = GetSlotCount(sensor);
                for (int i = 0; i < slots; i++)
                    _slots.Add(new Slot { Sensor = sensor, Probe = probe, Name = name });
            }

            // Strongest first: signal strength, then lock accuracy. Stable for equal radars (no needless moves).
            var ordered = _slots
                .Select((s, index) => new { s, index })
                .OrderByDescending(x => x.s.Probe.StrengthDb)
                .ThenBy(x => x.s.Probe.LockError)
                .ThenBy(x => x.index)
                .Select(x => x.s)
                .ToList();
            _slots.Clear();
            _slots.AddRange(ordered);

            if (Settings.Verbose)
            {
                string ranks = string.Join(", ", _slots.Select(s =>
                    $"{s.Name} ({s.Probe.StrengthDb:0.0} dB, lock err {(s.Probe.LockError >= float.MaxValue ? "n/a" : s.Probe.LockError.ToString("0.##"))}{(s.Probe.IsTurret ? ", turret" : "")}{(s.Probe.CanVerify ? ", verify: " + s.Probe.VerifySource : ", no verify")})"));
                MLLog.Verbose($"{ShipName}: {_slots.Count} lock slot(s), {integrated.Count} weapon radar(s) ignored. Strongest first: {ranks}");
            }
        }

        /// <summary>
        /// v1: every radar holds one lock.
        /// v2: read a MultiLockRadar marker on the radar prefab (LockSlots, ConeAngle) and return its slot count.
        /// Extra slots then also need: UpdateTrack isLocked patch, per-slot SNR check, cone check, maybe client sync.
        /// </summary>
        private static int GetSlotCount(ISensorComponent sensor)
        {
            return 1;
        }

        // ------------------------------------------------------------------ helpers

        private string ShipName => _ship != null ? _ship.ShipName : "?";

        private void Prune()
        {
            _entries.RemoveAll(e => e.Dead || e.Task == null || e.Task.IsFinished);
        }

        private Entry Find(LockTargetTask task)
        {
            if (ReferenceEquals(task, null))
                return null;
            string key = task.Key;
            return _entries.FirstOrDefault(e => e.Task.Key == key);
        }

        private Entry FindByTarget(TrackIdentifier id, Entry exclude)
        {
            return _entries.FirstOrDefault(e => e != exclude && !e.Dead && e.Task.TargetID == id);
        }

        private void CompleteEntry(Entry e)
        {
            e.Dead = true;
            if (!e.Task.IsFinished)
                e.Task.Complete(true); // comes back through UnlockTarget -> HandleUnlock
        }

        private void UpdateActiveLockOrder()
        {
            // PD uses CurrentLock (= _activeLockOrder.TargetID): while any lock exists, PD leaves the radars alone (vanilla rule).
            Entry newest = null;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (!_entries[i].Dead && !_entries[i].Task.IsFinished)
                {
                    newest = _entries[i];
                    break;
                }
            }

            ActiveLockOrderRef(_ship) = newest?.Task;
        }

        private ITrack SafeGetTrack(TrackIdentifier id)
        {
            try
            {
                return _ship.GetSensorTrack(id);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private bool IsInGroup(Entry e, object group)
        {
            ITrack t = SafeGetTrack(e.Task.TargetID);
            return t != null && group != null && ReferenceEquals(t.MemberOf, group);
        }

        /// <summary>Random craft of the track's flight that no other lock of this ship holds.</summary>
        private ITrack PickUnlockedGroupMember(ITrack track, Entry exclude)
        {
            var group = track.MemberOf;
            if (group == null)
                return null;

            var locked = new HashSet<TrackIdentifier>(
                _entries.Where(e => e != exclude && !e.Dead).Select(e => e.Task.TargetID));

            List<ITrack> candidates = _ship.GetSensorTracksInGroup(group)
                .Where(t => t != null && t.IsValid && !locked.Contains(t.ID))
                .ToList();

            if (candidates.Count == 0)
                return null;

            return candidates[UnityEngine.Random.Range(0, candidates.Count)];
        }

        private static void SetTaskTarget(LockTargetTask task, ITrack track)
        {
            TaskTargetIdRef(task) = track.ID;
            TaskTargetRef(task) = track;
        }

        private string DescribeState()
        {
            var sb = new StringBuilder();
            sb.Append(ShipName).Append(_moduleActive ? "" : " [module down: newest only]").Append(" locks (oldest -> newest): ");
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                var radars = _slots.Where(s => s.Holder == e)
                    .Select(s => s.Backup ? s.Name + "(backup)" : s.Name).ToList();
                sb.Append(e.Task.TargetID).Append(e.Struggling ? " (can't lock)" : "").Append(" [")
                    .Append(radars.Count > 0 ? string.Join(", ", radars) : "waiting")
                    .Append("]");
                if (i < _entries.Count - 1)
                    sb.Append(" | ");
            }
            return sb.ToString();
        }
    }
}
