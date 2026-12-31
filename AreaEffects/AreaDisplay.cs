// AreaDisplay.cs - draws an EffectArea on the map like a jamming bubble.
// Client-only and purely visual: it is NOT an ActiveEWarEffect, so sensors, EWar,
// home-on-jam seekers etc. never see it. Nothing is networked; each player's machine
// builds its own copy from values it already knows. Does nothing on a dedicated server.
//
// Mirrors Game.EWar.ActiveEWarEffect.CreateDisplayArea (omnidirectional case):
//   _areaDisplay.mesh = _omnidirectionalSphereMesh;  scale = range * 2;
//   _areaRenderer.material.SetFloat("_MaxLength", range);
//   shown only if owner IsOnLocalPlayerTeam or local player IsSpectator.
//
// Put it next to EffectArea (same GameObject). References: Nebulous.dll, Mirror.dll,
// UnityEngine.CoreModule.dll

#nullable enable

using System;
using System.Reflection;
using Game;
using Game.EWar;
using Game.Units;
using Mirror;
using UnityEngine;
using Utility;
using Object = UnityEngine.Object;

namespace AreaEffects
{
    public class AreaDisplay : MonoBehaviour
    {
        public EffectArea? Area;

        [Tooltip("Bubble colour (the jamming shader's EffectColor). Can be changed while the game runs.")]
        public Color AreaColor = new Color(0.25f, 1f, 0.35f, 1f);

        [Range(0f, 1f)]
        [Tooltip("How strong the bubble looks. 1 = the same as real jamming, 0.5 = half, 0 = invisible. Real jamming is not changed. Can be changed while the game runs.")]
        public float Opacity = 0.4f;

        [Tooltip("On: same rule as jamming areas, only the owner's team and spectators see it. Off: enemies see it too, while they can see the ship.")]
        public bool HideFromEnemies = true;

        [Tooltip("Which jammer prefab to borrow the bubble look from. CommsJamming is what AGMLIB uses.")]
        public EWarPrefabCollection.EwarType BorrowFrom = EWarPrefabCollection.EwarType.CommsJamming;

        private const string JammingShaderName = "Shader Graphs/Jamming_Area";
        private static readonly int ColorId = Shader.PropertyToID("Color_67F96457"); // "EffectColor"
        private static readonly int AlphaId = Shader.PropertyToID("Vector1_752149B0"); // "Alpha", 0.4 in the game's jamming materials
        private static readonly int MaxLengthId = Shader.PropertyToID("_MaxLength");

        private GameObject? _display;
        private Renderer? _renderer;
        private MaterialPropertyBlock? _block;
        private float _appliedRadius = -1f;
        private Color _appliedColor;
        private float _appliedOpacity;
        private bool _failed;

        private void Start()
        {
            if (Area == null)
            {
                Area = GetComponent<EffectArea>();
            }
        }

        private void LateUpdate()
        {
            if (!NetworkClient.active || _failed || Area == null)
            {
                return;
            }

            bool show = Area.IsActive && Area.HasContent && VisibleToLocalPlayer();
            if (show && _display == null)
            {
                Build();
            }
            if (_display == null)
            {
                return;
            }

            if (_display.activeSelf != show)
            {
                _display.SetActive(show);
            }
            if (!show)
            {
                return;
            }

            // Not parented (parenting would inherit the ship's scale), so follow manually.
            Transform zt = Area.transform;
            _display.transform.SetPositionAndRotation(zt.position, zt.rotation);

            float radius = Area.Radius;
            if (radius != _appliedRadius || AreaColor != _appliedColor || Opacity != _appliedOpacity)
            {
                // Vanilla: sphere mesh is 1 unit across, scaled to range * 2.
                _display.transform.localScale = new Vector3(radius, radius, radius) * 2f;
                ApplyMaterialProps(radius);
                _appliedRadius = radius;
                _appliedColor = AreaColor;
                _appliedOpacity = Opacity;
            }
        }

        private void OnDisable()
        {
            if (_display != null)
            {
                _display.SetActive(false);
            }
        }

        private void OnDestroy()
        {
            if (_display != null)
            {
                Destroy(_display);
            }
        }

        // ---------- visibility (same rule as ActiveEWarEffect.CreateDisplayArea) ----------

