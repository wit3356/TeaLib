namespace LegacyJammers
{
    /// <summary>
    /// Optional interface for host missiles: lets the jammer wait until the missile is actually launched.
    /// Missiles that don't implement it are treated as launched as soon as they're alive.
    /// </summary>
    public interface IEWarLaunchState
    {
        bool IsLaunched { get; }
    }
}
