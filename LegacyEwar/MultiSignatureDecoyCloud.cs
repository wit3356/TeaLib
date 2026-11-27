using Game.EWar;
using Game.Sensors;
using Ships;
using UnityEngine;
using UnityEngine.VFX;

namespace LegacyJammers
{
    /// <summary>
    /// The game's DecoyCloud (its Effect, Signature, Signature Over Lifetime, seduction reporting and lifetime
    /// all work as before), plus EXTRA signatures and EXTRA visual effects on the same cloud.
    /// Use it instead of putting two DecoyClouds on one object: only one pooled component gets the spawn
    /// signal, so a second DecoyCloud would never start its effect or fade its signature.
    ///
    /// Example (ACT/WAKE combo cloud): Effect = chaff VFX, Signature = Radar (base fields);
    /// Extra Signatures = Wake (Passive Signature); Extra Effects = flare VFX.
    /// Extra effects are started and stopped by this script: tick Initial Event Name on them and leave it empty.
    /// </summary>
    public class MultiSignatureDecoyCloud : DecoyCloud
    {
        [Header("Extra signatures")]
        [Tooltip("More signatures on this cloud (e.g. the Wake / Infrared one). They fade with the curve below.")]
        [SerializeField] private BaseSignature[] _extraSignatures = new BaseSignature[0];

        [Tooltip("Strength of the extra signatures over the cloud's lifetime (0 = start, 1 = end).")]
        [SerializeField] private AnimationCurve _extraSignatureOverLifetime = new AnimationCurve(
            new Keyframe(0f, 1f),
            new Keyframe(1f, 1f));

        [Header("Extra effects")]
        [Tooltip("More Visual Effects started when the cloud appears and stopped when it ends (e.g. the flare VFX). " +
                 "On each: tick Initial Event Name and leave it empty, so it doesn't also start by itself.")]
        [SerializeField] private VisualEffect[] _extraEffects = new VisualEffect[0];

        // Created on first use (not in a field initializer, which runs while Unity is still building the object,
        // possibly before the game's stat table is ready).
        private LiteralStatValue _extraMultiplier;

        protected override void OnUnpooled()
        {
            base.OnUnpooled();

            if (_extraMultiplier == null)
                _extraMultiplier = new LiteralStatValue(StatTable.GetStatInfo("hull-sigmult-radar", out string _), null);

            if (_extraSignatures != null)
                foreach (BaseSignature sig in _extraSignatures)
                    if (sig != null)
                        sig.MultiplierStat = _extraMultiplier;
            _extraMultiplier.Modifier = _extraSignatureOverLifetime.Evaluate(0f);

            if (_extraEffects != null)
                foreach (VisualEffect vfx in _extraEffects)
                {
                    if (vfx == null)
                        continue;
                    vfx.Reinit();   // clear particles left from the previous use of this pooled cloud
                    vfx.Play();     // sends OnPlay
                }
        }

        protected override void OnRepooled()
        {
            base.OnRepooled();

            if (_extraEffects != null)
                foreach (VisualEffect vfx in _extraEffects)
                    if (vfx != null)
                        vfx.Stop();
        }

        protected override void Update()
        {
            base.Update();
            if (_extraMultiplier != null)
                _extraMultiplier.Modifier = _extraSignatureOverLifetime.Evaluate(_lifetimeFraction);
        }

        private void MirrorProcessed()
        {
        }
    }
}
