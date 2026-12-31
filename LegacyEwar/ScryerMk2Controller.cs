using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game;
using Game.EWar;
using Game.Intel;
using Game.Sensors;
using Game.Units;
using Mirror;
using Munitions;
using Munitions.ModularMissiles;
using Munitions.ModularMissiles.Descriptors.Seekers;
using Munitions.ModularMissiles.Runtime.Seekers;
using Ships;
using Ships.Controls;
using UnityEngine;
using Utility;

namespace LegacyJammers
{
    /// <summary>
    /// "Scryer Mk II": put this on a hull component prefab NEXT TO a normal Scryer (IntelligenceComponent).
    /// It is opt-in: only ships with this component get the behaviour; the base game is untouched.
    ///
    /// Server only. Reacts to identified enemy missiles heading for this ship:
    ///   1. Mod decoys (LegacyJammerModule = jams a type, ScryerDecoy marker = lures a type): reads each missile's
    ///      targeting and validator seekers and fires lures first (covering the validators too), jammers only where
    ///      no lure works. One Decoy Rule per signature type decides when (range, time to go, max active).
    ///      With Take Over Mod Decoys on, point defence no longer fires these launchers itself; it gets them back
    ///      as soon as this Scryer stops working. The game's own decoys stay with point defence.
    ///   2. Switches on idle defensive omnidirectional comms jammers when a command missile is within range.
    ///   3. Track-fires idle offensive cone comms jammers at command missiles, spread over different missiles.
    /// Jammers are only taken while idle, ordered as player orders (so point defence leaves them alone),
    /// and released afterwards only if they are still running our order.
    /// Point defence Decoys = Manual / Turrets = Manual keep everything manual. With Give Back Decoys On Manual, DECOY = MAN
    /// hands the mod decoy launchers back to point defence (Shift+Z); a ghost launcher keeps the DECOY menu available.
    /// Reserve Combos For Validators keeps multi-type lures for missiles that need them.
    ///
    /// Distances are in game units (1 unit = 10 m): 300 = 3 km, 400 = 4 km, 1000 = 10 km.
    /// </summary>
    public class ScryerMk2Controller : MonoBehaviour
    {
        public enum DecoyChoice
        {
            MostAmmo,
            FirstGroup
        }

        /// <summary>When to fire mod decoys that jam a given signature type.</summary>
        [Serializable]
        public class DecoyRule
        {
            [Tooltip("Decoys whose LegacyJammerModule jams this signature type. Comms decoys react to command missiles; " +
                     "other types react to missiles whose seekers use this type (or its passive equivalent).")]
            public SignatureType SigType = SignatureType.Comms;
            public bool Enabled = true;
            [Tooltip("Fire when a matching missile is within this distance (game units, 400 = 4 km)...")]
            public float Range = 400f;
            [Tooltip("...or when its estimated time to impact is at most this many seconds (0 = off).")]
            public float TimeToGo = 20f;
            [Tooltip("How many decoys of this type from this ship may be active at once.")]
            public int MaxActive = 1;
            [Tooltip("A decoy with this many seconds or less left no longer counts as active (lets the next one take over). " +
                     "Needs Expected Jam Duration on the decoy's module.")]
            public float ReplaceAtSecondsLeft = 5f;
            [Tooltip("Minimum seconds between decoys of this type fired by the Scryer.")]
            public float MinSecondsBetween = 5f;
        }

        [Header("Parts")]
        [SerializeField] private bool _autoFireDecoys = true;
        [SerializeField] private bool _autoDefensiveJammer = true;
        [SerializeField] private bool _autoOffensiveJammer = true;

        [Header("Mod decoys")]
        [Tooltip("Remove launchers loaded with mod decoys (LegacyJammerModule or ScryerDecoy marker) from point defence while this Scryer works, " +
                 "so only the rules below fire them. They go back to point defence when the Scryer stops working.")]
        [SerializeField] private bool _takeOverModDecoys = true;
        [Tooltip("While the ship's DECOY setting is MAN (and Respect Point Defense Settings is on), give the mod decoy launchers " +
                 "back to point defence, so the player can fire them by hand (Shift+Z). They are taken again when the setting " +
                 "goes back to LEAST / BEST / AUTO. Turns the ghost decoy below on, so MAN can always be selected.")]
        [SerializeField] private bool _giveBackDecoysOnManual = true;
        [Tooltip("When the Scryer has taken EVERY decoy launcher, give point defence an invisible 'ghost' decoy launcher " +
                 "that can never fire, so the ship's DECOY menu (MAN / LEAST / BEST / AUTO) stays available. " +
                 "Always on while Give Back Decoys On Manual is on (otherwise MAN couldn't be selected again). Off by default.")]
        [SerializeField] private bool _ghostDecoyForMenu = false;
        [Tooltip("DECOY = MAN switches the whole Scryer off: no decoys, no comms jammers. It releases only " +
                 "what it switched on itself; the player's orders are untouched (a player jamming hold through EMCON still runs). " +
                 "Needs Respect Point Defense Settings.")]
        [SerializeField] private bool _decoyManualStopsEverything = true;
        [SerializeField] private DecoyChoice _decoyChoice = DecoyChoice.MostAmmo;
        [Tooltip("Don't fire Comms decoys (Faerie) while the ship has an operational defensive (omnidirectional) comms jammer " +
                 "the Scryer may use. They are fired if the ship has none, all are destroyed or not functional, " +
                 "or the Scryer may not use them (Auto Defensive Jammer off, Turrets = Manual, or EMCON).")]
        [SerializeField] private bool _noCommsDecoysWithOmniJammer = true;
        [Tooltip("Missiles with several targeting seekers (e.g. ACT/WAKE): also counter the seekers after the first one that can be lured " +
                 "(chaff AND flare). Off (default) = stop at the first lure: the missile follows the first seeker that finds a target, " +
                 "so a lured first seeker is enough. Jammed seekers (e.g. CMD in CMD/WAKE) are always followed by the next one.")]
        [SerializeField] private bool _counterEveryTargetingSeeker = false;
        [Tooltip("Keep multi-type lures (e.g. the ACT/WAKE combo) for missiles whose VALIDATOR needs the extra type. " +
                 "Against a plain ACT or WAKE seeker the combo is not fired while the ship still has a vanilla decoy with ammo " +
                 "that mimics that type and the DECOY setting is not MAN (point defence will use that one). " +
                 "When those run out, or DECOY = MAN, the combo is used. Off by default.")]
        [SerializeField] private bool _reserveCombosForValidators = false;
        [Tooltip("Dumber Scryer: ignores seeker order and validators. Each Decoy Rule fires at any missile that has its seeker type " +
                 "anywhere (targeting or validator), using any decoy that lures or jams that type (Decoy Choice decides). " +
                 "No lures-first logic, no combos. Off = smart plan.")]
        [SerializeField] private bool _simpleMode = false;
        [Tooltip("Missiles with a command (CMD) seeker and a SEMI-ACTIVE radar seeker (SAH), e.g. CMD/SAH: jam the SAH with a " +
                 "radar jamming decoy (Witch) instead of luring it with chaff (SAH chaff only works if it happens to be lit from " +
                 "the missile's side). If no radar jamming decoy is available, chaff is used as before. On by default.")]
        [SerializeField] private bool _jamSahWithCmd = true;
        // The game does not load lists of a mod's own classes (the DLL is loaded at runtime), so in game
        // these script defaults are used, not the values typed on the prefab. Change them here.
        [SerializeField] private DecoyRule[] _decoyRules =
        {
            new DecoyRule { SigType = SignatureType.Comms },
            new DecoyRule { SigType = SignatureType.Radar },
            new DecoyRule { SigType = SignatureType.Optical },
            new DecoyRule { SigType = SignatureType.Infrared }
        };

