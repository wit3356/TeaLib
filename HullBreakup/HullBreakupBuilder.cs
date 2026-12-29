// HullBreakupBuilder - "Make pieces from colliders" on the HullBreakup component (Unity Editor only, not in the game DLL).
//
// Reads the armor zones of the hull and makes one hidden piece per armor MeshCollider, or per Collider Group,
// with its own mesh:
//   Cut Hull Mesh on    the part of the segment's visible meshes that is nearest to that collider (HullMeshCutter)
//   Cut Hull Mesh off   the outside faces of the collider itself, with the UVs the collider mesh already has
// The inside gets the Inside Material:
//   Cut Hull Mesh on    the openings of the cut hull are closed (HullPieceCloser), the collider faces are not shown
//   Cut Hull Mesh off   the collider faces that touch or lie inside another collider
// A collider that covers two separate blocks gives a piece for each block, unless it is in a Collider Group.
// Max Piece Size above 0: pieces that are too long are broken into smaller ones (HullPieceBreaker).
// Everything is saved in the folder ShipBreak next to the ship prefab.
// The FBX, the hull and the colliders are not changed. The pieces sit under the hull segment, so vanilla gives them the
// same painted / burnt material as the hull. Running it again replaces the pieces; Also Moves, Mounts and
// objects added to Intact Hull by hand are kept.

#if UNITY_EDITOR
using System.Collections.Generic;
using System.Reflection;
using Ships;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
#if !UNITY_2021_2_OR_NEWER
using UnityEditor.Experimental.SceneManagement;     // PrefabStageUtility in Unity 2020.3
#endif

namespace AndrakeHullBreakup
{
    public partial class HullBreakup
    {
        private const string PieceSuffix = "_breakpiece";
        private const string SaveFolder = "ShipBreak";
        private const int ManyPieces = 100;

        private class Source
        {
            public MeshCollider Collider;
            public HullSegmentBasic Segment;
            public List<HullPieceSplitter.Vertex> Triangles;
            public HullPieceSplitter.Shape Shape;
            public readonly List<Part> Hull = new List<Part>();    // what this piece shows on the outside
        }

        // One piece: a single collider or a Collider Group.
        private class Group
        {
            public string Name;
            public HullSegmentBasic Segment;
            public readonly List<Source> Members = new List<Source>();
        }

        private class Part
        {
            public Material Material;
            public List<HullPieceSplitter.Vertex> Triangles = new List<HullPieceSplitter.Vertex>();
        }

