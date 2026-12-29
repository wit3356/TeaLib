// RadiatorGlow - makes radiator slats heat up while the main engines push and cool down slowly afterwards.
//
// Put it on the hull piece that holds the radiators (or any parent of them). It searches its own children for
// renderers that use the Glow Material and changes the emission of that material slot only.
//
// Full glow = the emission you set on the Glow Material itself. Cold / Full / Flank below multiply it.
//
// Where the signals come from (all vanilla, nothing new is synced):
//   IThrustController.LateralThrust  each client works this out itself from the ship's movement order;
//                                    vanilla ThrusterPart uses the same value for the engine plume.
//   IThrustController.Overdrive      throttle is Flank (synced by vanilla).
//   IThrustController.AfterburnerEffect  warp, or Flank on hulls with the afterburner effect ticked.
//   ShipController.DrivesDisabled / IsEliminated   synced by vanilla; the radiators then cool down.
//
// Graphics only: does nothing on a dedicated server. Has no effect on gameplay or heat signatures.

using System.Collections.Generic;
using Game.Units;
using Mirror;
using Ships.Controls;
using UnityEngine;
using Utility;

namespace AndrakeRadiatorGlow
{
    [DisallowMultipleComponent]
    public class RadiatorGlow : MonoBehaviour
    {
        private const float ShipSearchInterval = 1f;
        private const float MinChange = 0.001f;

        [Header("Material")]
        [Tooltip("The material used by the glowing slats. Set its emission to the look you want at full thrust.")]
        [SerializeField] private Material _glowMaterial;
        [Tooltip("Emission colour property of the shader. _EmissiveColor for HDRP/Lit; use the reference name for a Shader Graph.")]
        [SerializeField] private string _emissionProperty = "_EmissiveColor";

        [Header("Timing (seconds)")]
        [Tooltip("Time from cold to full glow while the main engines push.")]
        [Min(0f)] [SerializeField] private float _heatUpTime = 5f;
        [Tooltip("Time from full glow to cold after the engines stop.")]
        [Min(0f)] [SerializeField] private float _coolDownTime = 15f;
        [Tooltip("Time to go from full glow to Flank glow, and back.")]
        [Min(0f)] [SerializeField] private float _flankTime = 3f;

        [Header("Brightness (x material emission)")]
        [Min(0f)] [SerializeField] private float _coldBrightness = 0f;
        [Min(0f)] [SerializeField] private float _fullBrightness = 1f;
        [Min(0f)] [SerializeField] private float _flankBrightness = 2f;

        [Header("Tint (multiplies the emission colour, white = unchanged)")]
        [SerializeField] private Color _coldTint = Color.white;
        [SerializeField] private Color _fullTint = Color.white;
        [SerializeField] private Color _flankTint = Color.white;

        private struct Slot
        {
            public Renderer Renderer;
            public int Index;
        }

        private readonly List<Slot> _slots = new List<Slot>();
        private MaterialPropertyBlock _block;
        private int _propertyId;
        private Vector4 _baseEmission;

        private ShipController _ship;
        private IThrustController _thrust;
        private float _nextShipSearch;

        private float _heat;            // 0 cold .. 1 full
        private float _flank;           // 0 full .. 1 Flank
        private float _shownHeat;
        private float _shownFlank;

        private void Start()
        {
            if (!Setup())
            {
                enabled = false;
                return;
            }
            Apply();                    // start cold, also in the fleet editor
        }

        private void Update()
        {
            if (!NetworkClient.active) return;
            if (!FindShip()) return;

            bool thrusting = !_ship.DrivesDisabled && !_ship.IsEliminated
                             && (_thrust.LateralThrust & Sides.Forward) != 0;
            bool boosted = thrusting && (_thrust.Overdrive || _thrust.AfterburnerEffect);

            _heat = Step(_heat, thrusting ? 1f : 0f, thrusting ? _heatUpTime : _coolDownTime);
            _flank = Step(_flank, boosted ? 1f : 0f, _flankTime);

            bool atRest = _heat == 0f || _heat == 1f;
            bool flankAtRest = _flank == 0f || _flank == 1f;
            if (Changed(_heat, _shownHeat, atRest) || Changed(_flank, _shownFlank, flankAtRest))
                Apply();
        }

        private bool Setup()
        {
            if (_glowMaterial == null)
            {
                Debug.LogError($"{RadiatorGlowEntry.LogTag} {name}: Glow Material is not set.", this);
                return false;
            }
            if (!_glowMaterial.HasProperty(_emissionProperty))
            {
                Debug.LogError($"{RadiatorGlowEntry.LogTag} {name}: material {_glowMaterial.name} has no property {_emissionProperty}.", this);
                return false;
            }

            _propertyId = Shader.PropertyToID(_emissionProperty);
            _baseEmission = _glowMaterial.GetVector(_propertyId);
            _block = new MaterialPropertyBlock();

            foreach (Renderer r in GetComponentsInChildren<Renderer>(true))
            {
                Material[] mats = r.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (IsGlowMaterial(mats[i]))
                        _slots.Add(new Slot { Renderer = r, Index = i });
                }
            }

            if (_slots.Count == 0)
            {
                Debug.LogError($"{RadiatorGlowEntry.LogTag} {name}: no child renderer uses material {_glowMaterial.name}.", this);
                return false;
            }
            return true;
        }

        // Vanilla hull segments and LODGroupSharedMaterial replace materials with copies at runtime. The copies keep
        // the name, sometimes with " (Instance)" or " (LODGroupShared)" added, so compare by name as vanilla does.
        private bool IsGlowMaterial(Material mat)
        {
            if (mat == null) return false;
            if (mat == _glowMaterial) return true;
            string wanted = _glowMaterial.name;
            return mat.name == wanted || mat.name.StartsWith(wanted + " (Instance)") || mat.name.StartsWith(wanted + " (LODGroupShared)");
        }

        private bool FindShip()
        {
            if (_ship != null) return true;
            if (Time.time < _nextShipSearch) return false;
            _nextShipSearch = Time.time + ShipSearchInterval;

            _ship = GetComponentInParent<ShipController>();
            _thrust = _ship;
            return _ship != null;
        }

        private static float Step(float value, float target, float time)
        {
            return time <= 0f ? target : Mathf.MoveTowards(value, target, Time.deltaTime / time);
        }

        private static bool Changed(float value, float shown, bool atRest)
        {
            return atRest ? value != shown : Mathf.Abs(value - shown) >= MinChange;
        }

        private void Apply()
        {
            _shownHeat = _heat;
            _shownFlank = _flank;

            Color hot = Color.Lerp(_fullTint.linear * _fullBrightness, _flankTint.linear * _flankBrightness, _flank);
            Color c = Color.Lerp(_coldTint.linear * _coldBrightness, hot, _heat);
            Vector4 emission = new Vector4(_baseEmission.x * c.r, _baseEmission.y * c.g, _baseEmission.z * c.b, _baseEmission.w);

            // Per-slot property block: leaves the material (paint, burn, other ships) untouched.
            foreach (Slot slot in _slots)
            {
                if (slot.Renderer == null) continue;
                slot.Renderer.GetPropertyBlock(_block, slot.Index);
                _block.SetVector(_propertyId, emission);
                slot.Renderer.SetPropertyBlock(_block, slot.Index);
            }
        }
    }
}
