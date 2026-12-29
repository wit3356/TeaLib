// HullPartSplitTool - "Split objects into parts" on the HullBreakup component (Unity Editor only, not in the game DLL).
//
// For every object in Split Into Parts (for example one object holding all nozzles) it makes one object per separate
// part and adds each to Also Moves of the nearest piece. The new meshes are saved in an asset file.
// The FBX is not changed. The old object stays in the prefab, switched off. Running it again replaces the parts.
//
// The parts keep the pivot, UV maps, materials and components of the old object, so they look exactly the same.

#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace AndrakeHullBreakup
{
    public partial class HullBreakup
    {
        private const string PartSuffix = "_splitpart";

        [ContextMenu("Split objects into parts")]
        private void SplitParts()
        {
            if (Application.isPlaying || EditorUtility.IsPersistent(this))
            {
                Fail("Open the hull prefab (double-click it) and run this there, not in Play mode.");
                return;
            }
            List<MeshFilter> sources = _splitIntoParts.Where(x => x != null && x.sharedMesh != null && x.GetComponent<MeshRenderer>() != null).Distinct().ToList();
            if (sources.Count == 0)
            {
                Fail("Put the objects to split (the nozzles) into Split Into Parts first.");
                return;
            }
            foreach (MeshFilter source in sources)
            {
                if (source.sharedMesh.isReadable) continue;
                Fail($"Tick Read/Write Enabled in the import settings of {source.sharedMesh.name}, then run this again.");
                return;
            }

            string path = SavePath("_SplitParts");
            if (path == null) return;
            path = AssetDatabase.GenerateUniqueAssetPath(path);     // parts split earlier may still use the old file

            bool fileMade = false;
            int total = 0;
            foreach (MeshFilter source in sources)
            {
                RemoveOldParts(source);
                List<GameObject> parts = SplitOne(source, path, ref fileMade);
                total += parts.Count;
                if (parts.Count == 0) continue;
                ReplaceInLodGroups(source, parts);
                AddToNearestPieces(source.transform, parts);
                source.gameObject.SetActive(false);
                WarnAboutReferences(source);
            }

            AssetDatabase.SaveAssets();
            EditorUtility.SetDirty(this);
            EditorSceneManager.MarkSceneDirty(gameObject.scene);
            EditorUtility.DisplayDialog("Hull Breakup", _pieces.Length > 0
                ? $"{total} parts made and added to Also Moves of the nearest pieces. Save the prefab."
                : $"{total} parts made. There are no pieces yet: run Make pieces from colliders, then this again.", "OK");
        }

        private static string PartName(MeshFilter source)
        {
            return source.name + PartSuffix;
        }

        private static void RemoveOldParts(MeshFilter source)
        {
            Transform parent = source.transform.parent;
            if (parent == null) return;
            for (int i = parent.childCount - 1; i >= 0; i--)
                if (parent.GetChild(i).name.StartsWith(PartName(source))) DestroyImmediate(parent.GetChild(i).gameObject);
        }

        private List<GameObject> SplitOne(MeshFilter source, string path, ref bool fileMade)
        {
            List<GameObject> made = new List<GameObject>();
            Mesh mesh = source.sharedMesh;
            List<int> triangles = new List<int>();
            List<int> slots = new List<int>();          // material slot of each triangle
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                int[] indices = mesh.GetTriangles(s);
                triangles.AddRange(indices);
                for (int t = 0; t < indices.Length / 3; t++) slots.Add(s);
            }

            float weld = Mathf.Max(mesh.bounds.size.magnitude * 0.00001f, 0.0000001f);
            int[] partOf = MeshPartFinder.Find(mesh.vertices, triangles.ToArray(), weld, out int count);
            if (count < 2)
            {
                Debug.LogWarning($"{HullBreakupEntry.LogTag} {source.name} is one connected part, nothing to split.", source);
                return made;
            }

            Material[] materials = source.GetComponent<MeshRenderer>().sharedMaterials;
            for (int part = 0; part < count; part++)
            {
                Mesh partMesh = PartMesh(mesh, triangles, slots, partOf, part, out List<int> usedSlots);
                partMesh.name = $"{PartName(source)}{part + 1:00}";
                if (fileMade) AssetDatabase.AddObjectToAsset(partMesh, path);
                else AssetDatabase.CreateAsset(partMesh, path);
                fileMade = true;

                // A copy of the old object keeps renderer settings and helper components (fog of war hiding).
                GameObject copy = Instantiate(source.gameObject, source.transform.parent);
                copy.name = partMesh.name;
                copy.SetActive(true);
                for (int i = copy.transform.childCount - 1; i >= 0; i--) DestroyImmediate(copy.transform.GetChild(i).gameObject);
                copy.GetComponent<MeshFilter>().sharedMesh = partMesh;
                copy.GetComponent<MeshRenderer>().sharedMaterials = usedSlots.Select(s => s < materials.Length ? materials[s] : null).ToArray();
                if (copy.GetComponent<Collider>() != null)
                    Debug.LogWarning($"{HullBreakupEntry.LogTag} {copy.name} was copied with a collider. Remove it if you don't want one per part.", copy);
                made.Add(copy);
            }
            if (source.transform.childCount > 0)
                Debug.LogWarning($"{HullBreakupEntry.LogTag} {source.name} has child objects. They are switched off with it, move them out if you need them.", source);
            return made;
        }

        private static Mesh PartMesh(Mesh mesh, List<int> triangles, List<int> slots, int[] partOf, int part, out List<int> usedSlots)
        {
            Dictionary<int, int> newIndex = new Dictionary<int, int>();
            List<int> oldIndex = new List<int>();
            SortedDictionary<int, List<int>> bySlot = new SortedDictionary<int, List<int>>();
            for (int t = 0; t < partOf.Length; t++)
            {
                if (partOf[t] != part) continue;
                if (!bySlot.TryGetValue(slots[t], out List<int> list)) bySlot.Add(slots[t], list = new List<int>());
                for (int k = 0; k < 3; k++)
                {
                    int old = triangles[t * 3 + k];
                    if (!newIndex.TryGetValue(old, out int index))
                    {
                        index = oldIndex.Count;
                        newIndex.Add(old, index);
                        oldIndex.Add(old);
                    }
                    list.Add(index);
                }
            }

            Mesh result = new Mesh { indexFormat = mesh.indexFormat };
            result.SetVertices(Pick(mesh.vertices, oldIndex));
            if (mesh.normals.Length > 0) result.SetNormals(Pick(mesh.normals, oldIndex));
            if (mesh.tangents.Length > 0) result.SetTangents(Pick(mesh.tangents, oldIndex));
            if (mesh.colors.Length > 0) result.SetColors(Pick(mesh.colors, oldIndex));
            for (int channel = 0; channel < 8; channel++)
            {
                List<Vector4> uvs = new List<Vector4>();
                mesh.GetUVs(channel, uvs);
                if (uvs.Count == 0) continue;
                if (mesh.GetVertexAttributeDimension(UnityEngine.Rendering.VertexAttribute.TexCoord0 + channel) == 2)
                    result.SetUVs(channel, Pick(uvs, oldIndex).ConvertAll(v => new Vector2(v.x, v.y)));
                else
                    result.SetUVs(channel, Pick(uvs, oldIndex));
            }

            usedSlots = bySlot.Keys.ToList();
            result.subMeshCount = usedSlots.Count;
            for (int i = 0; i < usedSlots.Count; i++) result.SetTriangles(bySlot[usedSlots[i]], i);
            result.RecalculateBounds();
            return result;
        }

        private static List<T> Pick<T>(IList<T> values, List<int> indices)
        {
            List<T> result = new List<T>(indices.Count);
            foreach (int i in indices) result.Add(values[i]);
            return result;
        }

        private void AddToNearestPieces(Transform source, List<GameObject> parts)
        {
            List<Bounds> bounds = new List<Bounds>();
            foreach (Piece piece in _pieces)
            {
                if (piece.Root == null) return;
                piece.AlsoMoves = piece.AlsoMoves.Where(x => x != null && x != source).ToArray();   // also drops removed parts
                bounds.Add(HullBounds(piece.Root));
            }
            if (bounds.Count == 0) return;
            foreach (GameObject part in parts)
            {
                Piece piece = _pieces[NearestPiece(bounds, HullBounds(part.transform).center)];
                piece.AlsoMoves = piece.AlsoMoves.Concat(new[] { part.transform }).ToArray();
                Debug.Log($"{HullBreakupEntry.LogTag} {part.name} moves with {piece.Root.name}.", part);
            }
            PackPieces();
        }

        // The parts take the place of the old renderer in every LOD level that used it.
        private void ReplaceInLodGroups(MeshFilter source, List<GameObject> parts)
        {
            Renderer old = source.GetComponent<MeshRenderer>();
            foreach (LODGroup group in GetComponentsInChildren<LODGroup>(true))
            {
                LOD[] lods = group.GetLODs();
                bool changed = false;
                for (int i = 0; i < lods.Length; i++)
                {
                    // Also true for the switched off object of an earlier run, whose parts are gone by now.
                    if (!lods[i].renderers.Contains(old)) continue;
                    lods[i].renderers = lods[i].renderers.Where(r => r != null)
                        .Concat(parts.Select(p => (Renderer)p.GetComponent<MeshRenderer>())).ToArray();
                    changed = true;
                }
                if (changed) group.SetLODs(lods);
            }
        }

        private void WarnAboutReferences(MeshFilter source)
        {
            Object[] targets = { source.gameObject, source.transform, source, source.GetComponent<MeshRenderer>() };
            foreach (MonoBehaviour script in GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (script == null || script == this || script.gameObject == source.gameObject) continue;
                SerializedProperty property = new SerializedObject(script).GetIterator();
                while (property.Next(true))
                {
                    if (property.propertyType != SerializedPropertyType.ObjectReference || !targets.Contains(property.objectReferenceValue)
                        || property.objectReferenceValue == null || property.name == "m_GameObject") continue;
                    Debug.LogWarning($"{HullBreakupEntry.LogTag} {script.GetType().Name} on {script.name} still points to the old {source.name} ({property.propertyPath}). Point it at the parts.", script);
                }
            }
        }
    }
}
#endif