        [ContextMenu("Make pieces from colliders")]
        private void MakePieces()
        {
            if (Application.isPlaying || EditorUtility.IsPersistent(this))
            {
                Fail("Open the hull prefab (double-click it) and run this there, not in Play mode.");
                return;
            }
            BaseHull hull = GetComponent<BaseHull>();
            List<Source> sources = hull == null ? null : ReadColliders(hull);
            if (sources == null || sources.Count == 0)
            {
                Fail("No armor MeshColliders found. This needs a hull with Armor Zones filled in (see the Console).");
                return;
            }

            List<HullSegmentBasic> usedSegments = new List<HullSegmentBasic>();
            foreach (Source source in sources)
                if (!usedSegments.Contains(source.Segment)) usedSegments.Add(source.Segment);
            // Objects in Intact Hull that are no hull segments were added by hand: switched off at the break, not cut.
            List<GameObject> extras = new List<GameObject>();
            foreach (GameObject intact in _intactHull)
                if (intact != null && !extras.Contains(intact) && !usedSegments.Exists(x => x.gameObject == intact)) extras.Add(intact);

            if (_cutHullMesh)
            {
                foreach (HullSegmentBasic segment in usedSegments)
                    if (!CutSegment(segment, sources.FindAll(x => x.Segment == segment), extras)) return;
            }

            string path = SavePath("_BreakPieces");
            if (path == null) return;

            if (_insideMaterial == null) _insideMaterial = MakeInsideMaterial(path);
            else MoveInsideMaterial(path);
            string assetName = System.IO.Path.GetFileNameWithoutExtension(path);
            Dictionary<string, Piece> settings = new Dictionary<string, Piece>();   // kept for pieces with the same name
            foreach (Piece old in _pieces)
                if (old.Root != null) settings[old.Root.name] = old;
            foreach (Transform child in GetComponentsInChildren<Transform>(true))
                if (child != null && (child.name.EndsWith(PieceSuffix) || IsMisnamedPiece(child, assetName))) DestroyImmediate(child.gameObject);

            // Vanilla fills an empty Primary Mesh with the biggest mesh it finds. Let it pick now, before the pieces exist.
            foreach (HullSegmentBasic segment in usedSegments)
            {
                segment.GetSegmentBounds();
                EditorUtility.SetDirty(segment);
            }

            AssetDatabase.DeleteAsset(path);
            List<Piece> pieces = new List<Piece>();
            List<Group> groups = MakeGroups(sources);
            if (_cutHullMesh) JoinEmptyGroups(groups);
            bool firstMesh = true;
            for (int i = 0; i < groups.Count; i++)
            {
                Group group = groups[i];
                List<Part> parts = new List<Part>();
                Part walls = new Part { Material = _insideMaterial };
                foreach (Source source in group.Members)
                {
                    if (_cutHullMesh)
                    {
                        foreach (Part part in source.Hull) AddTo(parts, part.Material, part.Triangles);
                        continue;
                    }
                    List<HullPieceSplitter.Vertex> outside = new List<HullPieceSplitter.Vertex>(), inside = new List<HullPieceSplitter.Vertex>();
                    HullPieceSplitter.SplitGrouped(source.Triangles,
                        sources.FindAll(x => !group.Members.Contains(x)).ConvertAll(x => x.Shape),
                        group.Members.FindAll(x => x != source).ConvertAll(x => x.Shape), _touchGap, outside, inside);
                    walls.Triangles.AddRange(inside);
                    AddTo(parts, HullMaterial(source.Segment), outside);
                }
                if (_cutHullMesh) HullPieceCloser.Close(Skin(parts), walls.Triangles);
                parts.Add(walls);

                List<List<Part>> pieceParts = BreakUp(parts, group);
                List<Piece> entries = new List<Piece>();
                for (int n = 0; n < pieceParts.Count; n++)
                {
                    string pieceName = (pieceParts.Count > 1 ? $"{group.Name}_{n + 1}" : group.Name) + PieceSuffix;
                    entries.Add(MakePiece(pieceName, group, pieceParts[n], pieceParts.Count > 1, path, ref firstMesh));
                }

                List<string> oldNames = new List<string> { group.Name };        // also from before the colliders were grouped
                oldNames.AddRange(group.Members.ConvertAll(x => x.Collider.sharedMesh.name));
                List<string> found = new List<string>();
                foreach (string oldName in settings.Keys)
                    if (oldNames.Exists(x => IsPieceOf(oldName, x, groups)) || (i == 0 && oldName == assetName)) found.Add(oldName);
                foreach (string oldName in found)
                {
                    KeepSettings(settings[oldName], oldName, entries);
                    settings.Remove(oldName);
                }
                pieces.AddRange(entries);
            }

            foreach (Piece lost in settings.Values)
                if (lost.AlsoMoves.Length > 0 || lost.Mounts.Length > 0)
                    Debug.LogWarning($"{HullBreakupEntry.LogTag} A piece with Also Moves or Mounts is gone, because its group was renamed or removed. Set them again on the new pieces.", this);

            _pieces = pieces.ToArray();
            List<GameObject> intactHull = usedSegments.ConvertAll(x => x.gameObject);
            intactHull.AddRange(extras);
            _intactHull = intactHull.ToArray();
            PackPieces();
            AssetDatabase.SaveAssets();
            EditorUtility.SetDirty(this);
            EditorSceneManager.MarkSceneDirty(gameObject.scene);
            string note = pieces.Count > byte.MaxValue ? $"\n\nPushable Debris works with at most {byte.MaxValue} pieces. Raise Max Piece Size."
                : pieces.Count > ManyPieces ? "\n\nThat is a lot for one ship. Raise Max Piece Size if wrecks slow the game down." : "";
            EditorUtility.DisplayDialog("Hull Breakup", $"{pieces.Count} pieces made and saved in {path}. Save the prefab.{note}", "OK");
        }

