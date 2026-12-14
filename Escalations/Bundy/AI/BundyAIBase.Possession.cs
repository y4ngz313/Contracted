using System;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Modules.Possession;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Y4NGZCompany.Escalations.Bundy.AI;

public abstract partial class BundyAIBase
{
    private const byte HudFlagPortalSearching = 1 << 0;
    private const byte HudFlagSprintActive = 1 << 1;
    private const byte HudFlagJumpActive = 1 << 2;
    private const byte HudFlagPullStartActive = 1 << 3;
    private const byte HudFlagDoorSawActive = 1 << 4;
    private const byte HudFlagAllowLethal = 1 << 5;
    private const byte HudFlagActionLocked = 1 << 6;

    private const float PossessedNavLookAheadMeters = 4.5f;
    private const float PossessedNavRepathMinIntervalSeconds = 0.06f;
    private const float PossessedNavRepathMinDeltaSqr = 0.09f;
    private const float PossessedPoseSyncIntervalSeconds = 0.08f;
    private const float PossessedFastPoseSyncIntervalSeconds = 0.04f;
    private const float PossessedOutsideReconcileIntervalSeconds = 0.5f;
    private const float PossessedIdleDeceleration = 28f;
    private const float PossessedJumpWallProbeHeight = 0.95f;
    private const float PossessedJumpCeilingProbeHeight = 2.6f;
    private const float PossessedJumpRadius = 0.36f;

    private static readonly Collider[] s_possessedDoorHits = new Collider[64];
    private static readonly RaycastHit[] s_possessedCastHits = new RaycastHit[16];

    // Server-authoritative possession state.
    private bool _isAfterlifePossessed;
    private ulong _possessedEnemyNetId;
    private bool _possessedAllowLethal = true;
    private bool _activeActionSuppressDamage;
    private bool _possessedSprintHeld;
    private bool _hasPossessedWishDir;
    private Vector3 _possessedWishDir;
    private float _possessedLatestLookYaw;
    private bool _hasPossessedSteeredDest;
    private Vector3 _possessedLastSteeredDest;
    private float _nextPossessedNavRepathAt;
    private float _nextPossessedPoseSyncAt;
    private float _possessedLastSyncedYaw;
    private float _nextPossessedOutsideReconcileAt;

    // Ghost-initiated portal state (server).
    private float _possessedPortalCooldownUntil = float.NegativeInfinity;
    private bool _possessedPortalSearchActive;
    private PlayerControllerB _possessedPortalSearchTarget;
    private float _possessedPortalSearchStartedAt;
    private float _possessedPortalSearchCpuSpentMs;
    private bool _possessedPortalSearchInitialOutside;
    private PlayerControllerB _possessedPortalTarget;
    private bool _hasPossessedPortalPrecomputedRing;
    private bool _possessedPortalPrecomputedOutside;
    private BundyPortalRing _possessedPortalPrecomputedRing;

    // Ghost-initiated sprint-charge state (server).
    private bool _possessedSprintActive;
    private PlayerControllerB _possessedSprintTarget;
    private Vector3 _possessedSprintDirection;
    private float _possessedSprintStartedAt;
    private Vector3 _possessedSprintStallAnchor;
    private float _possessedSprintStallSince = -1f;
    private float _possessedSprintCooldownUntil = float.NegativeInfinity;

    // Ghost-initiated ballistic jump state (server; finishes landing even after [Q] release).
    private bool _possessedJumpActive;
    private float _possessedJumpStartedAt;
    private Vector3 _possessedJumpSafeOrigin;
    private Vector3 _possessedJumpPosition;
    private Vector3 _possessedJumpVelocity;
    private int _possessedJumpAreaMask = NavMesh.AllAreas;
    private float _possessedJumpCooldownUntil = float.NegativeInfinity;

    // Client-replicated HUD & camera snap state (written by RPC / portal apply on every peer).
    private bool _hasAfterlifeClientLease;
    private bool _possessedPortalCameraSnapPending;
    private bool _hudStateSynced;
    private float _hudPortalCooldownUntil;
    private float _hudSprintCooldownUntil;
    private byte _hudFlags;
    private byte _lastPublishedHudFlags = byte.MaxValue;
    private BundyPossessionStatusCode _hudStatusCode;
    private float _hudStatusUntil;

    // Cached formatted HUD tips to avoid per-frame string allocations.
    private readonly string[] _hudCachedTips = new string[8];
    private bool _hudCacheValid;
    private int _hudCachedCount;
    private int _hudCachedMask;
    private string _hudCachedPrimaryKey;
    private string _hudCachedSecondaryKey;
    private string _hudCachedSpecialKey;
    private string _hudCachedJumpKey;
    private string _hudCachedFreeLookKey;
    private string _hudCachedLeaveKey;
    private BundyPossessionPrimaryContext _hudCachedPrimaryContext;
    private bool _hudCachedPrimaryReady;
    private int _hudCachedPortalSecs;
    private bool _hudCachedPortalActive;
    private bool _hudCachedPortalSearching;
    private int _hudCachedSprintSecs;
    private bool _hudCachedSprintActive;
    private bool _hudCachedJumpReady;
    private string _hudCachedStatusMessage;

    internal bool IsAfterlifePossessed => _isAfterlifePossessed;

    internal bool IsPossessedJumpActive => _possessedJumpActive;

    internal bool IsAllowBossPossessionEnabled
    {
        get
        {
            if (UseSyncedHostConfig)
                return _syncedHostConfig.Value.AllowBossPossession;
            return BundyPlugin.ModConfig?.AllowBossPossession?.Value ?? true;
        }
    }

    internal bool CanBePossessedByAfterlife() =>
        BundyPossessionPolicy.CanPossess(IsAllowBossPossessionEnabled, isEnemyDead, _rigCaptured);

    internal bool ShouldSuspendOffNavMeshReleaseForPossession() =>
        BundyPossessionPolicy.ShouldSuspendOffNavMeshRelease(
            portalActive: PortalSequenceActive,
            dropJumpActive: IsDropJumpActive(),
            possessedJumpActive: _possessedJumpActive,
            finisherActive: IsFinisherActionOrPairedActive(),
            doorSawActive: IsDoorSawActiveOrApproach());

    internal bool ShouldSuspendSpecialAnimationReleaseForPossession() =>
        BundyPossessionPolicy.ShouldSuspendSpecialAnimationRelease(
            finisherActive: IsFinisherActionOrPairedActive(),
            portalActive: PortalSequenceActive,
            doorSawActive: IsDoorSawActiveOrApproach(),
            pullStartActive: _actionKind == ActionKind.PullStart);

    internal bool ShouldDeferAgentRestoreOnPossessionRelease() =>
        BundyPossessionPolicy.ShouldDeferAgentRestoreOnRelease(
            finisherActive: IsFinisherActionOrPairedActive(),
            portalActive: PortalSequenceActive,
            doorSawActive: IsDoorSawActiveOrApproach(),
            dropJumpActive: IsDropJumpActive(),
            possessedJumpActive: _possessedJumpActive,
            pullStartActive: _actionKind == ActionKind.PullStart,
            basicAttackActive: _actionKind == ActionKind.Attack,
            staggerOrKnockdownActive: _actionKind == ActionKind.Stagger || _staggerKnockdownActive || _stunHoldActive,
            possessedSprintActive: _possessedSprintActive);

    private bool IsFinisherActionOrPairedActive() =>
        _actionKind == ActionKind.Finisher || _pairedActionRootLockActive || _finisherLungeActive;

    private bool IsDoorSawActiveOrApproach() =>
        _actionKind == ActionKind.DoorSaw || (_doorOpener != null && _doorOpener.IsDoorSawActive);

    internal void MarkPossessedPortalCameraSnap()
    {
        if (_isAfterlifePossessed || _hasAfterlifeClientLease)
            _possessedPortalCameraSnapPending = true;
    }

    internal bool TryGetPossessedCameraOverride(
        out float pivotX,
        out float pivotY,
        out float pivotZ,
        out float pivotHeightOffset,
        out float desiredDistance,
        out bool snapImmediate)
    {
        if (!_possessedPortalCameraSnapPending)
        {
            pivotX = 0f;
            pivotY = 0f;
            pivotZ = 0f;
            pivotHeightOffset = 0f;
            desiredDistance = 0f;
            snapImmediate = false;
            return false;
        }

        _possessedPortalCameraSnapPending = false;
        Vector3 pos = transform.position;
        pivotX = pos.x;
        pivotY = pos.y;
        pivotZ = pos.z;
        pivotHeightOffset = BundyPossessionPolicy.DefaultPivotHeight;
        desiredDistance = 0f;
        snapImmediate = true;
        return true;
    }

    internal void OnAfterlifeClientLeaseChanged(bool active)
    {
        _hasAfterlifeClientLease = active;
        _possessedPortalCameraSnapPending = false;
        if (!active)
        {
            _hudStateSynced = false;
            _hudStatusCode = BundyPossessionStatusCode.None;
            _hudStatusUntil = 0f;
            _hudCacheValid = false;
        }
    }

    internal void OnAfterlifePossessionStart(ulong enemyNetId, float serverNow)
    {
        _isAfterlifePossessed = true;
        _possessedEnemyNetId = enemyNetId;
        _possessedAllowLethal = true;
        _possessedSprintHeld = false;
        _hasPossessedWishDir = false;
        _possessedWishDir = Vector3.zero;
        _possessedLatestLookYaw = transform.eulerAngles.y;
        _hasPossessedSteeredDest = false;
        _nextPossessedNavRepathAt = 0f;
        _nextPossessedPoseSyncAt = 0f;
        _possessedLastSyncedYaw = transform.eulerAngles.y;
        _nextPossessedOutsideReconcileAt = serverNow + PossessedOutsideReconcileIntervalSeconds;
        _possessedPortalSearchActive = false;
        _possessedPortalSearchTarget = null;
        _possessedSprintActive = false;
        _possessedSprintTarget = null;
        _possessedSprintStallSince = -1f;
        _lastPublishedHudFlags = byte.MaxValue;
        _hudStatusCode = BundyPossessionStatusCode.None;
        _hudStatusUntil = 0f;
        _hudCacheValid = false;

        // Clear autonomous AI pursuit/search/siege/watchdog state without disrupting an active paired finisher, portal, or door saw.
        if (_sprintPhase == SprintPhase.Running)
            EndSprint("afterlife possession start");
        if (_actionKind == ActionKind.Finisher && _finisherLungeActive && !_activeFinisherVictimPaired)
            CompleteAction("afterlife possession start");
        StopPursuitSearchIfActive();
        EndTurnClipRootSync();
        _doorOpener?.CancelAutonomousSwitchTaskForPossession();
        ExitBatterySabotageRoute("afterlife possession start");
        ExitStrangerShipSiegeFallback("afterlife possession start");
        ClearBlockedEntranceFallback();
        ClearPendingSmartEntranceThreshold();
        CancelStuckRecoverySearch();

        if (_sawStalled && !PortalSequenceActive && !_portalPullStartOwed)
            EndSawStall("afterlife possession start");
        MaintainPossessedChainsawEngine();

        if (!IsPossessedMovementLocked() && agent != null && agent.enabled && agent.isOnNavMesh)
        {
            agent.ResetPath();
            agent.isStopped = true;
            agent.stoppingDistance = 0.05f;
            agent.autoBraking = false;
        }

        PublishPossessionHudStateServer(force: true);
        LogInfo(BundyLogCategory.Core, 0, $"[BundyPossession] start netId={enemyNetId} pos={FormatVector(transform.position)}");
    }

