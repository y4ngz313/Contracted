using System;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Experience.Scan;
using Y4NGZCompany.Core.Compat;
namespace Y4NGZCompany.Escalations.Congregation
{
    internal enum CultistRole
    {
        Red,
        Black,
        White
    }

    internal enum CultistRitualPhase
    {
        Traveling,
        Phase1Idle,
        Phase2RedPray,
        Phase3AllPray,
        Stare,
        Aggro,
        Phase4Demon,
        Ruined,
        Fleeing
    }

    public sealed class CongregantAI : EnemyAI
    {
        private const float TravelMoveSpeed = 1.65f;
        private const float VisualWalkFullBlendSpeed = 1.35f;
        private const float MaxAnimationMatchedAggroMoveSpeed = 2.25f;
        private const float SeraphimFleeMoveSpeed = 4.6f;
        private const float FootstepMoveThreshold = 0.45f;
        private const float AttackImpactVolume = 0.82f;
        private const float AttackCancelFadeSeconds = 0.12f;
        // DrumSwing (2.000 s, contact at 1.200 s) matches the drum loop at playback speed 1.
        private const float DrumAttackSpeed = 1f;
        private const double DrumBeatSeconds = 2.0;
        private const float DrumBeatNormalizedTime = 36f / 60f;
        private const float DrumPhaseTolerance = 0.02f;
        // NavMeshAgent.OnEnable/Warp log "Failed to create agent because it is not close enough to
        // the NavMesh" for an off-mesh point, so the agent is only enabled or warped onto a sampled hit.
        private const float AgentEnableSampleRadius = 2f;
        private const float AgentRecoverSampleRadius = 14f;
        private const int ExpectedVisualRevision = 13;
        // #1702 S10b perception points: the head bone (CC rig), or this far above the root on a rig
        // without one; the chest a light can also catch.
        private const string HeadBoneName = "CC_Base_Head";
        private const float HeadFallbackHeight = 2.3f;
        private const float ChestHeight = 1.5f;
        // Vanilla's PlayFootstepServer/PlayFootstepLocal numbers, as WhistleblowerEnemyAI uses them:
        // noise 17 m at 0.4 walking and 22 m at 0.6 running, audible steps at 0.6 and 0.9.
        private const float WalkFootstepNoiseRange = 17f;
        private const float WalkFootstepNoiseLoudness = 0.4f;
        private const float RunFootstepNoiseRange = 22f;
        private const float RunFootstepNoiseLoudness = 0.6f;
        private const float WalkFootstepVolume = 0.6f;
        private const float RunFootstepVolume = 0.9f;
        private const float RunFootstepBlendThreshold = 0.5f;
        // Vanilla's four-player ceiling on simultaneous stepping bodies; see IsAudibleFootstepEmitter.
        private const int MaxAudibleFootstepEmitters = 4;
        private const float LocalAudioSourceHeight = 0.98f;
        // Vanilla tags a footstep the local player witnessed with 6.
        private const int FootstepNoiseId = 6;
        // Clients read the vanilla serverPosition/SmoothDamp path, which lands a 0.35 m step every
        // one or two 0.2 s AI intervals; ten 0.04 s visual ticks average across two of them.
        private const int ReplicatedMoveSampleCount = 10;
        private const float RitualPresenceRadius = 0.6f;
        private const float DrummerSettleStoppingDistance = 0.025f;
        private const float StuckWindowSeconds = 4f;
        private const float StuckMinTravelMeters = 0.5f;
        private const float AggroPathCheckInterval = 0.5f;
        private const float AggroPathEndTolerance = 3f;
        private const float AggroTargetLostGraceSeconds = 3f;
        private static readonly Vector3[] PathCornerBuffer = new Vector3[64];

        // Sidecar animator contract (VisualRevision 13), hashed once. Presence is resolved once per
        // animator in ResolveAnimatorParameters so a set never names a missing parameter or state;
        // a revision-12 controller has no GlanceYaw and the glance is skipped.
        private static readonly int MoveSpeedHash = Animator.StringToHash("MoveSpeed");
        private static readonly int GaitRateHash = Animator.StringToHash("GaitRate");
        private static readonly int RunBlendHash = Animator.StringToHash("RunBlend");
        private static readonly int PrayingHash = Animator.StringToHash("Praying");
        private static readonly int DeadHash = Animator.StringToHash("Dead");
        private static readonly int FleeingHash = Animator.StringToHash("Fleeing");
        private static readonly int AttackHash = Animator.StringToHash("Attack");
        private static readonly int AttackIndexHash = Animator.StringToHash("AttackIndex");
        private static readonly int AttackSpeedHash = Animator.StringToHash("AttackSpeed");
        private static readonly int DrummingHash = Animator.StringToHash("Drumming");
        private static readonly int HitHash = Animator.StringToHash("Hit");
        private static readonly int VisualRevisionHash = Animator.StringToHash("VisualRevision");
        private static readonly int GlanceYawHash = Animator.StringToHash("GlanceYaw");
        private static readonly int IdleStateHash = Animator.StringToHash("Idle");
        private static readonly int FleeStateHash = Animator.StringToHash("Flee");
        private static readonly int PrayEnterStateHash = Animator.StringToHash("PrayEnter");
        private static readonly int PrayLoopStateHash = Animator.StringToHash("PrayLoop");
        private static readonly int PrayExitStateHash = Animator.StringToHash("PrayExit");
        private static readonly int DrummingStateHash = Animator.StringToHash("Drumming");
        private static readonly int KnifeInwardStateHash = Animator.StringToHash("KnifeInward");
        private static readonly int KnifeOutwardStateHash = Animator.StringToHash("KnifeOutward");
        private static readonly int AttackNoneStateHash = Animator.StringToHash("None");
        private const string AttackLayerName = "Attack";
        private static bool _visualRevisionLogged;

        private NavMeshAgent _agent;
        private Animator _animator;
        private AudioSource _audioSource;
        private AudioSource _sfxAudioSource;
        // Intrusive peer-local registry: the escalation's Cultists list is populated only by the server.
        internal static CongregantAI LocalChantActors { get; private set; }
        internal CongregantAI NextLocalChantActor { get; private set; }
        private CongregantAI _previousLocalChantActor;
        private bool _chantRegistered;
        private AudioSource _chantSource;
        private bool _chantScheduled;
        private ScanNodeProperties _scanNode;
        private CapsuleCollider _bodyCollider;
        private CultistRole _role;
        private CultistRitualPhase _phase = CultistRitualPhase.Traveling;
        private Vector3 _ritualPoint;
        private Vector3 _ritualSpot;
        private int _index;
        private bool _initialized;
        private bool _runtimeReady;
        private bool _aggroed;
        private bool _deadHandled;
        private PlayerControllerB _targetPlayer;
        private ulong _targetClientId;
        private Vector3 _fleeFromPoint;
        private Vector3 _forcedFleeDirection;
        private float _nextDestinationTime;
        private float _nextAttackTime;
        private int _playerDamageSerial;
        private int _lastAppliedPlayerDamageSerial;
        private float _nextFleeDestinationTime;
        private float _nextVisualTickTime;
        // Server copy of the last SyncStateClientRpc payload; a resend goes out only on a change
        // or when CongregationEscalationState's late-join resync asks for one.
        private bool _hasSentSyncState;
        private bool _syncStateResendRequested;
        private CultistRole _sentRole;
        private CultistRitualPhase _sentPhase;
        private Vector3 _sentRitualPoint;
        private Vector3 _sentRitualSpot;
        private int _sentIndex;
        private bool _sentAggroed;
        private ulong _sentTargetClientId;
        private int _aggroTargetFrame = -1;
        private PlayerControllerB _aggroTargetThisFrame;
        private readonly Vector3[] _replicatedMoveSamplePositions = new Vector3[ReplicatedMoveSampleCount];
        private readonly float[] _replicatedMoveSampleTimes = new float[ReplicatedMoveSampleCount];
        private int _replicatedMoveSampleHead;
        private int _replicatedMoveSampleCount;
        private bool _locomotionOffsetApplied;
        private float _walkCycleOffset;
        private float _footfallPhase;
        private bool _footstepEmitting;
        private int[] _footstepBag = Array.Empty<int>();
        private int _footstepBagCursor;
        private int _lastFootstepClipIndex = -1;
        private bool _hasForcedFleeDirection;
        private bool _seraphimExecutionLocked;
        private bool _killedBySeraphim;
        private bool _agentConfigured;
        private bool _animatorParametersResolved;
        private bool _hasMoveSpeed;
        private bool _hasGaitRate;
        private bool _hasRunBlend;
        private bool _hasPraying;
        private bool _hasDead;
        private bool _hasFleeing;
        private bool _hasAttack;
        private bool _hasAttackIndex;
        private bool _hasAttackSpeed;
        private bool _hasDrumming;
        private bool _hasDrummingState;
        private bool _hasAttackNoneState;
        private int _attackLayer = -1;
        private bool _hasHit;
        private bool _hasGlanceYaw;
        private bool _serverRunRequested;
        private readonly NetworkVariable<bool> _runRequested = new NetworkVariable<bool>();
        private float _runProgress;
        private float _runBlend;
        private float _smoothedMoveSpeed;
        private float _lastVisualUpdateTime;
        private float _hitRecoveryUntil;
        private readonly CongregantAttackWindow _attackWindow = new CongregantAttackWindow();
        // Server: the slash the next attack plays; alternates per cultist, seeded from its index.
        private int _nextAttackIndex;
        // Every peer: the swing whose impact sound waits for its contact time (-1 = none).
        private int _pendingImpactIndex = -1;
        private ulong _pendingImpactTarget;
        private bool _pendingImpactArmed;
        private float _pendingImpactUntil;
        // Server-owned drummer flag; clients receive it through SyncStateClientRpc.
        private bool _drumming;
        private bool _sentDrumming;
        // Server: this congregant holds the drum (#845 D). Its ritual spot is the measured drummer
        // spot beside the drum, it faces _ritualFacePoint (drum-local -Z), and it is never stared
        // or aggroed.
        private bool _isDrummer;
        private Vector3 _ritualFacePoint;
        // Every peer: the ceremony's drum pitch, applied locally to the drummer's AttackSpeed.
        private float _drumTempo = 1f;
        // Every peer: the knife or drumstick in the right hand (#845 C), built locally on first use.
        private CongregantHandProp _handProp;
        private double _prayerStartedAt = -1d;
        private Vector3 _plannedSlot;
        private int _alternateAttempts;
        private bool _settled;
        private readonly NavMeshPath _navPath = new NavMeshPath();
        private int _footstepSurfaceIndex;
        private int _lastSurfaceFootstepClip = -1;
        private Vector3 _travelTarget;
        private bool _hasTravelTarget;
        // Server: why the walk cannot end on the spot (a fallback target, no path, off the NavMesh);
        // null on a complete path. Read by the arrival-timeout log.
        private string _travelBlockReason;
        private float _nextTravelResolveTime;
        private bool _wantsMovement;
        private Vector3 _stuckAnchor;
        private float _stuckWindowStart;
        private int _stuckStrikes;
        private PlayerControllerB _aggroPathTarget;
        private float _nextAggroPathCheckTime;
        private float _aggroTargetLostSince = -1f;
        // #1702 S10b glance. _glanceStep is the server's chosen step, sent in both state RPCs and
        // applied by clients; every peer eases _glanceYaw (the animator GlanceYaw) toward step / 3.
        private int _glanceStep;
        private int _sentGlanceStep;
        private float _lastGlanceSendTime = float.NegativeInfinity;
        private float _glanceYaw;
        // Server: the player the current glance follows (kept while it stays a candidate).
        private PlayerControllerB _glancePlayer;
        // Server: the last player whose hit landed; the death path's NeighbourDeath alarm names them.
        private PlayerControllerB _lastHitterServer;
        private Transform _headBone;
        private bool _headBoneResolved;

        internal CultistRole Role => _role;
        internal bool IsWhiteCultist => _role == CultistRole.White;
        internal bool IsAggroed => _aggroed;
        internal bool IsFleeingFromSeraphim => _phase == CultistRitualPhase.Fleeing;
        internal bool IsSeraphimExecutionLocked => _seraphimExecutionLocked;
        internal Vector3 RitualSlot => _ritualSpot;
        internal bool HasReachedRitualSpot => _settled && _agent != null && _agent.enabled && _agent.isOnNavMesh
            && IsNearRitualSpot && FacingSlot();
        private bool IsNearRitualSpot => CongregationPlacementRules.AtSlot(
            HorizontalDistance(transform.position, _ritualSpot), transform.position.y - _ritualSpot.y, _isDrummer);

        private bool FacingSlot()
        {
            Vector3 toward = (_ritualFacePoint - transform.position).WithCultY(0f);
            return Vector3.Dot(transform.forward, toward.normalized) >= (_isDrummer ? 0.998f : 0.97f);
        }

