using System.Collections.Generic;
using Game.EWar;
using Game.Sensors;
using Game.UI;
using Game.Units;
using Mirror;
using Mirror.RemoteCalls;
using Munitions;
using UnityEngine;
using UnityEngine.VFX;
using Utility;

namespace LegacyJammers
{
    /// <summary>
    /// Airburst decoy rocket that can host EWar effects (via LegacyJammerModule).
    /// - A module with Trigger = WhileFlying jams during flight and stops at the burst.
    /// - A module with Trigger = OnBurst jams from the burst point for as long as the burst cloud exists.
    ///   Keep this prefab's repool delay >= the cloud's duration, so the rocket (the effect's owner)
    ///   isn't reused by another shot while the flare is still running.
    ///
    /// After bursting (or dying), the rocket is "spent": it stops, hides its meshes, stops its particle /
    /// VFX Graph emission, turns off its lights and disables its colliders while it waits out the repool delay, instead of flying on (AirburstRocket keeps
    /// thrusting during the delay otherwise). Everything is restored when it is reused from the pool.
    /// The server tells clients via RpcSpend, because burst/death is only detected on the server.
    /// </summary>
    public class EWarAirburstDecoy : AirburstDecoy, IEWarHost, IEWarLaunchState, IEWarBurstSource
    {
        // After the burst, report the cloud (alive for its whole duration) instead of the dead rocket,
        // so burst jamming has a live host position and trackable. Ownership still comes from the rocket.
        Vector3 IEWarHost.Position => IsBurstAlive ? BurstInstance.transform.position : transform.position;

        ISensorTrackable IEWarHost.Trackable => _burstTrackable != null && IsBurstAlive ? (ISensorTrackable)_burstTrackable : _trackable;

        private bool IsBurstAlive => BurstInstance != null && BurstInstance.gameObject.activeInHierarchy;

        // Server only (set in OnBurst).
        private SensorTrackableObject _burstTrackable;

        IBoardPieceGroup IEWarHost.LOBGroup => null;

        public bool IsLaunched { get; private set; }

        public ShipController LaunchedFromShip { get; private set; }

        public NetworkPoolable BurstInstance { get; private set; }

        [Header("UI")]
        [Tooltip("Display only: replaces the mimic list in the short weapon summary, e.g. HOJ shows \"DECOY (HOJ)\". " +
                 "Rich text works, e.g. <color=#E8C840>HOJ</color>. Empty = the game's normal text from Decoy Info Mimics. " +
                 "Gameplay, point defence and the Scryer Mk II are not affected.")]
        [SerializeField] private string _summaryLabel = "";

        public override string GetWeaponSummary()
        {
            return string.IsNullOrEmpty(_summaryLabel) ? base.GetWeaponSummary() : "$MISSILESTAT_DECOY (" + _summaryLabel + ")";
        }

        public override bool SupportsPositionTargeting => true;

        public override bool SupportsTrackTargeting => true;

        public override bool PositionTargetingNoInput => true;

        private bool _spent;
        private Rigidbody _body;

        // Collected once in Awake: the prefab's hierarchy doesn't change, so Spend() never has to search it.
        private Renderer[] _bodyRenderers;
        private Collider[] _allColliders;
        private ParticleSystem[] _allParticles;
        private VisualEffect[] _allVfx;
        private Light[] _allLights;
        private LegacyJammerModule[] _jammerModules;
        private ScryerDecoy[] _lureMarkers;

        // Warn once per burst prefab, not on every burst.
        private static readonly HashSet<string> _warnedNoTrackable = new HashSet<string>();

        private readonly List<Renderer> _hiddenRenderers = new List<Renderer>();
        private readonly List<Collider> _disabledColliders = new List<Collider>();
        private readonly List<ParticleSystem> _stoppedParticles = new List<ParticleSystem>();
        private readonly List<VisualEffect> _stoppedVfx = new List<VisualEffect>();
        private readonly List<Light> _disabledLights = new List<Light>();