    internal void OnAfterlifePossessionEnd()
    {
        bool wasPossessed = _isAfterlifePossessed;
        _isAfterlifePossessed = false;
        _possessedEnemyNetId = 0UL;
        _possessedAllowLethal = true;
        _possessedSprintHeld = false;
        _hasPossessedWishDir = false;
        _possessedWishDir = Vector3.zero;
        _hasPossessedSteeredDest = false;
        _hudStatusCode = BundyPossessionStatusCode.None;
        _hudStatusUntil = 0f;
        _hudCacheValid = false;
        CancelPossessedPortalSearch();

        if (_possessedSprintActive)
        {
            _possessedSprintActive = false;
            _possessedSprintTarget = null;
            _possessedSprintStallSince = -1f;
            if (_sprintPhase == SprintPhase.Running)
                EndSprint("afterlife possession released");
        }

        // Only touch the NavMeshAgent when no ongoing finisher/portal/door-saw/jump/attack owns it.
        if (!ShouldDeferAgentRestoreOnPossessionRelease() && agent != null && agent.enabled)
        {
            agent.stoppingDistance = StopDistance;
            agent.autoBraking = true;
            agent.angularSpeed = AgentAngularSpeedDegrees;
            agent.acceleration = Mathf.Max(agent.acceleration, AgentAcceleration);
            if (!UsesManualTargetFacing)
                agent.updateRotation = !ManualPursuitControlsAgentRotation;
            if (agent.isOnNavMesh)
            {
                agent.ResetPath();
                agent.isStopped = false;
            }
            ResetMovementProgressTracker();
            ResetDirectionalLocomotionSmoothing();
        }

        if (wasPossessed)
            LogInfo(BundyLogCategory.Core, 0, $"[BundyPossession] end deferRestore={ShouldDeferAgentRestoreOnPossessionRelease()} action={_actionKind} portal={PortalSequenceActive} jump={_possessedJumpActive}");
    }

    private void ResetPossessionStateOnTeardown()
    {
        _isAfterlifePossessed = false;
        _hasAfterlifeClientLease = false;
        _possessedPortalCameraSnapPending = false;
        _possessedEnemyNetId = 0UL;
        _activeActionSuppressDamage = false;
        _possessedPortalSearchActive = false;
        _possessedPortalSearchTarget = null;
        _possessedPortalTarget = null;
        _hasPossessedPortalPrecomputedRing = false;
        _possessedPortalPrecomputedOutside = false;
        _possessedSprintActive = false;
        _possessedSprintTarget = null;
        if (_possessedJumpActive)
        {
            _possessedJumpActive = false;
            SetFallingAnimatorFlag(false);
        }
        _possessedPortalCameraSnapPending = false;
        _hudStateSynced = false;
        _hudStatusCode = BundyPossessionStatusCode.None;
        _hudStatusUntil = 0f;
        _hudCacheValid = false;
    }

    internal void OnAfterlifePossessionTick(
        float moveX,
        float moveY,
        float lookYaw,
        float lookPitch,
        int inputFlags,
        bool allowLethal,
        float serverNow,
        float dt)
    {
        if (!IsServer || !IsOwner || isEnemyDead || !_isAfterlifePossessed || dt <= 0f)
            return;

        if (!IsAllowBossPossessionEnabled || _rigCaptured)
        {
            ExternalPossessionRegistry.RequestRelease(_possessedEnemyNetId);
            return;
        }

        _possessedAllowLethal = allowLethal;
        _possessedLatestLookYaw = lookYaw;

        var flags = (ExternalPossessionInputFlags)inputFlags;
        bool sprintHeld = (flags & ExternalPossessionInputFlags.Sprint) != 0;
        bool primaryPressed = (flags & ExternalPossessionInputFlags.PrimaryAttack) != 0;
        bool secondaryPressed = (flags & ExternalPossessionInputFlags.SecondaryAbility) != 0;
        bool specialPressed = (flags & ExternalPossessionInputFlags.SpecialAbility) != 0;
        bool jumpPressed = (flags & ExternalPossessionInputFlags.Jump) != 0;

        _possessedSprintHeld = sprintHeld;
        _hasPossessedWishDir = ComputePossessedWorldMoveDirection(moveX, moveY, lookYaw, out _possessedWishDir);
        Vector3 lookForward = ComputePlanarLookForward(lookYaw);

        // Edge-triggered abilities.
        if (primaryPressed)
            HandlePossessedPrimaryPressed(lookForward, allowLethal);

        if (secondaryPressed)
            HandlePossessedPortalPressed();

        if (specialPressed)
            HandlePossessedSprintPressed(lookForward);

        if (jumpPressed)
            HandlePossessedJumpPressed(sprintHeld);

        // Ongoing sprint-charge autonomous steering & arrival/stall checks.
        if (_possessedSprintActive)
            TickPossessedSprint(dt);

        // Player WASD steering when movement is not owned by an active action/portal/jump/sprint/door-saw.
        if (!IsPossessedMovementLocked())
        {
            if (_hasPossessedWishDir)
                SteerPossessedAgent(_possessedWishDir, sprintHeld, serverNow);
            else
                StopPossessedAgentSmoothly(dt);
        }
        else if (IsDoorSawActiveOrApproach() && !IsDoorSawRunning && agent != null && agent.enabled && agent.isOnNavMesh)
        {
            agent.speed = RunSpeed;
            agent.angularSpeed = AgentAngularSpeedDegrees;
            agent.acceleration = Mathf.Max(agent.acceleration, AgentAcceleration);
            agent.updateRotation = true;
        }

        if (serverNow >= _nextPossessedOutsideReconcileAt && !PortalSequenceActive && !_possessedJumpActive && !IsDropJumpActive())
        {
            _nextPossessedOutsideReconcileAt = serverNow + PossessedOutsideReconcileIntervalSeconds;
            ReconcileOutsideStateWithPhysicalPosition();
        }

        if (!IsPortalBodyHidden)
        {
            bool fastSync = _possessedJumpActive || PortalSequenceActive || _possessedSprintActive || _lungeActive;
            SyncPossessionPoseToClients(serverNow, fastSync ? PossessedFastPoseSyncIntervalSeconds : PossessedPoseSyncIntervalSeconds);
        }
        PublishPossessionHudStateServer(force: false);
    }

    internal void OnAfterlifeLateUpdate()
    {
        // Reserved hook; Bundy's LateUpdate / root-lock already executes through BundyAIBase.
    }

    /// <summary>
    /// Owner-side per-frame Update replacement while possessed: keeps actions, hitboxes, saw engine,
    /// directional locomotion visuals, portal search, sprint wind-down, and audio ticking while
    /// suppressing autonomous pursuit, facing, perception, and stuck watchdogs.
    /// </summary>
    private void UpdatePossessedOwnerFrame()
    {
        if (_portalPullStartOwed
            && !isEnemyDead
            && !_rigCaptured
            && !PortalSequenceActive
            && !IsActionLocked()
            && !_possessedJumpActive
            && !IsDropJumpActive()
            && !_stunHoldActive
            && !_staggerKnockdownActive
            && !IsDoorSawActiveOrApproach()
            && _sprintPhase == SprintPhase.None)
        {
            if (!UsesPullStart)
                _portalPullStartOwed = false;
            else if (BeginPullStart(null))
                PublishPossessionHudStateServer(force: true);
        }

        MaintainPossessedChainsawEngine();
        AdvancePossessedPortalSearchIfActive();
        UpdatePossessedSprintWindDown();
        MaintainPossessedActiveActionMovement();
        UpdateLungeLayerWeight();
        UpdateAttackPhase();
        ClampMovementAgainstWorldGeometry();
        UpdatePossessedLocomotionVisuals();
        UpdateDialoguePlayback();
        UpdateMovementLoopAudioState();
    }

    private void MaintainPossessedChainsawEngine()
    {
        if (!IsServer || isEnemyDead || !UsesFiniteMovementLoopAudioWindow)
            return;

        if (PortalSequenceActive || _portalPullStartOwed || _actionKind == ActionKind.PullStart)
            return;

        if (_sawStalled)
            EndSawStall("possession keepalive");

        if (!IsMovementLoopAudioWindowReady())
        {
            TryStartMovementLoopAudioWindow("possession keepalive");
            SetChainsawPropSpinActive(true, "possession keepalive");
            return;
        }

        if (_movementLoopAudioReadyUntil < Time.time + 15f)
            _movementLoopAudioReadyUntil = Time.time + Mathf.Max(15f, MovementLoopAudioWindowFallbackSeconds);
    }

    private void MaintainPossessedActiveActionMovement()
    {
        if (_actionKind == ActionKind.DoorSaw)
        {
            HoldAgentWithoutReset();
            FaceActionPoint(_doorSawFacePoint);
            return;
        }

        if (_actionKind == ActionKind.Finisher && _activeFinisherVictimPaired)
        {
            HoldAgentWithoutReset();
            return;
        }

        if (_actionKind == ActionKind.Attack)
        {
            if (LungeAimActive)
                MaintainCommittedLungeFacing();

            if (!_actionImpactResolved && _activeBasicVictim != null && IsLivingPlayer(_activeBasicVictim))
                DriveActionApproach(_activeBasicVictim);
            else if (_actionImpactResolved)
                HoldAgentWithoutReset();
        }
    }

