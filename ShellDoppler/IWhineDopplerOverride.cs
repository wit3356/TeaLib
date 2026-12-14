// IWhineDopplerOverride - marks a lightweight shell asset that sets its own Doppler level for the flight howl.
//
// Vanilla plays every lightweight shell's howl on the AudioSource of the shared, pooled
// LightweightKineticMunitionContainer prefab. The shell asset only gives the AudioClip
// (LightweightKineticShell.Whine), so it has no Doppler setting of its own. WhineDopplerPatch
// reads this interface from the applied template and sets AudioSource.dopplerLevel.

namespace AndrakeShellDoppler
{
    public interface IWhineDopplerOverride
    {
        /// <summary>AudioSource.dopplerLevel for the howl while this shell flies. 0 = no Doppler.</summary>
        float WhineDopplerLevel { get; }
    }
}
