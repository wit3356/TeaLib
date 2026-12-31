// StrongestModifiers.cs - "strongest only" stacking for area effects.
//
// Vanilla stacks every modifier source on a stat (with its stacking penalty). For area effects we
// want only the strongest one per stat per ship: two buff modules near the same ship don't add up.
// Every area effect reports what it WOULD apply here; this class keeps, per ship and stat, only the
// strongest contribution actually on the ship, using that effect as the vanilla modifier source
// (so the stat tooltip shows its name).
//
// Each effect can opt out with AreaStacking.VanillaStacking: it is then added straight to the ship
// and stacks with everything (vanilla penalty), and does not take part in the strongest-only choice.
//
// Strongest = largest |percent modifier|, then largest |flat literal|, then the positive one. Runs on every peer, like the
// effects that call it; each peer's state is built from the same inputs.

#nullable enable

using System.Collections.Generic;
using Ships;
using UnityEngine;

namespace AreaEffects
{
    /// <summary>How an area effect's modifiers combine with other area effects on the same stat.</summary>
    public enum AreaStacking
    {
        [Tooltip("Only the strongest area effect per stat applies (among effects also set to StrongestOnly).")]
        StrongestOnly,
        [Tooltip("Added like any vanilla modifier source: stacks with everything, with vanilla's stacking penalty.")]
        VanillaStacking,
    }

    public static class StrongestModifiers
    {
        /// <summary>Applies a modifier using the chosen stacking mode. Returns true if the ship's modifiers changed.</summary>
        public static bool Apply(Ship ship, IModifierSource source, StatModifier modifier, AreaStacking mode)
        {
            if (mode == AreaStacking.VanillaStacking)
            {
                ship.AddStatModifier(source, modifier);
                return true;
            }
            return Add(ship, source, modifier);
        }

        /// <summary>Removes a modifier applied with Apply (same mode). Returns true if the ship's modifiers changed.</summary>
        public static bool Unapply(Ship ship, IModifierSource source, string statName, AreaStacking mode)
        {
            if (mode == AreaStacking.VanillaStacking)
            {
                if (ship == null)
                {
                    return false;
                }
                ship.RemoveStatModifier(source, statName);
                return true;
            }
            return Remove(ship, source, statName);
        }

        private class Slot
        {
            public readonly Dictionary<IModifierSource, StatModifier> Contributions = new Dictionary<IModifierSource, StatModifier>();
            public IModifierSource? AppliedSource;
            public StatModifier AppliedModifier;
        }

        private static readonly Dictionary<Ship, Dictionary<string, Slot>> _ships = new Dictionary<Ship, Dictionary<string, Slot>>();
        private static readonly List<Ship> _dead = new List<Ship>();

        /// <summary>Adds or replaces this source's modifier on the ship. Returns true if what is on the ship changed.</summary>
        public static bool Add(Ship ship, IModifierSource source, StatModifier modifier)
        {
            PurgeDestroyed();
            if (!_ships.TryGetValue(ship, out Dictionary<string, Slot> stats))
            {
                stats = new Dictionary<string, Slot>();
                _ships[ship] = stats;
            }
            if (!stats.TryGetValue(modifier.StatName, out Slot slot))
            {
                slot = new Slot();
                stats[modifier.StatName] = slot;
            }
            slot.Contributions[source] = modifier;
            return Refresh(ship, modifier.StatName, slot);
        }

        /// <summary>Removes this source's modifier for the stat. Returns true if what is on the ship changed.</summary>
        public static bool Remove(Ship ship, IModifierSource source, string statName)
        {
            if (!_ships.TryGetValue(ship, out Dictionary<string, Slot> stats) || !stats.TryGetValue(statName, out Slot slot))
            {
                return false;
            }
            slot.Contributions.Remove(source);
            bool changed = Refresh(ship, statName, slot);
            if (slot.Contributions.Count == 0)
            {
                stats.Remove(statName);
                if (stats.Count == 0)
                {
                    _ships.Remove(ship);
                }
            }
            return changed;
        }

        private static bool Refresh(Ship ship, string statName, Slot slot)
        {
            IModifierSource? best = null;
            StatModifier bestMod = default;
            foreach (KeyValuePair<IModifierSource, StatModifier> kv in slot.Contributions)
            {
                if (best == null || IsStronger(kv.Value, bestMod))
                {
                    best = kv.Key;
                    bestMod = kv.Value;
                }
            }

            bool sameSource = ReferenceEquals(best, slot.AppliedSource);
            if (sameSource && (best == null || SameValues(bestMod, slot.AppliedModifier)))
            {
                return false;
            }
            if (ship == null)
            {
                slot.AppliedSource = best;
                slot.AppliedModifier = bestMod;
                return false;
            }
            if (slot.AppliedSource != null && !sameSource)
            {
                ship.RemoveStatModifier(slot.AppliedSource, statName);
            }
            if (best != null)
            {
                // Same source again just replaces its entry (vanilla keys modifiers by source).
                ship.AddStatModifier(best, bestMod);
            }
            slot.AppliedSource = best;
            slot.AppliedModifier = bestMod;
            return true;
        }

        private static bool IsStronger(StatModifier a, StatModifier b)
        {
            float am = System.Math.Abs(a.Modifier), bm = System.Math.Abs(b.Modifier);
            if (am != bm)
            {
                return am > bm;
            }
            float al = System.Math.Abs(a.Literal), bl = System.Math.Abs(b.Literal);
            if (al != bl)
            {
                return al > bl;
            }
            // Same size: the positive one, so the server and every client choose the same whatever order the sources came in.
            return a.Modifier != b.Modifier ? a.Modifier > b.Modifier : a.Literal > b.Literal;
        }

        private static bool SameValues(StatModifier a, StatModifier b)
        {
            return a.Modifier == b.Modifier && a.Literal == b.Literal;
        }

        // Ships destroyed between matches leave their entries behind; drop them.
        private static void PurgeDestroyed()
        {
            _dead.Clear();
            foreach (Ship ship in _ships.Keys)
            {
                if (ship == null)
                {
                    _dead.Add(ship!);
                }
            }
            foreach (Ship ship in _dead)
            {
                _ships.Remove(ship);
            }
        }
    }
}