    private void UpdatePossessedLocomotionVisuals()
    {
        if (IsActionLocked())
        {
            if (_actionKind == ActionKind.Attack)
            {
                UpdateLocomotionSpeedMultiplier(_lungeActive, _lungeActive);
                UpdateDirectionalLocomotion();
            }
            else
            {
                UpdateLocomotionSpeedMultiplier(false, false);
                SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
            }
            return;
        }

        if (_sprintPhase != SprintPhase.None)
        {
            ApplyGaitSpeed(running: true);
            UpdateLocomotionSpeedMultiplier(true, true);
            SetMotionStateIfChanged(BundyAnimatorParams.MotionRun);
            UpdateDirectionalLocomotion();
            return;
        }

        float planarSpeed = 0f;
        bool hasIntent = false;
        if (agent != null && agent.enabled && agent.isOnNavMesh)
        {
            Vector3 v = agent.velocity;
            planarSpeed = new Vector3(v.x, 0f, v.z).magnitude;
            hasIntent = _hasPossessedWishDir
                || (!agent.isStopped && agent.hasPath && agent.remainingDistance > 0.15f);
        }

        bool moving = planarSpeed > DirectionalMoveDeadband || hasIntent;
        bool running = _possessedSprintHeld || planarSpeed >= Mathf.Max(WalkSpeed + 0.35f, RunSpeed * 0.65f);

        UpdateLocomotionSpeedMultiplier(moving, running);
        SetMotionStateIfChanged(moving
            ? (running ? BundyAnimatorParams.MotionRun : BundyAnimatorParams.MotionWalk)
            : BundyAnimatorParams.MotionIdle);
        UpdateDirectionalLocomotion();
    }

    private bool IsPossessedMovementLocked() =>
        IsActionLocked()
        || PortalSequenceActive
        || IsDropJumpActive()
        || _possessedJumpActive
        || BundyPossessionPolicy.IsSprintSteeringLocked(_possessedSprintActive, _sprintPhase == SprintPhase.Running)
        || IsDoorSawActiveOrApproach()
        || _stunHoldActive
        || _staggerKnockdownActive
        || _turnClipRootLockActive;

    // ---- Movement & Pose Sync ---------------------------------------------------------------------

    private static bool ComputePossessedWorldMoveDirection(float moveX, float moveY, float lookYaw, out Vector3 worldDir)
    {
        var localWish = new Vector3(moveX, 0f, moveY);
        float sqrMag = localWish.sqrMagnitude;
        if (sqrMag <= 0.002f)
        {
            worldDir = Vector3.zero;
            return false;
        }

        if (sqrMag > 1f)
            localWish /= Mathf.Sqrt(sqrMag);

        Vector3 world = Quaternion.Euler(0f, lookYaw, 0f) * localWish;
        world.y = 0f;
        if (world.sqrMagnitude <= 0.0001f)
        {
            worldDir = Vector3.zero;
            return false;
        }

        worldDir = world.normalized;
        return true;
    }

    private static Vector3 ComputePlanarLookForward(float lookYaw)
    {
        Vector3 forward = Quaternion.Euler(0f, lookYaw, 0f) * Vector3.forward;
        forward.y = 0f;
        return forward.sqrMagnitude > 0.0001f ? forward.normalized : Vector3.forward;
    }

    private void SteerPossessedAgent(Vector3 worldMoveDir, bool sprintHeld, float serverNow)
    {
        if (agent == null || !agent.enabled || !agent.isOnNavMesh || agent.isOnOffMeshLink)
            return;

        agent.speed = sprintHeld ? RunSpeed : WalkSpeed;
        agent.angularSpeed = AgentAngularSpeedDegrees;
        agent.acceleration = Mathf.Max(agent.acceleration, AgentAcceleration);
        agent.stoppingDistance = 0.05f;
        agent.autoBraking = false;
        agent.updateRotation = true;
        agent.isStopped = false;

        int areaMask = agent.areaMask != 0 ? agent.areaMask : NavMesh.AllAreas;
        Vector3 origin = transform.position;
        float verticalVelocity = agent.velocity.y;
        float lookAhead = Mathf.Abs(verticalVelocity) > 0.35f
            ? Mathf.Min(PossessedNavLookAheadMeters, 2.5f)
            : PossessedNavLookAheadMeters;
        float verticalOffset = Mathf.Abs(verticalVelocity) > 0.35f
            ? Mathf.Clamp(verticalVelocity * 0.4f, -1.5f, 1.5f)
            : 0f;
        Vector3 target = ResolvePossessedAheadNavMeshTarget(origin, worldMoveDir, lookAhead, verticalOffset, areaMask, allowWallSlide: true);

        bool shouldRepath = !agent.hasPath
            || !_hasPossessedSteeredDest
            || (target - _possessedLastSteeredDest).sqrMagnitude >= PossessedNavRepathMinDeltaSqr
            || serverNow >= _nextPossessedNavRepathAt;

        if (shouldRepath)
        {
            agent.SetDestination(target);
            _possessedLastSteeredDest = target;
            _hasPossessedSteeredDest = true;
            _nextPossessedNavRepathAt = serverNow + PossessedNavRepathMinIntervalSeconds;
            HoldLocomotionIntent(0.2f);
        }
    }

    private void StopPossessedAgentSmoothly(float dt)
    {
        if (agent == null || !agent.enabled || !agent.isOnNavMesh || agent.isOnOffMeshLink)
            return;

        agent.isStopped = true;
        if (agent.hasPath)
            agent.ResetPath();
        _hasPossessedSteeredDest = false;
        agent.velocity = Vector3.MoveTowards(agent.velocity, Vector3.zero, PossessedIdleDeceleration * dt);
    }

    private static Vector3 ResolvePossessedAheadNavMeshTarget(
        Vector3 origin,
        Vector3 worldMoveDir,
        float lookAheadMeters,
        float verticalOffset,
        int areaMask,
        bool allowWallSlide)
    {
        Vector3 candidate = origin + worldMoveDir * lookAheadMeters + Vector3.up * verticalOffset;
        bool blocked = NavMesh.Raycast(origin, candidate, out NavMeshHit rayHit, areaMask);
        if (!blocked)
            return candidate;

        if (rayHit.distance >= 0.75f)
            return rayHit.position;

        if (allowWallSlide)
        {
            if (NavMesh.SamplePosition(origin + worldMoveDir * 2.5f + Vector3.up * verticalOffset, out NavMeshHit sampleHit, 2.0f, areaMask))
            {
                Vector3 sampleDelta = sampleHit.position - rayHit.position;
                sampleDelta.y = 0f;
                if (Vector3.Dot(sampleDelta, worldMoveDir) > 0.5f)
                    return sampleHit.position;
            }

            Vector3 slide = Vector3.ProjectOnPlane(worldMoveDir, rayHit.normal);
            slide.y = 0f;
            if (slide.sqrMagnitude > 0.05f)
            {
                Vector3 slideCandidate = origin + slide.normalized * 2.5f;
                bool slideBlocked = NavMesh.Raycast(origin, slideCandidate, out NavMeshHit slideHit, areaMask);
                if (!slideBlocked)
                    return slideCandidate;
                if (slideHit.distance >= 0.5f)
                    return slideHit.position;
            }
        }

        return rayHit.position;
    }

    private void SyncPossessionPoseToClients(float serverNow, float intervalSeconds)
    {
        if (!IsOwner || serverNow < _nextPossessedPoseSyncAt)
            return;

        _nextPossessedPoseSyncAt = serverNow + intervalSeconds;
        SyncPossessionPoseImmediate();
    }

    private void SyncPossessionPoseImmediate()
    {
        if (!IsOwner)
            return;

        float savedThresh = updatePositionThreshold;
        updatePositionThreshold = 0.02f;
        try
        {
            SyncPositionToClients();
        }
        finally
        {
            updatePositionThreshold = savedThresh;
        }

        float yaw = transform.eulerAngles.y;
        if (Mathf.Abs(Mathf.DeltaAngle(_possessedLastSyncedYaw, yaw)) >= 2.5f)
        {
            _possessedLastSyncedYaw = yaw;
            if (IsServer && IsSpawned)
                UpdateEnemyRotationClientRpc((short)Mathf.RoundToInt(yaw));
        }
    }

    // ---- [LMB] Primary Attack: Auto-Finisher > Door Saw/Open > 40-dmg Slash -----------------------