        private static List<HullPieceSplitter.Vertex> Skin(List<Part> parts)
        {
            List<HullPieceSplitter.Vertex> skin = new List<HullPieceSplitter.Vertex>();
            foreach (Part part in parts) skin.AddRange(part.Triangles);
            return skin;
        }

        // Loose parts and Max Piece Size. The last part is the dark inside, in the result too.
        private List<List<Part>> BreakUp(List<Part> parts, Group group)
        {
            bool separate = group.Members.Count == 1;       // a Collider Group stays together, also with gaps in it
            // Below 0.5 units (5 m) one ship would get thousands of pieces.
            float maxSize = _maxPieceSize > 0f ? Mathf.Max(0.5f, _maxPieceSize) : 0f;
            return HullPieceBreaker.Break(parts.ConvertAll(x => x.Triangles).ToArray(), maxSize, separate, group.Name).ConvertAll(piece =>
            {
                List<Part> result = new List<Part>();
                for (int i = 0; i < piece.Length; i++) result.Add(new Part { Material = parts[i].Material, Triangles = piece[i] });
                return result;
            });
        }

        // The object with the mesh. broken: only a part of the colliders of its group, so it needs a collision shape of its own.
        private Piece MakePiece(string pieceName, Group group, List<Part> parts, bool broken, string path, ref bool firstMesh)
        {
            Mesh collision = broken ? MakeCollisionMesh(parts, group.Segment.transform) : null;
            Part walls = parts[parts.Count - 1];
            List<Part> hullParts = parts.GetRange(0, parts.Count - 1);
            List<HullPieceSplitter.Vertex> skin = Skin(hullParts);
            if (skin.Count == 0)
                Debug.LogWarning($"{HullBreakupEntry.LogTag} {pieceName} gets no part of the hull surface.", group.Members[0].Collider);
            if (_cutHullMesh) HullPieceCloser.AddLining(skin, walls.Triangles);

            Mesh mesh = MakeMesh(parts.FindAll(x => x.Triangles.Count > 0), group.Segment.transform);
            mesh.name = pieceName;
            if (firstMesh) AssetDatabase.CreateAsset(mesh, path);
            else AssetDatabase.AddObjectToAsset(mesh, path);
            firstMesh = false;
            if (collision != null)
            {
                collision.name = pieceName + "_collision";
                AssetDatabase.AddObjectToAsset(collision, path);
            }

            GameObject piece = new GameObject(pieceName);
            piece.layer = group.Segment.gameObject.layer;
            piece.transform.SetParent(group.Segment.transform, false);
            piece.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer pieceRenderer = piece.AddComponent<MeshRenderer>();
            pieceRenderer.sharedMaterials = parts.FindAll(x => x.Triangles.Count > 0).ConvertAll(x => x.Material).ToArray();
            pieceRenderer.enabled = false;

            Debug.Log($"{HullBreakupEntry.LogTag} {pieceName}: {group.Members.Count} collider(s), {skin.Count / 3} hull, {walls.Triangles.Count / 3} inside triangles.", piece);
            return new Piece
            {
                Root = piece.transform,
                Colliders = group.Members.ConvertAll(x => x.Collider).ToArray(),
                Collision = collision
            };
        }

