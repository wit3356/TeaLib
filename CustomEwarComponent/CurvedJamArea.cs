using System;
using System.Collections.Generic;
using System.Reflection;
using Game.EWar;
using Game.Sensors;
using HarmonyLib;
using UnityEngine;

namespace CustomEwarComponent
{
    /// <summary>
    /// Marker + helpers for curved (paraboloid) jamming areas.
    /// Added at runtime to a pooled ActiveEWarEffect by HummingEWarFollowingMuzzle (server side)
    /// and deactivated when the effect is stopped/repooled (NetworkPoolable.CompleteRepool calls
    /// SetActive(false) -> OnDisable), so vanilla reuse is never affected.
    ///
    /// Shape: half-width(z) = (A * z) ^ Exponent, z = distance along the axis (game units).
    /// Exponent 0.5 -> y^2 = A*x (parabola, A as read from a graph in game units).
    /// Exponent 1   -> y = A*x (straight cone, A = tan(half-angle)).
    /// General: y^(1/Exponent) = A*x.
    /// </summary>
    public class CurvedJamArea : MonoBehaviour
    {
        public bool Active { get; private set; }
        public float A { get; private set; }
        public float Exponent { get; private set; }
        public bool DebugLog { get; private set; }

        /// <summary>Number of active markers in the scene. 0 -> the patch returns immediately.</summary>
        public static int ActiveCount { get; private set; }

        // Effect values, read once per activation on the first evaluation. Safe to read from the
        // effect then: OnUnpooled resets the 2 s cycle accumulator, so the first collection cycle
        // runs >= 2 s after spawn - long after SetParams was applied (host RPC / dedicated direct).
        private bool _paramsCached;
        private bool _paramsValid;
        private float _maxRange;

        public void Activate(float curveA, float exponent, bool debugLog = false)
        {
            A = Mathf.Max(0.0001f, curveA);
            Exponent = Mathf.Max(0.01f, exponent);
            DebugLog = debugLog;
            _paramsCached = false;
            if (!Active)
                ActiveCount++;
            Active = true;
        }

        public void Deactivate()
        {
            if (Active)
                ActiveCount = Mathf.Max(0, ActiveCount - 1);
            Active = false;
            _paramsCached = false;
        }

        // Effect returned to the pool (CompleteRepool -> SetActive(false)).
        private void OnDisable() => Deactivate();

        private void OnDestroy() => Deactivate();

        /// <summary>Half-width at distance z: (A * z) ^ exponent. y^2 = A*x for exponent 0.5.</summary>
        public static float WidthAt(float z, float curveA, float exponent)
        {
            if (z <= 0f)
                return 0f;
            return Mathf.Pow(curveA * z, exponent);
        }

        /// <summary>
        /// Full replacement of ActiveEWarEffect.CanSeeTarget for marked effects (server):
        /// vanilla range check + curve instead of cone angle + vanilla line-of-sight check.
        /// Returns null when the curve can't be used (caller then runs vanilla).
        /// </summary>
        public bool? Evaluate(ActiveEWarEffect effect, Vector3 targetPos, string targetName = null)
        {
            if (!_paramsCached)
                CacheParams(effect);
            if (!_paramsValid)
                return null;

            Transform t = effect.transform;
            Vector3 pos = t.position;
            Vector3 delta = targetPos - pos;

            // Vanilla range check (not logged: too spammy).
            if (delta.magnitude > _maxRange)
                return false;

            Vector3 local = Quaternion.Inverse(t.rotation) * delta;
            if (local.z <= 0f)
            {
                if (DebugLog)
                    Debug.Log($"[CurvedJam] {targetName ?? "target"}: BEHIND emitter (along {local.z * 10f:0} m) -> OUT");
                return false;
            }

            // local.z <= _maxRange is guaranteed by the range check above.
            float lateral = new Vector2(local.x, local.y).magnitude;
            float width = WidthAt(local.z, A, Exponent);
            bool inside = lateral <= width;

            if (DebugLog)
            {
                float angle = Mathf.Atan2(lateral, local.z) * Mathf.Rad2Deg;
                Debug.Log($"[CurvedJam] {targetName ?? "target"}: along {local.z * 10f:0} m, off-axis {lateral * 10f:0} m ({angle:0.0} deg), curve half-width there {width * 10f:0} m -> {(inside ? "IN (jammed)" : "OUT (not jammed)")}");
            }

            if (!inside)
                return false;

            // Same line-of-sight test as vanilla CanSeeTarget (layer 512, triggers ignored).
            return !Physics.Linecast(pos, targetPos, 512, QueryTriggerInteraction.Ignore);
        }

