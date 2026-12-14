// DebuffFilter - removes inherited catastrophic debuffs (vanilla "Reactor Overload") from one component.
//
// Verified vanilla facts (decompile, Ships/HullComponent.cs):
//   private ComponentDebuff[] _uniqueDebuffs;            (line 118)
//   private List<ComponentDebuff> _normalDebuffTable;     (line 149)
//   private List<ComponentDebuff> _rareDebuffTable;       (line 150)
//   private List<ComponentDebuff> _allDebuffs;            (line 151)
//   protected virtual void InitStats() fills all three lists from
//   BundleManager.GetDebuffsForComponentHierarchy(GetType()) + _uniqueDebuffs (lines 343-350).
//   ComponentDebuff.CatastrophicEvent is public (Ships/ComponentDebuff.cs line 64).
//
// Why all three lists: the server rolls from _normalDebuffTable/_rareDebuffTable, and clients
// resolve the debuff key sent by the AddDebuff RPC through _allDebuffs (HullComponent.GetDebuff(string)).
// Filtering runs the same way on server and clients, so both sides keep identical tables.
// Lists are filtered in place (RemoveAll), so no field is written back.

using System;
using System.Collections.Generic;
using System.Reflection;
using Ships;

namespace AndrakeReactorBloom
{
    internal static class DebuffFilter
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly FieldInfo _fUnique = typeof(HullComponent).GetField("_uniqueDebuffs", Flags);
        private static readonly FieldInfo _fAll = typeof(HullComponent).GetField("_allDebuffs", Flags);
        private static readonly FieldInfo _fNormal = typeof(HullComponent).GetField("_normalDebuffTable", Flags);
        private static readonly FieldInfo _fRare = typeof(HullComponent).GetField("_rareDebuffTable", Flags);

        public static bool Ready =>
            _fUnique != null && _fUnique.FieldType == typeof(ComponentDebuff[]) &&
            IsList(_fAll) && IsList(_fNormal) && IsList(_fRare);

        private static bool IsList(FieldInfo f) => f != null && f.FieldType == typeof(List<ComponentDebuff>);

        /// <summary>
        /// Replaces inherited catastrophic debuffs (vanilla Reactor Overload) with <paramref name="bloom"/>.
        /// Removes every debuff that has a CatastrophicEvent and is not in the component's own Unique Debuffs,
        /// then adds <paramref name="bloom"/> to the tables the same way vanilla InitStats would
        /// (normal table if !IsRare, rare table if IsRare, only if IsTriggerable).
        /// </summary>
        public static void Apply(HullComponent component, ComponentDebuff bloom)
        {
            if (!Ready || component == null || bloom == null)
                return;

            ComponentDebuff[] unique = (ComponentDebuff[])_fUnique.GetValue(component) ?? Array.Empty<ComponentDebuff>();
            Predicate<ComponentDebuff> drop = d =>
                d != null && d.CatastrophicEvent != null && d != bloom && Array.IndexOf(unique, d) < 0;

            List<ComponentDebuff> all = (List<ComponentDebuff>)_fAll.GetValue(component);
            List<ComponentDebuff> normal = (List<ComponentDebuff>)_fNormal.GetValue(component);
            List<ComponentDebuff> rare = (List<ComponentDebuff>)_fRare.GetValue(component);

            all?.RemoveAll(drop);
            normal?.RemoveAll(drop);
            rare?.RemoveAll(drop);

            // Add the bloom once (it may already be in Unique Debuffs).
            if (all != null && !all.Contains(bloom))
                all.Add(bloom);
            List<ComponentDebuff> table = bloom.IsRare ? rare : normal;
            if (bloom.IsTriggerable && table != null && !table.Contains(bloom))
                table.Add(bloom);
        }
    }
}
