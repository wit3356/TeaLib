using UnityEngine;

namespace ThrottleWakeSignature
{
    /// <summary>
    /// Put this on the root of a hull prefab (next to the hull script) to control the
    /// wake signature modifier for each throttle setting.
    /// Values are percentage modifiers on "hull-sigpower-wake":
    ///   0.33 = +33% (vanilla Flank), -0.25 = -25%, 0 = no change.
    /// The stat clamps modifiers to the range -0.95 .. +50.
    /// Hulls without this component keep vanilla behaviour.
    /// </summary>
    [DisallowMultipleComponent]
    public class WakeSigThrottle : MonoBehaviour
    {
        [Header("Wake signature modifier per throttle")]
        [Tooltip("Flight Quarters")]
        public float FlightQuarters = -0.5f;

        [Tooltip("1/3 speed")]
        public float OneThird = -0.25f;

        [Tooltip("2/3 speed")]
        public float TwoThirds = 0f;

        [Tooltip("Full speed")]
        public float Full = 0f;

        [Tooltip("Flank speed. Vanilla is 0.33 (+33%).")]
        public float Flank = 0.33f;

        [Tooltip("Optional label shown in the stat breakdown for the non-Flank modifiers.")]
        public string ModifierLabel = "Throttle";

        [Header("Smoothing (this hull only)")]
        [Tooltip("Seconds for the wake strength to drop to a new, lower value (e.g. leaving Flank, going to FQ). 0 = instant (vanilla behaviour).")]
        public float DecayTime = 15f;

        [Tooltip("Seconds for the wake strength to rise to a new, higher value (e.g. entering Flank). 0 = instant (vanilla behaviour).")]
        public float RiseTime = 0f;
    }
}
