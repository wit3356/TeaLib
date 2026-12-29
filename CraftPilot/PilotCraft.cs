// PilotCraft - marker on the craft ROOT (same GameObject as Spacecraft). Contract with BaltazarPD:
// class name exactly "PilotCraft", public bool "IsPiloted", public ITrack "TurretLock", both set on the SERVER.
// Do not rename any of them without telling the BaltazarPD side (BaltazarPDPilot.cs finds them by name, no DLL
// reference either way, so either mod still loads without the other).
//
// TEST BUILD: added at runtime by the server when a player takes control. The real build will also allow it on
// modded craft prefabs and add it to listed vanilla craft (craft-key list), see the piloting handoff, section 5.

using Game.Sensors;
using UnityEngine;

namespace AndrakeCraftPilot
{
    [DisallowMultipleComponent]
    public class PilotCraft : MonoBehaviour
    {
        // Server only. True while a player flies this craft by hand.
        public bool IsPiloted;

        // Server only. The pilot's TurretLock (C key, Wit 2026-12-18): BaltazarPD turrets that can reach it (range,
        // traverse limits, ammo recommended against its type) shoot it first; the others keep doing normal PD.
        // Null = none. Only meaningful while IsPiloted. May be a ship.
        public ITrack TurretLock;
    }
}
