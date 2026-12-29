// HullPieceBreaker - breaks a finished piece into smaller ones.
//
// Loose parts: a collider can cover two blocks with a gap between them, such as both sides of the bow. Each block becomes
// its own piece. Small bits (antennas) stay with the nearest block.
//
// Max Piece Size:
// Every part that is longer than the limit is cut in two, again and again, across its longest side. Position and angle
// of each cut are a little random, so it looks snapped instead of sawn. The same piece is always cut the same way.
// The piece is already closed when it gets here (HullPieceCloser), so every cut is flat and is filled with a flat dark face.
// Editor tool only, used by HullBreakupBuilder.

#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using Vertex = AndrakeHullBreakup.HullPieceSplitter.Vertex;

namespace AndrakeHullBreakup
{
    public static class HullPieceBreaker
    {
        private const int MaxDepth = 8;                 // cuts in a row, at most 256 parts of one piece
        private const float Tilt = 0.45f;               // how far a cut may lean, 0.45 = up to about 30 degrees
        private const float OffCenter = 0.1f;           // how far from the middle a cut may be, as a share of the length
        private const int Tries = 6;
        private const float MinShare = 0.1f;            // a cut that leaves less than this share of the volume is tried again
        private const float MaxOpening = 0.003f;        // square Unity units
        private const int CollisionDirections = 40;     // corners of a collision shape, Unity allows 255

        private const float LooseGap = 0.02f;           // Unity units, blocks closer than this hold together
        private const float LooseVolume = 0.02f;        // smaller parts (cubic Unity units) never go off on their own

        // Each list of triangles belongs to one material slot. The last slot is the dark inside.
        // maxSize 0: no cuts. separate: parts that do not touch become pieces of their own.
        public static List<List<Vertex>[]> Break(List<Vertex>[] piece, float maxSize, bool separate, string seed)
        {
            List<List<Vertex>[]> result = new List<List<Vertex>[]>();
            if (maxSize <= 0f) maxSize = float.MaxValue;
            Break(piece, maxSize, separate, new System.Random(Hash(seed)), 0, result);
            return result;
        }

        private static void Break(List<Vertex>[] piece, float maxSize, bool separate, System.Random random, int depth, List<List<Vertex>[]> result)
        {
            List<List<Vertex>[]> loose = separate ? FindLooseParts(piece) : null;
            if (loose == null || loose.Count < 2) CutLong(piece, maxSize, separate, random, depth, result);
            else foreach (List<Vertex>[] part in loose) CutLong(part, maxSize, separate, random, depth, result);
        }

        private static void CutLong(List<Vertex>[] piece, float maxSize, bool separate, System.Random random, int depth, List<List<Vertex>[]> result)
        {
            Bounds bounds = GetBounds(piece);
            Vector3 size = bounds.size;
            int axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
            if (depth >= MaxDepth || size[axis] <= maxSize)
            {
                result.Add(piece);
                return;
            }

            float volume = Volume(piece), opening = Opening(piece);
            for (int i = 0; i < Tries; i++)
            {
                Vector3 normal = Vector3.zero, middle = bounds.center;
                normal[axis] = 1f;
                // Later tries lean less, for pieces that are hard to cut.
                float tilt = Tilt * (1f - (float)i / Tries);
                normal[(axis + 1) % 3] = Next(random) * tilt;
                normal[(axis + 2) % 3] = Next(random) * tilt;
                normal = normal / normal.magnitude;
                middle[axis] += Next(random) * OffCenter * size[axis];

                List<Vertex>[] front = Cut(piece, normal, Vector3.Dot(normal, middle), out List<Vertex>[] back);
                if (Mathf.Min(Volume(front), Volume(back)) < volume * MinShare || !HasHull(front) || !HasHull(back)) continue;
                // A cut that could not be filled everywhere, for example one that runs right through a corner.
                if (Opening(front) > opening + MaxOpening || Opening(back) > opening + MaxOpening) continue;
                Break(front, maxSize, separate, random, depth + 1, result);
                Break(back, maxSize, separate, random, depth + 1, result);
                return;
            }
            result.Add(piece);                          // no good cut found, stays larger than wanted
        }

        private static List<Vertex>[] Cut(List<Vertex>[] piece, Vector3 normal, float distance, out List<Vertex>[] back)
        {
            List<Vertex>[] front = new List<Vertex>[piece.Length];
            back = new List<Vertex>[piece.Length];
            for (int s = 0; s < piece.Length; s++)
            {
                front[s] = new List<Vertex>();
                back[s] = new List<Vertex>();
                for (int i = 0; i + 2 < piece[s].Count; i += 3)
                {
                    List<Vertex> polygon = piece[s].GetRange(i, 3), inFront = new List<Vertex>(), behind = new List<Vertex>();
                    HullPieceSplitter.Cut(polygon, normal, distance, inFront, behind);
                    HullPieceSplitter.AddFan(inFront, front[s]);
                    HullPieceSplitter.AddFan(behind, back[s]);
                }
            }
            FillCut(front, normal, distance);
            FillCut(back, normal, distance);
            return front;
        }