        /// <summary>Server: the ceremony's drummer (#845 D).</summary>
        internal bool IsDrummer => _isDrummer;
        /// <summary>Server: the drummer reached the drum and is drumming.</summary>
        internal bool IsDrummingServer => _drumming && !isEnemyDead && IsNearRitualSpot;
        /// <summary>Server: still walking to its spot; takes the ceremony's phase on arrival.</summary>
        internal bool IsWalkingToRitualSpot => _phase == CultistRitualPhase.Traveling && !HasReachedRitualSpot;
        /// <summary>Server: at its spot in a ceremony phase and not chasing anyone. #1702 D3: "at its
        /// spot" is measured, within <see cref="RitualPresenceRadius"/> of the ritual spot.</summary>
        internal bool IsPresentAtRitual => !isEnemyDead && !_aggroed && !_seraphimExecutionLocked
            && (_phase == CultistRitualPhase.Phase1Idle || _phase == CultistRitualPhase.Phase2RedPray || _phase == CultistRitualPhase.Phase3AllPray)
            && Mathf.Abs(transform.position.y - _ritualSpot.y) <= 0.35f
            && HorizontalDistance(transform.position, _ritualSpot) <= RitualPresenceRadius;

        private static double CeremonyTime => NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening
            ? NetworkManager.Singleton.ServerTime.Time : Time.timeAsDouble;

        private void StampPrayer()
        {
            if (isEnemyDead || _aggroed || !ShouldPrayInCurrentPhase())
                _prayerStartedAt = -1d;
            else if (_prayerStartedAt < 0d)
                _prayerStartedAt = CeremonyTime;
        }

        // The server's progress clock must run even if no camera can see the rig.
        internal bool IsPrayingForProgress => IsPresentAtRitual && ShouldPrayInCurrentPhase()
            && CongregationProgress.PrayerEntered(_prayerStartedAt, CeremonyTime);
        /// <summary>Every peer: the base layer is in the Drumming state.</summary>
        internal bool IsInDrummingState => _animator != null && _hasDrummingState
            && _animator.GetCurrentAnimatorStateInfo(0).shortNameHash == DrummingStateHash;
        /// <summary>Server perception (#1702 S10b): the head, where sight starts and a light can
        /// land; the CC head bone, else <see cref="HeadFallbackHeight"/> above the root.</summary>
        internal Vector3 PerceptionHeadPoint => _headBone != null
            ? _headBone.position
            : transform.position + Vector3.up * HeadFallbackHeight;
        /// <summary>Server perception: the chest point a light can also land on.</summary>
        internal Vector3 PerceptionChestPoint => transform.position + Vector3.up * ChestHeight;
        /// <summary>Server perception: the root's forward; the sight cone and the glance yaw are
        /// measured from it, never from the animated head.</summary>
        internal Vector3 PerceptionForward => transform.forward;
        /// <summary>Server: may glance (#1702 S10b): alive, in a ritual phase of its own, not chasing
        /// and not held by the Seraphim. Staring and fleeing are not ritual phases.</summary>
        internal bool CanGlanceServer => !isEnemyDead && !_aggroed && !_seraphimExecutionLocked
            && CongregationEscalationState.IsRitualPhase(_phase);
        /// <summary>Server: the glance step last chosen and sent.</summary>
        internal int GlanceStepServer => _glanceStep;
        /// <summary>Server: the player the current glance follows, or null.</summary>
        internal PlayerControllerB GlancePlayerServer => _glancePlayer;
        /// <summary>Server: the last player whose hit landed on this congregant, or null.</summary>
        internal PlayerControllerB LastHitterServer => _lastHitterServer;

        /// <summary>Server, arrival-timeout log (#1702 D3): false when this congregant has reached its
        /// spot; else its index, horizontal distance to the spot and why it is not there.</summary>
        internal bool TryGetArrivalShortfall(out int index, out float spotDistance, out string reason)
        {
            index = _index;
            spotDistance = HorizontalDistance(transform.position, _ritualSpot);
            reason = isEnemyDead ? "dead"
                : HasReachedRitualSpot ? null
                : _aggroed ? "aggro"
                : _travelBlockReason ?? "still walking";
            return reason != null;
        }

        // Vanilla counts stunNormalizedTimer down in EnemyAI.Update on every peer, and every peer
        // sets it locally (StunGrenadeItem.StunExplosion, EnemyAICollisionDetect), so no RPC.
        private bool IsStunned => stunNormalizedTimer > 0f;

        private static float AnimationMatchedAggroMoveSpeed => Mathf.Clamp(
            ContractsBootstrap.CultistAggroMoveSpeed.Value,
            1f,
            MaxAnimationMatchedAggroMoveSpeed);

        internal void InitializeServer(CultistRole role, Vector3 ritualPoint, Vector3 ritualSpot, int index)
        {
            _role = role;
            _ritualPoint = ritualPoint;
            _plannedSlot = _ritualSpot = ritualSpot;
            _alternateAttempts = 0;
            _prayerStartedAt = -1d;
            _index = index;
            _phase = CultistRitualPhase.Traveling;
            _initialized = true;
            _aggroed = false;
            _targetPlayer = null;
            _targetClientId = 0UL;
            _fleeFromPoint = ritualPoint;
            _forcedFleeDirection = Vector3.zero;
            _hasForcedFleeDirection = false;
            _seraphimExecutionLocked = false;
            _killedBySeraphim = false;
            _nextFleeDestinationTime = 0f;
            _nextAttackIndex = _index & 1;
            _drumming = false;
            _isDrummer = false;
            _ritualFacePoint = ritualPoint;
            _drumTempo = 1f;
            _glanceStep = 0;
            _glancePlayer = null;
            _lastHitterServer = null;
            ConfigureAnimationPhaseOffset();
            enemyHP = Mathf.Max(1, ContractsBootstrap.CultistHealth.Value);
            isEnemyDead = false;
            isOutside = true;
            ventAnimationFinished = true;
            EnsureRuntimeComponents();
            ApplyAgentPhaseSettings();
            SnapToNavMesh(transform.position, 6f);
            _hasTravelTarget = false;
            _settled = false;
            _travelBlockReason = null;
            ResetStuckWatchdog();
            if (TryResolveTravelTarget())
                SetDestinationThrottled(_travelTarget, 0f);
            ApplyAnimationState(forceIdlePose: false);
            ApplyLocomotionCycleOffset();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Cultist {_index} initialized role={_role} spawn={transform.position}, ritualSpot={_ritualSpot}, ritual={_ritualPoint}.");
        }

        internal void SyncInitialState()
        {
            if (!IsServerAuthority() || NetworkObject == null || !NetworkObject.IsSpawned)
                return;

            SendSyncState();
        }

        /// <summary>Server: rebroadcast the full state on the next tick. Called by the
        /// Congregation late-join resync, which replaces the old 4 s heartbeat as the path that
        /// brings a joining client's cultists up to date.</summary>
        internal void RequestStateResend()
        {
            _syncStateResendRequested = true;
        }

        private void SyncStateIfChanged()
        {
            if (NetworkObject == null || !NetworkObject.IsSpawned)
                return;

            if (_hasSentSyncState
                && !_syncStateResendRequested
                && _sentRole == _role
                && _sentPhase == _phase
                && _sentIndex == _index
                && _sentAggroed == _aggroed
                && _sentTargetClientId == _targetClientId
                && _sentRitualPoint == _ritualPoint
                && _sentRitualSpot == _ritualSpot
                && _sentDrumming == _drumming
                && _sentGlanceStep == _glanceStep)
                return;

            SendSyncState();
        }

        private void SendSyncState()
        {
            StampPrayer();
            ClearGlanceUnlessEligibleServer();
            _hasSentSyncState = true;
            _syncStateResendRequested = false;
            _sentRole = _role;
            _sentPhase = _phase;
            _sentIndex = _index;
            _sentAggroed = _aggroed;
            _sentTargetClientId = _targetClientId;
            _sentRitualPoint = _ritualPoint;
            _sentRitualSpot = _ritualSpot;
            _sentDrumming = _drumming;
            _sentGlanceStep = _glanceStep;
            SyncStateClientRpc((int)_role, (int)_phase, _ritualPoint, _ritualSpot, _index, _aggroed, _targetClientId, isEnemyDead, _drumming, _glanceStep, _prayerStartedAt);
        }

        // Phase-only sync. Records the four fields it carries so SyncStateIfChanged does not follow
        // every phase or glance change with a full-state resend on the next Update. Every server
        // method that takes the congregant out of the ritual phases (stare, aggro, flee, Seraphim
        // execution, a non-ritual SetRitualPhaseServer) ends here, so its own RPC carries the clear.
        private void SendPhaseSync()
        {
            StampPrayer();
            ApplyBodyCollisionState();
            ClearGlanceUnlessEligibleServer();
            _sentPhase = _phase;
            _sentAggroed = _aggroed;
            _sentTargetClientId = _targetClientId;
            _sentGlanceStep = _glanceStep;
            SyncPhaseClientRpc((int)_phase, _aggroed, _targetClientId, _glanceStep);
        }

        /// <summary>Server, before either state RPC (#1702 S10b): a congregant that may no longer
        /// glance drops its glance step and player.</summary>
        private void ClearGlanceUnlessEligibleServer()
        {
            if (CanGlanceServer)
                return;
            _glanceStep = 0;
            _glancePlayer = null;
        }

        /// <summary>Server, the Congregation's think tick (#1702 S10b): the glance it chose for this
        /// congregant (a null player and step 0 on target loss). A changed step goes out through
        /// the phase RPC, a clear at once and any other change at most every
        /// <see cref="CongregantPerception.GlanceMinResendSeconds"/>; an ineligible congregant only
        /// ever clears.</summary>
        internal void SetGlanceServer(PlayerControllerB player, int step)
        {
            if (!IsServerAuthority())
                return;
            if (!CanGlanceServer)
            {
                player = null;
                step = 0;
            }

            _glancePlayer = player;
            step = CongregantPerception.ClampGlanceStep(step);
            if (!CongregantPerception.ShouldSendGlance(step, _glanceStep, Time.time, _lastGlanceSendTime))
                return;

            _glanceStep = step;
            _lastGlanceSendTime = Time.time;
            if (NetworkObject != null && NetworkObject.IsSpawned)
                SendPhaseSync();
        }

        private void OnEnable()
        {
            if (_chantRegistered)
                return;
            _chantRegistered = true;
            NextLocalChantActor = LocalChantActors;
            if (LocalChantActors != null)
                LocalChantActors._previousLocalChantActor = this;
            LocalChantActors = this;
        }

        private void OnDisable()
        {
            UnregisterLocalChant();
        }

        public override void OnDestroy()
        {
            UnregisterLocalChant();
            base.OnDestroy();
        }

        private void UnregisterLocalChant()
        {
            DestroyLocalChant();
            if (!_chantRegistered)
                return;
            if (_previousLocalChantActor != null)
                _previousLocalChantActor.NextLocalChantActor = NextLocalChantActor;
            else
                LocalChantActors = NextLocalChantActor;
            if (NextLocalChantActor != null)
                NextLocalChantActor._previousLocalChantActor = _previousLocalChantActor;
            _previousLocalChantActor = null;
            NextLocalChantActor = null;
            _chantRegistered = false;
        }

        // State RPCs/phase changes stop at ApplyAnimationState; this also catches local death,
        // and a drummer identity message arriving later in the frame.
        private void LateUpdate()
        {
            StopChantIfIneligible();
        }

        // The replicated phase owns arrival: a server-approved fallback travel target is not
        // replicated, so comparing client position with the original ritual spot is not reliable.
        internal bool CanChantLocally => isActiveAndEnabled && !isEnemyDead && !_deadHandled
            && !_aggroed && !_seraphimExecutionLocked && !_isDrummer && !_drumming
            && !CongregationEscalationState.IsLocalChantDrummer(this)
            && CongregationEscalationState.CanPlayLocalChants
            && (_phase == CultistRitualPhase.Phase1Idle || _phase == CultistRitualPhase.Phase2RedPray
                || _phase == CultistRitualPhase.Phase3AllPray || _phase == CultistRitualPhase.Stare);

        internal bool NeedsLocalChant => !_chantScheduled && CanChantLocally;

        internal bool IsChantScheduled => _chantScheduled;

        internal void StopChantIfIneligible()
        {
            if (CanChantLocally)
                return;
            if (isEnemyDead || _deadHandled)
                DestroyLocalChant();
            else if (_chantScheduled)
            {
                if (_chantSource != null)
                    _chantSource.Stop();
                _chantScheduled = false;
            }
        }

        internal void ScheduleLocalChant(AudioClip clip, double dspStart, int sampleOffset)
        {
            if (!NeedsLocalChant || clip == null)
                return;
            if (_chantSource == null)
            {
                var emitter = new GameObject("CongregantChant");
                emitter.transform.SetParent(transform, false);
                emitter.transform.localPosition = new Vector3(0f, LocalAudioSourceHeight, 0f);
                _chantSource = emitter.AddComponent<AudioSource>();
                CongregationEscalationState.ConfigureCeremonySource(_chantSource, clip, true, CongregationAudioMix.Chant);
                _chantVolume = CongregationAudioMix.Chant.Volume;
                emitter.AddComponent<OccludeAudio>().useReverb = true;
            }
            _chantSource.timeSamples = sampleOffset;
            _chantSource.PlayScheduled(dspStart);
            _chantScheduled = true;
        }

