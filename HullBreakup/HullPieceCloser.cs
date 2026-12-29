// HullPieceCloser - fills the inside of a cut hull piece. The cut hull is only a thin skin, so without this you look through it.
//
//   Caps     every open edge loop of the piece is closed: small surface, but rather a full piece than a hollow one
//   Lining   the back of the hull skin itself, for openings a cap does not cover completely
//
// Works on the cut hull alone. The colliders are not used, because they are often open shells that follow the hull
// surface: their faces would lie exactly on the hull and flicker.
// Editor tool only, used by HullBreakupBuilder.

#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using Vertex = AndrakeHullBreakup.HullPieceSplitter.Vertex;

namespace AndrakeHullBreakup
{
    public static class HullPieceCloser
    {
        private const float Weld = 0.001f;              // Unity units, 1 cm: corners closer than this are one corner
        private const float SkinGap = 0.01f;
        private const float CutGap = 0.0002f;           // corners this close to a flat cut are on it
        private const int MaxLoop = 300;                // corners per cap, larger openings are closed in parts
        private const float MinCapArea = 0.00001f;
        // How much a fuller piece counts against a smaller cap, per Unity unit of thickness. At 0 a cap may just follow
        // the back of the skin, so a roof stays a hollow arch.
        private const float Fullness = 0.25f;
        // Cost of cap parts that carry on a flat face of the skin (the hole a nozzle leaves in an end plate): preferred.
        private const float FlatFaceCost = 0.2f;
        // Cost of cap parts that lie against the back of the skin, which would leave a thin plate: avoided.
        private const float BackCost = 3f;
        private const float SamePlane = 0.999f;

        // A corner of an opening, with the directions of the skin faces that meet there.
        private class Corner
        {
            public Vector3 Position;
            public readonly List<Vector3> Normals = new List<Vector3>();
        }

        // skin: 3 vertices per triangle, all hull triangles of one piece. inside: gets the caps.
        public static void Close(List<Vertex> skin, List<Vertex> inside)
        {
            List<Vertex> caps = new List<Vertex>();
            foreach (List<Corner> loop in FindCornerLoops(skin)) AddCap(loop, skin, caps);
            PushOffSkin(caps, skin);
            inside.AddRange(caps);
        }

        // Fills a flat cut through a closed piece. triangles: one half of the piece. inside: gets the caps.
        public static void CloseCut(List<Vertex> triangles, Vector3 normal, float distance, List<Vertex> inside)
        {
            List<Vertex> none = new List<Vertex>();
            foreach (List<Corner> loop in FindCornerLoops(triangles, x => Mathf.Abs(Vector3.Dot(normal, x) - distance) < CutGap))
                AddCap(loop, none, inside);
        }

        public static void AddLining(List<Vertex> skin, List<Vertex> inside)
        {
            for (int i = 0; i + 2 < skin.Count; i += 3)
            {
                Vector3 a = skin[i].Position, b = skin[i + 1].Position, c = skin[i + 2].Position;
                AddTriangle(a, c, b, inside);
            }
        }

        // A cap that lies on the skin and faces the same way would flicker, so it goes a little inward. Caps that only
        // carry on a flat face stay in its plane, otherwise there would be a slit along their edge.
        private static void PushOffSkin(List<Vertex> caps, List<Vertex> skin)
        {
            List<Vertex> walls = new List<Vertex>();
            for (int i = 0; i + 2 < caps.Count; i += 3)
            {
                Vector3 normal = caps[i].Normal;
                Vector3 middle = (caps[i].Position + caps[i + 1].Position + caps[i + 2].Position) / 3f;
                bool same = OnSkin(middle, normal, SkinGap, skin);
                for (int c = 0; c < 3 && !same; c++)
                    same = OnSkin((middle + caps[i + c].Position) / 2f, normal, SkinGap, skin)
                        || OnSkin(middle * 0.1f + caps[i + c].Position * 0.9f, normal, SkinGap, skin);
                if (!same) continue;
                Vector3 inward = normal * (SkinGap * -2f);
                for (int c = 0; c < 3; c++)
                {
                    // A narrow wall along each side, so no slit is left between the moved cap and its neighbours.
                    Vector3 from = caps[i + c].Position, to = c < 2 ? caps[i + c + 1].Position : caps[i].Position;
                    AddTriangle(from, to, to + inward, walls);
                    AddTriangle(from, to + inward, from + inward, walls);
                }
                for (int c = 0; c < 3; c++)
                {
                    Vertex v = caps[i + c];
                    v.Position = v.Position + inward;
                    caps[i + c] = v;
                }
            }
            caps.AddRange(walls);
        }

        // The edges that only one triangle uses, joined into closed loops. In the direction of the skin triangles.
        public static List<List<Vector3>> FindLoops(List<Vertex> skin)
        {
            return FindCornerLoops(skin).ConvertAll(loop => loop.ConvertAll(x => x.Position));
        }