        private Mesh MakeCollisionMesh(List<Part> parts, Transform segment)
        {
            List<Vector3> corners = new List<Vector3>();
            List<int> triangles = new List<int>();
            HullPieceBreaker.MakeCollision(parts.ConvertAll(x => x.Triangles).ToArray(), corners, triangles);
            Matrix4x4 toSegment = segment.worldToLocalMatrix * transform.localToWorldMatrix;
            Mesh mesh = new Mesh();
            mesh.SetVertices(corners.ConvertAll(x => toSegment.MultiplyPoint3x4(x)));
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        // True for "<name>_breakpiece" and, with Max Piece Size, "<name>_<number>_breakpiece".
        private static bool IsPieceOf(string pieceName, string name, List<Group> groups)
        {
            if (pieceName == name + PieceSuffix) return true;
            if (!pieceName.StartsWith(name + "_") || !pieceName.EndsWith(PieceSuffix)) return false;
            string number = pieceName.Substring(name.Length + 1, System.Math.Max(0, pieceName.Length - PieceSuffix.Length - name.Length - 1));
            return int.TryParse(number, out _) && !groups.Exists(x => x.Name + PieceSuffix == pieceName);
        }

        // Also Moves and Mounts of an old piece go to the new piece with the same name, otherwise to the nearest one.
        private void KeepSettings(Piece old, string oldName, List<Piece> entries)
        {
            Piece same = entries.Find(x => x.Root.name == oldName);
            List<Bounds> bounds = entries.ConvertAll(x => HullBounds(x.Root));
            foreach (Transform moves in old.AlsoMoves)
            {
                if (moves == null) continue;
                Piece entry = same ?? entries[NearestPiece(bounds, HullBounds(moves).center)];
                entry.AlsoMoves = new List<Transform>(entry.AlsoMoves) { moves }.ToArray();
            }
            foreach (HullSocket mount in old.Mounts)
            {
                if (mount == null) continue;
                Piece entry = same ?? entries[NearestPiece(bounds, transform.InverseTransformPoint(mount.transform.position))];
                entry.Mounts = new List<HullSocket>(entry.Mounts) { mount }.ToArray();
            }
        }

        // Unity calls this when the component is loaded in the editor and after every change in the Inspector.
        private void OnValidate()
        {
            if (Application.isPlaying || !PackPieces()) return;
            EditorApplication.delayCall += () =>        // so that the prefab can be saved with the new copy
            {
                if (this == null) return;
                EditorUtility.SetDirty(this);
                if (gameObject.scene.IsValid()) EditorSceneManager.MarkSceneDirty(gameObject.scene);
            };
        }

        // Copies Pieces to the lists the game can load, see _savedRoots. True if the copy was out of date.
        private bool PackPieces()
        {
            List<Transform> roots = new List<Transform>();
            List<Transform> alsoMoves = new List<Transform>();
            List<HullSocket> mounts = new List<HullSocket>();
            List<MeshCollider> colliders = new List<MeshCollider>();
            List<int> alsoMovesPiece = new List<int>(), mountsPiece = new List<int>(), collidersPiece = new List<int>();
            for (int i = 0; i < _pieces.Length; i++)
            {
                roots.Add(_pieces[i].Root);
                foreach (Transform extra in _pieces[i].AlsoMoves) { alsoMoves.Add(extra); alsoMovesPiece.Add(i); }
                foreach (HullSocket mount in _pieces[i].Mounts) { mounts.Add(mount); mountsPiece.Add(i); }
                foreach (MeshCollider collider in _pieces[i].Colliders) { colliders.Add(collider); collidersPiece.Add(i); }
            }
            bool changed = false;
            Store(ref _savedRoots, roots, ref changed);
            Store(ref _savedAlsoMoves, alsoMoves, ref changed);
            Store(ref _savedAlsoMovesPiece, alsoMovesPiece, ref changed);
            Store(ref _savedMounts, mounts, ref changed);
            Store(ref _savedMountsPiece, mountsPiece, ref changed);
            Store(ref _savedColliders, colliders, ref changed);
            Store(ref _savedCollidersPiece, collidersPiece, ref changed);
            bool anyCollision = System.Array.Exists(_pieces, x => x.Collision != null);
            Store(ref _savedCollision, anyCollision ? new List<Piece>(_pieces).ConvertAll(x => x.Collision) : new List<Mesh>(), ref changed);
            return changed;
        }

        private static void Store<T>(ref T[] saved, List<T> current, ref bool changed)
        {
            bool same = saved != null && saved.Length == current.Count;
            for (int i = 0; same && i < current.Count; i++) same = Equals(saved[i], current[i]);
            if (same) return;
            saved = current.ToArray();
            changed = true;
        }

        private List<Group> MakeGroups(List<Source> sources)
        {
            List<Group> groups = new List<Group>();
            List<Source> free = new List<Source>(sources);
            foreach (ColliderGroup wanted in _colliderGroups)
            {
                List<Source> members = free.FindAll(x => System.Array.IndexOf(wanted.Colliders, x.Collider) >= 0
                                                         || System.Array.IndexOf(wanted.Meshes, x.Collider.sharedMesh) >= 0);
                if (members.Count == 0)
                {
                    Debug.LogWarning($"{HullBreakupEntry.LogTag} Collider group '{wanted.Name}' has no armor colliders of this hull, or they are in an earlier group.", this);
                    continue;
                }
                free.RemoveAll(members.Contains);

                // A piece can use the painted material of one hull segment only.
                List<Group> perSegment = new List<Group>();
                foreach (Source member in members)
                {
                    Group group = perSegment.Find(x => x.Segment == member.Segment);
                    if (group == null)
                    {
                        string groupName = string.IsNullOrEmpty(wanted.Name) ? member.Collider.sharedMesh.name : wanted.Name;
                        if (perSegment.Count > 0) groupName += "_" + member.Segment.name;
                        perSegment.Add(group = new Group { Name = groupName, Segment = member.Segment });
                    }
                    group.Members.Add(member);
                }
                if (perSegment.Count > 1)
                    Debug.LogWarning($"{HullBreakupEntry.LogTag} Collider group '{wanted.Name}' covers {perSegment.Count} hull segments and becomes one piece per segment.", this);
                groups.AddRange(perSegment);
            }
            foreach (Source source in free)
            {
                Group group = new Group { Name = source.Collider.sharedMesh.name, Segment = source.Segment };
                group.Members.Add(source);
                groups.Add(group);
            }
            return groups;
        }

        // A collider that gets nothing of the hull would be an empty piece. It joins the nearest piece of its segment.
        private static void JoinEmptyGroups(List<Group> groups)
        {
            foreach (Group empty in groups.FindAll(x => !HasHull(x)))
            {
                Group nearest = null;
                float best = float.MaxValue;
                foreach (Group other in groups)
                {
                    if (other.Segment != empty.Segment || !HasHull(other)) continue;
                    foreach (Source a in empty.Members)
                        foreach (Source b in other.Members)
                        {
                            float distance = TriangleBounds(b).SqrDistance(TriangleBounds(a).center);
                            if (distance >= best) continue;
                            best = distance;
                            nearest = other;
                        }
                }
                if (nearest == null) continue;
                Debug.Log($"{HullBreakupEntry.LogTag} {empty.Name} covers no part of the hull surface and joins {nearest.Name}.", empty.Members[0].Collider);
                nearest.Members.AddRange(empty.Members);
                groups.Remove(empty);
            }
        }

        // From the collider's triangles (hull space). Collider.bounds comes from the physics scene, which is not kept up
        // to date for a prefab that is open for editing.
        private static Bounds TriangleBounds(Source source)
        {
            if (source.Triangles.Count == 0) return new Bounds(Vector3.zero, Vector3.zero);
            Bounds bounds = new Bounds(source.Triangles[0].Position, Vector3.zero);
            foreach (HullPieceSplitter.Vertex vertex in source.Triangles) bounds.Encapsulate(vertex.Position);
            return bounds;
        }

        private static bool HasHull(Group group)
        {
            return group.Members.Exists(x => x.Hull.Exists(y => y.Triangles.Count > 0));
        }

        private static void AddTo(List<Part> parts, Material material, List<HullPieceSplitter.Vertex> triangles)
        {
            if (triangles.Count == 0) return;
            Part part = parts.Find(x => x.Material == material);
            if (part == null) parts.Add(part = new Part { Material = material });
            part.Triangles.AddRange(triangles);
        }

        private List<Source> ReadColliders(BaseHull hull)
        {
            MethodInfo method = typeof(BaseHull).GetMethod("GetDynamicArmorZones", BindingFlags.Instance | BindingFlags.NonPublic);
            BaseHull.ArmorZone[] zones = method == null ? null : method.Invoke(hull, null) as BaseHull.ArmorZone[];
            if (zones == null) return null;

            List<Source> sources = new List<Source>();
            foreach (BaseHull.ArmorZone zone in zones)
            {
                if (zone.HullSeg == null) continue;
                Collider[] colliders = zone.GetCollidersFromSegment ? zone.HullSeg.GetSegmentColliders() : zone.Colliders;
                if (colliders == null) continue;
                foreach (Collider c in colliders)
                {
                    MeshCollider collider = c as MeshCollider;
                    if (collider == null || collider.sharedMesh == null) continue;
                    if (!collider.sharedMesh.isReadable)
                    {
                        Debug.LogError($"{HullBreakupEntry.LogTag} Tick Read/Write Enabled in the import settings of {collider.sharedMesh.name}, then run this again.", collider);
                        return null;
                    }
                    if (collider.sharedMesh.uv.Length == 0)
                        Debug.LogWarning($"{HullBreakupEntry.LogTag} {collider.sharedMesh.name} has no UVs, its outside will not show the hull texture.", collider);

                    List<HullPieceSplitter.Vertex> triangles = new List<HullPieceSplitter.Vertex>();
                    for (int s = 0; s < collider.sharedMesh.subMeshCount; s++)
                        triangles.AddRange(ReadTriangles(collider.sharedMesh, s, collider.transform));
                    sources.Add(new Source
                    {
                        Collider = collider,
                        Segment = zone.HullSeg,
                        Triangles = triangles,
                        Shape = HullPieceSplitter.MakeShape(triangles)
                    });
                }
            }
            return sources;
        }

        // Shares the visible meshes of a segment out over its colliders. False if something has to be fixed first.
        private bool CutSegment(HullSegmentBasic segment, List<Source> sources, List<GameObject> extras)
        {
            // With LOD groups only the most detailed level is used.
            HashSet<Renderer> lodRenderers = new HashSet<Renderer>(), bestLod = new HashSet<Renderer>();
            foreach (LODGroup group in GetComponentsInChildren<LODGroup>(true))
            {
                LOD[] lods = group.GetLODs();
                for (int i = 0; i < lods.Length; i++)
                {
                    lodRenderers.UnionWith(lods[i].renderers);
                    if (i == 0) bestLod.UnionWith(lods[i].renderers);
                }
            }
            List<Transform> separate = extras.ConvertAll(x => x.transform);
            foreach (Piece piece in _pieces)
                foreach (Transform moves in piece.AlsoMoves)
                    if (moves != null) separate.Add(moves);

            List<HullMeshCutter.Target> targets = sources.ConvertAll(x => new HullMeshCutter.Target(x.Triangles, x.Shape));
            int meshes = 0;
            foreach (MeshRenderer visible in segment.GetComponentsInChildren<MeshRenderer>(true))
            {
                MeshFilter filter = visible.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null || !visible.enabled || !visible.gameObject.activeInHierarchy) continue;
                if (visible.name.EndsWith(PieceSuffix) || visible.GetComponentInParent<HullSocket>() != null) continue;
                if (visible.GetComponentInParent<HullSegmentBasic>() != segment) continue;
                if (lodRenderers.Contains(visible) && !bestLod.Contains(visible)) continue;
                if (separate.Exists(x => visible.transform.IsChildOf(x))) continue;

                Mesh mesh = filter.sharedMesh;
                if (!mesh.isReadable)
                {
                    Fail($"Tick Read/Write Enabled in the import settings of {mesh.name}, then run this again.");
                    return false;
                }
                meshes++;
                Material[] materials = visible.sharedMaterials;
                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                    Material material = s < materials.Length ? materials[s] : null;
                    List<HullPieceSplitter.Vertex>[] parts = new List<HullPieceSplitter.Vertex>[sources.Count];
                    for (int i = 0; i < parts.Length; i++) parts[i] = new List<HullPieceSplitter.Vertex>();
                    HullMeshCutter.Cut(ReadTriangles(mesh, s, visible.transform), targets, parts);
                    for (int i = 0; i < parts.Length; i++)
                        AddTo(sources[i].Hull, material, parts[i]);
                }
                Debug.Log($"{HullBreakupEntry.LogTag} {segment.name}: cut {visible.name} ({mesh.name}).", visible);
            }
            if (meshes > 0) return true;
            Fail($"No visible mesh to cut under hull segment {segment.name}. Objects listed in Intact Hull or Also Moves are not cut, so take the hull mesh itself off those lists.");
            return false;
        }