        internal void DestroyLocalChant()
        {
            if (_chantSource != null)
            {
                _chantSource.Stop();
                UnityEngine.Object.Destroy(_chantSource.gameObject);
                _chantSource = null;
            }
            _chantScheduled = false;
            _chantVolume = -1f;
        }

        // #1336: the choir cap's last applied level, so AudioSource.volume is written only on change.
        private float _chantVolume = -1f;

        internal void SetChantVolume(float volume)
        {
            if (_chantSource == null || _chantVolume == volume)
                return;
            _chantSource.volume = volume;
            _chantVolume = volume;
        }

        public override void Start()
        {
            EnsureBehaviourStates();
            base.Start();
            // Vanilla never seeds these on a non-owner; until an UpdateEnemyRotationClientRpc
            // arrives, base.Update would lerp a late joiner's body toward world yaw 0.
            if (!IsOwner)
            {
                previousYRotation = transform.eulerAngles.y;
                targetYRotation = transform.eulerAngles.y;
            }
            EnsureRuntimeComponents();
            enemyHP = Mathf.Max(enemyHP, Mathf.Max(1, ContractsBootstrap.CultistHealth.Value));
            ventAnimationFinished = true;
            // An outdoor enemy on every peer (PlayerIsTargetable reads it), whatever the EnemyType says.
            isOutside = true;
            // CongregantAI issues its own throttled SetDestination; vanilla DoAIInterval must not
            // re-issue `destination` on top of it or log its off-mesh error every interval.
            moveTowardsDestination = false;
            movingTowardsTargetPlayer = false;
            // Vanilla serverPosition/SmoothDamp is the only transform path (the prefab carries no
            // NetworkTransform); WhistleblowerEnemyAI's values keep a walking body from stepping.
            updatePositionThreshold = 0.35f;
            syncMovementSpeed = 0.13f;
            openDoorSpeedMultiplier = 1f;
            if (!_initialized)
            {
                _ritualPoint = transform.position;
                _ritualSpot = transform.position;
                _ritualFacePoint = transform.position;
            }
            ConfigureAnimationPhaseOffset();
            ApplyAnimationState(forceIdlePose: false);
            ApplyLocomotionCycleOffset();
        }

        public override void Update()
        {
            base.Update();

            if (!_runtimeReady)
                EnsureRuntimeComponents();

            if (IsServerAuthority())
                UpdateRunIntent();

            if (Time.time >= _nextVisualTickTime)
            {
                _nextVisualTickTime = Time.time + 0.04f;
                UpdateAnimationMoveSpeed();
            }

            UpdateAttackImpactAudio();

            if (isEnemyDead)
            {
                HandleDeadState();
                // A body still answers the late-join resend, so a joiner sees it dead.
                if (IsServerAuthority())
                    SyncStateIfChanged();
                return;
            }

            if (!IsServerAuthority())
                return;

            SyncStateIfChanged();
            if (IsStunned)
            {
                _attackWindow.Cancel();
                StopAgentMotion();
                ResetStuckWatchdog();
                return;
            }

            UpdatePendingAttack();
            if (_agent == null)
                return;
            if (!_agent.enabled)
            {
                // A flee order can land while the agent is still off the mesh; keep trying to seat it.
                if (_phase == CultistRitualPhase.Fleeing && !_seraphimExecutionLocked)
                    EnsureAgentReadyForFlee();
                return;
            }

            EnsureOnNavMesh();
            _wantsMovement = false;

            switch (_phase)
            {
                case CultistRitualPhase.Traveling:
                    UpdateTravel();
                    break;
                case CultistRitualPhase.Stare:
                    UpdateStare();
                    break;
                case CultistRitualPhase.Aggro:
                    UpdateAggro();
                    break;
                case CultistRitualPhase.Fleeing:
                    UpdateFlee();
                    break;
                case CultistRitualPhase.Phase1Idle:
                case CultistRitualPhase.Phase2RedPray:
                case CultistRitualPhase.Phase3AllPray:
                case CultistRitualPhase.Phase4Demon:
                    UpdateRitualPose();
                    break;
            }

            UpdateStuckWatchdog();
        }

        public override void DoAIInterval()
        {
            base.DoAIInterval();
        }

        public override void OnCollideWithPlayer(Collider other)
        {
        }

        public override void HitEnemy(int force = 1, PlayerControllerB playerWhoHit = null, bool playHitSFX = false, int hitID = -1)
        {
            if (isEnemyDead)
                return;

            _attackWindow.Cancel();
            CancelAttackLocal();
            // Vanilla runs HitEnemy exactly once on every peer per hit (the hitter from
            // HitEnemyOnLocalClient, everyone else from HitEnemyClientRpc), so the local trigger is
            // the whole replication.
            TriggerHitLocal();

            try
            {
                base.HitEnemy(force, playerWhoHit, playHitSFX, hitID);
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts.Cult] Cultist base HitEnemy skipped: {e.Message}");
            }

            enemyHP -= Mathf.Max(1, force);
            bool lethal = enemyHP <= 0;
            // #1702 S10b: only the server's copy of the hit alarms; a lethal hit only records the
            // hitter, and the death path (NotifyCultistKilled) raises the alarm once.
            if (IsServerAuthority())
            {
                _lastHitterServer = playerWhoHit;
                if (CongregantPerception.DamageRaisesAlarmImmediately(lethal))
                    CongregationEscalationState.NotifyCultistDamagedServer(this, playerWhoHit);
            }
            // The host owns every congregant (CES spawns it with Spawn() and never hands ownership
            // on), so this server copy records the hitter before KillEnemy runs. If ownership ever
            // moved, a client owner would kill first: the death alarm would then take the nearest
            // player instead of the hitter, still once.
            if (lethal && !isEnemyDead && (IsOwner || IsServerAuthority()))
                KillEnemyOnOwnerClient();
        }

        /// <summary>Server: the Seraphim's execution; the body leaves no loot.</summary>
        internal void KillBySeraphimServer()
        {
            _killedBySeraphim = true;
            KillEnemy(destroy: false);
        }

        public override void KillEnemy(bool destroy = false)
        {
            if (isEnemyDead && _deadHandled)
                return;

            _deadHandled = true;
            try
            {
                // Every peer runs KillEnemy (the owner directly, the rest from vanilla
                // KillEnemyClientRpc), so the state switch stays local instead of another RPC.
                SwitchToBehaviourStateOnLocalClient(4);
            }
            catch
            {
            }

            try
            {
                base.KillEnemy(destroy);
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts.Cult] Cultist base KillEnemy skipped: {e.Message}");
            }

