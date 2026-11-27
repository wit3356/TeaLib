using Game.Units;

namespace LegacyJammers
{
    /// <summary>
    /// Implemented by the LegacyJammers decoys.
    /// Lets the jammer wait until the missile is actually launched, and tells it which ship fired it.
    /// Missiles that don't implement it are treated as launched as soon as they're alive.
    /// </summary>
    public interface IEWarLaunchState
    {
        bool IsLaunched { get; }

        /// <summary>The ship that fired this missile (server side), or null if unknown.</summary>
        ShipController LaunchedFromShip { get; }
    }
}