        protected override void Awake()
        {
            base.Awake();
            _body = GetComponent<Rigidbody>();

            var bodyRenderers = new List<Renderer>();
            foreach (Renderer r in GetComponentsInChildren<Renderer>(true))
                if (r is MeshRenderer || r is SkinnedMeshRenderer)
                    bodyRenderers.Add(r);
            _bodyRenderers = bodyRenderers.ToArray();

            _allColliders = GetComponentsInChildren<Collider>(true);
            _allParticles = GetComponentsInChildren<ParticleSystem>(true);
            _allVfx = GetComponentsInChildren<VisualEffect>(true);
            _allLights = GetComponentsInChildren<Light>(true);
            _jammerModules = GetComponentsInChildren<LegacyJammerModule>(true);
        }

        protected override void OnUnpooled()
        {
            base.OnUnpooled();
            IsLaunched = false;
            LaunchedFromShip = null;
            BurstInstance = null;
            _burstTrackable = null;
            RestoreFromSpent();
        }

        protected override void LaunchInternal(ILaunchingPlatform platform, bool forceHotLaunch, bool immediateSearching)
        {
            base.LaunchInternal(platform, forceHotLaunch, immediateSearching);
            LaunchedFromShip = EWarGuidedDecoy.ShipFromPlatform(platform);
            IsLaunched = true;

            // Lure markers (ScryerDecoy) count as active for the Scryer Mk II, whoever fired this decoy.
            if (_lureMarkers == null)
                _lureMarkers = GetComponentsInChildren<ScryerDecoy>(true);
            if (isServer)
                DecoyRegistry.RegisterLureMarkers(LaunchedFromShip, _lureMarkers);

            // Colliders we disabled when the previous shot was spent are only turned back on now,
            // after leaving the launcher. Turning them on at unpool made a reused rocket collide with
            // its own ship inside the launcher (ship pushed, rocket stuck, burst inside the hull).
            foreach (Collider c in _disabledColliders)
                if (c != null) c.enabled = true;
            _disabledColliders.Clear();
        }

        // Called on the server only (AirburstRocket.Burst checks isServer).
        protected override void OnBurst(NetworkPoolable burstInstance)
        {
            base.OnBurst(burstInstance);
            BurstInstance = burstInstance;
            _burstTrackable = burstInstance.GetComponentInChildren<SensorTrackableObject>();
            if (_burstTrackable == null && _warnedNoTrackable.Add(burstInstance.name))
                Debug.LogWarning($"[EWarAirburstDecoy] {name}: burst object {burstInstance.name} has no SensorTrackableObject; burst jamming will use the rocket's trackable.");

            // Start burst jamming right now, while the rocket is still active.
            foreach (LegacyJammerModule module in _jammerModules)
                if (module != null)
                    module.HandleBurst(burstInstance);

            ServerSpend();
        }

        // Called when the delayed repool starts (burst or death).
        protected override void OnRepoolDelayed(bool disableImmediately)
        {
            base.OnRepoolDelayed(disableImmediately);
            SpendOnAnySide();
        }

        // Death without a burst (e.g. shot down by point defense) doesn't go through OnBurst,
        // so spend on any death too. Otherwise the dead rocket keeps thrusting with its engine VFX
        // for the whole (long) repool delay.
        protected override void DeadState()
        {
            base.DeadState();
            if (IsLaunched)
                SpendOnAnySide();
        }

        protected override void FixedUpdate()
        {
            // Spent: no thrust, no flight-time or impact checks (which would call Burst again).
            if (_spent)
                return;

            // Backup for any death path that doesn't call DeadState/OnRepoolDelayed on this machine.
            if (IsLaunched && IsDead)
            {
                SpendOnAnySide();
                return;
            }

            base.FixedUpdate();
        }

        private void SpendOnAnySide()
        {
            if (isServer)
                ServerSpend();
            else
                Spend();
        }

        // Server: spend locally and tell every client to do the same at the same position.
        private void ServerSpend()
        {
            if (Spend())
                RpcSpend(transform.position);
        }

