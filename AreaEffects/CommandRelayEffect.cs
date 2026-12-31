// CommandRelayEffect.cs - puts the buffs picked in a CommandRelayComponent on every ship inside the area.
//
// Added automatically with the relay. Range, who gets the buffs (own ship, own fleet, allies) and when the relay is on
// are set on the EffectArea next to it. Works like AreaStatBuff: runs on every machine, as vanilla does for
// component modifiers; gameplay uses the server's values. All machines have the same picks from the fleet file.

#nullable enable

using System.Collections.Generic;
using AreaEffects;
using Ships;
using UnityEngine;

namespace CommandRelays
{
    public class CommandRelayEffect : AreaEffect, IModifierSource
    {
        [Tooltip("Between SEVERAL relays or other area effects. StrongestOnly: only the strongest one per stat applies. VanillaStacking: they stack like any vanilla modifier. Buffs inside one relay use the relay's own Stacking Penalty tickbox.")]
        public AreaStacking Stacking = AreaStacking.StrongestOnly;

        [Header("Debug")]
        public bool VerboseLog = false;

        private CommandRelayComponent? _relay;
        private List<StatModifier> _mods = new List<StatModifier>();
        private int _builtVersion = -1;
        private bool _touchesDC;
        private AreaStacking _mode; // fixed at Awake so removal always matches how it was applied

        string IModifierSource.SourceName => _relay != null ? _relay.ComponentName : name;

        private void Awake()
        {
            _mode = Stacking;
            _relay = GetComponent<CommandRelayComponent>();
        }

        private void Start()
        {
            // Safety: in a battle only the area gives the buffs, never the fleet editor's preview.
            if (_relay != null && Game.SkirmishGameManager.Instance != null)
            {
                _relay.ClearEditorStats();
            }
        }

        // Empty slots: no bubble.
        public override bool HasContent => _mods.Count > 0;

        // Called first in every area tick.
        protected override bool EffectActive()
        {
            if (_relay == null)
            {
                return false;
            }
            if (_builtVersion != _relay.PicksVersion)
            {
                ReleaseAll(); // take the old modifiers off before the list changes
                _builtVersion = _relay.PicksVersion;
                _mods = _relay.BuildModifiers();
                _touchesDC = _mods.Exists(mod => mod.StatName.StartsWith("damagecontrol"));
            }
            return _mods.Count > 0;
        }

        protected override void OnTargetEnter(Ship ship)
        {
            bool changed = false;
            foreach (StatModifier mod in _mods)
            {
                changed |= StrongestModifiers.Apply(ship, this, mod, _mode);
            }
            AfterChange(ship, changed, "buffs applied");
        }

        protected override void OnTargetExit(Ship ship)
        {
            bool changed = false;
            foreach (StatModifier mod in _mods)
            {
                changed |= StrongestModifiers.Unapply(ship, this, mod.StatName, _mode);
            }
            if (ship != null)
            {
                AfterChange(ship, changed, "buffs removed");
            }
        }

        private void AfterChange(Ship ship, bool changed, string message)
        {
            // Vanilla (StationDockingPoint) re-plans damage control after changing DC stats.
            if (changed && _touchesDC && ship.Controller != null && ship.Controller.DCDispatcher != null)
            {
                ship.Controller.DCDispatcher.ForceUpdate();
            }
            if (VerboseLog)
            {
                Debug.Log($"[CommandRelay] {ship.name}: {message} (server={Mirror.NetworkServer.active})");
            }
        }
    }
}
