using System.Collections;
using Game.EWar;
using Mirror;
using Munitions;
using Ships;
using UnityEngine;
using Utility; // NetworkPoolable

/*
 * =====================================================================
 *  HummingEWarFollowingMuzzle - PREFAB SETUP
 * =====================================================================
 *  Drop-in replacement for vanilla EWarFollowingMuzzle. All features opt-in:
 *   - looping sound (e.g. electric hum) while the jammer is emitting
 *   - recoloured jam area on the tactical map (display only)
 *   - CURVED (paraboloid) jamming area instead of a straight cone
 *
 *  WHY IT IS SYNCED
 *  - ContinuousWeaponComponent.StartFiring -> RpcFireMuzzleEffect -> FireEffect()
 *    and StopFiring -> RpcStopFiringEffect -> StopFireEffect() on ALL clients.
 *  - Fire()/StopFire() run on the SERVER: curved gameplay marker is set there.
 *  - Map tint / curved mesh: host uses the spawned instance directly; remote
 *    clients find their copy (same ship via ImbuedBy + closest to this muzzle).
 *    Vanilla effects reusing the pooled object get normal colour/cone back.
 *
 *  SETUP (on the "Panel"/muzzle object of YOUR modded jammer prefab only)
 *  1. Remove "E War Following Muzzle (Script)".
 *  2. Add "Humming E War Following Muzzle". Copy values by hand:
 *     Match Rotation = true, Update Every Frame = true, Update Interval = 1,
 *     Type = Sensor Jamming (or whatever the vanilla one had).
 *  3. Re-assign the muzzle in the weapon component's Muzzles array.
 *  4. Hum (optional): Hum Source = an AudioSource (turreted prefab: a SECOND
 *     AudioSource, the first is the turret traverse one). Vanilla-like settings:
 *     Play On Awake OFF, Spatial Blend 1, Logarithmic, Min 1, Max 100,
 *     Doppler 0, Spread 0. Empty Hum Source = no sound.
 *  5. Tactical map tint (optional): tick Override Map Area Color, pick colour.
 *  5b. Firing lights (optional): drag Light(s) into Firing Lights. Set each
 *     Light's Intensity to the value wanted WHILE FIRING; the script turns the
 *     Light component off when idle (untick it in the prefab too so it starts
 *     dark). Light Fade In/Out in seconds (0 = instant).
 *  6. Curved area (optional):
 *     - tick Curved Area
 *     - Curve A + Curve Exponent: half-width y at distance x is y = (A*x)^Exponent,
 *       i.e. y^(1/Exponent) = A*x. Graph in GAME UNITS (1 unit = 10 m).
 *         Exponent 0.5 -> y^2 = A*x  (parabola; e.g. A = 100)
 *         Exponent 1   -> y = A*x    (straight cone, A = tan(half-angle))
 *       Length = the weapon component's Max Range (5 km = 500 units).
 *       Half-width at the end = (A * MaxRange)^Exponent (A=100, R=500 -> 223.6).
 *     - Curve Mesh Rings / Sides: MAP LOOK ONLY. Few rings (4-8) = streaky
 *       vanilla-like facets, many = smooth. Sides 30 = vanilla.
 *       Flat Shading = hard edge per triangle (more fragmented than vanilla).
 *     - Curve Debug Log: TESTING ONLY. Server logs "[CurvedJam] <target>: along X m,
 *       off-axis Y m, curve half-width Z m -> IN/OUT" once per candidate per game
 *       jamming sweep (every 2 s per effect). No further throttle.
 *     - On the WEAPON COMPONENT: Cone Fov = fallback cone used only if the
 *       Harmony patch is missing (e.g. atan(endHalfWidth / maxRange) in degrees).
 *       Edge Falloff: FixedEWarComponent forces 0 for curved muzzles. Other weapon
 *       components MUST have 0, otherwise the curve is refused (logged) and the
 *       normal cone is used - falloff is measured against Cone Fov and would give
 *       negative jamming power where the curve exceeds it near the ship.
 *     - Needs the mod's Harmony entry point (CustomEwarEntryPoint) + 0Harmony.dll.
 *       Player.log: "[CustomEwarComponent] Harmony patches applied ...".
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

        [Header("Firing lights")]
        [Tooltip("Lights that are on only while the jammer is emitting. Their prefab Intensity = intensity while firing.")]
        [SerializeField]
        private Light[] _firingLights;

        [SerializeField]
        private float _lightFadeInTime = 0.15f;

        [SerializeField]
        private float _lightFadeOutTime = 0.3f;

        [Header("Tactical map")]
        [SerializeField]
        private bool _overrideMapAreaColor = false;

        [SerializeField]
        private Color _mapAreaColor = new Color(1f, 0.85f, 0.2f, 1f);

        [Tooltip("Remote clients: max distance (game units, 1 = 10 m) between this muzzle and its jam effect when matching.")]
        [SerializeField]
        private float _tintMatchDistance = 5f;

        [Header("Curved jamming area")]
        [Tooltip("Replace the straight cone with a curved area: y = (A * x)^Exponent  (Exponent 0.5 -> y^2 = A*x). Game units, 1 = 10 m.")]
        [SerializeField]
        private bool _curvedArea = false;

        [Tooltip("A in y^(1/Exponent) = A*x, game units (1 = 10 m). Exponent 0.5: y^2 = A*x, e.g. 100. Length = weapon component Max Range.")]
        [SerializeField]
        private float _curveA = 100f;

        [Tooltip("0.5 = y^2 = A*x (parabola), 1 = y = A*x (straight cone). Lower = fatter near the ship.")]
        [SerializeField]
        [Range(0.1f, 1f)]
        private float _curveExponent = 0.5f;

        [Tooltip("Map mesh only: segments along the curve. Vanilla cone = 1 (long streaky facets). 4-8 = vanilla-like look, 20+ = smooth.")]
        [SerializeField]
        [Range(1, 64)]
        private int _curveMeshRings = 6;

        [Tooltip("Map mesh only: sides around the axis. Vanilla = 30.")]
        [SerializeField]
        [Range(6, 64)]
        private int _curveMeshSides = 30;

        [Tooltip("TESTING: server logs one line per candidate target per jamming sweep (the game sweeps every 2 s per effect) - not throttled further. Turn off for release.")]
        [SerializeField]
        private bool _curveDebugLog = false;

        [Tooltip("Map mesh only: hard facets (each triangle its own normal). More fragmented than vanilla.")]
        [SerializeField]
        private bool _curveMeshFlatShading = false;

        /// <summary>True when this muzzle is set up for a curved area (read by FixedEWarComponent).</summary>
        public bool CurvedArea => _curvedArea;

        private Coroutine _fade;
        private Coroutine _visualRoutine;
        private Coroutine _lightFade;
        private float[] _lightBaseIntensity;

        // Remote clients: effect matched for the previous burst. During vanilla's 2-frame repool
        // delay (NetworkPoolable.CoroutineRepoolNextFrame) it is still active, imbued by this ship
        // and at the same spot, so it is skipped on the first searches.
        private ActiveEWarEffect _lastMatchedEffect;

        private static bool _loggedPatchMissing;
        private static bool _loggedOmni;

        // NOTE: no Awake/Update/FixedUpdate here on purpose - FollowingInstanceMuzzle has a
        // private FixedUpdate that a subclass declaration would hide. OnDisable is safe: no base
        // class (Muzzle / FollowingInstanceMuzzle / EWarFollowingMuzzle) declares one.

        // ------------------------------------------------------------------ server side

        public override void Fire()
        {
            DeactivateCurve(_followingInstance); // previous instance is repooled (and nulled) by base
            base.Fire();                          // spawn + imbue + weapon component SetParams

            if (_curvedArea)
                SetupCurveOnServer();
        }

        public override void StopFire()
        {
            DeactivateCurve(_followingInstance);
            base.StopFire();
        }

        private void SetupCurveOnServer()
        {
            ActiveEWarEffect effect = _followingInstance as ActiveEWarEffect;
            if (effect == null)
                return;

            if (!CustomEwarEntryPoint.CurvedPatchActive)
            {
                if (!_loggedPatchMissing)
                {
                    _loggedPatchMissing = true;
                    Debug.LogWarning("[CustomEwarComponent] Curved jamming requested but the Harmony patch is not active - using the weapon component's normal cone.");
                }
                return;
            }

            if (_weapon is OmnidirectionalEWarComponent)
            {
                if (!_loggedOmni)
                {
                    _loggedOmni = true;
                    Debug.LogWarning("[CustomEwarComponent] Curved jamming is not supported on omnidirectional jammers - ignored.");
                }
                return;
            }

            // Marker only. The patch replaces CanSeeTarget for this effect; the effect keeps the
            // weapon component's own parameters (no re-send, no widened cone on clients).
            CurvedJamArea area = effect.GetComponent<CurvedJamArea>();
            if (area == null)
                area = effect.gameObject.AddComponent<CurvedJamArea>();
            area.Activate(_curveA, _curveExponent, _curveDebugLog);
        }

        private static void DeactivateCurve(NetworkPoolable instance)
        {
            if (instance == null)
                return;
            CurvedJamArea area = instance.GetComponent<CurvedJamArea>();
            if (area != null)
                area.Deactivate();
        }

        // ------------------------------------------------------------------ all machines

        public override void FireEffect()
        {
            base.FireEffect();
            StartHum();
            SetFiringLights(true);
            StartEffectVisuals();
        }

        public override void StopFireEffect()
        {
            base.StopFireEffect();
            StopHum();
            SetFiringLights(false);
            // No visual cleanup needed: on repool vanilla resets the mesh, then SetActive(false)
            // makes CurvedJamDisplay stop and JammerMapTint clear itself.
        }

        // ------------------------------------------------------------------ map tint + curved mesh

        private void StartEffectVisuals()
        {
            if (!_overrideMapAreaColor && !_curvedArea)
                return;

            if (_visualRoutine != null)
            {
                StopCoroutine(_visualRoutine);
                _visualRoutine = null;
            }
            if (isActiveAndEnabled)
                _visualRoutine = StartCoroutine(ApplyEffectVisuals());
        }

        // Frames to wait between retries: searches happen on frames 0, 1, 2, 4, 8, 16 (max 6).
        private static readonly int[] _retryWaits = { 1, 1, 2, 4, 8 };

        // Attempts 0-2 = frames 0-2: the previous burst's effect may still be in its 2-frame repool delay.
        private const int SkipPreviousAttempts = 3;

        private bool IsShownOnThisMachine()
        {
            // Vanilla shows jamming areas only to the owner's team and spectators.
            try
            {
                var controller = GetComponentInParent<Game.Units.ShipController>();
                Game.IPlayer owner = controller != null ? (Game.IPlayer)controller.OwnedBy : null;
                if (owner == null)
                    return true; // unknown -> don't skip
                if (owner.IsOnLocalPlayerTeam)
                    return true;
                var gm = Game.SkirmishGameManager.Instance;
                return gm != null && gm.LocalPlayer != null && gm.LocalPlayer.IsSpectator;
            }
            catch
            {
                return true; // fail safe: behave as before
            }
        }

        private IEnumerator ApplyEffectVisuals()
        {
            // Enemy jammer: tint/curve would be invisible here anyway -> no searching at all.
            if (!IsShownOnThisMachine())
            {
                _visualRoutine = null;
                yield break;
            }

            ActiveEWarEffect effect = null;

            // Effect + its display normally exist already (unpool/imbue/params RPCs arrive first on the
            // same reliable channel), so usually the first attempt succeeds. Back off if not found.
            for (int attempt = 0; attempt <= _retryWaits.Length; attempt++)
            {
                if (NetworkServer.active && _followingInstance != null)
                    effect = _followingInstance as ActiveEWarEffect; // host / server: exact instance
                else
                    effect = FindOurEffect(attempt < SkipPreviousAttempts ? _lastMatchedEffect : null);

                if (effect != null)
                    break;

                if (attempt == _retryWaits.Length)
                    break;
                for (int w = 0; w < _retryWaits[attempt]; w++)
                    yield return null;
            }

            _visualRoutine = null;
            if (effect == null)
                yield break; // fail safe: vanilla look

            _lastMatchedEffect = effect;

            if (_overrideMapAreaColor)
                ApplyMapTint(effect.gameObject);

            // Curved map mesh. The helper keeps it applied even if the game builds the display later.
            if (_curvedArea && CustomEwarEntryPoint.CurvedPatchActive && !(_weapon is OmnidirectionalEWarComponent))
            {
                CurvedJamDisplay display = effect.GetComponent<CurvedJamDisplay>();
                if (display == null)
                    display = effect.gameObject.AddComponent<CurvedJamDisplay>();
                display.Begin(effect, _curveA, _curveExponent, _curveMeshRings, _curveMeshSides, _curveMeshFlatShading);
            }
        }

        private ActiveEWarEffect FindOurEffect(ActiveEWarEffect exclude)
        {
            object platform = _weapon != null ? (object)_weapon.Platform : null;
            object imbuingSource = (_weapon?.Platform as ILaunchingPlatform)?.ImbuingSource;
            if (platform == null && imbuingSource == null)
                return null; // can't tell which ship is ours -> don't guess

            float bestSqr = _tintMatchDistance * _tintMatchDistance;
            ActiveEWarEffect best = null;

            foreach (ActiveEWarEffect effect in FindObjectsOfType<ActiveEWarEffect>())
            {
                if (exclude != null && effect == exclude)
                    continue; // previous burst's effect, possibly still being repooled

                object by = effect.ImbuedBy;
                if (by == null || (by != platform && by != imbuingSource))
                    continue; // not imbued yet, or another ship's effect

                float sqr = (effect.transform.position - transform.position).sqrMagnitude;
                if (sqr <= bestSqr)
                {
                    best = effect;
                    bestSqr = sqr;
                }
            }
            return best;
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

        // ------------------------------------------------------------------ firing lights

        private void CacheLightIntensities()
        {
            if (_firingLights == null || _lightBaseIntensity != null)
                return;
            _lightBaseIntensity = new float[_firingLights.Length];
            for (int i = 0; i < _firingLights.Length; i++)
                _lightBaseIntensity[i] = _firingLights[i] != null ? _firingLights[i].intensity : 0f;
        }

        private void SetFiringLights(bool on)
        {
            if (_firingLights == null || _firingLights.Length == 0)
                return;
            CacheLightIntensities();

            if (_lightFade != null)
            {
                StopCoroutine(_lightFade);
                _lightFade = null;
            }

            float time = on ? _lightFadeInTime : _lightFadeOutTime;
            if (time <= 0f || !isActiveAndEnabled)
            {
                for (int i = 0; i < _firingLights.Length; i++)
                {
                    Light l = _firingLights[i];
                    if (l == null)
                        continue;
                    l.intensity = _lightBaseIntensity[i];
                    l.enabled = on;
                }
                return;
            }

            _lightFade = StartCoroutine(FadeLights(on, time));
        }

        private IEnumerator FadeLights(bool on, float time)
        {
            float[] start = new float[_firingLights.Length];
            for (int i = 0; i < _firingLights.Length; i++)
            {
                Light l = _firingLights[i];
                if (l == null)
                    continue;
                if (on && !l.enabled)
                {
                    l.intensity = 0f;
                    l.enabled = true;
                }
                start[i] = l.enabled ? l.intensity : 0f;
            }

            float t = 0f;
            while (t < time)
            {
                t += Time.deltaTime;
                float k = t / time;
                for (int i = 0; i < _firingLights.Length; i++)
                {
                    Light l = _firingLights[i];
                    if (l != null)
                        l.intensity = Mathf.Lerp(start[i], on ? _lightBaseIntensity[i] : 0f, k);
                }
                yield return null;
            }

            for (int i = 0; i < _firingLights.Length; i++)
            {
                Light l = _firingLights[i];
                if (l == null)
                    continue;
                l.intensity = _lightBaseIntensity[i]; // restore for next time
                l.enabled = on;
            }
            _lightFade = null;
        }

        private void LightsOffImmediate()
        {
            if (_firingLights == null)
                return;
            CacheLightIntensities();
            for (int i = 0; i < _firingLights.Length; i++)
            {
                Light l = _firingLights[i];
                if (l == null)
                    continue;
                l.intensity = _lightBaseIntensity[i];
                l.enabled = false;
            }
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
            if (_humSource != null)
                _humSource.Stop();
            LightsOffImmediate();
            _fade = null;
            _visualRoutine = null;
            _lightFade = null;
        }
    }
}
