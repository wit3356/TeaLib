// AndrakeAreaEffect.cs - base class for anything that "leeches" on an AndrakeArea.
//
// Put the effect on the SAME GameObject as the AndrakeArea. Adding an effect in the Inspector adds
// AndrakeArea (required) and AreaDisplay (optional, removable) automatically. Every area tick the area hands over the
// ships inside; this base class works out who entered and who left and calls:
//   OnTargetEnter(ship)            once when a ship starts being affected
//   OnTargetTick(ship, elapsed)    every later tick while it stays
//   OnTargetExit(ship)             when it leaves, dies, the area turns off, or this effect turns off
// An effect can pause itself without turning the area off by overriding EffectActive()
// (e.g. RepairZone when the shipyard is out of supplies): its targets are released, the area and
// any other effects keep running.

#nullable enable

using System.Collections.Generic;
using Ships;
using UnityEngine;

namespace AndrakeAreaEffects
{
    [RequireComponent(typeof(AndrakeArea))]
    public abstract class AndrakeAreaEffect : MonoBehaviour
    {
        /// <summary>The area this effect is on. Set by the area in its Start.</summary>
        public AndrakeArea? Area { get; internal set; }

        /// <summary>Ships this effect is currently applied to.</summary>
        protected readonly HashSet<Ship> Applied = new HashSet<Ship>();

        private readonly List<Ship> _scratch = new List<Ship>();

        /// <summary>True if this effect is currently applied to the ship.</summary>
        public bool IsApplied(Ship ship) => Applied.Contains(ship);

        /// <summary>Extra condition for this effect only. Called every tick on every peer.</summary>
        protected virtual bool EffectActive() => true;

        protected abstract void OnTargetEnter(Ship ship);

        protected virtual void OnTargetTick(Ship ship, float elapsed) { }

        /// <summary>The ship may already be destroyed (Unity null): check before touching it.</summary>
        protected abstract void OnTargetExit(Ship ship);

        internal void AreaTick(HashSet<Ship> inside, float elapsed, bool areaOn)
        {
            bool on = areaOn && isActiveAndEnabled && EffectActive();

            _scratch.Clear();
            foreach (Ship ship in Applied)
            {
                if (!on || ship == null || !inside.Contains(ship))
                {
                    _scratch.Add(ship);
                }
            }
            foreach (Ship ship in _scratch)
            {
                Applied.Remove(ship);
                OnTargetExit(ship);
            }
            if (!on)
            {
                return;
            }

            foreach (Ship ship in inside)
            {
                if (Applied.Add(ship))
                {
                    OnTargetEnter(ship);
                }
                else
                {
                    OnTargetTick(ship, elapsed);
                }
            }
        }

        /// <summary>Releases every target. Called when the area or this effect is disabled.</summary>
        internal void ReleaseAll()
        {
            if (Applied.Count == 0)
            {
                return;
            }
            _scratch.Clear();
            _scratch.AddRange(Applied);
            Applied.Clear();
            foreach (Ship ship in _scratch)
            {
                OnTargetExit(ship);
            }
        }

        protected virtual void OnDisable()
        {
            ReleaseAll();
        }

        // Editor only: Unity calls Reset when the component is added in the Inspector (or Reset is
        // clicked). AndrakeArea is added automatically by [RequireComponent] and can't be removed while
        // an effect needs it. AreaDisplay is added here instead, so it stays optional: remove it if a
        // module should have no bubble.
        protected virtual void Reset()
        {
            if (GetComponent<AreaDisplay>() == null)
            {
                gameObject.AddComponent<AreaDisplay>();
            }
        }
    }
}
