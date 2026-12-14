using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.VFX;
using UnityEngine.Rendering.HighDefinition;

namespace AndrakeFX
{
    /// <summary>
    /// Point light that follows the parent engine VisualEffect: brightness from "Power",
    /// hue from "Color", afterburner tint from "Afterburner Power". The few lit lights nearest
    /// the camera cast shadows, shared across all instances.
    /// </summary>
    [RequireComponent(typeof(Light))]
    public class EngineVfxLight : MonoBehaviour
    {
        static readonly int PowerId = Shader.PropertyToID("Power");
        static readonly int ColorId = Shader.PropertyToID("Color");
        static readonly int AfterburnerId = Shader.PropertyToID("Afterburner Power");

        [Tooltip("Left empty, the nearest VisualEffect up the hierarchy is used.")]
        public VisualEffect source;

        [Header("Brightness")]
        [Tooltip("Intensity at full power, in the light's own unit (Lumen).")]
        public float maxIntensity = 20000f;
        [Tooltip("Share of max intensity at the lowest non-zero power.")]
        [Range(0f, 1f)] public float floor = 0.25f;
        public float response = 8f;
        [Range(0f, 0.3f)] public float flicker = 0.07f;

        [Header("Afterburner")]
        public Color afterburnerColor = new Color(0.55f, 0.72f, 1f);
        public float afterburnerBoost = 1.6f;

        [Header("Shadows")]
        public bool castShadows = true;
        public int shadowResolution = 256;
        public float shadowFadeTime = 0.35f;
        [Tooltip("Brightness share while this light has no shadow (it leaks through the hull).")]
        [Range(0f, 1f)] public float unshadowedScale = 0.4f;

        [Header("Distance")]
        [Tooltip("HDRP fades the light out by this camera distance, in units.")]
        public float fadeDistance = 600f;

        // Shared by all instances.
        public static int MaxShadowed = 4;
        public static float ShadowStartDistance = 400f;
        public static float ShadowKeepDistance = 520f;
        const float AssignInterval = 0.25f;
        const float KeepBias = 0.8f;   // a casting light sorts as if 20% closer, so close rivals don't swap

        static readonly List<EngineVfxLight> _all = new List<EngineVfxLight>();
        static readonly List<EngineVfxLight> _sort = new List<EngineVfxLight>();
        static readonly Comparison<EngineVfxLight> ByKey = (a, b) => a._sortKey.CompareTo(b._sortKey);
        static float _nextAssign;
        static int _assignFrame = -1;
        static Camera _cam;
        static float _nextCamSearch;

        Light _light;
        HDAdditionalLightData _data;
        bool _hasPower, _hasColor, _hasAb;
        float _current, _lastOutput = -1f, _phase;
        Color _hue, _lastColor = new Color(-1f, -1f, -1f);
        bool _wantShadow, _shadowsOn;
        float _shadowBlend, _lastDimmer = -1f, _sqrDist, _sortKey;

        void Awake()
        {
            _light = GetComponent<Light>();
            _data = GetComponent<HDAdditionalLightData>();
            if (source == null) source = GetComponentInParent<VisualEffect>();

            _light.shadows = LightShadows.None;
            if (_data != null)
            {
                _data.fadeDistance = fadeDistance;
                _data.shadowFadeDistance = Mathf.Min(fadeDistance, ShadowKeepDistance);
                _data.SetShadowResolution(shadowResolution);
                _data.shadowDimmer = 0f;
                _data.affectsVolumetric = false;
            }

            _hue = _light.color;   // until the VFX gives a colour
            _phase = UnityEngine.Random.Range(0f, 100f);
            SetOutput(0f);
            _light.enabled = false;
        }

        void Start()
        {
            // The engine's asset never changes, so look its properties up once.
            if (source == null) return;
            _hasPower = source.HasFloat(PowerId);
            _hasColor = source.HasVector4(ColorId);
            _hasAb = source.HasFloat(AfterburnerId);
        }

        void OnEnable() { _all.Add(this); }

        void OnDisable()
        {
            _all.Remove(this);
            _lastOutput = -1f;
            TurnOff();
        }

