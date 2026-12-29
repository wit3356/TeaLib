// NestedSocketHost - opt-in marker for a component that carries its own sockets (e.g. PD mounts on a C5 turret roof).
//
// Unity setup (on the component prefab, e.g. the C5 turret):
//   - Add this script to the SAME GameObject as the turret's HullComponent (the prefab root).
//   - Add one child GameObject per roof mount with a vanilla HullSocket (+ BoxCollider, which HullSocket requires).
//     Put it under the part that should carry it (e.g. under Turret_Housing so it turns with traverse).
//     Socket Type = Surface, Size = the size of PD you allow, Attach Point, traverse limits etc. as on a hull socket.
//     Layer 11 (same as vanilla hull sockets) so the fleet editor can click it.
//   - Every HullSocket below this component counts, so 1, 2, 3... mounts are just 1, 2, 3... socket objects.
//   - Each socket needs its own Key (a duplicated GameObject copies the Key: change it). Duplicates still work but
//     get "#n" added and a warning in the log.
//
// What happens at runtime (all in NestedSocketRegistry):
//   - When this component is fitted, its sockets get the key "<parent socket key>/<socket key>" and are added to the
//     ship's socket list, so the fleet editor, saving, loading, cost, weapon groups, PD, damage and networking see them.
//   - When this component is removed or swapped, whatever is fitted on its sockets is removed first.
//   - While this component is DESTROYED, the components on its sockets stop working (server and clients alike).
//   - Only one level: a host fitted on another host's socket does not expose its own sockets.

using System.Collections.Generic;
using Ships;
using UnityEngine;

namespace AndrakeNestedSockets
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(HullComponent))]
    public class NestedSocketHost : MonoBehaviour
    {
        // Runtime state, filled by NestedSocketRegistry. Not serialized.
        internal HullComponent HostComponent;
        internal HullSocket ParentSocket;
        internal BaseHull Hull;
        internal readonly List<HullSocket> ChildSockets = new List<HullSocket>();
        internal bool Registered;

        public bool HostDestroyed => HostComponent != null && HostComponent.IsDestroyed;

        private void OnDestroy()
        {
            NestedSocketRegistry.Forget(this);
        }
    }
}
