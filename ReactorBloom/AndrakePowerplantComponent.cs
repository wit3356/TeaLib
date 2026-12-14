// AndrakePowerplantComponent - a vanilla reactor with an optional custom reactor bloom.
//
// Use it instead of PowerplantComponent on YOUR reactor prefabs.
//   Reactor Bloom set   -> vanilla catastrophic debuffs (Reactor Overload) are removed from this
//                          reactor and your debuff takes their place.
//   Reactor Bloom empty -> nothing changes, the reactor uses the vanilla Reactor Overload.
// Your bloom is a ComponentDebuff asset whose CatastrophicEvent is e.g. a MassiveInternalExplosionTrigger
// pointing at your effect prefab. Set IsRare / EmergencyResolutionAction ("SCRAM") on it like vanilla.
//
// Everything else is vanilla: it is still a PowerplantComponent, so SCRAM
// (DamageControlDispatcher collects PowerplantComponent) and power production work unchanged.
// Which debuff fires and the damage stay server-side in vanilla code; the effect prefab is spawned
// by vanilla SpawnTriggerEvent on every machine through the existing HullComponentRouter RPC.

using Ships;
using UnityEngine;

namespace AndrakeReactorBloom
{
    public class AndrakePowerplantComponent : PowerplantComponent
    {
        [Tooltip("$ANDRAKE_REACTORBLOOM_FIELD|Custom reactor bloom debuff. Replaces the vanilla Reactor Overload on this reactor. Leave empty to use vanilla.|")]
        [SerializeField]
        private ComponentDebuff _reactorBloom;

        protected override void InitStats()
        {
            base.InitStats();
            if (_reactorBloom != null)
                DebuffFilter.Apply(this, _reactorBloom);
        }
    }
}
