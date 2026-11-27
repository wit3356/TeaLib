using UnityEngine;

namespace MultiLock
{
    /// <summary>
    /// Opt-in marker. Put it on a module prefab next to its HullComponent.
    /// A ship that carries any component with this marker uses multi-lock.
    /// The module's condition does not matter (fitted = enabled).
    ///
    /// NEVER rename this class, its namespace or the assembly once it is used on prefabs
    /// (bundles store assembly + namespace + class name).
    ///
    /// v2 note: per-radar lock slots will use a separate marker on radar prefabs
    /// (e.g. MultiLockRadar { LockSlots, ConeAngle }), not this one.
    /// </summary>
    [DisallowMultipleComponent]
    public class MultiLockMarker : MonoBehaviour
    {
    }
}
