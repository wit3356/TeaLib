// HullMeshCutter - cuts the visible hull mesh into one part per collider.
//
// Every spot of the hull goes to the nearest collider, so details that stick out (antennas, nozzles) go with the
// collider they stand on. A triangle that belongs to several colliders is cut along the sides of those colliders.
// Nothing of the hull is lost or moved.
// Editor tool only, used by HullBreakupBuilder.

#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using Vertex = AndrakeHullBreakup.HullPieceSplitter.Vertex;

namespace AndrakeHullBreakup
{
    public static class HullMeshCutter
    {
        private const float SampleSpacing = 0.15f;  // Unity units between the test points on a triangle
        private const int MaxSamplesPerSide = 14;
        private const int MaxCuts = 8;              // cuts in a row on one triangle
        private const float Tie = 0.0001f;

        public class Target
        {
            public readonly HullPieceSplitter.Shape Shape;
            public readonly Vector3[] Corners;      // 3 per triangle
            public Vector3 Min;
            public Vector3 Max;

            public Target(List<Vertex> triangles, HullPieceSplitter.Shape shape)
            {
                Shape = shape;
                Corners = new Vector3[triangles.Count];
                for (int i = 0; i < Corners.Length; i++)
                {
                    Vector3 p = Corners[i] = triangles[i].Position;
                    if (i == 0) Min = Max = p;
                    Min = new Vector3(System.Math.Min(Min.x, p.x), System.Math.Min(Min.y, p.y), System.Math.Min(Min.z, p.z));
                    Max = new Vector3(System.Math.Max(Max.x, p.x), System.Math.Max(Max.y, p.y), System.Math.Max(Max.z, p.z));
                }
            }
        }

        private struct Sample
        {
            public Vector3 Point;
            public int Owner;
        }

        // triangles: 3 vertices per triangle. parts: one list per target, the cut triangles are added to them.
        public static void Cut(List<Vertex> triangles, List<Target> targets, List<Vertex>[] parts)
        {
            for (int i = 0; i + 2 < triangles.Count; i += 3)
                Assign(new List<Vertex> { triangles[i], triangles[i + 1], triangles[i + 2] }, targets, parts, 0);
        }

        private static void Assign(List<Vertex> polygon, List<Target> targets, List<Vertex>[] parts, int depth)
        {
            if (targets.Count == 1)
            {
                HullPieceSplitter.AddFan(polygon, parts[0]);
                return;
            }

            List<Sample> samples = TakeSamples(polygon, targets);
            if (samples.Count == 0) return;         // no area
            Dictionary<int, int> counts = new Dictionary<int, int>();
            foreach (Sample s in samples)
            {
                counts.TryGetValue(s.Owner, out int n);
                counts[s.Owner] = n + 1;
            }

            if (counts.Count > 1 && depth < MaxCuts && BestCut(samples, counts, targets, out Vector3 normal, out float distance))
            {
                List<Vertex> front = new List<Vertex>(), back = new List<Vertex>();
                HullPieceSplitter.Cut(polygon, normal, distance, front, back);
                if (front.Count >= 3 && back.Count >= 3)
                {
                    Assign(front, targets, parts, depth + 1);
                    Assign(back, targets, parts, depth + 1);
                    return;
                }
            }

            int owner = -1;
            foreach (KeyValuePair<int, int> c in counts)
                if (owner < 0 || c.Value > counts[owner]) owner = c.Key;
            HullPieceSplitter.AddFan(polygon, parts[owner]);
        }

