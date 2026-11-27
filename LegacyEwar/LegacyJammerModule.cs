using System.Collections.Generic;
using Game.EWar;
using Game.Sensors;
using Game.Units;
using Mirror;
using Mirror.RemoteCalls;
using Munitions;
using UnityEngine;
using Utility;

namespace LegacyJammers
{
    /// <summary>
    /// Spawns an ActiveEWarEffect for a decoy missile.
    ///
    /// Trigger = WhileFlying: jams from launch until the missile dies. The effect follows this
    ///   module's transform on every machine (not parented: parenting would inherit the missile's
    ///   scale and shrink the tactical-map cone, same approach as the game's JammerSupportDescriptor).
    ///
    /// Trigger = OnBurst: the missile (EWarAirburstDecoy) calls HandleBurst at the moment it bursts.
    ///   The effect is spawned at the burst object (e.g. DecoyCloud), does not move, and is released
    ///   when that object is repooled (a BurstEffectLink is added to it on the server), so it does not
    ///   depend on the rocket staying active. Keep the rocket's repool delay >= the cloud's duration so
    ///   the rocket (the effect's owner) is not reused by another shot while the flare is still running.
    ///
    /// Use one module per effect: e.g. a WhileFlying radar jammer and an OnBurst EO jammer on the same rocket.
    /// </summary>
    public class LegacyJammerModule : NetworkBehaviour, ITuneableEWar
    {
        public enum JammerTrigger
        {
            WhileFlying,
            OnBurst
        }

        [Tooltip("The parent missile. Must implement IEWarHost (and IEWarBurstSource for OnBurst).")]
        [SerializeField]
        private Missile _missile;

        [Tooltip("WhileFlying: jam from launch until death. OnBurst: jam from the burst point while the burst object exists.")]
        [SerializeField]
        private JammerTrigger _trigger = JammerTrigger.WhileFlying;

        [SerializeField]
        private EWarPrefabCollection.EwarType _effectType = EWarPrefabCollection.EwarType.SensorJamming;

        [Tooltip("Use the same value as the game's EO jammer for an EO flare.")]
        [SerializeField]
        private SignatureType _sigType = SignatureType.Radar;

        [SerializeField]
        private bool _omnidirectional = false;

        [SerializeField]
        private float _coneFov = 15f;

        [SerializeField]
        private float _maxRange = 500f;

        [SerializeField]
        private float _effectAreaRatio = 0.4f;

        [SerializeField]
        private float _radiatedPower = 2f;

        [SerializeField]
        private float _gain = 1f;

        [SerializeField]
        private float _edgeFalloff = 0f;

        [SerializeField]
        private float _maxAimingAngle = 30f;

        [Tooltip("OnBurst only: safety limit in seconds for the burst jamming. 0 = last exactly as long as the burst object.")]
        [SerializeField]
        private float _burstMaxDuration = 0f;

        [Tooltip("Decoys: how long this jamming is expected to last (seconds from when it starts). " +
                 "Used by the Scryer Mk II to replace a decoy shortly before it runs out. " +
                 "WhileFlying: the rocket's flight time until it dies or bursts. OnBurst: the cloud's Duration. " +
                 "0 = unknown (counted as active until it stops).")]
        [SerializeField]
        private float _expectedJamDuration = 0f;

        [Header("Tactical map")]
        [Tooltip("Recolour this jammer's area on the tactical map. Off = the game's default colour (red).")]
        [SerializeField]
        private bool _overrideMapAreaColor = false;

        [Tooltip("Colour of the area on the tactical map when the override is on. Transparency comes from the game's own setting.")]
        [SerializeField]
        private Color _mapAreaColor = new Color(1f, 0.85f, 0.2f, 1f);

        public bool DirectAtTarget => !_omnidirectional;

        /// <summary>What this module jams. Used by the Scryer Mk II to find and manage decoys.</summary>
        public SignatureType SigType => _sigType;

        public float MaxAimingAngle => _maxAimingAngle;

        // Server: the spawned effect we own.
        private ActiveEWarEffect _effect;
        private bool _effectFollows;

        // Client (non-host): our local copy of a following effect, identified via RPC.
        private Transform _clientEffect;

        private void Awake()
        {
            if (_missile == null)
                _missile = GetComponentInParent<Missile>();

            if (_missile == null)
            {
                Debug.LogError($"[LegacyJammerModule] {name}: no Missile assigned or found in parents.");
                return;
            }

            if (!(_missile is IEWarHost))
                Debug.LogError($"[LegacyJammerModule] {name}: {_missile.GetType().Name} does not implement IEWarHost; the effect will have no host.");

            if (_trigger == JammerTrigger.OnBurst && !(_missile is IEWarBurstSource))
                Debug.LogError($"[LegacyJammerModule] {name}: Trigger is OnBurst but {_missile.GetType().Name} does not implement IEWarBurstSource; it will never jam.");
        }