        void Update()
        {
            // Whichever instance updates first this frame runs the shared shadow pick.
            if (_assignFrame != Time.frameCount)
            {
                _assignFrame = Time.frameCount;
                if (Time.unscaledTime >= _nextAssign)
                {
                    _nextAssign = Time.unscaledTime + AssignInterval;
                    AssignShadows();
                }
            }

            // The effect is disabled when the engine stops or the ship isn't visible.
            float power = source != null && source.enabled && _hasPower ? source.GetFloat(PowerId) : 0f;
            bool on = power > 0.01f;
            float target = on ? maxIntensity * Mathf.Lerp(floor, 1f, Mathf.Clamp01(power)) : 0f;

            _current = Mathf.Lerp(_current, target, Time.deltaTime * response);
            if (!on && _current < maxIntensity * 0.004f) _current = 0f;
            if (_current <= 0f) { TurnOff(); return; }

            // Shadow fade.
            float speed = shadowFadeTime > 0f ? 1f / shadowFadeTime : 1000f;
            _shadowBlend = Mathf.MoveTowards(_shadowBlend, _wantShadow ? 1f : 0f, Time.deltaTime * speed);

            if (_hasColor)
            {
                Vector4 c = source.GetVector4(ColorId);
                float peak = Mathf.Max(c.x, Mathf.Max(c.y, c.z));
                if (peak > 0.05f) _hue = new Color(c.x / peak, c.y / peak, c.z / peak);
            }

            Color col = _hue;
            float output = _current;
            if (_hasAb)
            {
                float ab = Mathf.Clamp01(source.GetFloat(AfterburnerId));
                col = Color.Lerp(col, afterburnerColor, ab);
                output *= Mathf.Lerp(1f, afterburnerBoost, ab);
            }

            if (Mathf.Abs(col.r - _lastColor.r) + Mathf.Abs(col.g - _lastColor.g) + Mathf.Abs(col.b - _lastColor.b) > 0.004f)
            {
                _lastColor = col;
                _light.color = col;
            }

            // A light without a shadow shines through the hull, so keep it weaker.
            if (castShadows) output *= Mathf.Lerp(unshadowedScale, 1f, _shadowBlend);

            if (flicker > 0f)
            {
                float t = Time.time + _phase;
                output *= 1f + (Mathf.Sin(t * 11f) * 0.6f + Mathf.Sin(t * 3.7f) * 0.4f) * flicker;
            }

            if (!_light.enabled)
            {
                _light.enabled = true;
                _nextAssign = 0f;   // pick shadow casters on the next frame, not up to 0.25 s later
            }
            if (Mathf.Abs(output - _lastOutput) > maxIntensity * 0.005f) SetOutput(output);

            SetShadows(_shadowBlend > 0.01f);
            if (_shadowsOn && _data != null && Mathf.Abs(_shadowBlend - _lastDimmer) > 0.01f)
            {
                _lastDimmer = _shadowBlend;
                _data.shadowDimmer = _shadowBlend;
            }
        }

        void TurnOff()
        {
            // Shadow state is kept on purpose: a disabled light costs nothing, and when the
            // ship comes back into view the light returns with its shadows already on.
            _current = 0f;
            if (_light != null && _light.enabled) _light.enabled = false;
        }

        void SetShadows(bool on)
        {
            if (_shadowsOn == on || _light == null) return;
            _shadowsOn = on;
            _light.shadows = on ? LightShadows.Hard : LightShadows.None;
            if (!on) _lastDimmer = -1f;
        }

        void SetOutput(float value)
        {
            _lastOutput = value;
            if (_data != null) _data.SetIntensity(value);
            else _light.intensity = value;
        }

        static void AssignShadows()
        {
            Camera cam = FindCamera();
            _sort.Clear();
            foreach (EngineVfxLight l in _all)
            {
                if (!l._light.enabled) continue;   // off lights keep their state (see TurnOff)
                if (cam == null || !l.castShadows)
                {
                    l._wantShadow = false;
                    continue;
                }
                l._sqrDist = (l.transform.position - cam.transform.position).sqrMagnitude;
                l._sortKey = l._wantShadow ? l._sqrDist * KeepBias : l._sqrDist;
                _sort.Add(l);
            }

            _sort.Sort(ByKey);

            float start = ShadowStartDistance * ShadowStartDistance;
            float keep = ShadowKeepDistance * ShadowKeepDistance;
            int count = 0;
            foreach (EngineVfxLight l in _sort)
            {
                l._wantShadow = count < MaxShadowed && l._sqrDist <= (l._wantShadow ? keep : start);
                if (l._wantShadow) count++;
            }
        }

        static Camera FindCamera()
        {
            if (_cam != null && _cam.isActiveAndEnabled) return _cam;
            if (Time.unscaledTime < _nextCamSearch) return _cam;
            _nextCamSearch = Time.unscaledTime + 1f;

            GameObject go = GameObject.Find("Camera Rig/Pan/Tilt/Cameras/Handicam/Main Camera");
            _cam = go != null ? go.GetComponent<Camera>() : null;
            if (_cam == null) _cam = Camera.main;
            return _cam;
        }
    }
}
