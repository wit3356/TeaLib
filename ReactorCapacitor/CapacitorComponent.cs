// CapacitorComponent - a ship module that stores surplus reactor power and gives it back when demand exceeds supply.
//
// Put it on a component prefab in place of HullComponent (it IS a HullComponent, so sockets, HP, DC, cost, stats all
// work as vanilla). One field: _capacity, in power-seconds (Power unit x seconds, e.g. kW·s).
//   - Stores up to _capacity. Charges from ALL reactor surplus, no rate limit.
//   - Can output up to _capacity power, so a full module empties in 1 second (4 vanilla power ticks of 0.25 s).
//   - Starts every match full.
//   - Disabled (not functional): keeps its charge but neither charges nor discharges.
//   - Destroyed: charge is lost (0). After a restore it starts empty and recharges from surplus.
//
// The power logic lives in CapacitorPower (Harmony on ResourcePool.TickConsumers). The server owns the charge and
// sends it to clients (CapacitorSync); clients only display it and use it for their local power tick.
//
// Verified in decompile: HullComponent (Awake/GetFormattedStats/ActiveStatusText/OverrideActivityTooltip virtuals,
// FireActivityChangedEvent protected), HullPart.PartDestroyedInternal (protected virtual, runs on every peer),
// HullPart.IsFunctional / IsDestroyed, ResourceDefinitions.Instance.GetResource(string).Unit.

#nullable enable

using System;
using System.Collections.Generic;
using Bundles;
using Mirror;
using Ships;
using UnityEngine;
using Utility.Localization;

namespace AndrakeCapacitor
{
    public class CapacitorComponent : HullComponent
    {
        [Header("Andrake Capacitor")]
        [Tooltip("Stored power in power-seconds (Power unit x seconds). Max output is the same number per second, so a full module empties in 1 s.")]
        [SerializeField]
        private float _capacity = 1000f;

        [NonSerialized]
        private float _charge;

        [NonSerialized]
        private int _shownPercent = -1;

        public float Capacity => Mathf.Max(0f, _capacity);

        public float Charge => _charge;

        public float ChargeFraction => Capacity > 0f ? _charge / Capacity : 0f;

        /// <summary>Can charge and discharge right now (not disabled, not destroyed).</summary>
        public bool CanWork => IsFunctional && !IsDestroyed;

        protected override void Awake()
        {
            base.Awake();
            _charge = Capacity; // start of match: full
        }

        /// <summary>Sets the charge (clamped). Server: from the power tick. Client: from the server's message.</summary>
        internal void SetCharge(float value)
        {
            _charge = Mathf.Clamp(value, 0f, Capacity);
            RefreshStatus();
        }

        protected override void PartDestroyedInternal()
        {
            base.PartDestroyedInternal();
            SetCharge(0f); // destroyed: stored power is lost (every peer runs this; the server's next message agrees)
        }

        // ------------------------------------------------------------------ UI

        // Text on the mount status icon (only shown for Surface sockets by vanilla's ShipInfoBar).
        public override string ActiveStatusText => Capacity > 0f ? $"{Mathf.RoundToInt(ChargeFraction * 100f)}%" : null!;

        // Tooltip on the mount status icon.
        public override string OverrideActivityTooltip =>
            "$ANDRAKE_CAPACITOR_CHARGE|Stored power|".Localize() + $": {_charge:N0} / {Capacity:N0} {PowerUnit}·s";

        // Fleet editor / component stats.
        public override void GetFormattedStats(List<(string, string)> rows, bool full, int groupSize = 1)
        {
            base.GetFormattedStats(rows, full, groupSize);
            string unit = PowerUnit;
            rows.Add(("$ANDRAKE_CAPACITOR_CAPACITY|Power storage|".Localize(), $"{Capacity * groupSize:N0} {unit}·s"));
            rows.Add(("$ANDRAKE_CAPACITOR_OUTPUT|Max output|".Localize(), $"{Capacity * groupSize:N0} {unit}"));
        }

        // The vanilla status icon only re-reads the text when the activity event fires, so fire it when the shown
        // percentage changes. Clients only (a dedicated server has no UI).
        private void RefreshStatus()
        {
            if (!NetworkClient.active)
            {
                return;
            }
            int percent = Mathf.RoundToInt(ChargeFraction * 100f);
            if (percent != _shownPercent)
            {
                _shownPercent = percent;
                FireActivityChangedEvent();
            }
        }

        private static string? _powerUnit;

        private static string PowerUnit
        {
            get
            {
                if (_powerUnit == null)
                {
                    // Cached only once found (resource types load from bundles; GetResource logs an error if missing).
                    ResourceType? power = ResourceDefinitions.Instance.GetResource(CapacitorPower.PowerResourceName);
                    _powerUnit = power?.Unit;
                }
                return _powerUnit ?? "";
            }
        }
    }
}
