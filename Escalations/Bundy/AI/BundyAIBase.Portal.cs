using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZCompany.Escalations.Bundy.AI;

// The Stranger portal: the host walks him into a ring (Exit), keeps him hidden and inert while it picks where he
// comes out (Transit), and walks him out of a second ring (Entrance). One server-written snapshot carries it.
//
// Why it is not an ActionKind: like the drop jump, a sequence is a traversal, not a swing. The action layer's
// contract (BeginTimedAction/CompleteAction, the impact/recover fallbacks, the paired victim cleanup) has nothing
// to do with a body that is gone for seconds. So this is its own movement owner: its own stage, an early return
// from the owner Update and from DoAIInterval, and one finish method (FinishPortalSequence) whose release is the
// same unconditional UnlockAgentForMovement FinishDropJump uses, so the post-action watchdog never finds the agent
// held.
//
// Ownership: the host owns every stage write and every timer, and drives his root and the agent. Every peer
// derives the hidden body, the colliders and his outside state from the snapshot and the server clock, so a late
// joiner and a peer that missed a change land on the same state.
//
// Networking: the owner moves him by writing transform.position, as the drop jump does. inSpecialAnimation is
// deliberately NOT set: vanilla EnemyAI.Update skips the remote SmoothDamp toward serverPosition while it is up,
// and the owner's DoAIInterval (cut down to RunBaseAIIntervalIfSafe, whose base.DoAIInterval still calls
// SyncPositionToClients) is what carries the walk to remotes. A remote peer snaps him to the entrance once
// instead of sliding him there.
public abstract partial class BundyAIBase
{
    private enum PortalEnding : byte { Through, Aborted, Teardown }

    // A waiting request is asked again every AI interval; its refused or deferred line is not.
    private const float PortalRefusalLogIntervalSeconds = 10f;

    // Server: latched in OnNetworkSpawn for the instance's life.
    private bool _hostUsesPortals;
    // Server: the first arrival's entrance, set by PreparePortalArrival before the spawn.
    private bool _portalArrivalPending;
    private BundyPortalRing _portalArrival;
    private bool _portalArrivalOutside;
    // Server: the last sequence generation issued.
    private uint _portalGenerationCounter;
    // Server: the running sequence's reason; None when idle and for the first arrival.
    private BundyPortalReason _portalReason;
    // Server: who started the running sequence, for its log lines.
    private string _portalSource;
    // Server: a request that could not start yet. Only a NavMesh-recovery request pends.
    private BundyPortalReason _portalPendingReason;
    private Vector3? _portalPendingLanding;
    // Server: the running sequence's caller landing.
    private Vector3? _portalLanding;
    // Server: the primary target when the sequence began (null allowed).
    private PlayerControllerB _portalVictim;
    // Owner: where the exit walk starts, a player latched in the walk lane, and the stage's once-only lines.
    private Vector3 _portalWalkOrigin;
    private bool _portalWalkBlocked;
    private bool _portalArrivalLinePlayed;
    private bool _portalRevealLogged;
    // Server: the entrance search near the victim, shared by the pre-flight and Transit.
    private readonly BundyPortalPlacement _portalPlacement = new BundyPortalPlacement();
    private PlayerControllerB _portalSearchVictim;
    private bool _portalSearchFound;
    private BundyPortalRing _portalSearchRing;
    private float _portalSearchRetryAt = float.NegativeInfinity;
    private float _portalSearchAdvancedAt = float.NegativeInfinity;
    // Owner: clocks on Time.time; negative infinity is "never".
    private float _portalLastSequenceEndedAt = float.NegativeInfinity;
    private float _portalLastLostContactThroughAt = float.NegativeInfinity;
    private float _strangerLastSenseContactAt = float.NegativeInfinity;
    private float _strangerContactAnchorAt = float.NegativeInfinity;
    private float _portalArrivalLineAt = float.NegativeInfinity;
    // Owner: the arrival's pull start is owed.
    private bool _portalPullStartOwed;
    // Server: the next time a refused or deferred start may log.
    private float _nextPortalRefusalLogAt;

    // Every peer: the last snapshot this peer applied, and whether it holds his body hidden.
    private BundyPortalSnapshot _portalAppliedSnapshot;
    private bool _portalBodyHidden;
    // Every peer: the last visibility a caller asked of EnableEnemyMesh.
    private bool _enemyMeshRequested = true;
    // Every peer: death, despawn and destroy each reach the teardown; only the first one runs it.
    private bool _portalTornDown;
    // Every peer: what the hidden body switched off, so the reveal switches back exactly that.
    private readonly List<Collider> _portalDisabledColliders = new List<Collider>();
    private readonly List<Behaviour> _portalDisabledBehaviours = new List<Behaviour>();
    private readonly List<Renderer> _portalForcedOffRenderers = new List<Renderer>();
    private GameObject _portalSackRoot;
    // Scratch for GetComponentsInChildren only, emptied after each use.
    private static readonly List<Collider> s_portalColliderScratch = new List<Collider>();
    private static readonly List<Behaviour> s_portalBehaviourScratch = new List<Behaviour>();
    private static readonly List<Renderer> s_portalRendererScratch = new List<Renderer>();

    private BundyPortalStage PortalStage => (BundyPortalStage)_portalSnapshot.Value.Stage;

    private bool PortalSequenceActive => BundyPortalPolicy.SequenceActive(PortalStage);

    private int PortalAgentTypeId => agent != null ? agent.agentTypeID : 0;

    /// <summary>Server: whether this Stranger uses portals. Off, every relocation keeps its plain behaviour.</summary>
    internal bool PortalsEnabled => _hostUsesPortals;

    /// <summary>Server: a NavMesh-recovery relocation is pending or running, so a recovery call waits for it.</summary>
    internal bool PortalRecoveryWaits => BundyPortalPolicy.RecoveryWaitsForPortal(_portalPendingReason, _portalReason);

    /// <summary>Every peer: whether the portal sequence currently keeps his body hidden across all cameras.</summary>
    internal bool IsPortalBodyHidden => _portalBodyHidden || _portalForcedOffRenderers.Count > 0;

    /// <summary>Whether the host uses portals for a Stranger spawned now: the one read of the look and the portal bundle.</summary>
    internal static bool HostUsesPortalsNow => BundyPortalPolicy.HostUsesPortals(BundyStrangerSack.Enabled, BundyPortalAssets.Ready);

