using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;
namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    internal enum BlacksiteAudioCue
    {
        SingleShot,
        BurstShot,
        Grenade,
        Footstep
    }

    public sealed partial class BlacksiteSoldierAI : EnemyAI, IVisibleThreat, ISwitchOperator
    {
        private const float VisionDotThreshold = 0.64f;
        private const float AlertedVisionDotThreshold = 0.35f;
        private const float ProximitySenseRange = 2.5f;
        private const float MaxAggroRange = 22f;
        private const float SprintNoiseRange = 15f;
        private const float WalkNoiseRange = 8f;
        private const float CrouchNoiseRange = 5f;
        private const float VoiceNoiseRange = 15f;
        private const float EnemyVisionRange = 15f;
        private const float MaxStimulusOffset = 24f;
        private const float StimulusDebounceSeconds = 1f;
        private const float BurstFireChance = 0.45f;
        private const float SupportBurstFireChance = 0.7f;
        // The value lives in BlacksiteCombatPolicy beside the rifle's damage per round, so the two
        // halves of the exchange rate are one Unity-free fact BlacksiteTierOneRegression can pin.
        // There is no BepInEx config entry for soldier health.
        private const int SoldierHealth = BlacksiteCombatPolicy.SoldierHealth;
        // Read from the Unity-free column so the far-side hold the service model excludes and the
        // hold the runtime actually takes cannot drift apart.
        private const float EntrancePostTeleportSettleSeconds = BlacksiteEntranceColumn.FarSideSettleSeconds;
        private const float VanillaDoorOpenSpeedMultiplier = 1.5f;
        private const float FootstepAudioMinInterval = 0.14f;
        private const float HitReactionCooldownSeconds = 0.65f;
        private const float FootstepCyclePointA = 0.18f;
        private const float FootstepCyclePointB = 0.68f;
        private const float AnimationFloatDampTime = BlacksiteStancePolicy.AnimationFloatDampSeconds;
        private const float CrouchEnterSpeedThreshold = BlacksiteCombatPolicy.CrouchEnterSpeedThreshold;
        private const float CrouchMinimumHoldSeconds = BlacksiteCombatPolicy.CrouchMinimumHoldSeconds;
        private const float CrouchExitSpeedThreshold = BlacksiteCombatPolicy.CrouchExitSpeedThreshold;
        private const float CrouchFastMoveExitDelaySeconds = BlacksiteCombatPolicy.CrouchFastMoveExitDelaySeconds;
        private const float CrouchReentryCooldownSeconds = BlacksiteCombatPolicy.CrouchReentryCooldownSeconds;
        // The four movement constants live in BlacksiteMotionPolicy, beside the arbitration that
        // reads them, so the Unity-free regression measures the same numbers the agent is commanded with.
        private const float CrouchedMoveSpeedMultiplier = BlacksiteMotionPolicy.CrouchedMoveSpeedMultiplier;
        private const float ApproachSlowdownDistance = BlacksiteMotionPolicy.ApproachSlowdownDistance;
        private const float ApproachWalkDistance = BlacksiteMotionPolicy.ApproachWalkDistance;
        private const float WalkApproachSpeed = BlacksiteMotionPolicy.WalkApproachSpeed;
        private const byte AimingPoseFlag = 1 << 0;
        private const byte CrouchedPoseFlag = 1 << 1;
        private const byte StancePoseMask = 3 << 2;
        private const int StancePoseShift = 2;
        private const byte BoardedPoseFlag = 1 << 4;
        // A12-F1: replicate EnemyAI.isOutside so clients evaluate targetability and helmet lights in the true world.
        private const byte OutsidePoseFlag = 1 << 5;
        // The ladder and rope climb, replicated so every peer plays the pose.
        private const byte ClimbingPoseFlag = 1 << 6;
        // The last free bit of the replicated pose byte. A jumping member is not climbing,
        // and the two jump clips are its own states, so it needs its own bit.
        private const byte JumpingPoseFlag = 1 << 7;
        private const float FacingTurnDegreesPerSecond = BlacksiteStancePolicy.FacingTurnDegreesPerSecond;
        private const float FacingRequestHoldSeconds = 0.5f;
        private const float RigBindRetryInterval = 1f;
        private const int MaximumRigBindAttempts = 5;

        // How far back along the tracer a peer starts its impact-surface probe. Long enough to
        // clear the contact point's own geometry, short enough that it cannot find a different wall.
        private const float HostedImpactProbeBack = 0.4f;
        private const float ClientVelocitySmoothingSeconds = 0.2f;
        private const float AgentSyncMovementSpeed = 0.13f;
        private const float AgentUpdatePositionThreshold = 0.35f;
        private const string MoveSpeedParameter = "MoveSpeed";
        private const string PlanarVelocityXParameter = "PlanarVelocityX";
        private const string PlanarVelocityYParameter = "PlanarVelocityY";
        private const string TurnRateParameter = "TurnRate";
        private const string GroundedParameter = "Grounded";
        private const string StanceParameter = "Stance";
        private const string IdentitySeedParameter = "IdentitySeed";
        private const string AnimationPhaseParameter = "AnimationPhase";
        private const string FireParameter = "Fire";
        private const string HitParameter = "Hit";
        private const string ReloadParameter = "Reload";
        private const string RadioParameter = "Radio";
        private const string SignalParameter = "Signal";
        private const string DeadParameter = "Dead";
        private const string MoveXParameter = "MoveX";
        private const string MoveZParameter = "MoveZ";
        private const string SpeedParameter = "Speed";
        private const string AimingParameter = "Aiming";
        private const string CrouchedParameter = "Crouched";
        private const string TurnAngleParameter = "TurnAngle";
        private const string DeathVariantParameter = "DeathVariant";
        private const string ClimbingParameter = "Climbing";

        private static readonly int MoveSpeedHash = Animator.StringToHash(MoveSpeedParameter);
        private static readonly int PlanarVelocityXHash = Animator.StringToHash(PlanarVelocityXParameter);
        private static readonly int PlanarVelocityYHash = Animator.StringToHash(PlanarVelocityYParameter);
        private static readonly int TurnRateHash = Animator.StringToHash(TurnRateParameter);
        private static readonly int GroundedHash = Animator.StringToHash(GroundedParameter);
        private static readonly int StanceHash = Animator.StringToHash(StanceParameter);
        private static readonly int IdentitySeedHash = Animator.StringToHash(IdentitySeedParameter);
        private static readonly int AnimationPhaseHash = Animator.StringToHash(AnimationPhaseParameter);
        private static readonly int FireHash = Animator.StringToHash(FireParameter);
        private static readonly int HitHash = Animator.StringToHash(HitParameter);
        private static readonly int ReloadHash = Animator.StringToHash(ReloadParameter);
        private static readonly int SignalHash = Animator.StringToHash(SignalParameter);
        private static readonly int RadioHash = Animator.StringToHash(RadioParameter);
        private static readonly int DeadHash = Animator.StringToHash(DeadParameter);
        private static readonly int MoveXHash = Animator.StringToHash(MoveXParameter);
        private static readonly int MoveZHash = Animator.StringToHash(MoveZParameter);
        private static readonly int SpeedHash = Animator.StringToHash(SpeedParameter);
        private static readonly int AimingHash = Animator.StringToHash(AimingParameter);
        private static readonly int CrouchedHash = Animator.StringToHash(CrouchedParameter);
        private static readonly int TurnAngleHash = Animator.StringToHash(TurnAngleParameter);
        private static readonly int HandsUnavailableHash = Animator.StringToHash("HandsUnavailable");
        private static readonly int DeathVariantHash = Animator.StringToHash(DeathVariantParameter);
        private static readonly int ClimbRateHash = Animator.StringToHash("ClimbRate");
        private static readonly int ClimbingHash = Animator.StringToHash(ClimbingParameter);
        private static readonly int StandingPatrolStateHash = Animator.StringToHash("StandingPatrol");
        private static readonly int StandingAimedStateHash = Animator.StringToHash("StandingAimed");
        private static readonly int CrouchedLocomotionStateHash = Animator.StringToHash("CrouchedLocomotion");
        // The two full-body fire states whose single clip plants the legs.
        private static readonly int StandingFireStateHash = Animator.StringToHash("StandingFire");
        private static readonly int CrouchFireStateHash = Animator.StringToHash("CrouchFire");
        // The rest/aimed family the stance owner presents (BlacksiteStancePolicy).
        private static readonly int[] StanceOwnedStateHashes = HashStates(BlacksiteStancePolicy.StanceOwnedStateNames);
        private static readonly int[] RestStanceStateHashes = HashStates(BlacksiteStancePolicy.RestStanceStateNames);
        // The rest idle variant has no authored entry; DriveRestIdleVariant enters it.
        private static readonly int RestIdleVariantStateHash = Animator.StringToHash("RestIdleVariant");
        private static readonly int LocomotionStateHash = Animator.StringToHash("Locomotion");
        // The state the traversal presentation asks the bound controller for.
        private static readonly int RifleLadderClimbStateHash = Animator.StringToHash(BlacksiteTraversalPresentation.RifleLadderClimb);
        private static readonly int RifleLadderTopOutStateHash = Animator.StringToHash(BlacksiteTraversalPresentation.RifleLadderTopOut);

        private readonly NetworkVariable<BlacksiteSoldierSpawnState> _spawnState =
            new NetworkVariable<BlacksiteSoldierSpawnState>(
                default,
                NetworkVariableReadPermission.Everyone,
                NetworkVariableWritePermission.Server);

        private readonly NetworkVariable<BlacksiteWeaponSnapshot> _weaponState =
            new NetworkVariable<BlacksiteWeaponSnapshot>(
                default,
                NetworkVariableReadPermission.Everyone,
                NetworkVariableWritePermission.Server);

        private readonly NetworkVariable<byte> _poseFlags =
            new NetworkVariable<byte>(
                0,
                NetworkVariableReadPermission.Everyone,
                NetworkVariableWritePermission.Server);

        private readonly NetworkVariable<byte> _ladderPhase = new NetworkVariable<byte>();
        internal BlacksiteLadderPhase LadderPhase => (BlacksiteLadderPhase)_ladderPhase.Value;

        // The blend normalization and stride clock must use the same role speed on every peer.
        // Urgency is host-only knowledge; clients must not infer it from their local AI state.
        private readonly NetworkVariable<float> _animationRoleSpeed =
            new NetworkVariable<float>(BlacksiteLocomotionSpeedTable.NormalRoleSpeed, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private float AnimationRoleMoveSpeed => _animationRoleSpeed.Value;

        // The in-place turn being presented, as the controller's normalised TurnAngle
        // (BlacksiteStancePolicy.TurnAngle). The facing error behind it is host-only knowledge,
        // so the host latches the value and every peer writes the same parameter from it.
        private readonly NetworkVariable<float> _turnAngle =
            new NetworkVariable<float>(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        // Host: the signed yaw error of the last facing request and the frame it was made on.
        private float _facingYawError;
        private int _facingYawFrame = int.MinValue;
        // The stance ApplyStance wrote last, for the change-gated [UAT][Stance] line.
        private BlacksiteStance _stance;
        private bool _hasStance;
        // The one normalised planar speed (BlacksiteLocomotionSpeedTable.Blend), for the gesture gate.
        private float _normalizedMoveSpeed;
        // When that speed last fell below StationaryBlend (-1 while moving), so an
        // idle turn waits for the body to settle. 0 until the first sample: a member with no
        // animator never samples and must still be allowed to turn.
        private float _stationarySince;
        // How long the member has stood still in StandingPatrol (-1 = not), peer-local.
        private float _idleVariantStillSince = -1f;
        // The controller the rest-stance states were resolved on, and whether it carries them all.
        private RuntimeAnimatorController _restStanceController;
        private bool _restStanceAuthored;
        // One warning per controller asset per session, however many members bind it.
        private static RuntimeAnimatorController _restStanceReportedController;
        // Where the bound rifle controller's StandingPatrol tree carries the patrol stroll,
        // probed with the rest-stance states (BlacksiteStrollCapabilityProbe), for _restStanceController.
        private BlacksiteStrollCapability _strollCapability = BlacksiteStrollCapability.None;
        private float _strollRawMoveX, _strollRawMoveZ;

        // Where the soldier is aiming, so every peer pitches the torso and turns the head
        // toward the same point. Published at most AimPointSyncInterval while the aiming flag is
        // set; zero means "no point" and the aim pose stays level.
        private readonly NetworkVariable<Vector3> _aimPoint =
            new NetworkVariable<Vector3>(
                Vector3.zero,
                NetworkVariableReadPermission.Everyone,
                NetworkVariableWritePermission.Server);
        private const float AimPointSyncInterval = 0.1f;
        private const float AimPointSyncDistance = 0.05f;
        private float _nextAimPointSyncTime;
        private BlacksiteSoldierAimPose _aimPose;
        private bool _strideCalibrated;

        private bool _hasLastGoodNavPosition => Navigator.HasLastGoodPosition;
        private Vector3 _lastGoodNavPosition => Navigator.LastGoodPosition;
        private BlacksiteNavigator _navigator;
        internal BlacksiteNavigator Navigator => _navigator ?? (_navigator = new BlacksiteNavigator(this));
        // The every-frame decision core. Lazy for the same reason the navigator is - it is
        // host-side state a client never constructs - and every path that only wants to CLEAR it
        // uses `_brain?.` so a despawn never builds one.
        private BlacksiteSoldierBrain _brain;
        internal BlacksiteSoldierBrain Brain => _brain ?? (_brain = new BlacksiteSoldierBrain(this));
        private NavMeshAgent _agent => _navigator?.Agent;
        private Animator _animator;
        private AudioSource _audioSource;
        private AudioSource _voiceSource;
        private AudioSource _footstepSource;
        private AudioLowPassFilter _footstepLowPass;
        private BlacksiteSoldierRigBinding _rigBinding;
        private BlacksiteInteractionCoordinator _interactionCoordinator => _navigator?.Interactions;
        private BlacksiteDriveCarrier _driveCarrier;
        private BlacksiteCombatController _combatController;
        private BlacksiteSquadDirector _squadDirector;
        private BlacksiteSoldierWeaponVisual _weaponVisual;
        private float _nextHostedWeaponAttachTime;
        private Light _muzzleLight;
        private Light _helmetLight;
        // The prefab's authored intensity is the full-power reference the squad rule scales.
        private Light _helmetLightBaseSource;
        private float _helmetLightBaseIntensity;
        // The prefab's authored helmet shadow mode, restored when the shadow A/B toggle returns on.
        private LightShadows _helmetLightBaseShadows;
        private bool _helmetLightShadowsForcedOff;
        private Renderer _muzzleFlashRenderer;
        private Transform _muzzleAnchor;
        private Transform _headAnchor;
        private Transform _driveCarryAnchor;
        private Transform _magazineVisual;
        private ScanNodeProperties _scanNode;
        private BlacksiteSoldierTacticalRole _tacticalRole = BlacksiteSoldierTacticalRole.Rifleman;
        private Vector3 _shipPosition;
        private Vector3 _outsideMainEntrance;
        private Vector3 _insideMainEntrance;
        private Vector3 _outsideFireExit;
        private Vector3 _lastPosition;
        private int _index;
        private float _nextFootstepTime;
        private float _nextRoleCueTime;
        private int _entranceGeneration;
        private int _chosenEntranceId;
        private float _entranceSettleUntil;
        private bool _entranceSettleLogPending;
        private float _muzzleLightOffTime;
        private float _muzzleVisualOffTime;
        private float _lastFootstepCycle = -1f;
        private float _lastFootstepAudioAt;
        private float _nextHitReactionAt;
        private int _lastFootstepClipIndex = -1;
        private int _lastGearClipIndex = -1;
        private bool _initialized;
        private bool _sceneComponentsDisabled;
        private bool _runtimeComponentsReady;
        private bool _attachmentsResolved;
        private bool _rigFailureLogged;
        private int _rigBindFailureCount;
        private bool _animationLogged;
        private bool _animatorKickstarted;
        private bool _footstepEventsEnabled;
        private bool _nextLegacyStepIsLeft = true;
        private bool _serverCrouched;
        private bool _extractingToShip;
        private bool _boardedShip;
        // Host-only. Why the director refused this member's boarding at the link start or
        // at his completed board crossing (BlacksiteSquadDirector.NotifyMemberBoarded's term), and
        // the last reason logged.
        private string _boardingRefusal, _boardingRefusalReported;
        private float _nextBoardingRefusalLog;
        // The decision the refusal was last written in; it counts for one more.
        private int _boardingRefusalDecision;
        /// <summary>
        /// The refusal of a member standing at the passage link start (or on the deck
        /// after a refused board crossing); null while walking, boarded, or not extracting. The
        /// boarding hold names it as <c>refused:&lt;r&gt;</c>; every term is a wait, and the motion
        /// monitor does not read it. It counts only while UpdateExtractionRoute keeps renewing it:
        /// when the brain picks a behaviour that does not run the squad order (Hazard,
        /// IdleWithGoal), nothing clears it or _extractingToShip, so without the
        /// expiry the old refusal would be named at that behaviour's goal.
        /// </summary>
        internal string BoardingRefusal => _extractingToShip && !_boardedShip
            && _brain != null && _brain.Decisions - _boardingRefusalDecision <= 1
            ? _boardingRefusal : null;
        private bool _boardedVisualsApplied;
        private bool _deployCuePlayed;
        private bool _deadHandled;
        private bool _deadStateApplied;
        // The host ran the dead branch's one-time release (UpdateServerAuthority).
        private bool _deadServerReleased;
        // This peer's corpse has settled (IsSettledCorpse). _corpseDeadSince is when this peer
        // first saw its animator hold Dead; -1 until then.
        private bool _corpseSettled;
        private float _corpseDeadSince = -1f;
        // This peer applied the Masked conversion (ApplyConvertedState). Latched for the body's life:
        // nothing un-converts a soldier, so neither InitializeServer (the stowed release refuses a dead body)
        // nor a later spawn-state write clears it.
        private bool _convertedApplied;
        private bool _networkStateSubscribed;
        private bool _weaponStateSubscribed;
        private bool _poseFlagsSubscribed;
        private int _playerDamageSerial;
        private int _lastAppliedPlayerDamageSerial;
        private float _currentMoveSpeed;
        private float _lastAnimationSampleTime;
        private float _lastAnimationYaw;
        // The sample time since UpdateAnimation last presented (animator writes or aim pose). The
        // damped writes and the aim blend advance by it, not by the frame, so a member presented every other
        // frame (Mid) blends at the same speed as one presented every frame; presented every frame it is 0.
        private float _unpresentedAnimationSeconds;
        // This member's presentation tier on this peer (BlacksiteSoldierLodPolicy), the budget
        // Update resolved from it for the frame (read by UpdateAnimation and DriveAimPose; Full until the
        // first Update), and the body renderers whose visibility feeds it, cached once per rig bind.
        private BlacksiteSoldierLodState _lod;
        private BlacksiteSoldierLodFrame _lodFrame = BlacksiteSoldierLodPolicy.Full;
        private Renderer[] _lodRenderers;
        private Vector3 _smoothedPlanarVelocity;
        private Vector3 _facingTarget;
        private bool _hasFacingTarget;
        private float _facingTargetExpiry;
        // Whether the current request's hold has been extended for a settle or a
        // rest-rate turn. Once per request: extending on every frame (FacingHoldFor never returns
        // less than its margin) would renew a finished look forever and stall the idle sweep.
        private bool _facingHoldExtended;
        private bool _motionHeld => Navigator.MotionHeld;
        private float _nextRigBindAttemptTime;
        private bool _rigContractFailedHard;
        private readonly Dictionary<int, AnimatorControllerParameterType> _animatorParameters =
            new Dictionary<int, AnimatorControllerParameterType>();
        private RuntimeAnimatorController _cachedParameterController;
        private bool _parameterCacheValid;
        // A state test, cached per controller the same way the parameter layout is.
        // Animator.HasState allocates nothing but walks the controller, and the traversal writers ask
        // it every frame of a climb.
        private readonly Dictionary<int, bool> _animatorStates = new Dictionary<int, bool>();
        private bool _ladderPresentationReported;
        private float _crouchEnteredAt;
        private float _crouchFastMoveStartedAt = float.NegativeInfinity;
        private float _crouchReentryAllowedAt;
        private float _movementAcceleration = 18f;
        private float _animationPhaseOffset;
        private int _animationSeed;
        private ushort _lastAppliedReactionSequence;
        // The clock the player-hearing branch gates on: a member that has just reacted to a
        // stimulus does not immediately react to another. Its ONE reader is PerceiveServer's hearing.
        private float _lastStimulusTime = float.NegativeInfinity;
        // The squad's own noise is not a stimulus. A soldier's footsteps (12 m, loudness
        // 0.5) and gunfire (24-32 m) go out through RoundManager.PlayAudibleNoise so every vanilla
        // monster hears them, and that call dispatches DetectNoise synchronously to every squadmate
        // in range. The emitter names itself for the length of the call and DetectNoise drops the
        // noise at the door: no reaction, no replicated stamp, no director relay.
        // Exact, allocation-free and host-side only, like every emitter.
        private static BlacksiteSoldierAI _squadNoiseInFlight;
        internal readonly struct SquadNoiseScope : IDisposable
        {
            private readonly BlacksiteSoldierAI _previous;
            internal SquadNoiseScope(BlacksiteSoldierAI source)
            { _previous = _squadNoiseInFlight; _squadNoiseInFlight = source; }
            public void Dispose() => _squadNoiseInFlight = _previous;
        }
        internal static SquadNoiseScope AnnounceSquadNoise(BlacksiteSoldierAI source) => new SquadNoiseScope(source);
        private BlacksiteSoldierReactionKind _lastStimulusKind;
        private float _burstCadenceCommittedUntil = float.NegativeInfinity;
        private bool _burstCadenceCommitment;
        private readonly NavMeshPath _navPath = new NavMeshPath();
        private bool _diagnosticOrderInitialized;
        private BlacksiteSquadOrderKind _lastDiagnosticOrderKind;
        private BlacksiteFormationKind _lastDiagnosticFormation;
        private bool _lastDiagnosticInteractionOperator;

        private static AudioClip _shotClip;
        // The weapon source's facility routing, applied once per bound source and ticked
        // with the rest of the per-frame presentation.
        private ContractAudioPropagation _weaponPropagation;
        private AudioSource _weaponAudioRouted;
        private static FieldInfo _voicePlayerStateField;
        private static bool _voicePlayerStateFieldResolved;
        private static Type _voiceSpeakingStateType;
        private static Func<object, bool> _voiceSpeakingAccessor;
        private static PropertyInfo _voiceSpeakingProperty;
        private static FieldInfo _voiceSpeakingField;
        private static readonly string[] VoiceSpeakingMemberNames =
        {
            "IsSpeaking",
            "isSpeaking",
            "Speaking",
            "speaking"
        };
        private static readonly Dictionary<ulong, Vector3> LastPlayerPositions = new Dictionary<ulong, Vector3>();
        private static readonly HashSet<int> FootstepEventClipIds = new HashSet<int>();
        private static readonly HashSet<int> CombatEventClipIds = new HashSet<int>();

        internal bool InitializeServer(
            BlacksiteRetrievalMissionController mission,
            Vector3 shipPosition,
            Vector3 outsideMainEntrance,
            Vector3 insideMainEntrance,
            Vector3 outsideFireExit,
            int index,
            int formationSlot,
            Vector3 formationOffset,
            Vector3[] interiorClearRoute = null)
        {
            if (!IsServerAuthority()
                || NetworkObject == null
                || !NetworkObject.IsSpawned
                || mission == null
                || mission.NetworkObject == null
                || !mission.NetworkObject.IsSpawned
                || !mission.IsInitialized
                || mission.IsTerminal
                || !BlacksiteRetrievalRules.IsContractEligible(mission.Contract))
            {
                ContractsBootstrap.Log?.LogWarning("[MoonContracts.Blacksite] Soldier initialization rejected without an eligible active mission and native network spawn.");
                return false;
            }

            long resetStart = MoonContractTimingScope.Timestamp();

            _shipPosition = shipPosition;
            _outsideMainEntrance = outsideMainEntrance;
            _insideMainEntrance = insideMainEntrance;
            _outsideFireExit = outsideFireExit;
            _index = index;
            _squadDirector = mission.SquadDirector;
            _tacticalRole = _squadDirector.GetRoleForMember(index);
            _animationSeed = BlacksiteRetrievalTuning.CreateAnimationSeed(mission.MissionNetworkId, index);
            using (new MoonContractTimingScope("Soldier.Initialize.DeathSfx"))
                RefreshDeathSfx();
            _movementAcceleration = BlacksiteRetrievalTuning.GetMovementAcceleration(_animationSeed);
            _animationPhaseOffset = BlacksiteRetrievalTuning.GetAnimationPhase(_animationSeed);
            _deadHandled = false;
            _deadStateApplied = false;
            _deadServerReleased = false;
            _corpseSettled = false;
            _corpseDeadSince = -1f;
            _serverCrouched = false;
            _crouchEnteredAt = 0f;
            _crouchFastMoveStartedAt = float.NegativeInfinity;
            _crouchReentryAllowedAt = 0f;
            byte initialPoseFlags = isOutside ? OutsidePoseFlag : (byte)0;
            if (_poseFlags.Value != initialPoseFlags)
                _poseFlags.Value = initialPoseFlags;
            // No in-place turn and no stance survive into a new deployment.
            if (_turnAngle.Value != 0f) _turnAngle.Value = 0f;
            _facingYawFrame = int.MinValue;
            _hasStance = false;
            _hasPatrolLook = false; // The look belongs to one arrival.
            if (_ladderPhase.Value != 0) _ladderPhase.Value = 0;
            if (_traversalKind.Value != 0) _traversalKind.Value = 0;
            if (_ropeDirection.Value != 0) _ropeDirection.Value = 0;
            // The presentation line is one per member per round.
            _ladderPresentationReported = false;
            _jumpPresentationReported = false;
            // Initialize the per-deployment presentation state beside the replicated traversal.
            RestoreGuardTraversalController();
            _guardTraversalMissingKinds = 0;
            if (_crossingPlaybackSpeed.Value != 1f) _crossingPlaybackSpeed.Value = 1f;
            isEnemyDead = false;
            isOutside = true;
            // A redeployed body is the agent's again, and the deployment stagger is one
            // dwell, taken once at spawn.
            Navigator.EndSeat(transform.position);
            Navigator.Dwell(GetDeploymentStaggerSeconds(), "deploy");
            _nextRoleCueTime = Time.time + UnityEngine.Random.Range(1f, 3f);
            MoonContractTimingScope.Record("Soldier.Initialize.ResetState", resetStart);

            long stateStart = MoonContractTimingScope.Timestamp();
            // The equipment choice asks the weapon bridge, timed apart from the bind below it.
            byte equipment;
            using (new MoonContractTimingScope("Soldier.Initialize.SpawnState.Equipment"))
                equipment = BlacksiteDeploymentPolicy.Equipment(
                    BlacksiteDeploymentPolicy.Duty(index, mission.MemberCount),
                    BlacksiteUpgradesWeaponBridge.IsAvailable());
            _spawnState.Value = BlacksiteSoldierSpawnState.Create(
                mission.MissionNetworkId,
                index,
                _tacticalRole,
                formationSlot,
                formationOffset,
                _animationSeed,
                new NetworkObjectReference(mission.NetworkObject),
                SoldierHealth,
                equipment);
            ApplySpawnState(_spawnState.Value, applyReaction: false);
            MoonContractTimingScope.Record("Soldier.Initialize.SpawnState", stateStart);

            EnsureRuntimeComponents();
            using (new MoonContractTimingScope("Soldier.Initialize.CombatLoadout"))
            {
                EnsureCombatController();
                _combatController.ConfigureServerLoadout();
            }
            using (new MoonContractTimingScope("Soldier.Initialize.SnapToNavMesh"))
                SnapToNavMesh(transform.position, 5f);
            using (new MoonContractTimingScope("Soldier.Initialize.RegisterMember"))
                mission.SquadDirector.RegisterMember(this);
            using var activateTiming = new MoonContractTimingScope("Soldier.Initialize.Activate");
            // A (re)deployed body inherits no decision or intent and owes its first decision.
            using (new MoonContractTimingScope("Soldier.Initialize.Activate.Brain"))
            {
                _brain?.Reset();
                _intent = default;
                _passCombatTarget = false;
                _droneAttackMarked = false;
            }
            using (new MoonContractTimingScope("Soldier.Initialize.Activate.Decision"))
                RequestDecision(BlacksiteDecisionCause.Spawned);
            using (new MoonContractTimingScope("Soldier.Initialize.Activate.DeployCue"))
                PlayDeployCue();
            using (new MoonContractTimingScope("Soldier.Initialize.Activate.Log"))
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Soldier {_index} initialized squad={mission.MissionNetworkId}, role={_tacticalRole}, formation={formationSlot}, seed={_animationSeed}, health={enemyHP}, start={transform.position}, ship={_shipPosition}, outsideMain={_outsideMainEntrance}, insideMain={_insideMainEntrance}.");
            return true;
        }

        internal ulong SquadId => _spawnState.Value.SquadId;
        internal int MemberIndex => _spawnState.Value.MemberIndex;
        internal int FormationSlot => _spawnState.Value.FormationSlot;
        internal Vector3 FormationOffset => _spawnState.Value.FormationOffset;
        internal int AnimationSeed => _spawnState.Value.AnimationSeed;
        internal int ReplicatedHealth => _spawnState.Value.Health;
        internal bool ReplicatedDead => _spawnState.Value.IsDead;
        internal bool ReplicatedStunned => _spawnState.Value.IsStunned;
        /// <summary>Every peer: a Masked turned this soldier in place - by his replicated spawn state, or this peer already applied it.</summary>
        internal bool IsConverted => _convertedApplied || _spawnState.Value.IsConverted;
        /// <summary>Every peer: the NetworkObjectId of the Masked he turned into; 0 when not converted. Replicated.</summary>
        internal ulong ConvertedIntoId => _spawnState.Value.ConvertedIntoId;
        /// <summary>Every peer: the bound rig MaskedSoldierLook rebuilds his body from on the Masked he turned into.</summary>
        internal BlacksiteSoldierRigBinding RigBinding => _rigBinding;
        internal BlacksiteWeaponSnapshot WeaponSnapshot => _weaponState.Value;
        internal BlacksiteSoldierTacticalRole TacticalRole => _tacticalRole;
        internal ulong MissionNetworkId => _spawnState.Value.IsConfigured
            ? _spawnState.Value.MissionReference.NetworkObjectId
            : 0UL;
        internal bool HasReplicatedIdentity => _spawnState.Value.IsConfigured;
        internal bool HasBoardedShip => isEnemyDead || _boardedShip;
        // Boarded by the replicated pose flag (or this peer's immediate apply of it): every peer's fact,
        // where _boardedShip is the host's.
        internal bool ReplicatedBoarded => (_poseFlags.Value & BoardedPoseFlag) != 0 || _boardedVisualsApplied;
        // Resolved only from facts every peer has - the replicated spawn state, the
        // replicated pose flags, and the capture/consumption every peer presents from the vanilla-monster
        // RPC and the predator hold. Precedence: consumed, converted, dead, captured, boarded, traversing, active.
        internal BlacksiteLifecycleState EffectiveLifecycle
        {
            get
            {
                bool dead = isEnemyDead || ReplicatedDead;
                // Converted implies dead, so a living member never reads the spawn state again for it.
                return BlacksiteLifecycle.Resolve(
                    _monsterConsumed,
                    dead && IsConverted,
                    dead,
                    _monsterCaptured,
                    ReplicatedBoarded,
                    (_poseFlags.Value & ClimbingPoseFlag) != 0);
            }
        }
        internal bool AllowsCombatLifecycle => BlacksiteLifecycle.AllowsCombat(EffectiveLifecycle);
        internal bool IsWorldInteractionInterrupted => !IsServerAuthority()
            || isEnemyDead
            || ReplicatedDead
            || ReplicatedStunned
            || stunNormalizedTimer > 0f;
        // The `combat` stall owner - combat intent. A pure read. A Coil-Head
        // watcher walks its duty, so the watch alone does not exempt it from the motion monitor.
        internal bool InCombat => _combatController != null && _combatController.HasCombatIntent;
        internal bool IsSeated => Navigator.BodyWriter == BlacksiteBodyWriter.Seated;
        // The contact this member engages is still a row of the squad table, or something
        // hit it inside the immediate-attacker window.
        internal bool IsCombatEngaged => _combatController != null && _combatController.HoldsTargetRow;
        // The pilot bus's read of the contact; host only (selection is host state).
        internal Component CombatContact => _combatController != null ? _combatController.CurrentContact : null;
        internal bool IsRifleGuard => _spawnState.Value.Equipment != 0 ? _spawnState.Value.Equipment == 2 : TryGetMission(out var mission)
            && BlacksiteDeploymentPolicy.Duty(MemberIndex, mission.MemberCount) == BlacksiteDeploymentDuty.ShipGuard;
        internal bool IsShipGuard => IsRifleGuard && TryGetMission(out var mission) && !mission.Objectives.GuardCalledIn(NetworkObjectId);
        /// Aboard the mission's ship now, by live body position; the ship is the one judge.
        internal bool IsAboardShip => TryGetMission(out var mission) && mission.Objectives.Ship != null && mission.Objectives.Ship.Aboard(transform.position);
        internal bool HasEnteredFacility { get; private set; }
        internal bool IsObjectiveCombatActive => _combatController != null && _combatController.HasCombatIntent;
        internal bool IsObjectiveCarrier => TryGetMission(out var mission) && mission.Objectives.IsCarrier(NetworkObjectId);
        internal bool HasOccupiedCargoHands => TryGetMission(out var mission) && mission.Objectives.OccupiesHands(NetworkObjectId);
        internal bool IsPushingPayload => TryGetMission(out var mission) && mission.Objectives.IsPushing(NetworkObjectId);
        // The witness escort's mirror of IsPushingPayload, one line above; it resolves through TryGetEscortedWitness.
        internal bool IsEscortingWitness => TryGetEscortedWitness(out _);
        /// <summary>
        /// This member holds the Witness RESERVATION and the squad can currently see
        /// the target. The board answers both halves - it owns the record and it owns the knowledge
        /// model - so this is the one-line delegation IsPushingPayload and IsEscortingWitness are.
        /// </summary>
        internal bool IsPursuingWitnessInSight
            => TryGetMission(out var mission) && mission.Objectives != null
               && mission.Objectives.IsPursuingWitnessInSight(NetworkObjectId);
        internal bool HasActiveWorldInteraction => _interactionCoordinator != null
            && _interactionCoordinator.HasActiveTask;
        // IsVoiceCapable is everything but the boarded test, for the lines spoken aboard
        // (BlacksiteVoiceEventRules.IsSpokenAboard); every other line still wants an unboarded member.
        internal bool IsVoiceCapable => _spawnState.Value.IsConfigured
            && !isEnemyDead
            && !ReplicatedDead
            && !ReplicatedStunned
            && !HasActiveWorldInteraction
            && WeaponSnapshot.State != BlacksiteWeaponState.FiringBurst
            && WeaponSnapshot.State != BlacksiteWeaponState.GrenadeCommitted;
        internal bool IsEligibleForSquadVoice => IsVoiceCapable && !_boardedShip;
        internal bool IsServerAuthorityForSquad => IsServerAuthority();
        internal Vector3 CombatMuzzlePosition
        {
            get
            {
                ResolveAttachmentAnchors();
                return _muzzleAnchor != null
                    ? _muzzleAnchor.position
                    : GetEyePosition() + transform.forward * 0.45f;
            }
        }
        // Where the aimed bore line starts. BlacksiteRiflePose lays the hosted rifle's +Z on the
        // line from the dominant palm to the aim point and seats the model on that palm (Apply, Seat: the
        // model's DominantPalm lands on Palm(right hand)), so the solved bore passes through this grip point
        // and the muzzle tip rides ahead of it on the barrel. The fire gate's rifle angle and the
        // authoritative round are both taken from here. Without a hosted model nothing is solved, and it is
        // CombatMuzzlePosition.
        internal Vector3 CombatBoreOrigin
        {
            get
            {
                GameObject model = _weaponVisual != null ? _weaponVisual.Model : null;
                return model != null
                    ? model.transform.TransformPoint(BlacksiteRiflePose.DominantPalm)
                    : CombatMuzzlePosition;
            }
        }
        internal Transform DriveCarryAnchor
        {
            get
            {
                ResolveAttachmentAnchors();
                return _driveCarryAnchor != null ? _driveCarryAnchor : transform;
            }
        }

        public override void OnNetworkSpawn()
        {
            using var timing = new MoonContractTimingScope("Soldier.OnNetworkSpawn");
            base.OnNetworkSpawn();
            BlacksiteVanillaMonsters.Register(this);
            if (!_networkStateSubscribed)
            {
                _spawnState.OnValueChanged += OnSpawnStateChanged;
                _networkStateSubscribed = true;
            }
            if (!_weaponStateSubscribed)
            {
                _weaponState.OnValueChanged += OnWeaponStateChanged;
                _weaponStateSubscribed = true;
            }
            if (!_poseFlagsSubscribed)
            {
                _poseFlags.OnValueChanged += OnPoseFlagsChanged;
                _poseFlagsSubscribed = true;
                if (!IsServerAuthority())
                    isOutside = (_poseFlags.Value & OutsidePoseFlag) != 0;
            }
            if (!_predatorHoldSubscribed)
            {
                _predatorHold.OnValueChanged += OnPredatorHoldChanged;
                _predatorHoldSubscribed = true;
            }

            EnsureBehaviourStates();
            EnsureRuntimeComponents();
            EnsureCombatController();
            _lastAppliedReactionSequence = _spawnState.Value.ReactionSequence;
            ApplySpawnState(_spawnState.Value, applyReaction: false);
            // After the spawn state, so a late joiner's held or eaten body is already dead.
            ApplyPredatorHold(_predatorHold.Value);
            ApplyWeaponStateVisual(_weaponState.Value);
            ApplyLifecyclePresentation("network spawn");
        }

        public override void EnableEnemyMesh(bool enable, bool overrideDoNotSet = false, bool tamperWithMeshes = false)
        {
            // Dynamic rifle visuals can be destroyed after vanilla cached their renderers.
            // One pass and no allocation in the common case: vanilla culling calls this on every actor
            // as it enters and leaves view, and almost always nothing has been destroyed.
            skinnedMeshRenderers = CompactRenderers(skinnedMeshRenderers);
            meshRenderers = CompactRenderers(meshRenderers);
            // Vanilla culling calls this too, and it must not reveal a boarded or
            // consumed actor between the applier's frames.
            if (enable && BlacksiteLifecycle.Hides(EffectiveLifecycle))
                enable = false;
            base.EnableEnemyMesh(enable, overrideDoNotSet, tamperWithMeshes);
        }

        /// <summary>
        /// The live entries of <paramref name="renderers"/>, keeping the array
        /// itself when none has been destroyed. The null test is made through UnityEngine.Object on
        /// purpose: a type parameter does not pick up Unity's overloaded ==, so a destroyed renderer
        /// would read as live.
        /// </summary>
        private static T[] CompactRenderers<T>(T[] renderers) where T : UnityEngine.Object
        {
            if (renderers == null)
                return Array.Empty<T>();
            int live = 0;
            for (int i = 0; i < renderers.Length; i++)
                if ((UnityEngine.Object)renderers[i] != null)
                    live++;
            if (live == renderers.Length)
                return renderers;
            var compacted = new T[live];
            int next = 0;
            for (int i = 0; i < renderers.Length; i++)
                if ((UnityEngine.Object)renderers[i] != null)
                    compacted[next++] = renderers[i];
            return compacted;
        }
        public override void OnNetworkDespawn()
        {
            BlacksiteVanillaMonsters.Unregister(this);
            // His look leaves the Masked he turned into, which shows as vanilla again.
            MaskedSoldierLook.Forget(this);
            if (IsServerAuthority())
            {
                DropCarriedDriveServer(BlacksiteReleaseCause.HolderLost, "carrier network despawn");
                if (TryGetMission(out BlacksiteRetrievalMissionController despawnMission))
                    despawnMission.DecisionQueue?.Remove(NetworkObjectId);
                if (TryGetSquadDirector(out BlacksiteSquadDirector director))
                    director.UnregisterMember(this);
            }
            if (_networkStateSubscribed)
            {
                _spawnState.OnValueChanged -= OnSpawnStateChanged;
                _networkStateSubscribed = false;
            }
            if (_weaponStateSubscribed)
            {
                _weaponState.OnValueChanged -= OnWeaponStateChanged;
                _weaponStateSubscribed = false;
            }
            if (_poseFlagsSubscribed)
            {
                _poseFlags.OnValueChanged -= OnPoseFlagsChanged;
                _poseFlagsSubscribed = false;
            }
            if (_predatorHoldSubscribed)
            {
                _predatorHold.OnValueChanged -= OnPredatorHoldChanged;
                _predatorHoldSubscribed = false;
            }
            _navigator?.Dispose();
            _navigator = null;
            _behaviourSelector.Reset();
            // A corpse holds no decision. `?.` so a despawn never constructs a brain.
            _brain?.Reset();
            _combatController?.Reset();
            _strollRawMoveX = _strollRawMoveZ = 0f;
            _restStanceController = null;
            _strollCapability = BlacksiteStrollCapability.None;
            _combatController = null;
            base.OnNetworkDespawn();
        }

        public override void Start()
        {
            EnsureBehaviourStates();
            base.Start();
            EnsureRuntimeComponents();
            EnsureCombatController();
            ApplySpawnState(_spawnState.Value, applyReaction: false);
            ventAnimationFinished = true;
            _lastPosition = transform.position;
            _lastAnimationSampleTime = Time.time;
            _lastAnimationYaw = transform.eulerAngles.y;
            if (!_initialized)
                _shipPosition = transform.position;
        }

        public override void Update()
        {
            if (NetworkObject == null || !NetworkObject.IsSpawned)
                return;
            // His look request is given up on this peer when his Masked never spawns here.
            if (_convertedApplied)
                MaskedSoldierLook.ExpirePending(Time.realtimeSinceStartup);
            UpdateSpawned();
        }

        private void UpdateSpawned()
        {
            // The hitch tracer's per-soldier scope.
            using var hitch = BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierUpdate);

            // Native LandOnly recovery infers swimming from repeated stationary position syncs.
            // Blacksite owns all locomotion/recovery; this unrelated timer must never teleport it.
            enemySwimTimer = 0f;
            swimming = false;
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierDiagnostics))
                MeasureActualMovement();
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierVanillaUpdate))
                base.Update();
            enemySwimTimer = 0f;
            swimming = false;

            if (!_runtimeComponentsReady || _agent == null || _animator == null || _audioSource == null)
                EnsureRuntimeComponents();

            // A settled corpse takes nothing more from the frame than vanilla's Update above
            // and the capture pose (a captor may still carry the body). Its death setup, the host's release
            // and the death clip are done, so presentation, LOD, lights, audio propagation and the host branch
            // would only rewrite what they already wrote (IsSettledCorpse).
            if (IsSettledCorpse())
            {
                using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierPresentation))
                {
                    BlacksiteVanillaMonsters.PoseCapture(this);
                    ReapplyPredatorPose();
                }
                return;
            }

            // A hosted-weapon miss at spawn is only an answer once the bridge has settled. Six
            // soldiers binding in one frame share a single throttled type lookup, so five of them
            // come away with "not yet" - and the runtime-component pass above stops running the
            // moment the components are ready, so nothing asked again. Keep offering the rig (the
            // callee gates itself to once a second) until the answer is a model or a permanently
            // inert bridge, after which this is one bool per frame.
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierPresentation))
            {
                if (!isEnemyDead && (_weaponVisual == null || !_weaponVisual.IsSettled))
                {
                    TryAttachHostedWeapon();
                    // A hosted pack that reseats or replaces the weapon source must not leave the
                    // rifle report off the diagetic mixer; the call is a no-op on an already-routed source.
                    ConfigureWeaponAudio();
                }
            }
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierAudio))
                _weaponPropagation?.Tick();

            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierPresentation))
            {
                BlacksiteVanillaMonsters.PoseCapture(this);
                // A modded predator's hold, after vanilla's client position chase above.
                ReapplyPredatorPose();
            }
            // This peer's presentation budget for the frame. It gates presentation only; the
            // host branch below consults HostAuthorityTick, which is true in every tier.
            BlacksiteSoldierLodFrame lodFrame;
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierPresentation))
                lodFrame = TickPresentationLod();
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierLights))
            {
                UpdateMuzzleLight();
                if (lodFrame.HelmetPose)
                    UpdateHelmetLightPose();
            }
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierAnimation))
                UpdateAnimation();
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierPresentation))
            {
                if (lodFrame.Equipment || BatonCueUnpresented)
                    UpdateEquipmentPresentation();
                // Last in the presentation pass, after the late weapon attach, the vanilla
                // mesh toggle and the equipment writer, so none of them can leave a gun-only actor.
                ApplyLifecyclePresentation("frame");
            }

            UpdateServerAuthority(in lodFrame);
        }

        /// <summary>
        /// The tail of <see cref="UpdateSpawned"/>: the host's
        /// role cues, the uninitialised and dead branches, then the authority tick through
        /// <c>Brain.Frame()</c>.
        /// </summary>
        private void UpdateServerAuthority(in BlacksiteSoldierLodFrame lodFrame)
        {
            bool hasServerAuthority = IsServerAuthority();
            if (hasServerAuthority)
                UpdateRoleCues();

            if (hasServerAuthority && !_initialized)
            {
                PublishIntent(BlacksiteBehaviour.None, "initializing");
                return;
            }

            if (isEnemyDead)
            {
                // The host's corpse release is one-time work, done on the first dead frame. Each
                // call below converges in that pass and nothing re-arms it for a body nobody steers: the intent
                // is host-only and PublishIntent drops a repeat; ReleaseJump, ReleaseWorldLadder and the
                // controller restore have nothing left to drop; a dead member's pose flags are a fixed point
                // (stance Dead, nothing aimed, crouched or traversing) already in the NetworkVariables a late
                // joiner reads. A converted soldier keeps the block on every frame.
                if (hasServerAuthority && (IsConverted || !_deadServerReleased))
                {
                    _deadServerReleased = true;
                    PublishIntent(BlacksiteBehaviour.None, "dead");
                    // A member killed in the air never reaches TickJump
                    // again, so the leg has to be dropped here or the corpse freezes mid-arc with
                    // agent.updatePosition still false. ReleaseJump restores the agent flags and
                    // does not move the body, so the death handler places it.
                    _navigator?.ReleaseJump("dead");
                    // The same holds for the world ladder. A member killed on the rungs never reaches
                    // TickWorldLadder again, so nothing else would drop the motor, release its column and
                    // queue slots or restore the agent flags the mount wrote: the corpse would hold a
                    // slot on a column its squadmates are queueing for, with updatePosition still
                    // false. ReleaseWorldLadder is the single owner of all of that and, like
                    // ReleaseJump, it never moves the body - the death handler below places it.
                    _navigator?.ReleaseWorldLadder();
                    // The rope controller swap is the third thing a death has to release.
                    // ApplyGuardTraversalAnimation's revert arm needs a tick of that writer with the
                    // rope flag already down, and a dead member is not guaranteed one, so the swap
                    // could outlive the traversal with the baton sidecar bound over the corpse.
                    RestoreGuardTraversalController();
                    // An ordinary death disables combat once, in KillEnemy
                    // (BlacksiteCombatController.DisableForDeath); only a converted soldier still ticks it here.
                    if (IsConverted)
                    {
                        using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierCombat))
                            _combatController?.TickServer(disabled: true);
                    }
                    UpdatePoseFlagsServer(forceInactive: true);
                }
                // A converted soldier never falls; ApplyConvertedState did his one-time work.
                if (!IsConverted)
                    HandleDeadState();
                return;
            }

            if (!hasServerAuthority || !lodFrame.HostAuthorityTick)
                return;

            if (_monsterCaptured)
            {
                _navigator?.EndPatrolAlert();
                _navigator?.ReleaseWorldLadder();
                // Without this the crossing survives the capture, and the
                // capture snapshot records the crossing's own updatePosition=false as the value to
                // restore.
                _navigator?.ReleaseJump("captured");
                using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierCombat))
                    _combatController?.TickServer(disabled: true);
                UpdatePoseFlagsServer(forceInactive: true);
                SelectExclusiveBehaviour(BlacksiteBehaviour.Hold, "monster-capture");
                return;
            }
            RefreshStunStateServer();
            RefreshTransportLifecycleServer();
            // The off-mesh guard runs ahead of the recovery and passage gates so no early
            // return below can leave an agent off the mesh; it no-ops while those systems own the agent.
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierNavigator))
            {
                Navigator.TickMaintenance();
                if (Navigator.TickWorldLadder())
                {
                    using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierCombat))
                        _combatController?.TickServer(disabled: true);
                    UpdatePoseFlagsServer(forceInactive: true);
                    SelectExclusiveBehaviour(BlacksiteBehaviour.CommittedTraversal, "world-ladder"); return;
                }
                // Beside the ladder and for the same reason. A member on the arc owns its own
                // transform for a bounded second or two and nothing below may take a frame from it.
                if (Navigator.TickJump())
                {
                    using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierCombat))
                        _combatController?.TickServer(disabled: true);
                    UpdatePoseFlagsServer(forceInactive: true);
                    SelectExclusiveBehaviour(BlacksiteBehaviour.CommittedTraversal, "jump"); return;
                }
            }
            // Retires contact-response pairs that were never answered. Runs once per
            // frame across the squad, whichever member reaches it first.
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierDiagnostics))
                BlacksitePerceptionDiagnostics.Tick();
            EnsureCombatController();
            if (_spawnState.Value.IsStunned || stunNormalizedTimer > 0f)
                _navigator?.EndPatrolAlert();
            UpdateRaidWithdrawal();
            TickCargoThreatServer();
            if (TickMonsterReaction()) return;
            Navigator.SetAutomaticRotation(AgentOwnsRotation);
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierCombat))
                _combatController.TickServer(disabled: ResolveCombatDisabledServer());
            UpdatePoseFlagsServer(forceInactive: false);
            if (!_initialized || _spawnState.Value.IsStunned)
            {
                if (_spawnState.Value.IsStunned && _interactionCoordinator != null && _interactionCoordinator.IsCommittedTraversal)
                { _interactionCoordinator.TickActiveInteraction(); SelectExclusiveBehaviour(BlacksiteBehaviour.CommittedTraversal, "stunned-elevator-ride"); return; }
                if (_spawnState.Value.IsStunned)
                    _interactionCoordinator?.Interrupt("replicated stun");
                // A stun is a dwell to its own end; a zap-gun stun's lasts until
                // RefreshStunStateServer clears the stun and ends it.
                if (_spawnState.Value.IsStunned)
                {
                    float remaining = (float)(_spawnState.Value.StunEndServerTime - GetServerTime());
                    Navigator.Dwell(remaining > 0f ? remaining : float.PositiveInfinity, "stunned");
                }
                SelectExclusiveBehaviour(BlacksiteBehaviour.Hold, "stunned-or-uninitialized");
                return;
            }

            MaybeLogEntranceSettleComplete();
            UpdateFacing();
            // The elevator link ticks every frame - its lane forgets a member
            // that has not asked for 2 s, and CarryActorWithElevator applies the car's per-frame
            // delta - so the link ticks at frame rate here and the brain's interaction continuation
            // does not tick it a second time.
            if (_interactionCoordinator != null
                && _interactionCoordinator.IsElevatorRideActive
                && _agent != null
                && _agent.enabled)
            {
                _interactionCoordinator.TickActiveInteraction();
                // Only a committed ride pre-empts the brain; walking into the car is interruptible.
                if (_interactionCoordinator.IsCommittedTraversal)
                { SelectExclusiveBehaviour(BlacksiteBehaviour.CommittedTraversal, "elevator-ride"); return; }
            }

            // The one decision core, below every motor return: a decision when
            // dirty and admitted, otherwise the committed action's continuation.
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierBrain))
                Brain.Frame();
        }

        public override void DoAIInterval()
        {
            base.DoAIInterval();
        }

        public override void OnCollideWithPlayer(Collider other)
        {
        }

        public override void OnCollideWithEnemy(Collider other, EnemyAI collidedEnemy = null)
        {
            base.OnCollideWithEnemy(other, collidedEnemy);
            EnemyAI enemy = collidedEnemy ?? (other != null ? other.GetComponentInParent<EnemyAI>() : null);
            if (!IsServerAuthority()
                || enemy == null
                || enemy == this
                || enemy is BlacksiteSoldierAI
                || enemy.isEnemyDead)
                return;

            if (BlacksiteVanillaMonsters.Contact(enemy, this)) return;

            // Contact is not damage. Harmless/unshootable wildlife must not restart hit poses or jobs.
            // A slime's contact hurts; standing in any hazard's footprint is the next
            // perception pass's to admit a way out of (ObserveHazardRowsServer).
            if (BlacksiteHazardAwareness.IsHazard(enemy))
            {
                if (enemy is BlobAI blob) BlacksiteVanillaMonsters.SlimeContact(blob, this);
                return;
            }
            if (!CanConsiderEnemy(enemy)) return;
            if (!_contactCooldown.TryAccept(enemy.GetInstanceID(), 0, Time.time, 1f)) return;
            NotifyAttackedByEnemy(enemy);
            BlacksiteMonsterTargeting.ForceAggro(enemy, this, 7f);
        }

        public override void OnDestroy()
        {
            if (IsServerAuthority())
            {
                try
                {
                    DropCarriedDriveServer(BlacksiteReleaseCause.HolderLost, "carrier destroyed");
                    if (TryGetSquadDirector(out BlacksiteSquadDirector director))
                        director.UnregisterMember(this);
                }
                catch (Exception e)
                {
                    if (LogGate.Once("Contracted.Blacksite.soldierTeardown"))
                        ContractsBootstrap.Log?.LogWarning(
                            $"[MoonContracts.Blacksite] Soldier {_index} teardown cleanup failed ({e.GetType().Name}: {e.Message}); a carried drive or its squad slot may not have been released; later failures this round are not logged.");
                }
            }
            _squadDirector = null;
            _navigator?.Dispose();
            _navigator = null;
            base.OnDestroy();
        }

        private void EnsureRuntimeComponents()
        {
            using var timing = new MoonContractTimingScope("Soldier.RuntimeComponents");
            if (_rigBinding == null || !_rigBinding.IsValid)
            {
                if (_rigContractFailedHard || Time.time < _nextRigBindAttemptTime)
                {
                    _runtimeComponentsReady = false;
                    return;
                }

                _nextRigBindAttemptTime = Time.time + RigBindRetryInterval;
                if (!BlacksiteSoldierRigBinding.TryBind(gameObject, out BlacksiteSoldierRigBinding binding, out string failure))
                {
                    // A duplicate binding name is an authoring fault that never resolves itself.
                    // A missing binding can still be a spawn-order race (the prefab is assembled
                    // over several frames), so retry a bounded number of times before giving up.
                    if (failure != null && failure.Contains("appears more than once"))
                    {
                        _rigContractFailedHard = true;
                    }
                    else if (++_rigBindFailureCount >= MaximumRigBindAttempts)
                    {
                        _rigContractFailedHard = true;
                    }
                    if (!_rigFailureLogged)
                    {
                        _rigFailureLogged = true;
                        ContractsBootstrap.Log?.LogError(
                            $"[MoonContracts.Blacksite] Soldier {_index} disabled because its rig contract is invalid: {failure}.");
                    }
                    _runtimeComponentsReady = false;
                    return;
                }
                ApplyRigBinding(binding);
            }

            // The live half's parts are named in the slow-pass line (Soldier.RuntimeComponents.*).
            using (new MoonContractTimingScope("Soldier.RuntimeComponents.Weapon"))
                TryAttachHostedWeapon();

            using (new MoonContractTimingScope("Soldier.RuntimeComponents.Agent"))
                Navigator.Bind(agent != null ? agent : GetComponent<NavMeshAgent>());
            if (creatureAnimator == null && _animator != null)
                creatureAnimator = _animator;
            if (creatureSFX == null)
                creatureSFX = _audioSource;
            if (creatureVoice == null)
                creatureVoice = _voiceSource;

            if (!_sceneComponentsDisabled)
                DisableImportedSceneComponents();

            openDoorSpeedMultiplier = VanillaDoorOpenSpeedMultiplier;
            // Vanilla defaults leave clients guessing the interpolation rate, which the
            // animator then reads back as stuttering locomotion.
            syncMovementSpeed = AgentSyncMovementSpeed;
            updatePositionThreshold = AgentUpdatePositionThreshold;

            ResolveAttachmentAnchors();
            AttachMuzzleEffects();

            EnsureScanNode();

            using (new MoonContractTimingScope("Soldier.RuntimeComponents.Agent"))
                Navigator.ConfigureAgent();

            if (_animator != null && !IsConverted)
            {
                using var animatorTiming = new MoonContractTimingScope("Soldier.RuntimeComponents.Animator");
                _animator.enabled = true;
                _animator.applyRootMotion = false;
                // A12-F2: keep host rifleman bone/muzzle transforms updated even off-camera.
                _animator.cullingMode = IsServerAuthority()
                    ? AnimatorCullingMode.AlwaysAnimate
                    : AnimatorCullingMode.CullUpdateTransforms;
                LogAnimatorStateOnce();
                try
                {
                    if (!_animator.isInitialized)
                    {
                        using (new MoonContractTimingScope("Soldier.Animator.Rebind"))
                            _animator.Rebind();
                        InvalidateAnimatorParameterCache();
                    }
                    EnsureAnimationEventFootsteps();
                    EnsureAimPoseHelper();
                    KickstartAnimator();
                }
                catch
                {
                    // Some imported controllers report initialization late; Update recovers, so this setup pass stays silent.
                }
            }

            using (new MoonContractTimingScope("Soldier.RuntimeComponents.Interactions"))
                Navigator.EnsureInteractions();
            using (new MoonContractTimingScope("Soldier.RuntimeComponents.HitDetection"))
                EnsureHitDetectionWired();
            _runtimeComponentsReady = _agent != null
                && _animator != null
                && _audioSource != null
                && _voiceSource != null
                && _footstepSource != null
                && _rigBinding != null
                && _rigBinding.IsValid;
        }

        /// <summary>
        /// Host, on a body instantiated inactive on its member's deploy preparation frame
        /// (MoonEscalationState.PrepareDormantSoldier). Builds the half of
        /// <see cref="EnsureRuntimeComponents"/> that needs no live object - the rig binding and
        /// everything copied off it, the imported scene-component strip, the attachment anchors,
        /// the muzzle effects and the scan node - so the stow's OnNetworkSpawn finds them built and
        /// only binds the agent, starts the animator and wires the hit detection. The NavMeshAgent,
        /// the Animator and replicated state are left alone; a bind that fails here is left to the
        /// live pass, which retries and reports it.
        /// </summary>
        internal void PrepareDormantServer()
        {
            using var timing = new MoonContractTimingScope("Soldier.Dormant.Prepare");
            if (_rigBinding == null || !_rigBinding.IsValid)
            {
                if (!BlacksiteSoldierRigBinding.TryBind(gameObject, out BlacksiteSoldierRigBinding binding, out _))
                    return;
                ApplyRigBinding(binding);
            }

            if (!_sceneComponentsDisabled)
                DisableImportedSceneComponents();
            ResolveAttachmentAnchors();
            AttachMuzzleEffects();
            EnsureScanNode();
        }

        // Replicated climbing pose for the aim overlay; a climbing member's hands hold the rungs.
        private bool _climbingPose;
        // Replicated jumping pose. Both loadouts use the maintained Baton jump states; the rifle
        // writer temporarily pairs that controller with its matching Generic avatar.
        private bool _jumpingPose;
        // One warning per member per round when the bound controller cannot play the jump.
        private bool _jumpPresentationReported;
        // True while this writer owns _animator.speed, so it hands it back exactly once.
        private bool _traversalSpeedHeld;
        // This frame's TopsOut, written by WriteLadderClimbRate before the ladder writer reads it.
        private bool _ladderTopsOut;

        private bool _playerResponseInterrupt;
        private int _approachOrderFrame = -1;

        // The patrol look-around point, latched on the first arrived think of a
        // patrol leg and kept while the member stays on that waypoint.
        private bool _hasPatrolLook;
        private Vector3 _patrolLookPoint, _patrolLookFor, _patrolLookFrom;

        // -----------------------------------------------------------------------------------
        // Purposeful idle.
        //
        // An idle soldier stands at its goal and sweeps its facing through the doorways and
        // corners the room graph published for the room it is standing in, holding each for a
        // seeded 3 to 6 s, and issues no destination at all while it does: a coverage or
        // frontier step that any micro-step reset would read as fidgeting. Movement and facing
        // only: the vanilla-variant Aim layer has one state
        // (docs/assets/09-blacksite-soldier-aim-layer-rifle-grip-and-locomotion.md), so a scan or lean clip would need its own probe.
        //
        // The sweep turns the head only; it does not stop the agent. A sweeping member
        // standing at its goal reads stallOwner=arrived on [UAT][Motion], which is correct: the
        // member is standing still on purpose, and the duty board's own budget is still the clock
        // that escalates it.
        // -----------------------------------------------------------------------------------
        internal const byte FacingSweepDoorwayKind = 0;
        internal const byte FacingSweepCornerKind = 1;
        internal const byte FacingSweepEntranceKind = 2;
        private Vector3[] _facingSweepTargets = Array.Empty<Vector3>();
        private byte[] _facingSweepKinds = Array.Empty<byte>();
        // Each target's eye-ray clearance, measured once when the sweep arms.
        private float[] _facingSweepClear = Array.Empty<float>();
        private readonly float[] _roomSideClear = new float[3];
        private int _facingSweepCount;
        private int _facingSweepIndex;
        private int _facingSweepStride;
        private bool _facingSweeping;
        // What the navigator had been told to walk to when the sweep began. The only destination
        // the issue gate lets through while a member is idle is one worth walking to, so a change
        // here IS the real order the sweep ends on.
        private Vector3 _facingSweepIssue;
        private bool _facingSweepHadIssue;

        // The squad's monster order, as this member holds it. `_monsterOrderEnemy` is the
        // contact a squadmate inside ThreatRadius reported, refreshed by every further report and
        // expiring on its own so a dead or departed contact stops ordering without a release
        // message. It is knowledge plus an instruction to close; it applies no damage rule of its
        // own and it never makes a member fire-eligible on something it cannot see.
        private EnemyAI _monsterOrderEnemy;
        private float _monsterOrderUntil;
        // The ordered contact this member yielded unseen; refused until its own sight acquires it.
        private EnemyAI _yieldedMonsterOrder;
        // When this member last took damage. DamageDirection is the stimulus kind the squad
        // memory files a hit under (BlacksiteSquadDirector.ReportStimulus), and this is the same
        // event measured locally, because the behaviour loop needs it without a squad round trip.
        private float _lastDamageTakenAt = float.NegativeInfinity;

        // The same three-sample shape as the player test, for an enemy body.
        //
        // EnemyTorsoSampleHeight 1.1 m is the single point
        // HasLineOfSight(EnemyAI) in BlacksiteSoldierAI.Perception.cs tests, so this test is a strict
        // SUPERSET of that one - nothing that is visible there is invisible here. The low
        // sample reuses BlacksiteSightPolicy.ShinSampleHeight 0.35 m (a 0.30 m stair riser plus the
        // 0.05 m linecast tolerance) rather than inventing a second number for the same floor lip.
        //
        // The order is what matters: the AIM POINT is sampled first, so when it clears, aim and
        // sight name the same point and the round that follows travels the line this test proved.
        // The torso and shin samples are the fallback: a contact whose chest is behind a rock
        // is still seen and still tracked, but the rounds fired at it may land on the rock, which is
        // what BlacksiteRepositionReason.NoEffect exists to notice. Each sample keeps the
        // "the first thing hit must be this enemy" rule, so this is the real target volume and not a
        // widened radius.
        internal const float EnemyTorsoSampleHeight = 1.1f;

        // The pace the last executed order declared (ExecuteSquadOrderCore). Host-only,
        // like every speed decision; it reaches peers through the role speed it resolves to.
        private BlacksiteOrderPace _orderPace;

        // The point this member last PROVED sight to, or Vector3.zero when it proved
        // none. Written by HasCombatLineOfSight itself so the combat trace can print sightPoint=
        // beside aimPoint= without casting a second ray on a think that is only being logged. When
        // the two differ, the member can see the contact but not through the line it is shooting
        // down.
        internal Vector3 LastCombatSightPoint { get; private set; }

        private static bool IsServerAuthority()
        {
            return RoundManager.Instance != null && RoundManager.Instance.IsServer;
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }
    }
}
