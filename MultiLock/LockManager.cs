using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game.Units;
using Ships;

namespace MultiLock.Server
{
    /// <summary>
    /// Registry: opt-in check per ship and the per-ship lock state (server side).
    /// </summary>
    internal static class LockManager
    {
        private sealed class Holder
        {
            public bool OptedIn;
            public bool HullMarked;
            public List<HullComponent> Modules;
            public ShipLockState State;
        }

        private static readonly ConditionalWeakTable<ShipController, Holder> _ships =
            new ConditionalWeakTable<ShipController, Holder>();

        /// <summary>True if the hull or a fitted module carries MultiLockMarker. Works on server and clients.</summary>
        public static bool IsOptedIn(ShipController ship)
        {
            Holder h = GetHolder(ship);
            return h != null && h.OptedIn;
        }

        /// <summary>Server lock state, or null if the ship is not opted in (= vanilla behaviour).</summary>
        public static ShipLockState GetState(ShipController ship)
        {
            Holder h = GetHolder(ship);
            if (h == null || !h.OptedIn)
                return null;

            if (h.State == null)
                h.State = new ShipLockState(ship, h.Modules, h.HullMarked);
            return h.State;
        }

        private static Holder GetHolder(ShipController ship)
        {
            if (ship == null)
                return null;

            if (_ships.TryGetValue(ship, out Holder existing))
                return existing;

            // Hull not ready yet: don't cache, try again later.
            if (ship.Ship == null || ship.Ship.Hull == null)
                return null;

            // Marker on the hull prefab root: always on, the fitted modules don't matter.
            bool hullMarked = ship.Ship.Hull.GetComponent<MultiLockMarker>() != null;

            var modules = new List<HullComponent>();
            IReadOnlyList<HullComponent> components = ship.Ship.Hull.AllComponents;

            // Components not set up yet: don't cache a "no", try again later.
            if (!hullMarked && (components == null || components.Count == 0))
                return null;

            if (components != null)
            {
                for (int i = 0; i < components.Count; i++)
                {
                    HullComponent c = components[i];
                    if (c != null && c.GetComponent<MultiLockMarker>() != null)
                        modules.Add(c);
                }
            }

            bool optedIn = hullMarked || modules.Count > 0;
            var holder = new Holder { OptedIn = optedIn, HullMarked = hullMarked, Modules = modules };
            _ships.Add(ship, holder);

            if (optedIn)
                MLLog.Info(hullMarked
                    ? $"Ship '{ship.ShipName}' has multi-lock on its hull (always on)."
                    : $"Ship '{ship.ShipName}' has the multi-lock module.");

            return holder;
        }
    }
}