    /// <summary>
    /// Every peer: raised after this machine applies a portal snapshot (the spawn value, a change, a late join), and
    /// once with tornDown true when the Stranger dies, despawns or is destroyed, so a presenter removes that
    /// Stranger's portal objects and audio at once.
    /// </summary>
    internal static event Action<BundyAIBase, BundyPortalSnapshot, bool> PortalSnapshotApplied;

    /// <summary>
    /// Server, before NetworkObject.Spawn: his first arrival comes out of this ring, outside or inside as given. The
    /// sequence begins in OnNetworkSpawn, so the spawn payload already carries it.
    /// </summary>
    internal void PreparePortalArrival(BundyPortalRing ring, bool outside)
    {
        if (IsSpawned)
        {
            LogWarning("[BundyPortal] PreparePortalArrival ignored: the Stranger is already spawned.");
            return;
        }

        _portalArrival = ring;
        _portalArrivalOutside = outside;
        _portalArrivalPending = true;
    }

    /// <summary>
    /// Server: asks for a portal relocation. True only when a sequence began now. A refused request changes nothing,
    /// except that a NavMesh-recovery request is kept and tried again every AI interval.
    /// </summary>
    internal bool TryBeginPortalRelocation(BundyPortalReason reason, Vector3? fallbackLanding) =>
        BeginPortalRelocation(reason, fallbackLanding, "caller", out _);

    /// <summary>
    /// Debug: a blocked-pursuit relocation with a landing where he stands, through the full gate, the gap and the
    /// pre-flight. It touches neither the lost-contact cooldown nor the NavMesh-recovery wait.
    /// </summary>
    internal string ForceDebugPortalRelocation()
    {
        if (!IsServer)
            return "portal relocation: host only.";
        if (!_hostUsesPortals)
            return "portal relocation: portals are off for this Stranger (vanilla-friendly host or no portal bundle).";

        return BeginPortalRelocation(BundyPortalReason.BlockedPursuit, transform.position, "debug", out string refusal)
            ? $"portal relocation: started gen={_portalSnapshot.Value.Generation}"
            : "portal relocation: " + refusal;
    }

    // ---- Start (server, owner) --------------------------------------------------------------------------------

    private bool BeginPortalRelocation(BundyPortalReason reason, Vector3? landing, string source, out string refusal)
    {
        if (!IsServer || !IsOwner || !_hostUsesPortals || isEnemyDead || reason == BundyPortalReason.None)
        {
            refusal = !IsServer || !IsOwner ? "the host does not own this Stranger"
                : !_hostUsesPortals ? "portals are off"
                : isEnemyDead ? "he is dead"
                : "no reason";
            return false;
        }

        BundyPortalBlockers blockers = CollectPortalBlockers(reason);
        if (!BundyPortalPolicy.MayBeginSequence(reason, blockers, Time.time, _portalLastSequenceEndedAt))
        {
            if (reason == BundyPortalReason.NavMeshRecovery)
            {
                _portalPendingReason = reason;
                _portalPendingLanding = landing;
            }

            float gap = Time.time - _portalLastSequenceEndedAt;
            string gapText = float.IsInfinity(gap) ? "none" : $"{gap:F1}s";
            refusal = $"refused blockers={blockers} gap={gapText}";
            if (PortalRefusalLogDue())
                LogInfo(BundyLogCategory.Core, 1, $"[BundyPortal] refused reason={reason} source={source} blockers={blockers} gap={gapText}");
            return false;
        }

        BundyPortalPlan plan = BundyPortalPlan.Landing; // the recovery skips the pre-flight: its node is always a usable landing
        if (BundyPortalPolicy.RunsPreflight(reason))
        {
            BundyPortalSearchStatus status = AdvancePortalSearch(PortalPrimaryVictim());
            if (status == BundyPortalSearchStatus.Pending)
            {
                refusal = "pre-flight searching";
                if (PortalRefusalLogDue())
                    LogInfo(BundyLogCategory.Core, 1, $"[BundyPortal] pre-flight searching reason={reason} source={source}");
                return false;
            }

            plan = BundyPortalPolicy.PlanRelocation(status == BundyPortalSearchStatus.Found, landing.HasValue);
            if (plan == BundyPortalPlan.Defer)
            {
                refusal = "deferred (no spot near the victim and no landing)";
                if (PortalRefusalLogDue())
                    LogInfo(BundyLogCategory.Core, 1, $"[BundyPortal] deferred reason={reason} source={source} (no spot near the victim and no landing)");
                return false;
            }
        }

        BeginPortalExit(reason, landing, source, plan);
        _portalPendingReason = BundyPortalReason.None;
        _portalPendingLanding = null;
        refusal = null;
        return true;
    }

    private BundyPortalBlockers CollectPortalBlockers(BundyPortalReason reason)
    {
        BundyPortalBlockers blockers = BundyPortalBlockers.None;
        if (IsActionLocked())
            blockers |= BundyPortalBlockers.ActionLocked;
        if (IsDropJumpActive())
            blockers |= BundyPortalBlockers.DropJump;
        if (_sprintPhase != SprintPhase.None)
            blockers |= BundyPortalBlockers.Sprint;
        if (_sprintArrivalAttackActive)
            blockers |= BundyPortalBlockers.SprintArrival;
        if (_stunHoldActive)
            blockers |= BundyPortalBlockers.StunHold;
        if (_staggerKnockdownActive)
            blockers |= BundyPortalBlockers.Knockdown;
        if (agent != null && agent.enabled && agent.isOnNavMesh && agent.isOnOffMeshLink)
            blockers |= BundyPortalBlockers.OffMeshLink;
        if (IsSmartEntranceTransitionHolding())
            blockers |= BundyPortalBlockers.EntranceTransition;
        if (_blockedEntranceFallbackActive)
            blockers |= BundyPortalBlockers.BlockedEntranceFallback;
        if (_doorOpener != null && _doorOpener.IsApproachingDoorSaw)
            blockers |= BundyPortalBlockers.DoorSawApproach;
        if (_doorOpener != null && _doorOpener.IsWorkingSwitch)
            blockers |= BundyPortalBlockers.WorkingSwitch;
        if (IsForcedCriticalFinisherWindowActive)
            blockers |= BundyPortalBlockers.ForcedCriticalWindow;
        if (IsTurnClipRootLockActive())
            blockers |= BundyPortalBlockers.TurnClip;
        if (_lungeActive)
            blockers |= BundyPortalBlockers.Lunge;
        if (_smartPathing != null && _smartPathing.ElevatorRideInProgress)
            blockers |= BundyPortalBlockers.ElevatorRide;
        if (IsStrangerTargetShelteredInClosedShip())
            blockers |= BundyPortalBlockers.TargetSheltered;
        if (_rigCaptured)
            blockers |= BundyPortalBlockers.RigCaptured;
        if (isEnemyDead)
            blockers |= BundyPortalBlockers.Dead;
        // AgentReadyForMovement runs the NavMesh recovery when the agent is off the mesh, which the recovery's own
        // request must not re-enter.
        if (reason != BundyPortalReason.NavMeshRecovery && !AgentReadyForMovement())
            blockers |= BundyPortalBlockers.AgentNotReady;
        if (PortalSequenceActive)
            blockers |= BundyPortalBlockers.SequenceActive;
        return blockers;
    }