        // Unity gives the first mesh of an asset the name of the file. Earlier versions named the piece object after that
        // mesh, so it was not recognised as a piece and stayed behind each time the pieces were made again.
        private static bool IsMisnamedPiece(Transform child, string assetName)
        {
            return child.name == assetName && child.GetComponent<MeshRenderer>() != null && child.parent != null
                && child.parent.GetComponent<HullSegmentBasic>() != null;
        }

        // In the space of the hull root, so meshes on different objects can be compared.
        private List<HullPieceSplitter.Vertex> ReadTriangles(Mesh mesh, int subMesh, Transform owner)
        {
            Matrix4x4 toHull = transform.worldToLocalMatrix * owner.localToWorldMatrix;
            Matrix4x4 normalToHull = toHull.inverse.transpose;
            bool mirrored = toHull.determinant < 0f;
            Vector3[] positions = mesh.vertices;
            Vector3[] normals = mesh.normals;
            Vector4[] tangents = mesh.tangents;
            Color[] colors = mesh.colors;
            Vector2[] uv = mesh.uv, uv1 = mesh.uv2, uv2 = mesh.uv3, uv3 = mesh.uv4;
            int[] indices = mesh.GetTriangles(subMesh);

            List<HullPieceSplitter.Vertex> result = new List<HullPieceSplitter.Vertex>(indices.Length);
            int[] corners = new int[3];
            for (int i = 0; i < indices.Length; i += 3)
            {
                corners[0] = indices[i];
                corners[1] = indices[mirrored ? i + 2 : i + 1];
                corners[2] = indices[mirrored ? i + 1 : i + 2];
                Vector3 a = toHull.MultiplyPoint3x4(positions[corners[0]]);
                Vector3 face = Vector3.Cross(toHull.MultiplyPoint3x4(positions[corners[1]]) - a, toHull.MultiplyPoint3x4(positions[corners[2]]) - a).normalized;
                foreach (int v in corners)
                {
                    HullPieceSplitter.Vertex vertex = new HullPieceSplitter.Vertex
                    {
                        Position = toHull.MultiplyPoint3x4(positions[v]),
                        Normal = normals.Length > 0 ? normalToHull.MultiplyVector(normals[v]).normalized : face,
                        Color = colors.Length > 0 ? (Vector4)colors[v] : Vector4.one,
                        UV = uv.Length > 0 ? uv[v] : Vector2.zero,
                        UV1 = uv1.Length > 0 ? uv1[v] : Vector2.zero,
                        UV2 = uv2.Length > 0 ? uv2[v] : Vector2.zero,
                        UV3 = uv3.Length > 0 ? uv3[v] : Vector2.zero
                    };
                    Vector3 tangent = tangents.Length > 0 ? toHull.MultiplyVector(tangents[v]).normalized : AnyTangent(vertex.Normal);
                    float sign = tangents.Length > 0 && tangents[v].w < 0f ? -1f : 1f;
                    vertex.Tangent = new Vector4(tangent.x, tangent.y, tangent.z, mirrored ? -sign : sign);
                    result.Add(vertex);
                }
            }
            return result;
        }