        private void CacheParams(ActiveEWarEffect effect)
        {
            _paramsCached = true;
            _paramsValid = false;

            float range, falloff;
            if (!TryGetFloat(effect, _maxRangeField, out range) || range <= 0f
                || !TryGetFloat(effect, _falloffField, out falloff))
            {
                if (!_loggedReflection)
                {
                    _loggedReflection = true;
                    Debug.LogWarning("[CustomEwarComponent] Could not read ActiveEWarEffect range/falloff - curved jamming disabled, normal cone used.");
                }
                return;
            }

            // GetPowerAtPoint = power * (1 - (falloff * angle/coneFov)^2), not clamped anywhere
            // (ActiveJammingEffect -> JammedVolume.GetJammingPower). The curve exceeds coneFov near
            // the ship, so any falloff would give NEGATIVE jamming power there. Vanilla cone keeps
            // angle/coneFov <= 1, so fall back to it.
            if (Mathf.Abs(falloff) > 0.0001f)
            {
                if (!_loggedFalloff)
                {
                    _loggedFalloff = true;
                    Debug.LogWarning($"[CustomEwarComponent] Curved jammer has Edge Falloff {falloff} (must be 0) - using the normal cone for it.");
                }
                return;
            }

            _maxRange = range;
            _paramsValid = true;
        }

        // ------------------------------------------------------------------ reflection

        private static readonly FieldInfo _maxRangeField = AccessTools.Field(typeof(ActiveEWarEffect), "_maxRange");
        private static readonly FieldInfo _falloffField = AccessTools.Field(typeof(ActiveEWarEffect), "_edgeFalloff");
        private static readonly FieldInfo _areaDisplayField = AccessTools.Field(typeof(ActiveEWarEffect), "_areaDisplay");

        private static bool _loggedReflection;
        private static bool _loggedFalloff;

