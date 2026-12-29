using System.Collections;
using System.Collections.Generic;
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
 *  5c. Firing objects (optional): drag GameObjects into Firing Objects, e.g. a glare
 *     billboard (ParticleSystem, 1 particle, billboard, additive unlit material).
 *     Untick them in the prefab; the script switches them on while firing and off
 *     when it stops (instant, no fade). Clients only, never on a dedicated server.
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
 *  7. Debug Refusal Tint (optional, TESTING ONLY): while firing, the map area turns
 *     Debug Refusal Color when this machine shows the plain cone although Curved
 *     Area is ticked (Edge Falloff != 0 on the effect, or Harmony patch missing).
 *     For spectator screenshots when no logs are available.
 *
 *  CLIENT VISUALS ARE RE-CHECKED WHILE FIRING
 *  - Tint and curve are re-checked every 0.25 s until the jammer stops, so a
 *    late/missed match or a dropped curve heals itself without a re-fire.
 *  - Each effect is claimed by one muzzle only (no two muzzles style one effect).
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

        [Tooltip("GameObjects switched ON while the jammer is emitting and OFF when it stops (e.g. a glare billboard / particle). Leave them inactive in the prefab. Clients only.")]
        [SerializeField]
        private GameObject[] _firingObjects;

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

        [Header("Debug")]
        [Tooltip("TESTING: while firing, colour the map area with Debug Refusal Color when this machine shows the plain cone although Curved Area is ticked.")]
        [SerializeField]
        private bool _debugRefusalTint = false;

        [SerializeField]
        private Color _debugRefusalColor = new Color(1f, 0.1f, 0.1f, 1f);

        /// <summary>True when this muzzle is set up for a curved area (read by FixedEWarComponent).</summary>
        public bool CurvedArea => _curvedArea;

        private Coroutine _fade;
        private Coroutine _visualRoutine;
        private Coroutine _lightFade;
        private float[] _lightBaseIntensity;

        // True between FireEffect and StopFireEffect on this machine.
        private bool _effectFiring;

        // Remote clients: effect matched for the current burst (claimed by this muzzle).
        private ActiveEWarEffect _matched;

        // Remote clients: effect of the previous burst. During vanilla's 2-frame repool delay
        // (NetworkPoolable.CoroutineRepoolNextFrame) it is still active, imbued by this ship and at
        // the same spot, so it is skipped for a few frames after StopFireEffect.
        private ActiveEWarEffect _retired;
        private int _retiredFrame = -1000;
        private const int RetiredSkipFrames = 6;

        // Effects currently styled by some muzzle on this machine. Stops two muzzles of one ship
        // from styling the same effect.
        private static readonly HashSet<ActiveEWarEffect> _claimed = new HashSet<ActiveEWarEffect>();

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
            if (!NetworkClient.active)
                return; // dedicated server: no graphics or sound
            StartHum();
            SetFiringLights(true);
            SetFiringObjects(true);
            _effectFiring = true;
            StartEffectVisuals();
        }

        public override void StopFireEffect()
        {
            base.StopFireEffect();
            if (!NetworkClient.active)
                return;
            StopHum();
            SetFiringLights(false);
            SetFiringObjects(false);
            _effectFiring = false;
            StopEffectVisuals();
            ReleaseMatched(true);
            // No visual cleanup needed: on repool vanilla resets the mesh, then SetActive(false)
            // makes CurvedJamDisplay stop and JammerMapTint clear itself.
        }

        // ------------------------------------------------------------------ map tint + curved mesh

        private void StartEffectVisuals()
        {
            StopEffectVisuals();
            if (!_overrideMapAreaColor && !_curvedArea)
                return;
            if (isActiveAndEnabled)
                _visualRoutine = StartCoroutine(MaintainEffectVisuals());
        }

        private void StopEffectVisuals()
        {
            if (_visualRoutine != null)
            {
                StopCoroutine(_visualRoutine);
                _visualRoutine = null;
            }
        }

        // First checks on frames 0, 1, 2, 4, 8 (effect normally exists already), then every
        // RecheckInterval seconds until StopFireEffect. Each check is idempotent and cheap once
        // matched (no scene search), so a missed match or a dropped curve heals itself.
        private static readonly int[] _quickWaits = { 1, 1, 2, 4 };
        private const float RecheckInterval = 0.25f;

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

        private IEnumerator MaintainEffectVisuals()
        {
            // Enemy jammer: tint/curve would be invisible here anyway -> no searching at all.
            if (!IsShownOnThisMachine())
            {
                _visualRoutine = null;
                yield break;
            }

            int quick = 0;
            while (_effectFiring)
            {
                EnsureEffectVisuals();

                if (quick < _quickWaits.Length)
                {
                    for (int w = 0; w < _quickWaits[quick]; w++)
                        yield return null;
                    quick++;
                }
                else
                {
                    yield return new WaitForSeconds(RecheckInterval);
                }
            }
            _visualRoutine = null;
        }

        private void EnsureEffectVisuals()
        {
            ActiveEWarEffect effect;
            if (NetworkServer.active)
            {
                effect = _followingInstance as ActiveEWarEffect; // host: exact instance
            }
            else
            {
                if (!IsStillValid(_matched))
                {
                    ReleaseMatched(false);
                    _matched = FindOurEffect();
                    if (_matched != null)
                        _claimed.Add(_matched);
                }
                effect = _matched;
            }

            if (effect == null)
                return; // not found yet -> next check

            bool refused = false;

            if (_curvedArea && !(_weapon is OmnidirectionalEWarComponent))
            {
                if (!CustomEwarEntryPoint.CurvedPatchActive)
                {
                    refused = true;
                }
                else
                {
                    CurvedJamDisplay display = effect.GetComponent<CurvedJamDisplay>();
                    if (display == null)
                        display = effect.gameObject.AddComponent<CurvedJamDisplay>();
                    // Not running = never started, stopped by a refusal, or reset by a repool.
                    // Begin again: cheap (mesh cache), and heals a dropped curve.
                    if (!display.IsRunning)
                        display.Begin(effect, _curveA, _curveExponent, _curveMeshRings, _curveMeshSides, _curveMeshFlatShading);
                    refused = display.Refused;
                }
            }

            if (_debugRefusalTint && refused)
                ApplyMapTint(effect.gameObject, _debugRefusalColor);
            else if (_overrideMapAreaColor)
                ApplyMapTint(effect.gameObject, _mapAreaColor);
            else
            {
                JammerMapTint tint = effect.GetComponent<JammerMapTint>();
                if (tint != null)
                    tint.Clear(); // debug tint from an earlier check
            }
        }

        // Once matched, keep the effect while it stays active and imbued by our ship.
        // (Distance is not re-checked: the client copy may lag behind the muzzle.)
        private bool IsStillValid(ActiveEWarEffect effect)
        {
            if (effect == null || !effect.gameObject.activeInHierarchy)
                return false;
            object by = effect.ImbuedBy;
            return by != null && IsOurSource(by);
        }

        private bool IsOurSource(object by)
        {
            object platform = _weapon != null ? (object)_weapon.Platform : null;
            object imbuingSource = (_weapon?.Platform as ILaunchingPlatform)?.ImbuingSource;
            return (platform != null && by == platform) || (imbuingSource != null && by == imbuingSource);
        }

        private void ReleaseMatched(bool retire)
        {
            if (_matched == null)
                return;
            _claimed.Remove(_matched);
            if (retire)
            {
                _retired = _matched;
                _retiredFrame = Time.frameCount;
            }
            _matched = null;
        }

        private ActiveEWarEffect FindOurEffect()
        {
            if (_weapon == null || _weapon.Platform == null)
                return null; // can't tell which ship is ours -> don't guess

            _claimed.RemoveWhere(e => e == null || !e.gameObject.activeInHierarchy);
            bool skipRetired = _retired != null && Time.frameCount - _retiredFrame <= RetiredSkipFrames;

            float bestSqr = _tintMatchDistance * _tintMatchDistance;
            ActiveEWarEffect best = null;

            foreach (ActiveEWarEffect effect in FindObjectsOfType<ActiveEWarEffect>())
            {
                if (skipRetired && effect == _retired)
                    continue; // previous burst's effect, still in its repool delay
                if (_claimed.Contains(effect))
                    continue; // styled by another muzzle

                object by = effect.ImbuedBy;
                if (by == null || !IsOurSource(by))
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

        private static void ApplyMapTint(GameObject effectObject, Color color)
        {
            if (effectObject == null)
                return;
            JammerMapTint tint = effectObject.GetComponent<JammerMapTint>();
            if (tint == null)
                tint = effectObject.AddComponent<JammerMapTint>();
            tint.Apply(color);
        }

        // ------------------------------------------------------------------ firing objects

        private void SetFiringObjects(bool on)
        {
            if (_firingObjects == null)
                return;
            for (int i = 0; i < _firingObjects.Length; i++)
            {
                GameObject go = _firingObjects[i];
                if (go != null && go.activeSelf != on)
                    go.SetActive(on);
            }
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
            // Firing objects are not touched here: changing child active state while the
            // hierarchy is being deactivated makes Unity log an error. They are switched off
            // by StopFireEffect and on again by the next FireEffect.
            _fade = null;
            _visualRoutine = null;
            _lightFade = null;
            _effectFiring = false;
            ReleaseMatched(false);
        }
    }
}