        private static Vector3 AnyTangent(Vector3 normal)
        {
            return Vector3.Cross(normal, Mathf.Abs(normal.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
        }

        // One material slot per part.
        private Mesh MakeMesh(List<Part> parts, Transform segment)
        {
            Matrix4x4 toSegment = segment.worldToLocalMatrix * transform.localToWorldMatrix;
            Matrix4x4 normalToSegment = toSegment.inverse.transpose;
            bool mirrored = toSegment.determinant < 0f;

            List<Vector3> positions = new List<Vector3>();
            List<Vector3> normals = new List<Vector3>();
            List<Vector4> tangents = new List<Vector4>();
            List<Color> colors = new List<Color>();
            List<Vector2> uv = new List<Vector2>(), uv1 = new List<Vector2>(), uv2 = new List<Vector2>(), uv3 = new List<Vector2>();
            List<List<int>> slots = new List<List<int>>();
            foreach (Part part in parts)
            {
                Dictionary<HullPieceSplitter.Vertex, int> known = new Dictionary<HullPieceSplitter.Vertex, int>();
                List<int> indices = new List<int>(part.Triangles.Count);
                foreach (HullPieceSplitter.Vertex v in part.Triangles)
                {
                    if (!known.TryGetValue(v, out int index))
                    {
                        index = positions.Count;
                        known.Add(v, index);
                        positions.Add(toSegment.MultiplyPoint3x4(v.Position));
                        normals.Add(normalToSegment.MultiplyVector(v.Normal).normalized);
                        Vector3 tangent = toSegment.MultiplyVector(v.Tangent).normalized;
                        float sign = v.Tangent.w < 0f ? -1f : 1f;
                        tangents.Add(new Vector4(tangent.x, tangent.y, tangent.z, mirrored ? -sign : sign));
                        colors.Add(v.Color);
                        uv.Add(v.UV);
                        uv1.Add(v.UV1);
                        uv2.Add(v.UV2);
                        uv3.Add(v.UV3);
                    }
                    indices.Add(index);
                }
                if (mirrored) indices.Reverse();
                slots.Add(indices);
            }

            Mesh mesh = new Mesh();
            if (positions.Count > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(positions);
            mesh.SetNormals(normals);
            mesh.SetTangents(tangents);
            mesh.SetUVs(0, uv);
            if (uv1.Exists(x => x != Vector2.zero)) mesh.SetUVs(1, uv1);
            if (uv2.Exists(x => x != Vector2.zero)) mesh.SetUVs(2, uv2);
            if (uv3.Exists(x => x != Vector2.zero)) mesh.SetUVs(3, uv3);
            if (colors.Exists(x => x != Color.white)) mesh.SetColors(colors);
            mesh.subMeshCount = slots.Count;
            for (int i = 0; i < slots.Count; i++) mesh.SetTriangles(slots[i], i);
            mesh.RecalculateBounds();
            return mesh;
        }

        // Vanilla swaps this material for the ship's painted copy, matching by name.
        private static Material HullMaterial(HullSegmentBasic segment)
        {
            FieldInfo field = typeof(HullSegmentBasic).GetField("_originalMaterial", BindingFlags.Instance | BindingFlags.NonPublic);
            Material material = field == null ? null : field.GetValue(segment) as Material;
            // HullSegmentMultiMaterial and the segments built on it keep a list instead; its first entry is the hull.
            for (System.Type type = segment.GetType(); type != null && material == null; type = type.BaseType)
            {
                FieldInfo list = type.GetField("_originalMaterials", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                Material[] materials = list == null ? null : list.GetValue(segment) as Material[];
                if (materials != null && materials.Length > 0) material = materials[0];
            }
            if (material == null)
                Debug.LogError($"{HullBreakupEntry.LogTag} {segment.name}: Original Material is empty, set slot 0 of its pieces by hand.", segment);
            return material;
        }

        // <folder of the ship prefab>/ShipBreak/<prefab><suffix>.asset, or null.
        private string SavePath(string suffix)
        {
            PrefabStage stage = PrefabStageUtility.GetPrefabStage(gameObject);
            string prefab = stage != null ? stage.assetPath : PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(gameObject);
            if (string.IsNullOrEmpty(prefab))
            {
                Fail("This hull has no prefab file yet. Save it as a prefab, open that (double-click it) and run this there.");
                return null;
            }
            string parent = System.IO.Path.GetDirectoryName(prefab).Replace('\\', '/');
            string folder = parent + "/" + SaveFolder;
            if (!AssetDatabase.IsValidFolder(folder)) AssetDatabase.CreateFolder(parent, SaveFolder);
            return folder + "/" + System.IO.Path.GetFileNameWithoutExtension(prefab) + suffix + ".asset";
        }

        // The black material made by an earlier version of this tool sits where the meshes were saved then.
        private void MoveInsideMaterial(string meshPath)
        {
            string from = AssetDatabase.GetAssetPath(_insideMaterial), to = meshPath.Replace(".asset", "_Inside.mat");
            if (from == to || System.IO.Path.GetFileName(from) != System.IO.Path.GetFileName(to)) return;
            string error = AssetDatabase.MoveAsset(from, to);
            if (!string.IsNullOrEmpty(error)) Debug.LogWarning($"{HullBreakupEntry.LogTag} {from} stays where it is: {error}", _insideMaterial);
        }

        private static Material MakeInsideMaterial(string meshPath)
        {
            Shader shader = Shader.Find("HDRP/Lit");
            if (shader == null) return null;
            Material material = new Material(shader);
            material.SetColor("_BaseColor", new Color(0.02f, 0.02f, 0.02f));
            material.SetFloat("_Smoothness", 0.2f);
            AssetDatabase.CreateAsset(material, AssetDatabase.GenerateUniqueAssetPath(meshPath.Replace(".asset", "_Inside.mat")));
            return material;
        }

        private static void Fail(string message)
        {
            EditorUtility.DisplayDialog("Hull Breakup", message, "OK");
        }
    }
}
#endif