        private static List<List<Corner>> FindCornerLoops(List<Vertex> skin, System.Predicate<Vector3> use = null)
        {
            List<Corner> corners = new List<Corner>();
            List<Vector3> positions = new List<Vector3>();
            Dictionary<Vector3Int, List<int>> grid = new Dictionary<Vector3Int, List<int>>();
            Dictionary<long, int> edges = new Dictionary<long, int>();
            for (int i = 0; i + 2 < skin.Count; i += 3)
            {
                int a = FindCorner(skin[i].Position, corners, positions, grid);
                int b = FindCorner(skin[i + 1].Position, corners, positions, grid);
                int c = FindCorner(skin[i + 2].Position, corners, positions, grid);
                if (a == b || b == c || c == a) continue;
                Vector3 normal = Vector3.Cross(corners[b].Position - corners[a].Position, corners[c].Position - corners[a].Position);
                if (normal.magnitude > 1e-7f)
                {
                    normal = normal / normal.magnitude;
                    foreach (int index in new[] { a, b, c })
                        if (!HasNormal(corners[index], normal)) corners[index].Normals.Add(normal);
                }
                bool useA = use == null || use(skin[i].Position), useB = use == null || use(skin[i + 1].Position);
                bool useC = use == null || use(skin[i + 2].Position);
                if (useA && useB) AddEdge(a, b, edges);
                if (useB && useC) AddEdge(b, c, edges);
                if (useC && useA) AddEdge(c, a, edges);
            }

            Dictionary<int, List<int>> next = new Dictionary<int, List<int>>();
            foreach (KeyValuePair<long, int> edge in edges)
            {
                int from = (int)(edge.Key >> 32), to = (int)(edge.Key & 0xffffffffL);
                if (!next.TryGetValue(from, out List<int> list)) next[from] = list = new List<int>();
                for (int n = 0; n < edge.Value; n++) list.Add(to);
            }

            List<List<Corner>> loops = new List<List<Corner>>();
            foreach (int start in new List<int>(next.Keys))
            {
                while (next[start].Count > 0)
                {
                    // Walk along the open edges. Each time a corner comes up again, the part in between is one loop.
                    List<int> path = new List<int> { start };
                    int current = start;
                    while (next.TryGetValue(current, out List<int> list) && list.Count > 0)
                    {
                        current = list[list.Count - 1];
                        list.RemoveAt(list.Count - 1);
                        int seen = path.IndexOf(current);
                        if (seen >= 0)
                        {
                            List<int> loop = path.GetRange(seen, path.Count - seen);
                            if (loop.Count >= 3) loops.Add(loop.ConvertAll(x => corners[x]));
                            path.RemoveRange(seen + 1, path.Count - seen - 1);
                        }
                        else path.Add(current);
                    }
                }
            }
            return loops;
        }

        private static bool HasNormal(Corner corner, Vector3 normal)
        {
            foreach (Vector3 n in corner.Normals)
                if (Vector3.Dot(n, normal) > SamePlane) return true;
            return false;
        }

        private static int FindCorner(Vector3 p, List<Corner> corners, List<Vector3> positions, Dictionary<Vector3Int, List<int>> grid)
        {
            int index = FindIndex(p, positions, grid);
            if (index == corners.Count) corners.Add(new Corner { Position = p });
            return index;
        }

        // The index of the known corner at this place. A new place is added to the lists.
        internal static int FindIndex(Vector3 p, List<Vector3> corners, Dictionary<Vector3Int, List<int>> grid)
        {
            Vector3Int cell = new Vector3Int(Cell(p.x), Cell(p.y), Cell(p.z));
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                    {
                        if (!grid.TryGetValue(new Vector3Int(cell.x + x, cell.y + y, cell.z + z), out List<int> near)) continue;
                        foreach (int i in near)
                            if ((corners[i] - p).magnitude <= Weld) return i;
                    }
            if (!grid.TryGetValue(cell, out List<int> own)) grid[cell] = own = new List<int>();
            own.Add(corners.Count);
            corners.Add(p);
            return corners.Count - 1;
        }

        private static int Cell(float value)
        {
            return (int)System.Math.Floor(value / Weld);
        }

        // An edge used in both directions has a triangle on each side and is not open.
        private static void AddEdge(int from, int to, Dictionary<long, int> edges)
        {
            long key = ((long)from << 32) | (uint)to, back = ((long)to << 32) | (uint)from;
            if (edges.TryGetValue(back, out int n))
            {
                if (n == 1) edges.Remove(back);
                else edges[back] = n - 1;
                return;
            }
            edges.TryGetValue(key, out int same);
            edges[key] = same + 1;
        }

