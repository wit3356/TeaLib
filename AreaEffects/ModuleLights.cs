// ModuleLights.cs - glowing materials, lamps, flashing-light VFX and animations of a module that stop when the module
// stops working.
//
// Works on any hull component (command relay, repair module, ...). The lights are on while the module does its work and
// go out when it is destroyed, damaged below its working threshold, without power, or its ship is eliminated.
//
// Fog of war: vanilla hides only what carries one of its Dynamic Visible scripts, so a plain lamp or effect of an enemy
// ship would shine through and show where the ship is. The Switch Off objects therefore also go off while the player
// can't see the ship; they need no Dynamic Visible script of their own.
//
// Vanilla's own EmissionOutageEffect is only triggered by a hull (all drives or all reactors out), never by one module,
// so this does the same job per module. Only visuals: skipped on a dedicated server.
//
// Glow colours are changed per renderer (MaterialPropertyBlock), so the material asset and other modules using the same
// material are never touched. In the fleet editor the lights are always on.

#nullable enable

using System.Collections.Generic;
using Game;
using Game.Units;
using Mirror;
using Ships;
using UnityEngine;

namespace CommandRelays
{
    public class ModuleLights : MonoBehaviour
    {
        private const float CheckInterval = 0.2f;
        private const float StartGrace = 30f; // until the first power check of a battle an undamaged module counts as "not working"

        // HDRP Lit / Unlit, and the colour of vanilla's "Shader Graphs/Flashing_Light" (material Flashing Red Light).
        private static readonly string[] ColorNames = { "_EmissiveColor", "_UnlitColor", "Color_ECDCFC78" };
        private static readonly int[] ColorIds = System.Array.ConvertAll(ColorNames, Shader.PropertyToID);

        [Header("Glowing materials")]
        [Tooltip("Drag the glowing materials here. Every mesh of this module that uses one of them is found automatically. Their normal colour is the 'on' colour.")]
        [SerializeField]
        private Material[] _glowMaterials = new Material[0];

        [Tooltip("Glow colour while the module is not working. Black = off.")]
        [ColorUsage(false, true)]
        [SerializeField]
        private Color _outageColor = Color.black;

        [Tooltip("Seconds to fade between on and off. 0 = at once.")]
        [Min(0f)]
        [SerializeField]
        private float _fadeTime = 1f;

        [Header("Flashing lights, VFX, lamps")]
        [Tooltip("Objects that are switched off while the module is not working, and while the player can't see the ship: Visual Effects, particle systems, Light components. Use child objects, not the object that holds the module. They need no Dynamic Visible script.")]
        [SerializeField]
        private GameObject[] _switchOff = new GameObject[0];

        [Header("Animations")]
        [Tooltip("Animators that follow the module, e.g. a spinning dish. They slow down to a stop where they are, and speed up again when the module works. Only for looks: don't use it for parts that carry weapons or colliders.")]
        [SerializeField]
        private Animator[] _animators = new Animator[0];

        [Tooltip("Seconds for an animation to slow down to a stop or get back to speed. 0 = at once.")]
        [Min(0f)]
        [SerializeField]
        private float _animationStopTime = 2f;

        [Tooltip("Optional. Name of a bool parameter in the Animator Controllers. If filled in, the animations are not stopped; the bool is set to true while the module works and false while it doesn't, so you can play your own 'disabled' animation. Give the bool a default of true.")]
        [SerializeField]
        private string _workingParameter = "";

        private class Glow
        {
            public Renderer Renderer = null!;
            public int MaterialIndex;
            public readonly List<KeyValuePair<int, Color>> OnColors = new List<KeyValuePair<int, Color>>();
        }

        private readonly List<Glow> _glows = new List<Glow>();
        private readonly List<GameObject> _switched = new List<GameObject>(); // the usable entries of _switchOff
        private MaterialPropertyBlock? _block;
        private HullComponent? _module;
        private ShipController? _controller;
        private bool _inBattle;
        private bool _on = true;
        private bool _shown = true; // Switch Off objects: on, and the player can see the ship
        private bool _hasWorked;
        private float _level = 1f; // 1 = on colour, 0 = outage colour
        private float[] _animatorSpeeds = new float[0]; // speeds set in the prefab
        private bool?[] _animatorBools = new bool?[0]; // last value given to the bool parameter, null = none yet
        private float _animationLevel = 1f; // 1 = full speed, 0 = stopped
        private float _startTime;
        private float _nextCheck;

        private void Start()
        {
            _inBattle = SkirmishGameManager.Instance != null;
            _module = GetComponentInParent<HullComponent>();
            if (!_inBattle || !NetworkClient.active || _module == null)
            {
                enabled = false; // fleet editor: stay lit; dedicated server: nothing to see
                return;
            }
            _controller = transform.root.GetComponent<ShipController>();
            _block = new MaterialPropertyBlock();
            _startTime = Time.time;
            FindGlows();
            FindSwitched();
            _animatorSpeeds = System.Array.ConvertAll(_animators, animator => animator != null ? animator.speed : 1f);
            _animatorBools = new bool?[_animators.Length];
        }