    internal bool BeginPossessedPortalSequence(PlayerControllerB target, BundyPortalRing precomputedRing)
    {
        if (!IsServer
            || !IsOwner
            || isEnemyDead
            || _rigCaptured
            || PortalSequenceActive
            || IsActionLocked()
            || _possessedJumpActive
            || IsDropJumpActive()
            || _possessedSprintActive
            || _sprintPhase != SprintPhase.None
            || IsDoorSawActiveOrApproach()
            || _stunHoldActive
            || _staggerKnockdownActive
            || !IsLivingPlayer(target))
        {
            return false;
        }

        _possessedPortalTarget = target;
        _possessedPortalPrecomputedRing = precomputedRing;
        _possessedPortalPrecomputedOutside = !target.isInsideFactory;
        _hasPossessedPortalPrecomputedRing = true;
        BeginPortalExit(BundyPortalReason.LostContact, precomputedRing.Position, "afterlife-possession", BundyPortalPlan.NearVictim);
        return true;
    }

    // The director's primary, not the hunt target: a hit's non-target interrupt must not stop him leaving.
    private PlayerControllerB PortalPrimaryVictim() =>
        _strangerTargetingActive && IsLivingPlayer(_strangerTarget) ? _strangerTarget : null;

    private PlayerControllerB ResolvePortalSequenceVictim()
    {
        if (_possessedPortalTarget != null)
            return IsLivingPlayer(_possessedPortalTarget) ? _possessedPortalTarget : null;

        return PortalPrimaryVictim();
    }

    // Server: one step of the entrance search near the victim, shared by the pre-flight and Transit. A found ring
    // is kept for that victim until it is used or cleared; an exhausted search waits PlacementRetrySeconds.
    private BundyPortalSearchStatus AdvancePortalSearch(PlayerControllerB victim)
    {
        if (victim == null)
        {
            ClearPortalSearch();
            return BundyPortalSearchStatus.Exhausted;
        }

        bool exhausted = !float.IsNegativeInfinity(_portalSearchRetryAt);
        if (victim != _portalSearchVictim ||
            Time.time - _portalSearchAdvancedAt > BundyPortalPolicy.PlacementRetrySeconds ||
            (exhausted && Time.time >= _portalSearchRetryAt))
        {
            _portalPlacement.Begin(victim, PortalAgentTypeId);
            _portalSearchVictim = victim;
            _portalSearchFound = false;
            _portalSearchRetryAt = float.NegativeInfinity;
            exhausted = false;
        }

        _portalSearchAdvancedAt = Time.time;
        if (_portalSearchFound)
            return BundyPortalSearchStatus.Found;
        if (exhausted)
            return BundyPortalSearchStatus.Exhausted;

        BundyPortalSearchStatus status = _portalPlacement.Advance(BundyPortalPlacement.PlacementFrameBudgetMs, out BundyPortalRing ring);
        if (status == BundyPortalSearchStatus.Found)
        {
            _portalSearchRing = ring;
            _portalSearchFound = true;
        }
        else if (status == BundyPortalSearchStatus.Exhausted)
        {
            _portalSearchRetryAt = Time.time + BundyPortalPolicy.PlacementRetrySeconds;
        }

        return status;
    }

    private void ClearPortalSearch()
    {
        _portalPlacement.Cancel();
        _portalSearchVictim = null;
        _portalSearchFound = false;
        _portalSearchRing = default;
        _portalSearchRetryAt = float.NegativeInfinity;
        _portalSearchAdvancedAt = float.NegativeInfinity;
    }

    private void BeginPortalExit(BundyPortalReason reason, Vector3? landing, string source, BundyPortalPlan plan)
    {
        // The recovery's ring opens on him: its agent is off the NavMesh.
        float yaw = transform.eulerAngles.y;
        BundyPortalRing exit = reason == BundyPortalReason.NavMeshRecovery
            ? BundyPortalPlacement.Buried(BundyPortalEnd.Exit, transform.position, yaw)
            : BundyPortalPlacement.ResolveFallback(BundyPortalEnd.Exit, transform.position, yaw, PortalAgentTypeId);

        var snapshot = new BundyPortalSnapshot
        {
            Generation = ++_portalGenerationCounter,
            Stage = (byte)BundyPortalStage.Exit,
            Flags = (byte)PortalExitFlags(exit),
            StageStart = FinisherClockNow(),
            ExitPosition = exit.Position,
            ExitYaw = exit.YawDegrees,
            ExitWidth = exit.WidthMeters,
        };
        WritePortalSnapshotServer(snapshot, "begin");

        _portalReason = reason;
        _portalSource = source;
        _portalLanding = landing;
        _portalVictim = ResolvePortalSequenceVictim();
        _portalWalkOrigin = transform.position;
        ResetPortalStageFlags();
        ClearPortalSearch();
        ParkAgentForPortal();
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
        LogInfo(
            BundyLogCategory.Core,
            0,
            $"[BundyPortal] begin gen={snapshot.Generation} reason={reason} source={source} plan={plan} " +
            $"exit={FormatVector(exit.Position)} yaw={exit.YawDegrees:F0} width={exit.WidthMeters:F1} fit={exit.Fit} " +
            $"walk={exit.Walks} victim={PlayerLabel(_portalVictim)}");
    }

    // The drop jump's park: the transform belongs to the sequence and the agent keeps its footing.
    private void ParkAgentForPortal()
    {
        StopPursuitSearchIfActive();
        moveTowardsDestination = false;
        movingTowardsTargetPlayer = false;
        _locomotionIntentHoldUntil = 0f;
        if (creatureAnimator != null)
            creatureAnimator.applyRootMotion = false;
        if (agent == null || !agent.enabled)
            return;

        if (agent.isOnNavMesh)
        {
            agent.ResetPath();
            agent.isStopped = true;
        }

        agent.updatePosition = false;
        agent.updateRotation = false;
    }

