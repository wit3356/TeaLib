// PDNoOverkill - stops marked PD turrets on the same ship from doubling up on one missile.
//
// Usage: add the PDNoOverkill component to the turret prefab (same GameObject as the
// weapon component, e.g. TurretedDiscreteWeaponComponent). Unmarked weapons are untouched.
// EW weapons (jammers, illuminators) are never treated as marked - the PD controller tasks
// them with its own logic.
//
// SERVER-ONLY LOGIC: PD tasking and firing are decided on the server (dedicated server or
// P2P host). Patches 1-3 no-op unless NetworkServer.active. ALL patches no-op unless the
// weapon carries the PDNoOverkill marker. Patch 4 (range check) also runs on clients so
// server and clients agree on what is in range for marked weapons.
// Results reach clients through vanilla RPCs (FireTrack / CeaseFire -> TargetTrack /
// StopTracking), so no new sync is needed.
// => The mod's Harmony patches must be applied on the dedicated server process too.
//
// Patches:
//   1. Postfix on PointDefenseController.TaskDirectWeapon:
//      - turret that can shoot now: if the stock logic put it on a target that already has
//        MaxPerTarget marked turrets claiming it, re-task it to an unclaimed target in range,
//        or make it hold fire (stay loaded) if there is none;
//      - turret that can't shoot now (reloading / cooling down / disabled / no power): it may
//        keep pre-aiming at the stock choice, but is taken out of the stock spread count
//        (WeaponsAssigned), so loaded turrets later in the same pass still cover that target.
//   2. Postfix on PointDefenseController.Update:
//      every 0.15 s (only on ships that carry marked turrets), give loaded marked turrets
//      that are idle - or whose target they can no longer engage (out of arc / range,
//      destroyed) - an unclaimed target as soon as one becomes engageable.
//   3. Prefix/Postfix on DiscreteWeaponComponent.OnTarget:
//      records which target a marked turret fired at, and until when that shot is still in
//      flight: now + the shot's flight time + HoldMargin. Flight time is the exact value
//      vanilla computed for this shot (DiscreteWeaponComponent._currentFuzeTime, the same
//      number the flak time fuze uses) when the weapon leads its target; otherwise
//      distance / muzzle velocity (vanilla's own fuze fallback). Lasers: 0.
//      Target and flight time are captured in the PREFIX: for Direct Burst weapons the last
//      shot of a magazine re-tasks the turret inside OnTarget (StartReload -> burst event),
//      which can change its target and overwrite _currentFuzeTime before the postfix runs.
//      Each turret remembers up to 4 targets with shots in flight (flak shells can still be
//      flying at the old target after a Direct Burst turret has moved on).
//      FIRE GATE (same prefix): the tick a loaded marked turret is about to fire, the shot is
//      skipped and the turret re-tasked (or held, staying loaded) if its target is dead (hit
//      report said destroyed, or the PD controller marked it destroyed) or MaxPerTarget sister
//      turrets on this ship already have a shot in flight at it. Catches the cases the tasking
//      patches can't see in time: turrets that pre-aimed at one target while reloading and
//      finish reloading together, and a dead missile's track lingering after the kill.
//      Only shots already fired count here, so turrets ready on the same tick never block each
//      other - the first to fire wins. Player-ordered turrets and player-priority targets skip it.
//      (Discrete weapons only; continuous weapons don't use this.)
//   4. Postfix on WeaponComponent.IsTargetInRange (range fix):
//      vanilla returns TRUE for any weapon without an ammo type (lasers), so the PD
//      controller assigns a 3 km laser to targets 8 km away. For MARKED ammo-less weapons
//      only, the same range rule vanilla uses for ammo weapons is applied:
//      distance <= MaxEffectiveRange * (strict ? 1 : Aim Check Range Multiplier).
//      Vanilla lasers are never affected.
//
// "Reloading" = discrete magazine reload, or continuous-weapon cooldown between bursts
// (except during battleshort, and except a Gradual partial cooldown - mirrors vanilla CheckFire).
//
// A marked turret CLAIMS a target when:
//   - it fired at it and that shot is still in flight (flight time + HoldMargin), or
//   - it is loaded, able to fire, assigned to it by the PD controller, and can actually
//     engage it right now (in arc, in range, track good enough).
// Player-priority targets keep stock behaviour (everything may engage them).
//
// If a game update renames an essential internal member, the patch disables itself and
// logs an error naming it (stock PD is used). Optional members (continuous cooldown,
// battleshort, exact flight time, stats) only disable their own refinement and log a warning.
//
// Debug log (OFF by default, no effect on gameplay): create an empty file named
// PDNoOverkill_log.on in the game's persistent data folder (Application.persistentDataPath; the
// full path is printed to the Unity log when it switches on) and the host/server writes
// PDNoOverkill_shots.csv next to it - one "shot" row per marked-turret shot (range to the track
// and to the lead point, range modulo the per-tick shell step, aim error, track mode/lock/age,
// target speed, flight time) and one "hit" row per ReportHit call (with the last shot's seq and
// the time since it, so shots and hits can be paired). Delete the file to switch it off; it is
// re-checked every 5 s, so it can be toggled while the game runs. Numbers use the invariant
// culture (decimal point). Distances are printed in metres (1 Unity unit = 10 m).
//   5. Postfix on DiscreteWeaponComponent.ReportHit - a hit that destroyed its target marks the
//      turret's last shot target as dead for 1 s (kill memory, used by the fire gate and target
//      selection); also feeds the debug log's "hit" rows.
//
// Built against Harmony 2.2.x (FieldRefAccess<F>(Type, string) and MethodDelegate are used).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mirror;
using UnityEngine;
using UnityEngine.Serialization; // FormerlySerializedAs
using Game.EWar;    // EWarWeaponType
using Game.Sensors;
using Ships;
using Ships.Controls;
using Munitions;
using Utility;      // TargetingMode

namespace AndrakePD
{
    public class PDNoOverkill : MonoBehaviour
    {
        [Tooltip("Max number of PDNoOverkill turrets from the same ship allowed on one target at once.")]
        public int MaxPerTarget = 1;

        [Tooltip("After firing, this turret keeps its claim on the target for the shot's flight time (computed per shot) PLUS this many seconds, so the shot can land before a sister turret follows up. Covers hit registration and small timing differences. Lasers have 0 flight time, so for them this is the whole hold.")]
        [FormerlySerializedAs("HoldAfterShot")] // keeps values set under the old name
        public float HoldMargin = 0.4f;

        private void OnValidate() // editor: keep values sane
        {
            if (MaxPerTarget < 1) MaxPerTarget = 1;
            if (HoldMargin < 0f) HoldMargin = 0f;
        }
    }

