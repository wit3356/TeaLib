using System.Collections;
using Game.EWar;
using Mirror;
using Munitions;
using Ships;
using UnityEngine;

/*
 * =====================================================================
 *  HummingEWarFollowingMuzzle - PREFAB SETUP
 * =====================================================================
 *  Drop-in replacement for vanilla EWarFollowingMuzzle that
 *   - plays a looping sound (e.g. electric hum) while the jammer is emitting
 *   - optionally recolours the jam area on the tactical map (display only)
 *
 *  WHY IT IS SYNCED
 *  - ContinuousWeaponComponent.StartFiring -> RpcFireMuzzleEffect -> FireEffect()
 *    and StopFiring -> RpcStopFiringEffect -> StopFireEffect() on ALL clients.
 *    Covers cooldown, part disabled/destroyed, cease fire.
 *  - Map tint: host uses the spawned instance directly; remote clients find
 *    their copy of the effect (same ship via ImbuedBy + closest to this muzzle).
 *    Vanilla effects reusing the pooled object get their normal colour back.
 *
 *  SETUP (on the "Panel"/muzzle object of YOUR modded jammer prefab only)
 *  1. Remove "E War Following Muzzle (Script)".
 *  2. Add "Humming E War Following Muzzle". Copy values by hand:
 *     Match Rotation = true, Update Every Frame = true, Update Interval = 1,
 *     Type = Sensor Jamming (or whatever the vanilla one had).
 *  3. Re-assign the muzzle in the weapon component's Muzzles array
 *     (FixedEWarComponent / TurretedEWarComponent -> Muzzles[0]).
 *  4. Hum Source: an AudioSource.
 *     - FixedEWarComponent prefab (no turret): any AudioSource (e.g. on Panel).
 *     - Turreted prefab: ADD A SECOND AudioSource (the first one is used by
 *       TurretController for traverse sound).
 *     AudioSource settings (vanilla-like): Play On Awake OFF, Spatial Blend 1,
 *     Logarithmic Rolloff, Min 1, Max 100, Doppler 0, Spread 0, Output None.
 *  5. Hum Clip: your AudioClip (must loop seamlessly). If empty, the clip
 *     already set on the AudioSource is used.
 *  6. Hum Volume = loudness (AudioSource Volume is overridden). Fade In/Out in s.
 *  7. Tactical Map: tick Override Map Area Color, pick Map Area Color
 *     (alpha 1 looked right in testing; lower it if the area looks too solid).
 *     Unticked = vanilla colour, no tint code runs.
 *
 *  REBUILD: script change -> DLL rebuild; prefab values/clip -> bundle rebuild.
 * =====================================================================
 */
namespace CustomEwarComponent
{
    public class HummingEWarFollowingMuzzle : EWarFollowingMuzzle
    {
        [Header("Firing Hum")]
        [SerializeField]
        private AudioSource _humSource;

        [SerializeField]
        private AudioClip _humClip;

        [SerializeField]
        [Range(0f, 1f)]
        private float _humVolume = 1f;

        [SerializeField]
        private float _fadeInTime = 0.2f;

        [SerializeField]
        private float _fadeOutTime = 0.35f;

        [Header("Tactical map")]
        [SerializeField]
        private bool _overrideMapAreaColor = false;

        [SerializeField]
        private Color _mapAreaColor = new Color(1f, 0.85f, 0.2f, 1f);

        [Tooltip("Remote clients: max distance (game units, 1 = 10 m) between this muzzle and its jam effect when matching.")]
        [SerializeField]
        private float _tintMatchDistance = 5f;

        private Coroutine _fade;
        private Coroutine _tintSearch;

        // NOTE: no Awake/Update/FixedUpdate here on purpose - FollowingInstanceMuzzle has a
        // private FixedUpdate and declaring Unity messages in a subclass could hide it.

        public override void FireEffect()
        {
            base.FireEffect();
            StartHum();
            StartMapTint();
        }

