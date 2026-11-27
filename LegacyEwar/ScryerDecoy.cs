using Game.Sensors;
using UnityEngine;

namespace LegacyJammers
{
    /// <summary>
    /// Marks a decoy as a LURE for one seeker type, for the Scryer Mk II (LegacyJammerModule marks what a decoy JAMS).
    /// E.g. chaff: Radar. Flare: Infrared. ACT/WAKE combo: two markers, Radar and Infrared.
    /// Witch: PassiveRadar (anti-radiation / home-on-jam seekers home on it), next to its Radar jammer module.
    /// Marked decoys are taken from point defence while the Scryer works and fired by its plan.
    /// Put it on the decoy missile prefab (root or any child). Opt-in: decoys without it are untouched.
    /// It does nothing by itself at runtime; the Scryer reads it from the prefab.
    /// </summary>
    public class ScryerDecoy : MonoBehaviour
    {
        [Tooltip("Seeker type this decoy lures: Radar (ACT) for chaff, Infrared (WAKE) for a flare, PassiveRadar for the Witch. " +
                 "A Decoy Rule for it must exist and be enabled on the Scryer Mk II (PassiveRadar uses the Radar rule).")]
        [SerializeField] private SignatureType _sigType = SignatureType.Radar;

        [Tooltip("Seconds this decoy works after being fired, used for Max Active and Replace At Seconds Left. " +
                 "Airburst decoy: time until it bursts + the cloud's Duration. " +
                 "0 = not counted (only Min Seconds Between limits how often it is fired).")]
        [SerializeField] private float _expectedDuration = 0f;

        public SignatureType SigType => _sigType;
        public float ExpectedDuration => _expectedDuration;
    }
}