        private bool VisibleToLocalPlayer()
        {
            ShipController? owner = Area!.OwnController;
            if (!HideFromEnemies)
            {
                // Enemies see it only while they see the ship: in the fog of war the bubble would give its position away.
                // IsVisible is always true for the own team and for spectators.
                return owner == null || owner.IsVisible;
            }
            if (owner == null || owner.OwnedBy == null)
            {
                return false;
            }
            if (owner.OwnedBy.IsOnLocalPlayerTeam)
            {
                return true;
            }
            SkirmishGameManager gm = SkirmishGameManager.Instance;
            return gm != null && gm.LocalPlayer != null && gm.LocalPlayer.IsSpectator;
        }

        // ---------- building the visual ----------

        private void Build()
        {
            _block = new MaterialPropertyBlock();
            _display = BuildFromEwarPrefab() ?? BuildFallbackSphere();
            if (_display == null)
            {
                Debug.LogWarning("[AreaDisplay] Could not find the jamming area look; zone will not be drawn.");
                _failed = true;
                return;
            }
            _appliedRadius = -1f; // force scale + material props on next LateUpdate
        }

        private void ApplyMaterialProps(float radius)
        {
            if (_renderer == null || _block == null)
            {
                return;
            }
            _renderer.GetPropertyBlock(_block);
            _block.SetColor(ColorId, AreaColor);
            _block.SetFloat(MaxLengthId, radius);
            // Only in this renderer's property block: the material itself is shared with the real jamming areas.
            Material material = _renderer.sharedMaterial;
            if (material != null && material.HasProperty(AlphaId))
            {
                _block.SetFloat(AlphaId, material.GetFloat(AlphaId) * Mathf.Clamp01(Opacity));
            }
            _renderer.SetPropertyBlock(_block);
        }

        // Copy only the sphere mesh, material and layer the jammer uses for its area
        // (never instantiate the prefab itself: it carries the network/EWar components).
        private GameObject? BuildFromEwarPrefab()
        {
            EWarPrefabCollection collection = SingletonMonobehaviour<EWarPrefabCollection>.Instance;
            if (collection == null)
            {
                return null;
            }
            Component prefab = collection.GetPrefab(BorrowFrom);
            if (prefab == null)
            {
                return null;
            }
            ActiveEWarEffect effect = prefab.GetComponentInChildren<ActiveEWarEffect>(true);
            if (effect == null)
            {
                return null;
            }

            Mesh? sphere = GetPrivateField<Mesh>(effect, "_omnidirectionalSphereMesh");
            MeshFilter? areaFilter = GetPrivateField<MeshFilter>(effect, "_areaDisplay");
            Renderer? areaRenderer = GetPrivateField<Renderer>(effect, "_areaRenderer");
            if (areaRenderer == null && areaFilter != null)
            {
                areaRenderer = areaFilter.GetComponent<Renderer>();
            }
            if (sphere == null || areaRenderer == null)
            {
                Debug.LogWarning($"[AreaDisplay] EWar prefab fields not found (mesh={sphere != null}, renderer={areaRenderer != null}); using fallback.");
                return null;
            }

            GameObject go = new GameObject("AreaDisplay");
            go.layer = ((Component)areaRenderer).gameObject.layer;
            go.AddComponent<MeshFilter>().sharedMesh = sphere;
            MeshRenderer r = go.AddComponent<MeshRenderer>();
            r.sharedMaterials = areaRenderer.sharedMaterials;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            _renderer = r;
            return go;
        }

        // Fallback: Unity sphere (also 1 unit across) + the game's jamming-area shader by name.
        private GameObject? BuildFallbackSphere()
        {
            Shader shader = Shader.Find(JammingShaderName);
            if (shader == null)
            {
                return null;
            }
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            go.name = "AreaDisplay";
            Object.Destroy(go.GetComponent<Collider>()); // must not interfere with physics or OverlapSphere
            MeshRenderer r = go.GetComponent<MeshRenderer>();
            r.sharedMaterial = new Material(shader);
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            _renderer = r;
            Debug.Log("[AreaDisplay] Using fallback sphere (layer not matched to the game's map layer).");
            return go;
        }

        private static T? GetPrivateField<T>(object instance, string name) where T : class
        {
            for (Type? t = instance.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo? field = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    return field.GetValue(instance) as T;
                }
            }
            return null;
        }
    }
}