        protected virtual void Update()
        {
            if (_missile == null)
                return;

            if (isServer)
            {
                // OnBurst modules don't poll: the missile calls HandleBurst directly.
                if (_trigger == JammerTrigger.WhileFlying)
                    UpdateWhileFlying();
            }
            else if (_clientEffect != null && (_missile.IsDead || !_clientEffect.gameObject.activeInHierarchy))
            {
                // Missile died, or the server repooled the effect: stop moving it.
                _clientEffect = null;
            }
        }

        private void UpdateWhileFlying()
        {
            if (_missile.IsDead)
                ReleaseEffect();
            else if (_effect == null && IsHostLaunched())
                _effect = SpawnJammingEffect(_missile, transform.position, transform.rotation, follow: true);
        }

        /// <summary>
        /// Called by the missile on the server at the moment it bursts (see EWarAirburstDecoy.OnBurst).
        /// Does nothing unless Trigger is OnBurst.
        /// </summary>
        public void HandleBurst(NetworkPoolable burstInstance)
        {
            if (_trigger != JammerTrigger.OnBurst || !NetworkServer.active || _missile == null || burstInstance == null)
                return;

            ActiveEWarEffect effect = SpawnJammingEffect(_missile, burstInstance.transform.position, burstInstance.transform.rotation, follow: false);

            // The burst object owns the effect's lifetime from here on, independent of the rocket.
            BurstEffectLink link = burstInstance.gameObject.AddComponent<BurstEffectLink>();
            link.Init(effect, _burstMaxDuration);
        }

        // Move a following effect after the missile has moved this frame.
        private void LateUpdate()
        {
            if (_effect != null)
            {
                if (_effectFollows)
                    Follow(_effect.transform);
            }
            else if (_clientEffect != null)
            {
                Follow(_clientEffect);
            }
        }

        private void Follow(Transform effectTransform)
        {
            effectTransform.SetPositionAndRotation(transform.position, transform.rotation);
        }

        private bool IsHostLaunched()
        {
            return !(_missile is IEWarLaunchState state) || state.IsLaunched;
        }

        public ActiveEWarEffect SpawnJammingEffect(Missile missile)
        {
            return SpawnJammingEffect(missile, transform.position, transform.rotation, follow: true);
        }

        private ActiveEWarEffect SpawnJammingEffect(Missile missile, Vector3 position, Quaternion rotation, bool follow)
        {
            GameObject prefab = SingletonMonobehaviour<EWarPrefabCollection>.Instance.GetPrefab(_effectType).gameObject;
            ActiveEWarEffect effect = NetworkObjectPooler.Instance.GetNextOrNew<ActiveEWarEffect>(prefab, position, rotation);

            // ORDER MATTERS (same as the game's JammerSupportDescriptor): Imbue before SetParams.
            // On a dedicated server, Imbue calls CreateDisplayArea(), which dereferences
            // SkirmishGameManager.Instance.LocalPlayer (null on a headless server). It is only
            // skipped because _propertiesSet is still false at this point.
            effect.Imbue(missile);
            effect.SetParams(_sigType, _omnidirectional, _coneFov, _maxRange, _effectAreaRatio, _radiatedPower, _gain, _edgeFalloff, showLOB: false);

            _effectFollows = follow;

            // Clients need to know which effect is ours if it follows the missile, or to recolour it.
            // A stationary, uncoloured effect is already right on every machine when it spawns.
            if (follow || _overrideMapAreaColor)
                RpcAttachEffect(effect.netIdentity, follow);

            // Host: the server's copy is also this player's display.
            if (NetworkClient.active)
                ApplyMapTint(effect.gameObject);

            RegisterDecoy(effect);

            return effect;
        }

        // Decoys tell the Scryer Mk II registry that their ship has an active decoy of this signature type.
        private void RegisterDecoy(ActiveEWarEffect effect)
        {
            if (!(_missile is IEWarLaunchState state))
                return;

            ShipController ship = state.LaunchedFromShip;
            if (ship != null)
                DecoyRegistry.Register(effect, ship, _missile, _sigType, _expectedJamDuration);
        }

        private void ReleaseEffect()
        {
            if (_effect == null)
                return;

            DecoyRegistry.Unregister(_effect);
            _effect.RepoolSelf();
            _effect = null;
            _effectFollows = false;
        }

        private void OnDisable()
        {
            // Covers missiles disabled without Update seeing them die. Burst effects are not
            // stored here; their BurstEffectLink releases them.
            if (NetworkServer.active && _effect != null)
                ReleaseEffect();
            _clientEffect = null;
        }

        // ---------------------------------------------------------------------
        // Hand-written ClientRpc (this class is marked MirrorProcessed, so the
        // weaver skips it; same pattern as the game's decompiled RPCs).
        // ---------------------------------------------------------------------

