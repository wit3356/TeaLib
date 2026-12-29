// MeshPartFinder - finds the separate parts of a mesh (like Blender's "Separate by Loose Parts").
//
// Triangles that share a corner position belong together. Parts that sit inside one another are joined afterwards,
// so the inner and outer shell of one nozzle stay one part.
// Editor tool only, used by HullPartSplitTool.

#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;

namespace AndrakeHullBreakup
{
    public static class MeshPartFinder
    {
        // Returns the part number of every triangle, 0 .. partCount-1. weld: corners closer than about this are the same.
        public static int[] Find(Vector3[] positions, int[] triangles, float weld, out int partCount)
        {
            // Corners at the same place get the same id (a mesh has several vertices there at hard edges and UV seams).
            Dictionary<System.ValueTuple<long, long, long>, int> known = new Dictionary<System.ValueTuple<long, long, long>, int>();
            int[] corner = new int[positions.Length];
            for (int i = 0; i < positions.Length; i++)
            {
                Vector3 p = positions[i];
                System.ValueTuple<long, long, long> key = System.ValueTuple.Create(Round(p.x / weld), Round(p.y / weld), Round(p.z / weld));
                if (!known.TryGetValue(key, out corner[i]))
                {
                    corner[i] = known.Count;
                    known.Add(key, corner[i]);
                }
            }

            int[] parent = new int[known.Count];
            for (int i = 0; i < parent.Length; i++) parent[i] = i;
            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                Join(parent, corner[triangles[i]], corner[triangles[i + 1]]);
                Join(parent, corner[triangles[i]], corner[triangles[i + 2]]);
            }

            // Box around each part.
            Dictionary<int, int> index = new Dictionary<int, int>();
            List<Vector3> min = new List<Vector3>(), max = new List<Vector3>();
            int[] result = new int[triangles.Length / 3];
            for (int t = 0; t < result.Length; t++)
            {
                int root = Root(parent, corner[triangles[t * 3]]);
                if (!index.TryGetValue(root, out int part))
                {
                    part = index.Count;
                    index.Add(root, part);
                    min.Add(positions[triangles[t * 3]]);
                    max.Add(positions[triangles[t * 3]]);
                }
                result[t] = part;
                for (int k = 0; k < 3; k++)
                {
                    min[part] = Min(min[part], positions[triangles[t * 3 + k]]);
                    max[part] = Max(max[part], positions[triangles[t * 3 + k]]);
                }
            }

            // Join a part into another one when its middle lies inside the other's box.
            int[] joined = new int[index.Count];
            for (int i = 0; i < joined.Length; i++) joined[i] = i;
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int a = 0; a < joined.Length; a++)
                {
                    if (joined[a] != a) continue;
                    for (int b = 0; b < joined.Length; b++)
                    {
                        if (a == b || joined[b] != b || !Inside((min[b] + max[b]) * 0.5f, min[a], max[a], weld)) continue;
                        joined[b] = a;
                        min[a] = Min(min[a], min[b]);
                        max[a] = Max(max[a], max[b]);
                        changed = true;
                    }
                }
            }

            Dictionary<int, int> number = new Dictionary<int, int>();
            for (int t = 0; t < result.Length; t++)
            {
                int root = Root(joined, result[t]);
                if (!number.TryGetValue(root, out int part))
                {
                    part = number.Count;
                    number.Add(root, part);
                }
                result[t] = part;
            }
            partCount = number.Count;
            return result;
        }

        private static long Round(float value)
        {
            return (long)System.Math.Round(value);
        }

        private static int Root(int[] parent, int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }

        private static void Join(int[] parent, int a, int b)
        {
            a = Root(parent, a);
            b = Root(parent, b);
            if (a != b) parent[b] = a;
        }

        private static bool Inside(Vector3 p, Vector3 min, Vector3 max, float slack)
        {
            return p.x >= min.x - slack && p.y >= min.y - slack && p.z >= min.z - slack
                && p.x <= max.x + slack && p.y <= max.y + slack && p.z <= max.z + slack;
        }

        private static Vector3 Min(Vector3 a, Vector3 b)
        {
            return new Vector3(System.Math.Min(a.x, b.x), System.Math.Min(a.y, b.y), System.Math.Min(a.z, b.z));
        }

        private static Vector3 Max(Vector3 a, Vector3 b)
        {
            return new Vector3(System.Math.Max(a.x, b.x), System.Math.Max(a.y, b.y), System.Math.Max(a.z, b.z));
        }
    }
}
#endif