        [Header("Comms jammers")]
        [Tooltip("On: each jammer engages command missiles inside its OWN range (asked from the jammer, so every faction's " +
                 "jammer works without setup). Off: the fixed ranges below are used for all jammers.")]
        [SerializeField] private bool _useJammerRange = true;
        [Tooltip("Use Jammer Range only: engage at this fraction of the jammer's range (1 = full range, 0.9 = a bit inside it).")]
        [SerializeField] private float _jammerRangeFactor = 1f;
        [Tooltip("Use Jammer Range off: defensive omnidirectional jammer engages within this distance (400 = 4 km).")]
        [SerializeField] private float _defensiveJammerRange = 400f;
        [Tooltip("Use Jammer Range off: offensive cone jammer engages within this distance (1000 = 10 km).")]
        [SerializeField] private float _offensiveJammerRange = 1000f;
        [Tooltip("Use Jammer Range off: offensive jammer also engages when a threat is at most this many seconds from impact (0 = off).")]
        [SerializeField] private float _offensiveJammerTimeToGo = 15f;
        [Tooltip("Half-angle of your cone comms jammer in degrees: its Cone Fov value (half the beam width shown in its stats). " +
                 "Used to spread several cone jammers over different missiles instead of all on one.")]
        [SerializeField] private float _coneJammerHalfAngle = 15f;
        [Tooltip("A jammer is released once no command missile is within its range (and time to go) x this margin...")]
        [SerializeField] private float _releaseRangeMargin = 1.1f;
        [Tooltip("...for this many seconds.")]
        [SerializeField] private float _releaseDelay = 3f;
        [Tooltip("Defensive (omnidirectional) comms jammers. On: while the ship is in EMCON (radar or comms emissions off), " +
                 "don't switch them on and switch off the ones the Scryer turned on; Faeries are fired instead. " +
                 "Off (default): the Scryer switches them back on even in EMCON (the game's EMCON turns them off).")]
        [SerializeField] private bool _respectEmcon = false;
        [Tooltip("Offensive (cone) comms jammers. On: while the ship is in EMCON, don't switch them on and switch off the ones " +
                 "the Scryer turned on. Off (default): the Scryer switches them back on even in EMCON.")]
        [SerializeField] private bool _respectEmconOffensive = false;
        [Tooltip("If the PLAYER had a defensive (omnidirectional) comms jammer on and EMCON switches it off, the Scryer " +
                 "switches it back on and keeps it on for Emcon Hold Seconds, whatever the threats. After that the normal " +
                 "Scryer logic decides (keep it on while a command missile is close, else release). Off by default.")]
        [SerializeField] private bool _holdPlayerJammingThroughEmcon = false;
        [Tooltip("Hold Player Jamming Through Emcon: how long the jammer is kept on after EMCON switched it off (seconds).")]
        [SerializeField] private float _emconHoldSeconds = 20f;

        [Header("General")]
        [Tooltip("If the missile's current target is unknown, it counts as a threat when heading within this angle of the ship.")]
        [SerializeField] private float _directThreatAngle = 10f;
        [Tooltip("A missile that was aimed at this ship keeps counting as a threat for this many seconds after it last looked aimed " +
                 "(command missiles weave and turn away for a moment; this stops jammers switching off and on). 0 = off.")]
        [SerializeField] private float _threatMemory = 10f;
        [Tooltip("Follow the ship's point defence settings: no auto decoys if Decoys = Manual, no auto jammers if Turrets = Manual.")]
        [SerializeField] private bool _respectPointDefenseSettings = true;
        [SerializeField] private float _updateInterval = 0.5f;
        [Tooltip("When the Scryer stops working (unpowered, uncrewed, destroyed), wait this many seconds before standing down " +
                 "(switching off its jammers and giving the mod decoys back to point defence). A short power dip, e.g. caused by " +
                 "a jammer's power draw, then changes nothing. 0 = stand down at once.")]
        [SerializeField] private float _standDownDelay = 4f;
        [Tooltip("Write to Player.log when the Scryer switches a comms jammer on or off, or lets go of one. For testing; leave off in normal play.")]
        [SerializeField] private bool _logJammerOrders = false;
        [Tooltip("Write to Player.log what the Scryer decides about each incoming missile (seekers seen, plan, why it fired or not). " +
                 "One line per missile, repeated only when the decision changes. For testing; leave off in normal play.")]
        [SerializeField] private bool _logDecoyDecisions = false;

        // An order given to a jammer up to this long after ours still counts as ours
        // (the game may record the order a moment later than we gave it).
        private const float OrderGrace = 0.25f;

        private static readonly int CommsMask = 1 << (int)(SignatureType.Comms & SignatureType.NoSignature);

        private struct Threat
        {
            public ITrack Track;
            public float Range;
            public float TimeToImpact;
            public bool IsComms;      // command / comms-dependent guidance
            public int SeekerMask;    // seeker types from intel (MissileIntelReport.DecoySeekerMask)
            public ModularMissile Missile; // null for non-modular missiles
        }

        private class OwnedJammer
        {
            public IWeapon Weapon;
            public float OrderTime;   // Time.time when the Scryer gave its order
            public ITrack Track;
            public bool KeepTarget;
            public float LastNeeded;  // last time a command missile was within this jammer's range (x margin)
            public float HoldUntil;   // kept on until this time regardless of threats (player jamming held through EMCON)
        }

        // Cone jammer assignments made this update: which jammer covers which missile.
        private struct ConeCover
        {
            public IWeapon Weapon;
            public ITrack Track;
        }

        private ShipController _ship;
        private IIntelComponent _intel;
        private ISensorTrackable _shipTrackable;
        private float _accumulator;
        private float[] _lastRuleFireTime;

        private readonly List<Threat> _threats = new List<Threat>();
        private readonly Dictionary<IWeapon, OwnedJammer> _defensive = new Dictionary<IWeapon, OwnedJammer>();
        private readonly Dictionary<IWeapon, OwnedJammer> _offensive = new Dictionary<IWeapon, OwnedJammer>();
        private readonly Dictionary<IMunition, DecoyKind> _decoyKindCache = new Dictionary<IMunition, DecoyKind>();

        // What the Scryer knows about a decoy prefab: types it jams (LegacyJammerModule) and types it is
        // marked for (ScryerDecoy, with how long each marked type counts as active).
        private class DecoyKind
        {
            public int JamMask;
            public int MarkerMask;
            public ScryerDecoy[] Markers;
        }
        private readonly List<IWeapon> _scratch = new List<IWeapon>();
        private readonly List<Threat> _coneThreats = new List<Threat>();
        private readonly List<IWeapon> _releaseScratch = new List<IWeapon>();
        private readonly HashSet<IWeapon> _playerJammingOmni = new HashSet<IWeapon>();   // omni jammers the player had on
        // Keyed by track ID, not the track object: track objects are pooled and reused for new contacts.
        private readonly Dictionary<TrackIdentifier, float> _lastAimedTime = new Dictionary<TrackIdentifier, float>();
        private readonly List<TrackIdentifier> _trackScratch = new List<TrackIdentifier>();
        private readonly List<ConeCover> _coneCovers = new List<ConeCover>();

        // Comms jammers on this ship, collected once (the ship's weapon list doesn't change during a battle).
        private List<IWeapon> _omniJammers;
        private List<IWeapon> _coneJammers;

        // Only one Scryer Mk II per ship acts at a time; a second one takes over if the first stops working.
        private static readonly Dictionary<ShipController, ScryerMk2Controller> _activeByShip = new Dictionary<ShipController, ScryerMk2Controller>();
        private float _lastActiveTime = -1000f;
        private float _notWorkingSince = -1f;   // Time.time when the Scryer stopped working, -1 while working
        private bool _stoodDown;

        // Mod decoy launchers removed from point defence, and the launcher layout that was applied.
        private bool _decoysTakenOver;
        private int _takeoverLayout;
        private int _takeoverPdCount;   // point defence's TotalPDWCount right after the takeover
        private GhostDecoyGroup _ghost;
        private static bool _ghostWarned;

        private void Update()
        {
            if (!NetworkServer.active)
                return;

            _accumulator += Time.deltaTime;
            if (_accumulator < _updateInterval)
                return;
            _accumulator = 0f;

            if (_ship == null && !FindShip())
                return;

            // Scryer destroyed, unpowered or uncrewed: after Stand Down Delay, stand down and give the mod decoys
            // back to point defence. Until then it just pauses: jammers stay on, launchers stay with the Scryer.
            if (!IsWorking)
            {
                if (_notWorkingSince < 0f)
                {
                    _notWorkingSince = Time.time;
                    _stoodDown = false;
                    LogState("stopped working: pausing (stand down in " + _standDownDelay.ToString("F0") + " s)");
                }
                if (Time.time - _notWorkingSince < _standDownDelay)
                    return;

                if (!_stoodDown)
                {
                    _stoodDown = true;
                    LogState("still not working: standing down");
                }
                ReleaseAll(_defensive);
                ReleaseAll(_offensive);
                // If another Scryer Mk II on this ship has taken charge meanwhile, it owns the launchers now: don't undo its takeover.
                if (AnotherScryerActive())
                    _decoysTakenOver = false;
                else
                    SetDecoyTakeover(false);
                return;
            }

            if (_notWorkingSince >= 0f)
            {
                LogState(_stoodDown ? "working again: resuming" : "working again after a short dip: carrying on");
                _notWorkingSince = -1f;
                _stoodDown = false;
            }

            // Another Scryer Mk II on this ship is in charge (it holds the decoy launchers too).
            if (!ClaimShip())
            {
                ReleaseAll(_defensive);
                ReleaseAll(_offensive);
                _decoysTakenOver = false;
                return;
            }

            if (_omniJammers == null)
                BuildJammerLists();

            bool manualGiveBack = _giveBackDecoysOnManual && _respectPointDefenseSettings &&
                                  _ship.PDMode.Decoy == DecoyMode.Manual;
            SetDecoyTakeover(_takeOverModDecoys && !manualGiveBack);

            CollectThreats();

            if (_autoFireDecoys)
                UpdateDecoys();

            UpdateDefensiveJammers();
            UpdateOffensiveJammers();
        }