    private static BundyPortalFlags PortalExitFlags(BundyPortalRing ring) =>
        (ring.OnWall ? BundyPortalFlags.ExitOnWall : BundyPortalFlags.None) |
        (ring.Walks ? BundyPortalFlags.None : BundyPortalFlags.ExitNoWalk);

    private static BundyPortalFlags PortalEntranceFlags(BundyPortalRing ring, bool outside) =>
        (ring.OnWall ? BundyPortalFlags.EntranceOnWall : BundyPortalFlags.None) |
        (ring.Walks ? BundyPortalFlags.None : BundyPortalFlags.EntranceNoWalk) |
        (outside ? BundyPortalFlags.OutsideAfterEntrance : BundyPortalFlags.None);

    private void ResetPortalStageFlags()
    {
        _portalWalkBlocked = false;
        _portalArrivalLinePlayed = false;
        _portalRevealLogged = false;
    }

    private bool PortalRefusalLogDue()
    {
        if (Time.time < _nextPortalRefusalLogAt)
            return false;

        _nextPortalRefusalLogAt = Time.time + PortalRefusalLogIntervalSeconds;
        return true;
    }

    // Server: publishes the snapshot. Netcode can already be gone on a shutdown despawn; the local state still
    // moves on.
    private void WritePortalSnapshotServer(BundyPortalSnapshot snapshot, string reason)
    {
        if (!IsServer || !IsSpawned)
            return;

        try
        {
            _portalSnapshot.Value = snapshot;
        }
        catch (Exception e)
        {
            LogWarning($"[BundyPortal] snapshot write skipped ({reason}): {e.GetType().Name}: {e.Message}");
        }
    }

    // ---- Owner tick ---------------------------------------------------------------------------------------------

    // Owner, every frame from Update: drives the running sequence. True while it still owns the frame.
    private bool UpdatePortalSequenceServer()
    {
        if (!IsServer)
            return false;

        BundyPortalSnapshot snapshot = _portalSnapshot.Value;
        var stage = (BundyPortalStage)snapshot.Stage;
        if (stage == BundyPortalStage.None)
            return false;

        if (_rigCaptured)
        {
            // He stays where he is: the rig owns him from here.
            FinishPortalSequence("rig capture", PortalEnding.Aborted);
            return false;
        }

        moveTowardsDestination = false;
        movingTowardsTargetPlayer = false;
        if (agent != null && agent.enabled)
        {
            if (agent.isOnNavMesh)
                agent.isStopped = true;
            agent.updatePosition = false;
            agent.updateRotation = false;
        }

        float seconds = (float)(FinisherClockNow() - snapshot.StageStart);
        var flags = (BundyPortalFlags)snapshot.Flags;
        switch (stage)
        {
            case BundyPortalStage.Exit:
                return UpdatePortalExit(snapshot, flags, seconds);
            case BundyPortalStage.Transit:
                UpdatePortalTransit(snapshot, seconds);
                return true;
            default:
                return UpdatePortalEntrance(snapshot, flags, seconds);
        }
    }

    private bool UpdatePortalExit(BundyPortalSnapshot snapshot, BundyPortalFlags flags, float seconds)
    {
        if (_portalVictim != null && (!IsLivingPlayer(_portalVictim) || ResolvePortalSequenceVictim() != _portalVictim))
        {
            FinishPortalSequence("victim lost", PortalEnding.Aborted);
            return false;
        }

        UpdatePortalWalk(BundyPortalEnd.Exit, snapshot, seconds, (flags & BundyPortalFlags.ExitNoWalk) == 0);
        if (!BundyPortalPolicy.Through(BundyPortalEnd.Exit, seconds))
            return true;

        HidePortalSawServer();
        _strangerContactAnchorAt = Time.time;
        snapshot.Stage = (byte)BundyPortalStage.Transit;
        snapshot.StageStart += BundyPortalPolicy.ExitThroughSeconds;
        WritePortalSnapshotServer(snapshot, "hidden");
        ClearPortalSearch();
        LogInfo(BundyLogCategory.Core, 0, $"[BundyPortal] hidden gen={snapshot.Generation} source={_portalSource}");
        if (_possessedPortalTarget != null)
            UpdatePortalTransit(snapshot, 0f);
        return true;
    }

    private void UpdatePortalTransit(BundyPortalSnapshot snapshot, float seconds)
    {
        SetPortalIdleMotion();
        PlayerControllerB victim = ResolvePortalSequenceVictim();
        if (_possessedPortalTarget != null)
        {
            bool victimLiving = victim != null;
            bool victimAtShip = victimLiving && PlayerIsAtShip(victim);
            bool precomputedMatchesSide = _hasPossessedPortalPrecomputedRing
                && victimLiving
                && _possessedPortalPrecomputedOutside == !victim.isInsideFactory;
            bool liveFound = victimLiving
                && !victimAtShip
                && !precomputedMatchesSide
                && AdvancePortalSearch(victim) == BundyPortalSearchStatus.Found;

            BundyPossessedPortalTransitDecision decision = BundyPossessionPolicy.EvaluatePossessedPortalTransit(
                seconds,
                victimLiving,
                victimAtShip,
                _hasPossessedPortalPrecomputedRing,
                precomputedMatchesSide,
                liveFound,
                _portalLanding.HasValue);

            switch (decision)
            {
                case BundyPossessedPortalTransitDecision.UsePrecomputedRing:
                    CommitPortalEntrance(_possessedPortalPrecomputedRing, _possessedPortalPrecomputedOutside, BundyPortalTransitStep.EnterNearVictim);
                    break;
                case BundyPossessedPortalTransitDecision.UseLiveSearchRing:
                    CommitPortalEntrance(_portalSearchRing, !victim.isInsideFactory, BundyPortalTransitStep.EnterNearVictim);
                    break;
                case BundyPossessedPortalTransitDecision.EnterAtLanding:
                {
                    Vector3 landing = _portalLanding.Value;
                    if (!TryInferOutsideStateFromAINodes(landing, out bool landingOutside, out _, out _, out _)
                        && _hasPossessedPortalPrecomputedRing)
                        landingOutside = _possessedPortalPrecomputedOutside;
                    CommitPortalEntrance(
                        BundyPortalPlacement.ResolveFallback(BundyPortalEnd.Entrance, landing, PortalYawToward(landing, victim), PortalAgentTypeId),
                        landingOutside,
                        BundyPortalTransitStep.EnterAtLanding);
                    break;
                }
                case BundyPossessedPortalTransitDecision.ReturnToExit:
                    CommitPortalEntrance(
                        BundyPortalPlacement.ResolveFallback(
                            BundyPortalEnd.Entrance, snapshot.ExitPosition, PortalYawToward(snapshot.ExitPosition, victim), PortalAgentTypeId),
                        isOutside,
                        BundyPortalTransitStep.ReturnToExit);
                    break;
            }

            return;
        }

        bool living = victim != null;
        bool found = living && AdvancePortalSearch(victim) == BundyPortalSearchStatus.Found;
        BundyPortalTransitStep step = BundyPortalPolicy.TransitStep(seconds, living, found, _portalLanding.HasValue);
        switch (step)
        {
            case BundyPortalTransitStep.EnterNearVictim:
                CommitPortalEntrance(_portalSearchRing, !victim.isInsideFactory, step);
                break;
            case BundyPortalTransitStep.EnterAtLanding:
            {
                Vector3 landing = _portalLanding.Value;
                // Unsure, the nodes answer his current isOutside.
                TryInferOutsideStateFromAINodes(landing, out bool landingOutside, out _, out _, out _);
                CommitPortalEntrance(
                    BundyPortalPlacement.ResolveFallback(BundyPortalEnd.Entrance, landing, PortalYawToward(landing, victim), PortalAgentTypeId),
                    landingOutside,
                    step);
                break;
            }
            case BundyPortalTransitStep.ReturnToExit:
                CommitPortalEntrance(
                    BundyPortalPlacement.ResolveFallback(
                        BundyPortalEnd.Entrance, snapshot.ExitPosition, PortalYawToward(snapshot.ExitPosition, victim), PortalAgentTypeId),
                    isOutside,
                    step);
                break;
        }
    }

