// EffectArea.cs - generic ship-centred area. Standalone, no AGMLIB dependency.
// References: Nebulous.dll, Mirror.dll, UnityEngine.CoreModule.dll, UnityEngine.PhysicsModule.dll
//
// Put this on a hull component prefab (the module). It decides WHICH ships are inside and WHEN the
// area is on. It does nothing to those ships by itself: effects on the same GameObject
// (AreaEffect subclasses such as AreaStatBuff or RepairZone) do the work, and
// AreaDisplay draws it.
//
// Runs on every peer (server, host, clients), like vanilla's per-peer component stat modifiers.
// Everything it reads is already synced by vanilla: ship positions, part health (module working),
// player teams (IFF) and ShipController.IsEliminated (SyncVar). Effects that must only run on the
// server (paying supplies, refilling restores) check NetworkServer.active themselves.

#nullable enable

using System.Collections.Generic;
using Game;
using Game.Units;
using Mirror;
using Ships;
using UnityEngine;

namespace AreaEffects
{
    public class EffectArea : MonoBehaviour
    {
        public enum ActiveCondition
        {
            [Tooltip("Module health is above its functioning threshold (and not destroyed).")]
            Functional,
            [Tooltip("Module is functional AND has the resources it needs, such as power (vanilla IsDoingWork). Lost crew does not turn it off.")]
            DoingWork,
        }

        [Header("Area")]
        [Tooltip("1 unit = 10 m. A ship is inside as soon as any part of its hull touches the sphere.")]
        public float Radius = 1000f;

        [Tooltip("Seconds between scans on the server. Clients scan at least every 0.25 s.")]
        public float TickInterval = 1f;

        [Tooltip("Physics layers scanned for ships. Default = layers 0, 9 and 19.")]
        public LayerMask ShipLayers = 524801;

        [Tooltip("When the area is on. It always also needs its own ship to be in battle and not eliminated.")]
        public ActiveCondition ActiveWhen = ActiveCondition.DoingWork;

        [Header("Targets")]
        [Tooltip("The ship carrying this module.")]
        public bool IncludeSelf = true;

        [Tooltip("Other ships of the same player.")]
        public bool IncludeOwnFleet = true;

        [Tooltip("Ships of other players on the same team.")]
        public bool IncludeAllies = true;

        [Tooltip("Ships of players without a team.")]
        public bool IncludeNeutral = false;

        private const float ClientTickInterval = 0.25f;

        private Ship? _ownShip;
        private ShipController? _ownController;
        private HullComponent? _module;
        private readonly List<AreaEffect> _effects = new List<AreaEffect>();
        private readonly HashSet<Ship> _inside = new HashSet<Ship>();
        private float _accum;

        /// <summary>True while the area is on (module working, own ship alive, in battle). Read by AreaDisplay.</summary>
        public bool IsActive { get; private set; }

        /// <summary>False if no effect here can do anything, e.g. a command relay with empty slots. AreaDisplay draws no bubble then.</summary>
        public bool HasContent
        {
            get
            {
                foreach (AreaEffect effect in _effects)
                {
                    if (effect != null && effect.HasContent)
                    {
                        return true;
                    }
                }
                return _effects.Count == 0; // an area with only a bubble, for testing
            }
        }

        public Ship? OwnShip => _ownShip;
        public ShipController? OwnController => _ownController;

        /// <summary>Ships currently inside and valid targets (this peer's view).</summary>
        public IReadOnlyCollection<Ship> Inside => _inside;

        private void Start()
        {
            _module = GetComponentInParent<HullComponent>();
            Transform root = transform.root;
            _ownShip = root.GetComponent<Ship>();
            _ownController = root.GetComponent<ShipController>();
            GetComponents(_effects);
            foreach (AreaEffect effect in _effects)
            {
                effect.Area = this;
            }
        }

        private void FixedUpdate()
        {
            bool server = NetworkServer.active;
            _accum += Time.fixedDeltaTime;
            if (_accum < (server ? TickInterval : Mathf.Min(TickInterval, ClientTickInterval)))
            {
                return;
            }
            float elapsed = _accum; // real time since the last tick
            _accum = 0f;

            // Only in a battle: the fleet editor preview ship also has a ShipController, but
            // SkirmishGameManager only exists in battle scenes.
            if (_ownController == null || _ownShip == null || SkirmishGameManager.Instance == null)
            {
                return;
            }

            IsActive = ComputeActive();
            Scan();
            foreach (AreaEffect effect in _effects)
            {
                if (effect != null)
                {
                    effect.AreaTick(_inside, elapsed, IsActive);
                }
            }
        }

        private void OnDisable()
        {
            IsActive = false;
            _inside.Clear();
            foreach (AreaEffect effect in _effects)
            {
                if (effect != null)
                {
                    effect.ReleaseAll();
                }
            }
        }

        private bool ComputeActive()
        {
            if (_ownController!.IsEliminated)
            {
                return false;
            }
            if (_module == null)
            {
                return true; // not on a hull component: always on (e.g. test object)
            }
            if (_module.IsDestroyed)
            {
                return false;
            }
            return ActiveWhen == ActiveCondition.DoingWork ? _module.IsDoingWork : _module.IsFunctional;
        }

        private void Scan()
        {
            _inside.Clear();
            if (!IsActive)
            {
                return;
            }
            // The own ship is always inside its own area, however small the radius is.
            if (IsValidTarget(_ownShip!))
            {
                _inside.Add(_ownShip!);
            }
            // Triggers are ignored: every ship carries a "Threat Volume" trigger on layer 0 whose radius is twice the
            // ship's longest side (ShipController.Initialize). It would count ships that are far outside the area.
            // Vanilla's explosions look for ships with the same layers and also ignore triggers (AOEExplosionEffectModule).
            foreach (Collider col in Physics.OverlapSphere(transform.position, Radius, ShipLayers, QueryTriggerInteraction.Ignore))
            {
                Ship ship = col.transform.root.GetComponent<Ship>();
                if (ship == null || _inside.Contains(ship))
                {
                    continue;
                }
                if (IsValidTarget(ship))
                {
                    _inside.Add(ship);
                }
            }
        }

        private bool IsValidTarget(Ship ship)
        {
            ShipController other = ship.Controller;
            if (other == null || ship.Hull == null || other.IsEliminated)
            {
                return false;
            }
            if (ship == _ownShip)
            {
                return IncludeSelf;
            }
            // Asked from the TARGET's side: vanilla GetIFF returns Neutral when the ship it is called on has no team
            // (IFFExtensions.GetIFF checks owner.TeamId). Mine and Friendly are the same from either side.
            switch (other.GetIFF(_ownController!.OwnedBy))
            {
                case IFF.Mine:
                    return IncludeOwnFleet;
                case IFF.Friendly:
                    return IncludeAllies;
                case IFF.Neutral:
                    return IncludeNeutral;
                default:
                    return false; // Enemy, or None (a ship without an owner)
            }
        }

        private void OnDrawGizmosSelected()
        {
            Gizmos.color = Color.green;
            Gizmos.DrawWireSphere(transform.position, Radius);
        }
    }
}