        private static bool TryGetFloat(ActiveEWarEffect effect, FieldInfo field, out float value)
        {
            value = 0f;
            if (effect == null || field == null)
                return false;
            try
            {
                value = (float)field.GetValue(effect);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ------------------------------------------------------------------ display (every machine)

        public static MeshFilter GetAreaDisplay(ActiveEWarEffect effect)
        {
            if (effect == null || _areaDisplayField == null)
                return null;
            try
            {
                return _areaDisplayField.GetValue(effect) as MeshFilter;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>False when the server refuses the curve for this effect (Edge Falloff != 0), so the
        /// map must keep the vanilla cone. Only valid once the display is active (params applied).</summary>
        public static bool CurveAllowedOnEffect(ActiveEWarEffect effect)
        {
            float falloff;
            return TryGetFloat(effect, _falloffField, out falloff) && Mathf.Abs(falloff) <= 0.0001f;
        }

        private static readonly Dictionary<string, Mesh> _meshCache = new Dictionary<string, Mesh>();

        /// <summary>Replaces the vanilla cone mesh with the curved one. Display only.
        /// Returns the applied mesh, or null if the display isn't shown/created yet.
        /// Vanilla OnRepooled nulls the mesh and rebuilds its own cone for the next user.</summary>
        public static Mesh ApplyDisplay(ActiveEWarEffect effect, MeshFilter mf, float curveA, float exponent, int rings = 6, int sides = 30, bool flatShading = false)
        {
            if (mf == null || !mf.gameObject.activeSelf)
                return null; // not shown on this machine (enemy) or not created yet

            float maxRange;
            if (!TryGetFloat(effect, _maxRangeField, out maxRange) || maxRange <= 0f)
                return null;

            // Vanilla places the cone display child at local (0,0,10); compensate so the curve starts at the emitter.
            float offsetZ = mf.transform.localPosition.z;
            rings = Mathf.Clamp(rings, 1, 64);
            sides = Mathf.Clamp(sides, 6, 64);
            string key = $"{maxRange:F2}|{curveA:F4}|{exponent:F3}|{offsetZ:F2}|{rings}|{sides}|{(flatShading ? 1 : 0)}";

            Mesh mesh;
            if (!_meshCache.TryGetValue(key, out mesh) || mesh == null)
            {
                mesh = BuildMesh(maxRange, curveA, exponent, offsetZ, rings, sides, flatShading);
                _meshCache[key] = mesh;
            }
            mf.sharedMesh = mesh;
            return mesh;
        }

        /// <summary>
        /// Built like vanilla ProceduralMesh.CreateCone(..., endcaps: true, reverseWinding: true):
        /// single-sided inward-facing triangles, explicit inward radial normals (z = 0),
        /// all-zero UVs (the jamming shader does not use UVs), far end cap. Only difference:
        /// several rings following the curve instead of two (fewer rings = more vanilla-like facets).
        /// </summary>
        private static Mesh BuildMesh(float maxRange, float curveA, float exponent, float offsetZ, int rings, int sides, bool flatShading)
        {
            // rings: along the axis (ring 0 = emitter, radius 0). Few rings = long facets = vanilla-like streaks.
            // sides: around the axis, vanilla uses 30.

            float step = Mathf.PI * 2f / sides;
            int ringVerts = (rings + 1) * sides;
            int capCentre = ringVerts;
            int capRing = capCentre + 1;
            int vertCount = capRing + sides;

            var verts = new Vector3[vertCount];
            var normals = new Vector3[vertCount];
            var tris = new List<int>(rings * sides * 6 + sides * 3);

            // Side rings. Denser near the emitter where the curve bends most.
            for (int i = 0; i <= rings; i++)
            {
                float f = (float)i / rings;
                float z = maxRange * f * f;
                float r = WidthAt(z, curveA, exponent);
                for (int s = 0; s < sides; s++)
                {
                    float c = Mathf.Cos(step * s), sn = Mathf.Sin(step * s);
                    int v = i * sides + s;
                    verts[v] = new Vector3(c * r, sn * r, z - offsetZ);
                    normals[v] = new Vector3(-c, -sn, 0f); // inward, like vanilla reverseWinding
                }
            }

            // Side quads, vanilla reverse winding: (near_i, far_i, far_i+1), (near_i+1, near_i, far_i+1)
            for (int i = 0; i < rings; i++)
            {
                int near = i * sides;
                int far = (i + 1) * sides;
                for (int s = 0; s < sides; s++)
                {
                    int s1 = (s + 1) % sides;
                    tris.Add(near + s); tris.Add(far + s); tris.Add(far + s1);
                    tris.Add(near + s1); tris.Add(near + s); tris.Add(far + s1);
                }
            }

            // Far end cap (vanilla: centre normal -Z with reverseWinding, ring normals radial inward).
            float rEnd = WidthAt(maxRange, curveA, exponent);
            verts[capCentre] = new Vector3(0f, 0f, maxRange - offsetZ);
            normals[capCentre] = new Vector3(0f, 0f, -1f);
            for (int s = 0; s < sides; s++)
            {
                float c = Mathf.Cos(step * s), sn = Mathf.Sin(step * s);
                verts[capRing + s] = new Vector3(c * rEnd, sn * rEnd, maxRange - offsetZ);
                normals[capRing + s] = new Vector3(-c, -sn, 0f);
            }
            // MakeCircleTrianglesWithCenter(..., reverseWinding: true)
            for (int s = 0; s < sides - 1; s++)
            {
                tris.Add(capCentre); tris.Add(capRing + s + 1); tris.Add(capRing + s);
            }
            tris.Add(capCentre); tris.Add(capRing); tris.Add(capRing + sides - 1);

            var mesh = new Mesh { name = "CurvedJamArea" };

            if (flatShading)
            {
                // Every triangle gets its own 3 vertices and one face normal -> hard facets.
                // Face normal is oriented the same way as the smooth (inward) normals.
                int triCount = tris.Count;
                var fv = new Vector3[triCount];
                var fn = new Vector3[triCount];
                var ft = new int[triCount];
                for (int t = 0; t < triCount; t += 3)
                {
                    int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
                    Vector3 a = verts[i0], b = verts[i1], c = verts[i2];
                    Vector3 n = Vector3.Cross(b - a, c - a);
                    Vector3 want = normals[i0] + normals[i1] + normals[i2];
                    if (Vector3.Dot(n, want) < 0f)
                        n = -n;
                    n = n.sqrMagnitude > 1e-12f ? n.normalized : want.normalized;

                    fv[t] = a; fv[t + 1] = b; fv[t + 2] = c;
                    fn[t] = n; fn[t + 1] = n; fn[t + 2] = n;
                    ft[t] = t; ft[t + 1] = t + 1; ft[t + 2] = t + 2;
                }
                mesh.vertices = fv;
                mesh.normals = fn;
                mesh.uv = new Vector2[triCount]; // all zero, like vanilla
                mesh.triangles = ft;
            }
            else
            {
                mesh.vertices = verts;
                mesh.normals = normals;
                mesh.uv = new Vector2[vertCount]; // all zero, like vanilla
                mesh.triangles = tris.ToArray();
            }

            mesh.RecalculateBounds();
            return mesh;
        }
    }

    /// <summary>
    /// Prefix on ActiveEWarEffect.CanSeeTarget (no jammer subclass overrides it).
    /// Unmarked effects (vanilla, other mods): returns true -> original runs untouched.
    /// Marked effects: full replacement (range + curve + vanilla line of sight), original skipped.
    /// Any exception -> logged once, vanilla runs (never breaks the vanilla sweep).
    /// </summary>
    [HarmonyPatch(typeof(ActiveEWarEffect), "CanSeeTarget", new Type[] { typeof(IEWarTarget) })]
    internal static class CurvedJamCanSeeTargetPatch
    {
        private static bool _loggedException;

        // 'target' = parameter name of ActiveEWarEffect.CanSeeTarget(IEWarTarget target).
        private static bool Prefix(ActiveEWarEffect __instance, IEWarTarget target, ref bool __result)
        {
            if (CurvedJamArea.ActiveCount == 0 || __instance == null || target == null)
                return true; // nothing curved firing anywhere -> vanilla, no GetComponent

            try
            {
                CurvedJamArea area = __instance.GetComponent<CurvedJamArea>();
                if (area == null || !area.Active)
                    return true; // not ours -> vanilla

                string name = null;
                if (area.DebugLog)
                {
                    Component c = target as Component;
                    name = c != null ? c.transform.root.name : target.ToString();
                }

                bool? result = area.Evaluate(__instance, target.Position, name);
                if (!result.HasValue)
                    return true; // fail safe -> vanilla

                __result = result.Value;
                return false;
            }
            catch (Exception ex)
            {
                if (!_loggedException)
                {
                    _loggedException = true;
                    Debug.LogError("[CustomEwarComponent] Curved CanSeeTarget failed - using vanilla for this check (logged once).\n" + ex);
                }
                return true;
            }
        }
    }

    /// <summary>
    /// Display-only helper on the effect (every machine that shows the area). Keeps the curved mesh
    /// applied even if the game builds/rebuilds the area display later. Stops on repool.
    /// </summary>
    public class CurvedJamDisplay : MonoBehaviour
    {
        private ActiveEWarEffect _effect;
        private MeshFilter _mf;
        private Mesh _applied;
        private bool _active;
        private float _a, _exponent;
        private int _rings, _sides;
        private bool _flat;

        /// <summary>True while the helper keeps the curved mesh applied (or waits for the display).</summary>
        public bool IsRunning => _active;

        /// <summary>True when the last check refused the curve (Edge Falloff != 0 on the effect).
        /// Reset by Begin and on repool. The muzzle re-calls Begin while firing, so a transient
        /// refusal heals itself.</summary>
        public bool Refused { get; private set; }

        public void Begin(ActiveEWarEffect effect, float curveA, float exponent, int rings, int sides, bool flat)
        {
            _effect = effect;
            _mf = CurvedJamArea.GetAreaDisplay(effect); // serialized field, constant per effect
            _a = curveA; _exponent = exponent; _rings = rings; _sides = sides; _flat = flat;
            _applied = null;
            Refused = false;
            _active = _mf != null;
            TryApply();
        }

        private void LateUpdate()
        {
            if (!_active)
                return;
            // Reference compare (no string alloc). Unity null also catches a destroyed cached mesh.
            if (_applied != null && _mf.sharedMesh == _applied)
                return;
            TryApply();
        }

        private void TryApply()
        {
            if (_mf == null || !_mf.gameObject.activeSelf)
            {
                _applied = null; // display not built yet (or enemy) -> retry next frame
                return;
            }
            if (!CurvedJamArea.CurveAllowedOnEffect(_effect))
            {
                _active = false; // server jams with the cone -> keep the vanilla mesh
                _applied = null;
                Refused = true;
                return;
            }
            _applied = CurvedJamArea.ApplyDisplay(_effect, _mf, _a, _exponent, _rings, _sides, _flat);
        }

        // Effect returned to the pool (CompleteRepool: OnRepooled resets the mesh, then SetActive(false)).
        private void OnDisable()
        {
            _active = false;
            _applied = null;
            Refused = false;
        }
    }
}
