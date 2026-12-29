// SummedMissileCost - opt-in marker: missiles in a VLS (cell launcher) or bulk magazine are summed and rounded once.
//
// Unity setup, either or both (no settings):
//   - on a HULL prefab root (same GameObject as the BaseHull): every VLS and magazine fitted on that hull sums.
//   - on a VLS / magazine prefab root (same GameObject as its HullComponent): that component sums on any hull. Works in the fleet editor, the fleet list and the lobby (all compute cost locally).

using UnityEngine;

namespace AndrakeMissileCost
{
    [DisallowMultipleComponent]
    public class SummedMissileCost : MonoBehaviour
    {
    }
}