        private static void FillCut(List<Vertex>[] piece, Vector3 normal, float distance)
        {
            List<Vertex> all = new List<Vertex>();
            foreach (List<Vertex> slot in piece) all.AddRange(slot);
            HullPieceCloser.CloseCut(all, normal, distance, piece[piece.Length - 1]);
        }

        // Triangles that share corners belong together, and so do blocks that touch or run through each other.
        private static List<List<Vertex>[]> FindLooseParts(List<Vertex>[] piece)
        {
            List<Vector3> corners = new List<Vector3>();
            Dictionary<Vector3Int, List<int>> grid = new Dictionary<Vector3Int, List<int>>();
            List<int> joined = new List<int>();             // corner -> another corner of the same block
            foreach (List<Vertex> slot in piece)
                for (int i = 0; i + 2 < slot.Count; i += 3)
                {
                    int first = -1;
                    for (int c = 0; c < 3; c++)
                    {
                        int corner = HullPieceCloser.FindIndex(slot[i + c].Position, corners, grid);
                        if (corner == joined.Count) joined.Add(corner);
                        if (first < 0) first = corner;
                        else joined[Root(joined, corner)] = Root(joined, first);
                    }
                }

            Dictionary<int, List<Vertex>[]> byRoot = new Dictionary<int, List<Vertex>[]>();
            for (int s = 0; s < piece.Length; s++)
                for (int i = 0; i + 2 < piece[s].Count; i += 3)
                {
                    int root = Root(joined, HullPieceCloser.FindIndex(piece[s][i].Position, corners, grid));
                    if (!byRoot.TryGetValue(root, out List<Vertex>[] block))
                    {
                        byRoot[root] = block = new List<Vertex>[piece.Length];
                        for (int k = 0; k < block.Length; k++) block[k] = new List<Vertex>();
                    }
                    block[s].AddRange(piece[s].GetRange(i, 3));
                }

            List<List<Vertex>[]> big = new List<List<Vertex>[]>(), small = new List<List<Vertex>[]>();
            foreach (List<Vertex>[] block in byRoot.Values)
                (Volume(block) >= LooseVolume && HasHull(block) ? big : small).Add(block);
            if (big.Count < 2) return new List<List<Vertex>[]> { piece };

            for (int a = 0; a < big.Count; a++)
                for (int b = a + 1; b < big.Count; b++)
                {
                    if (!Touch(big[a], big[b])) continue;
                    Join(big[a], big[b]);
                    big.RemoveAt(b);
                    b = a;                                  // the bigger block may touch others now
                }
            foreach (List<Vertex>[] bit in small)
            {
                List<Vertex>[] nearest = big[0];
                float best = float.MaxValue;
                foreach (List<Vertex>[] block in big)
                {
                    float distance = Distance(bit, block);
                    if (distance >= best) continue;
                    best = distance;
                    nearest = block;
                }
                Join(nearest, bit);
            }
            return big;
        }

        private static int Root(List<int> joined, int corner)
        {
            while (joined[corner] != corner) corner = joined[corner] = joined[joined[corner]];
            return corner;
        }

        private static void Join(List<Vertex>[] block, List<Vertex>[] other)
        {
            for (int s = 0; s < block.Length; s++) block[s].AddRange(other[s]);
        }

        private static bool Touch(List<Vertex>[] a, List<Vertex>[] b)
        {
            Bounds near = GetBounds(a), other = GetBounds(b);
            for (int axis = 0; axis < 3; axis++)
                if (Mathf.Abs(near.center[axis] - other.center[axis]) > (near.size[axis] + other.size[axis]) * 0.5f + LooseGap) return false;
            return Distance(a, b) <= LooseGap || Distance(b, a) <= LooseGap || Crosses(a, b) || Crosses(b, a);
        }

        // From the corners of a to the faces of b.
        private static float Distance(List<Vertex>[] a, List<Vertex>[] b)
        {
            float best = float.MaxValue;
            foreach (List<Vertex> corners in a)
                foreach (Vertex corner in corners)
                    foreach (List<Vertex> faces in b)
                        for (int i = 0; i + 2 < faces.Count; i += 3)
                        {
                            Vector3 on = HullMeshCutter.ClosestOnTriangle(corner.Position, faces[i].Position, faces[i + 1].Position, faces[i + 2].Position);
                            best = Mathf.Min(best, (corner.Position - on).magnitude);
                        }
            return best;
        }