    // The planar yaw from a point to the living victim; his own facing when there is none.
    private float PortalYawToward(Vector3 from, PlayerControllerB victim)
    {
        if (victim == null)
            return transform.eulerAngles.y;

        Vector3 toVictim = victim.transform.position - from;
        toVictim.y = 0f;
        return toVictim.sqrMagnitude > 0.0001f
            ? Mathf.Atan2(toVictim.x, toVictim.z) * Mathf.Rad2Deg
            : transform.eulerAngles.y;
    }

    private void CommitPortalEntrance(BundyPortalRing ring, bool outside, BundyPortalTransitStep step)
    {
        BundyPortalSnapshot snapshot = _portalSnapshot.Value;
        double now = FinisherClockNow();
        float transitSeconds = (float)(now - snapshot.StageStart);
        const BundyPortalFlags exitBits = BundyPortalFlags.ExitOnWall | BundyPortalFlags.ExitNoWalk;
        snapshot.Stage = (byte)BundyPortalStage.Entrance;
        snapshot.StageStart = now;
        snapshot.Flags = (byte)(((BundyPortalFlags)snapshot.Flags & exitBits) | PortalEntranceFlags(ring, outside));
        snapshot.EntrancePosition = ring.Position;
        snapshot.EntranceYaw = ring.YawDegrees;
        snapshot.EntranceWidth = ring.WidthMeters;
        WritePortalSnapshotServer(snapshot, "entrance");
        SetPortalBodyHiddenLocal(true);

        SetOutsideState(outside);
        // TryWarpAgentToNavPosition's steps without its recovery warning.
        if (agent != null && agent.enabled)
        {
            try
            {
                if (agent.isOnNavMesh)
                    agent.ResetPath();
                agent.Warp(ring.Position);
            }
            catch (Exception e)
            {
                LogWarning($"[BundyPortal] entrance warp failed: {e.Message}");
            }
        }

        transform.position = ring.Position;
        transform.rotation = Quaternion.Euler(0f, ring.YawDegrees, 0f);
        // Remote peers snap transform, serverPosition, and yaw directly from the Entrance snapshot, so sync
        // local mirrors here without firing UpdateEnemyPositionRpc ahead of the NetworkVariable tick.
        serverPosition = ring.Position;
        _possessedLastSyncedYaw = ring.YawDegrees;
        MarkPossessedPortalCameraSnap();
        if (!_portalSnapshot.Value.Equals(_portalAppliedSnapshot))
            ApplyPortalSnapshotLocal("entrance");
        ResetDirectionalLocomotionSmoothing();
        ResetMovementProgressTracker();
        ParkAgentForPortal();
        ResetPortalStageFlags();
        ClearPortalSearch();
        LogInfo(
            BundyLogCategory.Core,
            0,
            $"[BundyPortal] entrance gen={snapshot.Generation} step={step} pos={FormatVector(ring.Position)} " +
            $"yaw={ring.YawDegrees:F0} width={ring.WidthMeters:F1} fit={ring.Fit} walk={ring.Walks} outside={outside} " +
            $"transit={transitSeconds:F1}s source={_portalSource}");
    }

    private bool UpdatePortalEntrance(BundyPortalSnapshot snapshot, BundyPortalFlags flags, float seconds)
    {
        if (!_portalRevealLogged && !BundyPortalPolicy.BodyHidden(BundyPortalStage.Entrance, seconds))
        {
            _portalRevealLogged = true;
            LogInfo(BundyLogCategory.Core, 0, $"[BundyPortal] revealed gen={snapshot.Generation} source={_portalSource}");
        }

        if (UsesPullStart)
            _portalPullStartOwed = BundyPortalPolicy.PullStartOwed(BundyPortalStage.Entrance, seconds, _portalPullStartOwed, pullStartBegan: false);

        if (!_portalArrivalLinePlayed && BundyPortalPolicy.ArrivalLineDue(BundyPortalStage.Entrance, seconds))
        {
            PlayRandomVocal(BundyAudioCue.Spot);
            _portalArrivalLineAt = Time.time;
            _portalArrivalLinePlayed = true;
            LogInfo(BundyLogCategory.Core, 0, $"[BundyPortal] line gen={snapshot.Generation} source={_portalSource}");
        }

        // WalkMeters stays 0 until the reveal.
        UpdatePortalWalk(BundyPortalEnd.Entrance, snapshot, seconds, (flags & BundyPortalFlags.EntranceNoWalk) == 0);
        if (!BundyPortalPolicy.Through(BundyPortalEnd.Entrance, seconds))
            return true;

        BundyPortalReason reason = _portalReason;
        string source = _portalSource;
        FinishPortalSequence("through", PortalEnding.Through);
        bool began = UsesPullStart && BeginPullStart(GetCurrentHuntTarget());
        if (_isAfterlifePossessed)
            PublishPossessionHudStateServer(force: true);
        LogInfo(
            BundyLogCategory.Core,
            0,
            $"[BundyPortal] through gen={snapshot.Generation} reason={reason} source={source} " +
            $"pullStart={(began ? "began" : _portalPullStartOwed ? "owed" : "none")}");
        return false;
    }