    private void HandlePossessedPrimaryPressed(Vector3 lookForward, bool allowLethal)
    {
        // A running sprint converts straight into the arrival chainsaw slash on [LMB].
        if (_possessedSprintActive && _sprintPhase == SprintPhase.Running && !IsActionLocked())
        {
            PlayerControllerB fallbackTarget = IsLivingPlayer(_possessedSprintTarget) && _possessedSprintTarget.isInsideFactory != isOutside
                ? _possessedSprintTarget
                : null;
            PlayerControllerB sprintVictim = FindFrontBasicSlashTarget(lookForward) ?? fallbackTarget;
            if (sprintVictim != null && Vector3.Distance(transform.position, sprintVictim.transform.position) > GetBasicAttackStartRange(BasicAttackRange))
                sprintVictim = null;
            TriggerPossessedSprintArrivalSlash(sprintVictim, lookForward);
            return;
        }

        bool canAct = !isEnemyDead
            && !_rigCaptured
            && !IsActionLocked()
            && !PortalSequenceActive
            && !IsDropJumpActive()
            && !_possessedJumpActive
            && !_stunHoldActive
            && !_staggerKnockdownActive
            && !IsDoorSawActiveOrApproach()
            && !_portalPullStartOwed
            && _sprintPhase == SprintPhase.None;

        if (!canAct)
            return;

        PlayerControllerB finisherVictim = FindFrontFinisherCandidate(lookForward, out bool finisherVictimEligible);
        bool interactionsAvailable = FinishersEnabled;
        bool finisherClearancePassed = false;

        if (allowLethal && finisherVictim != null && finisherVictimEligible && interactionsAvailable)
        {
            // Face the victim and force a fresh clearance sample immediately before BeginFinisher
            // so SelectClearChainsawFinisherBodyIndex reads this exact frame's generation and mask.
            FaceActionTarget(finisherVictim, float.PositiveInfinity);
            _finisherClearanceCheckedAt = float.NegativeInfinity;
            finisherClearancePassed = HasChainsawFinisherClearance(finisherVictim);
        }

        DoorLock frontDoor = FindFrontClosedDoor(lookForward);
        bool hasClosedDoor = frontDoor != null;
        bool doorLocked = hasClosedDoor && frontDoor.isLocked;
        bool doorSawAvailable = hasClosedDoor && doorLocked && frontDoor.doorTrigger != null && _doorOpener != null && IsFreeForDoorSaw();
        bool basicAttackReady = Time.time >= _nextAttackAllowedAt && BasicActionsEnabled;

        BundyPossessionPrimaryAction action = BundyPossessionPolicy.ResolvePrimaryAction(
            canAct: canAct,
            allowLethal: allowLethal,
            hasFrontVictimInFinisherRange: finisherVictim != null,
            victimFinisherEligible: finisherVictimEligible,
            interactionsAvailable: interactionsAvailable,
            finisherClearancePassed: finisherClearancePassed,
            hasFrontClosedDoor: hasClosedDoor,
            doorIsLocked: doorLocked,
            doorSawAvailable: doorSawAvailable,
            basicAttackReady: basicAttackReady,
            out bool finisherCrampedFallback);

        if (finisherCrampedFallback)
            PublishPossessionHudStateServer(BundyPossessionStatusCode.FinisherBlockedCramped, force: true);

        switch (action)
        {
            case BundyPossessionPrimaryAction.Finisher:
                if (finisherVictim != null)
                {
                    if (_forcedCriticalPlayerIndex >= 0 && _forcedCriticalPlayerIndex != GetPlayerIndex(finisherVictim))
                        ReleaseForcedCriticalFinisherWindow("possessed finisher on another victim");
                    // Call HasChainsawFinisherClearance immediately before BeginFinisher to guarantee mask freshness.
                    _finisherClearanceCheckedAt = float.NegativeInfinity;
                    if (HasChainsawFinisherClearance(finisherVictim))
                    {
                        CancelPossessedPortalSearch();
                        LogInfo(BundyLogCategory.Combat, 0, $"[BundyPossession] Auto-Finisher triggered on {PlayerLabel(finisherVictim)} (hp={finisherVictim.health}, crit={finisherVictim.criticallyInjured}).");
                        BeginFinisher(finisherVictim);
                        PublishPossessionHudStateServer(force: true);
                        return;
                    }
                    PublishPossessionHudStateServer(BundyPossessionStatusCode.FinisherBlockedCramped, force: true);
                    if (basicAttackReady)
                    {
                        CancelPossessedPortalSearch();
                        BeginPossessedBasicSlash(finisherVictim, lookForward);
                    }
                }
                break;

            case BundyPossessionPrimaryAction.SawLockedDoor:
                if (_doorOpener != null && frontDoor != null)
                {
                    CancelPossessedPortalSearch();
                    if (_doorOpener.TryBeginPossessedDoorSaw(frontDoor))
                    {
                        LogInfo(BundyLogCategory.Core, 0, $"[BundyPossession] Door saw triggered on locked door '{frontDoor.gameObject.name}'.");
                        PublishPossessionHudStateServer(force: true);
                    }
                }
                break;

            case BundyPossessionPrimaryAction.OpenUnlockedDoor:
                if (_doorOpener != null && frontDoor != null)
                {
                    CancelPossessedPortalSearch();
                    if (_doorOpener.TryOpenDoorDirect(frontDoor))
                        LogInfo(BundyLogCategory.Core, 0, $"[BundyPossession] Opened unlocked door '{frontDoor.gameObject.name}'.");
                }
                break;

            case BundyPossessionPrimaryAction.BasicSlash:
                CancelPossessedPortalSearch();
                PlayerControllerB slashTarget = finisherVictim ?? FindFrontBasicSlashTarget(lookForward);
                BeginPossessedBasicSlash(slashTarget, lookForward);
                break;
        }
    }

    private void BeginPossessedBasicSlash(PlayerControllerB victim, Vector3 lookForward)
    {
        MaintainPossessedChainsawEngine();
        if (victim != null)
            FaceActionTarget(victim, float.PositiveInfinity);
        else
            FaceActionDirection(lookForward, float.PositiveInfinity);

        BeginBasicAttack(victim, ComboAttackKind.None);
        _activeActionSuppressDamage = !_possessedAllowLethal;
        if (victim == null)
        {
            _lungeActive = false;
            ClearLungeAim();
            HoldAgentWithoutReset();
        }
        PublishPossessionHudStateServer(force: true);
    }

    private bool IsPlayerInForcedCriticalWindow(PlayerControllerB player)
    {
        if (player == null)
            return false;

        int playerIndex = GetPlayerIndex(player);
        if (playerIndex < 0)
            return false;

        if (IsServer)
            return _forcedCriticalPlayerIndex == playerIndex && Time.timeAsDouble < _forcedCriticalExpiresAt;

        return _localForcedCriticalPlayerIndex == playerIndex && Time.timeAsDouble < _localForcedCriticalExpiresAt;
    }

    private PlayerControllerB FindFrontFinisherCandidate(Vector3 forward, out bool victimEligible)
    {
        victimEligible = false;
        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null || players.Length == 0)
            return null;

        Vector3 flatForward = forward;
        flatForward.y = 0f;
        if (flatForward.sqrMagnitude < 0.0001f)
            flatForward = transform.forward;
        flatForward.y = 0f;
        if (flatForward.sqrMagnitude < 0.0001f)
            flatForward = Vector3.forward;
        flatForward.Normalize();

        PlayerControllerB bestEligible = null;
        float bestEligibleDist = float.PositiveInfinity;
        PlayerControllerB bestAny = null;
        float bestAnyDist = float.PositiveInfinity;

        for (int i = 0; i < players.Length; i++)
        {
            PlayerControllerB candidate = players[i];
            if (!IsLivingPlayer(candidate) || candidate.isInsideFactory == isOutside)
                continue;
            if (IsFinisherVictimBusy(candidate))
                continue;
            if (Mathf.Abs(candidate.transform.position.y - transform.position.y) > 2.4f)
                continue;

            Vector3 delta = candidate.transform.position - transform.position;
            float dist = delta.magnitude;
            if (dist > BundyPossessionPolicy.FinisherMaxRangeMeters)
                continue;

            Vector3 planar = new Vector3(delta.x, 0f, delta.z);
            float planarMag = planar.magnitude;
            if (dist > BundyPossessionPolicy.FinisherPointBlankRangeMeters && planarMag > 0.01f)
            {
                float dot = Vector3.Dot(flatForward, planar / planarMag);
                if (dot < BundyPossessionPolicy.FinisherFrontMinDot)
                    continue;
            }

            if (!HasUnobstructedFinisherLine(candidate))
                continue;

            bool eligible = BundyPossessionPolicy.IsFinisherVictimEligible(
                IsPlayerInForcedCriticalWindow(candidate),
                candidate.health,
                candidate.criticallyInjured);

            if (eligible && dist < bestEligibleDist)
            {
                bestEligible = candidate;
                bestEligibleDist = dist;
            }
            else if (dist < bestAnyDist)
            {
                bestAny = candidate;
                bestAnyDist = dist;
            }
        }

        if (bestEligible != null)
        {
            victimEligible = true;
            return bestEligible;
        }

