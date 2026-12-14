// AreaStatBuff.cs - flat stat buff for every target inside an AndrakeArea.
//
// Put it next to an AndrakeArea on the module. While a ship is inside, each entry in Modifiers is
// put on it with Ship.AddStatModifier, exactly like a hull component's own Modifiers list
// (stat name, flat literal, percent modifier). Removed with Ship.RemoveStatModifier on exit.
//
// Stacking (switch per module): StrongestOnly = if several area effects give the same stat to one
// ship, only the strongest applies (see StrongestModifiers). VanillaStacking = stacks like any vanilla
// modifier source. A ship's own components always stack with it as in vanilla.
//
// Runs on every peer, the way vanilla applies component modifiers locally on each machine.
// Gameplay uses the server's values; a client's values only drive its own UI.

#nullable enable

using System.Collections.Generic;
using Ships;
using UnityEngine;

namespace AndrakeAreaEffects
{
    public class AreaStatBuff : AndrakeAreaEffect, IModifierSource
    {
        [Tooltip("Name shown in stat tooltips as the source of the modifier. Localization token with English fallback.")]
        public string BuffName = "$ANDRAKE_AREABUFF_NAME|Area buff|";

        [Tooltip("Same fields as a hull component's Modifiers: stat name (e.g. hull-sigmult-radar), flat literal, percent (-1..1). One entry per stat.")]
        public StatModifier[] Modifiers = new StatModifier[0];

        [Tooltip("StrongestOnly: only the strongest area effect per stat applies. VanillaStacking: stacks like any vanilla modifier. Set in the prefab; read once when the module spawns.")]
        public AreaStacking Stacking = AreaStacking.StrongestOnly;

        [Header("Debug")]
        public bool VerboseLog = false;

        string IModifierSource.SourceName => BuffName;

        private readonly List<StatModifier> _valid = new List<StatModifier>();
        private bool _touchesDC;
        private AreaStacking _mode; // fixed at Awake so removal always matches how it was applied

        // Awake, not Start: the area may tick before this component's Start.
        private void Awake()
        {
            _mode = Stacking;
            _valid.Clear();
            HashSet<string> seen = new HashSet<string>();
            foreach (StatModifier mod in Modifiers)
            {
                if (string.IsNullOrEmpty(mod.StatName))
                {
                    continue;
                }
                if (StatTable.GetStatInfo(mod.StatName, out string _) == null)
                {
                    Debug.LogWarning($"[AreaStatBuff] {name}: unknown stat '{mod.StatName}'; ignored.");
                    continue;
                }
                if (!seen.Add(mod.StatName))
                {
                    // Vanilla keeps one modifier per source per stat, so a second entry would overwrite the first.
                    Debug.LogWarning($"[AreaStatBuff] {name}: stat '{mod.StatName}' listed twice; only the first is used.");
                    continue;
                }
                _valid.Add(mod);
                if (mod.StatName.StartsWith("damagecontrol"))
                {
                    _touchesDC = true;
                }
            }
        }

        protected override void OnTargetEnter(Ship ship)
        {
            bool changed = false;
            foreach (StatModifier mod in _valid)
            {
                changed |= StrongestModifiers.Apply(ship, this, mod, _mode);
            }
            AfterChange(ship, changed);
            Log(ship, "buff applied");
        }

        protected override void OnTargetExit(Ship ship)
        {
            bool changed = false;
            foreach (StatModifier mod in _valid)
            {
                changed |= StrongestModifiers.Unapply(ship, this, mod.StatName, _mode);
            }
            if (ship != null)
            {
                AfterChange(ship, changed);
                Log(ship, "buff removed");
            }
        }

        // Vanilla (StationDockingPoint) re-plans damage control after changing DC stats.
        private void AfterChange(Ship ship, bool changed)
        {
            if (changed && _touchesDC && ship.Controller != null && ship.Controller.DCDispatcher != null)
            {
                ship.Controller.DCDispatcher.ForceUpdate();
            }
        }

        private void Log(Ship ship, string message)
        {
            if (VerboseLog)
            {
                Debug.Log($"[AreaStatBuff] {ship.name}: {message} (server={Mirror.NetworkServer.active})");
            }
        }
    }
}
