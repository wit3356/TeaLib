// ResizableStand - stretches the stand of a turret (or any other mount) to fill the socket it is fitted in.
//
// Put it on the root of the component prefab, next to the weapon component, and list the corner bones.
// Same idea as vanilla Ships.SocketBezelSizer (OSP hangars), but vanilla only calls that one from the hangar
// classes, so on a turret it would never run. This component runs by itself and needs no patches.
//
// How it works:
//   HullSocket.SetComponent instantiates the prefab as a child of the socket, so the socket is already the parent
//   when Awake runs. Growth = socket size - HullComponent.Size (never negative, like vanilla), 1 cell = 0.25 units.
//   Each bone moves outwards by half the growth, away from the middle of the turret. The direction comes from where
//   the bone stands, measured in the turret's own space, so bone names, order and axes don't matter.
//
// Visual only: the hitbox is the socket's own BoxCollider, which vanilla already sizes to the socket.
// Nothing to sync: every machine works it out from the hull prefab. Skipped on a headless server.

using System.Collections.Generic;
using Ships;
using UnityEngine;
using UnityEngine.Rendering;

namespace AndrakeResizableStand
{
    [DisallowMultipleComponent]
    public class ResizableStand : MonoBehaviour
    {
        private const float CellSize = 0.25f;     // HullSocket.Awake: collider size = _size * 0.25
        private const float CentreTolerance = 0.01f;

        [Tooltip("The corner bones of the stand, any order. Model the stand at exactly the component's Size. " +
                 "A bone on the centre line of an axis does not move along that axis. " +
                 "Do not list the root bone, or a bone that is a child of another listed bone.")]
        [SerializeField] private Transform[] _bones = new Transform[4];

        private void Awake()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;

            HullSocket socket = GetComponentInParent<HullSocket>();
            HullComponent component = GetComponent<HullComponent>();
            if (socket == null) return;           // not fitted on a hull: keep the modelled size
            if (component == null)
            {
                Debug.LogWarning($"{ResizableStandEntry.LogTag} '{name}': no HullComponent on this object, stand not resized.");
                return;
            }

            Vector3Int grow = socket.Size.Dimensions - component.Size;
            float x = Mathf.Max(0, grow.x) * CellSize / 2f;
            float z = Mathf.Max(0, grow.z) * CellSize / 2f;
            if (x <= 0f && z <= 0f) return;

            foreach (Transform bone in _bones)
            {
                if (bone == null) continue;
                Vector3 local = transform.InverseTransformPoint(bone.position);
                local.x += Side(local.x) * x;
                local.z += Side(local.z) * z;
                bone.position = transform.TransformPoint(local);
            }

            GrowBounds(Mathf.Max(x, z));
        }

        private static float Side(float value)
        {
            return Mathf.Abs(value) < CentreTolerance ? 0f : Mathf.Sign(value);
        }

        // Unity culls a skinned mesh by its imported bounds, which don't follow the bones.
        // Without this a stretched stand could vanish at the edge of the screen.
        private void GrowBounds(float distance)
        {
            var bones = new HashSet<Transform>(_bones);
            bones.Remove(null);

            foreach (SkinnedMeshRenderer renderer in GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!bones.Overlaps(renderer.bones)) continue;

                Transform space = renderer.rootBone != null ? renderer.rootBone : renderer.transform;
                Vector3 scale = space.lossyScale;
                float smallest = Mathf.Min(Mathf.Abs(scale.x), Mathf.Min(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
                if (smallest <= 0f) continue;

                Bounds bounds = renderer.localBounds;
                bounds.Expand(2f * distance / smallest);
                renderer.localBounds = bounds;
            }
        }
    }
}
