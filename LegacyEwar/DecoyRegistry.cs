using System.Collections.Generic;
using Game.EWar;
using Game.Sensors;
using Game.Units;
using UnityEngine;

namespace LegacyJammers
{
    /// <summary>
    /// Server-side list of jamming decoys that are currently active, per launching ship and signature type.
    /// LegacyJammerModule registers when its effect starts and unregisters when it stops (decoys only:
    /// missiles that implement IEWarLaunchState). Counts every decoy from the ship: fired manually,
    /// by point defence, or by the Scryer Mk II. A decoy with two modules of the same type counts once.
    /// Lures marked with ScryerDecoy are registered as timed entries when they are launched: by EWarAirburstDecoy /
    /// EWarGuidedDecoy themselves (so manual and point defence launches count too), or by the Scryer when it fires
    /// a marked decoy of another class.
    /// Written without lambdas so registering/unregistering never allocates beyond the entry itself.
    /// </summary>
    public static class DecoyRegistry
    {
        /// <summary>Which decoys to count: jamming effects (LegacyJammerModule), lure shots (ScryerDecoy), or both.</summary>
        public enum Role
        {
            Any,
            Jam,
            Lure
        }

        private class Entry
        {
            public ActiveEWarEffect Effect;
            public ShipController Ship;
            public object Decoy;
            public SignatureType SigType;
            public float ExpiresAt;
            public bool Timed;   // lure shot (ScryerDecoy): no effect to watch, counts until ExpiresAt
        }

        private static readonly List<Entry> _entries = new List<Entry>();
        private static readonly List<object> _counted = new List<object>();

        /// <param name="decoy">The decoy missile (used to count each decoy once).</param>
        /// <param name="duration">Expected seconds of jamming from now. 0 or less = unknown (active until unregistered).</param>
        public static void Register(ActiveEWarEffect effect, ShipController ship, object decoy, SignatureType sigType, float duration)
        {
            if (effect == null || ship == null)
                return;

            // Also prune here: without a Scryer Mk II nobody calls CountActive, and the list is static (lives across matches).
            Prune();
            Unregister(effect);
            _entries.Add(new Entry
            {
                Effect = effect,
                Ship = ship,
                Decoy = decoy,
                SigType = sigType,
                ExpiresAt = duration > 0f ? Time.time + duration : float.MaxValue
            });
        }

        /// <summary>A lure shot (ScryerDecoy marker) for one seeker type, counted for the given seconds from now.</summary>
        public static void RegisterTimed(ShipController ship, SignatureType sigType, float duration)
        {
            if (ship == null || duration <= 0f)
                return;

            // Also prune here: without a Scryer Mk II nobody calls CountActive, and the list is static (lives across matches).
            Prune();
            _entries.Add(new Entry
            {
                Effect = null,
                Ship = ship,
                Decoy = new object(),   // each shot counts as its own decoy
                SigType = sigType,
                ExpiresAt = Time.time + duration,
                Timed = true
            });
        }

        /// <summary>
        /// A launched decoy's lure markers: one timed entry per marked seeker type, lasting the longest Expected Duration
        /// of that type. Markers with Expected Duration 0 are not counted.
        /// </summary>
        public static void RegisterLureMarkers(ShipController ship, ScryerDecoy[] markers)
        {
            if (ship == null || markers == null)
                return;

            for (int i = 0; i < markers.Length; i++)
            {
                ScryerDecoy marker = markers[i];
                if (marker == null)
                    continue;

                // Only the first marker of each type registers, with the longest duration of that type.
                bool seenBefore = false;
                for (int j = 0; j < i; j++)
                    if (markers[j] != null && markers[j].SigType == marker.SigType)
                    {
                        seenBefore = true;
                        break;
                    }
                if (seenBefore)
                    continue;

                float duration = 0f;
                for (int j = i; j < markers.Length; j++)
                    if (markers[j] != null && markers[j].SigType == marker.SigType)
                        duration = Mathf.Max(duration, markers[j].ExpectedDuration);

                RegisterTimed(ship, marker.SigType, duration);
            }
        }

        // Called for every jammer effect release, so it returns immediately when empty.
        public static void Unregister(ActiveEWarEffect effect)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (!_entries[i].Timed && ReferenceEquals(_entries[i].Effect, effect))
                    _entries.RemoveAt(i);
            }
        }

        /// <summary>Number of decoys of this type from the ship with more than the given seconds of life left.</summary>
        public static int CountActive(ShipController ship, SignatureType sigType, float minSecondsLeft)
        {
            return CountActive(ship, sigType, minSecondsLeft, Role.Any);
        }

        /// <summary>Same, counting only jamming decoys (Role.Jam) or only lure shots (Role.Lure) if asked.</summary>
        public static int CountActive(ShipController ship, SignatureType sigType, float minSecondsLeft, Role role)
        {
            Prune();
            float now = Time.time;
            _counted.Clear();
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                if (!ReferenceEquals(e.Ship, ship) || e.SigType != sigType || e.ExpiresAt - now <= minSecondsLeft)
                    continue;
                if ((role == Role.Jam && e.Timed) || (role == Role.Lure && !e.Timed))
                    continue;
                if (!_counted.Contains(e.Decoy))
                    _counted.Add(e.Decoy);
            }
            return _counted.Count;
        }

        // Drops entries whose effect or ship is gone, whose effect was returned to the pool,
        // or whose expected duration has passed. Also clears leftovers between matches.
        // Runs on every register and count, so the list stays small even in matches without a Scryer Mk II.
        private static void Prune()
        {
            float now = Time.time;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                Entry e = _entries[i];
                // Unity's == null is needed here: it also catches destroyed objects.
                if (e.Ship == null || now >= e.ExpiresAt)
                    _entries.RemoveAt(i);
                else if (!e.Timed && (e.Effect == null || !e.Effect.gameObject.activeInHierarchy))
                    _entries.RemoveAt(i);
            }
        }
    }
}
