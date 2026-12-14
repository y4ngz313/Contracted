using System.Collections;
using System.Collections.Generic;
using System.Text;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// The networked Pest Control trap. The host spawns one at a resolved
    /// <see cref="PestControlTrapPlacement"/>; every peer builds its OWN copy of the geometry
    /// from the replicated footprint and lever pose plus the NetworkObject's own spawn transform,
    /// so no mesh, collider, or rope ever crosses the wire.
    ///
    /// What IS replicated: the footprint and the host's validated lever pose (NetworkVariables the
    /// host writes in <see cref="OnNetworkSpawn"/>, so every client and every late joiner gets them
    /// in the spawn payload), the motion state (server-authoritative, drives the local animation on
    /// every peer), and the capture tally. The lever routes through a ServerRpc; the server is
    /// the only thing that decides whether a pull drops, winches, or is ignored.
    ///
    /// The production contract lifecycle owns spawning and cleanup; the debug API uses the same
    /// controller and registry so diagnostics continue to exercise the real network path.
    /// </summary>
    internal sealed class PestControlTrapController : NetworkBehaviour
    {
        internal enum TrapState : byte
        {
            Armed = 0,
            Dropping = 1,
            Dropped = 2,
            Raising = 3,
            Rearming = 4
        }

        /// <summary>Cooldown after a winch completes before the lever can drop the corral again.</summary>
        internal const float RearmSeconds = 10f;

        /// <summary>Beat between the cage landing and the capture being called in.</summary>
        private const float CaptureBeatSeconds = 1.5f;

        /// <summary>Generosity on the capture box: a monster clipping the edge still counts.</summary>
        private const float CaptureMarginMeters = 0.35f;

        /// <summary>How far inside the fence a contained specimen is held, so it never sits in a wall.</summary>
        private const float ContainmentInsetMeters = 0.35f;

        private const float CaptureHeightBelow = 1.5f;
        private const float CaptureHeightAbove = 3.5f;
        private const float SpecimenCheckIntervalSeconds = 0.15f;
        private const float SlamNoiseRange = 22f;
        private const float SlamNoiseLoudness = 0.95f;
        private const float AudioCarryMeters = 45f;

        private static readonly List<PestControlTrapController> Active = new List<PestControlTrapController>();
        private static readonly Vector3 UnsetLeverPosition = new Vector3(float.NaN, float.NaN, float.NaN);

        private readonly NetworkVariable<float> _footprint = new NetworkVariable<float>(0f);
        private readonly NetworkVariable<float> _ceilingClearance = new NetworkVariable<float>(PestControlTrapPlacer.MinCeilingMeters);
        private readonly NetworkVariable<byte> _state = new NetworkVariable<byte>((byte)TrapState.Armed);
        private readonly NetworkVariable<int> _capturedTotal = new NetworkVariable<int>(0);
        /// <summary>
        /// Captures the contract asks for, decided once by the host at spawn from the moon's
        /// risk tier. Replicated so every peer, late joiners included, reads the host's count rather
        /// than its own config; the host writes it before the spawn message is built.
        /// </summary>
        private readonly NetworkVariable<int> _capturesRequired = new NetworkVariable<int>(0);
        private readonly NetworkVariable<bool> _specimenLured = new NetworkVariable<bool>(false);
        /// <summary>
        /// The lever pose the host validated: world position and yaw in degrees. Every
        /// peer builds its lever exactly here and none solves its own, so the lever stands where the
        /// host checked it (in the cage's room, on reachable floor). NaN until the host's value is
        /// present, so "not arrived" can never be mistaken for a real pose at the origin.
        /// </summary>
        private readonly NetworkVariable<Vector3> _leverPosition = new NetworkVariable<Vector3>(UnsetLeverPosition);
        private readonly NetworkVariable<float> _leverYaw = new NetworkVariable<float>(float.NaN);

        // Host only: the spawn values TrySpawn hands over before Spawn, written into the variables in
        // OnNetworkSpawn so the spawn message carries every one of them.
        private bool _hasPendingSpawn;
        private float _pendingFootprint;
        private float _pendingCeilingClearance;
        private int _pendingCapturesRequired;
        private Vector3 _pendingLeverPosition;
        private float _pendingLeverYaw;

        /// <summary>The PEST_ZAP_FX warning is written once per trap, not once per zap.</summary>
        private bool _loggedZapSkipped;

        private PestControlTrapPreview _preview;
        private PestControlTrapSoundRig _sound;

        /// <summary>
        /// This machine started a predicted throw for its own pull and the server's echo
        /// of it has not arrived yet, plus that throw's direction. The echo restarts the throw on the
        /// server's clock as the same pull, so its lever clack is not heard twice.
        /// </summary>
        private bool _localPullAwaitingEcho;
        private bool _localPullDown;
        private Coroutine _rearmRoutine;
        private Coroutine _captureRoutine;

        /// <summary>
        /// How often a caged specimen is handed a fresh point inside the fence to walk to,
        /// and how far that point may be nudged to land on the NavMesh island under the cage.
        /// </summary>
        private const float PaceIntervalMinSeconds = 1.2f;
        private const float PaceIntervalMaxSeconds = 2.8f;
        private const float PaceSampleRadiusMeters = 1.0f;

        /// <summary>Server-only. One live specimen the cage is holding, plus its pacing clock.</summary>
        private sealed class ContainedSpecimen
        {
            public EnemyAI Enemy;
            public float NextPaceAt;
        }

        /// <summary>Server-only. Live specimens the cage is currently holding.</summary>
        private readonly List<ContainedSpecimen> _contained = new List<ContainedSpecimen>(4);

        /// <summary>
        /// Server-only. Creatures being zapped after a credited capture and the removal
        /// steps the host still owes each. The ledger, not <see cref="_contained"/>, finishes a zap,
        /// so a lever raise mid-zap cannot free the creature.
        /// </summary>
        private readonly PestControlZapLedger<EnemyAI> _zaps = new PestControlZapLedger<EnemyAI>();
        private readonly List<EnemyAI> _zapTargets = new List<EnemyAI>(4);
        private readonly List<PestControlZapDue<EnemyAI>> _zapSteps = new List<PestControlZapDue<EnemyAI>>(4);
        private static readonly System.Func<ContainedSpecimen, EnemyAI> ContainedEnemy = entry => entry.Enemy;
        private static readonly System.Func<EnemyAI, bool> ZapTargetGone = IsZapTargetGone;
        private static readonly System.Func<EnemyAI, bool> CreditedEnemy = IsCreditedEnemy;
        private string _lastCaptureSummary = "none";
        private float _nextSpecimenCheckAt;

        /// <summary>
        /// Server-only: who pulled the lever that dropped the cage currently in the air.
        /// The capture that follows is credited to them. <c>ulong.MaxValue</c> means the drop came
        /// from the debug API (or a pull whose sender was lost), and the credit fans out crew-wide.
        ///
        /// The id outlives the pull by the cage drop, so its owner may leave before the capture
        /// resolves. It is deliberately NOT re-validated here: the roster check lives at the
        /// single choke point in <c>ContractProgressionEvents.ResolveCredited</c>, which reroutes
        /// a departed puller's credit to the crew. A puller who merely died still keeps it.
        /// </summary>
        private ulong _dropInitiatorClientId = ContractProgressionEventIds.UnknownPlayerClientId;

        /// <summary>
        /// Server-only. The index the next plain capture event publishes with. It starts at 2,
        /// the index of the second capture, and moves only on a capture event, so each one
        /// keeps its own id whichever drop turns out to be the completion.
        /// </summary>
        private int _captureEventIndex = 2;

        /// <summary>Most recently spawned live trap. Production owns at most one per round.</summary>
        internal static PestControlTrapController Instance
        {
            get
            {
                for (int i = Active.Count - 1; i >= 0; i--)
                {
                    if (Active[i] != null)
                        return Active[i];
                }

                return null;
            }
        }

        internal TrapState State => (TrapState)_state.Value;

        internal float FootprintMeters => _footprint.Value;

        internal int CapturedTotal => _capturedTotal.Value;

        internal int CapturesRequired => _capturesRequired.Value;

        internal bool SpecimenLured => _specimenLured.Value;

        internal Vector3 MarkerPosition => transform.position + Vector3.up * 0.15f;

        internal string LastCaptureSummary => _lastCaptureSummary;

        internal PestControlTrapPreview Preview => _preview;

        /// <summary>The host's replicated lever position; NaN until it is present on this peer.</summary>
        internal Vector3 LeverPosition => _leverPosition.Value;

        /// <summary>The host's replicated lever yaw in degrees; NaN until it is present on this peer.</summary>
        internal float LeverYaw => _leverYaw.Value;

        /// <summary>True once both halves of the host's lever pose are present on this peer.</summary>
        internal bool HasLeverPose => !float.IsNaN(_leverYaw.Value) && !float.IsNaN(_leverPosition.Value.x);

        /// <summary>
        /// Host-only. Call BEFORE <c>NetworkObject.Spawn</c>. The values are written into the
        /// replicated variables in <see cref="OnNetworkSpawn"/>, which the host runs before it builds
        /// the spawn message, so every client and every late joiner receives all of them in the
        /// spawn payload and assembles once, with nothing left to arrive later.
        /// <paramref name="leverPosition"/> and <paramref name="leverYaw"/> are the host's validated
        /// lever pose; no peer solves its own.
        /// </summary>
        internal void ServerPrepare(
            float footprintMeters,
            float ceilingClearanceMeters,
            int capturesRequired,
            Vector3 leverPosition,
            float leverYaw)
        {
            _hasPendingSpawn = true;
            _pendingFootprint = Mathf.Clamp(
                footprintMeters,
                PestControlTrapPlacer.MinFootprintMeters * 0.5f,
                PestControlTrapPlacer.MaxFootprintMeters);
            _pendingCeilingClearance = Mathf.Max(PestControlTrapPlacer.MinCeilingMeters, ceilingClearanceMeters);
            _pendingCapturesRequired = PestControlCaptureProgress.ClampRequired(capturesRequired);
            _pendingLeverPosition = leverPosition;
            _pendingLeverYaw = leverYaw;
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            // Before anything reads the trap, and before NGO serializes the spawn message (Spawn runs
            // this first), so the payload carries every value and no client waits on a later delta.
            if (IsServer && _hasPendingSpawn)
            {
                _capturesRequired.Value = _pendingCapturesRequired;
                _ceilingClearance.Value = _pendingCeilingClearance;
                _leverPosition.Value = _pendingLeverPosition;
                _leverYaw.Value = _pendingLeverYaw;
                _footprint.Value = _pendingFootprint;
            }

            if (!Active.Contains(this))
                Active.Add(this);
            PestControlContract.RegisterTrap(this);

            _footprint.OnValueChanged += OnFootprintChanged;
            _leverPosition.OnValueChanged += OnLeverPositionChanged;
            _leverYaw.OnValueChanged += OnLeverYawChanged;
            _state.OnValueChanged += OnStateChanged;

            // The spawn payload normally holds everything, so this builds here. The handlers above
            // cover a value that still lands after spawn: EnsureAssembled waits for the footprint
            // AND the whole lever pose, so no arrival order can build the lever at a missing pose.
            EnsureAssembled();
        }

        public override void OnNetworkDespawn()
        {
            PestControlContract.UnregisterTrap(this);
            // A zap is never left half-done by its cage going away mid-round.
            if (IsServer)
                ServerFinishZaps();
            // The specimens outlive the trap: the cage going away has to stop pinning them, or the
            // clamp would keep dragging them back to a trap that no longer exists.
            _contained.Clear();
            _footprint.OnValueChanged -= OnFootprintChanged;
            _leverPosition.OnValueChanged -= OnLeverPositionChanged;
            _leverYaw.OnValueChanged -= OnLeverYawChanged;
            _state.OnValueChanged -= OnStateChanged;
            base.OnNetworkDespawn();
        }

        public override void OnDestroy()
        {
            PestControlContract.UnregisterTrap(this);
            Active.Remove(this);
            base.OnDestroy();
        }

        private void OnFootprintChanged(float previous, float current)
        {
            EnsureAssembled();
        }

        private void OnLeverPositionChanged(Vector3 previous, Vector3 current)
        {
            EnsureAssembled();
        }

        private void OnLeverYawChanged(float previous, float current)
        {
            EnsureAssembled();
        }

        private void EnsureAssembled()
        {
            // Built once, and only from host values: the lever goes exactly where the host validated
            // it, and a trap built before its pose arrived would keep a lever nobody checked.
            if (_preview != null || _footprint.Value <= 0f || !HasLeverPose)
                return;

            _preview = PestControlTrapAssembler.Build(
                transform,
                PestControlTrapAssembler.NetworkedRootName,
                transform.position,
                transform.rotation.eulerAngles.y,
                _footprint.Value,
                _ceilingClearance.Value,
                interactive: true,
                leverPosition: _leverPosition.Value,
                leverYaw: _leverYaw.Value);
            if (_preview == null)
                return;

            _preview.LeverPulled = OnLocalLeverPulled;
            _preview.FenceLanded += OnLocalFenceLanded;
            _preview.FenceRaised += OnLocalFenceRaised;

            BuildAudio();
            _preview.SnapTo(StateToMotion((TrapState)_state.Value));
            ApplyLeverTip((TrapState)_state.Value);
        }

        /// <summary>
        /// The cues play from the trap's moving parts at the preview's visual beats; see
        /// <see cref="PestControlTrapSoundRig"/>. Attached before the late-join snap, which is silent.
        /// </summary>
        private void BuildAudio()
        {
            if (_sound != null)
                return;

            _sound = PestControlTrapSoundRig.Attach(_preview, AudioCarryMeters);
        }

        private float _stateEnteredAt;
        private float _nextSpecimenGuaranteeCheckAt;
        private float _noIndoorSpecimenSince = -1f;
        private int _assistSpawnsIssued;
        private const float DropMotionWatchdogSeconds = 4.5f;
        private const float RaiseMotionWatchdogSeconds = 6.5f;
        private const float SpecimenGuaranteeIntervalSeconds = 5f;
        private const float SpecimenGuaranteeWaitSeconds = 45f;

        private void Update()
        {
            if (!IsServer)
                return;

            ServerTickMotionWatchdog();
            ServerTickCatchableSpecimenGuarantee();
            ServerObserveSpecimenOnPlatform(force: false);
            ServerTickContainment();
            ServerTickZaps();
        }

        /// <summary>
        /// A6-F8: if a host-local preview animation callback (FenceLanded / FenceRaised) never fires
        /// because the preview was unbuilt or interrupted, resolve the motion state on the server so
        /// the lever is never permanently locked in Dropping or Raising.
        /// </summary>
        private void ServerTickMotionWatchdog()
        {
            TrapState state = (TrapState)_state.Value;
            if (state == TrapState.Dropping && _stateEnteredAt > 0f && Time.unscaledTime - _stateEnteredAt >= DropMotionWatchdogSeconds)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.PestControl] Trap stayed in Dropping for {Time.unscaledTime - _stateEnteredAt:0.0}s without landing callback; forcing capture resolution.");
                OnLocalFenceLanded();
            }
            else if (state == TrapState.Raising && _stateEnteredAt > 0f && Time.unscaledTime - _stateEnteredAt >= RaiseMotionWatchdogSeconds)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.PestControl] Trap stayed in Raising for {Time.unscaledTime - _stateEnteredAt:0.0}s without raise callback; forcing rearm.");
                OnLocalFenceRaised();
            }
        }

        /// <summary>
        /// A6-F4: on low-spawn seeds where no living indoor monster exists for an extended stretch,
        /// spawn one native indoor specimen from a distant vent (at most one assist per required
        /// capture) so the crew is never stuck waiting in an empty facility.
        /// </summary>
        private void ServerTickCatchableSpecimenGuarantee()
        {
            if (CapturedTotal >= CapturesRequired || (TrapState)_state.Value != TrapState.Armed)
            {
                _noIndoorSpecimenSince = -1f;
                return;
            }
            if (_assistSpawnsIssued >= Mathf.Max(1, CapturesRequired))
                return;
            if (Time.unscaledTime < _nextSpecimenGuaranteeCheckAt)
                return;
            _nextSpecimenGuaranteeCheckAt = Time.unscaledTime + SpecimenGuaranteeIntervalSeconds;

            RoundManager round = RoundManager.Instance;
            if (round == null || round.currentLevel?.Enemies == null || round.allEnemyVents == null || round.allEnemyVents.Length == 0)
                return;

            List<EnemyAI> spawned = round.SpawnedEnemies;
            if (spawned != null)
            {
                for (int i = 0; i < spawned.Count; i++)
                {
                    EnemyAI enemy = spawned[i];
                    if (enemy != null && !enemy.isEnemyDead && !enemy.isOutside)
                    {
                        _noIndoorSpecimenSince = -1f;
                        return;
                    }
                }
            }

            if (_noIndoorSpecimenSince < 0f)
            {
                _noIndoorSpecimenSince = Time.unscaledTime;
                return;
            }

            if (Time.unscaledTime - _noIndoorSpecimenSince < SpecimenGuaranteeWaitSeconds)
                return;

            int enemyIndex = PickAssistIndoorEnemyIndex(round);
            EnemyVent vent = PickDistantAssistVent(round);
            if (enemyIndex < 0 || vent == null || vent.floorNode == null)
                return;

            _noIndoorSpecimenSince = -1f;
            _assistSpawnsIssued++;
            round.cannotSpawnMoreInsideEnemies = false;
            round.SpawnEnemyGameObject(vent.floorNode.position, vent.floorNode.eulerAngles.y, enemyIndex);
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] No living indoor specimen found for {SpecimenGuaranteeWaitSeconds:0}s; spawned native indoor specimen index={enemyIndex} from vent '{vent.name}' (assist {_assistSpawnsIssued}/{CapturesRequired}).");
        }

        private static int PickAssistIndoorEnemyIndex(RoundManager round)
        {
            var enemies = round.currentLevel.Enemies;
            int totalRarity = 0;
            for (int i = 0; i < enemies.Count; i++)
            {
                var entry = enemies[i];
                if (PestControlContract.IsCatchableIndoorEntry(entry))
                    totalRarity += entry.rarity;
            }
            if (totalRarity <= 0)
                return -1;

            int roll = Random.Range(0, totalRarity);
            for (int i = 0; i < enemies.Count; i++)
            {
                var entry = enemies[i];
                if (!PestControlContract.IsCatchableIndoorEntry(entry))
                    continue;
                if (roll < entry.rarity)
                    return i;
                roll -= entry.rarity;
            }
            return -1;
        }

        private EnemyVent PickDistantAssistVent(RoundManager round)
        {
            EnemyVent best = null;
            float bestDistSq = -1f;
            for (int i = 0; i < round.allEnemyVents.Length; i++)
            {
                EnemyVent vent = round.allEnemyVents[i];
                if (vent == null || vent.floorNode == null)
                    continue;
                float distSq = (vent.floorNode.position - transform.position).sqrMagnitude;
                if (distSq > bestDistSq)
                {
                    bestDistSq = distSq;
                    best = vent;
                }
            }
            return best;
        }

        // ---------------------------------------------------------------- lever

        private void OnLocalLeverPulled(PlayerControllerB player)
        {
            TrapState state = (TrapState)_state.Value;
            bool pushingDown = state == TrapState.Armed;
            _localPullAwaitingEcho = false;
            if (state == TrapState.Armed || state == TrapState.Dropped)
            {
                _preview?.BeginLeverVisual(pushingDown, 0f, PestControlTrapPreview.LeverThrowOrigin.LocalPrediction);
                PestControlLeverPlayerAnimation.Play(player, pushingDown, 0f, _preview);
                _localPullAwaitingEcho = true;
                _localPullDown = pushingDown;
            }

            PullLeverServerRpc();
        }

        [ServerRpc(RequireOwnership = false)]
        internal void PullLeverServerRpc(ServerRpcParams rpcParams = default)
        {
            TrapState state = (TrapState)_state.Value;
            bool pushingDown = state == TrapState.Armed;
            // The sender is the only identification of the person whose pull causes the capture below.
            if (!ServerHandlePull(rpcParams.Receive.SenderClientId))
                return;

            double startedAt = NetworkManager != null ? NetworkManager.ServerTime.Time : 0d;
            PlayLeverAnimationClientRpc(rpcParams.Receive.SenderClientId, pushingDown, startedAt);
        }

        [ClientRpc]
        private void PlayLeverAnimationClientRpc(ulong playerClientId, bool pushingDown, double serverStartedAt)
        {
            EnsureAssembled();
            double serverNow = NetworkManager != null ? NetworkManager.ServerTime.Time : serverStartedAt;
            float elapsed = Mathf.Max(0f, (float)(serverNow - serverStartedAt));
            bool ownPull = NetworkManager != null && playerClientId == NetworkManager.LocalClientId;
            bool continuesLocalPull = ownPull && _localPullAwaitingEcho && _localPullDown == pushingDown;
            if (ownPull)
                _localPullAwaitingEcho = false;
            _preview?.BeginLeverVisual(
                pushingDown,
                elapsed,
                continuesLocalPull
                    ? PestControlTrapPreview.LeverThrowOrigin.LocalEcho
                    : PestControlTrapPreview.LeverThrowOrigin.Remote);
            PestControlLeverPlayerAnimation.Play(playerClientId, pushingDown, elapsed, _preview);
        }

        /// <summary>
        /// Server-side decision point shared by the lever and the debug API.
        /// <paramref name="initiatorClientId"/> is the player whose pull this is, or
        /// <see cref="ContractProgressionEventIds.UnknownPlayerClientId"/> when there is no
        /// identifiable actor - the resulting capture credit then fans out crew-wide.
        /// </summary>
        internal bool ServerHandlePull(ulong initiatorClientId)
        {
            if (!IsServer)
                return false;

            switch ((TrapState)_state.Value)
            {
                case TrapState.Armed:
                    ServerObserveSpecimenOnPlatform(force: true);
                    _dropInitiatorClientId = initiatorClientId;
                    _stateEnteredAt = Time.unscaledTime;
                    _state.Value = (byte)TrapState.Dropping;
                    return true;
                case TrapState.Dropped:
                    ServerReleaseContained("lever winch");
                    _stateEnteredAt = Time.unscaledTime;
                    _state.Value = (byte)TrapState.Raising;
                    return true;
                default:
                    return false;
            }
        }

        internal bool ServerRequestDrop()
        {
            if (!IsServer || (TrapState)_state.Value != TrapState.Armed)
                return false;

            ServerObserveSpecimenOnPlatform(force: true);
            // Debug drop: nobody pulled a lever, so the resulting capture pays crew-wide.
            _dropInitiatorClientId = ContractProgressionEventIds.UnknownPlayerClientId;
            _stateEnteredAt = Time.unscaledTime;
            _state.Value = (byte)TrapState.Dropping;
            return true;
        }

        internal bool ServerRequestRaise()
        {
            if (!IsServer || (TrapState)_state.Value != TrapState.Dropped)
                return false;

            ServerReleaseContained("debug raise");
            _stateEnteredAt = Time.unscaledTime;
            _state.Value = (byte)TrapState.Raising;
            return true;
        }

        // ---------------------------------------------------------------- state

        private void OnStateChanged(byte previous, byte current)
        {
            var state = (TrapState)current;
            EnsureAssembled();
            ApplyLeverTip(state);
            if (_preview == null)
                return;

            switch (state)
            {
                case TrapState.Dropping:
                    _preview.TryDrop(out _);
                    break;
                case TrapState.Raising:
                    // The winch cue rides FenceRaiseBegan so it lands when the drum actually turns,
                    // rather than on the frame the state replicated.
                    _preview.TryRaise(out _);
                    break;
                case TrapState.Dropped:
                    // Only reached without the animation when a peer's state jumped (late RPC
                    // ordering); the snap keeps geometry and replicated state consistent.
                    if (_preview.State != PestControlTrapPreview.TrapMotionState.Dropped)
                        _preview.SnapTo(PestControlTrapPreview.TrapMotionState.Dropped);
                    break;
                case TrapState.Armed:
                    if ((TrapState)previous == TrapState.Rearming)
                        _preview.GetComponent<PestControlTrapSoundRig>()?.PlayRearmReadyCue();
                    if (_preview.State != PestControlTrapPreview.TrapMotionState.Rest
                        && _preview.State != PestControlTrapPreview.TrapMotionState.Raising)
                        _preview.SnapTo(PestControlTrapPreview.TrapMotionState.Rest);
                    break;
                case TrapState.Rearming:
                    if (_preview.State != PestControlTrapPreview.TrapMotionState.Rest
                        && _preview.State != PestControlTrapPreview.TrapMotionState.Raising)
                        _preview.SnapTo(PestControlTrapPreview.TrapMotionState.Rest);
                    break;
            }
        }

        private void ApplyLeverTip(TrapState state)
        {
            if (_preview == null)
                return;

            switch (state)
            {
                case TrapState.Armed:
                    _preview.SetLeverHoverTip("Drop cage", true);
                    break;
                case TrapState.Dropped:
                    _preview.SetLeverHoverTip("Raise cage", true);
                    break;
                case TrapState.Dropping:
                    // A6-F6: show distinct dropping/raising labels instead of "Resetting winch..." for every busy state.
                    _preview.SetLeverHoverTip("[ Dropping... ]", false);
                    break;
                case TrapState.Raising:
                    _preview.SetLeverHoverTip("[ Raising... ]", false);
                    break;
                default:
                    _preview.SetLeverHoverTip("[ Resetting winch... ]", false);
                    break;
            }
        }

        private static PestControlTrapPreview.TrapMotionState StateToMotion(TrapState state)
        {
            return state == TrapState.Dropped || state == TrapState.Dropping
                ? PestControlTrapPreview.TrapMotionState.Dropped
                : PestControlTrapPreview.TrapMotionState.Rest;
        }

        // ------------------------------------------------------------- landing

        private void OnLocalFenceLanded()
        {
            if (!IsServer)
                return;

            RoundManager.Instance?.PlayAudibleNoise(transform.position, SlamNoiseRange, SlamNoiseLoudness);
            _state.Value = (byte)TrapState.Dropped;

            if (_captureRoutine != null)
                StopCoroutine(_captureRoutine);
            _captureRoutine = StartCoroutine(ServerResolveCapture());
        }

        private void OnLocalFenceRaised()
        {
            if (!IsServer)
                return;

            _state.Value = (byte)TrapState.Rearming;
            if (_rearmRoutine != null)
                StopCoroutine(_rearmRoutine);
            _rearmRoutine = StartCoroutine(ServerRearm());
        }

        private IEnumerator ServerRearm()
        {
            yield return new WaitForSeconds(RearmSeconds);
            if (IsServer && (TrapState)_state.Value == TrapState.Rearming)
                _state.Value = (byte)TrapState.Armed;

            _rearmRoutine = null;
        }

        // ------------------------------------------------------------- capture

        private IEnumerator ServerResolveCapture()
        {
            var captured = new List<EnemyAI>(4);
            CollectCapturedEnemies(captured);
            if (captured.Count == 0)
            {
                PlayEmptyDropCueClientRpc();
                _captureRoutine = null;
                yield break;
            }

            // Custody starts on the landing frame, not after the beat. The specimen is a live AI
            // that was already trying to leave, and anything between the cage sealing and the clamp
            // engaging is a window it can walk out of.
            for (int i = 0; i < captured.Count; i++)
            {
                Contain(captured[i]);
                BroadcastEnemyThrash(captured[i]);
            }

            // Thrash beat: let the monster be heard reacting to the cage before the contract calls
            // it contained, so the capture lands as an event rather than a silent counter tick.
            yield return new WaitForSeconds(CaptureBeatSeconds);

            // The credited set: every caught creature still alive after the beat. The zap takes this
            // same list (ServerBeginZaps), so a lever raise during the beat, which already let the
            // creatures out of custody, still zaps every one the capture credits.
            if (PestControlZapLedger<EnemyAI>.KeepCredited(captured, CreditedEnemy) == 0)
            {
                _captureRoutine = null;
                yield break;
            }

            var names = new List<string>(captured.Count);
            for (int i = 0; i < captured.Count; i++)
                names.Add(ResolveEnemyName(captured[i]));

            int before = _capturedTotal.Value;
            _capturedTotal.Value += names.Count;
            int total = _capturedTotal.Value;
            int required = PestControlCaptureProgress.ClampRequired(_capturesRequired.Value);
            string summary = BuildCaptureSummary(names);
            // Only the drop that first brings the total to the host's required count is the
            // completion beat, and a drop that catches several monsters counts each. Every
            // capture is credited - the completion once, every other drop as repeatable capture
            // credit - and to the player whose pull dropped this cage.
            PestControlCaptureProgress.CaptureEvent captureEvent =
                PestControlCaptureProgress.Classify(before, total, required);
            if (captureEvent == PestControlCaptureProgress.CaptureEvent.Completed)
            {
                ContractProgressionEvents.PublishPestControlCompleted(
                    total, "containment cage", _dropInitiatorClientId);
            }
            else
            {
                ContractProgressionEvents.PublishPestControlCapture(
                    _captureEventIndex, total, "containment cage", _dropInitiatorClientId);
                _captureEventIndex++;
            }
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] PEST_CAPTURE count={names.Count} total={total}/{required} " +
                $"event={captureEvent} {summary} (contained, alive)");
            AnnounceCaptureClientRpc(summary);
            ServerBeginZaps(captured);
            _captureRoutine = null;
        }

        // ----------------------------------------------------------- containment

        /// <summary>
        /// Takes a live specimen into custody. It stays spawned, alive and audible through the
        /// capture beat; once the capture is credited the cage zaps it (<see cref="ServerBeginZaps"/>),
        /// and a creature already being zapped is never taken back in.
        /// </summary>
        private void Contain(EnemyAI enemy)
        {
            if (enemy == null || _zaps.IsZapping(enemy) || IndexOfContained(enemy) >= 0)
                return;

            _contained.Add(new ContainedSpecimen { Enemy = enemy, NextPaceAt = 0f });
        }

        private int IndexOfContained(EnemyAI enemy)
        {
            for (int i = 0; i < _contained.Count; i++)
            {
                if (_contained[i].Enemy == enemy)
                    return i;
            }

            return -1;
        }

        /// <summary>
        /// Keeps every contained specimen inside the cage.
        ///
        /// The seal colliders and the carving NavMeshObstacles already go up at the landing, so a
        /// specimen pathing normally cannot walk out. That is not the whole population: plenty of
        /// interior enemies warp, phase, or are shoved by their own AI, and any of those would pop
        /// through a collider the AI never consults. So containment does not trust the barrier —
        /// each tick, anything that has left the volume is put back into it. That is deliberately
        /// the only restraint: the specimen keeps its AI, so it still thrashes, animates and
        /// vocalises inside the cage instead of freezing into a prop.
        ///
        /// Keeping its AI is not the same as keeping it moving. Once the four carving
        /// obstacles go up, the island of NavMesh under the specimen reaches none of the AI nodes
        /// its search routine roams between, so every candidate is rejected as unreachable and the
        /// routine never hands the agent a destination again: the specimen stands where the cage
        /// caught it until a player steps in and gives it something to chase. So the cage paces it
        /// itself: while nothing is being chased, it is handed a fresh point inside the fence every
        /// couple of seconds. A live chase is left alone, which is what keeps a caged teammate in
        /// danger.
        /// </summary>
        private void ServerTickContainment()
        {
            if (_contained.Count == 0)
                return;

            float fenceSide = Mathf.Max(0f, _footprint.Value - PestControlTrapAssembler.FenceInsetMeters);
            float half = Mathf.Max(0.1f, fenceSide * 0.5f - ContainmentInsetMeters);

            for (int i = _contained.Count - 1; i >= 0; i--)
            {
                ContainedSpecimen entry = _contained[i];
                EnemyAI enemy = entry.Enemy;
                if (enemy == null || enemy.isEnemyDead || enemy.NetworkObject == null || !enemy.NetworkObject.IsSpawned)
                {
                    _contained.RemoveAt(i);
                    continue;
                }

                Vector3 local = transform.InverseTransformPoint(enemy.transform.position);
                float clampedX = Mathf.Clamp(local.x, -half, half);
                float clampedZ = Mathf.Clamp(local.z, -half, half);
                float clampedY = Mathf.Clamp(local.y, 0f, CaptureHeightAbove);
                if (!Mathf.Approximately(clampedX, local.x)
                    || !Mathf.Approximately(clampedZ, local.z)
                    || !Mathf.Approximately(clampedY, local.y))
                {
                    MoveEnemyTo(enemy, transform.TransformPoint(new Vector3(clampedX, clampedY, clampedZ)));
                }

                ServerPaceSpecimen(entry, half);
            }
        }

        /// <summary>
        /// Hands a caged specimen a random point inside the fence to walk to, on the cadence in
        /// <see cref="PaceIntervalMinSeconds"/>..<see cref="PaceIntervalMaxSeconds"/>. Writes the
        /// same fields the AI's own search routine would (<c>destination</c> plus the two
        /// steering flags) so <c>EnemyAI.DoAIInterval</c> keeps steering there, and pushes the
        /// agent directly so it starts this frame rather than on the next interval.
        /// </summary>
        private void ServerPaceSpecimen(ContainedSpecimen entry, float half)
        {
            EnemyAI enemy = entry.Enemy;
            if (Time.time < entry.NextPaceAt)
                return;

            entry.NextPaceAt = Time.time + Random.Range(PaceIntervalMinSeconds, PaceIntervalMaxSeconds);

            // A live chase is the AI doing exactly what a caged monster should: leave it alone.
            if (enemy.inSpecialAnimation || enemy.stunNormalizedTimer > 0f)
                return;
            if (enemy.movingTowardsTargetPlayer && enemy.targetPlayer != null && !enemy.targetPlayer.isPlayerDead)
                return;

            NavMeshAgent agent = enemy.agent;
            if (agent == null || !agent.enabled || !agent.isOnNavMesh)
                return;

            Vector3 target = transform.TransformPoint(new Vector3(
                Random.Range(-half, half), 0f, Random.Range(-half, half)));
            if (NavMesh.SamplePosition(target, out NavMeshHit hit, PaceSampleRadiusMeters, NavMesh.AllAreas))
                target = hit.position;

            enemy.movingTowardsTargetPlayer = false;
            enemy.moveTowardsDestination = true;
            enemy.destination = target;
            agent.SetDestination(target);
        }

        /// <summary>
        /// Repositions an enemy without desyncing its agent. Warping through the agent is what keeps
        /// the NavMesh path valid; writing the transform under a live agent leaves the two disagreeing
        /// and the enemy slides back to where the agent still thinks it is.
        /// </summary>
        private static void MoveEnemyTo(EnemyAI enemy, Vector3 position)
        {
            NavMeshAgent agent = enemy.agent;
            if (agent != null && agent.enabled && agent.isOnNavMesh && agent.Warp(position))
                return;

            enemy.transform.position = position;
        }

        /// <summary>
        /// Lets every contained specimen go. The winch is the documented rescue mechanism for a
        /// caged teammate, and it cannot free a player without also freeing whatever else is in
        /// there. Only a raise during the capture beat finds anything here: once the capture is
        /// credited the zap has taken every specimen out of custody, and the zap ledger,
        /// not this list, finishes them. A raise during the beat ends custody but not the capture:
        /// the beat still credits every live creature it caught, and credited means zapped
        /// (<see cref="ServerBeginZaps"/> takes the credited set, wherever the creature now is).
        /// </summary>
        private void ServerReleaseContained(string reason)
        {
            if (_contained.Count == 0)
                return;

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] PEST_RELEASE count={_contained.Count} reason={reason}");
            _contained.Clear();
        }

        // ------------------------------------------------------------------ zap

        /// <summary>
        /// Zaps the credited capture: every creature still contained, which leaves custody
        /// and so ends its clamp and pacing, and every creature in <paramref name="credited"/>, even
        /// one a lever raise during the capture beat already released. Each is halted; every peer
        /// draws the arcs, the black-and-white strobe and the ash pile through <see cref="PlayZapClientRpc"/>; the host removes
        /// each one when its window ends (<see cref="ServerTickZaps"/>). Called only after the
        /// capture is credited: the credit skips dead enemies, so a kill before that point would
        /// cost the capture.
        /// </summary>
        /// <param name="credited">The capture's credited set, the list the credit was named from.</param>
        private void ServerBeginZaps(List<EnemyAI> credited)
        {
            _zapTargets.Clear();
            PestControlZapLedger<EnemyAI>.CollectZapTargets(_contained, ContainedEnemy, credited, _zapTargets);
            float now = Time.time;
            for (int i = 0; i < _zapTargets.Count; i++)
            {
                EnemyAI enemy = _zapTargets[i];
                bool gone = IsZapTargetGone(enemy) || enemy.isEnemyDead;
                bool canDie = !gone && enemy.enemyType != null && enemy.enemyType.canDie;
                if (!_zaps.TryBegin(enemy, gone, canDie, now, PestControlZapTimeline.ZapDurationSeconds, out PestControlZapRemoval removal))
                    continue;

                HaltNavigation(enemy);
                PlayZapClientRpc(new NetworkObjectReference(enemy.NetworkObject), PestControlZapTimeline.ZapDurationSeconds);
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.PestControl] PEST_ZAP begin enemy={ResolveEnemyName(enemy)} id={enemy.NetworkObjectId} " +
                    $"removal={removal} duration={PestControlZapTimeline.ZapDurationSeconds:0.0#}");
            }

            _zapTargets.Clear();
        }

        /// <summary>
        /// Stops the creature where the beams caught it. The pacing writes these same fields, and a
        /// stale destination would otherwise keep the agent walking. A client that owns the AI
        /// still steers it, but the stun every peer applies in <see cref="PlayZapClientRpc"/>
        /// holds most creatures as well.
        /// </summary>
        private static void HaltNavigation(EnemyAI enemy)
        {
            enemy.moveTowardsDestination = false;
            enemy.movingTowardsTargetPlayer = false;
            NavMeshAgent agent = enemy.agent;
            if (agent == null || !agent.enabled || !agent.isOnNavMesh)
                return;

            agent.ResetPath();
            agent.isStopped = true;
        }

        /// <summary>Server-only, every frame: runs the removal steps that came due.</summary>
        private void ServerTickZaps()
        {
            if (_zaps.Count == 0)
                return;

            _zapSteps.Clear();
            _zaps.CollectDue(Time.time, ZapTargetGone, _zapSteps);
            for (int i = 0; i < _zapSteps.Count; i++)
                ServerApplyZapStep(_zapSteps[i]);
            _zapSteps.Clear();
        }

        /// <summary>
        /// The trap is despawning (round teardown or a mid-round removal): every zap in flight is
        /// finished now rather than abandoned, so no shrunk live creature is left behind. Skipped
        /// while the network is shutting down, when nothing can be sent or despawned.
        /// </summary>
        private void ServerFinishZaps()
        {
            if (_zaps.Count == 0)
                return;

            NetworkManager manager = NetworkManager;
            if (manager != null && manager.IsListening && !manager.ShutdownInProgress)
            {
                _zapSteps.Clear();
                _zaps.DrainAll(ZapTargetGone, _zapSteps);
                for (int i = 0; i < _zapSteps.Count; i++)
                    ServerApplyZapStep(_zapSteps[i]);
                _zapSteps.Clear();
            }

            _zaps.Clear();
        }

        private static void ServerApplyZapStep(PestControlZapDue<EnemyAI> step)
        {
            EnemyAI enemy = step.Enemy;
            PestControlZapAction action = step.Action;
            // Re-checked per step: a teardown finish runs a kill and its despawn back to back, and
            // anything may have removed the creature since the step was collected.
            if (action != PestControlZapAction.Gone && IsZapTargetGone(enemy))
                action = PestControlZapAction.Gone;

            string name = ResolveEnemyName(enemy);
            try
            {
                switch (action)
                {
                    case PestControlZapAction.Kill:
                        // The fan-out vanilla's own KillEnemyServerRpc(false) uses (EnemyAI.cs:1957):
                        // KillEnemyClientRpc (EnemyAI.cs:1987) runs KillEnemy (:2012) on every peer,
                        // owner included, so the death cue, held-item drops and every KillEnemy hook
                        // fire everywhere. KillEnemy subtracts the power level once (guarded, :2090).
                        if (!enemy.isEnemyDead)
                            enemy.KillEnemyClientRpc(false);
                        break;
                    case PestControlZapAction.Despawn:
                        if (step.Removal == PestControlZapRemoval.Kill)
                        {
                            // Not DespawnEnemyOnServer: KillEnemy already subtracted the power level and
                            // DespawnEnemyGameObject (RoundManager.cs:2659) would subtract it again,
                            // unguarded. EnemyAI.OnDestroy (EnemyAI.cs:2071) drops the corpse from
                            // SpawnedEnemies, and its own subtraction is guarded by removedPowerLevel.
                            enemy.NetworkObject.Despawn(true);
                        }
                        else
                        {
                            ServerDespawnUndying(enemy);
                        }

                        break;
                }
            }
            catch (System.Exception exception)
            {
                // One creature's broken death hook must not strand the rest of this frame's steps.
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.PestControl] PEST_ZAP {action} failed for {name}: {exception.Message}");
                return;
            }

            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.PestControl] PEST_ZAP end enemy={name} action={action}");
        }

        /// <summary>
        /// Removes a creature that cannot die. <c>DespawnEnemyOnServer</c> (RoundManager.cs:2626)
        /// reaches <c>DespawnEnemyGameObject</c> (:2659), which subtracts the power level unguarded,
        /// and EnemyAI.OnDestroy (EnemyAI.cs:2071) then runs the guarded SubtractFromPowerLevel
        /// (:2090) again. Latching the guard first makes the subtraction happen exactly once.
        /// </summary>
        private static void ServerDespawnUndying(EnemyAI enemy)
        {
            enemy.removedPowerLevel = true;
            RoundManager round = RoundManager.Instance;
            if (round != null && enemy.enemyType != null)
            {
                round.DespawnEnemyOnServer(enemy.NetworkObject);
                return;
            }

            // DespawnEnemyGameObject reads the enemy type without a null check.
            enemy.NetworkObject.Despawn(true);
        }

        private static bool IsZapTargetGone(EnemyAI enemy)
        {
            return enemy == null || enemy.NetworkObject == null || !enemy.NetworkObject.IsSpawned;
        }

        /// <summary>What the capture credits after its beat: a creature still there and alive.</summary>
        private static bool IsCreditedEnemy(EnemyAI enemy)
        {
            return enemy != null && !enemy.isEnemyDead;
        }

        /// <summary>
        /// Every peer, host included (no local shortcut): stuns the creature for the
        /// window, which reads as electrocution and stops its attacks (types that cannot be stunned
        /// ignore it), and draws the zap on this machine's preview. A peer with no preview still
        /// stuns, and says once per trap why it drew nothing.
        ///
        /// Late join: nothing is replicated on purpose. The zap lasts 2.4 s; a joiner who missed
        /// this RPC sees the creature until the host's kill or despawn reaches it, and can never
        /// see a stuck arc or a creature left strobing, because both exist only on a received RPC
        /// and end on the local timer or with the body. The ash pile is local too, so a joiner sees
        /// no pile for a zap it missed.
        /// </summary>
        [ClientRpc]
        private void PlayZapClientRpc(NetworkObjectReference enemyRef, float durationSeconds)
        {
            EnsureAssembled();
            if (!enemyRef.TryGet(out NetworkObject networkObject) || networkObject == null)
                return;

            EnemyAI enemy = networkObject.GetComponent<EnemyAI>();
            if (enemy == null)
                return;

            // The rig is the one thing that kills the Stranger; the capture comes before its stun.
            (enemy as Y4NGZCompany.Escalations.Bundy.AI.BundyAIBase)?.BeginPestControlCapture();
            // SetEnemyStunned (EnemyAI.cs:179) reads the enemy type without a null check.
            if (enemy.enemyType != null)
                enemy.SetEnemyStunned(true, durationSeconds);
            if (_preview != null)
            {
                _preview.PlayZap(enemy.transform, durationSeconds);
            }
            else if (!_loggedZapSkipped)
            {
                _loggedZapSkipped = true;
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts.PestControl] PEST_ZAP_FX skipped: trap not assembled on this peer " +
                    $"(footprint={_footprint.Value:0.00} leverPose={(HasLeverPose ? "set" : "missing")})");
            }
        }

        private void CollectCapturedEnemies(List<EnemyAI> results)
        {
            List<EnemyAI> spawned = RoundManager.Instance?.SpawnedEnemies;
            if (spawned == null)
                return;

            for (int i = 0; i < spawned.Count; i++)
            {
                EnemyAI enemy = spawned[i];
                if (enemy == null || enemy.isEnemyDead || _zaps.IsZapping(enemy))
                    continue;

                if (IsEnemyInsideCaptureVolume(enemy))
                    results.Add(enemy);
            }

            if (results.Count > 0)
                _specimenLured.Value = true;
        }

        private void ServerObserveSpecimenOnPlatform(bool force)
        {
            // B2->A6: track live specimen presence rather than permanently latching true on the
            // first monster pass, so the radar marker reflects whether a target is currently under the cage.
            if (!IsServer || _footprint.Value <= 0f)
                return;
            if (!force && Time.unscaledTime < _nextSpecimenCheckAt)
                return;

            _nextSpecimenCheckAt = Time.unscaledTime + SpecimenCheckIntervalSeconds;
            List<EnemyAI> spawned = RoundManager.Instance?.SpawnedEnemies;
            if (spawned == null)
            {
                if (_specimenLured.Value)
                    _specimenLured.Value = false;
                return;
            }

            EnemyAI observed = null;
            for (int i = 0; i < spawned.Count; i++)
            {
                EnemyAI enemy = spawned[i];
                if (enemy == null || enemy.isEnemyDead || !IsEnemyInsideCaptureVolume(enemy))
                    continue;

                observed = enemy;
                break;
            }

            bool present = observed != null;
            if (_specimenLured.Value != present)
            {
                _specimenLured.Value = present;
                if (present)
                {
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts.PestControl] Specimen reached trap platform ({ResolveEnemyName(observed)}).");
                }
            }
        }

        private bool IsEnemyInsideCaptureVolume(EnemyAI enemy)
        {
            if (enemy == null)
                return false;

            float fenceSide = Mathf.Max(0f, _footprint.Value - PestControlTrapAssembler.FenceInsetMeters);
            float half = fenceSide * 0.5f + CaptureMarginMeters;
            // Centre-point test in the trap's own frame. Deliberately generous and loose on Y:
            // standing, jumping, or clipping slightly into the platform all count.
            Vector3 local = transform.InverseTransformPoint(enemy.transform.position);
            return Mathf.Abs(local.x) <= half
                   && Mathf.Abs(local.z) <= half
                   && local.y >= -CaptureHeightBelow
                   && local.y <= CaptureHeightAbove;
        }

        // B6-F7: replicate trapped specimen thrash audio so every client hears the capture reaction.
        private void BroadcastEnemyThrash(EnemyAI enemy)
        {
            if (enemy == null || enemy.enemyType == null)
                return;

            AudioClip[] clips = enemy.enemyType.audioClips;
            if (clips == null || clips.Length == 0)
                return;

            int clipIndex = Random.Range(0, clips.Length);
            if (enemy.NetworkObject != null && enemy.NetworkObject.IsSpawned && NetworkObject != null && NetworkObject.IsSpawned)
            {
                PlayEnemyThrashClientRpc(enemy.NetworkObjectId, clipIndex);
                return;
            }

            PlayEnemyThrash(enemy, clipIndex);
        }

        [ClientRpc]
        private void PlayEnemyThrashClientRpc(ulong enemyNetworkObjectId, int clipIndex)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.SpawnManager?.SpawnedObjects == null
                || !manager.SpawnManager.SpawnedObjects.TryGetValue(enemyNetworkObjectId, out NetworkObject netObj)
                || netObj == null)
                return;

            EnemyAI enemy = netObj.GetComponent<EnemyAI>() ?? netObj.GetComponentInChildren<EnemyAI>();
            PlayEnemyThrash(enemy, clipIndex);
        }

        [ClientRpc]
        private void PlayEmptyDropCueClientRpc()
        {
            EnsureAssembled();
            _preview?.GetComponent<PestControlTrapSoundRig>()?.PlayEmptyDropCue();
        }

        private static void PlayEnemyThrash(EnemyAI enemy, int clipIndex = -1)
        {
            if (enemy == null)
                return;

            AudioSource voice = enemy.creatureVoice != null ? enemy.creatureVoice : enemy.creatureSFX;
            if (voice == null || enemy.enemyType == null)
                return;

            AudioClip[] clips = enemy.enemyType.audioClips;
            if (clips == null || clips.Length == 0)
                return;

            int idx = clipIndex >= 0 && clipIndex < clips.Length ? clipIndex : Random.Range(0, clips.Length);
            AudioClip clip = clips[idx];
            if (clip != null)
                voice.PlayOneShot(clip, 1f);
        }

        private static string ResolveEnemyName(EnemyAI enemy)
        {
            if (enemy == null)
                return "unknown";

            if (enemy.enemyType != null && !string.IsNullOrWhiteSpace(enemy.enemyType.enemyName))
                return enemy.enemyType.enemyName;

            return enemy.gameObject.name;
        }

        private static string BuildCaptureSummary(List<string> names)
        {
            var counts = new Dictionary<string, int>(names.Count);
            for (int i = 0; i < names.Count; i++)
            {
                counts.TryGetValue(names[i], out int existing);
                counts[names[i]] = existing + 1;
            }

            var builder = new StringBuilder();
            foreach (KeyValuePair<string, int> pair in counts)
            {
                if (builder.Length > 0)
                    builder.Append(", ");
                builder.Append(pair.Key).Append(" x").Append(pair.Value);
            }

            return builder.ToString();
        }

        /// <summary>
        /// Carries the capture summary to every peer for the status readout.
        /// </summary>
        [ClientRpc]
        private void AnnounceCaptureClientRpc(string summary)
        {
            _lastCaptureSummary = string.IsNullOrEmpty(summary) ? "none" : summary;
        }
    }
}