    // Owner: one frame of the walk into the exit ring or out of the entrance ring. A player in the lane latches
    // the stop for the stage; the clock goes on.
    private void UpdatePortalWalk(BundyPortalEnd end, BundyPortalSnapshot snapshot, float seconds, bool walks)
    {
        float walked = BundyPortalPolicy.WalkMeters(end, seconds);
        if (walks && !_portalWalkBlocked && walked > 0f)
        {
            bool exit = end == BundyPortalEnd.Exit;
            Quaternion facing = Quaternion.Euler(0f, exit ? snapshot.ExitYaw : snapshot.EntranceYaw, 0f);
            Vector3 forward = facing * Vector3.forward;
            Vector3 target = exit
                ? Vector3.Lerp(_portalWalkOrigin, snapshot.ExitPosition, walked / BundyPortalPolicy.StepMeters)
                : snapshot.EntrancePosition + forward * walked;
            if (PortalLaneBlocked(target, facing))
            {
                _portalWalkBlocked = true;
            }
            else
            {
                const float walkSpeed = BundyPortalPolicy.StepMeters / BundyPortalPolicy.StepSeconds;
                transform.position = target;
                transform.rotation = facing;
                SetMotionStateIfChanged(BundyAnimatorParams.MotionWalk);
                // The parked agent has no velocity to read, so the step's own speed drives the clip.
                UpdateLocomotionSpeedMultiplierFromSpeed(true, false, walkSpeed);
                UpdateDirectionalLocomotionFromWorldVelocity(forward * walkSpeed, allowDesiredVelocityFallback: false);
                return;
            }
        }

        SetPortalIdleMotion();
    }

    private static bool PortalLaneBlocked(Vector3 floorPoint, Quaternion facing)
    {
        if (StartOfRound.Instance == null)
            return false;

        BundyPortalBox box = BundyPortalPlacementPolicy.BodyBox;
        return Physics.CheckBox(
            floorPoint + facing * new Vector3(box.CentreRight, box.CentreUp, box.CentreForward),
            new Vector3(box.HalfRight, box.HalfUp, box.HalfForward),
            facing,
            StartOfRound.Instance.playersMask,
            QueryTriggerInteraction.Ignore);
    }

    // The drop jump's idle block.
    private void SetPortalIdleMotion()
    {
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
        UpdateLocomotionSpeedMultiplier(false, false);
        UpdateDirectionalLocomotionFromWorldVelocity(Vector3.zero, allowDesiredVelocityFallback: false);
    }

    // Server, the moment he is hidden: the saw stops as on death, a stall is cleared without resuming, the spin
    // stops, and nothing queued plays.
    private void HidePortalSawServer()
    {
        _movementLoopAudioReadyUntil = float.NegativeInfinity;
        SetMovementLoopAudioRequested(false);
        _sawStalled = false;
        _sawStallRecoverAt = 0f;
        SetChainsawPropSpinActive(false, "portal hidden");
        _queuedDialogueAt = float.PositiveInfinity;
    }

    // ---- Finish -------------------------------------------------------------------------------------------------

    /// <summary>
    /// The one end of a portal sequence: through, aborted, or torn down with the Stranger. The saw: only the hide
    /// changes it; at a through the owed pull start restarts it the same frame; an abort before the hide leaves it
    /// untouched; death's own branch closes it.
    /// </summary>
    private void FinishPortalSequence(string reason, PortalEnding ending)
    {
        BundyPortalSnapshot snapshot = _portalSnapshot.Value;
        var stage = (BundyPortalStage)snapshot.Stage;
        if (stage == BundyPortalStage.None)
        {
            if (ending != PortalEnding.Teardown)
                SetPortalBodyHiddenLocal(false);
            return;
        }

        string source = _portalSource;
        if (IsServer)
        {
            if (ending != PortalEnding.Teardown)
            {
                snapshot.Stage = (byte)BundyPortalStage.None;
                if (ending == PortalEnding.Aborted)
                    snapshot.Flags |= (byte)BundyPortalFlags.Aborted;
                snapshot.StageStart = ending == PortalEnding.Through
                    ? snapshot.StageStart + BundyPortalPolicy.EntranceThroughSeconds
                    : FinisherClockNow();
                WritePortalSnapshotServer(snapshot, reason);
            }

            // Every ending, so the gap holds after an abort too.
            _portalLastSequenceEndedAt = Time.time;
            if (ending == PortalEnding.Through)
            {
                _strangerContactAnchorAt = Time.time;
                if (BundyPortalPolicy.StartsLostContactCooldown(_portalReason))
                    _portalLastLostContactThroughAt = Time.time;
            }

            // FinishDropJump's release. A teardown (despawn or destroy) leaves the agent: the instance is going away.
            if (IsOwner && ending != PortalEnding.Teardown)
            {
                if (NavMesh.SamplePosition(transform.position, out NavMeshHit hit, BundyPortalPlacementPolicy.NavSampleRadiusMeters, NavMesh.AllAreas))
                    transform.position = hit.position;
                if (agent != null && agent.enabled)
                {
                    agent.updatePosition = true;
                    try
                    {
                        agent.Warp(transform.position);
                    }
                    catch (Exception e)
                    {
                        LogWarning($"[BundyPortal] release warp failed ({reason}): {e.Message}");
                    }
                }

                UnlockAgentForMovement($"portal {reason}");
                if (_isAfterlifePossessed && agent != null && agent.enabled)
                {
                    agent.stoppingDistance = 0.05f;
                    agent.autoBraking = false;
                }
                ResetDirectionalLocomotionSmoothing();
                ResetMovementProgressTracker();
                SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
            }

            _portalReason = BundyPortalReason.None;
            _portalLanding = null;
            _portalVictim = null;
            _possessedPortalTarget = null;
            _hasPossessedPortalPrecomputedRing = false;
            _possessedPortalPrecomputedOutside = false;
            ClearPortalSearch();
            if (_isAfterlifePossessed)
                PublishPossessionHudStateServer(force: true);
        }

        // A teardown skips it: during OnDestroy the renderer caches can hold destroyed renderers.
        if (ending != PortalEnding.Teardown)
            SetPortalBodyHiddenLocal(false);

        LogInfo(
            BundyLogCategory.Core,
            0,
            $"[BundyPortal] end gen={snapshot.Generation} ending={ending} reason={reason} stage={stage}" +
            (IsServer ? $" source={source}" : string.Empty));
    }

