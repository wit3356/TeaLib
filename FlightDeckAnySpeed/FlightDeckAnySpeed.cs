// FlightDeckAnySpeed - marker component for 0FlightDeckAnySpeed.dll.
//
// Put this on the hull prefab (the object with the BaseHull component, or any child of the ship).
// Ships that carry it keep a Green flight deck at any speed and while sliding in turns:
// craft can launch and land at Full or Flank throttle. Being docked still blocks the deck, as in vanilla.
// Ships without it keep the vanilla Flight Quarters rule.
//
// No settings, no network data: the server decides deck status and vanilla syncs it to clients.

using UnityEngine;

namespace AndrakeFlightDeck
{
    [DisallowMultipleComponent]
    public class FlightDeckAnySpeed : MonoBehaviour
    {
    }
}
