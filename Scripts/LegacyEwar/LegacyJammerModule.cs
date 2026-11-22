using Game.EWar;
using Game.Sensors;
using Mirror;
using Mirror.RemoteCalls;
using Munitions;
using UnityEngine;
using Utility;

namespace LegacyJammers
{
    /// <summary>
    /// Spawns an ActiveEWarEffect for a decoy missile and keeps it on the missile.
    /// Like the game's JammerSupportDescriptor, the effect is NOT parented to the missile
    /// (parenting would inherit the missile's scale and shrink the tactical-map cone).
    /// Instead, every machine moves its copy of the effect to this module's transform each frame.
    /// </summary>
    public class LegacyJammerModule : NetworkBehaviour, ITuneableEWar
    {
        [Tooltip("The parent missile. Must implement IEWarHost.")]
        [SerializeField]
        private Missile _missile;

        [SerializeField]
        private EWarPrefabCollection.EwarType _effectType = EWarPrefabCollection.EwarType.SensorJamming;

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
        private float _maxAimingAngle = 30f;

        public bool DirectAtTarget => !_omnidirectional;

        public float MaxAimingAngle => _maxAimingAngle;

        // Server: the spawned effect we own.
        private ActiveEWarEffect _effect;

        // Client (non-host): our local copy of the effect, identified via RPC.
        private Transform _clientEffect;

        private void Awake()
        {
            if (_missile == null)
                _missile = GetComponentInParent<Missile>();

            if (_missile == null)
                Debug.LogError($"[LegacyJammerModule] {name}: no Missile assigned or found in parents.");
            else if (!(_missile is IEWarHost))
                Debug.LogError($"[LegacyJammerModule] {name}: {_missile.GetType().Name} does not implement IEWarHost; the effect will have no host.");
        }

        protected virtual void Update()
        {
            if (_missile == null)
                return;

            if (isServer)
            {
                if (_missile.IsDead)
                    ReleaseEffect();
                else if (_effect == null && IsHostLaunched())
                    _effect = SpawnJammingEffect(_missile);
            }
            else if (_clientEffect != null && (_missile.IsDead || !_clientEffect.gameObject.activeInHierarchy))
            {
                // Missile died, or the server repooled the effect: stop moving it.
                _clientEffect = null;
            }
        }

        // Move the effect after the missile has moved this frame.
        private void LateUpdate()
        {
            if (_effect != null)
                Follow(_effect.transform);
            else if (_clientEffect != null)
                Follow(_clientEffect);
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
            GameObject prefab = SingletonMonobehaviour<EWarPrefabCollection>.Instance.GetPrefab(_effectType).gameObject;
            ActiveEWarEffect effect = NetworkObjectPooler.Instance.GetNextOrNew<ActiveEWarEffect>(prefab, transform.position, transform.rotation);

            // ORDER MATTERS (same as the game's JammerSupportDescriptor): Imbue before SetParams.
            // On a dedicated server, Imbue calls CreateDisplayArea(), which dereferences
            // SkirmishGameManager.Instance.LocalPlayer (null on a headless server). It is only
            // skipped because _propertiesSet is still false at this point.
            effect.Imbue(missile);
            effect.SetParams(_sigType, _omnidirectional, _coneFov, _maxRange, _effectAreaRatio, _radiatedPower, _gain, 0f, showLOB: false);

            // Tell clients which effect belongs to this missile so they can move their copy too.
            RpcAttachEffect(effect.netIdentity);

            return effect;
        }

        private void ReleaseEffect()
        {
            if (_effect == null)
                return;

            _effect.RepoolSelf();
            _effect = null;
        }

        private void OnDisable()
        {
            // Covers OnRepoolDelayed(disabledImmediately: true), where Update never sees IsDead.
            if (NetworkServer.active && _effect != null)
                ReleaseEffect();
            _clientEffect = null;
        }

        // ---------------------------------------------------------------------
        // Hand-written ClientRpc (this class is marked MirrorProcessed, so the
        // weaver skips it; same pattern as the game's decompiled RPCs).
        // ---------------------------------------------------------------------

        private void RpcAttachEffect(NetworkIdentity effectIdentity)
        {
            PooledNetworkWriter writer = NetworkWriterPool.GetWriter();
            writer.WriteNetworkIdentity(effectIdentity);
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
            ((LegacyJammerModule)obj).ClientAttachEffect(reader.ReadNetworkIdentity());
        }

        private void ClientAttachEffect(NetworkIdentity effectIdentity)
        {
            // Host: the server side already moves it.
            if (isServer)
                return;

            if (effectIdentity == null)
            {
                Debug.LogWarning($"[LegacyJammerModule] {name}: effect not found on client.");
                return;
            }

            _clientEffect = effectIdentity.transform;
            Follow(_clientEffect);
        }

        static LegacyJammerModule()
        {
            RemoteCallHelper.RegisterRpcDelegate(typeof(LegacyJammerModule), nameof(RpcAttachEffect), new CmdDelegate(InvokeRpcAttachEffect));
        }

        private void MirrorProcessed()
        {
        }
    }
}
