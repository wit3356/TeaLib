// TacMapShipMesh - the tactical map copies of one ship: hull, turrets and everything else solid under the hull object.
//
// The copies are children of the original renderers, so they move, turn and disappear with them. Objects with LOD groups
// get a LOD group of their own, so far away ships use the same cheap meshes as in the normal view.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Utility;

namespace AndrakeTacMapShips
{
    internal class TacMapShipMesh
    {
        private const int LastOpaqueQueue = 2500;
        private const string CopySuffix = " (tac map)";
        private const string BreakPieceSuffix = "_breakpiece";      // 0HullBreakup draws its pieces on the map itself

        // "Color" of the map shader (Shader Graphs/Sensors_Fresnel). A property block belongs to the renderer, so it also
        // applies when the map redraws the copies with its own material.
        private static readonly int _colorId = Shader.PropertyToID("Color_62253BF9");

        private readonly List<Renderer> _sources = new List<Renderer>();
        private readonly List<Renderer> _copies = new List<Renderer>();
        private readonly HashSet<Renderer> _inLodGroup = new HashSet<Renderer>();
        private readonly Material _material;
        private readonly MaterialPropertyBlock _properties = new MaterialPropertyBlock();
        private Color? _color;

        public TacMapShipMesh(Transform hull, Material material)
        {
            _material = material;
            Renderer[] renderers = hull.GetComponentsInChildren<Renderer>(true);
            foreach (LODGroup group in hull.GetComponentsInChildren<LODGroup>(true))
                CopyLodGroup(group);
            foreach (Renderer source in renderers)
                if (!_inLodGroup.Contains(source)) Copy(source);
        }

        // The game shows and hides ship parts with these switches (fog of war, damage, HullBreakup). LOD groups hide their
        // meshes in the fog in another way, which is covered by "visible".
        public void Refresh(bool visible, Color color)
        {
            bool recolor = _color != color;
            if (recolor)
            {
                _color = color;
                _properties.SetColor(_colorId, color);
            }
            for (int i = 0; i < _copies.Count; i++)
            {
                Renderer source = _sources[i], copy = _copies[i];
                if (copy == null) continue;                 // the part was removed
                if (recolor) copy.SetPropertyBlock(_properties);
                copy.enabled = visible && source != null && source.enabled && !source.forceRenderingOff;
            }
        }

        private void CopyLodGroup(LODGroup group)
        {
            LOD[] lods = group.GetLODs();
            Dictionary<Renderer, Renderer> copies = new Dictionary<Renderer, Renderer>();   // one renderer can be in several LODs
            for (int i = 0; i < lods.Length; i++)
            {
                List<Renderer> level = new List<Renderer>();
                foreach (Renderer source in lods[i].renderers)
                {
                    if (source == null) continue;
                    if (!copies.TryGetValue(source, out Renderer copy))
                    {
                        copy = _inLodGroup.Add(source) ? Copy(source) : null;
                        copies.Add(source, copy);
                    }
                    if (copy != null) level.Add(copy);
                }
                lods[i].renderers = level.ToArray();
            }
            if (!Array.Exists(lods, x => x.renderers.Length > 0)) return;
            LODGroup copyGroup = NewChild(group.transform, group.name).AddComponent<LODGroup>();
            copyGroup.localReferencePoint = group.localReferencePoint;
            copyGroup.size = group.size;
            copyGroup.SetLODs(lods);
        }

        private Renderer Copy(Renderer source)
        {
            if (source.gameObject.layer == SpecialLayers.TacticalOverlay || source.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return null;
            if (source.name.EndsWith(BreakPieceSuffix) || !IsSolid(source)) return null;

            Renderer copy;
            if (source is SkinnedMeshRenderer skinned)
            {
                if (skinned.sharedMesh == null) return null;
                SkinnedMeshRenderer skinnedCopy = NewChild(source.transform, source.name).AddComponent<SkinnedMeshRenderer>();
                skinnedCopy.sharedMesh = skinned.sharedMesh;
                skinnedCopy.bones = skinned.bones;
                skinnedCopy.rootBone = skinned.rootBone;
                skinnedCopy.localBounds = skinned.localBounds;
                skinnedCopy.sharedMaterials = MapMaterials(skinned.sharedMesh);
                copy = skinnedCopy;
            }
            else
            {
                MeshFilter filter = source is MeshRenderer ? source.GetComponent<MeshFilter>() : null;
                if (filter == null || filter.sharedMesh == null) return null;
                GameObject child = NewChild(source.transform, source.name);
                child.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                copy = child.AddComponent<MeshRenderer>();
                copy.sharedMaterials = MapMaterials(filter.sharedMesh);
            }
            copy.shadowCastingMode = ShadowCastingMode.Off;
            copy.receiveShadows = false;
            _sources.Add(source);
            _copies.Add(copy);
            return copy;
        }

        // Glass, glows, name plates and other see-through parts are left out.
        private static bool IsSolid(Renderer source)
        {
            foreach (Material material in source.sharedMaterials)
                if (material != null && material.renderQueue <= LastOpaqueQueue) return true;
            return false;
        }

        private Material[] MapMaterials(Mesh mesh)
        {
            Material[] materials = new Material[mesh.subMeshCount];
            for (int i = 0; i < materials.Length; i++) materials[i] = _material;
            return materials;
        }

        private static GameObject NewChild(Transform parent, string name)
        {
            GameObject child = new GameObject(name + CopySuffix);
            child.layer = SpecialLayers.TacticalOverlay;
            child.transform.SetParent(parent, false);
            return child;
        }
    }
}