        // Returns true if the rocket was not already spent.
        private bool Spend()
        {
            if (_spent)
                return false;
            _spent = true;

            EngineOff();

            if (_body != null && !_body.isKinematic)
            {
                _body.velocity = Vector3.zero;
                _body.angularVelocity = Vector3.zero;
            }

            // Only components on active objects, same as before caching (GetComponentsInChildren without includeInactive).
            // Hide the rocket body. Trails are left alone so they can fade out.
            foreach (Renderer r in _bodyRenderers)
            {
                if (r != null && r.enabled && r.gameObject.activeInHierarchy)
                {
                    r.enabled = false;
                    _hiddenRenderers.Add(r);
                }
            }

            foreach (Collider c in _allColliders)
            {
                if (c != null && c.enabled && c.gameObject.activeInHierarchy)
                {
                    c.enabled = false;
                    _disabledColliders.Add(c);
                }
            }

            // Stop spawning new particles; particles already alive fade out naturally.
            foreach (ParticleSystem ps in _allParticles)
            {
                if (ps != null && ps.isPlaying && ps.gameObject.activeInHierarchy)
                {
                    ps.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                    _stoppedParticles.Add(ps);
                }
            }

            // Disable VFX Graph effects outright: Stop() only stops spawning, and a long-lived
            // glow particle (like the engine flare) would otherwise stay visible in place.
            foreach (VisualEffect vfx in _allVfx)
            {
                if (vfx != null && vfx.enabled && vfx.gameObject.activeInHierarchy)
                {
                    vfx.enabled = false;
                    _stoppedVfx.Add(vfx);
                }
            }

            foreach (Light l in _allLights)
            {
                if (l != null && l.enabled && l.gameObject.activeInHierarchy)
                {
                    l.enabled = false;
                    _disabledLights.Add(l);
                }
            }

            return true;
        }

        private void RestoreFromSpent()
        {
            foreach (Renderer r in _hiddenRenderers)
                if (r != null) r.enabled = true;
            _hiddenRenderers.Clear();

            // Colliders are NOT re-enabled here (see LaunchInternal).

            foreach (ParticleSystem ps in _stoppedParticles)
                if (ps != null) ps.Play(false);
            _stoppedParticles.Clear();

            // Re-enabling restarts the effect with its initial event (OnPlay).
            foreach (VisualEffect vfx in _stoppedVfx)
                if (vfx != null) vfx.enabled = true;
            _stoppedVfx.Clear();

            foreach (Light l in _disabledLights)
                if (l != null) l.enabled = true;
            _disabledLights.Clear();

            _spent = false;
        }

        // ---------------------------------------------------------------------
        // Hand-written ClientRpc (this class is marked MirrorProcessed, so the
        // weaver skips it; same pattern as the game's decompiled RPCs).
        // ---------------------------------------------------------------------

        private void RpcSpend(Vector3 position)
        {
            PooledNetworkWriter writer = NetworkWriterPool.GetWriter();
            writer.WriteVector3(position);
            SendRPCInternal(typeof(EWarAirburstDecoy), nameof(RpcSpend), writer, 0, false);
            NetworkWriterPool.Recycle(writer);
        }

        private static void InvokeRpcSpend(NetworkBehaviour obj, NetworkReader reader, NetworkConnectionToClient senderConnection)
        {
            if (!NetworkClient.active)
            {
                Debug.LogError("RPC RpcSpend called on server.");
                return;
            }
            ((EWarAirburstDecoy)obj).ClientSpend(reader.ReadVector3());
        }

        private void ClientSpend(Vector3 position)
        {
            // Host: the server side already spent it.
            if (isServer)
                return;

            transform.position = position;
            if (_body != null)
                _body.position = position;
            Spend();
        }

        static EWarAirburstDecoy()
        {
            RemoteCallHelper.RegisterRpcDelegate(typeof(EWarAirburstDecoy), nameof(RpcSpend), new CmdDelegate(InvokeRpcSpend));
        }

        private void MirrorProcessed()
        {
        }
    }
}
