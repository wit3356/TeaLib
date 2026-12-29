using System.Collections.Generic;
using UnityEngine;

namespace CustomEwarComponent
{
    /// <summary>
    /// Display-only helper added at runtime to a jamming effect on players' machines.
    /// Recolours the tactical-map area with a MaterialPropertyBlock (the material is untouched)
    /// and clears the override when the effect is returned to the pool, so the next jammer that
    /// reuses the effect - including vanilla ones - gets its normal colour.
    /// Added once per pooled effect and kept; never added in a prefab.
    /// </summary>
    public class JammerMapTint : MonoBehaviour
    {
        // "EffectColor" in the game's "Shader Graphs/Jamming_Area" shader (Shader Graph generated name).
        private static readonly int ColorId = Shader.PropertyToID("Color_67F96457");

        private static bool _loggedNoRenderers;

        private Renderer[] _renderers;
        private MaterialPropertyBlock _block;

        public void Apply(Color color)
        {
            if (_renderers == null)
            {
                var found = new List<Renderer>();
                foreach (Renderer r in GetComponentsInChildren<Renderer>(true))
                {
                    if (r.sharedMaterial != null && r.sharedMaterial.HasProperty(ColorId))
                        found.Add(r);
                }
                _renderers = found.ToArray();

                if (_renderers.Length == 0 && !_loggedNoRenderers)
                {
                    _loggedNoRenderers = true;
                    Debug.LogWarning($"[CustomEwarComponent] Map tint: no renderer with shader property 'Color_67F96457' on '{name}' (shader changed?) - tint skipped, vanilla colour used.");
                }
            }

            if (_block == null)
                _block = new MaterialPropertyBlock();

            foreach (Renderer r in _renderers)
            {
                if (r == null)
                    continue;
                r.GetPropertyBlock(_block);
                _block.SetColor(ColorId, color);
                r.SetPropertyBlock(_block);
            }
        }

        /// <summary>Removes the override (vanilla colour again). Safe to call any time.</summary>
        public void Clear()
        {
            if (_renderers == null)
                return;
            foreach (Renderer r in _renderers)
            {
                if (r != null)
                    r.SetPropertyBlock(null);
            }
        }

        // The effect was returned to the pool (CompleteRepool -> SetActive(false)).
        private void OnDisable() => Clear();
    }
}
