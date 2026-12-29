// HullPieceSplitter - sorts the faces of one collider into "outside" (hull texture) and "inside" (touching or inside
// another collider). A face that is only partly covered is cut along the other collider's sides.
//
// Each collider is treated as convex, which convex MeshColliders are. A concave one can miss some inside faces.
// Editor tool only, used by HullBreakupBuilder and HullMeshCutter.

#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;

namespace AndrakeHullBreakup
{
    public static class HullPieceSplitter
    {
        private const float Epsilon = 1e-5f;

        public struct Vertex : System.IEquatable<Vertex>
        {
            public Vector3 Position;
            public Vector3 Normal;
            public Vector4 Tangent;
            public Vector4 Color;
            public Vector2 UV;
            public Vector2 UV1;
            public Vector2 UV2;
            public Vector2 UV3;

            public static Vertex Lerp(Vertex a, Vertex b, float t)
            {
                return new Vertex
                {
                    Position = a.Position + (b.Position - a.Position) * t,
                    Normal = a.Normal + (b.Normal - a.Normal) * t,
                    Tangent = a.Tangent + (b.Tangent - a.Tangent) * t,
                    Color = a.Color + (b.Color - a.Color) * t,
                    UV = a.UV + (b.UV - a.UV) * t,
                    UV1 = a.UV1 + (b.UV1 - a.UV1) * t,
                    UV2 = a.UV2 + (b.UV2 - a.UV2) * t,
                    UV3 = a.UV3 + (b.UV3 - a.UV3) * t
                };
            }

            public bool Equals(Vertex o)
            {
                return Position.Equals(o.Position) && Normal.Equals(o.Normal) && UV.Equals(o.UV) && Tangent.Equals(o.Tangent)
                    && Color.Equals(o.Color) && UV1.Equals(o.UV1) && UV2.Equals(o.UV2) && UV3.Equals(o.UV3);
            }

            public override bool Equals(object o)
            {
                return o is Vertex && Equals((Vertex)o);
            }

            public override int GetHashCode()
            {
                return unchecked(((Position.GetHashCode() * 397) ^ Normal.GetHashCode()) * 397 ^ UV.GetHashCode());
            }
        }

        // The sides of a convex shape: a point is inside when Dot(normal, point) < distance for all of them.
        public class Shape
        {
            public readonly List<Vector3> Normals = new List<Vector3>();
            public readonly List<float> Distances = new List<float>();
        }

        public static Shape MakeShape(List<Vertex> triangles)
        {
            Shape shape = new Shape();
            for (int i = 0; i + 2 < triangles.Count; i += 3)
            {
                if (!FaceNormal(triangles[i], triangles[i + 1], triangles[i + 2], out Vector3 n)) continue;
                float d = Vector3.Dot(n, triangles[i].Position);
                bool known = false;
                for (int k = 0; k < shape.Normals.Count && !known; k++)
                    known = Vector3.Dot(shape.Normals[k], n) > 0.99999f && Mathf.Abs(shape.Distances[k] - d) < 0.001f;
                if (known) continue;
                shape.Normals.Add(n);
                shape.Distances.Add(d);
            }
            return shape;
        }

        // triangles: 3 vertices per triangle. gap: colliders closer than this count as touching.
        public static void Split(List<Vertex> triangles, List<Shape> others, float gap, List<Vertex> outside, List<Vertex> inside)
        {
            for (int i = 0; i + 2 < triangles.Count; i += 3)
            {
                if (!FaceNormal(triangles[i], triangles[i + 1], triangles[i + 2], out Vector3 n)) continue;

                List<List<Vertex>> open = new List<List<Vertex>> { new List<Vertex> { triangles[i], triangles[i + 1], triangles[i + 2] } };
                foreach (Shape other in others)
                {
                    List<List<Vertex>> next = new List<List<Vertex>>();
                    foreach (List<Vertex> polygon in open)
                    {
                        List<List<Vertex>> uncovered = new List<List<Vertex>>();
                        List<Vertex> covered = Cover(polygon, n * gap, other, uncovered);
                        if (covered == null) next.Add(polygon);         // untouched: keep it in one part
                        else
                        {
                            AddFan(covered, inside);
                            next.AddRange(uncovered);
                        }
                    }
                    open = next;
                }
                foreach (List<Vertex> polygon in open) AddFan(polygon, outside);
            }
        }

        // For a collider in a group: faces that touch a collider of the same group are inside the piece and left out.
        public static void SplitGrouped(List<Vertex> triangles, List<Shape> others, List<Shape> sameGroup, float gap,
            List<Vertex> outside, List<Vertex> inside)
        {
            if (sameGroup.Count == 0)
            {
                Split(triangles, others, gap, outside, inside);
                return;
            }
            List<Vertex> visible = new List<Vertex>(), hidden = new List<Vertex>();
            Split(triangles, sameGroup, gap, visible, hidden);
            Split(visible, others, gap, outside, inside);
        }

        // Returns the part of the polygon that is inside the shape once pushed outward, or null. The rest goes to uncovered.
        private static List<Vertex> Cover(List<Vertex> polygon, Vector3 push, Shape shape, List<List<Vertex>> uncovered)
        {
            if (shape.Normals.Count < 4) return null;
            List<Vertex> rest = polygon;
            for (int k = 0; k < shape.Normals.Count; k++)
            {
                List<Vertex> front = new List<Vertex>(), back = new List<Vertex>();
                float distance = shape.Distances[k] - Vector3.Dot(shape.Normals[k], push);
                Cut(rest, shape.Normals[k], distance, front, back);
                if (back.Count < 3) return null;
                if (front.Count >= 3) uncovered.Add(front);
                rest = back;
            }
            return rest;
        }

        internal static void Cut(List<Vertex> polygon, Vector3 normal, float distance, List<Vertex> front, List<Vertex> back)
        {
            bool anyFront = false, anyBack = false;
            for (int i = 0; i < polygon.Count; i++)
            {
                Vertex a = polygon[i], b = polygon[(i + 1) % polygon.Count];
                float da = Vector3.Dot(normal, a.Position) - distance, db = Vector3.Dot(normal, b.Position) - distance;
                if (da > Epsilon) anyFront = true;
                if (da < -Epsilon) anyBack = true;
                if (da >= -Epsilon) front.Add(a);
                if (da <= Epsilon) back.Add(a);
                if ((da > Epsilon && db < -Epsilon) || (da < -Epsilon && db > Epsilon))
                {
                    Vertex mid = Vertex.Lerp(a, b, da / (da - db));
                    front.Add(mid);
                    back.Add(mid);
                }
            }
            if (!anyFront) front.Clear();
            if (!anyBack) back.Clear();
        }

        internal static void AddFan(List<Vertex> polygon, List<Vertex> triangles)
        {
            for (int i = 1; i + 1 < polygon.Count; i++)
            {
                if (!FaceNormal(polygon[0], polygon[i], polygon[i + 1], out _)) continue;
                triangles.Add(polygon[0]);
                triangles.Add(polygon[i]);
                triangles.Add(polygon[i + 1]);
            }
        }

        private static bool FaceNormal(Vertex a, Vertex b, Vertex c, out Vector3 normal)
        {
            Vector3 cross = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            float length = cross.magnitude;
            normal = length > 1e-10f ? cross / length : Vector3.zero;
            return length > 1e-10f;
        }
    }
}
#endif
