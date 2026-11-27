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
            public List<HullComponent> Modules;
            public ShipLockState State;
        }

        private static readonly ConditionalWeakTable<ShipController, Holder> _ships =
            new ConditionalWeakTable<ShipController, Holder>();

        /// <summary>True if the ship carries a component with MultiLockMarker. Works on server and clients.</summary>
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
                h.State = new ShipLockState(ship, h.Modules);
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

            var modules = new List<HullComponent>();
            IReadOnlyList<HullComponent> components = ship.Ship.Hull.AllComponents;

            // Components not set up yet: don't cache a "no", try again later.
            if (components == null || components.Count == 0)
                return null;

            {
                for (int i = 0; i < components.Count; i++)
                {
                    HullComponent c = components[i];
                    if (c != null && c.GetComponent<MultiLockMarker>() != null)
                        modules.Add(c);
                }
            }

            bool optedIn = modules.Count > 0;
            var holder = new Holder { OptedIn = optedIn, Modules = modules };
            _ships.Add(ship, holder);

            if (optedIn)
                MLLog.Info($"Ship '{ship.ShipName}' has the multi-lock module.");

            return holder;
        }
    }
}