    // Every peer: death ends the sequence like an abort; a despawn or destroy tears it down. Either way the
    // presenter drops this Stranger's portal objects, once.
    private void EndPortalForTeardown(string reason, bool despawning)
    {
        if (_portalTornDown)
            return;

        _portalTornDown = true;
        FinishPortalSequence(reason, despawning ? PortalEnding.Teardown : PortalEnding.Aborted);
        RaisePortalSnapshotApplied(_portalSnapshot.Value, tornDown: true);
    }

    // A listener that throws must not stop a kill, a despawn or a destroy.
    private void RaisePortalSnapshotApplied(BundyPortalSnapshot snapshot, bool tornDown)
    {
        Action<BundyAIBase, BundyPortalSnapshot, bool> handler = PortalSnapshotApplied;
        if (handler == null)
            return;

        try
        {
            handler(this, snapshot, tornDown);
        }
        catch (Exception e)
        {
            LogWarning($"[BundyPortal] snapshot listener failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // ---- Every peer: apply and body state ---------------------------------------------------------------------

    private void ApplyPortalSnapshotLocal(string source)
    {
        BundyPortalSnapshot snapshot = _portalSnapshot.Value;
        bool snapped = BundyPortalSnapshotRules.SnapsToEntrance(
            IsOwner,
            _portalAppliedSnapshot.Generation,
            (BundyPortalStage)_portalAppliedSnapshot.Stage,
            snapshot.Generation,
            (BundyPortalStage)snapshot.Stage);
        if (snapped)
        {
            transform.position = snapshot.EntrancePosition;
            serverPosition = snapshot.EntrancePosition;
            tempVelocity = Vector3.zero;
            transform.rotation = Quaternion.Euler(0f, snapshot.EntranceYaw, 0f);
            targetYRotation = snapshot.EntranceYaw;
            MarkPossessedPortalCameraSnap();
        }

        _portalAppliedSnapshot = snapshot;
        LogInfo(
            BundyLogCategory.Core,
            0,
            $"[BundyPortal] applied gen={snapshot.Generation} stage={(BundyPortalStage)snapshot.Stage} " +
            $"flags={(BundyPortalFlags)snapshot.Flags} source={source} snapped={snapped}");
        RaisePortalSnapshotApplied(snapshot, tornDown: false);
    }

    // Every peer, every frame before the owner gate. With no sequence the snapshot is unchanged, the stage is None
    // and nothing is held, so nothing runs.
    private void UpdatePortalLocal()
    {
        // The owner tick ends the host's sequence; a host that is no longer the owner never reaches it.
        if (IsServer && !IsOwner && PortalSequenceActive)
            FinishPortalSequence("ownership lost", PortalEnding.Aborted);

        BundyPortalSnapshot snapshot = _portalSnapshot.Value;
        if (!snapshot.Equals(_portalAppliedSnapshot))
            ApplyPortalSnapshotLocal("change");

        // Vanilla EnemyAI.Start resets isOutside after the spawn, and the owner's reconcile is suspended during the
        // sequence.
        var stage = (BundyPortalStage)snapshot.Stage;
        if (stage == BundyPortalStage.Entrance)
        {
            bool outside = ((BundyPortalFlags)snapshot.Flags & BundyPortalFlags.OutsideAfterEntrance) != 0;
            if (isOutside != outside)
                SetOutsideState(outside);
        }

        bool hidden = BundyPortalPolicy.BodyHidden(stage, (float)(FinisherClockNow() - snapshot.StageStart));
        if (hidden || PortalBodyStateHeld)
            SetPortalBodyHiddenLocal(hidden);
    }

    // Something the hidden body switched off (the spawn's forced renderers included) is still off.
    private bool PortalBodyStateHeld =>
        _portalBodyHidden || _portalDisabledColliders.Count > 0 || _portalForcedOffRenderers.Count > 0;

    // The hidden state is time-derived: called every frame while hidden, and once to show him again.
    private void SetPortalBodyHiddenLocal(bool hidden)
    {
        if (hidden)
        {
            if (!_portalBodyHidden)
            {
                // The override forces the layer off and refreshes the employee caches once.
                _portalBodyHidden = true;
                EnableEnemyMesh(_enemyMeshRequested);
                GetComponentsInChildren<Behaviour>(true, s_portalBehaviourScratch);
                for (int i = 0; i < s_portalBehaviourScratch.Count; i++)
                {
                    Behaviour behaviour = s_portalBehaviourScratch[i];
                    // Bone-parented blood decals are HDRP DecalProjectors; this project has no HDRP reference.
                    if (behaviour != null && behaviour.enabled &&
                        (behaviour is Light || behaviour.GetType().Name == "DecalProjector"))
                    {
                        behaviour.enabled = false;
                        _portalDisabledBehaviours.Add(behaviour);
                    }
                }

                s_portalBehaviourScratch.Clear();
            }

            // Every frame: re-assert the hidden layer and forceRenderingOff across every child renderer so cameras
            // that render Layer 23 (such as spectator/ghost cameras) and outline passes never draw him while hidden.
            base.EnableEnemyMesh(false);
            ForceOffPortalRenderersLocal();
            DisablePortalCollidersLocal();
            GameObject sackRoot = ResolvePortalSackRoot();
            if (sackRoot != null && sackRoot.activeSelf)
                sackRoot.SetActive(false);
            return;
        }

        if (!PortalBodyStateHeld)
            return;

        if (_portalBodyHidden)
        {
            _portalBodyHidden = false;
            EnableEnemyMesh(_enemyMeshRequested);
            GameObject sackRoot = ResolvePortalSackRoot();
            if (sackRoot != null)
                sackRoot.SetActive(true);
        }

        for (int i = 0; i < _portalDisabledColliders.Count; i++)
        {
            if (_portalDisabledColliders[i] != null)
                _portalDisabledColliders[i].enabled = true;
        }

        for (int i = 0; i < _portalDisabledBehaviours.Count; i++)
        {
            if (_portalDisabledBehaviours[i] != null)
                _portalDisabledBehaviours[i].enabled = true;
        }

        _portalDisabledColliders.Clear();
        _portalDisabledBehaviours.Clear();
        RestorePortalForcedOffRenderers();
    }

    // Hit capsules, the runtime body hitbox and the scan node's collider.
    private void DisablePortalCollidersLocal()
    {
        GetComponentsInChildren<Collider>(true, s_portalColliderScratch);
        for (int i = 0; i < s_portalColliderScratch.Count; i++)
        {
            Collider collider = s_portalColliderScratch[i];
            if (collider != null && collider.enabled)
            {
                collider.enabled = false;
                _portalDisabledColliders.Add(collider);
            }
        }

        s_portalColliderScratch.Clear();
    }

    // Every child renderer stays forced off across all cameras while hidden; only renderers this method flipped
    // are tracked so pre-hidden meshes remain hidden on reveal.
    private void ForceOffPortalRenderersLocal()
    {
        GetComponentsInChildren<Renderer>(true, s_portalRendererScratch);
        for (int i = 0; i < s_portalRendererScratch.Count; i++)
        {
            Renderer renderer = s_portalRendererScratch[i];
            if (renderer != null && !renderer.forceRenderingOff)
            {
                renderer.forceRenderingOff = true;
                if (!_portalForcedOffRenderers.Contains(renderer))
                    _portalForcedOffRenderers.Add(renderer);
            }
        }

        s_portalRendererScratch.Clear();
    }

    private void RestorePortalForcedOffRenderers()
    {
        for (int i = 0; i < _portalForcedOffRenderers.Count; i++)
        {
            if (_portalForcedOffRenderers[i] != null)
                _portalForcedOffRenderers[i].forceRenderingOff = false;
        }

        _portalForcedOffRenderers.Clear();
    }

    // The sack over the original body is not in vanilla's renderer caches.
    private GameObject ResolvePortalSackRoot()
    {
        if (_portalSackRoot == null && _presentation == BundyStrangerPresentation.SackOverOriginalBody)
        {
            BundyStrangerSackMarker marker = GetComponentInChildren<BundyStrangerSackMarker>(true);
            if (marker != null)
                _portalSackRoot = marker.gameObject;
        }

        return _portalSackRoot;
    }

    // From OnNetworkSpawn on every peer. NGO serializes the variables into the spawn message after the server's
    // OnNetworkSpawn, so the first arrival begun here is the value every client spawns with.
    private void OnPortalNetworkSpawn()
    {
        if (IsServer)
        {
            if (_portalArrivalPending)
            {
                _hostUsesPortals = true;
                BeginPortalArrivalServer();
            }
            else
            {
                _hostUsesPortals = HostUsesPortalsNow;
            }
        }

        BundyPortalSnapshot snapshot = _portalSnapshot.Value;
        if (snapshot.Generation == 0)
            return;

        ApplyPortalSnapshotLocal("network spawn");
        if (!BundyPortalPolicy.BodyHidden((BundyPortalStage)snapshot.Stage, (float)(FinisherClockNow() - snapshot.StageStart)))
            return;

        // Hidden before Start builds the renderer caches and a frame can render, so every child renderer is forced
        // off immediately. _portalBodyHidden stays false until the first Update runs the hiding transition (the
        // layer through the override and the behaviour scan); the forced-off renderers remain off until reveal.
        ForceOffPortalRenderersLocal();
        DisablePortalCollidersLocal();
    }

    // Server, in OnNetworkSpawn: the first arrival is an Entrance with no reason. No park here: the agent may not be
    // on the NavMesh yet, and the owner tick parks it every frame.
    private void BeginPortalArrivalServer()
    {
        BundyPortalRing ring = _portalArrival;
        var snapshot = new BundyPortalSnapshot
        {
            Generation = ++_portalGenerationCounter,
            Stage = (byte)BundyPortalStage.Entrance,
            Flags = (byte)PortalEntranceFlags(ring, _portalArrivalOutside),
            StageStart = FinisherClockNow(),
            EntrancePosition = ring.Position,
            EntranceYaw = ring.YawDegrees,
            EntranceWidth = ring.WidthMeters,
        };
        WritePortalSnapshotServer(snapshot, "arrival");

        _portalReason = BundyPortalReason.None;
        _portalSource = "arrival";
        ResetPortalStageFlags();
        _portalArrivalPending = false;
        SetOutsideState(_portalArrivalOutside);
        LogInfo(
            BundyLogCategory.Core,
            0,
            $"[BundyPortal] begin gen={snapshot.Generation} reason=None source=arrival entrance={FormatVector(ring.Position)} " +
            $"yaw={ring.YawDegrees:F0} width={ring.WidthMeters:F1} fit={ring.Fit} walk={ring.Walks} outside={_portalArrivalOutside}");
    }

    // ---- Triggers (DoAIInterval) and the attack hold ------------------------------------------------------------

    // One method, one call site, beside the boundary failsafe. It stamps nothing: a request that never starts
    // leaves no gap and no cooldown. With no spot near the victim and no landing the plan is Defer, so it waits.
    private bool TryPortalLostContactRelocation()
    {
        if (!_hostUsesPortals || PortalPrimaryVictim() == null)
            return false;
        if (!BundyPortalPolicy.LostContactDue(Time.time, _strangerLastSenseContactAt, _strangerContactAnchorAt,
                _portalLastLostContactThroughAt, hunting: _strangerPerceptionState == StrangerPerceptionState.Hunt))
            return false;

        return TryBeginPortalRelocation(BundyPortalReason.LostContact, null);
    }

    // Only a NavMesh-recovery request pends: re-tested each AI interval until it starts or the agent is back on the
    // NavMesh.
    private bool TryStartPendingPortalRelocation()
    {
        if (_portalPendingReason == BundyPortalReason.None)
            return false;

        if (agent == null || !agent.enabled || agent.isOnNavMesh)
        {
            _portalPendingReason = BundyPortalReason.None;
            _portalPendingLanding = null;
            return false;
        }

        return TryBeginPortalRelocation(_portalPendingReason, _portalPendingLanding);
    }

    // No attack, finisher approach or sprint during a sequence or while the arrival's pull start is owed. Once no
    // sequence runs, the owed pull start is the attack opportunity.
    private bool PortalHoldsAttack(PlayerControllerB target, out bool pullStarted)
    {
        pullStarted = false;
        if (BundyPortalPolicy.AttackAllowed(PortalStage, _portalPullStartOwed))
            return false;

        if (_portalPullStartOwed && !PortalSequenceActive)
            pullStarted = BeginPullStart(target);
        return true;
    }

    // From BeginPullStart once its action began: the owed pull start is paid.
    private void NotePortalPullStartBegan()
    {
        _portalPullStartOwed = BundyPortalPolicy.PullStartOwed(PortalStage, 0f, _portalPullStartOwed, pullStartBegan: true);
    }
}