        private void FindSwitched()
        {
            foreach (GameObject go in _switchOff)
            {
                if (go == null)
                {
                    continue;
                }
                // Switching off the module or this script would be for good: nothing would be left to switch it on again.
                if (transform.IsChildOf(go.transform) || _module!.transform.IsChildOf(go.transform))
                {
                    Debug.LogWarning($"[ModuleLights] {_module!.name}: '{go.name}' in Switch Off holds the module itself and is ignored. Put the lamps on a child object and use that.");
                    continue;
                }
                _switched.Add(go);
            }
        }

        private void FindGlows()
        {
            foreach (Renderer renderer in _module!.GetComponentsInChildren<Renderer>(true))
            {
                Material[] materials = renderer.sharedMaterials;
                for (int i = 0; i < materials.Length; i++)
                {
                    if (materials[i] == null || !IsGlowMaterial(materials[i]))
                    {
                        continue;
                    }
                    Glow glow = new Glow { Renderer = renderer, MaterialIndex = i };
                    foreach (int id in ColorIds)
                    {
                        if (materials[i].HasProperty(id))
                        {
                            glow.OnColors.Add(new KeyValuePair<int, Color>(id, materials[i].GetColor(id)));
                        }
                    }
                    if (glow.OnColors.Count > 0)
                    {
                        _glows.Add(glow);
                    }
                }
            }
            if (_glowMaterials.Length > 0 && _glows.Count == 0)
            {
                Debug.LogWarning($"[ModuleLights] {_module.name}: no mesh of this module uses the glowing materials, or they have no emission colour.");
            }
        }

        // The game swaps materials for copies named "<name> (LODGroupShared)" or "<name> (Instance)".
        private bool IsGlowMaterial(Material used)
        {
            foreach (Material glow in _glowMaterials)
            {
                if (glow != null && (used == glow || used.name == glow.name || used.name.StartsWith(glow.name + " (")))
                {
                    return true;
                }
            }
            return false;
        }

        private void Update()
        {
            if (Time.time >= _nextCheck)
            {
                _nextCheck = Time.time + CheckInterval;
                bool on = _module!.IsDoingWork && (_controller == null || !_controller.IsEliminated);
                _hasWorked |= on;
                bool known = _hasWorked || !_module.IsFunctional || Time.time - _startTime >= StartGrace;
                if (known)
                {
                    _on = on;
                }
            }

            UpdateSwitched();
            if (!string.IsNullOrEmpty(_workingParameter))
            {
                UpdateAnimatorBools();
            }

            float target = _on ? 1f : 0f;
            if (_level != target)
            {
                _level = _fadeTime > 0f ? Mathf.MoveTowards(_level, target, Time.deltaTime / _fadeTime) : target;
                ApplyGlow();
            }

            if (_animationLevel != target && string.IsNullOrEmpty(_workingParameter))
            {
                _animationLevel = _animationStopTime > 0f ? Mathf.MoveTowards(_animationLevel, target, Time.deltaTime / _animationStopTime) : target;
                for (int i = 0; i < _animators.Length; i++)
                {
                    if (_animators[i] != null)
                    {
                        _animators[i].speed = _animatorSpeeds[i] * _animationLevel;
                    }
                }
            }
        }

        private void UpdateSwitched()
        {
            bool show = _on && (_controller == null || _controller.IsVisible);
            foreach (GameObject go in _switched)
            {
                // On: only once, so an object that blinks by an animation of its own is left alone.
                // Off: checked every time, because a Dynamic Visible Hierarchy on the object would switch it on again as
                // soon as the ship comes into sight.
                if (go != null && (show ? !_shown : go.activeSelf))
                {
                    go.SetActive(show);
                }
            }
            _shown = show;
        }

        private void UpdateAnimatorBools()
        {
            for (int i = 0; i < _animators.Length; i++)
            {
                Animator animator = _animators[i];
                if (animator == null || !animator.isActiveAndEnabled)
                {
                    _animatorBools[i] = null; // can't be set now, and an Animator forgets its parameters while it is disabled
                }
                else if (_animatorBools[i] != _on)
                {
                    _animatorBools[i] = _on;
                    animator.SetBool(_workingParameter, _on);
                }
            }
        }

        private void ApplyGlow()
        {
            foreach (Glow glow in _glows)
            {
                if (glow.Renderer == null)
                {
                    continue;
                }
                if (_level >= 1f)
                {
                    glow.Renderer.SetPropertyBlock(null, glow.MaterialIndex); // back to the material's own colour
                    continue;
                }
                _block!.Clear();
                foreach (KeyValuePair<int, Color> color in glow.OnColors)
                {
                    _block.SetColor(color.Key, Color.Lerp(_outageColor, color.Value, _level));
                }
                glow.Renderer.SetPropertyBlock(_block, glow.MaterialIndex);
            }
        }
    }
}