        private static void AddCap(List<Corner> loop, List<Vertex> skin, List<Vertex> inside)
        {
            RemoveStraightCorners(loop);
            while (loop.Count > MaxLoop)
            {
                AddCap(loop.GetRange(0, MaxLoop), skin, inside);
                loop.RemoveRange(1, MaxLoop - 2);
            }
            int count = loop.Count;
            if (count < 3) return;

            // The best of all ways to fill the loop with triangles between its corners.
            // Also right for loops that are not flat or have inward corners.
            float[,] cost = new float[count, count];
            int[,] middle = new int[count, count];
            for (int span = 2; span < count; span++)
            {
                for (int i = 0; i + span < count; i++)
                {
                    int k = i + span;
                    float best = float.MaxValue;
                    for (int j = i + 1; j < k; j++)
                    {
                        Vector3 start = loop[i].Position;
                        Vector3 cross = Vector3.Cross(loop[k].Position - start, loop[j].Position - start);
                        float volume = Vector3.Dot(start - loop[0].Position, cross) / 6f;
                        float total = cost[i, j] + cost[j, k] + Cost(cross, loop[i], loop[j], loop[k], skin) - volume * Fullness;
                        if (total >= best) continue;
                        best = total;
                        middle[i, k] = j;
                    }
                    cost[i, k] = best;
                }
            }

            List<Vertex> cap = new List<Vertex>();
            float area = 0f;
            Stack<Vector2Int> open = new Stack<Vector2Int>();
            open.Push(new Vector2Int(0, count - 1));
            while (open.Count > 0)
            {
                Vector2Int range = open.Pop();
                if (range.y - range.x < 2) continue;
                int j = middle[range.x, range.y];
                // Against the direction of the skin, so the cap faces out of the opening.
                AddTriangle(loop[range.x].Position, loop[range.y].Position, loop[j].Position, cap);
                area += Vector3.Cross(loop[range.y].Position - loop[range.x].Position, loop[j].Position - loop[range.x].Position).magnitude * 0.5f;
                open.Push(new Vector2Int(range.x, j));
                open.Push(new Vector2Int(j, range.y));
            }
            if (area >= MinCapArea) inside.AddRange(cap);
        }

        // cross: normal of the cap triangle, twice its area long.
        private static float Cost(Vector3 cross, Corner a, Corner b, Corner c, List<Vertex> skin)
        {
            float length = cross.magnitude;
            if (length < 1e-9f) return 0f;
            Vector3 normal = cross / length, back = normal * -1f;
            float area = length * 0.5f;
            if (HasNormal(a, normal) && HasNormal(b, normal) && HasNormal(c, normal))
                return OnSkin((a.Position + b.Position + c.Position) / 3f, normal, 0.05f, skin) ? area * BackCost : area * FlatFaceCost;
            if (HasNormal(a, back) && HasNormal(b, back) && HasNormal(c, back)) return area * BackCost;
            return area;
        }

        private static bool OnSkin(Vector3 p, Vector3 normal, float gap, List<Vertex> skin)
        {
            for (int i = 0; i + 2 < skin.Count; i += 3)
            {
                Vector3 a = skin[i].Position, b = skin[i + 1].Position, c = skin[i + 2].Position;
                Vector3 face = Vector3.Cross(b - a, c - a);
                if (Vector3.Dot(face, normal) <= SamePlane * face.magnitude || Mathf.Abs(Vector3.Dot(p - a, normal)) > gap) continue;
                if (Vector3.Dot(Vector3.Cross(b - a, p - a), normal) >= 0f && Vector3.Dot(Vector3.Cross(c - b, p - b), normal) >= 0f
                    && Vector3.Dot(Vector3.Cross(a - c, p - c), normal) >= 0f) return true;
            }
            return false;
        }

        private static void RemoveStraightCorners(List<Corner> loop)
        {
            for (int i = loop.Count - 1; i >= 0 && loop.Count > 3; i--)
            {
                Vector3 before = loop[(i + loop.Count - 1) % loop.Count].Position, after = loop[(i + 1) % loop.Count].Position;
                Vector3 x = loop[i].Position - before, y = after - loop[i].Position;
                if (Vector3.Dot(x, y) > 0f && Vector3.Cross(x, y).magnitude < 0.0001f * x.magnitude * y.magnitude) loop.RemoveAt(i);
            }
        }

        private static void AddTriangle(Vector3 a, Vector3 b, Vector3 c, List<Vertex> triangles)
        {
            Vector3 normal = Vector3.Cross(b - a, c - a);
            float length = normal.magnitude;
            if (length < 1e-10f) return;
            normal = normal / length;
            Vector3 side = (b - a) / (b - a).magnitude;
            Vector4 tangent = new Vector4(side.x, side.y, side.z, 1f);
            foreach (Vector3 p in new[] { a, b, c })
                triangles.Add(new Vertex { Position = p, Normal = normal, Tangent = tangent, Color = new Vector4(1f, 1f, 1f, 1f) });
        }
    }
}
#endif
