// WireRegistry - server-side list of intact wires, so reported explosions can be tested
// against them. WireUtil - small geometry / helper functions.

using System.Collections.Generic;
using Mirror;
using Munitions.ModularMissiles;
using UnityEngine;

namespace AndrakeWireSeeker
{
    // Which vanilla explosion path reported the blast; each has its own wire damage value.
    public enum WireExplosionType
    {
        Area,          // MunitionsHelpers.HitAllDamageableInArea: modular frag warheads, splash/cluster shells, mods using it
        AoEModule,     // AOEExplosionEffectModule.Play
        LegacyFrag,    // MissileFragmentationWarhead.Detonate
        AirburstFlak,  // LightweightAirburstFragShell.Detonate
        Proximity      // LightweightProximityShell.Detonate
    }

    internal static class WireRegistry
    {
        private static readonly List<RuntimeWireCommandSeeker> _active = new List<RuntimeWireCommandSeeker>();
        private static readonly List<RuntimeWireCommandSeeker> _snapshot = new List<RuntimeWireCommandSeeker>();

        public static void Register(RuntimeWireCommandSeeker seeker)
        {
            if (seeker != null && !_active.Contains(seeker))
                _active.Add(seeker);
        }

        public static void Unregister(RuntimeWireCommandSeeker seeker)
        {
            _active.Remove(seeker);
        }

        // Explosion with a full sphere of effect.
        public static void ReportSphere(Vector3 center, float radius, WireExplosionType type)
        {
            if (!NetworkServer.active || radius <= 0f || !TakeSnapshot()) return;
            for (int i = 0; i < _snapshot.Count; i++)
                _snapshot[i].TestExplosionSphere(center, radius, type);
        }

        // Directed burst: cone from apex along direction, halfAngle in degrees, given length.
        public static void ReportCone(Vector3 apex, Vector3 direction, float halfAngleDeg, float length, WireExplosionType type)
        {
            if (!NetworkServer.active || length <= 0f || !TakeSnapshot()) return;
            for (int i = 0; i < _snapshot.Count; i++)
                _snapshot[i].TestExplosionCone(apex, direction, halfAngleDeg, length, type);
        }

        // Copy so seekers can unregister themselves (when cut) during the loop.
        private static bool TakeSnapshot()
        {
            if (_active.Count == 0) return false;
            _active.RemoveAll(s => s == null);
            _snapshot.Clear();
            _snapshot.AddRange(_active);
            return _snapshot.Count > 0;
        }
    }

    internal static class WireUtil
    {
        // Null, or a destroyed Unity object behind an interface reference.
        public static bool IsGone(object obj)
        {
            if (obj == null) return true;
            Object unityObj = obj as Object;
            return !ReferenceEquals(unityObj, null) && unityObj == null;
        }

        // True if the munition is a modular missile with a non-jammable wire seeker.
        public static bool IsNonJammableWireMissile(object munition)
        {
            ModularMissile missile = munition as ModularMissile;
            if (missile == null) return false;
            foreach (var seeker in missile.GetSeekers())
            {
                WireCommandSeekerDescriptor wire = seeker as WireCommandSeekerDescriptor;
                if (wire != null && !wire.Jammable) return true;
            }
            return false;
        }

        public static float DistancePointToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float lenSq = ab.sqrMagnitude;
            if (lenSq < 1e-8f) return Vector3.Distance(p, a);
            float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / lenSq);
            return Vector3.Distance(p, a + ab * t);
        }

        // Does a cone (apex, direction, half-angle, length) touch the segment a-b?
        // Exact for the "within length" part; the angle test samples the part of the segment
        // that lies within 'length' of the apex (24 samples + the closest point). A very
        // narrow cone could slip between samples on a long crossing; good enough for bursts.
        public static bool ConeTouchesSegment(Vector3 apex, Vector3 direction, float halfAngleDeg, float length, Vector3 a, Vector3 b)
        {
            if (length <= 0f) return false;
            if (halfAngleDeg >= 180f || direction.sqrMagnitude < 1e-8f)
                return DistancePointToSegment(apex, a, b) <= length;

            Vector3 dir = direction.normalized;
            Vector3 d = b - a;
            float aCoef = d.sqrMagnitude;
            if (aCoef < 1e-8f)
                return PointInCone(a, apex, dir, halfAngleDeg, length);

            // Part of the segment inside the sphere of radius 'length' around the apex.
            Vector3 f = a - apex;
            float bCoef = 2f * Vector3.Dot(f, d);
            float cCoef = f.sqrMagnitude - length * length;
            float disc = bCoef * bCoef - 4f * aCoef * cCoef;
            if (disc < 0f) return false;
            float sq = Mathf.Sqrt(disc);
            float tEnter = (-bCoef - sq) / (2f * aCoef);
            float tExit = (-bCoef + sq) / (2f * aCoef);
            if (tExit < 0f || tEnter > 1f) return false;
            float t0 = Mathf.Clamp01(tEnter);
            float t1 = Mathf.Clamp01(tExit);

            // Closest point to the apex first (most likely hit), then samples.
            float tClosest = Mathf.Clamp(Vector3.Dot(apex - a, d) / aCoef, t0, t1);
            if (PointInCone(a + d * tClosest, apex, dir, halfAngleDeg, length)) return true;

            const int samples = 24;
            for (int i = 0; i <= samples; i++)
            {
                float t = Mathf.Lerp(t0, t1, i / (float)samples);
                if (PointInCone(a + d * t, apex, dir, halfAngleDeg, length)) return true;
            }
            return false;
        }

        private static bool PointInCone(Vector3 p, Vector3 apex, Vector3 dir, float halfAngleDeg, float length)
        {
            Vector3 v = p - apex;
            float m = v.magnitude;
            if (m <= 1e-4f) return true;
            if (m > length) return false;
            return Vector3.Angle(dir, v) <= halfAngleDeg;
        }
    }
}