        private void RpcAttachEffect(NetworkIdentity effectIdentity, bool follow)
        {
            PooledNetworkWriter writer = NetworkWriterPool.GetWriter();
            writer.WriteNetworkIdentity(effectIdentity);
            writer.WriteBool(follow);
            SendRPCInternal(typeof(LegacyJammerModule), nameof(RpcAttachEffect), writer, 0, false);
            NetworkWriterPool.Recycle(writer);
        }

        private static void InvokeRpcAttachEffect(NetworkBehaviour obj, NetworkReader reader, NetworkConnectionToClient senderConnection)
        {
            if (!NetworkClient.active)
            {
                Debug.LogError("RPC RpcAttachEffect called on server.");
                return;
            }
            NetworkIdentity identity = reader.ReadNetworkIdentity();
            bool follow = reader.ReadBool();
            ((LegacyJammerModule)obj).ClientAttachEffect(identity, follow);
        }

        private void ClientAttachEffect(NetworkIdentity effectIdentity, bool follow)
        {
            // Host: the server side already moves and recolours it.
            if (isServer)
                return;

            if (effectIdentity == null)
            {
                Debug.LogWarning($"[LegacyJammerModule] {name}: effect not found on client.");
                return;
            }

            if (follow)
            {
                _clientEffect = effectIdentity.transform;
                Follow(_clientEffect);
            }

            ApplyMapTint(effectIdentity.gameObject);
        }

        // Display only: recolours this machine's copy of the effect's tactical-map area.
        private void ApplyMapTint(GameObject effectObject)
        {
            if (!_overrideMapAreaColor || effectObject == null)
                return;

            JammerMapTint tint = effectObject.GetComponent<JammerMapTint>();
            if (tint == null)
                tint = effectObject.AddComponent<JammerMapTint>();
            tint.Apply(_mapAreaColor);
        }

        static LegacyJammerModule()
        {
            RemoteCallHelper.RegisterRpcDelegate(typeof(LegacyJammerModule), nameof(RpcAttachEffect), new CmdDelegate(InvokeRpcAttachEffect));
        }

        private void MirrorProcessed()
        {
        }
    }

    /// <summary>
    /// Server-only helper added at runtime to a burst object (e.g. DecoyCloud).
    /// Releases the burst jamming effect when the burst object is repooled (disabled),
    /// or after an optional maximum duration, then removes itself so the pooled object is clean.
    /// </summary>
    public class BurstEffectLink : MonoBehaviour
    {
        private ActiveEWarEffect _effect;
        private float _maxDuration;
        private float _age;

        public void Init(ActiveEWarEffect effect, float maxDuration)
        {
            _effect = effect;
            _maxDuration = maxDuration;
            _age = 0f;
        }

        private void Update()
        {
            if (_maxDuration <= 0f)
                return;

            _age += Time.deltaTime;
            if (_age >= _maxDuration)
                Release();
        }

        private void OnDisable()
        {
            Release();
        }

        private void Release()
        {
            if (_effect != null)
            {
                DecoyRegistry.Unregister(_effect);
                if (NetworkServer.active)
                    _effect.RepoolSelf();
            }
            _effect = null;
            Destroy(this);
        }
    }

    /// <summary>
    /// Display-only helper added at runtime to a jamming effect on players' machines.
    /// Recolours the tactical-map area with a MaterialPropertyBlock (the shared material is untouched)
    /// and clears the override when the effect is returned to the pool, so the next jammer that
    /// reuses the effect - including the game's own - gets its normal colour.
    /// Stays on the pooled effect so it isn't added and destroyed every time.
    /// </summary>
    public class JammerMapTint : MonoBehaviour
    {
        // "EffectColor" in the game's "Shader Graphs/Jamming_Area" shader.
        private static readonly int ColorId = Shader.PropertyToID("Color_67F96457");

        private Renderer[] _renderers;
        private MaterialPropertyBlock _block;

        public void Apply(Color color)
        {
            if (_renderers == null)
            {
                var found = new List<Renderer>();
                foreach (Renderer r in GetComponentsInChildren<Renderer>(true))
                {
                    if (r.sharedMaterial != null && r.sharedMaterial.HasProperty(ColorId))
                        found.Add(r);
                }
                _renderers = found.ToArray();
            }

            if (_block == null)
                _block = new MaterialPropertyBlock();

            foreach (Renderer r in _renderers)
            {
                if (r == null)
                    continue;
                r.GetPropertyBlock(_block);
                _block.SetColor(ColorId, color);
                r.SetPropertyBlock(_block);
            }
        }

        // The effect was returned to the pool.
        private void OnDisable()
        {
            if (_renderers == null)
                return;
            foreach (Renderer r in _renderers)
                if (r != null)
                    r.SetPropertyBlock(null);
        }
    }
}
