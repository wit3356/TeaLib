// DopplerClusterShell - vanilla LightweightClusterShell with a Doppler setting for its flight howl.
// Behaves exactly like LightweightClusterShell; only the howl's Doppler level differs (see WhineDopplerPatch).

using Munitions;
using UnityEngine;

namespace AndrakeShellDoppler
{
    [CreateAssetMenu(fileName = "New LW Cluster Shell (Doppler)", menuName = "Nebulous/LW Shells/Cluster Shell (Custom Doppler)")]
    public class DopplerClusterShell : LightweightClusterShell, IWhineDopplerOverride
    {
        [Tooltip("Doppler level of the flight howl. 0 = no Doppler (pitch never shifts). Unity's range is 0 to 5; vanilla prefab value is used for shells without this setting.")]
        [Range(0f, 5f)]
        [SerializeField]
        private float _whineDopplerLevel = 0f;

        public float WhineDopplerLevel => _whineDopplerLevel;
    }
}