        // The collider side that separates the owners best.
        private static bool BestCut(List<Sample> samples, Dictionary<int, int> counts, List<Target> targets, out Vector3 normal, out float distance)
        {
            normal = Vector3.zero;
            distance = 0f;
            float best = Mixing(counts, samples.Count) - 0.001f;
            bool found = false;
            Dictionary<int, int> front = new Dictionary<int, int>(), back = new Dictionary<int, int>();
            foreach (int owner in counts.Keys)
            {
                HullPieceSplitter.Shape shape = targets[owner].Shape;
                for (int k = 0; k < shape.Normals.Count; k++)
                {
                    front.Clear();
                    back.Clear();
                    int frontCount = 0;
                    foreach (Sample s in samples)
                    {
                        bool isFront = Vector3.Dot(shape.Normals[k], s.Point) > shape.Distances[k];
                        Dictionary<int, int> side = isFront ? front : back;
                        side.TryGetValue(s.Owner, out int n);
                        side[s.Owner] = n + 1;
                        if (isFront) frontCount++;
                    }
                    if (frontCount == 0 || frontCount == samples.Count) continue;
                    float mixing = Mixing(front, frontCount) + Mixing(back, samples.Count - frontCount);
                    if (mixing >= best) continue;
                    best = mixing;
                    normal = shape.Normals[k];
                    distance = shape.Distances[k];
                    found = true;
                }
            }
            return found;
        }

        // 0 when all samples have the same owner.
        private static float Mixing(Dictionary<int, int> counts, int total)
        {
            float squares = 0f;
            foreach (int n in counts.Values) squares += (float)n * n;
            return total - squares / total;
        }

        private static List<Sample> TakeSamples(List<Vertex> polygon, List<Target> targets)
        {
            List<Sample> samples = new List<Sample>();
            for (int i = 1; i + 1 < polygon.Count; i++)
            {
                Vector3 a = polygon[0].Position, b = polygon[i].Position, c = polygon[i + 1].Position;
                if (Vector3.Cross(b - a, c - a).magnitude < 1e-10f) continue;
                float longest = System.Math.Max((b - a).magnitude, System.Math.Max((c - a).magnitude, (c - b).magnitude));
                int side = System.Math.Max(3, System.Math.Min(MaxSamplesPerSide, (int)System.Math.Ceiling(longest / SampleSpacing)));
                for (int u = 0; u < side; u++)
                {
                    for (int v = 0; u + v < side; v++)
                    {
                        Vector3 p = a + (b - a) * ((u + 1f / 3f) / side) + (c - a) * ((v + 1f / 3f) / side);
                        samples.Add(new Sample { Point = p, Owner = Nearest(p, targets) });
                    }
                }
            }
            return samples;
        }

        private static int Nearest(Vector3 p, List<Target> targets)
        {
            int owner = 0;
            float best = float.MaxValue;
            for (int i = 0; i < targets.Count; i++)
            {
                if (best < float.MaxValue && BoxDistance(p, targets[i]) >= best) continue;
                float d = Distance(p, targets[i]);
                if (d < best - Tie)
                {
                    best = d;
                    owner = i;
                }
            }
            return owner;
        }

        // Below zero inside the collider.
        private static float Distance(Vector3 p, Target target)
        {
            float side = float.MinValue;
            for (int k = 0; k < target.Shape.Normals.Count; k++)
                side = System.Math.Max(side, Vector3.Dot(target.Shape.Normals[k], p) - target.Shape.Distances[k]);
            // Colliders cut out of the hull are often open shells. Their sides alone don't close them, the box does.
            if (side <= 0f && BoxDistance(p, target) <= 0f) return side;

            float best = float.MaxValue;
            for (int i = 0; i + 2 < target.Corners.Length; i += 3)
            {
                Vector3 d = p - ClosestOnTriangle(p, target.Corners[i], target.Corners[i + 1], target.Corners[i + 2]);
                best = System.Math.Min(best, Vector3.Dot(d, d));
            }
            return (float)System.Math.Sqrt(best);
        }

        private static float BoxDistance(Vector3 p, Target t)
        {
            float x = System.Math.Max(0f, System.Math.Max(t.Min.x - p.x, p.x - t.Max.x));
            float y = System.Math.Max(0f, System.Math.Max(t.Min.y - p.y, p.y - t.Max.y));
            float z = System.Math.Max(0f, System.Math.Max(t.Min.z - p.z, p.z - t.Max.z));
            float d = (float)System.Math.Sqrt(x * x + y * y + z * z);
            return d > 0f ? d : float.MinValue;     // inside the box: always look closer
        }

        internal static Vector3 ClosestOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f) return b + (c - b) * ((d4 - d3) / (d4 - d3 + d5 - d6));
            float sum = va + vb + vc;
            return sum == 0f ? a : a + ab * (vb / sum) + ac * (vc / sum);
        }
    }
}
#endif