    // Kept separate from PDNoOverkillCore so error logging still works even if Core's
    // static initialisation ever failed.
    internal static class PDNoOverkillLog
    {
        private static float _nextErrorLogTime = float.MinValue;

        /// Rate-limited (1/min) so a long-running server keeps logging across matches without spam.
        internal static void Error(Exception e)
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextErrorLogTime) return;
                _nextErrorLogTime = now + 60f;
                Debug.LogError("[PDNoOverkill] Exception in patch (rate-limited to 1/min): " + e);
            }
            catch { /* never let logging break the game */ }
        }
    }

    // =========================================================================
    // Debug log (off unless PDNoOverkill_log.on exists in Application.persistentDataPath)
    // =========================================================================
    internal static class PDNoOverkillDebug
    {
        private const string SwitchFile = "PDNoOverkill_log.on";
        private const string OutFile = "PDNoOverkill_shots.csv";
        private const float RecheckPeriod = 5f;
        private const string Header =
            "event,seq,t,weapon,socket,target,mode,locked,age_s,track_range_m,aim_range_m," +
            "aim_range_mod_step_m,step_m,aim_err_deg,tgt_speed_ms,flight_s,hold_until," +
            "hit_result,damage,destroyed,last_shot_seq,since_shot_s";
        private const int Columns = 22;

        /// Nebulous: 1 Unity unit = 10 m. Only used to print metres.
        internal const float MetresPerUnit = 10f;

        private struct LastShot { public int Seq; public float At; }

        private static System.IO.StreamWriter _writer;
        private static float _nextCheck;
        private static int _seq;
        private static readonly Dictionary<int, LastShot> Last = new Dictionary<int, LastShot>();

        /// True while logging is switched on. Cheap: one float compare except every 5 s.
        internal static bool Enabled
        {
            get
            {
                float now = Time.realtimeSinceStartup;
                if (now >= _nextCheck) { _nextCheck = now + RecheckPeriod; Refresh(); }
                return _writer != null;
            }
        }

        private static void Refresh()
        {
            try
            {
                string dir = Application.persistentDataPath;
                bool want = System.IO.File.Exists(System.IO.Path.Combine(dir, SwitchFile));
                if (want && _writer == null)
                {
                    string path = System.IO.Path.Combine(dir, OutFile);
                    bool fresh = !System.IO.File.Exists(path) || new System.IO.FileInfo(path).Length == 0;
                    _writer = new System.IO.StreamWriter(new System.IO.FileStream(path,
                        System.IO.FileMode.Append, System.IO.FileAccess.Write, System.IO.FileShare.ReadWrite))
                    { AutoFlush = true };
                    if (fresh) _writer.WriteLine(Header);
                    Debug.Log("[PDNoOverkill] Debug log ON: " + path);
                }
                else if (!want && _writer != null)
                {
                    _writer.Dispose();
                    _writer = null;
                    Last.Clear();
                    Debug.Log("[PDNoOverkill] Debug log OFF.");
                }
            }
            catch (Exception e)
            {
                _writer = null;
                PDNoOverkillLog.Error(e);
            }
        }

        private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
        private static string Clean(string s) => (s ?? "").Replace(',', ';').Replace('\n', ' ').Replace('\r', ' ');

        private static string[] NewRow(string ev)
        {
            string[] c = new string[Columns];
            for (int i = 0; i < c.Length; i++) c[i] = "";
            c[0] = ev;
            return c;
        }

        private static void Write(string[] cols)
        {
            try { _writer.WriteLine(string.Join(",", cols)); }
            catch (Exception e) { _writer = null; PDNoOverkillLog.Error(e); }
        }

        /// One row per shot. Ranges are in Unity units (converted to metres here), negative = unknown.
        internal static void Shot(DiscreteWeaponComponent w, ITrack track, float flight, float holdUntil,
                                  float trackRangeU, float aimRangeU, float aimErrDeg)
        {
            if (_writer == null || track == null) return;
            int seq = ++_seq;
            float now = Time.time;
            int id = w.GetInstanceID();
            Last[id] = new LastShot { Seq = seq, At = now };

            // Distance the shell moves per physics tick, in metres (the "step" of the step-skipping theory).
            float v = w.MuzzleVelocity;
            float stepM = v > 0f && v < 1e6f ? v * Time.fixedDeltaTime * MetresPerUnit : -1f;
            float aimM = aimRangeU >= 0f ? aimRangeU * MetresPerUnit : -1f;

            string[] c = NewRow("shot");
            c[1] = I(seq);
            c[2] = F(now);
            c[3] = I(id);
            c[4] = Clean(w.SocketName);
            c[5] = Clean(track.ID.ToString());
            c[6] = Clean(track.Mode.ToString());
            c[7] = track.Locked ? "1" : "0";
            c[8] = F(track.Age);
            c[9] = trackRangeU >= 0f ? F(trackRangeU * MetresPerUnit) : "";
            c[10] = aimM >= 0f ? F(aimM) : "";
            c[11] = aimM >= 0f && stepM > 0f ? F(aimM % stepM) : "";
            c[12] = stepM > 0f ? F(stepM) : "";
            c[13] = aimErrDeg >= 0f ? F(aimErrDeg) : "";
            c[14] = F(track.AbsoluteVelocity.magnitude * MetresPerUnit);
            c[15] = F(flight);
            c[16] = F(holdUntil);
            Write(c);
        }

        /// One row per ReportHit call (result is the HitResult enum name; "None" = no hit).
        internal static void Hit(DiscreteWeaponComponent w, Game.HitResult result, float damage, bool destroyed)
        {
            if (_writer == null) return;
            float now = Time.time;
            int id = w.GetInstanceID();
            string[] c = NewRow("hit");
            c[2] = F(now);
            c[3] = I(id);
            c[4] = Clean(w.SocketName);
            c[17] = Clean(result.ToString());
            c[18] = F(damage);
            c[19] = destroyed ? "1" : "0";
            if (Last.TryGetValue(id, out LastShot ls))
            {
                c[20] = I(ls.Seq);
                c[21] = F(now - ls.At);
            }
            Write(c);
        }
    }

    // =========================================================================
    // Shared state, reflection and helpers
    // =========================================================================
    internal static class PDNoOverkillCore
    {
        // ---- private nested types of PointDefenseController ----
        internal static readonly Type PDTurretT = AccessTools.Inner(typeof(PointDefenseController), "PDTurret");
        internal static readonly Type PDTargetT = AccessTools.Inner(typeof(PointDefenseController), "PDTarget");

        // ---- reference-type members: plain reflection (reading a reference doesn't allocate) ----
        internal static readonly FieldInfo F_Wep = AccessTools.Field(PDTurretT, "Wep");
        internal static readonly FieldInfo F_Assigned = AccessTools.Field(PDTurretT, "Assigned");
        internal static readonly MethodInfo M_FireTrack = AccessTools.Method(PDTurretT, "FireTrack");
        internal static readonly MethodInfo M_CeaseFire = AccessTools.Method(PDTurretT, "CeaseFire");
        internal static readonly FieldInfo F_Track = AccessTools.Field(PDTargetT, "Track");
        internal static readonly FieldInfo F_Turrets = AccessTools.Field(typeof(PointDefenseController), "_turrets");
        internal static readonly FieldInfo F_ProcessTargets = AccessTools.Field(typeof(PointDefenseController), "_processTargets");
        // Computed property (not a field). Only read when MissileSize < 0, so its boxing is rare.
        internal static readonly PropertyInfo P_IsDirectThreat = AccessTools.Property(PDTargetT, "IsDirectThreat");

        // ---- value-type fields: allocation-free FieldRefs (no boxing on the server hot path) ----
        internal static readonly AccessTools.FieldRef<object, bool> R_Priority = Ref<bool>(PDTargetT, "PlayerPriority");
        internal static readonly AccessTools.FieldRef<object, bool> R_Destroyed = Ref<bool>(PDTargetT, "Destroyed");
        internal static readonly AccessTools.FieldRef<object, bool> R_IsCraft = Ref<bool>(PDTargetT, "IsCraft");
        internal static readonly AccessTools.FieldRef<object, int> R_WeaponsAssigned = Ref<int>(PDTargetT, "WeaponsAssigned");
        internal static readonly AccessTools.FieldRef<object, int> R_MissileSize = Ref<int>(PDTargetT, "<MissileSize>k__BackingField");
        internal static readonly AccessTools.FieldRef<PointDefenseController, bool> R_Enabled = Ref<PointDefenseController, bool>("_enabled");
        internal static readonly AccessTools.FieldRef<DiscreteWeaponComponent, bool> R_Reloading = Ref<DiscreteWeaponComponent, bool>("_reloading");
        internal static readonly AccessTools.FieldRef<DiscreteWeaponComponent, int> R_MagazineFired = Ref<DiscreteWeaponComponent, int>("_magazineFired");
        internal static readonly AccessTools.FieldRef<WeaponComponent, float> R_AimCheckRangeMultiplier = Ref<WeaponComponent, float>("_aimCheckRangeMultiplier");

        // ---- optional: stats only ----
        internal static readonly AccessTools.FieldRef<object, bool> R_WasEverEngaged = Ref<bool>(PDTargetT, "WasEverEngaged");

        // ---- optional: exact per-shot flight time (else distance / muzzle velocity) ----
        internal static readonly AccessTools.FieldRef<WeaponComponent, bool> R_LeadTargets = Ref<WeaponComponent, bool>("_leadTargets");
        internal static readonly AccessTools.FieldRef<DiscreteWeaponComponent, float> R_CurrentFuzeTime = Ref<DiscreteWeaponComponent, float>("_currentFuzeTime");

        // ---- optional: continuous weapons, cooldown between bursts counts as "reloading" ----
        internal static readonly AccessTools.FieldRef<ContinuousWeaponComponent, bool> R_WaitingForCooldown = Ref<ContinuousWeaponComponent, bool>("_waitingForCooldown");
        internal static readonly AccessTools.FieldRef<ContinuousWeaponComponent, bool> R_PartialFiring = Ref<ContinuousWeaponComponent, bool>("_partialFiring");
        internal static readonly AccessTools.FieldRef<ContinuousWeaponComponent, ContinuousWeaponComponent.CooldownType> R_CooldownStyle =
            Ref<ContinuousWeaponComponent, ContinuousWeaponComponent.CooldownType>("_cooldownStyle");
        // Protected virtual property: "Battle Short Ignore Cooldown" ticked AND ship battleshort on.
        // Compiled delegate (virtual call) - no per-call reflection, respects overrides.
        internal static readonly Func<ContinuousWeaponComponent, bool> D_BattleShortEnabled = BattleShortGetter();

        // ---- optional: barrel direction, used by the debug log only (aim error) ----
        // Protected abstract property WeaponComponent._aimLook; compiled virtual-call delegate.
        internal static readonly Func<WeaponComponent, Vector3> D_AimLook = AimLookGetter();

        // Must be declared AFTER all reflection fields (static init runs top to bottom).
        internal static readonly bool Ok = CheckEssential();
        internal static readonly bool OkStats = Ok && CheckOptional("engagement stats",
            new object[] { R_WasEverEngaged }, "WasEverEngaged is not set for re-tasked turrets");
        internal static readonly bool OkCooldown = Ok && CheckOptional("continuous-weapon cooldown",
            new object[] { R_WaitingForCooldown, R_PartialFiring, R_CooldownStyle }, "continuous weapons are never treated as reloading");
        internal static readonly bool OkBattleShort = OkCooldown && CheckOptional("battleshort",
            new object[] { D_BattleShortEnabled }, "battleshorted continuous weapons count as reloading during cooldown");
        internal static readonly bool OkFlightTime = Ok && CheckOptional("exact flight time",
            new object[] { R_LeadTargets, R_CurrentFuzeTime }, "shot flight time is estimated as distance / muzzle velocity");

        /// Upper bound for a single shot's flight time, in case vanilla's lead solver returns
        /// something absurd (unreachable target). Longer than any PD shot in the game.
        private const float MaxFlightTime = 10f;

        // ---- per-object state: weak keys, so nothing leaks across matches on long-running servers ----
        /// Targets this turret has shots in flight at, and until when. Small fixed ring so that
        /// shells still flying at an old target aren't forgotten when the turret switches.
        internal sealed class ShotRecord
        {
            private const int Slots = 4;
            private readonly ISensorTrackable[] _targets = new ISensorTrackable[Slots];
            private readonly float[] _holdUntil = new float[Slots];

            /// Target of this turret's most recent shot (used to attribute "destroyed" hit reports;
            /// vanilla ReportHit doesn't say which target was hit).
            public ISensorTrackable LastTarget;

            public void Add(ISensorTrackable target, float holdUntil, float now)
            {
                if (target == null) return; // position fire: nothing to claim
                LastTarget = target;
                int free = -1, oldest = 0;
                for (int i = 0; i < Slots; i++)
                {
                    if (_targets[i] == target)
                    {
                        // Same target again (magazine / burst): keep the LATER landing time.
                        if (holdUntil > _holdUntil[i]) _holdUntil[i] = holdUntil;
                        return;
                    }
                    if (free < 0 && (_targets[i] == null || _holdUntil[i] <= now)) free = i;
                    if (_holdUntil[i] < _holdUntil[oldest]) oldest = i;
                }
                int slot = free >= 0 ? free : oldest;
                _targets[slot] = target;
                _holdUntil[slot] = holdUntil;
            }

            public bool Holds(ISensorTrackable target, float now)
            {
                for (int i = 0; i < Slots; i++)
                    if (_targets[i] == target && now < _holdUntil[i]) return true;
                return false;
            }
        }
        private sealed class MarkerBox { public PDNoOverkill Marker; }
        private sealed class KillBox { public float Until; }
        internal sealed class TurretLink { public PointDefenseController Ctrl; public object Turret; }

        internal static readonly ConditionalWeakTable<object, ShotRecord> LastShot =
            new ConditionalWeakTable<object, ShotRecord>();
        private static readonly ConditionalWeakTable<object, MarkerBox> Markers =
            new ConditionalWeakTable<object, MarkerBox>();
        /// Targets a marked turret's hit report said were destroyed, and until when to ignore them.
        private static readonly ConditionalWeakTable<object, KillBox> Killed =
            new ConditionalWeakTable<object, KillBox>();
        /// Marked weapon -> its PD controller and PDTurret entry (filled by Patch 2).
        private static readonly ConditionalWeakTable<object, TurretLink> Links =
            new ConditionalWeakTable<object, TurretLink>();

        /// How long a target reported destroyed is ignored. The dead missile's track can stay in
        /// the PD list for a moment after the kill; this only needs to outlast that. Kept short and
        /// timed (not permanent) in case the game reuses munition objects from a pool.
        private const float KillMemory = 1.0f;

        private static AccessTools.FieldRef<object, F> Ref<F>(Type type, string name)
        {
            if (type == null) return null;
            try { return AccessTools.FieldRefAccess<F>(type, name); }
            catch { return null; }
        }

        private static AccessTools.FieldRef<T, F> Ref<T, F>(string name) where T : class
        {
            try { return AccessTools.FieldRefAccess<T, F>(name); }
            catch { return null; }
        }

        private static Func<ContinuousWeaponComponent, bool> BattleShortGetter()
        {
            try
            {
                MethodInfo getter = AccessTools.PropertyGetter(typeof(ContinuousWeaponComponent), "_battleShortEnabled");
                return getter == null ? null : AccessTools.MethodDelegate<Func<ContinuousWeaponComponent, bool>>(getter);
            }
            catch { return null; }
        }

        private static Func<WeaponComponent, Vector3> AimLookGetter()
        {
            try
            {
                MethodInfo getter = AccessTools.PropertyGetter(typeof(WeaponComponent), "_aimLook");
                return getter == null ? null : AccessTools.MethodDelegate<Func<WeaponComponent, Vector3>>(getter);
            }
            catch { return null; }
        }

        private static bool CheckEssential()
        {
            object[] items =
            {
                PDTurretT, PDTargetT, F_Wep, F_Assigned, M_FireTrack, M_CeaseFire, F_Track,
                F_Turrets, F_ProcessTargets, P_IsDirectThreat,
                R_Priority, R_Destroyed, R_IsCraft, R_WeaponsAssigned, R_MissileSize,
                R_Enabled, R_Reloading, R_MagazineFired, R_AimCheckRangeMultiplier
            };
            string[] names =
            {
                "PointDefenseController.PDTurret", "PointDefenseController.PDTarget", "PDTurret.Wep", "PDTurret.Assigned",
                "PDTurret.FireTrack", "PDTurret.CeaseFire", "PDTarget.Track",
                "PointDefenseController._turrets", "PointDefenseController._processTargets", "PDTarget.IsDirectThreat",
                "PDTarget.PlayerPriority", "PDTarget.Destroyed", "PDTarget.IsCraft", "PDTarget.WeaponsAssigned", "PDTarget.MissileSize",
                "PointDefenseController._enabled", "DiscreteWeaponComponent._reloading", "DiscreteWeaponComponent._magazineFired",
                "WeaponComponent._aimCheckRangeMultiplier"
            };
            bool ok = true;
            for (int i = 0; i < items.Length; i++)
            {
                if (items[i] != null) continue;
                Debug.LogError($"[PDNoOverkill] Nebulous internals changed: '{names[i]}' not found.");
                ok = false;
            }
            if (!ok) Debug.LogError("[PDNoOverkill] Patch disabled, stock PD behaviour is used.");
            return ok;
        }

        private static bool CheckOptional(string feature, object[] items, string fallback)
        {
            for (int i = 0; i < items.Length; i++)
            {
                if (items[i] != null) continue;
                Debug.LogWarning($"[PDNoOverkill] Internals for {feature} not found; {fallback}.");
                return false;
            }
            return true;
        }

        // ---- weapon helpers ----
        internal static int MaxPer(PDNoOverkill m) => m.MaxPerTarget < 1 ? 1 : m.MaxPerTarget;

        /// Marker of a weapon, or null. Cached per weapon. EW weapons never count as marked.
        internal static PDNoOverkill GetMarker(object wep)
        {
            if (wep == null) return null;
            MarkerBox box = Markers.GetValue(wep, w =>
            {
                Component c = w as Component;
                PDNoOverkill m = c != null ? c.GetComponent<PDNoOverkill>() : null;
                if (m != null && w is IWeapon iw && iw.EWType != EWarWeaponType.None)
                {
                    Debug.LogWarning($"[PDNoOverkill] Marker on EW weapon '{c.name}' ignored (jammers/illuminators are tasked differently).");
                    m = null;
                }
                return new MarkerBox { Marker = m };
            });
            return box.Marker; // callers use Unity null check (marker == null), so destroyed = null
        }

        /// "Can't fire right now because of its own cycle":
        ///  - discrete weapons: reloading the magazine;
        ///  - continuous weapons: cooling down between bursts. Mirrors vanilla
        ///    ContinuousWeaponComponent.CheckFire: a Gradual cooldown after a partial burst
        ///    may still fire, so that case is NOT treated as reloading.
        ///    Battleshort (weapon allows it + ship BSHRT on): vanilla RunTimers ends the cooldown
        ///    the moment the turret is back on target, so it is NOT treated as reloading either.
        ///    (Weapons with Burst Duration 0 / cooldown None never enter cooldown.)
        internal static bool IsReloading(IWeapon wep)
        {
            if (wep is DiscreteWeaponComponent d) return R_Reloading(d);
            if (OkCooldown && wep is ContinuousWeaponComponent c && R_WaitingForCooldown(c))
            {
                if (OkBattleShort && D_BattleShortEnabled(c)) return false; // cooldown skipped once on target
                return !(R_CooldownStyle(c) == ContinuousWeaponComponent.CooldownType.Gradual && R_PartialFiring(c));
            }
            return false;
        }

        internal static bool CanFire(IWeapon wep) => wep.CanFire; // ammo + resources (IWeapon member)

        // Same as stock: !PDTurret.AvailableForPDUse
        internal static bool IsPlayerOrdered(IWeapon wep) =>
            wep.TargetAssignedByPlayer && wep.CurrentTargetingMode != TargetingMode.None;

        internal static ITrack TrackOf(object tgt) => (ITrack)F_Track.GetValue(tgt);

        /// Remove one turret from a target's stock spread count. Never below 0: between stock
        /// re-sorts the counts are approximate anyway (stock rebuilds them from 0 every re-sort).
        internal static void Uncount(object tgt)
        {
            ref int n = ref R_WeaponsAssigned(tgt);
            if (n > 0) n--;
        }

        /// Flight time of the shot just fired at this track, in seconds.
        ///  - no ammo type (laser): 0, the hit is instant;
        ///  - weapon leads its target: the exact value vanilla just computed for this shot in
        ///    GetAimPoint -> CalculateLead (_currentFuzeTime, also used for the flak time fuze).
        ///    Vanilla skips the lead (so the value would be stale) for optical targeting with an
        ///    integrated fire control - that case uses the fallback;
        ///  - otherwise: distance / muzzle velocity (vanilla's own fuze fallback).
        internal static float EstimateFlightTime(DiscreteWeaponComponent w, ITrack track)
        {
            if (track == null || w.SelectedAmmoType == null) return 0f;

            float t;
            bool leadUsed = OkFlightTime && R_LeadTargets(w) &&
                            !(w.CurrentTargetingMode == TargetingMode.Optical && w.HasIntegratedFC());
            if (leadUsed)
            {
                t = R_CurrentFuzeTime(w);
            }
            else
            {
                float v = w.MuzzleVelocity;
                t = v > 0f && v < float.MaxValue
                    ? Vector3.Distance(((IWeapon)w).AimFromPosition, track.KnownPosition) / v
                    : 0f;
            }

            if (float.IsNaN(t) || t < 0f) return 0f;
            return t > MaxFlightTime ? MaxFlightTime : t;
        }

        /// Does this marked turret currently claim the given target?
        internal static bool Claims(object turret, IWeapon w, ISensorTrackable target)
        {
            // 1) Fired at it and the shot is still in flight. (Time.time: gameplay time, server-local.)
            //    Counts even if the turret was disabled since - its shells are already flying.
            if (LastShot.TryGetValue(w, out ShotRecord rec) && rec.Holds(target, Time.time))
                return true;

            // 2) Assigned to it by the PD controller, working, loaded, able to fire, AND able to
            //    engage it right now (in arc, in range, track good enough). A turret pointed at a
            //    target it can't reach or can't train on doesn't block its sisters.
            //    Cheapest checks first: CanFire uses LINQ (allocates), so it goes last.
            if (!w.IsFunctional) return false;
            object assigned = F_Assigned.GetValue(turret);
            if (assigned == null) return false;
            ITrack at = TrackOf(assigned);
            if (at == null || at.Trackable != target) return false;
            if (IsReloading(w) || IsPlayerOrdered(w)) return false;
            if (!IsCandidate(assigned, w, false)) return false;
            return CanFire(w);
        }

        /// How many OTHER marked turrets on this ship claim this target.
        internal static int CountClaims(IList turrets, ISensorTrackable target, IWeapon exclude)
        {
            int count = 0;
            for (int i = 0; i < turrets.Count; i++)
            {
                object t = turrets[i];
                IWeapon w = (IWeapon)F_Wep.GetValue(t);
                if (w == null || w == exclude) continue;
                if (GetMarker(w) == null) continue;
                if (Claims(t, w, target)) count++; // Claims handles disabled turrets itself
            }
            return count;
        }

        internal static bool AnyMarked(IList turrets)
        {
            for (int i = 0; i < turrets.Count; i++)
                if (GetMarker(F_Wep.GetValue(turrets[i])) != null) return true;
            return false;
        }

        /// Highest-priority target this turret can engage that isn't over-claimed.
        /// _processTargets is already sorted by the stock priority rules.
        internal static object FindTarget(PointDefenseController ctrl, IList targets, IList turrets,
                                          IWeapon wep, PDNoOverkill marker)
        {
            bool priorityOnly = ctrl.Mode.Turrets == PDTurretMode.Manual;
            for (int i = 0; i < targets.Count; i++)
            {
                object tgt = targets[i];
                if (!IsCandidate(tgt, wep, priorityOnly)) continue;
                if (R_Priority(tgt)) return tgt; // player priority: always allowed
                if (CountClaims(turrets, TrackOf(tgt).Trackable, wep) < MaxPer(marker)) return tgt;
            }
            return null;
        }

        /// Same filter as stock TaskDirectWeapon.
        internal static bool IsCandidate(object tgt, IWeapon wep, bool priorityOnly)
        {
            ITrack track = TrackOf(tgt);
            if (track == null || !track.IsValid || R_Destroyed(tgt)) return false;
            if (IsKilled(track.Trackable)) return false; // dead missile, track not yet dropped
            if (priorityOnly && !R_Priority(tgt)) return false;
            if (!wep.SupportsVisualTargeting && track.Mode < TrackingMode.Tracked) return false;
            if (!wep.CanTrainOnTarget(track.KnownPosition)) return false;
            if (!wep.IsTargetInRange(track.KnownPosition, track.AbsoluteVelocity, track.Age, R_IsCraft(tgt))) return false;
            return R_MissileSize(tgt) >= 0 || (bool)P_IsDirectThreat.GetValue(tgt);
        }

        internal static void Assign(object turret, object tgt)
        {
            R_WeaponsAssigned(tgt)++;
            if (OkStats) R_WasEverEngaged(tgt) = true;
            M_FireTrack.Invoke(turret, new[] { tgt }); // sets PDTurret.Assigned + weapon FireTrack (vanilla RPC path)
        }

        // ---- kill memory ----
        internal static void MarkKilled(ISensorTrackable target)
        {
            if (target == null) return;
            Killed.GetValue(target, _ => new KillBox()).Until = Time.time + KillMemory;
        }

        internal static bool IsKilled(ISensorTrackable target) =>
            target != null && Killed.TryGetValue(target, out KillBox k) && Time.time < k.Until;

        // ---- weapon -> controller/turret links (for the fire gate) ----
        internal static void RegisterTurrets(PointDefenseController ctrl, IList turrets)
        {
            for (int i = 0; i < turrets.Count; i++)
            {
                object t = turrets[i];
                object w = F_Wep.GetValue(t);
                if (GetMarker(w) == null) continue;
                TurretLink link = Links.GetValue(w, _ => new TurretLink());
                link.Ctrl = ctrl;
                link.Turret = t;
            }
        }

        internal static TurretLink LinkOf(object wep) =>
            wep != null && Links.TryGetValue(wep, out TurretLink l) && l.Ctrl != null ? l : null;

        /// Fire gate, checked the tick a marked turret is about to fire. True = don't fire:
        ///  - the target was reported destroyed (its track can linger for a moment), or the PD
        ///    controller has marked it destroyed; or
        ///  - MaxPerTarget sister turrets on this ship already have a shot IN FLIGHT at it.
        /// Only shots already fired count, never "loaded and assigned" claims, so two turrets
        /// that become ready on the same tick can't block each other: the first one to fire wins.
        internal static bool GateBlocks(TurretLink link, IWeapon wep, PDNoOverkill marker, ISensorTrackable target)
        {
            object assigned = F_Assigned.GetValue(link.Turret);
            if (assigned != null)
            {
                ITrack at = TrackOf(assigned);
                if (at != null && at.Trackable == target)
                {
                    if (R_Priority(assigned)) return false; // player priority: stock rules
                    if (R_Destroyed(assigned)) return true;
                }
            }
            if (IsKilled(target)) return true;

            IList turrets = F_Turrets.GetValue(link.Ctrl) as IList;
            if (turrets == null) return false;
            int max = MaxPer(marker), inFlight = 0;
            float now = Time.time;
            for (int i = 0; i < turrets.Count; i++)
            {
                IWeapon w = (IWeapon)F_Wep.GetValue(turrets[i]);
                if (w == null || w == wep || GetMarker(w) == null) continue;
                if (LastShot.TryGetValue(w, out ShotRecord rec) && rec.Holds(target, now) && ++inFlight >= max)
                    return true;
            }
            return false;
        }

        /// A gated turret: move it to an unclaimed target, or hold fire (stay loaded).
        internal static void Retask(TurretLink link, IWeapon wep, PDNoOverkill marker)
        {
            IList targets = F_ProcessTargets.GetValue(link.Ctrl) as IList;
            IList turrets = F_Turrets.GetValue(link.Ctrl) as IList;
            object assigned = F_Assigned.GetValue(link.Turret);
            if (targets == null || turrets == null)
            {
                M_CeaseFire.Invoke(link.Turret, null);
                return;
            }
            if (assigned != null && targets.Contains(assigned)) Uncount(assigned);
            object alt = FindTarget(link.Ctrl, targets, turrets, wep, marker);
            if (alt != null && alt != assigned)
                Assign(link.Turret, alt);
            else
                M_CeaseFire.Invoke(link.Turret, null);
        }
    }

    // =========================================================================
    // Patches 1 + 2: PD controller tasking (server only)
    // =========================================================================
    [HarmonyPatch]
    internal static class PDNoOverkillControllerPatch
    {
        private const float IdleRetaskPeriod = 0.15f;

        private sealed class CtrlState { public float Timer; public int TurretCount = -1; public bool HasMarked; }
        private static readonly ConditionalWeakTable<PointDefenseController, CtrlState> States =
            new ConditionalWeakTable<PointDefenseController, CtrlState>();

        // Patch 1: fix the stock choice right after it is made.
        [HarmonyPatch(typeof(PointDefenseController), "TaskDirectWeapon")]
        [HarmonyPostfix]
        private static void AfterTaskDirectWeapon(PointDefenseController __instance, object turret)
        {
            try
            {
                if (!NetworkServer.active || !PDNoOverkillCore.Ok) return;
                IWeapon wep = (IWeapon)PDNoOverkillCore.F_Wep.GetValue(turret);
                PDNoOverkill marker = PDNoOverkillCore.GetMarker(wep);
                if (marker == null) return;                        // opt-in: unmarked (and EW) weapons untouched
                if (PDNoOverkillCore.IsPlayerOrdered(wep)) return; // stock returned early: nothing assigned or counted

                object assigned = PDNoOverkillCore.F_Assigned.GetValue(turret); // stock's choice, set synchronously
                if (assigned == null) return;                                   // stock left it idle: nothing counted

                // Can't shoot right now (disabled e.g. by battleshort overheat, reloading, cooling
                // down, no ammo/power): it may keep pre-aiming at the stock choice, but it must not
                // occupy that target in the stock spread count, or loaded turrets later in this pass
                // get diverted away from a target nothing can shoot.
                if (!wep.IsFunctional || PDNoOverkillCore.IsReloading(wep) || !PDNoOverkillCore.CanFire(wep))
                {
                    // Out of ammo: stock returns before FireTrack, so Assigned may not be the target it
                    // just counted - leave the counts alone in that case.
                    bool outOfAmmo = wep.NeedsExternalAmmoFeed && wep.AmmoQuantityRemaining() == 0;
                    if (!outOfAmmo) PDNoOverkillCore.Uncount(assigned);
                    return;
                }

                if (PDNoOverkillCore.R_Priority(assigned)) return;              // player priority: stock rules
                ITrack track = PDNoOverkillCore.TrackOf(assigned);
                if (track == null) return;

                IList targets = PDNoOverkillCore.F_ProcessTargets.GetValue(__instance) as IList;
                IList turrets = PDNoOverkillCore.F_Turrets.GetValue(__instance) as IList;
                if (targets == null || turrets == null) return;

                if (PDNoOverkillCore.CountClaims(turrets, track.Trackable, wep) < PDNoOverkillCore.MaxPer(marker))
                    return; // not overkill, keep it

                // Overkill: undo the stock assignment count, then re-task or hold.
                PDNoOverkillCore.Uncount(assigned);
                object alt = PDNoOverkillCore.FindTarget(__instance, targets, turrets, wep, marker);
                if (alt != null)
                    PDNoOverkillCore.Assign(turret, alt);
                else
                    PDNoOverkillCore.M_CeaseFire.Invoke(turret, null); // hold fire, stay loaded
            }
            catch (Exception e) { PDNoOverkillLog.Error(e); }
        }

        // Patch 2: quickly re-task idle, loaded marked turrets.
        // Runs every frame for every ship on the server, so the early exits are allocation-free.
        [HarmonyPatch(typeof(PointDefenseController), "Update")]
        [HarmonyPostfix]
        private static void AfterUpdate(PointDefenseController __instance, float time)
        {
            try
            {
                if (!NetworkServer.active || !PDNoOverkillCore.Ok) return;
                CtrlState s = States.GetValue(__instance, _ => new CtrlState());
                s.Timer += time;
                if (s.Timer < IdleRetaskPeriod) return;
                s.Timer = 0f;

                if (!PDNoOverkillCore.R_Enabled(__instance)) return;

                IList turrets = PDNoOverkillCore.F_Turrets.GetValue(__instance) as IList;
                if (turrets == null) return;
                if (turrets.Count != s.TurretCount) // turret list changes rarely (AddAdditionalTurrets)
                {
                    s.TurretCount = turrets.Count;
                    s.HasMarked = PDNoOverkillCore.AnyMarked(turrets);
                    if (s.HasMarked) PDNoOverkillCore.RegisterTurrets(__instance, turrets); // for the fire gate
                }
                if (!s.HasMarked) return; // ships without marked turrets: done

                IList targets = PDNoOverkillCore.F_ProcessTargets.GetValue(__instance) as IList;
                if (targets == null || targets.Count == 0) return;

                // Manual mode: only player-priority targets (same as stock).
                PDTurretMode mode = __instance.Mode.Turrets;
                bool priorityOnly = mode == PDTurretMode.Manual;

                for (int i = 0; i < turrets.Count; i++)
                {
                    object turret = turrets[i];
                    IWeapon wep = (IWeapon)PDNoOverkillCore.F_Wep.GetValue(turret);
                    PDNoOverkill marker = PDNoOverkillCore.GetMarker(wep);
                    if (marker == null || !wep.IsFunctional) continue;
                    if (mode == PDTurretMode.Exclusive && !wep.Role.IsDefensiveOnly()) continue;
                    if (PDNoOverkillCore.IsPlayerOrdered(wep)) continue;
                    if ((wep.CurrentTargetingMode & TargetingMode.Position) != 0) continue; // perimeter fire
                    if (PDNoOverkillCore.IsReloading(wep) || !PDNoOverkillCore.CanFire(wep)) continue;

                    object old = PDNoOverkillCore.F_Assigned.GetValue(turret);
                    if (!NeedsTask(old, wep, targets, priorityOnly)) continue;

                    object tgt = PDNoOverkillCore.FindTarget(__instance, targets, turrets, wep, marker);
                    if (tgt == null || tgt == old) continue; // nothing better: keep current state

                    if (old != null && targets.Contains(old))
                        PDNoOverkillCore.Uncount(old); // keep stock counts roughly consistent
                    PDNoOverkillCore.Assign(turret, tgt);
                }
            }
            catch (Exception e) { PDNoOverkillLog.Error(e); }
        }

        /// True if the turret has nothing useful to do: no assigned target, or the assigned one
        /// is dead / invalid / gone, or this turret can no longer engage it (out of arc / range).
        /// (Stock RemovePointDefenseTarget doesn't clear PDTurret.Assigned, so validity is checked.)
        private static bool NeedsTask(object assigned, IWeapon wep, IList targets, bool priorityOnly)
        {
            if (assigned == null) return true;
            if (!targets.Contains(assigned)) return true;
            return !PDNoOverkillCore.IsCandidate(assigned, wep, priorityOnly); // covers destroyed/invalid too
        }
    }

    // =========================================================================
    // Patch 3: remember what a marked turret fired at, and until when the shot flies (server only)
    // =========================================================================
    [HarmonyPatch(typeof(DiscreteWeaponComponent), "OnTarget")]
    internal static class PDNoOverkillShotTrackerPatch
    {
        internal struct ShotState
        {
            public int Mag;          // _magazineFired before OnTarget; -1 = not tracking
            public ITrack Track;     // what this tick's shot (if any) is aimed at
            public float Flight;     // its flight time
            // debug log only (filled when PDNoOverkillDebug.Enabled)
            public bool LogIt;
            public float TrackRange; // barrel -> known track position, Unity units
            public float AimRange;   // barrel -> lead point, Unity units (-1 = unknown)
            public float AimErr;     // angle barrel forward vs lead point, degrees (-1 = unknown)
        }

        // The shot being fired right now: set only while vanilla OnTarget runs, null otherwise.
        // Lasers hit and call ReportHit INSIDE OnTarget, before the postfix has recorded the shot,
        // so the hit patch needs the target from here (shells report later, when these are null).
        internal static DiscreteWeaponComponent FiringWeapon;
        internal static ISensorTrackable FiringTarget;

        /// Debug only. Approximate: the turret's own parallax correction is not included.
        private static void CaptureDebug(DiscreteWeaponComponent w, ITrack track, ref ShotState s)
        {
            IWeapon iw = w;
            Vector3 from = iw.AimFromPosition;
            Vector3? ap = iw.CurrentAimPoint(); // same lead point vanilla just used this tick
            s.LogIt = true;
            s.TrackRange = Vector3.Distance(from, track.KnownPosition);
            s.AimRange = ap.HasValue ? Vector3.Distance(from, ap.Value) : -1f;
            s.AimErr = -1f;
            if (ap.HasValue && PDNoOverkillCore.D_AimLook != null)
                s.AimErr = Vector3.Angle(PDNoOverkillCore.D_AimLook(w), ap.Value - from);
        }

        // OnTarget runs every FixedUpdate while on target (host/server only); keep this cheap.
        // Capture target + flight time HERE: vanilla's GetAimPoint -> CalculateLead has just run
        // for this tick, and nothing has re-tasked the turret yet. (For Direct Burst weapons the
        // magazine's last shot re-tasks it inside OnTarget, and the PD controller's range checks
        // during that re-task overwrite _currentFuzeTime - too late to read in the postfix.)
        // Returns false (skip vanilla OnTarget = no shot this tick) when the fire gate blocks.
        // Vanilla DiscreteWeaponComponent.OnTarget only does "CheckFire, then fire", so skipping it
        // for a tick has no other side effect.
        private static bool Prefix(DiscreteWeaponComponent __instance, out ShotState __state)
        {
            __state = new ShotState { Mag = -1 };
            try
            {
                if (!NetworkServer.active || !PDNoOverkillCore.Ok) return true;
                PDNoOverkill marker = PDNoOverkillCore.GetMarker(__instance);
                if (marker == null) return true;
                ITrack track = __instance.CurrentlyTargetedTrack();

                // Fire gate: only when this tick could actually fire (loaded), at a PD-tasked track.
                if (track != null && track.Trackable != null && !PDNoOverkillCore.R_Reloading(__instance) &&
                    !PDNoOverkillCore.IsPlayerOrdered(__instance))
                {
                    PDNoOverkillCore.TurretLink link = PDNoOverkillCore.LinkOf(__instance);
                    if (link != null && PDNoOverkillCore.GateBlocks(link, __instance, marker, track.Trackable))
                    {
                        PDNoOverkillCore.Retask(link, __instance, marker);
                        return false; // __state.Mag stays -1: postfix does nothing
                    }
                }

                __state.Track = track;
                __state.Flight = PDNoOverkillCore.EstimateFlightTime(__instance, track);
                if (track != null && PDNoOverkillDebug.Enabled) CaptureDebug(__instance, track, ref __state); // after Flight: it re-runs the lead
                __state.Mag = PDNoOverkillCore.R_MagazineFired(__instance); // set last: marks state valid
                FiringTarget = track != null ? track.Trackable : null;
                FiringWeapon = __instance;
            }
            catch (Exception e) { __state.Mag = -1; PDNoOverkillLog.Error(e); }
            return true;
        }

        private static void Postfix(DiscreteWeaponComponent __instance, ShotState __state)
        {
            FiringWeapon = null;
            FiringTarget = null;
            if (__state.Mag < 0 || __state.Track == null) return;
            try
            {
                if (PDNoOverkillCore.R_MagazineFired(__instance) == __state.Mag) return; // no shot this tick
                PDNoOverkill marker = PDNoOverkillCore.GetMarker(__instance);
                if (marker == null) return;

                float now = Time.time;
                PDNoOverkillCore.ShotRecord rec = PDNoOverkillCore.LastShot.GetValue(__instance, _ => new PDNoOverkillCore.ShotRecord());
                float holdUntil = now + __state.Flight + marker.HoldMargin;
                rec.Add(__state.Track.Trackable, holdUntil, now);

                if (__state.LogIt)
                    PDNoOverkillDebug.Shot(__instance, __state.Track, __state.Flight, holdUntil,
                                           __state.TrackRange, __state.AimRange, __state.AimErr);
            }
            catch (Exception e) { PDNoOverkillLog.Error(e); }
        }
    }

    // =========================================================================
    // Patch 4: range check for weapons without an ammo type (lasers)
    // =========================================================================
    // Vanilla WeaponComponent.IsTargetInRange starts with:
    //     if (this.SelectedAmmoType == null) return true;
    // so ammo-less weapons are "in range" of everything. The PD controller uses this as
    // its candidate filter, which is why a 3 km laser gets assigned to an 8 km target.
    // Fixing it here fixes stock PD tasking AND this mod's IsCandidate/Claims in one place.
    // (Its only vanilla caller is PointDefenseController.TaskDirectWeapon.)
    [HarmonyPatch(typeof(WeaponComponent), nameof(WeaponComponent.IsTargetInRange))]
    internal static class PDLaserRangeFixPatch
    {
        private static void Postfix(WeaponComponent __instance, Vector3 position, Vector3 velocity,
                                    float age, bool strict, ref bool __result)
        {
            if (!__result) return;                            // vanilla already says out of range
            try
            {
                if (!PDNoOverkillCore.Ok) return;
                if (__instance.SelectedAmmoType != null) return; // vanilla range rule already applied

                // Opt-in: only weapons carrying the PDNoOverkill marker. Vanilla weapons untouched.
                // (Marker is mod content, present on server and clients alike -> consistent result.)
                if (PDNoOverkillCore.GetMarker(__instance) == null) return;

                float? maxRange = __instance.MaxEffectiveRange; // ammo-less: from the muzzle (IRangedMuzzle.MaxRange)
                if (!maxRange.HasValue) return;                 // unknown range: keep vanilla behaviour

                // Same rule vanilla uses for ammo weapons: exact range for craft (strict),
                // range * Aim Check Range Multiplier for missiles.
                float limit = maxRange.Value * (strict ? 1f : PDNoOverkillCore.R_AimCheckRangeMultiplier(__instance));

                // Laser = no flight time; just extrapolate the track to "now" by its age.
                Vector3 predicted = position + velocity * age;
                Vector3 from = ((IWeapon)__instance).AimFromPosition;

                __result = Vector3.Distance(from, predicted) <= limit;
            }
            catch (Exception e) { PDNoOverkillLog.Error(e); } // __result keeps vanilla value
        }
    }

    // =========================================================================
    // Patch 5: hit reports of marked turrets (server only)
    // =========================================================================
    // - kill memory: a hit that destroyed its target marks the turret's last shot target as dead
    //   for KillMemory seconds, so sister turrets don't fire at its lingering track;
    // - debug log "hit" rows (only when the debug log is on).
    // If the target method is ever renamed, Prepare() skips this patch instead of failing PatchAll
    // (the fire gate then still uses the PD controller's own Destroyed flag).
    [HarmonyPatch(typeof(DiscreteWeaponComponent), "ReportHit")]
    internal static class PDNoOverkillHitPatch
    {
        private static bool Prepare() =>
            AccessTools.Method(typeof(DiscreteWeaponComponent), "ReportHit") != null;

        // Vanilla: DiscreteWeaponComponent.ReportHit(Game.HitResult result, float damage, bool destroyed).
        // Arguments are taken by NAME, not through __args: the HarmonyX 2.5.5 shared on the
        // Workshop has no __args support (it reads any "__" name as an index like __0 and throws
        // "Parameter __args does not contain a valid index", failing the whole PatchAll).
        // Name matching works on both HarmonyX 2.5.5 and Harmony 2.2.2.
        private static void Postfix(DiscreteWeaponComponent __instance, Game.HitResult result, float damage, bool destroyed)
        {
            try
            {
                if (!NetworkServer.active || !PDNoOverkillCore.Ok) return;
                if (PDNoOverkillCore.GetMarker(__instance) == null) return;

                if (destroyed && result != Game.HitResult.None)
                {
                    // Reported during OnTarget (laser): the shot being fired. Later (shell): the last recorded shot.
                    if (ReferenceEquals(PDNoOverkillShotTrackerPatch.FiringWeapon, __instance))
                        PDNoOverkillCore.MarkKilled(PDNoOverkillShotTrackerPatch.FiringTarget);
                    else if (PDNoOverkillCore.LastShot.TryGetValue(__instance, out PDNoOverkillCore.ShotRecord rec))
                        PDNoOverkillCore.MarkKilled(rec.LastTarget);
                }

                if (PDNoOverkillDebug.Enabled) PDNoOverkillDebug.Hit(__instance, result, damage, destroyed);
            }
            catch (Exception e) { PDNoOverkillLog.Error(e); }
        }
    }
}
