using UnityEngine;

namespace MultiLock
{
    /// <summary>
    /// Opt-in marker. Two places work:
    ///  - On the hull prefab root (next to the hull script): every ship of that hull uses multi-lock,
    ///    always on (it can't be knocked out).
    ///  - On a module prefab next to its HullComponent: a ship with that module fitted uses multi-lock
    ///    while at least one marked module is functional; with all of them destroyed only the newest lock holds radars.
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