            isEnemyDead = true;
            _seraphimExecutionLocked = false;
            ClearGlanceOnDeath();
            StopAgentMotion();
            HandleDeadState();
            CancelAttackLocal();
            ApplyDrumState();
            if (IsServerAuthority())
            {
                // Before NotifyCultistKilled, which may hand the drum on: the drop is what this
                // body held. The _deadHandled guard above makes it one drop per death. A Seraphim
                // kill leaves no loot (Lawson, #845, 2026-09-27).
                if (!_killedBySeraphim)
                    DropLootServer();
                CongregationEscalationState.NotifyCultistKilled(this);
            }
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Cultist {_index} killed role={_role}.");
        }

        internal void SetRitualPhaseServer(CultistRitualPhase phase)
        {
            if (isEnemyDead || _aggroed)
                return;

            _phase = phase;
            _targetPlayer = null;
            _targetClientId = 0UL;
            ApplyAgentPhaseSettings();
            StopAgentMotion();
            ApplyAnimationState(forceIdlePose: false);
            SendPhaseSync();
        }

        internal void BeginFleeServer(Vector3 fleeFromPoint, Vector3 preferredDirection)
        {
            if (isEnemyDead)
                return;

            _phase = CultistRitualPhase.Fleeing;
            _aggroed = false;
            _seraphimExecutionLocked = false;
            _targetPlayer = null;
            _targetClientId = 0UL;
            _fleeFromPoint = fleeFromPoint;
            preferredDirection.y = 0f;
            _hasForcedFleeDirection = preferredDirection.sqrMagnitude > 0.25f;
            _forcedFleeDirection = _hasForcedFleeDirection ? preferredDirection.normalized : Vector3.zero;
            ApplyAgentPhaseSettings();
            EnsureAgentReadyForFlee();

            ApplyAnimationState(forceIdlePose: false);
            ApplyLocomotionCycleOffset();
            _nextDestinationTime = 0f;
            PickFleeDestination(force: true);
            SendPhaseSync();
        }

        internal void BeginSeraphimExecutionServer()
        {
            if (isEnemyDead)
                return;

            _phase = CultistRitualPhase.Phase4Demon;
            _aggroed = false;
            _seraphimExecutionLocked = true;
            _targetPlayer = null;
            _targetClientId = 0UL;
            _hasForcedFleeDirection = false;
            _forcedFleeDirection = Vector3.zero;
            StopAgentMotion();
            if (_agent != null)
                _agent.enabled = false;
            ApplyAnimationState(forceIdlePose: true);
            SendPhaseSync();
        }

        internal void SetSeraphimExecutionPositionServer(Vector3 position)
        {
            if (isEnemyDead)
                return;

            if (_agent != null && _agent.enabled)
                _agent.enabled = false;
            transform.position = position;
            FacePosition(_ritualPoint, instant: false);
        }

        internal void BeginStareServer(PlayerControllerB target)
        {
            // The drummer keeps the beat through detection (#845 D).
            if (isEnemyDead || _isDrummer)
                return;

            _phase = CultistRitualPhase.Stare;
            _targetPlayer = target;
            _targetClientId = target != null ? target.actualClientId : 0UL;
            _hasForcedFleeDirection = false;
            ApplyAgentPhaseSettings();
            StopAgentMotion();
            FaceTargetInstant(target);
            ApplyAnimationState(forceIdlePose: true);
            SendPhaseSync();
        }

        internal void BeginAggroServer(PlayerControllerB target)
        {
            if (isEnemyDead || IsWhiteCultist || _isDrummer)
                return;

            _phase = CultistRitualPhase.Aggro;
            _aggroed = true;
            _targetPlayer = target;
            _targetClientId = target != null ? target.actualClientId : 0UL;
            _hasForcedFleeDirection = false;
            _aggroPathTarget = null;
            _nextAggroPathCheckTime = 0f;
            _aggroTargetLostSince = -1f;
            ApplyAgentPhaseSettings();
            ApplyAnimationState(forceIdlePose: false);
            ApplyLocomotionCycleOffset();
            SendPhaseSync();
        }

        internal void ResumeRitualAfterStareServer(CultistRitualPhase phase)
        {
            if (isEnemyDead)
                return;

            _aggroed = false;
            _phase = phase;
            _targetPlayer = null;
            _targetClientId = 0UL;
            _hasForcedFleeDirection = false;
            ApplyAgentPhaseSettings();
            StopAgentMotion();
            ApplyAnimationState(forceIdlePose: false);
            ApplyLocomotionCycleOffset();
            SendPhaseSync();
        }

        /// <summary>Server: back into the ceremony after a stare. At its spot the cultist takes
        /// <paramref name="phase"/> at once; anywhere else it walks back and takes the ceremony's
        /// current phase on arrival.</summary>
        internal void ResumeCeremonyServer(CultistRitualPhase phase)
        {
            if (isEnemyDead)
                return;
            if (IsNearRitualSpot && FacingSlot())
                ResumeRitualAfterStareServer(phase);
            else
                BeginWalkToRitualSpotServer();
        }

        /// <summary>Server: walks to the ritual spot in Traveling; UpdateTravel hands the cultist
        /// the ceremony's current phase (or the drum) when it arrives.</summary>
        private void BeginWalkToRitualSpotServer()
        {
            ResumeRitualAfterStareServer(CultistRitualPhase.Traveling);
            ResetStuckWatchdog();
            _hasTravelTarget = false;
            _settled = false;
            // StopAgentMotion cleared the path; the walk is issued here rather than on the next
            // UpdateTravel so the cultist does not stand for the resolve throttle first.
            if (TryResolveTravelTarget())
            {
                _nextDestinationTime = 0f;
                SetDestinationThrottled(_travelTarget, 0.4f);
            }
        }

        /// <summary>Server: marks the planned drummer, which walks to the drum spot (#845 D). It
        /// faces <paramref name="facePoint"/> (along drum-local -Z) and is never stared or
        /// aggroed.</summary>
        internal void MarkDrummerServer(Vector3 facePoint)
        {
            _isDrummer = true;
            _ritualFacePoint = facePoint;
            ApplyAgentPhaseSettings();
        }

        /// <summary>Server: hands the drum to this congregant after the previous drummer died. It
        /// drops whatever it was doing, walks to the drum spot and starts drumming on arrival.</summary>
        internal void AssignDrummerServer(Vector3 drumSpot, Vector3 facePoint)
        {
            if (isEnemyDead || _phase == CultistRitualPhase.Fleeing || _seraphimExecutionLocked)
                return;

            MarkDrummerServer(facePoint);
            _ritualSpot = drumSpot;
            BeginWalkToRitualSpotServer();
        }

        /// <summary>Every peer, no RPC: the ceremony's drum pitch scales the drummer's DrumSwing
        /// speed so the strike stays on the audible beat through the speed-up.</summary>
        internal void SetDrumTempo(float tempo)
        {
            tempo = Mathf.Max(0.1f, tempo);
            if (Mathf.Abs(_drumTempo - tempo) < 0.0005f)
                return;

            _drumTempo = tempo;
            ApplyDrumState();
        }

        /// <summary>Server: the ceremony's drummer hook. Sets the Drumming state on every peer through
        /// the full state sync (late joiners included) and runs DrumSwing at AttackSpeed 1, one beat
        /// every 2.000 s before the ceremony tempo multiplier. Safe to call at any time; aggro,
        /// fleeing, the execution lock and death suspend the drumming locally without clearing the flag.</summary>
        internal void SetDrummingServer(bool drumming)
        {
            if (!IsServerAuthority() || _drumming == drumming)
                return;

            _drumming = drumming;
            ApplyDrumState();
            if (drumming && NetworkObject != null && NetworkObject.IsSpawned)
                SendSyncState();
        }

        /// <summary>Every peer: phase-locks the Drumming state to the drum loop's clock (seconds from a
        /// strike, e.g. the drum AudioSource's timeSamples / frequency) without an RPC, so the clip's
        /// beat frame lands on every 2.000 s strike. A lock already within tolerance is left alone,
        /// and prayer, recoil or death are never cut into. True when the Drumming state is locked
        /// (already within tolerance or just re-seated).</summary>
        internal bool AlignDrumPhase(double audioTimeSeconds)
        {
            if (_animator == null || !_hasDrummingState || !IsDrumming
                || double.IsNaN(audioTimeSeconds) || double.IsInfinity(audioTimeSeconds))
                return false;

            double sinceBeat = audioTimeSeconds % DrumBeatSeconds;
            if (sinceBeat < 0d)
                sinceBeat += DrumBeatSeconds;
            float target = Mathf.Repeat((float)(sinceBeat / DrumBeatSeconds) + DrumBeatNormalizedTime, 1f);
            AnimatorStateInfo state = _animator.GetCurrentAnimatorStateInfo(0);
            if (state.shortNameHash == DrummingStateHash && !_animator.IsInTransition(0))
            {
                float error = Mathf.Repeat(state.normalizedTime - target + 0.5f, 1f) - 0.5f;
                if (Mathf.Abs(error) <= DrumPhaseTolerance)
                    return true;
            }
            else if (state.shortNameHash != IdleStateHash)
            {
                return false;
            }

            _animator.Play(DrummingStateHash, 0, target);
            return true;
        }

        private bool IsDrumming => _drumming && !isEnemyDead && !_seraphimExecutionLocked
            && _phase != CultistRitualPhase.Aggro && _phase != CultistRitualPhase.Fleeing;

        private void ApplyDrumState()
        {
            bool drumming = IsDrumming;
            bool entering = drumming && _hasDrumming && _hasDrummingState && _animator != null
                && _animator.isActiveAndEnabled && !_animator.GetBool(DrummingHash);
            SetBool(DrummingHash, _hasDrumming, drumming);
            // Ease down from standing before the first strike. Subsequent
            // refreshes and tempo changes must not restart this transition.
            if (entering && _animator.GetCurrentAnimatorStateInfo(0).shortNameHash == IdleStateHash)
                _animator.CrossFadeInFixedTime(DrummingStateHash, 0.65f, 0, 0f);
            // AttackSpeed also times the knife states; only the drummer follows the ceremony tempo.
            SetFloat(AttackSpeedHash, _hasAttackSpeed, drumming ? DrumAttackSpeed * _drumTempo : 1f);
            // Every drumming, role and death change reaches this method on every peer.
            RefreshHandProp();
        }

        /// <summary>What the right hand holds: nothing for white, the drumstick while the synced
        /// drumming flag is set, the knife otherwise. It is also what the body drops.</summary>
        private CongregationPropKind HeldPropKind => _role == CultistRole.White
            ? CongregationPropKind.None
            : _drumming ? CongregationPropKind.Drumstick : CongregationPropKind.Knife;

        /// <summary>Every peer: shows the held prop, hidden on death so the dropped loot does not
        /// duplicate it.</summary>
        private void RefreshHandProp()
        {
            if (_animator == null)
                return;
            if (_handProp == null)
                _handProp = new CongregantHandProp(_animator.transform, gameObject.layer);
            _handProp.Show(isEnemyDead ? CongregationPropKind.None : HeldPropKind);
        }

        /// <summary>Server: leaves the held prop as scrap and sends its rolled value to clients.</summary>
        private void DropLootServer()
        {
            CongregationPropKind kind = HeldPropKind;
            if (kind == CongregationPropKind.None)
                return;
            CongregationLoot.DropServer(kind, transform.position, transform.eulerAngles.y, isOutside);
        }

        private void UpdateTravel()
        {
            if (IsNearRitualSpot && _agent.isOnNavMesh)
            {
                StopAgentMotion();
                FacePosition(_ritualFacePoint, instant: false);
                if (!FacingSlot()) return;
                if (!_settled && NetworkObject != null && NetworkObject.IsSpawned)
                {
                    serverPosition = transform.position;
                    UpdateEnemyPositionRpc(serverPosition);
                }
                _settled = true;
                // The ceremony clock cues the drummer after the opening calls.
                // #845 D: a cultist that arrives after the ceremony started (a late walker, a
                // returned chaser, a new drummer) takes up the ceremony's current phase here.
                if (CongregationEscalationState.TryGetArrivalRitualPhase(out CultistRitualPhase phase))
                    SetRitualPhaseServer(phase);
                return;
            }

            _settled = false;
            if (_drumming) SetDrummingServer(false);
            if (!_hasTravelTarget)
            {
                if (Time.time < _nextTravelResolveTime)
                    return;
                _nextTravelResolveTime = Time.time + 1f;
                if (!TryResolveTravelTarget())
                    return;
                _nextDestinationTime = 0f;
            }

            _wantsMovement = true;
            SetDestinationThrottled(_travelTarget, 0.4f);
        }

        private bool TryResolveTravelTarget()
        {
            _hasTravelTarget = false;
            if (_agent == null || !_agent.enabled || !_agent.isOnNavMesh)
            {
                _travelBlockReason = "off the NavMesh";
                return false;
            }
            if (!IsPathComplete(_ritualSpot) && !TryAlternateSlot())
            {
                StopAgentMotion();
                _travelBlockReason = "no complete path to the ring";
                return false;
            }
            _travelTarget = _ritualSpot;
            _hasTravelTarget = true;
            _settled = false;
            _travelBlockReason = null;
            return true;
        }

        // Probe one neighbouring position per failed route or watchdog retry.
        // Keep the original radial spacing and never warp a visible actor.
        private bool TryAlternateSlot()
        {
            if (_isDrummer || _alternateAttempts >= 4) return false;
            int attempt = _alternateAttempts++;
            Vector3 radial = (_plannedSlot - _ritualPoint).WithCultY(0f).normalized;
            Vector3 step = attempt < 2 ? Vector3.Cross(Vector3.up, radial) : radial;
            Vector3 candidate = _plannedSlot + step * (attempt % 2 == 0 ? 0.55f : -0.55f);
            if (!TrySampleNavMesh(candidate, 0.25f, out Vector3 snapped)
                || CongregationPlacementRules.EvaluateSpot(_plannedSlot, snapped, _ritualPoint.y) != RitualSpotVerdict.Accepted
                || !CongregationEscalationState.CanUseAlternateSlot(this, snapped)
                || !IsPathComplete(snapped)) return false;
            _ritualSpot = snapped;
            return true;
        }

        private bool IsPathComplete(Vector3 goal)
        {
            _navPath.ClearCorners();
            return _agent.CalculatePath(goal, _navPath) && _navPath.status == NavMeshPathStatus.PathComplete;
        }

        /// <summary>Server: drops the chase and walks back to the ritual spot; on arrival
        /// UpdateTravel puts it into the ceremony's current phase, so it resumes its duties.</summary>
        private void ReturnToRitualServer(string reason)
        {
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Cultist {_index} dropped its aggro target ({reason}); returning to the ritual.");
            BeginWalkToRitualSpotServer();
        }

        /// <summary>Server: a cultist that should be moving (Traveling, Aggro, Fleeing) and covers
        /// less than <see cref="StuckMinTravelMeters"/> in <see cref="StuckWindowSeconds"/> repaths;
        /// a second still window re-resolves the travel target from the spot (a path that has opened
        /// or closed shows up there), drops the chase, or picks a new flee point.</summary>
        private void UpdateStuckWatchdog()
        {
            if (!_wantsMovement)
            {
                ResetStuckWatchdog();
                return;
            }

            float now = Time.time;
            if (now - _stuckWindowStart < StuckWindowSeconds)
                return;

            bool moved = HorizontalDistance(transform.position, _stuckAnchor) >= StuckMinTravelMeters;
            _stuckAnchor = transform.position;
            _stuckWindowStart = now;
            if (moved)
            {
                _stuckStrikes = 0;
                return;
            }

            if (++_stuckStrikes == 1)
            {
                RepathCurrentGoal();
                return;
            }

            _stuckStrikes = 0;
            switch (_phase)
            {
                case CultistRitualPhase.Traveling:
                    if (_agent.isOnNavMesh && IsPathComplete(_ritualSpot)) TryAlternateSlot();
                    if (TryResolveTravelTarget())
                    {
                        _nextDestinationTime = 0f;
                        SetDestinationThrottled(_travelTarget, 0.4f);
                    }
                    break;
                case CultistRitualPhase.Aggro:
                    ReturnToRitualServer("stuck while chasing");
                    break;
                case CultistRitualPhase.Fleeing:
                    RepathCurrentGoal();
                    break;
            }
        }

        private void ResetStuckWatchdog()
        {
            _stuckStrikes = 0;
            _stuckAnchor = transform.position;
            _stuckWindowStart = Time.time;
        }

        private void RepathCurrentGoal()
        {
            if (_agent == null || !_agent.enabled || !_agent.isOnNavMesh)
                return;

            _agent.ResetPath();
            _nextDestinationTime = 0f;
            switch (_phase)
            {
                case CultistRitualPhase.Traveling:
                    if (_hasTravelTarget)
                        SetDestinationThrottled(_travelTarget, 0.4f);
                    break;
                case CultistRitualPhase.Aggro:
                    if (_targetPlayer != null)
                        SetDestinationThrottled(_targetPlayer.transform.position, 0.16f);
                    break;
                case CultistRitualPhase.Fleeing:
                    PickFleeDestination(force: true);
                    break;
            }
        }

        private void UpdateRitualPose()
        {
            if (_phase != CultistRitualPhase.Phase4Demon && !_seraphimExecutionLocked
                && (!IsPresentAtRitual || (_isDrummer && !IsNearRitualSpot)))
            {
                if (_drumming) SetDrummingServer(false);
                BeginWalkToRitualSpotServer();
                return;
            }
            StopAgentMotion();
            FacePosition(_ritualFacePoint, instant: false);
        }

        private void UpdateStare()
        {
            StopAgentMotion();
            if (_targetPlayer == null || _targetPlayer.isPlayerDead)
                _targetPlayer = FindPlayerByClientId(_targetClientId);
            FaceTargetInstant(_targetPlayer);
        }

        private void UpdateAggro()
        {
            if (IsWhiteCultist)
            {
                ResumeRitualAfterStareServer(CultistRitualPhase.Phase3AllPray);
                return;
            }

            PlayerControllerB target = ResolveAggroTarget();
            if (target == null)
            {
                StopAgentMotion();
                // No targetable, reachable player (indoors, in the ship, ignored or cut off): after
                // a short grace the cultist walks back to the ritual instead of standing guard.
                if (_aggroTargetLostSince < 0f)
                    _aggroTargetLostSince = Time.time;
                else if (Time.time - _aggroTargetLostSince >= AggroTargetLostGraceSeconds)
                    ReturnToRitualServer("no reachable target");
                return;
            }

            _aggroTargetLostSince = -1f;
            if (Time.time < _hitRecoveryUntil || IsAuthoredPrayerPlaying())
            {
                StopAgentMotion();
                return;
            }

            _targetPlayer = target;
            _targetClientId = target.actualClientId;
            float distance = Vector3.Distance(transform.position, target.transform.position);
            // A slash plays on the upper-body layer only, so the chase keeps walking and facing
            // through it; UpdateRunIntent holds the pace at walking speed while it lasts.
            FacePosition(GetPlayerAimPoint(target), instant: false);
            SetDestinationThrottled(target.transform.position, 0.16f);

            float attackRange = AttackReach;
            _wantsMovement = distance > attackRange;
            if (distance > attackRange || Time.time < _nextAttackTime)
                return;

            int attackIndex = _nextAttackIndex;
            _nextAttackIndex = CongregantAttackWindow.NextAttackIndex(attackIndex);
            float duration = CongregantAttackWindow.DurationSeconds(attackIndex);
            _nextAttackTime = Time.time + Mathf.Max(duration, ContractsBootstrap.CultistAttackCooldownSeconds.Value);
            TriggerAttackNetworked(attackIndex, target.actualClientId);
            _attackWindow.Begin(target.actualClientId, Time.time, CongregantAttackWindow.ContactSeconds(attackIndex), duration);
        }

        private bool IsAuthoredPrayerPlaying()
        {
            if (_animator == null) return false;
            int state = _animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
            return state == PrayEnterStateHash || state == PrayLoopStateHash || state == PrayExitStateHash;
        }

        private void UpdatePendingAttack()
        {
            if (isEnemyDead || _phase != CultistRitualPhase.Aggro || IsWhiteCultist || _seraphimExecutionLocked)
            {
                _attackWindow.Cancel();
                return;
            }
            if (!_attackWindow.TryConsume(Time.time, out ulong clientId)) return;
            PlayerControllerB victim = FindPlayerByClientId(clientId);
            if (!IsVictimInReach(victim)) return;
            ApplyAuthoritativePlayerDamage(victim, Mathf.Max(1, ContractsBootstrap.CultistAttackDamage.Value), CauseOfDeath.Stabbing);
        }

        private static float AttackReach => Mathf.Max(0.5f, ContractsBootstrap.CultistAttackRange.Value);

        /// <summary>The server's damage test and every peer's impact-sound test: a live, controlled
        /// victim within attack range and in the cultist's front half.</summary>
        private bool IsVictimInReach(PlayerControllerB victim)
        {
            if (victim == null || victim.isPlayerDead || !victim.isPlayerControlled)
                return false;

            Vector3 offset = victim.transform.position - transform.position;
            Vector3 forward = transform.forward;
            return CongregantAttackWindow.IsInReach(offset.x, offset.y, offset.z, forward.x, forward.z, AttackReach);
        }

        private void UpdateFlee()
        {
            if (!EnsureAgentReadyForFlee())
                return;

            if (Time.time >= _nextFleeDestinationTime || ReachedDestination(1.4f))
                PickFleeDestination(force: false);
        }

        /// <summary>Seats the agent for a flee: enables it only on a sampled NavMesh point and
        /// otherwise leaves it for the next tick, so an off-mesh cultist never enables or warps into
        /// Unity's "not close enough to the NavMesh" warning. Returns true when the agent can path.</summary>
        private bool EnsureAgentReadyForFlee()
        {
            if (_agent == null)
                _agent = agent != null ? agent : GetComponent<NavMeshAgent>();
            if (_agent == null)
                return false;

            if (!_agent.enabled)
            {
                // Tight sample first so a seated cultist does not jump; the wider one keeps the
                // previous 14 m recovery reach for a body dropped off the mesh.
                if (!TrySampleNavMesh(transform.position, AgentEnableSampleRadius, out Vector3 seat)
                    && !TrySampleNavMesh(transform.position, AgentRecoverSampleRadius, out seat))
                    return false;

                transform.position = seat;
                _agent.enabled = true;
            }

            if (!_agent.isOnNavMesh)
                SnapToNavMesh(transform.position, AgentRecoverSampleRadius);
            if (!_agent.isOnNavMesh)
                return false;

            if (_agent.isStopped)
                _agent.isStopped = false;
            return true;
        }

        private void PickFleeDestination(bool force)
        {
            if (_agent == null || !_agent.enabled || !_agent.isOnNavMesh)
                return;

            Vector3 away = _hasForcedFleeDirection
                ? _forcedFleeDirection.WithCultY(0f)
                : (transform.position - _fleeFromPoint).WithCultY(0f);
            if (away.sqrMagnitude < 0.25f)
                away = UnityEngine.Random.insideUnitSphere.WithCultY(0f);
            if (away.sqrMagnitude < 0.25f)
                away = transform.forward.WithCultY(0f);
            away.Normalize();

            Vector3 best = Vector3.zero;
            bool found = false;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                float angle = _hasForcedFleeDirection
                    ? UnityEngine.Random.Range(-28f, 28f)
                    : UnityEngine.Random.Range(-58f, 58f);
                float distance = _hasForcedFleeDirection
                    ? UnityEngine.Random.Range(42f, 78f)
                    : UnityEngine.Random.Range(22f, 46f);
                Vector3 direction = Quaternion.Euler(0f, angle, 0f) * away;
                Vector3 candidate = transform.position + direction * distance;
                if (!NavMesh.SamplePosition(candidate, out NavMeshHit hit, 12f, NavMesh.AllAreas))
                    continue;

                _navPath.ClearCorners();
                if (!NavMesh.CalculatePath(transform.position, hit.position, NavMesh.AllAreas, _navPath) || _navPath.status == NavMeshPathStatus.PathInvalid)
                    continue;

                best = hit.position;
                found = true;
                break;
            }

            if (!found)
                best = ResolveNavMeshPosition(transform.position + away * (_hasForcedFleeDirection ? 58f : 28f), 22f);

            if (force)
                _nextDestinationTime = 0f;
            SetDestinationThrottled(best, 0.05f);
            _nextFleeDestinationTime = Time.time + UnityEngine.Random.Range(2.2f, 4.1f);
        }

        /// <summary>Resolved once per frame: UpdateRunIntent and UpdateAggro both ask in the same
        /// server tick.</summary>
        private PlayerControllerB ResolveAggroTarget()
        {
            int frame = Time.frameCount;
            if (_aggroTargetFrame == frame)
                return _aggroTargetThisFrame;

            _aggroTargetFrame = frame;
            _aggroTargetThisFrame = FindAggroTarget();
            return _aggroTargetThisFrame;
        }

        /// <summary>Server: the chase target, path-checked every <see cref="AggroPathCheckInterval"/>
        /// and re-checked for targetability every frame in between.</summary>
        private PlayerControllerB FindAggroTarget()
        {
            if (Time.time < _nextAggroPathCheckTime)
                return IsAggroTargetValid(_aggroPathTarget) ? _aggroPathTarget : null;

            _nextAggroPathCheckTime = Time.time + AggroPathCheckInterval;
            _aggroPathTarget = SelectReachableAggroTarget();
            return _aggroPathTarget;
        }

        /// <summary>Keeps the current target while it is targetable and reachable; otherwise the
        /// nearest player that is both takes over, or nobody.</summary>
        private PlayerControllerB SelectReachableAggroTarget()
        {
            PlayerControllerB current = IsAggroTargetValid(_targetPlayer) ? _targetPlayer : FindPlayerByClientId(_targetClientId);
            if (!IsAggroTargetValid(current))
                current = null;
            else if (CanPathToPlayer(current))
                return current;

            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return null;

            // Nearest first without sorting: each pass takes the next-nearest valid player, so a
            // cut-off nearest player hands over to the next one.
            float floor = -1f;
            for (int pass = 0; pass < players.Length; pass++)
            {
                PlayerControllerB nearest = null;
                float nearestDistance = float.MaxValue;
                foreach (PlayerControllerB player in players)
                {
                    if (player == current || !IsAggroTargetValid(player))
                        continue;
                    float distance = Vector3.Distance(transform.position, player.transform.position);
                    if (distance > floor && distance < nearestDistance)
                    {
                        nearest = player;
                        nearestDistance = distance;
                    }
                }

                if (nearest == null)
                    return null;
                if (CanPathToPlayer(nearest))
                    return nearest;
                floor = nearestDistance;
            }

            return null;
        }

        /// <summary>Vanilla targetability for an outdoor enemy plus the host's mob-ignore switch.
        /// PlayerIsTargetable(cannotBeInShip: true) logs "Targetable A" for every in-ship rejection,
        /// so the ship test runs first and the call passes false: the same test without a log line
        /// per scan.</summary>
        private bool IsAggroTargetValid(PlayerControllerB player)
        {
            return player != null
                && player.isPlayerControlled
                && !player.isPlayerDead
                && !player.isInHangarShipRoom
                && PlayerIsTargetable(player, cannotBeInShip: false, overrideInsideFactoryCheck: false)
                && !MobIgnoreBridge.IsIgnored(player);
        }

        /// <summary>A chase starts or continues only toward a player the agent can reach: a
        /// complete path, or a partial one ending within <see cref="AggroPathEndTolerance"/> of the
        /// player. An agent that cannot path right now is no verdict on the target.</summary>
        private bool CanPathToPlayer(PlayerControllerB player)
        {
            if (_agent == null || !_agent.enabled || !_agent.isOnNavMesh)
                return true;

            Vector3 goal = player.transform.position;
            if (!TrySampleNavMesh(goal, AggroPathEndTolerance, out Vector3 onMesh))
                return false;

            _navPath.ClearCorners();
            if (!_agent.CalculatePath(onMesh, _navPath))
                return false;
            if (_navPath.status == NavMeshPathStatus.PathComplete)
                return true;
            if (_navPath.status != NavMeshPathStatus.PathPartial)
                return false;

            int count = _navPath.GetCornersNonAlloc(PathCornerBuffer);
            if (count <= 0)
                return false;
            Vector3 end;
            if (count < PathCornerBuffer.Length)
            {
                end = PathCornerBuffer[count - 1];
            }
            else
            {
                Vector3[] corners = _navPath.corners;
                end = corners[corners.Length - 1];
            }
            return Vector3.Distance(end, goal) <= AggroPathEndTolerance;
        }

        private void EnsureRuntimeComponents()
        {
            if (_agent == null)
                _agent = agent != null ? agent : GetComponent<NavMeshAgent>();
            if (agent == null && _agent != null)
                agent = _agent;

            if (_animator == null)
                _animator = creatureAnimator != null ? creatureAnimator : GetComponentInChildren<Animator>(true);
            if (creatureAnimator == null && _animator != null)
                creatureAnimator = _animator;
            if (!_headBoneResolved && _animator != null)
            {
                _headBoneResolved = true;
                _headBone = FindDescendant(_animator.transform, HeadBoneName);
            }

            if (_audioSource == null)
            {
                _audioSource = creatureSFX != null ? creatureSFX : GetComponent<AudioSource>();
                if (_audioSource == null)
                    _audioSource = gameObject.AddComponent<AudioSource>();
                _audioSource.playOnAwake = false;
                _audioSource.spatialBlend = 1f;
                _audioSource.rolloffMode = AudioRolloffMode.Linear;
                _audioSource.minDistance = 3f;
                _audioSource.maxDistance = 35f;
                _audioSource.volume = 0f;
                _audioSource.mute = true;
                _audioSource.clip = null;
                _audioSource.Stop();
                _audioSource.priority = 78;
                if (creatureSFX == null)
                    creatureSFX = _audioSource;
            }

            if (_sfxAudioSource == null)
                _sfxAudioSource = EnsureLocalSfxSource();

            ApplyBodyCollisionState();
            EnsureScanNode();

            if (_agent != null && !_agentConfigured)
            {
                _agentConfigured = true;
                _agent.angularSpeed = 720f;
                _agent.acceleration = 12f;
                _agent.radius = 0.42f;
                _agent.height = 2.70f;
                _agent.baseOffset = 0f;
                _agent.updateRotation = true;
                _agent.obstacleAvoidanceType = ObstacleAvoidanceType.MedQualityObstacleAvoidance;
                // Unity's default, pinned: off-mesh links must not strand a cultist mid-route.
                _agent.autoTraverseOffMeshLink = true;
                ApplyAgentPhaseSettings();
            }

            if (_animator != null && !_animatorParametersResolved)
            {
                _animator.applyRootMotion = false;
                _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                ResolveAnimatorParameters();
            }

            _runtimeReady = _agent != null && _animator != null && _animatorParametersResolved;
        }

        /// <summary>Per-phase agent tuning, applied on each phase change rather than every
        /// runtime-component pass. These properties are plain agent settings, valid while the agent
        /// is disabled, so a flee order that lands before the agent is seated still keeps them.</summary>
        private void ApplyAgentPhaseSettings()
        {
            if (_agent == null)
                return;

            bool aggro = _phase == CultistRitualPhase.Aggro;
            bool fleeing = _phase == CultistRitualPhase.Fleeing;
            _agent.speed = aggro
                ? AnimationMatchedAggroMoveSpeed
                : fleeing
                    ? Mathf.Max(SeraphimFleeMoveSpeed, AnimationMatchedAggroMoveSpeed)
                    : TravelMoveSpeed;
            _agent.stoppingDistance = aggro
                ? Mathf.Max(0.35f, ContractsBootstrap.CultistAttackRange.Value * 0.75f)
                : fleeing
                    ? 0.55f
                    : _isDrummer ? DrummerSettleStoppingDistance : 0.16f;
            _agent.autoBraking = !aggro && !fleeing;
            _agent.avoidancePriority = Mathf.Clamp(45 + _index, 0, 99);
        }

        /// <summary>One pass over the controller's parameters once the animator is initialized:
        /// records which contract parameters exist (so the per-frame sets never name a missing one)
        /// and logs the sidecar's VisualRevision once per session so a wrong sidecar is visible.</summary>
        private void ResolveAnimatorParameters()
        {
            if (!_animator.isInitialized)
                return;

            _animatorParametersResolved = true;

            int revision = 0;
            foreach (AnimatorControllerParameter parameter in _animator.parameters)
            {
                int hash = parameter.nameHash;
                AnimatorControllerParameterType type = parameter.type;
                if (hash == MoveSpeedHash) _hasMoveSpeed = type == AnimatorControllerParameterType.Float;
                else if (hash == GaitRateHash) _hasGaitRate = type == AnimatorControllerParameterType.Float;
                else if (hash == RunBlendHash) _hasRunBlend = type == AnimatorControllerParameterType.Float;
                else if (hash == PrayingHash) _hasPraying = type == AnimatorControllerParameterType.Bool;
                else if (hash == DeadHash) _hasDead = type == AnimatorControllerParameterType.Bool;
                else if (hash == FleeingHash) _hasFleeing = type == AnimatorControllerParameterType.Bool;
                else if (hash == AttackHash) _hasAttack = type == AnimatorControllerParameterType.Trigger;
                else if (hash == AttackIndexHash) _hasAttackIndex = type == AnimatorControllerParameterType.Int;
                else if (hash == AttackSpeedHash) _hasAttackSpeed = type == AnimatorControllerParameterType.Float;
                else if (hash == DrummingHash) _hasDrumming = type == AnimatorControllerParameterType.Bool;
                else if (hash == HitHash) _hasHit = type == AnimatorControllerParameterType.Trigger;
                else if (hash == GlanceYawHash) _hasGlanceYaw = type == AnimatorControllerParameterType.Float;
                else if (hash == VisualRevisionHash && type == AnimatorControllerParameterType.Int) revision = parameter.defaultInt;
            }

            _hasDrummingState = _animator.HasState(0, DrummingStateHash);
            _attackLayer = _animator.GetLayerIndex(AttackLayerName);
            _hasAttackNoneState = _attackLayer >= 0 && _animator.HasState(_attackLayer, AttackNoneStateHash);
            ApplyDrumState();

            if (_visualRevisionLogged)
                return;
            _visualRevisionLogged = true;
            string message = $"[MoonContracts.Cult] Congregant animator VisualRevision={revision} (expected {ExpectedVisualRevision}).";
            if (revision < ExpectedVisualRevision)
                ContractsBootstrap.Log?.LogWarning(message);
            else
                ContractsBootstrap.Log?.LogInfo(message);
        }

        private void EnsureScanNode()
        {
            if (_scanNode != null)
            {
                ConfigureScanNode(_scanNode);
                return;
            }

            Transform existing = transform.Find("ScanNode") ?? transform.Find("CultistScanNode");
            GameObject scanObject = existing != null
                ? existing.gameObject
                : new GameObject("ScanNode");
            scanObject.name = "ScanNode";
            scanObject.transform.SetParent(transform, false);
            scanObject.transform.localPosition = new Vector3(0f, 1.38f, 0f);
            scanObject.transform.localRotation = Quaternion.identity;
            scanObject.transform.localScale = Vector3.one;
            try
            {
                scanObject.tag = "DoNotSet";
            }
            catch
            {
            }

            BoxCollider box = scanObject.GetComponent<BoxCollider>();
            if (box == null)
                box = scanObject.AddComponent<BoxCollider>();
            box.enabled = true;
            box.isTrigger = true;
            box.center = Vector3.zero;
            box.size = new Vector3(1.32f, 2.47f, 1.32f);

            _scanNode = scanObject.GetComponent<ScanNodeProperties>();
            if (_scanNode == null)
                _scanNode = scanObject.AddComponent<ScanNodeProperties>();

            ConfigureScanNode(_scanNode);
        }

        private void ConfigureScanNode(ScanNodeProperties scanNode)
        {
            if (scanNode == null)
                return;

            scanNode.gameObject.name = "ScanNode";
            ScanNodePolicy.Apply(scanNode, ScanNodeRole.Enemy, ScanNodePolicy.Danger, _role == CultistRole.White ? "Cult Leader" : "Cultist", "The Congregation");
            scanNode.scrapValue = 0;
        }

        private AudioSource EnsureLocalSfxSource()
        {
            Transform child = transform.Find("CultistRuntimeSFX");
            GameObject audioObject;
            if (child == null)
            {
                audioObject = new GameObject("CultistRuntimeSFX");
                audioObject.transform.SetParent(transform, false);
            }
            else
            {
                audioObject = child.gameObject;
            }
            audioObject.transform.localPosition = new Vector3(0f, LocalAudioSourceHeight, 0f);

            var source = audioObject.GetComponent<AudioSource>();
            if (source == null)
                source = audioObject.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.spatialBlend = 1f;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = 2.25f;
            source.maxDistance = 42f;
            source.priority = 72;
            source.volume = 1f;
            source.mute = false;
            return source;
        }

        private void ConfigureAnimationPhaseOffset()
        {
            _walkCycleOffset = Mathf.Repeat((_index * 0.173f) + ((int)_role * 0.131f), 1f);
            _locomotionOffsetApplied = false;
            _footfallPhase = _walkCycleOffset;
        }

        /// <summary>Seeds the locomotion cycle once, at the first Traveling state, so the group does
        /// not walk in lockstep. Phase/network updates never restart an authored prayer, recoil or
        /// attack, so it is a no-op once applied or outside Traveling.</summary>
        private void ApplyLocomotionCycleOffset()
        {
            // A late joiner's resend can land on a body killed while Traveling; never replay Idle over Dead.
            if (_animator == null || _locomotionOffsetApplied || _phase != CultistRitualPhase.Traveling || isEnemyDead)
                return;

            _animator.Play(IdleStateHash, 0, _walkCycleOffset);
            _animator.Update(0f);
            _locomotionOffsetApplied = true;
        }

        private void EnsureBehaviourStates()
        {
            if (enemyBehaviourStates != null && enemyBehaviourStates.Length > 0)
                return;

            enemyBehaviourStates = new[]
            {
                new EnemyBehaviourState { name = "Traveling", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Ritual", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Stare", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Aggro", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Dead", IsAnimTrigger = false, parameterString = "Dead", boolValue = true },
            };
        }

        private void ApplyAnimationState(bool forceIdlePose)
        {
            StopChantIfIneligible();
            if (_animator == null)
                return;

            bool praying = ShouldPrayInCurrentPhase() && !_aggroed && !isEnemyDead && !forceIdlePose;
            if (_phase != CultistRitualPhase.Aggro || isEnemyDead)
            {
                _attackWindow.Cancel();
                CancelAttackLocal();
            }
            ApplyDrumState();
            SetBool(FleeingHash, _hasFleeing, _phase == CultistRitualPhase.Fleeing && !isEnemyDead);
            SetBool(PrayingHash, _hasPraying, praying);
            SetBool(DeadHash, _hasDead, isEnemyDead);
            // #1702 S10b: the eased glance; a dead body's is 0.
            if (isEnemyDead) _glanceYaw = 0f;
            SetFloat(GlanceYawHash, _hasGlanceYaw, _glanceYaw);
            if (forceIdlePose) SetFloat(MoveSpeedHash, _hasMoveSpeed, 0f);
            // The controller owns PrayExit and the continuous flee state.
        }

        private bool ShouldPrayInCurrentPhase()
        {
            // The drummer drums through every phase (#845 D); _drumming reaches clients in the sync.
            if (_drumming)
                return false;
            if (_phase == CultistRitualPhase.Phase3AllPray)
                return true;
            return _phase == CultistRitualPhase.Phase2RedPray && _role == CultistRole.Red;
        }

        private void UpdateRunIntent()
        {
            // A slash no longer plants the cultist: it eases back to a walk and keeps chasing.
            bool swinging = _attackWindow.IsSwinging(Time.time);
            bool allowed = !isEnemyDead && !_seraphimExecutionLocked && !IsStunned
                && Time.time >= _hitRecoveryUntil && !swinging && !IsAuthoredPrayerPlaying();
            bool destination = false;
            float distance = 0;
            if (allowed && _phase == CultistRitualPhase.Aggro && !IsWhiteCultist)
            {
                var target = ResolveAggroTarget();
                destination = target != null;
                if (destination) distance = HorizontalDistance(transform.position, target.transform.position);
            }
            else if (allowed && _phase == CultistRitualPhase.Traveling)
            {
                destination = !HasReachedRitualSpot;
                distance = HorizontalDistance(transform.position, _ritualSpot);
            }

            // Fleeing keeps its own stumble-run clip (the Flee tree at RunBlend 0); the run is for
            // travelling to the ritual and chasing players.
            _serverRunRequested = allowed && CongregantLocomotion.WantsRun(destination, distance, _serverRunRequested,
                _phase == CultistRitualPhase.Aggro ? ContractsBootstrap.CultistAttackRange.Value : 0);
            // A server-owned variable also gives late joiners the current gait without guessing target state.
            if (NetworkObject != null && NetworkObject.IsSpawned && _runRequested.Value != _serverRunRequested)
                _runRequested.Value = _serverRunRequested;

            if (_agent != null && _agent.enabled && (_phase == CultistRitualPhase.Traveling || _phase == CultistRitualPhase.Aggro))
            {
                float walkSpeed = _phase == CultistRitualPhase.Aggro ? AnimationMatchedAggroMoveSpeed : TravelMoveSpeed;
                float speed = Mathf.Lerp(walkSpeed, Mathf.Max(walkSpeed, CongregantLocomotion.RunSpeed), _runBlend);
                _agent.speed = swinging ? Mathf.Min(speed, TravelMoveSpeed) : speed;
            }
        }

        private void UpdateAnimationMoveSpeed()
        {
            if (_animator == null)
                return;

            float speed = 0f;
            bool movingPhase = _phase == CultistRitualPhase.Traveling || _phase == CultistRitualPhase.Aggro || _phase == CultistRitualPhase.Fleeing;
            if (_agent != null && _agent.enabled && _agent.isOnNavMesh && !_agent.isStopped)
                speed = _agent.velocity.WithCultY(0f).magnitude;
            // Clients never run the agent (vanilla SetClientCalculatingAI disables it), so their gait
            // reads the replicated body, sampled every tick so the window is fresh on a phase change.
            float replicatedSpeed = IsServerAuthority() ? 0f : SampleReplicatedMoveSpeed();
            if (movingPhase)
                speed = Mathf.Max(speed, replicatedSpeed);

            float delta = Mathf.Clamp(Time.time - _lastVisualUpdateTime, .001f, .2f);
            _lastVisualUpdateTime = Time.time;
            bool run = movingPhase && !isEnemyDead && !_seraphimExecutionLocked
                && (IsServerAuthority() ? _serverRunRequested : _runRequested.Value);
            _runProgress = CongregantLocomotion.Advance(_runProgress, run, delta);
            _runBlend = CongregantLocomotion.Blend(_runProgress);
            SetFloat(RunBlendHash, _hasRunBlend, _runBlend);
            _glanceYaw = CongregantPerception.StepGlanceYaw(_glanceYaw, isEnemyDead ? 0 : _glanceStep, delta);
            SetFloat(GlanceYawHash, _hasGlanceYaw, _glanceYaw);
            if (!movingPhase || isEnemyDead) speed = 0f;
            _smoothedMoveSpeed = Mathf.Lerp(_smoothedMoveSpeed, speed, 1f - Mathf.Exp(-delta / .12f));
            speed = _smoothedMoveSpeed;

            float normalizedMoveSpeed = 0f;
            if (speed > 0.05f)
            {
                normalizedMoveSpeed = Mathf.Clamp01(speed / VisualWalkFullBlendSpeed);
                if (speed > 0.25f)
                    normalizedMoveSpeed = Mathf.Max(normalizedMoveSpeed, 0.78f);
            }

            SetFloat(MoveSpeedHash, _hasMoveSpeed, normalizedMoveSpeed);
            SetBool(DeadHash, _hasDead, isEnemyDead);
            float gait = UpdateAnimatorPlaybackSpeed(speed, normalizedMoveSpeed);
            UpdateFootstepAudio(normalizedMoveSpeed, delta, gait);
        }

        /// <summary>Client gait speed: horizontal travel of the replicated body over the last
        /// <see cref="ReplicatedMoveSampleCount"/> visual ticks. Vanilla replication moves it in
        /// 0.35 m serverPosition steps smoothed over 0.13 s, so a one-tick delta alternates between
        /// a burst and a stop; the window reads a walk as a walk.</summary>
        private float SampleReplicatedMoveSpeed()
        {
            Vector3 currentPosition = transform.position;
            float now = Time.time;
            float speed = 0f;
            if (_replicatedMoveSampleCount > 0)
            {
                int oldest = _replicatedMoveSampleCount < ReplicatedMoveSampleCount ? 0 : _replicatedMoveSampleHead;
                float elapsed = now - _replicatedMoveSampleTimes[oldest];
                if (elapsed > 0.001f)
                    speed = HorizontalDistance(currentPosition, _replicatedMoveSamplePositions[oldest]) / elapsed;
            }

            _replicatedMoveSamplePositions[_replicatedMoveSampleHead] = currentPosition;
            _replicatedMoveSampleTimes[_replicatedMoveSampleHead] = now;
            _replicatedMoveSampleHead = (_replicatedMoveSampleHead + 1) % ReplicatedMoveSampleCount;
            if (_replicatedMoveSampleCount < ReplicatedMoveSampleCount)
                _replicatedMoveSampleCount++;

            float maxSampleSpeed = _phase == CultistRitualPhase.Fleeing
                ? SeraphimFleeMoveSpeed + 1.25f
                : CongregantLocomotion.RunSpeed + 1f;
            return Mathf.Clamp(speed, 0f, maxSampleSpeed);
        }

        private float UpdateAnimatorPlaybackSpeed(float worldSpeed, float normalizedMoveSpeed)
        {
            if (_animator == null)
                return 1f;

            // Measured at the 2.62 m runtime height; black's longer legs travel farther.
            float reference = _role == CultistRole.Black
                ? CongregantLocomotion.BlackWalkStrideSpeed : CongregantLocomotion.WalkStrideSpeed;
            bool fleeing = _phase == CultistRitualPhase.Fleeing;
            if (fleeing) reference *= 1.667f;
            float runReference = _role == CultistRole.Black
                ? CongregantLocomotion.BlackRunStrideSpeed
                : _role == CultistRole.White ? CongregantLocomotion.WhiteRunStrideSpeed : CongregantLocomotion.RedRunStrideSpeed;
            float walkSeconds = fleeing ? CongregantLocomotion.FleeClipSeconds : CongregantLocomotion.WalkClipSeconds;
            reference = CongregantLocomotion.GaitReferenceSpeed(reference, walkSeconds, runReference, _runBlend);
            float gait = normalizedMoveSpeed <= .01f || isEnemyDead ? 1f : Mathf.Clamp(worldSpeed / reference, .65f, 3f);
            SetFloat(GaitRateHash, _hasGaitRate, gait);
            return gait;
        }

        /// <summary>Own footfall clock: two steps per clip cycle at the clip's own speed, advanced
        /// by the visual tick. A gated-off tick pauses the clock instead of resetting it, so a
        /// one-tick dip can never double a step.</summary>
        private void UpdateFootstepAudio(float normalizedMoveSpeed, float delta, float gait)
        {
            if (_animator == null || _sfxAudioSource == null || isEnemyDead
                || normalizedMoveSpeed < FootstepMoveThreshold
                || (_phase != CultistRitualPhase.Traveling && _phase != CultistRitualPhase.Aggro && _phase != CultistRitualPhase.Fleeing))
            {
                _footstepEmitting = false;
                return;
            }

            AnimatorStateInfo state = _animator.GetCurrentAnimatorStateInfo(0);
            if (state.shortNameHash != IdleStateHash && state.shortNameHash != FleeStateHash)
            {
                _footstepEmitting = false;
                return;
            }

            _footstepEmitting = true;
            float walkSeconds = _phase == CultistRitualPhase.Fleeing
                ? CongregantLocomotion.FleeClipSeconds
                : CongregantLocomotion.WalkClipSeconds;
            float cycle = CongregantLocomotion.CycleSeconds(walkSeconds, _runBlend);
            if (CongregantLocomotion.AdvanceFootfall(ref _footfallPhase, delta, cycle, gait))
                PlayFootstepLocal();
        }

        /// <summary>One footfall, local on every peer off its own footfall clock (no RPC), in
        /// WhistleblowerEnemyAI's order: the audible noise once, then vanilla's surface step, then
        /// the bundled foley only when the surface has no playable clip.</summary>
        private void PlayFootstepLocal()
        {
            bool running = (_phase == CultistRitualPhase.Fleeing ? 1f : _runBlend) >= RunFootstepBlendThreshold;
            EmitFootstepNoise(running);
            if (!IsAudibleFootstepEmitter())
                return;
            if (TryPlaySurfaceFootstep(running))
                return;

            AudioClip[] clips = ContractAssetLoader.CultistFootstepClips;
            if (clips == null || clips.Length == 0 || _sfxAudioSource == null)
                return;

            int index = NextFootstepClipIndex(clips.Length);
            AudioClip clip = index >= 0 && index < clips.Length ? clips[index] : null;
            if (clip == null)
                return;

            float volume = running ? RunFootstepVolume : WalkFootstepVolume;
            _sfxAudioSource.pitch = UnityEngine.Random.Range(0.93f, 1.07f);
            _sfxAudioSource.PlayOneShot(clip, volume);
            WalkieTalkie.TransmitOneShotAudio(_sfxAudioSource, clip, volume);
            _sfxAudioSource.pitch = 1f;
        }

        /// <summary>Whether this actor is among the <see cref="MaxAudibleFootstepEmitters"/> stepping
        /// congregants nearest the local listener (ties: lower instance id). A whole congregation
        /// stepping at once (6 travelling and 5 fleeing together in the 2026-10-04 run) exceeds
        /// vanilla's four players and reads as clutter; the rest still emit noise.</summary>
        private bool IsAudibleFootstepEmitter()
        {
            StartOfRound round = StartOfRound.Instance;
            AudioListener listener = round != null ? round.audioListener : null;
            if (listener == null)
                return true;

            Vector3 listenerPosition = listener.transform.position;
            float ownDistance = (transform.position - listenerPosition).sqrMagnitude;
            int ownId = GetInstanceID();
            int closer = 0;
            for (CongregantAI actor = LocalChantActors; actor != null; actor = actor.NextLocalChantActor)
            {
                if (actor == this || !actor._footstepEmitting)
                    continue;

                float distance = (actor.transform.position - listenerPosition).sqrMagnitude;
                if (distance < ownDistance || (distance == ownDistance && actor.GetInstanceID() < ownId))
                {
                    closer++;
                    if (closer >= MaxAudibleFootstepEmitters)
                        return false;
                }
            }

            return true;
        }

        /// <summary>Vanilla footstep noise propagation (PlayFootstepServer/PlayFootstepLocal), the
        /// dial other enemies read; issued on every peer like WhistleblowerEnemyAI.EmitFootstepNoise.</summary>
        private void EmitFootstepNoise(bool running)
        {
            RoundManager round = RoundManager.Instance;
            if (round == null)
                return;

            bool insideClosedShip = isInsidePlayerShip
                && StartOfRound.Instance != null
                && StartOfRound.Instance.hangarDoorsClosed;
            round.PlayAudibleNoise(
                transform.position,
                running ? RunFootstepNoiseRange : WalkFootstepNoiseRange,
                running ? RunFootstepNoiseLoudness : WalkFootstepNoiseLoudness,
                0,
                insideClosedShip,
                FootstepNoiseId);
        }

        /// <summary>Surface pick copied from WhistleblowerEnemyAI.TryPlayVanillaFootstep (vanilla
        /// MaskedPlayerEnemy.GetMaterialStandingOn): raycast down, tag-match the collider against
        /// StartOfRound.footstepSurfaces, keep the last surface on a miss.</summary>
        private bool TryPlaySurfaceFootstep(bool running)
        {
            StartOfRound round = StartOfRound.Instance;
            FootstepSurface[] surfaces = round != null ? round.footstepSurfaces : null;
            if (surfaces == null || surfaces.Length == 0 || _sfxAudioSource == null)
                return false;

            if (Physics.Raycast(transform.position + Vector3.up, Vector3.down, out RaycastHit hit, 6f, round.walkableSurfacesMask, QueryTriggerInteraction.Ignore))
            {
                for (int i = 0; i < surfaces.Length; i++)
                {
                    if (hit.collider.CompareTag(surfaces[i].surfaceTag))
                    {
                        _footstepSurfaceIndex = i;
                        break;
                    }
                }
            }

            AudioClip[] clips = surfaces[Mathf.Clamp(_footstepSurfaceIndex, 0, surfaces.Length - 1)].clips;
            if (clips == null || clips.Length == 0)
                return false;

            int clipIndex = UnityEngine.Random.Range(0, clips.Length);
            if (clipIndex == _lastSurfaceFootstepClip && clips.Length > 1)
                clipIndex = (clipIndex + 1) % clips.Length;
            AudioClip clip = null;
            for (int attempt = 0; attempt < clips.Length && clip == null; attempt++)
            {
                int candidate = (clipIndex + attempt) % clips.Length;
                if (clips[candidate] != null)
                {
                    clip = clips[candidate];
                    clipIndex = candidate;
                }
            }
            if (clip == null)
                return false;
            _lastSurfaceFootstepClip = clipIndex;

            // PlayerControllerB's own step loudness: binary 0.6 walking, 0.9 sprinting.
            float volume = running ? RunFootstepVolume : WalkFootstepVolume;
            _sfxAudioSource.pitch = UnityEngine.Random.Range(0.93f, 1.07f);
            _sfxAudioSource.PlayOneShot(clip, volume);
            WalkieTalkie.TransmitOneShotAudio(_sfxAudioSource, clip, volume);
            _sfxAudioSource.pitch = 1f;
            return true;
        }

        private int NextFootstepClipIndex(int clipCount)
        {
            if (clipCount <= 0)
                return -1;

            if (_footstepBag == null || _footstepBag.Length != clipCount || _footstepBagCursor >= _footstepBag.Length)
                RefillFootstepBag(clipCount);

            int index = _footstepBag[Mathf.Clamp(_footstepBagCursor, 0, _footstepBag.Length - 1)];
            _footstepBagCursor++;
            _lastFootstepClipIndex = index;
            return index;
        }

        private void RefillFootstepBag(int clipCount)
        {
            _footstepBag = new int[clipCount];
            for (int i = 0; i < clipCount; i++)
                _footstepBag[i] = i;

            for (int i = 0; i < clipCount; i++)
            {
                int swap = UnityEngine.Random.Range(i, clipCount);
                int value = _footstepBag[i];
                _footstepBag[i] = _footstepBag[swap];
                _footstepBag[swap] = value;
            }

            if (clipCount > 1 && _footstepBag[0] == _lastFootstepClipIndex)
            {
                int value = _footstepBag[0];
                _footstepBag[0] = _footstepBag[1];
                _footstepBag[1] = value;
            }

            _footstepBagCursor = 0;
        }

        private void TriggerAttackNetworked(int attackIndex, ulong targetClientId)
        {
            TriggerAttackLocal(attackIndex, targetClientId);
            if (NetworkObject != null && NetworkObject.IsSpawned && IsServerAuthority())
                TriggerAttackClientRpc(attackIndex, targetClientId);
        }

        /// <summary>Every peer: starts the upper-body slash and arms its impact sound.</summary>
        private void TriggerAttackLocal(int attackIndex, ulong targetClientId)
        {
            if (_animator == null || IsStunned)
                return;

            // AttackIndex first: the Attack layer's AnyState transitions read both on the same update.
            SetInteger(AttackIndexHash, _hasAttackIndex, attackIndex);
            SetTrigger(AttackHash, _hasAttack);
            _pendingImpactIndex = attackIndex;
            _pendingImpactTarget = targetClientId;
            _pendingImpactArmed = false;
            // Clip duration plus slack for the entry transition; a swing never seen expires here.
            _pendingImpactUntil = Time.time + CongregantAttackWindow.DurationSeconds(attackIndex) + 0.5f;
        }

        /// <summary>Every peer: drops a pending impact and an unconsumed Attack trigger, and fades
        /// the Attack layer out of a slash the controller would otherwise finish.</summary>
        private void CancelAttackLocal()
        {
            _pendingImpactIndex = -1;
            if (_animator == null || !_hasAttack)
                return;

            _animator.ResetTrigger(AttackHash);
            if (!_hasAttackNoneState)
                return;
            int state = _animator.GetCurrentAnimatorStateInfo(_attackLayer).shortNameHash;
            if (state == KnifeInwardStateHash || state == KnifeOutwardStateHash)
                _animator.CrossFadeInFixedTime(AttackNoneStateHash, AttackCancelFadeSeconds, _attackLayer);
        }

        /// <summary>Every peer, no RPC: plays the impact the frame this peer's Attack layer crosses the
        /// swing's contact time (normalized, as the footsteps cross their phases), gated by the
        /// server's reach test so a miss stays silent.</summary>
        private void UpdateAttackImpactAudio()
        {
            if (_pendingImpactIndex < 0)
                return;
            if (_animator == null || _attackLayer < 0 || isEnemyDead || Time.time > _pendingImpactUntil)
            {
                _pendingImpactIndex = -1;
                return;
            }

            int stateHash = _pendingImpactIndex == CongregantAttackWindow.KnifeOutwardIndex ? KnifeOutwardStateHash : KnifeInwardStateHash;
            AnimatorStateInfo state = _animator.GetCurrentAnimatorStateInfo(_attackLayer);
            if (state.shortNameHash != stateHash && _animator.IsInTransition(_attackLayer))
                state = _animator.GetNextAnimatorStateInfo(_attackLayer);
            if (state.shortNameHash != stateHash)
                return;

            // Armed once the swing is seen before contact, so a stale state never fires on sight.
            if (state.normalizedTime < CongregantAttackWindow.ContactNormalizedTime(_pendingImpactIndex))
            {
                _pendingImpactArmed = true;
                return;
            }

            bool land = _pendingImpactArmed && !IsStunned && _phase == CultistRitualPhase.Aggro
                && IsVictimInReach(FindPlayerByClientId(_pendingImpactTarget));
            _pendingImpactIndex = -1;
            if (land)
                PlayAttackImpactLocal();
        }

        /// <summary>The single lookup for the slash impact sound: one of the ceremony sidecar's
        /// three body hits per play, never the same twice running (#845 D).</summary>
        private static AudioClip AttackImpactClip => CongregationPropsAssets.RandomHit();

        private void PlayAttackImpactLocal()
        {
            if (_sfxAudioSource == null)
                _sfxAudioSource = EnsureLocalSfxSource();

            AudioClip clip = AttackImpactClip;
            if (clip == null || _sfxAudioSource == null)
                return;

            _sfxAudioSource.pitch = UnityEngine.Random.Range(0.97f, 1.04f);
            _sfxAudioSource.PlayOneShot(clip, AttackImpactVolume);
            _sfxAudioSource.pitch = 1f;
        }

        private void TriggerHitLocal()
        {
            if (_animator == null || IsStunned)
                return;
            // Full-body recoil starts from standing; don't snap a kneeling/fleeing body into it.
            if (ShouldPrayInCurrentPhase() || IsAuthoredPrayerPlaying() || _phase == CultistRitualPhase.Fleeing) return;
            _hitRecoveryUntil = Mathf.Max(_hitRecoveryUntil, Time.time + .8f); // Recoil plus its exit blend stays planted.
            SetTrigger(HitHash, _hasHit);
        }

        private void HandleDeadState()
        {
            ApplyBodyCollisionState();
            StopChantIfIneligible();
            _attackWindow.Cancel();
            StopAgentMotion();
            SetBool(DeadHash, _hasDead, true);
        }

        /// <summary>Every peer, on death (#1702 S10b): the glance ends at once, animator included.
        /// Every peer runs the death (KillEnemy, or ApplyReplicatedDeath for a late joiner), so no
        /// RPC carries the clear and the server records it as sent.</summary>
        private void ClearGlanceOnDeath()
        {
            _glanceStep = 0;
            _sentGlanceStep = 0;
            _glancePlayer = null;
            _glanceYaw = 0f;
            SetFloat(GlanceYawHash, _hasGlanceYaw, 0f);
        }

        /// <summary>Client: a late joiner never saw KillEnemyClientRpc, so the full-state resend
        /// carries the death. The local half of vanilla KillEnemy (scan node collider and agent off,
        /// Dead behaviour state) without its RPCs; Update then holds the pose.</summary>
        private void ApplyReplicatedDeath()
        {
            isEnemyDead = true;
            _deadHandled = true;
            _seraphimExecutionLocked = false;
            ClearGlanceOnDeath();
            SwitchToBehaviourStateOnLocalClient(4);
            if (_scanNode != null)
            {
                Collider scanCollider = _scanNode.GetComponent<Collider>();
                if (scanCollider != null)
                    scanCollider.enabled = false;
            }
            if (_agent != null)
                _agent.enabled = false;
            HandleDeadState();
            RefreshHandProp();
        }

        private void SetDestinationThrottled(Vector3 destination, float interval)
        {
            if (_agent == null || !_agent.enabled || !_agent.isOnNavMesh || Time.time < _nextDestinationTime)
                return;

            _nextDestinationTime = Time.time + Mathf.Max(0.02f, interval);
            _agent.isStopped = false;
            _agent.SetDestination(_phase == CultistRitualPhase.Traveling ? destination : ResolveNavMeshPosition(destination, 8f));
        }

        private bool ReachedDestination(float distance)
        {
            if (_agent == null || !_agent.enabled || !_agent.isOnNavMesh)
                return false;
            if (_agent.pathPending)
                return false;
            return _agent.remainingDistance <= distance;
        }

        private void StopAgentMotion()
        {
            if (_agent == null || !_agent.enabled || !_agent.isOnNavMesh)
                return;

            _agent.isStopped = true;
            // ResetPath on an idle agent is not free, and the ritual pose calls this every frame.
            if (_agent.hasPath || _agent.pathPending)
                _agent.ResetPath();
        }

        private void EnsureOnNavMesh()
        {
            if (_agent == null || !_agent.enabled || _agent.isOnNavMesh)
                return;
            SnapToNavMesh(transform.position, 8f);
        }

        /// <summary>Warps only onto a sampled NavMesh point; an unresolved origin is left for the
        /// next tick instead of warping off-mesh, which is what logged "Failed to create agent
        /// because it is not close enough to the NavMesh" every frame after the flee release.</summary>
        private void SnapToNavMesh(Vector3 origin, float maxDistance)
        {
            if (_agent == null || !_agent.enabled)
                return;

            if (TrySampleNavMesh(origin, maxDistance, out Vector3 target))
                _agent.Warp(target);
        }

        private static bool TrySampleNavMesh(Vector3 origin, float maxDistance, out Vector3 position)
        {
            if (NavMesh.SamplePosition(origin, out NavMeshHit hit, maxDistance, NavMesh.AllAreas))
            {
                position = hit.position;
                return true;
            }

            position = origin;
            return false;
        }

        private static Vector3 ResolveNavMeshPosition(Vector3 origin, float maxDistance)
        {
            TrySampleNavMesh(origin, maxDistance, out Vector3 position);
            return position;
        }

        private void FaceTargetInstant(PlayerControllerB target)
        {
            if (target != null)
                FacePosition(GetPlayerAimPoint(target), instant: true);
        }

        private void FacePosition(Vector3 target, bool instant)
        {
            Vector3 flat = (target - transform.position).WithCultY(0f);
            if (flat.sqrMagnitude < 0.01f)
                return;

            Quaternion look = Quaternion.LookRotation(flat.normalized, Vector3.up);
            transform.rotation = instant
                ? look
                : Quaternion.RotateTowards(transform.rotation, look, 360f * Time.deltaTime);
        }

        // Every peer derives physical presence from the existing replicated death/phase state.
        // The execution lock is server-local; Phase4Demon keeps clients and late joiners in sync.
        private void ApplyBodyCollisionState()
        {
            if (_bodyCollider == null)
                _bodyCollider = CongregantCollision.Ensure(this);
            if (_bodyCollider == null)
                return;

            bool active = !isEnemyDead && _phase != CultistRitualPhase.Phase4Demon && !_seraphimExecutionLocked;
            if (_bodyCollider.enabled != active)
                _bodyCollider.enabled = active;
        }

        private void SetBool(int hash, bool present, bool value)
        {
            if (present && _animator != null)
                _animator.SetBool(hash, value);
        }

        private void SetFloat(int hash, bool present, float value)
        {
            if (present && _animator != null)
                _animator.SetFloat(hash, value);
        }

        private void SetInteger(int hash, bool present, int value)
        {
            if (present && _animator != null)
                _animator.SetInteger(hash, value);
        }

        private void SetTrigger(int hash, bool present)
        {
            if (!present || _animator == null)
                return;
            _animator.ResetTrigger(hash);
            _animator.SetTrigger(hash);
        }

        private bool IsServerAuthority()
        {
            if (NetworkManager.Singleton == null)
                return true;
            return NetworkManager.Singleton.IsServer || IsServer;
        }

        private void ApplyAuthoritativePlayerDamage(PlayerControllerB victim, int damage, CauseOfDeath causeOfDeath)
        {
            if (victim == null || damage <= 0 || victim.isPlayerDead || !victim.isPlayerControlled)
                return;

            // PlayerControllerB.DamagePlayer is victim-owner-only (it early-returns unless IsOwner),
            // so the server announces the hit and only the owning client invokes vanilla damage.
            if (!IsServerAuthority())
                return;

            if (NetworkObject == null || !NetworkObject.IsSpawned)
            {
                if (victim.IsOwner)
                    victim.DamagePlayer(damage, hasDamageSFX: true, callRPC: true, causeOfDeath);
                return;
            }

            ApplyAuthoritativePlayerDamageClientRpc(
                victim.actualClientId,
                damage,
                (int)causeOfDeath,
                ++_playerDamageSerial);
        }

        [ClientRpc]
        private void ApplyAuthoritativePlayerDamageClientRpc(ulong victimClientId, int damage, int causeOfDeath, int serial)
        {
            if (serial <= _lastAppliedPlayerDamageSerial)
                return;
            _lastAppliedPlayerDamageSerial = serial;

            PlayerControllerB victim = FindPlayerByClientId(victimClientId);
            if (victim == null || victim.isPlayerDead || !victim.isPlayerControlled || !victim.IsOwner)
                return;

            victim.DamagePlayer(damage, hasDamageSFX: true, callRPC: true, (CauseOfDeath)causeOfDeath);
        }

        private static PlayerControllerB FindPlayerByClientId(ulong clientId)
        {
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null)
                return null;

            foreach (PlayerControllerB player in players)
            {
                if (player != null && player.actualClientId == clientId)
                    return player;
            }
            return null;
        }

        internal static Vector3 GetPlayerAimPoint(PlayerControllerB player)
        {
            if (player?.gameplayCamera != null)
                return player.gameplayCamera.transform.position;
            return player != null ? player.transform.position + Vector3.up * 1.5f : Vector3.zero;
        }

        /// <summary>Depth-first search of <paramref name="root"/>'s hierarchy for a transform named
        /// <paramref name="name"/>; runs once per congregant at setup.</summary>
        private static Transform FindDescendant(Transform root, string name)
        {
            if (root.name == name)
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindDescendant(root.GetChild(i), name);
                if (found != null)
                    return found;
            }
            return null;
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        [ClientRpc]
        private void SyncStateClientRpc(int role, int phase, Vector3 ritualPoint, Vector3 ritualSpot, int index, bool aggroed, ulong targetClientId, bool dead, bool drumming, int glanceStep, double prayerStartedAt)
        {
            if (IsServerAuthority())
                return;

            bool identityChanged = _index != index || _role != (CultistRole)role;
            bool restorePrayer = identityChanged || !ShouldPrayInCurrentPhase();
            _role = (CultistRole)role;
            _phase = (CultistRitualPhase)phase;
            _ritualPoint = ritualPoint;
            _ritualSpot = ritualSpot;
            _index = index;
            _aggroed = aggroed;
            _targetClientId = targetClientId;
            _targetPlayer = FindPlayerByClientId(targetClientId);
            _drumming = drumming;
            _glanceStep = dead || isEnemyDead ? 0 : CongregantPerception.ClampGlanceStep(glanceStep);
            if (identityChanged)
                ConfigureAnimationPhaseOffset();
            EnsureRuntimeComponents();
            if (dead && !isEnemyDead)
                ApplyReplicatedDeath();
            ApplyAgentPhaseSettings();
            ApplyAnimationState(forceIdlePose: _phase == CultistRitualPhase.Stare);
            ApplyLocomotionCycleOffset();
            if (restorePrayer && _animator != null && !isEnemyDead && !_aggroed && ShouldPrayInCurrentPhase()
                && CongregationProgress.PrayerEntered(prayerStartedAt, CeremonyTime)
                && _animator.HasState(0, PrayLoopStateHash))
            {
                float loop = (float)((CeremonyTime - prayerStartedAt - CongregationProgress.PrayEnterSeconds)
                    / CongregationProgress.PrayLoopSeconds);
                _animator.Play(PrayLoopStateHash, 0, Mathf.Repeat(loop, 1f));
            }
        }

        [ClientRpc]
        private void SyncPhaseClientRpc(int phase, bool aggroed, ulong targetClientId, int glanceStep)
        {
            if (IsServerAuthority())
                return;

            _phase = (CultistRitualPhase)phase;
            _aggroed = aggroed;
            _targetClientId = targetClientId;
            _targetPlayer = FindPlayerByClientId(targetClientId);
            _glanceStep = isEnemyDead ? 0 : CongregantPerception.ClampGlanceStep(glanceStep);
            EnsureRuntimeComponents();
            ApplyAgentPhaseSettings();
            ApplyAnimationState(forceIdlePose: _phase == CultistRitualPhase.Stare);
            ApplyLocomotionCycleOffset();
        }

        [ClientRpc]
        private void TriggerAttackClientRpc(int attackIndex, ulong targetClientId)
        {
            if (!IsServerAuthority())
                TriggerAttackLocal(attackIndex, targetClientId);
        }

    }

    internal static class CultistVectorExtensions
    {
        internal static Vector3 WithCultY(this Vector3 value, float y)
        {
            value.y = y;
            return value;
        }
    }
}