        private bool AnotherScryerActive()
        {
            return _activeByShip.TryGetValue(_ship, out ScryerMk2Controller current) &&
                   current != null && current != this && current.isActiveAndEnabled &&
                   Time.time - current._lastActiveTime <= current._updateInterval * 2f;
        }

        private void LogState(string what)
        {
            if (!_logJammerOrders && !_logDecoyDecisions)
                return;
            Debug.Log("[Scryer Mk II] " + (_ship != null ? _ship.name : "?") + ": " + what + " (t " + Time.time.ToString("F1") + ")");
        }

        private bool FindShip()
        {
            _ship = GetComponentInParent<ShipController>();
            if (_ship == null)
                return false;

            _intel = GetComponent<IIntelComponent>();
            _shipTrackable = _ship.GetComponent<SensorTrackableObject>();
            return true;
        }

        private bool IsWorking => _ship.Context != null && (_intel == null || _intel.IsDoingWork);

        // The first working controller on a ship acts; others wait. If the active one stops updating
        // (disabled, destroyed, or not working), the next one takes over within two update intervals.
        private bool ClaimShip()
        {
            if (_activeByShip.TryGetValue(_ship, out ScryerMk2Controller current) &&
                current != null && current != this &&
                current.isActiveAndEnabled &&
                Time.time - current._lastActiveTime <= current._updateInterval * 2f)
            {
                return false;
            }

            _activeByShip[_ship] = this;
            _lastActiveTime = Time.time;
            return true;
        }

        private void BuildJammerLists()
        {
            if (_ship.AllWeapons == null)
                return; // ship not fully initialised yet; try again next update

            _omniJammers = new List<IWeapon>();
            _coneJammers = new List<IWeapon>();
            foreach (IWeapon wep in _ship.AllWeapons)
            {
                if (wep is OmnidirectionalEWarComponent omni && omni.CanJamAny(CommsMask))
                    _omniJammers.Add(wep);
                else if (wep is TurretedEWarComponent cone && cone.CanJamAny(CommsMask) && wep.EWType == EWarWeaponType.Jammer)
                    _coneJammers.Add(wep);
            }
        }

        private void OnDisable()
        {
            if (!NetworkServer.active)
                return;
            // The ship may already be tearing down (end of battle): don't let cleanup spam the log.
            try
            {
                ReleaseAll(_defensive);
                ReleaseAll(_offensive);
                SetDecoyTakeover(false);
            }
            catch (Exception) { }
        }

        private void OnDestroy()
        {
            if (NetworkServer.active)
            {
                try { SetDecoyTakeover(false); }
                catch (Exception) { }
            }
            if (_ship != null && _activeByShip.TryGetValue(_ship, out ScryerMk2Controller current) && current == this)
                _activeByShip.Remove(_ship);
        }

        // ------------------------------------------------------------------
        // Mod decoy launchers: taken from / given back to point defence
        // ------------------------------------------------------------------

        // take = true: point defence gets every launcher except mod decoys. take = false: point defence gets everything back.
        // Re-applied when the ship's missile/decoy launchers change, because the ship then rebuilds point defence's lists.
        private void SetDecoyTakeover(bool take)
        {
            if (_ship == null)
                return;

            PointDefenseController pd = _ship.PDStatus as PointDefenseController;
            if (pd == null)
            {
                _decoysTakenOver = false;
                return;
            }

            if (take)
            {
                // Re-apply if the launchers changed, or if point defence rebuilt its lists by itself
                // (its weapon count changes, e.g. the mod decoy launchers were given back to it).
                int layout = LauncherLayout();
                if (_decoysTakenOver && layout == _takeoverLayout && pd.TotalPDWCount == _takeoverPdCount)
                    return;

                _ship.Ship.GetAllPointDefenses(out List<IWeapon> _, out List<IWeaponGroup> missiles, out List<IWeaponGroup> decoys);
                IMunition takenAmmo = null;
                for (int i = decoys.Count - 1; i >= 0; i--)
                {
                    if (decoys[i] != null && DecoyMask(decoys[i].SelectedAmmoType) != 0)
                    {
                        if (decoys[i].SelectedAmmoType is IMissile)
                            takenAmmo = decoys[i].SelectedAmmoType;
                        decoys.RemoveAt(i);
                    }
                }

                // Ghost decoy: only when point defence would be left with no decoys at all (so it is always alone).
                bool useGhost = (_ghostDecoyForMenu || _giveBackDecoysOnManual) && decoys.Count == 0 && takenAmmo != null;
                if (useGhost)
                {
                    if (_ghost == null || _ghost.Ammo != takenAmmo)
                        _ghost = new GhostDecoyGroup(_ship.Ship, takenAmmo);
                    decoys.Add(_ghost);
                }

                pd.UpdateMissileAndDecoyPools(missiles, decoys);

                // The ghost isn't a missile pool, so point defence gives it empty decoy capabilities (Mimics = null),
                // which would crash its decoy matching. Give the ghost's own entry an empty Mimics list right away.
                if (useGhost && !FixGhostEntry(pd))
                {
                    decoys.Remove(_ghost);
                    pd.UpdateMissileAndDecoyPools(missiles, decoys);
                }

                // Point defence keeps its waiting decoy launches across the rebuild (player Shift+Z launches never expire),
                // so drop any that would still fire a launcher the Scryer now owns.
                PurgeScryerLaunches(pd);

                _decoysTakenOver = true;
                _takeoverLayout = layout;
                _takeoverPdCount = pd.TotalPDWCount;
            }
            else if (_decoysTakenOver)
            {
                _ship.Ship.GetAllPointDefenses(out List<IWeapon> _, out List<IWeaponGroup> missiles, out List<IWeaponGroup> decoys);
                pd.UpdateMissileAndDecoyPools(missiles, decoys);
                _decoysTakenOver = false;
            }
        }

        private static System.Reflection.FieldInfo _pdDecoyGroupsField;

