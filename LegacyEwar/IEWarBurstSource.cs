using Utility;

namespace LegacyJammers
{
    /// <summary>
    /// Implemented by missiles that burst into another object (e.g. an airburst decoy spawning a DecoyCloud).
    /// LegacyJammerModule in OnBurst mode jams from that object for as long as it stays active.
    /// Server only: BurstInstance is set when the burst happens on the server.
    /// </summary>
    public interface IEWarBurstSource
    {
        NetworkPoolable BurstInstance { get; }
    }
}