        public override void StopFireEffect()
        {
            base.StopFireEffect();
            StopHum();
            // No tint cleanup needed: the effect is repooled and JammerMapTint clears itself.
        }

        // ------------------------------------------------------------------ map tint

        private void StartMapTint()
        {
            if (!_overrideMapAreaColor)
                return;

            // Host / listen server: we hold the actual instance.
            if (NetworkServer.active && _followingInstance != null)
            {
                ApplyMapTint(_followingInstance.gameObject);
                return;
            }

            // Remote client: find our copy of the effect.
            if (_tintSearch != null)
                StopCoroutine(_tintSearch);
            if (isActiveAndEnabled)
                _tintSearch = StartCoroutine(FindAndTintEffect());
        }

        private IEnumerator FindAndTintEffect()
        {
            object platform = _weapon != null ? (object)_weapon.Platform : null;
            object imbuingSource = (_weapon?.Platform as ILaunchingPlatform)?.ImbuingSource;
            float maxSqr = _tintMatchDistance * _tintMatchDistance;

            // Effect normally exists already (spawn/imbue/params RPCs arrive first);
            // retry a few frames just in case.
            for (int attempt = 0; attempt < 15; attempt++)
            {
                ActiveEWarEffect best = null;
                float bestSqr = maxSqr;

                foreach (ActiveEWarEffect effect in FindObjectsOfType<ActiveEWarEffect>())
                {
                    object by = effect.ImbuedBy;
                    if (by != null && platform != null && by != platform && by != imbuingSource)
                        continue; // another ship's effect

                    float sqr = (effect.transform.position - transform.position).sqrMagnitude;
                    if (sqr <= bestSqr)
                    {
                        best = effect;
                        bestSqr = sqr;
                    }
                }

                if (best != null)
                {
                    ApplyMapTint(best.gameObject);
                    _tintSearch = null;
                    yield break;
                }

                yield return null;
            }

            _tintSearch = null; // not found: fail safe, vanilla colour
        }

        private void ApplyMapTint(GameObject effectObject)
        {
            if (effectObject == null)
                return;
            JammerMapTint tint = effectObject.GetComponent<JammerMapTint>();
            if (tint == null)
                tint = effectObject.AddComponent<JammerMapTint>();
            tint.Apply(_mapAreaColor);
        }

        // ------------------------------------------------------------------ hum

        private void StartHum()
        {
            if (_humSource == null)
                return;

            if (_humClip != null && _humSource.clip != _humClip)
                _humSource.clip = _humClip;
            if (_humSource.clip == null)
                return;

            _humSource.loop = true;
            if (!_humSource.isPlaying)
            {
                _humSource.volume = 0f;
                _humSource.Play();
            }
            StartFade(_humVolume, _fadeInTime, false);
        }

        private void StopHum()
        {
            if (_humSource == null || !_humSource.isPlaying)
                return;
            StartFade(0f, _fadeOutTime, true);
        }

        private void StartFade(float target, float time, bool stopAtEnd)
        {
            if (_fade != null)
            {
                StopCoroutine(_fade);
                _fade = null;
            }

            // Coroutines need an active object; otherwise just snap.
            if (time <= 0f || !isActiveAndEnabled)
            {
                _humSource.volume = target;
                if (stopAtEnd)
                    _humSource.Stop();
                return;
            }

            _fade = StartCoroutine(Fade(target, time, stopAtEnd));
        }

        private IEnumerator Fade(float target, float time, bool stopAtEnd)
        {
            float start = _humSource.volume;
            float t = 0f;
            while (t < time)
            {
                t += Time.deltaTime;
                _humSource.volume = Mathf.Lerp(start, target, t / time);
                yield return null;
            }
            _humSource.volume = target;
            if (stopAtEnd)
                _humSource.Stop();
            _fade = null;
        }

        private void OnDisable()
        {
            // Ship despawned / pooled: make sure nothing keeps humming.
            if (_humSource != null)
                _humSource.Stop();
            _fade = null;
            _tintSearch = null;
        }
    }
}