        // Sets Mimics = empty on point defence's entry for our ghost (only that entry). Returns false if it can't.
        private bool FixGhostEntry(PointDefenseController pd)
        {
            try
            {
                if (_pdDecoyGroupsField == null)
                    _pdDecoyGroupsField = typeof(PointDefenseController).GetField("_decoyGroups",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (_pdDecoyGroupsField == null || !(_pdDecoyGroupsField.GetValue(pd) is System.Collections.IList list))
                    return GhostFailed("point defence's decoy list not found");

                foreach (object entry in list)
                {
                    if (entry == null)
                        continue;
                    Type type = entry.GetType();
                    System.Reflection.FieldInfo groupField = type.GetField("Group");
                    System.Reflection.FieldInfo capesField = type.GetField("Capes");
                    if (groupField == null || capesField == null)
                        return GhostFailed("decoy entry fields not found");
                    if (!ReferenceEquals(groupField.GetValue(entry), _ghost))
                        continue;

                    DecoyCapabilities capes = (DecoyCapabilities)capesField.GetValue(entry);
                    capes.IsDecoy = true;
                    capes.RequireTarget = true;
                    capes.Mimics = new SignatureType[0];
                    capesField.SetValue(entry, capes);
                    return true;
                }
                return GhostFailed("ghost entry not found in point defence's list");
            }
            catch (Exception e)
            {
                return GhostFailed(e.Message);
            }
        }

        private static System.Reflection.FieldInfo _pdDecoyLaunchesField;
        private static bool _purgeWarned;

        // Removes point defence's waiting decoy launches that point at a Scryer-owned (mod decoy) launcher.
        private void PurgeScryerLaunches(PointDefenseController pd)
        {
            try
            {
                if (_pdDecoyLaunchesField == null)
                    _pdDecoyLaunchesField = typeof(PointDefenseController).GetField("_decoyLaunches",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (_pdDecoyLaunchesField == null || !(_pdDecoyLaunchesField.GetValue(pd) is System.Collections.IList list))
                {
                    PurgeFailed("point defence's launch list not found");
                    return;
                }

                int removed = 0;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    object launch = list[i];
                    if (launch == null)
                        continue;
                    System.Reflection.FieldInfo decoyField = launch.GetType().GetField("Decoy");
                    object entry = decoyField?.GetValue(launch);
                    if (entry == null)
                        continue;
                    IWeaponGroup group = entry.GetType().GetField("Group")?.GetValue(entry) as IWeaponGroup;
                    if (group == null || group is GhostDecoyGroup)
                        continue;
                    if (DecoyMask(group.SelectedAmmoType) != 0)
                    {
                        list.RemoveAt(i);
                        removed++;
                    }
                }

                if (removed > 0 && _logDecoyDecisions)
                    Debug.Log("[Scryer Mk II] " + _ship.name + ": dropped " + removed + " waiting point defence launch(es) on Scryer decoy launchers.");
            }
            catch (Exception e)
            {
                PurgeFailed(e.Message);
            }
        }

        private static void PurgeFailed(string why)
        {
            if (!_purgeWarned)
            {
                _purgeWarned = true;
                Debug.LogWarning("[Scryer Mk II] Could not clear point defence's waiting decoy launches: " + why + ".");
            }
        }

        private static bool GhostFailed(string why)
        {
            if (!_ghostWarned)
            {
                _ghostWarned = true;
                Debug.LogWarning("[Scryer Mk II] Ghost decoy menu disabled: " + why + ". The DECOY menu will show as disabled.");
            }
            return false;
        }

        // Cheap fingerprint of the ship's missile and decoy launchers and what they are loaded with.
        private int LauncherLayout()
        {
            unchecked
            {
                int hash = 17;
                foreach (IWeaponGroup group in _ship.WeaponGroups)
                {
                    if (group == null || (group.WepType != WeaponType.Missile && group.WepType != WeaponType.Decoy))
                        continue;
                    hash = hash * 31 + RuntimeHelpers.GetHashCode(group);
                    hash = hash * 31 + (group.SelectedAmmoType != null ? RuntimeHelpers.GetHashCode(group.SelectedAmmoType) : 0);
                }
                return hash;
            }
        }

        // ------------------------------------------------------------------
        // Threats
        // ------------------------------------------------------------------

        private void CollectThreats()
        {
            _threats.Clear();
            Vector3 shipPos = _ship.Position;

            // Farthest distance any part of the Scryer reacts to (including the release margin).
            float maxRange = Mathf.Max(_defensiveJammerRange, _offensiveJammerRange) * _releaseRangeMargin;
            float maxTimeToGo = _offensiveJammerTimeToGo * _releaseRangeMargin;
            foreach (DecoyRule rule in _decoyRules)
            {
                if (rule == null || !rule.Enabled)
                    continue;
                maxRange = Mathf.Max(maxRange, rule.Range);
                maxTimeToGo = Mathf.Max(maxTimeToGo, rule.TimeToGo);
            }

            // Index loop over the list: no enumerator allocation.
            IReadOnlyList<ITrack> tracks = _ship.Context.GetTrackList(false);
            for (int i = 0; i < tracks.Count; i++)
            {
                ITrack track = tracks[i];
                if (track == null || !track.IsValid || !track.IsPointDefenseTarget)
                    continue;

                IFF iff = track.GetIFF((IPlayer)_ship.OwnedBy);
                if (iff != IFF.Enemy && iff != IFF.None)
                    continue;

                // Only missiles the Scryer has identified.
                if (!(track.IntelReport is MissileIntelReport intel))
                    continue;

                // Cheap geometry first, so distant missiles never reach the component lookup below.
                Vector3 toShip = shipPos - track.KnownPosition;
                float range = toShip.magnitude;
                float closingSpeed = range > 0.01f ? Vector3.Dot(track.AbsoluteVelocity, toShip / range) : 0f;
                float timeToImpact = closingSpeed > 0.01f ? range / closingSpeed : float.MaxValue;

                // Out of every range, and not close enough in time to trigger any time-to-go either
                // (with Use Jammer Range: and not inside any comms jammer's own range).
                if (range > maxRange && timeToImpact > maxTimeToGo && !InAnyJammerRange(track))
                    continue;

                // Modular missiles: command / comms-dependent guidance and their actual target, if known.
                ModularMissile missile = GetModularMissile(track.Trackable);
                if (missile != null && missile.IsDead)
                    continue;

                bool aimedAtUs = missile != null && missile.CurrentTarget != null
                    ? ReferenceEquals(missile.CurrentTarget, _shipTrackable)
                    : Vector3.Angle(track.AbsoluteVelocity, toShip) <= _directThreatAngle;
                if (aimedAtUs)
                    _lastAimedTime[track.ID] = Time.time;
                else if (!_lastAimedTime.TryGetValue(track.ID, out float lastAimed) || Time.time - lastAimed > _threatMemory)
                {
                    if (_logDecoyDecisions)
                        LogDecision(track.ID, "-", missile != null && missile.CurrentTarget != null
                            ? "ignored: its target is another object"
                            : "ignored: not heading at us (" + Vector3.Angle(track.AbsoluteVelocity, toShip).ToString("F0") + " deg off)");
                    continue;
                }

                _threats.Add(new Threat
                {
                    Track = track,
                    Range = range,
                    TimeToImpact = timeToImpact,
                    IsComms = missile != null && missile.RequiresCommunicator,
                    SeekerMask = intel.DecoySeekerMask,
                    Missile = missile
                });
            }

            _threats.Sort((a, b) => a.TimeToImpact.CompareTo(b.TimeToImpact));
            ForgetOldAimedTracks();
        }

        // Drop remembered missiles that haven't looked aimed at us for longer than the memory.
        // (A destroyed or lost missile's track is no longer in the track list, so it stops counting at once;
        // its entry just waits here until it expires.)
        private void ForgetOldAimedTracks()
        {
            if (_lastAimedTime.Count == 0)
                return;
            _trackScratch.Clear();
            foreach (KeyValuePair<TrackIdentifier, float> pair in _lastAimedTime)
                if (Time.time - pair.Value > _threatMemory)
                    _trackScratch.Add(pair.Key);
            foreach (TrackIdentifier id in _trackScratch)
                _lastAimedTime.Remove(id);
        }

        private static ModularMissile GetModularMissile(ISensorTrackable trackable)
        {
            Component component = trackable as Component;
            return component != null ? component.GetComponentInParent<ModularMissile>() : null;
        }

        // Within range, or within time to go (if set), both scaled by the margin.
        private static bool Engages(Threat t, float range, float timeToGo, float margin)
        {
            return t.Range <= range * margin || (timeToGo > 0f && t.TimeToImpact <= timeToGo * margin);
        }

        // ------------------------------------------------------------------
        // Jammer range
        // ------------------------------------------------------------------

        // Is the missile inside this jammer's own range x factor (distance from the jammer)?
        // Not IWeapon.IsTargetInRange: the game's version returns true for any weapon without ammo,
        // which every jammer is, so it would say "in range" at any distance.
        // fallbackRange is used if the jammer's range can't be read.
        private static bool InJammerRange(IWeapon wep, ITrack track, float factor, float fallbackRange)
        {
            float range = JammerRange(wep) ?? fallbackRange;
            return Vector3.Distance(wep.AimFromPosition, track.KnownPosition) <= range * factor;
        }

        private static System.Reflection.FieldInfo _omniRangeField;
        private static bool _omniRangeWarned;

        // The jammer's range in game units: the same value the game gives its jamming effect (SetParams).
        // Cone jammer: TurretedEWarComponent.MaxEffectiveRange returns its _maxRange.
        // Omni jammer: no public range, so its protected _maxRange is read once by reflection.
        // null if it can't be read (then the fixed Defensive / Offensive Jammer Range is used).
        private static float? JammerRange(IWeapon wep)
        {
            if (wep is OmnidirectionalEWarComponent omni)
            {
                try
                {
                    if (_omniRangeField == null)
                        _omniRangeField = typeof(OmnidirectionalEWarComponent).GetField("_maxRange",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (_omniRangeField != null && _omniRangeField.GetValue(omni) is float range)
                        return range;
                }
                catch (Exception) { }

                if (!_omniRangeWarned)
                {
                    _omniRangeWarned = true;
                    Debug.LogWarning("[Scryer Mk II] Could not read the omnidirectional jammer's range; using Defensive Jammer Range instead.");
                }
                return null;
            }
            return wep.MaxEffectiveRange;
        }

        // Used by CollectThreats so missiles inside a long-range jammer aren't cut off by the fixed ranges.
        private bool InAnyJammerRange(ITrack track)
        {
            if (!_useJammerRange)
                return false;
            float factor = _jammerRangeFactor * _releaseRangeMargin;
            if (_omniJammers != null)
                foreach (IWeapon wep in _omniJammers)
                    if (wep != null && wep.IsFunctional && InJammerRange(wep, track, factor, _defensiveJammerRange))
                        return true;
            if (_coneJammers != null)
                foreach (IWeapon wep in _coneJammers)
                    if (wep != null && wep.IsFunctional && InJammerRange(wep, track, factor, _offensiveJammerRange))
                        return true;
            return false;
        }

        // Defensive jammer: is this command missile its business?
        private bool DefensiveEngages(IWeapon wep, Threat t, float margin)
        {
            return _useJammerRange
                ? InJammerRange(wep, t.Track, _jammerRangeFactor * margin, _defensiveJammerRange)
                : t.Range <= _defensiveJammerRange * margin;
        }

        // Offensive (cone) jammer: can it take this command missile?
        private bool OffensiveEngages(IWeapon wep, Threat t, float margin)
        {
            if (!wep.CanTrainOnTarget(t.Track.KnownPosition))
                return false;
            return _useJammerRange
                ? InJammerRange(wep, t.Track, _jammerRangeFactor * margin, _offensiveJammerRange)
                : Engages(t, _offensiveJammerRange, _offensiveJammerTimeToGo, margin);
        }

        // ------------------------------------------------------------------
        // 1. Mod decoys
        //
        // Per missile, a plan of what to fire, from its real seekers:
        //   Targeting seekers in order (the missile follows the first one that finds a target),
        //   validator seekers (must also accept whatever a targeting seeker locks onto).
        //   - Lure first: a lure decoy (ScryerDecoy marker) that covers the targeting type AND every
        //     validator type. The plainest one that does the job (chaff before combo).
        //   - A targeting seeker that can't be lured is jammed (LegacyJammerModule), and the next one is checked.
        //   - If nothing was lured (every targeting seeker jammed), every validator must be jammed too.
        //   - If a seeker can be neither lured nor jammed before any lure is planned: nothing is fired.
        // Command (comms) seekers can't be lured, only jammed: by a Comms jamming decoy (Faerie), or by the
        // ship's own omnidirectional comms jammer if No Comms Decoys With Omni Jammer is on.
        // Each step is then fired by the Decoy Rule of its signature type (range, time to go, max active, gap).
        // ------------------------------------------------------------------

        private struct PlanStep
        {
            public SignatureType Type;   // seeker type this step counters
            public bool Jam;             // true: jamming decoy, false: lure
            public int Need;             // signature bits the decoy must cover
            public bool CoveredByShip;   // comms jammed by the ship's own jammer: nothing to fire
            public bool LeftToVanilla;   // Reserve Combos: point defence's vanilla decoy covers it, nothing to fire
        }

        private readonly List<PlanStep> _plan = new List<PlanStep>();
        private readonly List<SignatureType> _targetingTypes = new List<SignatureType>();
        private readonly List<SignatureType> _validatorTypes = new List<SignatureType>();
        private readonly List<bool> _targetingSemiActive = new List<bool>();   // parallel to _targetingTypes: SAH seeker
        private bool _missileHasComms;                                          // CMD seeker anywhere, or command guidance
        private readonly List<RuntimeMissileSeeker> _seekerBuffer = new List<RuntimeMissileSeeker>();
        private static readonly SignatureType[] AllSigTypes = (SignatureType[])Enum.GetValues(typeof(SignatureType));

        private void UpdateDecoys()
        {
            // Manual stays manual.
            if (_respectPointDefenseSettings && _ship.PDMode.Decoy == DecoyMode.Manual)
            {
                LogDecision(default(TrackIdentifier), "-", "point defence Decoys = Manual: no automatic decoys");
                return;
            }

            if (_lastRuleFireTime == null || _lastRuleFireTime.Length != _decoyRules.Length)
            {
                _lastRuleFireTime = new float[_decoyRules.Length];
                for (int i = 0; i < _lastRuleFireTime.Length; i++)
                    _lastRuleFireTime[i] = -1000f;
            }

            if (_simpleMode)
            {
                UpdateDecoysSimple();
                return;
            }

            // Most urgent missile first (_threats is sorted by time to impact).
            foreach (Threat threat in _threats)
            {
                ReadSeekers(threat);
                if (!BuildPlan())
                {
                    if (_logDecoyDecisions)
                        LogDecision(threat.Track.ID, SeekerText(), "no plan: " + _planFail);
                    continue;
                }

                string outcome = null;
                foreach (PlanStep step in _plan)
                {
                    string result = FireStep(threat, step);
                    if (_logDecoyDecisions)
                        outcome = (outcome == null ? "" : outcome + "; ") + (step.Jam ? "jam " : "lure ") + step.Type + ": " + result;
                }
                if (_logDecoyDecisions)
                    LogDecision(threat.Track.ID, SeekerText(), outcome);
            }
        }

        // Simple Mode: one rule at a time, against the most urgent missile that has its type anywhere in its seekers.
        private void UpdateDecoysSimple()
        {
            for (int r = 0; r < _decoyRules.Length; r++)
            {
                DecoyRule rule = _decoyRules[r];
                if (rule == null || !rule.Enabled)
                    continue;
                if (rule.SigType == SignatureType.Comms && _noCommsDecoysWithOmniJammer && OmniJammerCanCover())
                    continue;
                if (Time.time < _lastRuleFireTime[r] + rule.MinSecondsBetween)
                    continue;

                ITrack target = SimpleMatch(rule);
                if (target == null)
                    continue;
                if (DecoyRegistry.CountActive(_ship, rule.SigType, rule.ReplaceAtSecondsLeft) >= rule.MaxActive)
                    continue;

                IWeaponGroup group = PickAnyDecoyGroup(rule.SigType);
                if (group == null)
                    continue;

                IMunition ammo = group.SelectedAmmoType;
                if (!group.FireTrack(target, -1, playerOrder: false))
                    continue;   // the game refused the launch: don't count it
                _lastRuleFireTime[r] = Time.time;
                RegisterLureShot(GetDecoyKind(ammo), ammo);
            }
        }

        // Most urgent missile with this rule's type (or its passive equivalent) in any of its seekers.
        private ITrack SimpleMatch(DecoyRule rule)
        {
            int ruleMask = Bit(rule.SigType);
            SignatureType passive = rule.SigType.ToPassiveEquivalent();
            if (passive != SignatureType.NoSignature)
                ruleMask |= Bit(passive);

            foreach (Threat t in _threats)
            {
                bool matches = rule.SigType == SignatureType.Comms ? t.IsComms : (t.SeekerMask & ruleMask) != 0;
                if (!matches)
                    continue;
                if (t.Range <= rule.Range || (rule.TimeToGo > 0f && t.TimeToImpact <= rule.TimeToGo))
                    return t.Track;
            }
            return null;
        }

        // Simple Mode: any ready decoy that lures or jams this type (or its passive equivalent), by Decoy Choice only.
        private IWeaponGroup PickAnyDecoyGroup(SignatureType sigType)
        {
            int wanted = Bit(sigType);
            SignatureType passive = sigType.ToPassiveEquivalent();
            if (passive != SignatureType.NoSignature)
                wanted |= Bit(passive);

            IWeaponGroup best = null;
            int bestAmmo = 0;
            foreach (IWeaponGroup group in _ship.WeaponGroups)
            {
                if (group == null || group.WepType != WeaponType.Decoy || (DecoyMask(group.SelectedAmmoType) & wanted) == 0)
                    continue;

                int ammo = group.AmmoQuantityRemaining();
                if (ammo <= 0 || !group.CheckCanFire(false))
                    continue;

                if (_decoyChoice == DecoyChoice.FirstGroup)
                    return group;
                if (best == null || ammo > bestAmmo)
                {
                    best = group;
                    bestAmmo = ammo;
                }
            }
            return best;
        }

        // Fills _targetingTypes (in the order the missile uses them) and _validatorTypes.
        private void ReadSeekers(Threat threat)
        {
            _targetingTypes.Clear();
            _validatorTypes.Clear();
            _targetingSemiActive.Clear();
            _missileHasComms = threat.IsComms;

            if (threat.Missile != null)
            {
                // Runtime seekers are components on the missile, added in socket order.
                threat.Missile.GetComponents(_seekerBuffer);
                foreach (RuntimeMissileSeeker seeker in _seekerBuffer)
                {
                    if (seeker == null)
                        continue;
                    bool command = seeker.Descriptor != null && seeker.Descriptor.RequiresCommunicator;
                    SignatureType type = command ? SignatureType.Comms : seeker.DecoySigType;
                    if (command)
                        _missileHasComms = true;
                    if (seeker.Mode == SeekerMode.Targeting)
                    {
                        _targetingTypes.Add(type);
                        // Semi-active radar: an active seeker that needs illumination.
                        _targetingSemiActive.Add(seeker.Descriptor is ActiveSeekerDescriptor active && active.RequireIllumination);
                    }
                    else
                        _validatorTypes.Add(type);
                }
            }

            if (_targetingTypes.Count > 0)
                return;

            // Non-modular missile (or no seeker info): one targeting entry per seeker type from intel.
            if (threat.IsComms)
                _targetingTypes.Add(SignatureType.Comms);
            foreach (SignatureType type in AllSigTypes)
                if (type != SignatureType.NoSignature && type != SignatureType.Comms && (threat.SeekerMask & Bit(type)) != 0)
                    _targetingTypes.Add(type);
            while (_targetingSemiActive.Count < _targetingTypes.Count)
                _targetingSemiActive.Add(false);
        }

        // Builds _plan for the seekers read above. Returns false if the missile can't be softkilled with what we have.
        private string _planFail;

        private bool BuildPlan()
        {
            _plan.Clear();
            _planFail = null;

            int validatorMask = 0;
            foreach (SignatureType v in _validatorTypes)
                validatorMask |= Bit(v);

            bool anyLure = false;
            for (int i = 0; i < _targetingTypes.Count; i++)
            {
                SignatureType t = _targetingTypes[i];
                int lureNeed = Bit(t) | validatorMask;

                // Jam SAH With Cmd: a SAH seeker on a command missile is jammed rather than lured, if we can jam it.
                if (_jamSahWithCmd && _missileHasComms && _targetingSemiActive[i] && CanJam(t, out bool sahByShip))
                {
                    _plan.Add(new PlanStep { Type = t, Jam = true, Need = Bit(t), CoveredByShip = sahByShip });
                    continue;
                }

                if (CanLure(t, lureNeed))
                {
                    // Reserve Combos: a plain seeker that only a multi-type lure of ours could answer, while a vanilla
                    // decoy of point defence covers it: leave it to point defence and keep the combo.
                    bool leftToVanilla = _reserveCombosForValidators && validatorMask == 0 &&
                                         OnlyComboLures(lureNeed) && VanillaDecoyCovers(t);
                    _plan.Add(new PlanStep { Type = t, Jam = false, Need = lureNeed, LeftToVanilla = leftToVanilla });
                    anyLure = true;
                    if (!_counterEveryTargetingSeeker)
                        break;
                    continue;
                }

                if (CanJam(t, out bool byShip))
                {
                    _plan.Add(new PlanStep { Type = t, Jam = true, Need = Bit(t), CoveredByShip = byShip });
                    continue;
                }

                // This seeker can't be beaten. If an earlier seeker is already lured, that lure still works.
                if (!anyLure)
                {
                    _plan.Clear();
                    _planFail = "targeting " + t + " can be neither lured (lure for " + MaskText(lureNeed) +
                                ") nor jammed (" + WhyNot(t) + ")";
                }
                return anyLure;
            }

            // Nothing lured: every targeting seeker is jammed, so the validators must be jammed too.
            if (!anyLure)
            {
                foreach (SignatureType v in _validatorTypes)
                {
                    if (!CanJam(v, out bool byShip))
                    {
                        _plan.Clear();
                        _planFail = "validator " + v + " can't be jammed (" + WhyNot(v) + ")";
                        return false;
                    }
                    _plan.Add(new PlanStep { Type = v, Jam = true, Need = Bit(v), CoveredByShip = byShip });
                }
            }

            if (_plan.Count == 0)
                _planFail = "missile has no seekers the Scryer can read";
            return _plan.Count > 0;
        }

        // The plainest lure we could fire for this need carries extra types (a combo): no single-type lure is available.
        private bool OnlyComboLures(int need)
        {
            IWeaponGroup group = PickDecoyGroup(need, jam: false, ready: false);
            if (group == null)
                return false;
            DecoyKind kind = GetDecoyKind(group.SelectedAmmoType);
            return kind != null && (kind.MarkerMask & ~need) != 0;
        }

        // Point defence still has a vanilla decoy (not managed by the Scryer) with ammo that mimics this type,
        // and the DECOY setting lets it fire automatically.
        private bool VanillaDecoyCovers(SignatureType type)
        {
            if (_ship.PDMode.Decoy == DecoyMode.Manual)
                return false;

            foreach (IWeaponGroup group in _ship.WeaponGroups)
            {
                if (group == null || group.WepType != WeaponType.Decoy || DecoyMask(group.SelectedAmmoType) != 0)
                    continue;
                if (group.FunctioningMemberCount <= 0)
                    continue;   // launcher destroyed or disabled
                if (group.AmmoQuantityRemaining() <= 0 || !(group.SelectedAmmoType is IMissile missile))
                    continue;
                if (!missile.DecoyInfo.HasValue)
                    continue;
                SignatureType[] mimics = missile.DecoyInfo.Value.Mimics;
                if (mimics == null)
                    continue;
                foreach (SignatureType mimic in mimics)
                    if (mimic == type)
                        return true;
            }
            return false;
        }

        private bool CanLure(SignatureType type, int need)
        {
            return RuleIndexFor(type) >= 0 && PickDecoyGroup(need, jam: false, ready: false) != null;
        }

        private bool CanJam(SignatureType type, out bool byShip)
        {
            byShip = false;
            if (type == SignatureType.Comms && _noCommsDecoysWithOmniJammer && OmniJammerCanCover())
            {
                byShip = true;
                return true;
            }
            return RuleIndexFor(type) >= 0 && PickDecoyGroup(Bit(type), jam: true, ready: false) != null;
        }

        // Fires one step of the plan if its rule allows it now. Returns what happened (for Log Decoy Decisions).
        private string FireStep(Threat threat, PlanStep step)
        {
            if (step.CoveredByShip)
                return "covered by the ship's comms jammer";
            if (step.LeftToVanilla)
                return "left to point defence's vanilla decoys (combo reserved)";

            int r = RuleIndexFor(step.Type);
            if (r < 0)
                return "no enabled Decoy Rule";
            DecoyRule rule = _decoyRules[r];

            if (!(threat.Range <= rule.Range || (rule.TimeToGo > 0f && threat.TimeToImpact <= rule.TimeToGo)))
                return "waiting (range " + threat.Range.ToString("F0") + " > " + rule.Range.ToString("F0") +
                       ", time to go " + (threat.TimeToImpact > 9999f ? "-" : threat.TimeToImpact.ToString("F0")) + " s)";
            if (Time.time < _lastRuleFireTime[r] + rule.MinSecondsBetween)
                return "waiting (Min Seconds Between)";
            // Max Active per seeker type and role: an active chaff (Radar lure) doesn't block a Witch (Radar jam).
            DecoyRegistry.Role role = step.Jam ? DecoyRegistry.Role.Jam : DecoyRegistry.Role.Lure;
            if (DecoyRegistry.CountActive(_ship, step.Type, rule.ReplaceAtSecondsLeft, role) >= rule.MaxActive)
                return "already active (Max Active)";

            IWeaponGroup group = PickDecoyGroup(step.Need, step.Jam, ready: true);
            if (group == null)
                return "launcher not ready (reloading)";

            IMunition ammo = group.SelectedAmmoType;
            DecoyKind kind = GetDecoyKind(ammo);

            if (!group.FireTrack(threat.Track, -1, playerOrder: false))
                return "launch refused by the game";   // don't count it
            _lastRuleFireTime[r] = Time.time;
            RegisterLureShot(kind, ammo);
            return "FIRED " + (ammo is Component c && c != null ? c.name : "decoy");
        }

        // ------------------------------------------------------------------
        // Log Decoy Decisions
        // ------------------------------------------------------------------

        private readonly Dictionary<TrackIdentifier, string> _lastDecision = new Dictionary<TrackIdentifier, string>();

        // One line per missile, only when its decision changes (so the log isn't flooded every update).
        private void LogDecision(TrackIdentifier id, string seekers, string decision)
        {
            if (!_logDecoyDecisions)
                return;
            string line = seekers + " -> " + decision;
            // Compare without numbers, so a changing range or angle doesn't count as a new decision.
            string key = System.Text.RegularExpressions.Regex.Replace(line, "[0-9.,]+", "#");
            if (_lastDecision.TryGetValue(id, out string last) && last == key)
                return;
            if (_lastDecision.Count > 200)
                _lastDecision.Clear();
            _lastDecision[id] = key;
            string shipName = _ship != null ? _ship.name : "?";
            Debug.Log("[Scryer Mk II] " + shipName + " / missile " + id + ": " + line + " (t " + Time.time.ToString("F1") + ")");
        }

        private string SeekerText()
        {
            string t = "";
            for (int i = 0; i < _targetingTypes.Count; i++)
                t += (i > 0 ? "/" : "") + (_targetingSemiActive.Count > i && _targetingSemiActive[i] ? "SA-" : "") + _targetingTypes[i];
            string v = "";
            foreach (SignatureType type in _validatorTypes)
                v += "[" + type + "]";
            return "seekers " + (t.Length > 0 ? t : "?") + v;
        }

        private static string MaskText(int mask)
        {
            string text = "";
            foreach (SignatureType type in AllSigTypes)
                if (type != SignatureType.NoSignature && (mask & Bit(type)) != 0)
                    text += (text.Length > 0 ? "+" : "") + type;
            return text;
        }

        // Why a type can't be jammed / lured: missing rule, or no decoy loaded for it.
        private string WhyNot(SignatureType type)
        {
            if (RuleIndexFor(type) < 0)
                return "no enabled Decoy Rule for " + type;
            return "no decoy with ammo for " + type;
        }

        // Lures (ScryerDecoy markers) count once per marked type, as a lure of that type
        // (e.g. combo = Radar lure + Infrared lure, Witch = PassiveRadar lure). Jammer modules register their jamming themselves.
        // EWarAirburstDecoy / EWarGuidedDecoy register their markers themselves at launch (manual and point defence
        // launches count too), so only marked decoys of other classes are registered here, to avoid counting twice.
        private void RegisterLureShot(DecoyKind kind, IMunition ammo)
        {
            if (kind == null || kind.Markers == null || ammo is IEWarLaunchState)
                return;

            int registered = 0;
            foreach (ScryerDecoy marker in kind.Markers)
            {
                if (marker == null)
                    continue;
                int bit = Bit(marker.SigType);
                if ((registered & bit) != 0)
                    continue;
                registered |= bit;
                DecoyRegistry.RegisterTimed(_ship, marker.SigType, MarkerDuration(kind, marker.SigType));
            }
        }

        // The enabled Decoy Rule for a seeker type: same type, or the rule whose passive equivalent it is
        // (a PassiveRadar seeker uses the Radar rule). -1 if none.
        private int RuleIndexFor(SignatureType type)
        {
            for (int i = 0; i < _decoyRules.Length; i++)
            {
                DecoyRule rule = _decoyRules[i];
                if (rule != null && rule.Enabled && rule.SigType == type)
                    return i;
            }
            for (int i = 0; i < _decoyRules.Length; i++)
            {
                DecoyRule rule = _decoyRules[i];
                if (rule != null && rule.Enabled && rule.SigType != type && rule.SigType.ToPassiveEquivalent() == type)
                    return i;
            }
            return -1;
        }

        // DECOY = MAN with Decoy Manual Stops Everything: the Scryer does nothing on its own.
        private bool ScryerManual => _decoyManualStopsEverything && _respectPointDefenseSettings &&
                                     _ship.PDMode.Decoy == DecoyMode.Manual;

        // The ship is keeping (radar or comms) emissions off.
        private bool InEmcon => !_ship.SensorsEnabled || !_ship.CommsEnabled;

        // The ship's omni comms jammer will actually be used against command missiles: the Scryer may switch it on
        // (auto defensive jammer on, Turrets not Manual, not in EMCON) and at least one still works.
        // Otherwise Faeries are fired instead.
        private bool OmniJammerCanCover()
        {
            return _autoDefensiveJammer && !ScryerManual &&
                   !(_respectPointDefenseSettings && _ship.PDMode.Turrets == PDTurretMode.Manual) &&
                   !(_respectEmcon && InEmcon) &&
                   HasOperationalOmniJammer();
        }

        // Any defensive (omnidirectional) comms jammer on this ship that still works.
        private bool HasOperationalOmniJammer()
        {
            if (_omniJammers == null)
                return false;
            foreach (IWeapon wep in _omniJammers)
                if (wep != null && wep.IsFunctional && !wep.IsDestroyed)
                    return true;
            return false;
        }

        private static int Bit(SignatureType sigType) => 1 << (int)(sigType & SignatureType.NoSignature);

        private static int CountBits(int mask)
        {
            int count = 0;
            while (mask != 0)
            {
                mask &= mask - 1;
                count++;
            }
            return count;
        }

        // A decoy launcher whose decoy covers every bit in need: lures (markers) or jammers (modules).
        // The plainest decoy wins (fewest extra types: chaff before combo), then Decoy Choice.
        // ready = false: only needs ammo (for planning, so a reloading chaff isn't replaced by a jammer).
        private IWeaponGroup PickDecoyGroup(int need, bool jam, bool ready)
        {
            IWeaponGroup best = null;
            int bestExtra = int.MaxValue;
            int bestAmmo = 0;

            foreach (IWeaponGroup group in _ship.WeaponGroups)
            {
                if (group == null || group.WepType != WeaponType.Decoy)
                    continue;

                DecoyKind kind = GetDecoyKind(group.SelectedAmmoType);
                if (kind == null)
                    continue;
                int mask = jam ? kind.JamMask : kind.MarkerMask;
                if ((mask & need) != need)
                    continue;

                int ammo = group.AmmoQuantityRemaining();
                if (ammo <= 0 || (ready && !group.CheckCanFire(false)))
                    continue;

                int extra = CountBits(mask & ~need);
                bool better = best == null || extra < bestExtra ||
                              (extra == bestExtra && _decoyChoice == DecoyChoice.MostAmmo && ammo > bestAmmo);
                if (better)
                {
                    best = group;
                    bestExtra = extra;
                    bestAmmo = ammo;
                }
            }
            return best;
        }

        // Signature types the Scryer manages this decoy for: jammer modules + ScryerDecoy markers. 0 = not a mod decoy.
        private int DecoyMask(IMunition ammo)
        {
            DecoyKind kind = GetDecoyKind(ammo);
            return kind != null ? kind.JamMask | kind.MarkerMask : 0;
        }

        // Read once per decoy prefab, then cached.
        private DecoyKind GetDecoyKind(IMunition ammo)
        {
            if (ammo == null)
                return null;
            if (_decoyKindCache.TryGetValue(ammo, out DecoyKind cached))
                return cached;

            var kind = new DecoyKind();
            Component component = ammo as Component;
            if (component != null)
            {
                foreach (LegacyJammerModule module in component.GetComponentsInChildren<LegacyJammerModule>(true))
                    kind.JamMask |= Bit(module.SigType);

                kind.Markers = component.GetComponentsInChildren<ScryerDecoy>(true);
                foreach (ScryerDecoy marker in kind.Markers)
                    kind.MarkerMask |= Bit(marker.SigType);
            }

            _decoyKindCache[ammo] = kind;
            return kind;
        }

        private static float MarkerDuration(DecoyKind kind, SignatureType sigType)
        {
            float duration = 0f;
            if (kind.Markers != null)
                foreach (ScryerDecoy marker in kind.Markers)
                    if (marker != null && marker.SigType == sigType)
                        duration = Mathf.Max(duration, marker.ExpectedDuration);
            return duration;
        }

        // ------------------------------------------------------------------
        // 2. Defensive omnidirectional comms jammers (each one by its own range)
        // ------------------------------------------------------------------

        private void UpdateDefensiveJammers()
        {
            ForgetTakenOver(_defensive);
            if (_omniJammers != null)
                WatchPlayerJamming();

            bool allowed = _autoDefensiveJammer &&
                           !(_respectPointDefenseSettings && _ship.PDMode.Turrets == PDTurretMode.Manual) &&
                           !(_respectEmcon && InEmcon) &&
                           !ScryerManual;
            if (!allowed)
            {
                ReleaseAllExceptHeld(_defensive);
                return;
            }

            if (_omniJammers == null)
                return;

            foreach (IWeapon wep in _omniJammers)
            {
                if (wep == null)
                    continue;

                if (_defensive.TryGetValue(wep, out OwnedJammer owned))
                {
                    // Ours: keep it on while a command missile is within range x margin, then release after the delay
                    // (not before a player-jamming hold ends).
                    if (AnyCommsThreatFor(wep, _releaseRangeMargin, offensive: false))
                        owned.LastNeeded = Time.time;
                    else if (Time.time > owned.LastNeeded + _releaseDelay && Time.time > owned.HoldUntil)
                        ReleaseOne(_defensive, wep);
                    continue;
                }

                // The omnidirectional jammer needs no aiming and switches on at once.
                if (IsFree(wep) && AnyCommsThreatFor(wep, 1f, offensive: false))
                {
                    wep.FirePosition(_ship.Position, -1, true);
                    _defensive[wep] = new OwnedJammer { Weapon = wep, OrderTime = Time.time, LastNeeded = Time.time };
                    Log("defensive jammer ON", wep);
                }
            }
        }

        // Hold Player Jamming Through Emcon: remember omni jammers the player switched on; if one goes idle while the
        // ship is in EMCON (EMCON switched it off), switch it back on and hold it.
        private void WatchPlayerJamming()
        {
            foreach (IWeapon wep in _omniJammers)
            {
                if (wep == null || _defensive.ContainsKey(wep))
                    continue;

                bool playerOn = wep.CurrentTargetingMode != TargetingMode.None && wep.TargetAssignedByPlayer;
                if (playerOn)
                {
                    if (_playerJammingOmni.Add(wep))
                        Log("player jammer seen ON (emcon " + InEmcon + ")", wep);
                    continue;
                }

                if (!_playerJammingOmni.Remove(wep))
                    continue;

                Log("player jammer went OFF: functional " + wep.IsFunctional + ", destroyed " + wep.IsDestroyed +
                    ", byPlayer " + wep.TargetAssignedByPlayer + ", radar on " + _ship.SensorsEnabled +
                    ", comms on " + _ship.CommsEnabled + ", hold option " + _holdPlayerJammingThroughEmcon, wep);

                // It was the player's and is now off. Only EMCON counts; a player's own cease fire is respected.
                if (_holdPlayerJammingThroughEmcon && InEmcon && IsFree(wep))
                {
                    wep.FirePosition(_ship.Position, -1, true);
                    _defensive[wep] = new OwnedJammer
                    {
                        Weapon = wep,
                        OrderTime = Time.time,
                        LastNeeded = Time.time,
                        HoldUntil = Time.time + _emconHoldSeconds
                    };
                    Log("defensive jammer back ON after EMCON (held " + _emconHoldSeconds.ToString("F0") + " s)", wep);
                }
            }
        }

        // Like ReleaseAll, but jammers inside a player-jamming hold stay on until the hold ends.
        private void ReleaseAllExceptHeld(Dictionary<IWeapon, OwnedJammer> owned)
        {
            _releaseScratch.Clear();
            foreach (KeyValuePair<IWeapon, OwnedJammer> pair in owned)
                if (Time.time > pair.Value.HoldUntil)
                    _releaseScratch.Add(pair.Key);
            foreach (IWeapon wep in _releaseScratch)
                ReleaseOne(owned, wep);
        }

        private bool AnyCommsThreatFor(IWeapon wep, float margin, bool offensive)
        {
            foreach (Threat t in _threats)
            {
                if (!t.IsComms)
                    continue;
                if (offensive ? OffensiveEngages(wep, t, margin) : DefensiveEngages(wep, t, margin))
                    return true;
            }
            return false;
        }

        // ------------------------------------------------------------------
        // 3. Offensive cone comms jammers (each one by its own range)
        // ------------------------------------------------------------------

        private void UpdateOffensiveJammers()
        {
            bool allowed = _autoOffensiveJammer &&
                           !(_respectPointDefenseSettings && _ship.PDMode.Turrets == PDTurretMode.Manual) &&
                           !(_respectEmconOffensive && InEmcon) &&
                           !ScryerManual;
            if (!allowed)
            {
                ReleaseAll(_offensive);
                return;
            }

            ForgetTakenOver(_offensive);
            if (_coneJammers == null)
                return;

            // Command missiles, most urgent first (_threats is sorted by time to impact).
            _coneThreats.Clear();
            foreach (Threat t in _threats)
                if (t.IsComms)
                    _coneThreats.Add(t);

            _coneCovers.Clear();
            _releaseScratch.Clear();

            // 1. Jammers we control keep their missile while it is still within their range x margin (no reshuffling).
            foreach (OwnedJammer owned in _offensive.Values)
            {
                owned.KeepTarget = false;
                if (owned.Track == null)
                    continue;
                foreach (Threat t in _coneThreats)
                {
                    if (t.Track == owned.Track && OffensiveEngages(owned.Weapon, t, _releaseRangeMargin))
                    {
                        owned.KeepTarget = true;
                        break;
                    }
                }
                if (owned.KeepTarget)
                {
                    owned.LastNeeded = Time.time;
                    _coneCovers.Add(new ConeCover { Weapon = owned.Weapon, Track = owned.Track });
                }
            }

            // 2. Jammers we control whose missile is gone or out of reach get a new one, or are released after the delay.
            foreach (OwnedJammer owned in _offensive.Values)
            {
                if (owned.KeepTarget)
                    continue;

                ITrack target = PickConeTarget(owned.Weapon);
                if (target == null)
                {
                    if (Time.time > owned.LastNeeded + _releaseDelay)
                        _releaseScratch.Add(owned.Weapon);
                    continue;
                }

                owned.Weapon.FireTrack(target, -1, true);
                owned.Track = target;
                owned.OrderTime = Time.time;
                owned.LastNeeded = Time.time;
                Log("offensive jammer retargeted", owned.Weapon);
                _coneCovers.Add(new ConeCover { Weapon = owned.Weapon, Track = target });
            }
            foreach (IWeapon wep in _releaseScratch)
                ReleaseOne(_offensive, wep);

            // 3. Idle jammers take the most urgent missile in their range that no other cone covers yet.
            foreach (IWeapon wep in _coneJammers)
            {
                if (wep == null || !IsFree(wep) || _offensive.ContainsKey(wep))
                    continue;

                ITrack target = PickConeTarget(wep);
                if (target == null)
                    continue;

                wep.FireTrack(target, -1, true);
                _offensive[wep] = new OwnedJammer { Weapon = wep, OrderTime = Time.time, Track = target, LastNeeded = Time.time };
                Log("offensive jammer ON", wep);
                _coneCovers.Add(new ConeCover { Weapon = wep, Track = target });
            }
        }

        // Most urgent missile this jammer can reach that no other cone already covers.
        // If every reachable missile is covered, double up on the most urgent reachable one.
        private ITrack PickConeTarget(IWeapon wep)
        {
            ITrack firstReachable = null;
            foreach (Threat t in _coneThreats)
            {
                if (!OffensiveEngages(wep, t, 1f))
                    continue;
                if (firstReachable == null)
                    firstReachable = t.Track;
                if (!IsCoveredByAnotherCone(t.Track))
                    return t.Track;
            }
            return firstReachable;
        }

        private bool IsCoveredByAnotherCone(ITrack track)
        {
            foreach (ConeCover cover in _coneCovers)
            {
                if (cover.Track == track)
                    return true;

                Vector3 from = cover.Weapon.AimFromPosition;
                Vector3 toCovered = cover.Track.KnownPosition - from;
                Vector3 toTrack = track.KnownPosition - from;
                if (Vector3.Angle(toCovered, toTrack) <= _coneJammerHalfAngle)
                    return true;
            }
            return false;
        }

        // ------------------------------------------------------------------
        // Jammer ownership
        // ------------------------------------------------------------------

        // Never take a jammer that has any order (player's or point defence's).
        private static bool IsFree(IWeapon wep)
        {
            return wep.IsFunctional && !wep.IsDestroyed && wep.CurrentTargetingMode == TargetingMode.None;
        }

        // A jammer is still ours only while it runs the order we gave it:
        // no newer order from the player or point defence, and not stopped by itself.
        private static bool StillOurs(OwnedJammer owned)
        {
            return WhyNotOurs(owned) == null;
        }

        private static string WhyNotOurs(OwnedJammer owned)
        {
            IWeapon wep = owned.Weapon;
            if (wep == null || wep.IsDestroyed || !wep.IsFunctional)
                return "destroyed or not functional";
            if (wep.LastOrderTime > owned.OrderTime + OrderGrace)
                return "given a newer order (ours " + owned.OrderTime.ToString("F2") + ", last " + wep.LastOrderTime.ToString("F2") + ")";
            // Right after our order the game may not show it yet: give it a moment before deciding it stopped.
            if (wep.CurrentTargetingMode == TargetingMode.None && Time.time > owned.OrderTime + 1f)
                return "stopped by itself";
            return null;
        }

        // Forget jammers the player (or anything else) has given a new order, or that stopped by themselves.
        private void ForgetTakenOver(Dictionary<IWeapon, OwnedJammer> owned)
        {
            _scratch.Clear();
            foreach (KeyValuePair<IWeapon, OwnedJammer> pair in owned)
            {
                string why = WhyNotOurs(pair.Value);
                if (why == null)
                    continue;
                _scratch.Add(pair.Key);
                Log("let go of jammer: " + why, pair.Key);
            }
            foreach (IWeapon wep in _scratch)
                owned.Remove(wep);
        }

        // Cease fire only on jammers still running our order, then forget them all.
        private void ReleaseAll(Dictionary<IWeapon, OwnedJammer> owned)
        {
            foreach (OwnedJammer jammer in owned.Values)
            {
                string why = WhyNotOurs(jammer);
                if (why == null)
                {
                    jammer.Weapon.CeaseFire();
                    Log("jammer OFF (cease fire)", jammer.Weapon);
                }
                else
                {
                    Log("jammer not switched off: " + why, jammer.Weapon);
                }
            }
            owned.Clear();
        }

        // Cease fire on one jammer if it still runs our order, then forget it.
        private void ReleaseOne(Dictionary<IWeapon, OwnedJammer> owned, IWeapon wep)
        {
            if (!owned.TryGetValue(wep, out OwnedJammer jammer))
                return;
            string why = WhyNotOurs(jammer);
            if (why == null)
            {
                wep.CeaseFire();
                Log("jammer OFF (cease fire)", wep);
            }
            else
            {
                Log("jammer not switched off: " + why, wep);
            }
            owned.Remove(wep);
        }

        private void Log(string what, IWeapon wep)
        {
            if (!_logJammerOrders)
                return;
            string shipName = _ship != null ? _ship.name : "?";
            string wepName = wep is Component c && c != null ? c.name : "?";
            Debug.Log("[Scryer Mk II] " + shipName + " / " + wepName + ": " + what +
                      " (mode " + (wep != null ? wep.CurrentTargetingMode.ToString() : "-") + ", t " + Time.time.ToString("F2") + ")");
        }
    }
}