        // True if an edge of a goes through a face of b.
        private static bool Crosses(List<Vertex>[] a, List<Vertex>[] b)
        {
            foreach (List<Vertex> edges in a)
                for (int e = 0; e < edges.Count; e++)
                {
                    Vector3 from = edges[e].Position, to = edges[e % 3 == 2 ? e - 2 : e + 1].Position;
                    foreach (List<Vertex> faces in b)
                        for (int i = 0; i + 2 < faces.Count; i += 3)
                        {
                            Vector3 p = faces[i].Position, q = faces[i + 1].Position, r = faces[i + 2].Position;
                            Vector3 normal = Vector3.Cross(q - p, r - p);
                            float start = Vector3.Dot(normal, from - p), end = Vector3.Dot(normal, to - p);
                            if (start * end >= 0f) continue;
                            Vector3 hit = from + (to - from) * (start / (start - end));
                            if (Vector3.Dot(Vector3.Cross(q - p, hit - p), normal) >= 0f && Vector3.Dot(Vector3.Cross(r - q, hit - q), normal) >= 0f
                                && Vector3.Dot(Vector3.Cross(p - r, hit - r), normal) >= 0f) return true;
                        }
                }
            return false;
        }

        // Corners of a simple convex shape around the piece, with triangles between them.
        // The piece itself can have more corners than Unity takes for a convex collider.
        public static void MakeCollision(List<Vertex>[] piece, List<Vector3> corners, List<int> triangles)
        {
            for (int d = 0; d < CollisionDirections; d++)
            {
                // Directions spread evenly over a ball.
                float y = 1f - 2f * (d + 0.5f) / CollisionDirections, radius = Mathf.Sqrt(1f - y * y), angle = d * 2.39996323f;
                Vector3 direction = new Vector3(Mathf.Cos(angle) * radius, y, Mathf.Sin(angle) * radius);
                float best = float.MinValue;
                Vector3 corner = Vector3.zero;
                foreach (List<Vertex> slot in piece)
                    foreach (Vertex v in slot)
                    {
                        float along = Vector3.Dot(direction, v.Position);
                        if (along <= best) continue;
                        best = along;
                        corner = v.Position;
                    }
                if (!corners.Exists(x => (x - corner).magnitude < 0.005f)) corners.Add(corner);
            }

            // Every three corners that have all others on one side.
            for (int a = 0; a < corners.Count; a++)
                for (int b = a + 1; b < corners.Count; b++)
                    for (int c = b + 1; c < corners.Count; c++)
                    {
                        Vector3 normal = Vector3.Cross(corners[b] - corners[a], corners[c] - corners[a]);
                        if (normal.magnitude < 1e-6f) continue;
                        normal = normal / normal.magnitude;
                        bool above = false, below = false;
                        foreach (Vector3 other in corners)
                        {
                            float height = Vector3.Dot(normal, other - corners[a]);
                            above |= height > 0.0005f;
                            below |= height < -0.0005f;
                        }
                        if (above && below) continue;
                        triangles.AddRange(above ? new[] { a, c, b } : new[] { a, b, c });
                    }
        }

        private static Bounds GetBounds(List<Vertex>[] piece)
        {
            Bounds bounds = new Bounds();
            bool any = false;
            foreach (List<Vertex> slot in piece)
                foreach (Vertex v in slot)
                {
                    if (any) bounds.Encapsulate(v.Position);
                    else bounds = new Bounds(v.Position, Vector3.zero);
                    any = true;
                }
            return bounds;
        }

        // The faces of a closed shape cancel out: their normals times their areas add up to zero.
        private static float Opening(List<Vertex>[] piece)
        {
            Vector3 sum = Vector3.zero;
            foreach (List<Vertex> slot in piece)
                for (int i = 0; i + 2 < slot.Count; i += 3)
                    sum += Vector3.Cross(slot[i + 1].Position - slot[i].Position, slot[i + 2].Position - slot[i].Position) * 0.5f;
            return sum.magnitude;
        }

        private static float Volume(List<Vertex>[] piece)
        {
            float volume = 0f;
            Vector3 center = GetBounds(piece).center;
            foreach (List<Vertex> slot in piece)
                for (int i = 0; i + 2 < slot.Count; i += 3)
                    volume += Vector3.Dot(slot[i].Position - center, Vector3.Cross(slot[i + 1].Position - center, slot[i + 2].Position - center)) / 6f;
            return volume;
        }

        // A part from deep inside would be a black lump.
        private static bool HasHull(List<Vertex>[] piece)
        {
            for (int s = 0; s < piece.Length - 1; s++)
                if (piece[s].Count > 0) return true;
            return false;
        }

        private static float Next(System.Random random)
        {
            return (float)random.NextDouble() * 2f - 1f;
        }

        // string.GetHashCode can differ between .NET versions.
        private static int Hash(string text)
        {
            int hash = 23;
            foreach (char c in text) hash = unchecked(hash * 31 + c);
            return hash;
        }
    }
}
#endif