        return bestAny;
    }

    private static bool IsFinisherVictimBusy(PlayerControllerB candidate) =>
        candidate.inAnimationWithEnemy != null
        || candidate.inSpecialInteractAnimation
        || candidate.inVehicleAnimation
        || candidate.isClimbingLadder;

    private bool HasUnobstructedFinisherLine(PlayerControllerB candidate)
    {
        Vector3 start = transform.position + Vector3.up * 1.1f;
        Vector3 end = candidate.transform.position + Vector3.up * 1.1f;
        Vector3 delta = end - start;
        float dist = delta.magnitude;
        if (dist <= 0.15f)
            return true;

        int hitCount = Physics.RaycastNonAlloc(
            start,
            delta / dist,
            s_possessedCastHits,
            dist,
            GetWorldCollisionMask(),
            QueryTriggerInteraction.Ignore);

        for (int i = 0; i < hitCount; i++)
        {
            Collider col = s_possessedCastHits[i].collider;
            if (col != null && IsBundyMovementBlockingCollider(col))
                return false;
        }

        return true;
    }

    private bool TrySphereCastBlocking(
        Vector3 origin,
        float radius,
        Vector3 direction,
        float maxDistance,
        int mask,
        float minNormalY,
        out RaycastHit bestHit)
    {
        bestHit = default;
        int hitCount = Physics.SphereCastNonAlloc(
            origin,
            radius,
            direction,
            s_possessedCastHits,
            maxDistance,
            mask,
            QueryTriggerInteraction.Ignore);

        float bestDist = float.PositiveInfinity;
        bool found = false;
        for (int i = 0; i < hitCount; i++)
        {
            RaycastHit hit = s_possessedCastHits[i];
            if (hit.collider == null || !IsBundyMovementBlockingCollider(hit.collider))
                continue;
            if (hit.normal.y < minNormalY)
                continue;
            if (hit.distance < bestDist)
            {
                bestDist = hit.distance;
                bestHit = hit;
                found = true;
            }
        }

        return found;
    }

    private PlayerControllerB FindFrontBasicSlashTarget(Vector3 forward)
    {
        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null || players.Length == 0)
            return null;

        float maxRange = GetBasicAttackStartRange(BasicAttackRange);
        PlayerControllerB best = null;
        float bestDist = float.PositiveInfinity;

        for (int i = 0; i < players.Length; i++)
        {
            PlayerControllerB candidate = players[i];
            if (!IsLivingPlayer(candidate) || candidate.isInsideFactory == isOutside)
                continue;

            Vector3 delta = candidate.transform.position - transform.position;
            float dist = delta.magnitude;
            if (dist > maxRange)
                continue;

            Vector3 planar = new Vector3(delta.x, 0f, delta.z);
            float planarMag = planar.magnitude;
            if (dist > 1.6f && planarMag > 0.01f)
            {
                float dot = Vector3.Dot(forward, planar / planarMag);
                if (dot < 0.45f)
                    continue;
            }

            if (dist < bestDist)
            {
                best = candidate;
                bestDist = dist;
            }
        }

        return best;
    }

    private DoorLock FindFrontClosedDoor(Vector3 forward)
    {
        Vector3 flatForward = forward;
        flatForward.y = 0f;
        if (flatForward.sqrMagnitude < 0.0001f)
            flatForward = transform.forward;
        flatForward.y = 0f;
        if (flatForward.sqrMagnitude < 0.0001f)
            flatForward = Vector3.forward;
        flatForward.Normalize();

        Vector3 probeCenter = transform.position + Vector3.up * 1.0f + flatForward * 0.9f;
        int hitCount = Physics.OverlapSphereNonAlloc(probeCenter, 1.85f, s_possessedDoorHits, ~0, QueryTriggerInteraction.Collide);
        DoorLock best = null;
        float bestDist = float.PositiveInfinity;

        for (int i = 0; i < hitCount; i++)
        {
            Collider col = s_possessedDoorHits[i];
            s_possessedDoorHits[i] = null;
            if (col == null)
                continue;

            DoorLock door = col.GetComponentInParent<DoorLock>();
            if (door == null || BundyDoorOpener.DoorIsOpen(door))
                continue;
            if (Mathf.Abs(door.transform.position.y - transform.position.y) > 2.4f)
                continue;

            Vector3 doorPoint = col.bounds.ClosestPoint(transform.position + Vector3.up * 1.0f);
            float dist = BundyDoorOpener.HorizontalDistance(transform.position, doorPoint);
            if (dist > BundyPossessionPolicy.DoorInteractMaxRangeMeters)
                continue;

            Vector3 planar = doorPoint - transform.position;
            planar.y = 0f;
            float planarMag = planar.magnitude;
            if (dist > BundyPossessionPolicy.DoorPointBlankRangeMeters && planarMag > 0.01f)
            {
                float dot = Vector3.Dot(flatForward, planar / planarMag);
                if (dot < BundyPossessionPolicy.DoorInteractMinDot)
                    continue;
            }

            if (dist < bestDist)
            {
                best = door;
                bestDist = dist;
            }
        }

        return best;
    }

    // ---- [RMB] Secondary Ability: Cross-Level Fire Portal (25 s CD) -------------------------------

    private void HandlePossessedPortalPressed()
    {
        if (Time.time < _possessedPortalCooldownUntil)
            return;

        if (_possessedPortalSearchActive)
            return;

        bool busy = isEnemyDead
            || _rigCaptured
            || IsActionLocked()
            || PortalSequenceActive
            || IsDropJumpActive()
            || _possessedJumpActive
            || _possessedSprintActive
            || _sprintPhase != SprintPhase.None
            || _stunHoldActive
            || _staggerKnockdownActive
            || IsDoorSawActiveOrApproach()
            || !AgentReadyForMovement();

        if (busy)
        {
            PublishPossessionHudStateServer(BundyPossessionStatusCode.PortalBlockedBusy, force: true);
            return;
        }

        PlayerControllerB target = ResolvePossessedPortalTarget(out BundyPossessionPortalTargetVerdict verdict);
        if (verdict != BundyPossessionPortalTargetVerdict.Valid || target == null)
        {
            BundyPossessionStatusCode code = BundyPossessionPolicy.StatusCodeForPortalRefusal(verdict);
            PublishPossessionHudStateServer(code, force: true);
            LogInfo(BundyLogCategory.Core, 0, $"[BundyPossession] Portal refused without spending cooldown: verdict={verdict}.");
            return;
        }

        StartPossessedPortalSearch(target);
    }

    private PlayerControllerB ResolvePossessedPortalTarget(out BundyPossessionPortalTargetVerdict verdict)
    {
        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null || players.Length == 0)
        {
            verdict = BundyPossessionPortalTargetVerdict.NoLivingTarget;
            return null;
        }

        int count = players.Length;
        bool[] living = new bool[count];
        bool[] atShip = new bool[count];
        bool[] sheltered = new bool[count];
        float[] distances = new float[count];
        bool doorsClosed = StartOfRound.Instance != null && StartOfRound.Instance.hangarDoorsClosed;
        int assignedIndex = _strangerTargetingActive ? GetPlayerIndex(_strangerTarget) : -1;

        for (int i = 0; i < count; i++)
        {
            PlayerControllerB p = players[i];
            bool isAlive = IsLivingPlayer(p);
            living[i] = isAlive;
            bool inShip = isAlive && PlayerIsAtShip(p);
            atShip[i] = inShip;
            sheltered[i] = inShip && doorsClosed;
            distances[i] = isAlive ? Vector3.Distance(transform.position, p.transform.position) : float.PositiveInfinity;
        }

        int chosen = BundyPossessionPolicy.SelectPortalTargetIndex(
            _strangerTargetingActive,
            assignedIndex,
            living,
            atShip,
            sheltered,
            distances,
            out verdict);
        return chosen >= 0 && chosen < count ? players[chosen] : null;
    }

    private void StartPossessedPortalSearch(PlayerControllerB target)
    {
        _possessedPortalSearchActive = true;
        _possessedPortalSearchTarget = target;
        _possessedPortalSearchStartedAt = Time.time;
        _possessedPortalSearchCpuSpentMs = 0f;
        _possessedPortalSearchInitialOutside = !target.isInsideFactory;
        _portalPlacement.Begin(target, PortalAgentTypeId);
        StepPossessedPortalSearch(BundyPossessionPolicy.PortalSearchInitialStepBudgetMs);
    }

    private void AdvancePossessedPortalSearchIfActive()
    {
        if (!_possessedPortalSearchActive)
            return;

        StepPossessedPortalSearch(BundyPossessionPolicy.PortalSearchTickStepBudgetMs);
    }

    private void StepPossessedPortalSearch(float stepBudgetMs)
    {
        if (!_possessedPortalSearchActive)
            return;

        if (!_isAfterlifePossessed
            || isEnemyDead
            || _rigCaptured
            || IsActionLocked()
            || PortalSequenceActive
            || _possessedJumpActive
            || IsDropJumpActive()
            || _possessedSprintActive
            || _sprintPhase != SprintPhase.None
            || IsDoorSawActiveOrApproach()
            || _stunHoldActive
            || _staggerKnockdownActive)
        {
            CancelPossessedPortalSearch();
            PublishPossessionHudStateServer(force: true);
            return;
        }

        PlayerControllerB target = _possessedPortalSearchTarget;
        bool doorsClosed = StartOfRound.Instance != null && StartOfRound.Instance.hangarDoorsClosed;
        BundyPossessionPortalTargetVerdict targetVerdict = BundyPossessionPolicy.EvaluatePortalTarget(
            IsLivingPlayer(target),
            IsLivingPlayer(target) && PlayerIsAtShip(target),
            IsLivingPlayer(target) && PlayerIsAtShip(target) && doorsClosed);

        if (targetVerdict != BundyPossessionPortalTargetVerdict.Valid)
        {
            CancelPossessedPortalSearch();
            PublishPossessionHudStateServer(BundyPossessionPolicy.StatusCodeForPortalRefusal(targetVerdict), force: true);
            return;
        }

        bool currentOutside = !target.isInsideFactory;
        if (currentOutside != _possessedPortalSearchInitialOutside)
        {
            _possessedPortalSearchInitialOutside = currentOutside;
            _portalPlacement.Begin(target, PortalAgentTypeId);
        }

        long stamp = Stopwatch.GetTimestamp();
        BundyPortalSearchStatus status = _portalPlacement.Advance(stepBudgetMs, out BundyPortalRing foundRing);
        _possessedPortalSearchCpuSpentMs += (float)((Stopwatch.GetTimestamp() - stamp) * 1000.0 / Stopwatch.Frequency);

        if (status == BundyPortalSearchStatus.Found)
        {
            CancelPossessedPortalSearch();
            if (BeginPossessedPortalSequence(target, foundRing))
            {
                _possessedPortalCooldownUntil = Time.time + BundyPossessionPolicy.PortalCooldownSeconds;
                PublishPossessionHudStateServer(force: true);
                LogInfo(BundyLogCategory.Core, 0, $"[BundyPossession] Fire Portal started toward {PlayerLabel(target)} (cooldown={BundyPossessionPolicy.PortalCooldownSeconds:F0}s).");
            }
            else
            {
                PublishPossessionHudStateServer(BundyPossessionStatusCode.PortalBlockedBusy, force: true);
            }
            return;
        }

        float elapsed = Time.time - _possessedPortalSearchStartedAt;
        if (status == BundyPortalSearchStatus.Exhausted ||
            !BundyPossessionPolicy.ShouldContinuePortalSearch(elapsed, _possessedPortalSearchCpuSpentMs))
        {
            CancelPossessedPortalSearch();
            PublishPossessionHudStateServer(BundyPossessionStatusCode.PortalBlockedNoSpot, force: true);
            LogInfo(BundyLogCategory.Core, 0, $"[BundyPossession] Portal search ended without spot (status={status}, elapsed={elapsed:F2}s, cpu={_possessedPortalSearchCpuSpentMs:F1}ms); cooldown not spent.");
            return;
        }

        PublishPossessionHudStateServer(force: false);
    }

    private void CancelPossessedPortalSearch()
    {
        if (!_possessedPortalSearchActive)
            return;

        _possessedPortalSearchActive = false;
        _possessedPortalSearchTarget = null;
        _portalPlacement.Cancel();
    }

    // ---- [E] Special Ability: Autonomous Overhead Sprint-Charge (20 s CD) -------------------------

    private void HandlePossessedSprintPressed(Vector3 lookForward)
    {
        bool canStart = BundyPossessionPolicy.CanStartPossessedSprint(
            isEnemyDead: isEnemyDead,
            rigCaptured: _rigCaptured,
            actionLocked: IsActionLocked(),
            portalActive: PortalSequenceActive,
            airborne: IsDropJumpActive() || _possessedJumpActive,
            stunnedOrKnockedDown: _stunHoldActive || _staggerKnockdownActive,
            doorSawActive: IsDoorSawActiveOrApproach(),
            pullStartOwed: _portalPullStartOwed,
            sprintIdle: _sprintPhase == SprintPhase.None,
            agentReady: AgentReadyForMovement(),
            now: Time.time,
            cooldownUntil: _possessedSprintCooldownUntil);

        if (!canStart || !UsesOverheadSprint)
            return;

        CancelPossessedPortalSearch();
        PlayerControllerB aimedVictim = FindAimedPossessedSprintTarget(lookForward);
        Vector3 chargeDir = lookForward;
        if (aimedVictim != null)
        {
            Vector3 toVictim = aimedVictim.transform.position - transform.position;
            toVictim.y = 0f;
            if (toVictim.sqrMagnitude > 0.01f)
                chargeDir = toVictim.normalized;
        }

        _possessedSprintActive = true;
        _possessedSprintTarget = aimedVictim;
        _possessedSprintDirection = chargeDir;
        _possessedSprintStartedAt = Time.time;
        _possessedSprintStallAnchor = transform.position;
        _possessedSprintStallSince = -1f;
        _hasPossessedSteeredDest = false;

        FaceActionDirection(chargeDir, float.PositiveInfinity);
        BeginSprint("afterlife possession sprint-charge");
        PublishPossessionHudStateServer(force: true);
        LogInfo(BundyLogCategory.Anim, 0, $"[BundyPossession] Sprint-charge started target={PlayerLabel(aimedVictim)} dir={FormatVector(chargeDir)}.");
    }

    private PlayerControllerB FindAimedPossessedSprintTarget(Vector3 lookForward)
    {
        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null || players.Length == 0)
            return null;

        bool doorsClosed = StartOfRound.Instance != null && StartOfRound.Instance.hangarDoorsClosed;
        PlayerControllerB best = null;
        float bestScore = float.PositiveInfinity;

        for (int i = 0; i < players.Length; i++)
        {
            PlayerControllerB p = players[i];
            if (!IsLivingPlayer(p) || p.isInsideFactory == isOutside)
                continue;
            if (doorsClosed && PlayerIsAtShip(p))
                continue;

            Vector3 delta = p.transform.position - transform.position;
            float dist = delta.magnitude;
            if (dist < 1.0f || dist > BundyPossessionPolicy.SprintAimMaxRangeMeters)
                continue;

            Vector3 planar = new Vector3(delta.x, 0f, delta.z);
            if (planar.sqrMagnitude < 0.01f)
                continue;

            float dot = Vector3.Dot(lookForward, planar.normalized);
            if (dot < BundyPossessionPolicy.SprintAimMinDot)
                continue;

            float score = dist * (1.25f - dot);
            if (score < bestScore)
            {
                best = p;
                bestScore = score;
            }
        }

        return best;
    }

    private void TickPossessedSprint(float dt)
    {
        if (!_possessedSprintActive)
            return;

        if (isEnemyDead || _rigCaptured || IsActionLocked() || PortalSequenceActive || _possessedJumpActive || _sprintPhase != SprintPhase.Running)
        {
            _possessedSprintActive = false;
            _possessedSprintTarget = null;
            _possessedSprintStallSince = -1f;
            if (_sprintPhase == SprintPhase.Running)
                EndPossessedSprint("interrupted", showObstacleStatus: false);
            else
                PublishPossessionHudStateServer(force: true);
            return;
        }

        // Check arrival lunge swing (<= 5.0 m).
        PlayerControllerB arrivalVictim = FindPossessedSprintArrivalVictim(out float arrivalDist);
        bool clearLunge = arrivalVictim != null && HasClearLungePathTo(arrivalVictim.transform.position, arrivalVictim);
        if (BundyPossessionPolicy.ShouldTriggerSprintArrivalSwing(
                _possessedSprintActive,
                _sprintPhase == SprintPhase.Running,
                arrivalVictim != null,
                arrivalDist,
                clearLunge))
        {
            TriggerPossessedSprintArrivalSlash(arrivalVictim, _possessedSprintDirection);
            return;
        }

        float elapsed = Time.time - _possessedSprintStartedAt;
        if (BundyPossessionPolicy.ShouldAbortPossessedSprintOnTimeout(elapsed, Mathf.Max(1f, SprintMaxSeconds)))
        {
            EndPossessedSprint("duration cap", showObstacleStatus: false);
            return;
        }

        // Drive agent at sprint ground speed (respecting authored Sprint_Intro ramp -> 7.65 m/s loop).
        if (agent != null && agent.enabled && agent.isOnNavMesh && !agent.isOnOffMeshLink)
        {
            agent.speed = GetSprintGroundSpeed();
            agent.angularSpeed = AgentAngularSpeedDegrees;
            agent.acceleration = Mathf.Max(agent.acceleration, AgentAcceleration);
            agent.stoppingDistance = 0.15f;
            agent.autoBraking = false;
            agent.updateRotation = true;
            agent.isStopped = false;

            Vector3 dest;
            if (_possessedSprintTarget != null
                && IsLivingPlayer(_possessedSprintTarget)
                && _possessedSprintTarget.isInsideFactory != isOutside)
            {
                dest = _possessedSprintTarget.transform.position;
                Vector3 toTarget = dest - transform.position;
                toTarget.y = 0f;
                if (toTarget.sqrMagnitude > 0.04f)
                    _possessedSprintDirection = toTarget.normalized;
            }
            else
            {
                _possessedSprintTarget = null;
                int areaMask = agent.areaMask != 0 ? agent.areaMask : NavMesh.AllAreas;
                dest = ResolvePossessedAheadNavMeshTarget(
                    transform.position,
                    _possessedSprintDirection,
                    lookAheadMeters: 8.0f,
                    verticalOffset: 0f,
                    areaMask: areaMask,
                    allowWallSlide: false);
            }

            bool shouldRepath = !agent.hasPath
                || !_hasPossessedSteeredDest
                || (dest - _possessedLastSteeredDest).sqrMagnitude >= PossessedNavRepathMinDeltaSqr
                || Time.time >= _nextPossessedNavRepathAt;
            if (shouldRepath)
            {
                agent.SetDestination(dest);
                _possessedLastSteeredDest = dest;
                _hasPossessedSteeredDest = true;
                _nextPossessedNavRepathAt = Time.time + PossessedNavRepathMinIntervalSeconds;
            }
            HoldLocomotionIntent(0.25f);
        }

        // Wall/door stall abort (1.5-2.0 s).
        float progress = BundyDoorOpener.HorizontalDistance(transform.position, _possessedSprintStallAnchor);
        float planarSpeed = agent != null ? new Vector3(agent.velocity.x, 0f, agent.velocity.z).magnitude : 0f;

        if (elapsed >= BundyPossessionPolicy.SprintStallGraceAfterStartSeconds)
        {
            if (progress >= BundyPossessionPolicy.SprintStallMinProgressMeters &&
                planarSpeed >= BundyPossessionPolicy.SprintStallSpeedThresholdMps)
            {
                _possessedSprintStallAnchor = transform.position;
                _possessedSprintStallSince = -1f;
            }
            else
            {
                if (_possessedSprintStallSince < 0f)
                    _possessedSprintStallSince = Time.time;

                float stalledSeconds = Time.time - _possessedSprintStallSince;
                if (BundyPossessionPolicy.ShouldAbortPossessedSprintOnStall(elapsed, stalledSeconds, progress, planarSpeed))
                {
                    EndPossessedSprint("wall/door stall", showObstacleStatus: true);
                    return;
                }
            }
        }
    }

    private PlayerControllerB FindPossessedSprintArrivalVictim(out float bestDistance)
    {
        bestDistance = float.PositiveInfinity;
        float range = Mathf.Max(BundyPossessionPolicy.SprintArrivalSwingRangeMeters, GetBasicAttackStartRange(BasicAttackRange));

        if (_possessedSprintTarget != null
            && IsLivingPlayer(_possessedSprintTarget)
            && _possessedSprintTarget.isInsideFactory != isOutside)
        {
            float d = Vector3.Distance(transform.position, _possessedSprintTarget.transform.position);
            if (d <= range)
            {
                bestDistance = d;
                return _possessedSprintTarget;
            }
        }

        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null)
            return null;

        PlayerControllerB best = null;
        for (int i = 0; i < players.Length; i++)
        {
            PlayerControllerB p = players[i];
            if (!IsLivingPlayer(p) || p.isInsideFactory == isOutside)
                continue;

            Vector3 delta = p.transform.position - transform.position;
            float d = delta.magnitude;
            if (d > range || d >= bestDistance)
                continue;

            Vector3 planar = new Vector3(delta.x, 0f, delta.z);
            if (d > 1.8f && planar.sqrMagnitude > 0.01f && Vector3.Dot(transform.forward, planar.normalized) < 0.45f)
                continue;

            best = p;
            bestDistance = d;
        }

        return best;
    }

    private void TriggerPossessedSprintArrivalSlash(PlayerControllerB victim, Vector3 fallbackForward)
    {
        _possessedSprintActive = false;
        _possessedSprintTarget = null;
        _possessedSprintStallSince = -1f;
        _possessedSprintCooldownUntil = Time.time + BundyPossessionPolicy.SprintCooldownSeconds;
        LogInfo(BundyLogCategory.Combat, 0, $"[BundyPossession] Sprint-charge arrival slash -> victim={PlayerLabel(victim)}.");
        BeginPossessedBasicSlash(victim, fallbackForward);
    }

    private void EndPossessedSprint(string reason, bool showObstacleStatus)
    {
        _possessedSprintActive = false;
        _possessedSprintTarget = null;
        _possessedSprintStallSince = -1f;
        _possessedSprintCooldownUntil = Time.time + BundyPossessionPolicy.SprintCooldownSeconds;
        EndSprint($"afterlife possession {reason}");

        if (agent != null && agent.enabled && agent.isOnNavMesh)
        {
            agent.ResetPath();
            agent.speed = RunSpeed;
        }

        PublishPossessionHudStateServer(
            showObstacleStatus ? BundyPossessionStatusCode.SprintWallAbort : BundyPossessionStatusCode.None,
            force: true);
        LogInfo(BundyLogCategory.Anim, 0, $"[BundyPossession] Sprint-charge ended: {reason} (cooldown={BundyPossessionPolicy.SprintCooldownSeconds:F0}s).");
    }

    private void UpdatePossessedSprintWindDown()
    {
        if (_sprintPhase == SprintPhase.WindingDown &&
            (!IsAnimatorInSprintState() || Time.time - _sprintWindDownStartedAt > SprintWindDownMaxSeconds))
        {
            FinishSprintWindDown();
        }
    }

    // ---- [Space] Ballistic Jump (Chainsaw_Jump_Loop / Falling + NavMesh Recovery) -----------------

    private void HandlePossessedJumpPressed(bool sprintHeld)
    {
        bool grounded = agent != null && agent.enabled && agent.isOnNavMesh && !agent.isOnOffMeshLink;
        bool canJump = BundyPossessionPolicy.CanStartPossessedJump(
            isEnemyDead: isEnemyDead,
            rigCaptured: _rigCaptured,
            actionLocked: IsActionLocked(),
            portalActive: PortalSequenceActive,
            sprintActive: _possessedSprintActive || _sprintPhase != SprintPhase.None,
            alreadyAirborne: _possessedJumpActive || IsDropJumpActive(),
            stunnedOrKnockedDown: _stunHoldActive || _staggerKnockdownActive,
            doorSawActive: IsDoorSawActiveOrApproach(),
            pullStartOwed: _portalPullStartOwed,
            agentGroundedOnNavMesh: grounded,
            now: Time.time,
            cooldownUntil: _possessedJumpCooldownUntil);

        if (!canJump)
            return;

        CancelPossessedPortalSearch();
        Vector3 horizVel;
        if (_hasPossessedWishDir)
        {
            float launchSpeed = (sprintHeld ? RunSpeed : WalkSpeed) * BundyPossessionPolicy.JumpHorizontalSpeedScale;
            horizVel = _possessedWishDir * launchSpeed;
        }
        else if (agent != null)
        {
            Vector3 v = agent.velocity;
            v.y = 0f;
            float maxHoriz = RunSpeed * BundyPossessionPolicy.JumpHorizontalSpeedScale;
            horizVel = Vector3.ClampMagnitude(v, maxHoriz);
        }
        else
        {
            horizVel = Vector3.zero;
        }

        _possessedJumpActive = true;
        _possessedJumpStartedAt = Time.time;
        _possessedJumpSafeOrigin = transform.position;
        _possessedJumpPosition = transform.position;
        _possessedJumpVelocity = new Vector3(horizVel.x, BundyPossessionPolicy.JumpLaunchUpSpeed, horizVel.z);
        _possessedJumpAreaMask = agent != null && agent.areaMask != 0 ? agent.areaMask : NavMesh.AllAreas;
        _hasPossessedSteeredDest = false;

        // Park the NavMeshAgent on its current NavMesh footing while airborne (mirrors DropJump).
        moveTowardsDestination = false;
        movingTowardsTargetPlayer = false;
        _locomotionIntentHoldUntil = 0f;
        if (creatureAnimator != null)
            creatureAnimator.applyRootMotion = false;
        if (agent != null && agent.enabled && agent.isOnNavMesh)
        {
            agent.ResetPath();
            agent.isStopped = true;
            agent.updatePosition = false;
            agent.updateRotation = false;
        }

        ResetDirectionalLocomotionSmoothing();
        UpdateLocomotionSpeedMultiplier(false, false);
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
        SetFallingAnimatorFlag(true);
        PublishPossessionHudStateServer(force: true);
        LogInfo(BundyLogCategory.Movement, 0, $"[BundyPossession] Jump launch origin={FormatVector(_possessedJumpSafeOrigin)} horiz={horizVel.magnitude:F2}m/s up={BundyPossessionPolicy.JumpLaunchUpSpeed:F2}m/s.");
    }

    /// <summary>
    /// Runs from BundyAIBase.Update BEFORE the possession gate so releasing [Q] mid-air still lands
    /// Bundy cleanly onto valid NavMesh and unlocks the agent.
    /// </summary>
    private bool UpdateActivePossessedJump()
    {
        if (!_possessedJumpActive)
            return false;

        if (isEnemyDead || !IsOwner || _rigCaptured || _staggerKnockdownActive || _knockdownRootPinActive || _stunHoldActive)
        {
            FinishPossessedJump(transform.position, "interrupted", snapToNavMesh: false);
            return false;
        }

        float dt = Mathf.Min(Time.deltaTime, 0.05f);
        float elapsed = Time.time - _possessedJumpStartedAt;
        if (elapsed >= BundyPossessionPolicy.JumpMaxAirSeconds)
        {
            FinishPossessedJump(_possessedJumpPosition, "airborne timeout", snapToNavMesh: true);
            return false;
        }

        // Gentle air steering while still possessed.
        if (_isAfterlifePossessed && _hasPossessedWishDir && dt > 0f)
        {
            float maxHoriz = (_possessedSprintHeld ? RunSpeed : WalkSpeed) * BundyPossessionPolicy.JumpHorizontalSpeedScale;
            Vector3 desiredHoriz = _possessedWishDir * maxHoriz;
            Vector3 currentHoriz = new Vector3(_possessedJumpVelocity.x, 0f, _possessedJumpVelocity.z);
            Vector3 steered = Vector3.MoveTowards(currentHoriz, desiredHoriz, BundyPossessionPolicy.JumpAirControlAccel * dt);
            _possessedJumpVelocity.x = steered.x;
            _possessedJumpVelocity.z = steered.z;
        }

        BundyPossessionPolicy.StepBallisticArc(
            _possessedJumpPosition.y,
            _possessedJumpVelocity.y,
            dt,
            BundyPossessionPolicy.JumpGravity,
            out float nextY,
            out float nextVelY);

        int worldMask = GetWorldCollisionMask();
        int groundMask = Y4NGZCompany.Contracts.Payload.PayloadCartGroundSampler.SurfaceMask;

        // Ceiling guard while rising.
        if (nextVelY > 0f && nextY > _possessedJumpPosition.y)
        {
            float rise = nextY - _possessedJumpPosition.y;
            Vector3 headOrigin = _possessedJumpPosition + Vector3.up * PossessedJumpCeilingProbeHeight;
            if (TrySphereCastBlocking(headOrigin, PossessedJumpRadius, Vector3.up, rise + 0.08f, worldMask, minNormalY: -1f, out RaycastHit ceilHit))
            {
                nextY = _possessedJumpPosition.y + Mathf.Max(0f, ceilHit.distance - 0.08f);
                nextVelY = 0f;
            }
        }

        // Horizontal wall/door collision sweep.
        Vector3 horizDelta = new Vector3(_possessedJumpVelocity.x * dt, 0f, _possessedJumpVelocity.z * dt);
        float horizDist = horizDelta.magnitude;
        Vector3 nextHorizPos = new Vector3(_possessedJumpPosition.x, 0f, _possessedJumpPosition.z);
        if (horizDist > 0.001f)
        {
            Vector3 horizDir = horizDelta / horizDist;
            Vector3 wallProbe = _possessedJumpPosition + Vector3.up * PossessedJumpWallProbeHeight;
            if (TrySphereCastBlocking(wallProbe, PossessedJumpRadius, horizDir, horizDist + 0.14f, worldMask, minNormalY: -1f, out RaycastHit wallHit))
            {
                float safeStep = Mathf.Max(0f, wallHit.distance - 0.14f);
                nextHorizPos += horizDir * safeStep;
                Vector3 normal = wallHit.normal;
                normal.y = 0f;
                if (normal.sqrMagnitude > 0.001f)
                {
                    Vector3 flatVel = new Vector3(_possessedJumpVelocity.x, 0f, _possessedJumpVelocity.z);
                    Vector3 slide = Vector3.ProjectOnPlane(flatVel, normal.normalized);
                    _possessedJumpVelocity.x = slide.x;
                    _possessedJumpVelocity.z = slide.z;
                }
            }
            else
            {
                nextHorizPos += horizDelta;
            }
        }

        Vector3 nextPos = new Vector3(nextHorizPos.x, nextY, nextHorizPos.z);

        // Ground contact sweep once descending past minimum lift time; require walkable floor normal.
        if (BundyPossessionPolicy.ShouldCheckJumpGroundContact(elapsed, nextVelY))
        {
            Vector3 sweepStart = _possessedJumpPosition + Vector3.up * 0.45f;
            Vector3 sweepDelta = nextPos - _possessedJumpPosition;
            float sweepDist = sweepDelta.magnitude;
            if (sweepDist > 0.005f &&
                TrySphereCastBlocking(sweepStart, PossessedJumpRadius, sweepDelta / sweepDist, sweepDist + 0.12f, groundMask, minNormalY: 0.5f, out RaycastHit groundHit))
            {
                FinishPossessedJump(groundHit.point, "ground contact", snapToNavMesh: true);
                return false;
            }
        }

        _possessedJumpPosition = nextPos;
        _possessedJumpVelocity.y = nextVelY;
        transform.position = nextPos;

        Vector3 facing = new Vector3(_possessedJumpVelocity.x, 0f, _possessedJumpVelocity.z);
        if (facing.sqrMagnitude > 0.04f)
        {
            transform.rotation = Quaternion.RotateTowards(
                transform.rotation,
                Quaternion.LookRotation(facing.normalized, Vector3.up),
                DropJumpFacingTurnDegreesPerSecond * dt);
        }

        if (agent != null && agent.enabled && agent.isOnNavMesh)
            agent.isStopped = true;
        UpdateLocomotionSpeedMultiplier(false, false);
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
        UpdateDirectionalLocomotionFromWorldVelocity(Vector3.zero, allowDesiredVelocityFallback: false);
        return true;
    }

    private void FinishPossessedJump(Vector3 landingPos, string reason, bool snapToNavMesh)
    {
        if (!_possessedJumpActive)
            return;

        _possessedJumpActive = false;
        _possessedJumpCooldownUntil = Time.time + BundyPossessionPolicy.JumpCooldownSeconds;
        SetFallingAnimatorFlag(false);

        if (isEnemyDead || _rigCaptured || _staggerKnockdownActive || _knockdownRootPinActive || _stunHoldActive)
        {
            PublishPossessionHudStateServer(force: true);
            LogInfo(BundyLogCategory.Movement, 0, $"[BundyPossession] Jump aborted while another owner controls root: reason={reason}.");
            return;
        }

        NavMeshHit landingHit = default;
        bool landingFound = snapToNavMesh &&
            NavMesh.SamplePosition(landingPos, out landingHit, BundyPossessionPolicy.JumpNavSampleRadiusMeters, _possessedJumpAreaMask);
        float landingDeltaY = landingFound ? landingHit.position.y - landingPos.y : float.PositiveInfinity;
        bool needsOriginRecovery = snapToNavMesh && (!landingFound || Mathf.Abs(landingDeltaY) > BundyPossessionPolicy.JumpMaxFloorSnapDeltaY);
        NavMeshHit originHit = default;
        bool originFound = needsOriginRecovery &&
            NavMesh.SamplePosition(_possessedJumpSafeOrigin, out originHit, 2.5f, _possessedJumpAreaMask);

        BundyPossessedJumpRecovery recovery = BundyPossessionPolicy.EvaluateJumpLandingRecovery(
            snapToNavMesh,
            landingFound,
            landingDeltaY);

        switch (recovery)
        {
            case BundyPossessedJumpRecovery.SnapToLanding:
                transform.position = landingHit.position;
                break;
            case BundyPossessedJumpRecovery.RecoverToLaunchOrigin:
                transform.position = originFound ? originHit.position : _possessedJumpSafeOrigin;
                break;
            default:
                transform.position = landingPos;
                break;
        }

        if (agent != null && agent.enabled)
        {
            agent.updatePosition = true;
            try
            {
                agent.Warp(transform.position);
            }
            catch (Exception e)
            {
                LogWarning($"[BundyPossession] Jump landing warp failed ({reason}): {e.Message}");
            }
        }

        UnlockAgentForMovement($"possessed jump {reason}");
        if (_isAfterlifePossessed && agent != null && agent.enabled)
        {
            agent.stoppingDistance = 0.05f;
            agent.autoBraking = false;
        }

        ResetDirectionalLocomotionSmoothing();
        ResetMovementProgressTracker();
        SyncPossessionPoseImmediate();
        PublishPossessionHudStateServer(force: true);
        LogInfo(BundyLogCategory.Movement, 0, $"[BundyPossession] Jump landed: reason={reason}, recovery={recovery}, pos={FormatVector(transform.position)}.");
    }

    // ---- HUD Tips & Client State Sync -------------------------------------------------------------

    private void PublishPossessionHudStateServer(
        BundyPossessionStatusCode status = BundyPossessionStatusCode.None,
        bool force = false)
    {
        if (!IsServer)
            return;

        byte flags = 0;
        if (_possessedPortalSearchActive) flags |= HudFlagPortalSearching;
        if (_possessedSprintActive) flags |= HudFlagSprintActive;
        if (_possessedJumpActive || IsDropJumpActive()) flags |= HudFlagJumpActive;
        if (_actionKind == ActionKind.PullStart || _portalPullStartOwed) flags |= HudFlagPullStartActive;
        if (IsDoorSawActiveOrApproach()) flags |= HudFlagDoorSawActive;
        if (_possessedAllowLethal) flags |= HudFlagAllowLethal;
        if (IsActionLocked()) flags |= HudFlagActionLocked;

        if (!force && status == BundyPossessionStatusCode.None && flags == _lastPublishedHudFlags)
            return;

        _lastPublishedHudFlags = flags;
        float portalRem = Mathf.Max(0f, _possessedPortalCooldownUntil - Time.time);
        float sprintRem = Mathf.Max(0f, _possessedSprintCooldownUntil - Time.time);
        ApplyPossessionHudStateLocal(portalRem, sprintRem, flags, (byte)status);

        if (IsSpawned)
            SyncPossessionHudStateClientRpc(portalRem, sprintRem, flags, (byte)status);
    }

    [ClientRpc]
    public void SyncPossessionHudStateClientRpc(
        float portalCooldownRemaining,
        float sprintCooldownRemaining,
        byte flags,
        byte statusCode)
    {
        if (IsServer)
            return;

        ApplyPossessionHudStateLocal(portalCooldownRemaining, sprintCooldownRemaining, flags, statusCode);
    }

    private void ApplyPossessionHudStateLocal(
        float portalCooldownRemaining,
        float sprintCooldownRemaining,
        byte flags,
        byte statusCode)
    {
        float now = Time.unscaledTime;
        _hudStateSynced = true;
        _hudPortalCooldownUntil = portalCooldownRemaining > 0.01f ? now + portalCooldownRemaining : 0f;
        _hudSprintCooldownUntil = sprintCooldownRemaining > 0.01f ? now + sprintCooldownRemaining : 0f;
        _hudFlags = flags;
        if (statusCode != 0)
        {
            _hudStatusCode = (BundyPossessionStatusCode)statusCode;
            _hudStatusUntil = now + BundyPossessionPolicy.StatusMessageDurationSeconds;
        }
    }

    internal int BuildPossessedHudTips(
        string primaryKey,
        string secondaryKey,
        string specialKey,
        string jumpKey,
        string freeLookKey,
        string leaveKey,
        string[] tipsBuffer,
        out int unaffordableMask)
    {
        if (tipsBuffer == null || tipsBuffer.Length == 0)
        {
            unaffordableMask = 0;
            return 0;
        }

        float now = Time.unscaledTime;
        bool allowLethal = _hudStateSynced ? (_hudFlags & HudFlagAllowLethal) != 0 : true;
        bool portalSearching = (_hudFlags & HudFlagPortalSearching) != 0;
        bool sprintActive = (_hudFlags & HudFlagSprintActive) != 0;
        bool jumpActive = (_hudFlags & HudFlagJumpActive) != 0;
        bool pullStartActive = (_hudFlags & HudFlagPullStartActive) != 0;
        bool doorSawActive = (_hudFlags & HudFlagDoorSawActive) != 0;
        bool actionLocked = (_hudFlags & HudFlagActionLocked) != 0 || (IsServer && IsActionLocked());

        float portalRem = Mathf.Max(0f, _hudPortalCooldownUntil - now);
        float sprintRem = Mathf.Max(0f, _hudSprintCooldownUntil - now);
        string statusMessage = now < _hudStatusUntil
            ? BundyPossessionPolicy.FormatStatusMessage(_hudStatusCode)
            : string.Empty;

        Vector3 lookForward = transform.forward;
        PlayerControllerB frontVictim = FindFrontFinisherCandidate(lookForward, out bool victimEligible);
        DoorLock frontDoor = FindFrontClosedDoor(lookForward);
        bool hasClosedDoor = frontDoor != null;
        bool doorLocked = hasClosedDoor && frontDoor.isLocked;
        bool doorSawAvailable = hasClosedDoor && doorLocked && frontDoor.doorTrigger != null;

        BundyPossessionPrimaryContext primaryContext = BundyPossessionPolicy.ResolveHudPrimaryContext(
            allowLethal: allowLethal,
            hasFrontVictimInFinisherRange: frontVictim != null,
            victimFinisherEligible: victimEligible,
            interactionsAvailable: FinishersEnabled,
            hasFrontClosedDoor: hasClosedDoor,
            doorIsLocked: doorLocked,
            doorSawAvailable: doorSawAvailable);

        bool busyAction = actionLocked || PortalSequenceActive || jumpActive || pullStartActive || doorSawActive || _finisherLocalPresentationActive;
        bool primaryReady = !busyAction && (!IsServer || Time.time >= _nextAttackAllowedAt);
        bool jumpReady = !busyAction
            && !sprintActive
            && (!IsServer || (Time.time >= _possessedJumpCooldownUntil && _sprintPhase == SprintPhase.None));

        int portalSecs = portalRem > 0.05f ? Mathf.Max(1, Mathf.CeilToInt(portalRem)) : 0;
        int sprintSecs = sprintRem > 0.05f ? Mathf.Max(1, Mathf.CeilToInt(sprintRem)) : 0;
        bool portalActive = PortalSequenceActive;

        bool cacheHit = _hudCacheValid
            && _hudCachedPrimaryContext == primaryContext
            && _hudCachedPrimaryReady == primaryReady
            && _hudCachedPortalSecs == portalSecs
            && _hudCachedPortalActive == portalActive
            && _hudCachedPortalSearching == portalSearching
            && _hudCachedSprintSecs == sprintSecs
            && _hudCachedSprintActive == sprintActive
            && _hudCachedJumpReady == jumpReady
            && string.Equals(_hudCachedStatusMessage, statusMessage, StringComparison.Ordinal)
            && string.Equals(_hudCachedPrimaryKey, primaryKey, StringComparison.Ordinal)
            && string.Equals(_hudCachedSecondaryKey, secondaryKey, StringComparison.Ordinal)
            && string.Equals(_hudCachedSpecialKey, specialKey, StringComparison.Ordinal)
            && string.Equals(_hudCachedJumpKey, jumpKey, StringComparison.Ordinal)
            && string.Equals(_hudCachedFreeLookKey, freeLookKey, StringComparison.Ordinal)
            && string.Equals(_hudCachedLeaveKey, leaveKey, StringComparison.Ordinal);

        if (!cacheHit)
        {
            _hudCachedCount = BundyPossessionPolicy.BuildHudTips(
                primaryKey: primaryKey,
                secondaryKey: secondaryKey,
                specialKey: specialKey,
                jumpKey: jumpKey,
                freeLookKey: freeLookKey,
                leaveKey: leaveKey,
                primaryContext: primaryContext,
                primaryReady: primaryReady,
                portalCooldownRemaining: portalRem,
                portalActive: portalActive,
                portalSearching: portalSearching,
                sprintCooldownRemaining: sprintRem,
                sprintActive: sprintActive,
                jumpReady: jumpReady,
                statusMessage: statusMessage,
                tipsBuffer: _hudCachedTips,
                unaffordableMask: out _hudCachedMask);
            _hudCachedPrimaryKey = primaryKey;
            _hudCachedSecondaryKey = secondaryKey;
            _hudCachedSpecialKey = specialKey;
            _hudCachedJumpKey = jumpKey;
            _hudCachedFreeLookKey = freeLookKey;
            _hudCachedLeaveKey = leaveKey;
            _hudCachedPrimaryContext = primaryContext;
            _hudCachedPrimaryReady = primaryReady;
            _hudCachedPortalSecs = portalSecs;
            _hudCachedPortalActive = portalActive;
            _hudCachedPortalSearching = portalSearching;
            _hudCachedSprintSecs = sprintSecs;
            _hudCachedSprintActive = sprintActive;
            _hudCachedJumpReady = jumpReady;
            _hudCachedStatusMessage = statusMessage;
            _hudCacheValid = true;
        }

        int copyCount = Mathf.Min(_hudCachedCount, tipsBuffer.Length);
        for (int i = 0; i < copyCount; i++)
            tipsBuffer[i] = _hudCachedTips[i];
        int validBitsMask = copyCount >= 31 ? ~0 : ((1 << copyCount) - 1);
        unaffordableMask = _hudCachedMask & validBitsMask;
        return copyCount;
    }
}
