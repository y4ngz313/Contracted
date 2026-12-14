using System;
using System.Collections.Generic;
using System.Text;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;
using Y4NGZCompany.Facility.Elevators;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZCompany.Escalations.Bundy.AI;

public abstract partial class BundyAIBase
{
    private bool TryRunBatterySabotageRoute()
    {
        bool strangerTargetSheltered = IsStrangerTargetShelteredInClosedShip();
        if (_strangerTargetingActive && !strangerTargetSheltered)
        {
            ExitBatterySabotageRoute(GetStrangerBatterySiegeExitReason());
            return false;
        }

        // Forcing an existing target clears ShipSystems' interruption state.
        if (!BundyShipSystemsBridge.IsBatterySabotageTargetActive(this)
            && !TryForceBatterySabotageForBlockedShipTarget(strangerTargetSheltered))
        {
            ExitBatterySabotageRoute("battery broke");
            return false;
        }

        if (!_strangerTargetingActive &&
            BundyShipSystemsBridge.TryGetBatterySabotageInterruptTarget(this, out PlayerControllerB interruptTarget))
        {
            _batterySabotageRouteActive = false;
            if (BundyShipSystemsBridge.ShouldReleaseBatterySabotageInterrupt(this, interruptTarget))
            {
                BundyShipSystemsBridge.ClearBatterySabotageInterrupt(this);
                ClearBatterySabotagePlayerTarget(interruptTarget);
            }
            else
            {
                EnterBatterySabotageInterrupt(interruptTarget);
                return false;
            }
        }

        if (IsActionLocked())
            return false;

        ClearBatterySabotagePlayerTarget(null, preservePrimaryTarget: true);

        if (!BundyShipSystemsBridge.TryGetBatterySabotageDestination(this, out Vector3 destination))
        {
            ExitBatterySabotageRoute("battery broke");
            return false;
        }

        ExitStrangerShipSiegeFallback("battery siege took over");
        // A switch task or a door saw approach on his way owns his destination from its start to its end, as it
        // does against the pursuit resolver (DoAIInterval): rewriting it every interval would walk him off the
        // stand point.
        if (_doorOpener != null && (_doorOpener.IsWorkingSwitch || _doorOpener.IsApproachingDoorSaw))
        {
            RunBaseAIIntervalIfSafe();
            return true;
        }

        DriveBatterySabotageDestination(destination);
        RunBaseAIIntervalIfSafe();
        return true;
    }

    private bool TryForceBatterySabotageForBlockedShipTarget(bool strangerTargetSheltered)
    {
        PlayerControllerB target = _strangerTargetingActive ? _strangerTarget : _primaryTarget;
        // A sheltered target has already passed both the living and ship checks.
        if (!strangerTargetSheltered && (!PlayerIsAtShip(target) || HasDirectAccessLineToPlayer(target)))
            return false;

        bool wasActive = _batterySabotageRouteActive;
        bool forced = BundyShipSystemsBridge.TryForceBatterySabotageTarget(this);
        if (forced && (!wasActive || Time.time >= _nextBatterySabotageForcedLogAt))
        {
            _nextBatterySabotageForcedLogAt = Time.time + BatterySabotageDiagnosticIntervalSeconds;
            LogInfo($"Battery sabotage forced: target {PlayerLabel(target)} is at the ship with no direct access line.");
        }
        return forced;
    }

    private void ExitBatterySabotageRoute(string reason)
    {
        bool wasActive = _batterySabotageRouteActive;
        _batterySabotageRouteActive = false;
        if (!wasActive)
            return;

        OnBatterySiegeAnimationStopped();
        if (DebugLogs)
            LogInfo($"[BundySiege] route exited reason={reason}");
    }

    private string GetStrangerBatterySiegeExitReason()
    {
        if (!IsLivingPlayer(_strangerTarget))
            return "target died";
        if (!PlayerIsAtShip(_strangerTarget))
            return "target left ship";
        if (StartOfRound.Instance != null && !StartOfRound.Instance.hangarDoorsClosed)
            return "doors opened";
        return "battery broke";
    }

    private bool PlayerIsAtShip(PlayerControllerB player)
    {
        return IsLivingPlayer(player) && (player.isInHangarShipRoom || player.isInElevator);
    }

    private NavMeshPath _shipAccessPath;

    private bool HasDirectAccessLineToPlayer(PlayerControllerB player)
    {
        if (!IsLivingPlayer(player) || !AgentReadyForMovement())
            return true;

        Vector3 destination = player.transform.position;
        if (TryFindNavigationObstacle(destination, player, out _, out _))
            return false;

        try
        {
            NavMeshPath path = _shipAccessPath ??= new NavMeshPath();
            if (agent != null && agent.enabled && agent.isOnNavMesh && agent.CalculatePath(destination, path))
                return path.status == NavMeshPathStatus.PathComplete;
        }
        catch
        {
            return true;
        }

        return true;
    }

    private void EnterBatterySabotageInterrupt(PlayerControllerB interruptTarget)
    {
        if (!IsLivingPlayer(interruptTarget))
            return;

        _primaryTarget = interruptTarget;
        _pursuitZeroTarget = null;
        EnterPursuitMode(PursuitMode.PrimaryStalk, interruptTarget);
        LogInfo($"Battery sabotage interrupt: diverting to {PlayerLabel(interruptTarget)}.");
    }

    private void ClearBatterySabotagePlayerTarget(PlayerControllerB releasedTarget, bool preservePrimaryTarget = false)
    {
        if (_pursuitMode == PursuitMode.NonTargetInterrupt)
        {
            _pursuitZeroTarget = null;
        }

        if (preservePrimaryTarget)
        {
            targetPlayer = null;
            _pursuitMode = PursuitMode.PrimaryStalk;
            return;
        }

        if (releasedTarget == null || _primaryTarget == releasedTarget || targetPlayer == releasedTarget)
        {
            _primaryTarget = null;
            targetPlayer = null;
            _pursuitMode = PursuitMode.PrimaryStalk;
        }
    }

    private void DriveBatterySabotageDestination(Vector3 destination)
    {
        bool wasActive = _batterySabotageRouteActive;
        _batterySabotageRouteActive = true;
        _batterySabotageDestination = destination;

        if (!AgentReadyForMovement())
        {
            if (!wasActive && DebugLogs)
                LogInfo($"[BundySiege] route engaged destination={FormatVector(destination)}");
            StopMovement();
            SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
            return;
        }

        Vector3 resolved = TryGetSmartDestination(destination, out Vector3 smartDestination)
            ? smartDestination
            : ResolveObstacleAwareDestination(destination, null, allowDetour: true);
        _batterySabotageDestination = resolved;
        if (!wasActive && DebugLogs)
            LogInfo($"[BundySiege] route engaged destination={FormatVector(resolved)}");
        float distance = Vector3.Distance(transform.position, resolved);
        if (distance <= StopDistance)
        {
            StopMovement();
            FaceActionPoint(resolved);
            SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
            return;
        }

        bool running = distance > RunThreshold;
        ApplyGaitSpeed(running);
        agent.angularSpeed = AgentAngularSpeedDegrees;
        agent.acceleration = Mathf.Max(agent.acceleration, AgentAcceleration);
        if (!UsesManualTargetFacing)
            agent.updateRotation = !ManualPursuitControlsAgentRotation;
        else
            FaceActionPoint(resolved);

        if (agent.isOnNavMesh)
            agent.isStopped = false;

        movingTowardsTargetPlayer = false;
        moveTowardsDestination = true;
        // Siege layer, not pursuit: the battery route deliberately keeps its own destination write
        // (movement authority, plan step 8, scope boundary).
        SetDestinationToPosition(resolved);
        SetLocalBehaviourState(BehaviourStateTracking);
        SetMotionStateIfChanged(running ? BundyAnimatorParams.MotionRun : BundyAnimatorParams.MotionWalk);
    }

    private void TryEnterNonTargetInterrupt()
    {
        PlayerControllerB interruptTarget = FindNonTargetInterruptPlayer();
        if (interruptTarget == null)
            return;

        _pursuitZeroTarget = interruptTarget;
        _pursuitZeroAttackAttentionUntil = float.NegativeInfinity;
        EnterPursuitMode(PursuitMode.NonTargetInterrupt, interruptTarget);
        LogInfo($"Pursuit 0 interrupt: diverting to {PlayerLabel(interruptTarget)}; returnMode={PursuitMode.PrimaryStalk}.");
    }

    private void TryEnterNonTargetInterruptFromAttack(PlayerControllerB attacker)
    {
        if (!IsHuntCandidate(attacker) || attacker == _primaryTarget)
            return;

        _pursuitZeroTarget = attacker;
        _pursuitZeroAttackAttentionUntil = Time.time + Mathf.Max(0.25f, SightMemoryGraceSeconds);
        EnterPursuitMode(PursuitMode.NonTargetInterrupt, attacker);
        LogInfo(
            $"Pursuit 0 attack interrupt: diverting to {PlayerLabel(attacker)} without changing " +
            $"primary={PlayerLabel(_primaryTarget)}.");
    }

    private void CheckPursuitZeroRelease()
    {
        if (_pursuitMode != PursuitMode.NonTargetInterrupt)
            return;

        if (!IsReachableHuntTarget(_pursuitZeroTarget))
        {
            ExitPursuitZero("non-target dead, gone, or unreachable");
            return;
        }

        if (HasLineOfSightToPlayer(_pursuitZeroTarget, EffectiveNonTargetInterruptRange))
            return;

        if (Time.time <= _pursuitZeroAttackAttentionUntil)
            return;

        ExitPursuitZero("lost direct sight of non-target");
    }

    private void ExitPursuitZero(string reason)
    {
        LogInfo($"Pursuit 0 exit: {reason}.");
        _pursuitZeroTarget = null;
        _pursuitZeroAttackAttentionUntil = float.NegativeInfinity;

        PlayerControllerB nextTarget = null;
        if (_strangerTargetingActive && IsLivingPlayer(_strangerTarget))
        {
            _primaryTarget = _strangerTarget;
            targetPlayer = _strangerTarget;
            nextTarget = _strangerTarget;
            LogInfo($"Pursuit 0 resume: assigned Stranger target {PlayerLabel(nextTarget)} after {reason}.");
        }
        else if (TryPrepareStrangerSnapshotTarget())
        {
            nextTarget = _primaryTarget;
        }

        if (nextTarget == null)
        {
            StopMovement();
            return;
        }

        EnterPursuitMode(PursuitMode.PrimaryStalk, nextTarget);
    }

    private void EnterPursuitMode(PursuitMode mode, PlayerControllerB newTarget)
    {
        PursuitMode previousMode = _pursuitMode;
        PlayerControllerB previousTarget = targetPlayer;

        _pursuitMode = mode;
        targetPlayer = newTarget;

        if (UsesPullStart &&
            (mode == PursuitMode.PrimaryStalk || mode == PursuitMode.NonTargetInterrupt) &&
            (!UsesFiniteMovementLoopAudioWindow || !IsMovementLoopAudioWindowReady()))
        {
            BeginPullStart(newTarget);
        }

        bool pursuitChanged = previousMode != mode || previousTarget != newTarget;
        bool shouldSpotPursuitChange =
            !_strangerTargetingActive ||
            mode == PursuitMode.NonTargetInterrupt;
        if (pursuitChanged && shouldSpotPursuitChange)
            QueueVocal(BundyAudioCue.Spot, DialogueAfterEventDelaySeconds, $"pursuit {mode}");
        if (pursuitChanged &&
            _strangerTargetingActive &&
            IsServer &&
            _movementLoopAudioRequested)
        {
            SetMovementLoopAudioRequested(true, forceUpdate: true);
        }
    }

    private void MarkGrabConnected(PlayerControllerB victim)
    {
        if (!IsLivingPlayer(victim))
            return;

        if (_pursuitMode == PursuitMode.NonTargetInterrupt && victim == _pursuitZeroTarget)
            return;

        if (_strangerTargetingActive && victim == _strangerTarget)
            AcquireStrangerContact(victim.transform.position, "grab connected");
    }

    private void HandleKilledTarget(PlayerControllerB victim, string reason)
    {
        if (victim == null)
            return;

        // #1396 D3: a dead dummy's slot can host a new dummy, which starts with the finisher.
        if (_dummyFinisherFallbackPlayerIndex >= 0 && _dummyFinisherFallbackPlayerIndex == GetPlayerIndex(victim))
            _dummyFinisherFallbackPlayerIndex = -1;

        if (victim == _pursuitZeroTarget && victim != _primaryTarget)
        {
            if (_isAfterlifePossessed)
            {
                _pursuitZeroTarget = null;
                return;
            }
            ExitPursuitZero($"{reason} killed non-target interrupt");
            return;
        }

        if (victim != _primaryTarget)
            return;

        if (_isAfterlifePossessed)
        {
            _primaryTarget = null;
            _pursuitZeroTarget = null;
            targetPlayer = null;
            if (_strangerTargetingActive)
            {
                _strangerTarget = null;
                _hasStrangerLastKnownPosition = false;
                ClearStrangerDestinationOverride();
                ResetStrangerExitLurk();
                _strangerLiveTargetUntil = float.NegativeInfinity;
                _strangerHuntHoldUntil = float.NegativeInfinity;
                _strangerRecentMemoryUntil = float.NegativeInfinity;
                _strangerLastKnownVelocity = Vector3.zero;
            }
            return;
        }

        PlayerControllerB nextTarget = _strangerTargetingActive ? null : SelectRandomLivingPlayer(victim);
        _primaryTarget = nextTarget;
        _pursuitZeroTarget = null;
        if (_strangerTargetingActive)
        {
            _strangerTarget = null;
            _hasStrangerLastKnownPosition = false;
            ClearStrangerDestinationOverride();
            ResetStrangerExitLurk();
            _strangerLiveTargetUntil = float.NegativeInfinity;
            _strangerHuntHoldUntil = float.NegativeInfinity;
            // #307: the pursuit-memory tier refers to a player who no longer exists.
            _strangerRecentMemoryUntil = float.NegativeInfinity;
            _strangerLastKnownVelocity = Vector3.zero;
        }

        if (nextTarget == null)
        {
            targetPlayer = null;
            _pursuitMode = PursuitMode.PrimaryStalk;
            StopMovement();
            LogInfo($"Primary target killed by {reason}; waiting for Stranger director to assign replacement target.");
            return;
        }

        EnterPursuitMode(PursuitMode.PrimaryStalk, nextTarget);
        LogInfo($"Primary target killed by {reason}; new target selected: {PlayerLabel(nextTarget)}.");
    }

    private bool TryBeginAttackOpportunity(PlayerControllerB huntTarget)
    {
        if (PortalHoldsAttack(huntTarget, out bool pullStarted))
            return pullStarted;

        // Chainsaw finishers no longer roll against health. A qualifying landed hit owns one exact
        // six-second window; while it is active, Bundy commits to that victim and either reaches the
        // live front slot or lets the opportunity expire without substituting another basic attack.
        // A window whose finisher can no longer play is released and this opportunity hits normally.
        if (UsesForcedCriticalFinisherGate &&
            TryGetForcedCriticalFinisherTarget(out PlayerControllerB forcedCriticalVictim))
        {
            if (!FinishersEnabled)
            {
                LogAttackGateDiagnostic(
                    $"BundyForcedCritical finisher unavailable for {PlayerLabel(forcedCriticalVictim)}; window released, basic attack.");
                ReleaseForcedCriticalFinisherWindow("finishers unavailable");
            }
            else if (!TryGetCompleteNavigationPathDistanceCached(
                    forcedCriticalVictim.transform.position,
                    out _))
            {
                LogAttackGateDiagnostic(
                    $"BundyForcedCritical no complete path; target={PlayerLabel(forcedCriticalVictim)}.");
                return false;
            }
            else
            {
                BeginForcedCriticalFinisherApproach(forcedCriticalVictim);
                return true;
            }
        }

        if (Time.time < _nextAttackAllowedAt)
            return false;

        // Issue #205 hold, narrowed by #208. The hold now applies to the WIND-DOWN only: sprints that
        // end WITHOUT an attack (target lost, duration cap, force-toggle cleared) still walk out
        // through the authored outro. A RUNNING sprint that has carried him into reach converts
        // directly into the swing instead — the attack supersedes Sprint_Loop from AnyState (upper
        // body), the LungeLowerBody override layer keeps the legs running at his arrival speed, and
        // BeginTimedAction's sprint abandon ends the gait and stamps the cooldown, so one swing plays
        // and the sequence is over. That is the point of the gait: catch fast players and hit them AT
        // speed, not after a stop.
        if (IsSprintHoldingAttacks() && !IsSprintArrivalAttackReady(huntTarget))
        {
            LogAttackGateDiagnostic($"BundyAttackGate held by sprint ({_sprintPhase}); target={PlayerLabel(huntTarget)}.");
            return false;
        }

        if (RequiresActiveMovementLoopAudioForAttacks && !IsMovementLoopAudioWindowReady())
        {
            if (UsesPullStart)
                return BeginPullStart(huntTarget);

            LogAttackGateDiagnostic($"BundyAttackGate blocked; movement-loop audio window is not active for {PlayerLabel(huntTarget)}.");
            return false;
        }

        if (!TryGetCompleteNavigationPathDistanceCached(huntTarget.transform.position, out float distance))
        {
            LogAttackGateDiagnostic($"BundyAttackGate no complete path; target={PlayerLabel(huntTarget)}");
            return false;
        }

        bool finishersReady = FinishersEnabled;

        float attackStartRange = Mathf.Max(BasicAttackRange, GetBasicAttackStartRange(BasicAttackRange));
        if (distance > attackStartRange)
            return false;

        // #1396 D3: a Y4NGZDebugTools dummy goes straight to the paired chainsaw finisher on the
        // first valid opportunity, where a real player would take the basic attack: no basic hit
        // first, no roll, no two-hit gate. The opened window then runs the same approach as a real
        // forced-critical victim (front slot, facing and position tolerance, six seconds, owner-only
        // kill). The dummy probe runs only when the gate is in use; the policy refuses otherwise.
        // When the last window on this dummy went unused, this opportunity is a basic attack and
        // the next one tries the finisher again (BeginBasicAttack clears the fallback).
        bool dummyFinisherCandidate =
            UsesForcedCriticalFinisherGate && BundyDummyVictims.IsLivingHostDummy(huntTarget);
        bool previousDummyWindowUnused =
            dummyFinisherCandidate &&
            _dummyFinisherFallbackPlayerIndex >= 0 &&
            _dummyFinisherFallbackPlayerIndex == GetPlayerIndex(huntTarget);
        if (BundyDummyVictimPolicy.ShouldStartDummyFinisher(
                UsesForcedCriticalFinisherGate,
                finishersReady,
                dummyFinisherCandidate,
                previousDummyWindowUnused) &&
            TryOpenDummyFinisherWindow(huntTarget))
        {
            BeginForcedCriticalFinisherApproach(huntTarget);
            return true;
        }

        if (dummyFinisherCandidate && !finishersReady)
            LogAttackGateDiagnostic($"BundyDummyFinisher unavailable; victim pool not ready for {PlayerLabel(huntTarget)}.");
        else if (previousDummyWindowUnused)
            LogAttackGateDiagnostic(
                $"BundyDummyFinisher fallback to basic attack; previous window ended without a kill for {PlayerLabel(huntTarget)}.");

        if (!BasicActionsEnabled)
            return false;

        if (UsesAttackLunge && distance > BasicAttackRange && !HasClearLungePathTo(huntTarget.transform.position, huntTarget))
        {
            LogAttackGateDiagnostic($"BundyAttackGate lunge blocked; target={PlayerLabel(huntTarget)}, dist={distance:F2}");
            return false;
        }

        // R2 interim, guard 2: let a lateral maneuver settle before swinging out of it. Guard 1 in
        // SelectCombatBehavior stops a circle being chosen while an attack is available, but he can
        // still be mid-circle at a distance where the attack was not yet available and arrive into
        // range during it. Holding the swing for a beat is what separates the sidestep from the lunge
        // visually. Basic attacks only — finishers are far rarer, have never fired in a run, and
        // starving that path further would cost more than it buys.
        if (UsesCombatManeuvers && CombatManeuverAttackGuardEnabled)
        {
            float maneuverDwell = Mathf.Max(0f, CombatManeuverAttackDwellSeconds);
            float sinceManeuver = Time.time - _lastLateralManeuverAt;
            if (maneuverDwell > 0f && sinceManeuver < maneuverDwell)
            {
                LogAttackGateDiagnostic(
                    $"BundyAttackGate held by maneuver dwell; target={PlayerLabel(huntTarget)}, " +
                    $"dist={distance:F2}m, sinceManeuver={sinceManeuver:F2}s, dwell={maneuverDwell:F2}s.");
                return false;
            }
        }

        BeginBasicAttack(
            huntTarget,
            RollComboAttack(CountLivingPlayersNear(transform.position, MultiAttackNearbyRange), distance));
        return true;
    }

    private void LogAttackGateDiagnostic(string message)
    {
        if (!ShouldLog(BundyLogCategory.Combat, 1) || Time.time < _nextAttackGateDiagnosticAt)
            return;

        _nextAttackGateDiagnosticAt = Time.time + AttackGateDiagnosticIntervalSeconds;
        LogDiagnostic(BundyLogCategory.Combat, 1, message);
    }

    private void BeginBasicAttack(PlayerControllerB victim, ComboAttackKind combo = ComboAttackKind.None)
    {
        // #288/#208: latch BEFORE BeginTimedAction, which abandons the sprint. A swing that a
        // RUNNING sprint converted into (IsSprintArrivalAttackReady in TryStartAttack is the only
        // way an attack starts while the gait still owns him) is uninterruptible by the stun tier —
        // the run is already spent, so a stagger here costs the swing it paid for. Cleared with the
        // rest of the attack state in the action cleanup.
        _sprintArrivalAttackActive = _sprintPhase == SprintPhase.Running;
        // #1396 D3: the basic attack owed after an unused dummy window is now under way, so the
        // next opportunity on this dummy tries the finisher again.
        if (_dummyFinisherFallbackPlayerIndex >= 0 && _dummyFinisherFallbackPlayerIndex == GetPlayerIndex(victim))
            _dummyFinisherFallbackPlayerIndex = -1;
        // #2210 D6: first-attack taunt arms only when a basic attack actually lands damage
        // (ResolveBasicAttackImpact) so a whiffed opening swing never taunts at thin air.
        int nearbyLivingPlayerCount = CountLivingPlayersNear(transform.position, MultiAttackNearbyRange);
        // #281/#282: a combo opener uses its sequence's fixed opening swing (chain: pattern[0],
        // spin loop: the spin index) so the sequence is deterministic; everything else keeps the
        // rotation-based selection.
        int comboOpenerIndex = combo != ComboAttackKind.None ? GetComboOpenerAttackIndex(combo) : -1;
        int attackIndex = comboOpenerIndex >= 0
            ? comboOpenerIndex
            : SelectBasicAttackIndex(nearbyLivingPlayerCount, _lastAttackIndex);
        _lastAttackIndex = attackIndex;
        _activeAttackIndex = attackIndex;
        _activeAttackCountsAsGrab = false;
        _activeBasicVictim = victim;
        _activePairedActionId = null;
        _postBasicAttackWalkUntil = 0f;
        ClearBasicAttackContactLatch();
        // #276: fresh contact caches per attack — collider membership and the prop hierarchy are
        // assumed stable only within a single attack window.
        InvalidateAttackContactColliderCache();
        InvalidateRuntimeChainsawPropCache();
        float impactDelay = GetBasicAttackImpactDelay(attackIndex);
        float recoverDelay = GetBasicAttackRecoverDelay(attackIndex);

        BeginTimedAction(
            ActionKind.Attack,
            victim,
            impactDelay,
            recoverDelay,
            recoverDelay);

        // #281/#282: arm AFTER BeginTimedAction (it defensively clears sequence state). The victim
        // field the sequence driver reads (_activeBasicVictim) is already set above.
        if (comboOpenerIndex >= 0)
            ArmComboAttack(combo, attackIndex);

        _attackHitConfirmed = false;
        _hasLastAttackContactPoint = false;
        _attackActiveWindowStartAt = Time.time + Mathf.Max(0f, impactDelay - AttackActiveLeadSeconds);
        _attackActiveWindowEndAt = Time.time + Mathf.Max(impactDelay, impactDelay + AttackActiveTrailSeconds);
        EnterAttackPhase(AttackPhase.Windup, "attack begin");

        // Stage 2: a basic attack lunges.
        // Job 2a item 6: consult the lunge path here too. The gate in TryStartAttack only runs when
        // distance > BasicAttackRange, so an attack started from INSIDE basic range previously lunged
        // without ever checking whether the path was clear. A blocked path still attacks — he is in
        // range, the swing is legitimate — it just does not surge into geometry to get there.
        bool lungePathClear = victim != null && HasClearLungePathTo(victim.transform.position, victim);
        _lungeActive = UsesAttackLunge && lungePathClear;
        if (_lungeActive && victim != null)
        {
            // Commit the lunge to where the player is RIGHT NOW. Job 2a: this aim now re-tracks the live
            // player until AttackLungeCommitFraction of the swing (see MaintainLungeAimTracking), then
            // freezes — so a dodge inside the commit window still makes the lunge miss.
            CommitLungeAim(victim.transform.position);
        }
        else if (UsesAttackLunge && !lungePathClear && DebugLogs)
        {
            LogDiagnostic(
                $"BundyLungeDrive lunge suppressed at attack start; path blocked, target={PlayerLabel(victim)}, " +
                $"dist={(victim != null ? Vector3.Distance(transform.position, victim.transform.position) : -1f):F2}m.");
        }
        PrepareActionMovement(victim);
        // #288: publish eagerly here rather than waiting for the next Update tick — this is the
        // frame the sprint-arrival latch settles, and it is also the frame a swing is
        // most likely to be shot out of.
        MaintainReactionSuppressionMirror();
        // Attack count is the primary combat metric: this line is the denominator for
        // BundyBasicAttackDamage, and neither is judgeable without the other.
        LogInfo(
            BundyLogCategory.Combat,
            0,
            $"BundyAttackStart attackIndex={attackIndex}, target={PlayerLabel(victim)}, " +
            $"dist={(victim != null ? Vector3.Distance(transform.position, victim.transform.position) : -1f):F2}m, " +
            $"impactDelay={impactDelay:F2}s, lunge={_lungeActive}");
        // C3.2: the attack line lands AFTER the windup is visibly underway, not on the trigger
        // frame. Timer-based (animation events are dead): 0.45s clears the animator transition
        // plus the 0.30s lunge plant, and still leads the earliest blade contact (1.17s) by
        // ~0.7s. Queued, not played: priority 4 wins the queue slot over any pending chatter.
        if (IsServer)
            QueueVocal(BundyAudioCue.AttackVocal, AttackVocalWindupDelaySeconds, "attack windup underway");
        // Swing swell: rev the running loop into this swing on every client, from windup until
        // just past the expected contact moment.
        if (IsServer && UsesMovementLoopSwingModulation && !_sawStalled)
            PulseChainsawSwellClientRpc(impactDelay + 0.3f);
        PlayAttack(attackIndex);
    }

    private void BeginForcedCriticalFinisherApproach(PlayerControllerB victim)
    {
        float remaining = GetForcedCriticalFinisherRemainingSeconds(victim);
        if (!IsLivingPlayer(victim) || remaining <= 0f)
            return;

        _finisherLungeActive = true; // existing routing flag; this path uses controlled catch-up, not an attack lunge
        _lungeActive = false;
        ClearLungeAim();
        _finisherLungeUntil = Time.time + remaining;
        _activeFinisherVictim = victim;
        _activeAttackIndex = -1;
        _activeAttackCountsAsGrab = false;
        _activeFinisherVictimPaired = false;
        CaptureForcedCriticalFinisherApproachForward(victim);

        BeginTimedAction(ActionKind.Finisher, victim, 0f, remaining, remaining);
        MaintainForcedCriticalFinisherApproach();
    }

    // Per-frame while closing on a forced-critical finisher victim.
    private void MaintainFinisherLunge()
    {
        MaintainForcedCriticalFinisherApproach();
    }

    private void MaintainForcedCriticalFinisherApproach()
    {
        PlayerControllerB victim = _activeFinisherVictim;
        float remaining = GetForcedCriticalFinisherRemainingSeconds(victim);
        if (!IsLivingPlayer(victim) || remaining <= 0f || Time.time >= _finisherLungeUntil)
        {
            _finisherLungeActive = false;
            _lungeActive = false;
            CompleteAction("forced-critical finisher window expired");
            return;
        }

        if (!TryGetForcedCriticalFinisherFrontSlot(victim, out Vector3 frontSlot))
        {
            HoldAgentWithoutReset();
            return;
        }

        FaceActionTarget(victim, ManualActionTurnSpeedDegrees);

        Vector3 positionDelta = frontSlot - transform.position;
        positionDelta.y = 0f;
        Vector3 toVictim = victim.transform.position - transform.position;
        toVictim.y = 0f;
        float yawError = toVictim.sqrMagnitude > 0.0001f
            ? Mathf.Abs(Vector3.SignedAngle(transform.forward, toVictim.normalized, Vector3.up))
            : 0f;
        bool snapMeasured = TryMeasurePendingFinisherRootSnap(victim, out Vector3 pendingSnap);
        float pendingSnapDistance = snapMeasured ? pendingSnap.magnitude : float.PositiveInfinity;
        if (positionDelta.magnitude <= ForcedCriticalFinisherPositionTolerance &&
            yawError <= ForcedCriticalFinisherYawToleranceDegrees &&
            pendingSnapDistance <= ForcedCriticalFinisherPositionTolerance)
        {
            HoldAgentWithoutReset();
            // #1746 SP7: keep the six-second hold/expiry when every animated body sweep is blocked.
            if (!HasChainsawFinisherClearance(victim))
                return;

            _finisherLungeActive = false;
            _lungeActive = false;
            BeginFinisher(victim);
            return;
        }

        DriveForcedCriticalFinisherFrontSlot(frontSlot);
    }

    private bool TryGetForcedCriticalFinisherFrontSlot(PlayerControllerB victim, out Vector3 frontSlot)
    {
        frontSlot = transform.position;
        if (!IsLivingPlayer(victim))
            return false;

        if (!_hasForcedCriticalApproachForward)
            CaptureForcedCriticalFinisherApproachForward(victim);

        Vector3 desired = victim.transform.position +
            _forcedCriticalApproachForward * GetPairedFinisherRootBackoff();
        desired = ResolveGroundedPairedRoot(desired, victim);
        return TryResolveNavigableDestination(desired, out frontSlot);
    }

    private void CaptureForcedCriticalFinisherApproachForward(PlayerControllerB victim)
    {
        Vector3 victimForward = victim != null ? victim.transform.forward : Vector3.forward;
        victimForward.y = 0f;
        if (victimForward.sqrMagnitude < 0.001f)
            victimForward = Vector3.forward;
        victimForward.Normalize();

        Vector3 victimToBundy = victim != null
            ? transform.position - victim.transform.position
            : victimForward;
        victimToBundy.y = 0f;
        if (victimToBundy.sqrMagnitude < 0.001f)
            victimToBundy = victimForward;
        victimToBundy.Normalize();

        float frontDot = Vector3.Dot(victimForward, victimToBundy);
        if (frontDot >= ForcedCriticalFinisherFrontArcMinDot)
        {
            _forcedCriticalApproachForward = victimToBundy;
        }
        else
        {
            Vector3 lateral = victimToBundy - victimForward * frontDot;
            lateral.y = 0f;
            if (lateral.sqrMagnitude < 0.001f)
            {
                _forcedCriticalApproachForward = victimForward;
            }
            else
            {
                lateral.Normalize();
                float lateralWeight = Mathf.Sqrt(
                    Mathf.Max(0f, 1f - ForcedCriticalFinisherFrontArcMinDot * ForcedCriticalFinisherFrontArcMinDot));
                _forcedCriticalApproachForward =
                    (victimForward * ForcedCriticalFinisherFrontArcMinDot + lateral * lateralWeight).normalized;
            }
        }

        _hasForcedCriticalApproachForward = true;
    }

    private void DriveForcedCriticalFinisherFrontSlot(Vector3 frontSlot)
    {
        if (!AgentReadyForMovement())
        {
            HoldAgentWithoutReset();
            return;
        }

        float distance = Vector3.Distance(transform.position, frontSlot);
        if (distance <= ForcedCriticalFinisherPositionTolerance)
        {
            HoldAgentWithoutReset();
            return;
        }

        agent.speed = Mathf.Max(WalkSpeed, RunSpeed);
        agent.angularSpeed = AgentAngularSpeedDegrees;
        agent.acceleration = Mathf.Max(agent.acceleration, AgentAcceleration);
        agent.updateRotation = false;
        agent.stoppingDistance = Mathf.Max(0.02f, ForcedCriticalFinisherPositionTolerance * 0.25f);
        agent.isStopped = false;
        movingTowardsTargetPlayer = false;
        moveTowardsDestination = true;
        SetDestinationToPosition(frontSlot);
        HoldLocomotionIntent(0.25f);
        SetLocalBehaviourState(BehaviourStateTracking);
    }

    private void BeginFinisher(PlayerControllerB victim)
    {
        int bodyIndex = SelectFinisherBodyIndex(_lastFinisherBodyIndex);
        int entryIndex = SelectFinisherEntryIndex(bodyIndex);
        _lastFinisherBodyIndex = bodyIndex;
        _activeAttackIndex = -1;
        _activeAttackCountsAsGrab = true;
        _activeFinisherVictim = victim;
        _activeFinisherEntryIndex = entryIndex;
        _activeFinisherBodyIndex = bodyIndex;
        _activeFinisherVictimPaired = false;
        _activeChainsawFinisherUsesInteractions = false;
        _activePairedActionId = null;

        // #1702 S11 D1: BeginTimedAction captures this finisher's server-clock start once; the
        // snapshot, both begin RPCs, the local begin and every milestone below reuse it.
        BeginTimedAction(
            ActionKind.Finisher,
            victim,
            FinisherImpactFallbackSeconds,
            FinisherEndFallbackSeconds,
            FinisherEndFallbackSeconds,
            BundyFinisherTimeline.GrabFallbackSeconds);

        _grabbedTarget = victim;
        PreparePairedFinisherMovement(victim);
        bool victimReady = IsPairedFinisherVictimReady(victim, entryIndex, bodyIndex);
        if (victimReady)
            SnapRootToPairedFinisherVictim(victim);
        _activeFinisherVictimPaired = TryBeginPairedFinisher(victim, entryIndex, bodyIndex);
        if (_activeFinisherVictimPaired)
        {
            BeginPairedActionRootLock(transform.position, transform.rotation);
            ConfigurePairedFinisherTiming(_activePairedActionId, bodyIndex);
        }
        ShowFinisherProp(bodyIndex);
        // #1702 S11 D2: a paired finisher's attacker belongs to the presentation begin (the
        // ServerTime sampler, else its one trigger fallback). Only an unpaired finisher triggers here.
        if (!_activeFinisherVictimPaired)
            PlayFinisherAnimation(entryIndex, bodyIndex);
        if (DebugLogs)
        {
            LogInfo(
                $"BundyFinisherFlow start: target={PlayerLabel(victim)}, selectedActionId='{_activePairedActionId ?? "<none>"}', " +
                $"entryIndex={entryIndex}, bodyIndex={bodyIndex}, victimReady={victimReady}, " +
                $"BeginPairedFinisherReturned={_activeFinisherVictimPaired}, " +
                $"animator={FormatAnimatorIdentity(creatureAnimator)}.");
        }
    }

    private bool TryMeasurePendingFinisherRootSnap(PlayerControllerB victim, out Vector3 delta)
    {
        delta = Vector3.zero;
        if (!IsLivingPlayer(victim))
            return false;

        Vector3 forward = transform.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude < 0.001f)
        {
            forward = victim.transform.position - transform.position;
            forward.y = 0f;
        }
        if (forward.sqrMagnitude < 0.001f)
            forward = Vector3.forward;
        forward.Normalize();

        Vector3 desired = victim.transform.position - forward * GetPairedFinisherRootBackoff();
        desired = ResolveGroundedPairedRoot(desired, victim);
        delta = desired - transform.position;
        return IsFinite(delta);
    }

    private bool BeginPullStart(PlayerControllerB target)
    {
        if (IsActionLocked() || PortalSequenceActive)
            return false;

        // Freshly stalled saw dwells (idle loop audible, stall readable) before the pull.
        if (_sawStalled && Time.time < _sawStallRecoverAt)
            return false;

        BeginTimedAction(ActionKind.PullStart, target, 0f, PullStartFallbackSeconds, PullStartFallbackSeconds);
        NotePortalPullStartBegan();
        _pullStartClipSeen = false;
        _pullStartRetimed = false;
        PlayPullStartAnimation();
        SetChainsawPropSpinActive(true, "pull start");
        // C4.1: the pull-start cue fires on EVERY pull start; the per-cue dedup window collapses
        // same-beat double-fires into one. #293: it fires BEFORE the movement-loop window request
        // on purpose — both fan out over ordered ClientRpcs, and each client's running-loop start
        // defers to the catch clip's latched tail, so the clip RPC must land first.
        if (PullStartAudioCue.HasValue)
            PlayRandomBundyAudio(PullStartAudioCue.Value, ChainsawAudioVolume, 0.98f, 1.02f);
        bool startedMovementLoop = StartsMovementLoopAudioOnPullStart && TryStartMovementLoopAudioWindow("pull start");
        // C4.4 (cheap character pass): an exertion grunt on the yank. Vocal-channel priority 0, so
        // it politely yields if he is mid-line. Works with a null hunt target (stall watchdog path).
        if (IsServer)
            PlayRandomVocal(BundyAudioCue.Grunt);
        LogInfo($"PullStart: target={PlayerLabel(target)}, movementLoopWindow={startedMovementLoop}, readyFor={Mathf.Max(0f, _movementLoopAudioReadyUntil - Time.time):F2}s.");
        return true;
    }

    // ---- Door saw ----------------------------------------------------------------------------------
    // The opener's locked-door cuts (BundyDoorOpener, BundyDoorSawRules): the swing saw, one double swing held
    // against a locked door that gates his route, and the hinge saw, the blade jammed into a hinged leaf's
    // hinges and the leaf kicked off, both timed and completed by the opener. Owner and host only; clients see
    // the attack through the networked attack trigger and the cut through the saw contact.
    private const int DoorSawAttackIndex = 3;
    private const int HingeSawAttackIndex = 4;
    // The stand approaches' agent stop: the pursuit's StopDistance would park him short of the blade's reach
    // or of a control's stand point.
    private const float DoorSawApproachStopMetres = 0.1f;
    private Vector3 _doorSawFacePoint;

    private static int DoorSawAttack(BundyDoorSawKind kind) =>
        kind == BundyDoorSawKind.Hinge ? HingeSawAttackIndex : DoorSawAttackIndex;

    // A door saw's own clock: its first blade contact, and its end (the swing saw completes there; the hinge
    // saw's action ends there, after its kick).
    internal float DoorSawSeconds(BundyDoorSawKind kind) => GetBasicAttackRecoverDelay(DoorSawAttack(kind));
    internal float DoorSawContactStartSeconds(BundyDoorSawKind kind) => GetBasicAttackImpactDelay(DoorSawAttack(kind));

    // The blade's reach: half a contact radius inside the swing's contact sphere, the lunge standoff's
    // own derivation without its live dial.
    internal float DoorSawReachMetres => BasicAttackContactForwardOffset + BasicAttackContactRadius * 0.5f;

    // The swing's contact center: in front of him at the blade's height.
    internal Vector3 DoorSawContactCenter =>
        transform.position + Vector3.up * BasicAttackContactVerticalOffset + transform.forward * BasicAttackContactForwardOffset;

    internal bool IsDoorSawRunning => _actionKind == ActionKind.DoorSaw && !isEnemyDead;

    // What ended a door saw the opener did not complete, for its log line.
    internal string DoorSawInterruption =>
        isEnemyDead ? "death" :
        _rigCaptured ? "rig capture" :
        _stunHoldActive ? "stun hold" :
        _staggerKnockdownActive ? "knockdown" :
        _actionKind == ActionKind.None ? "the action's fallback end" :
        _actionKind.ToString();

    internal bool IsFreeForDoorSaw()
    {
        return IsOwner && IsServer && !isEnemyDead && !_rigCaptured &&
            !IsActionLocked() &&
            _sprintPhase == SprintPhase.None &&
            !_stunHoldActive && !_knockdownRootPinActive && !_pairedActionRootLockActive &&
            !IsTurnClipRootLockActive() && !IsDropJumpActive() && !_possessedJumpActive && !PortalSequenceActive &&
            !_lungeActive && !_finisherLungeActive && !_batterySiegeSwingPoseActive;
    }

    // The blade bar's end farthest from his root, where the cut follows the swing.
    internal bool TryGetDoorSawBladeTip(out Vector3 tip)
    {
        tip = Vector3.zero;
        if (_chainsawBladeHitbox == null || !_chainsawBladeHitbox.TryGetBladeSegment(out Vector3 start, out Vector3 end, out _))
            return false;

        Vector3 root = transform.position;
        tip = (end - root).sqrMagnitude >= (start - root).sqrMagnitude ? end : start;
        return true;
    }

    // Owner: walks him onto a stand point with the approach's close stop: the door saw's approach and the
    // switch task's. Never while an action owns his body: the destination would release an agent the action
    // stopped.
    internal void DriveStandApproach(Vector3 standPoint)
    {
        if (IsActionLocked() || agent == null || !agent.enabled)
            return;

        agent.stoppingDistance = DoorSawApproachStopMetres;
        IssueRawAgentDestination(standPoint);
    }

    // Owner and host: starts the saw against facePoint, the door at the blade's height. The hinge saw first sets
    // his root onto its stand point, and the face point (the hinges) squares him to the door. An engine that is
    // not running is pulled first: the pull start begins instead and the opener retries once he is free.
    internal bool TryBeginDoorSaw(BundyDoorSawKind kind, Vector3 facePoint, Vector3 stand)
    {
        if (!IsFreeForDoorSaw())
            return false;

        if (!IsMovementLoopAudioWindowReady())
        {
            if (UsesPullStart)
                BeginPullStart(GetCurrentHuntTarget());
            return false;
        }

        float sawSeconds = DoorSawSeconds(kind);
        float actionSeconds = sawSeconds + BundyDoorSawRules.ActionFallbackMarginSeconds;
        if (kind == BundyDoorSawKind.Hinge)
            WarpAgentTo(stand);
        BeginTimedAction(ActionKind.DoorSaw, null, 0f, actionSeconds, actionSeconds);
        _doorSawFacePoint = facePoint;
        StopMovement();
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
        FaceActionPoint(facePoint);
        PlayAttack(DoorSawAttack(kind));
        // The engine already runs (its window was ready above): the window only grows to cover the saw, so
        // the looping clip carries on without a restart.
        _movementLoopAudioReadyUntil = Mathf.Max(_movementLoopAudioReadyUntil, Time.time + actionSeconds);
        // The hinge saw's swell lasts while the blade is in the hinges.
        if (UsesMovementLoopSwingModulation)
            PulseChainsawSwellClientRpc(kind == BundyDoorSawKind.Hinge ? BundyDoorSawRules.HingeSawContactEndSeconds : sawSeconds);
        PlayRandomVocal(BundyAudioCue.AttackVocal);
        return true;
    }

    // Owner: ends the door saw. A running saw ends through the action exit, which ends the cut and hands
    // the agent back; otherwise only the approach's close stop is handed back.
    internal void EndDoorSaw(string reason)
    {
        if (IsDoorSawRunning)
            CompleteAction(reason);
        else
            RestoreStopDistance();
    }

    // Owner: hands the pursuit's agent stop back after a stand approach (DriveStandApproach).
    internal void RestoreStopDistance()
    {
        if (agent == null || !agent.enabled)
            return;

        if (_isAfterlifePossessed)
        {
            agent.stoppingDistance = 0.05f;
            agent.autoBraking = false;
            return;
        }

        agent.stoppingDistance = StopDistance;
        agent.autoBraking = true;
        agent.angularSpeed = AgentAngularSpeedDegrees;
        if (!UsesManualTargetFacing)
            agent.updateRotation = !ManualPursuitControlsAgentRotation;
    }

    // ---- C4.3 pull-start completion synthesis --------------------------------------------------
    // Animation events are globally dead on Bundy clips (r40 rebake), so the action always ran the
    // flat 3.25s PullStartFallbackSeconds regardless of the clip. Normalized-time synthesis instead:
    // once the Chainsaw_PullStart* clip is observed on layer 0, the action
    // window is retimed to the REAL clip length, and completion fires when the state's normalized
    // time crosses the threshold (or the animator transitions out). The 3.25s fallback survives
    // only as the safety net for "trigger never landed". Owner-only (action state is owner
    // authority); runs immediately before UpdateActionFallbacks in Core.Update.
    private const float PullStartClipCompleteNormalizedTime = 0.96f;
    private const float PullStartClipEndTailSeconds = 0.15f;
    private const float PullStartMaxRetimedSeconds = 6f; // sanity clamp on clip-driven retimes
    private bool _pullStartClipSeen;
    private bool _pullStartRetimed;

    private void UpdatePullStartCompletion()
    {
        if (_actionKind != ActionKind.PullStart)
            return;
        if (creatureAnimator == null || creatureAnimator.runtimeAnimatorController == null ||
            creatureAnimator.layerCount <= 0)
        {
            return; // fallback timer still guards the exit
        }

        string baseClip = GetBaseLayerClip();
        bool inPullStartClip = baseClip.IndexOf("PullStart", StringComparison.OrdinalIgnoreCase) >= 0;

        if (inPullStartClip)
        {
            _pullStartClipSeen = true;
            float clipLength = _baseLayerClipLength;
            if (!_pullStartRetimed && clipLength > 0.2f)
            {
                _pullStartRetimed = true;
                float retimedEnd = _actionStartedAt +
                    Mathf.Min(clipLength + PullStartClipEndTailSeconds, PullStartMaxRetimedSeconds);
                LogInfo(
                    $"PullStart retimed to clip: length={clipLength:F2}s, " +
                    $"ends in {retimedEnd - Time.time:F2}s (dead {PullStartFallbackSeconds:F2}s fallback window bypassed).");
                _actionRecoverFallbackAt = retimedEnd;
            }

            if (creatureAnimator.GetCurrentAnimatorStateInfo(0).normalizedTime >= PullStartClipCompleteNormalizedTime)
                CompleteAction("pull start clip complete");
            return;
        }

        // Transitioned out of the clip (controller-driven exit) — that IS the completion event.
        if (_pullStartClipSeen)
            CompleteAction("pull start clip exited");
    }

    private void SetChainsawPropSpinActive(bool active, string reason)
    {
        if (_chainsawPropSpin == null)
            _chainsawPropSpin = GetComponentInChildren<BundyChainsawPropSpin>(true);

        if (_chainsawPropSpin != null)
            _chainsawPropSpin.SetSpinning(active, reason);
        else if (DebugLogs)
            LogWarning($"Chainsaw prop spin component missing; active={active}, reason={reason}.");
    }

    private bool IsMovementLoopAudioWindowReady()
    {
        // A stalled saw can never attack; the hunt loop routes to PullStart instead (dwell-gated).
        if (_sawStalled)
            return false;

        if (!UsesFiniteMovementLoopAudioWindow)
            return true;

        return Time.time < _movementLoopAudioReadyUntil;
    }

    private void BeginSawStall(string reason)
    {
        if (!UsesSawStallCycle || !UsesPullStart || _sawStalled || _isAfterlifePossessed)
            return;

        _sawStalled = true;
        _sawStalledAt = Time.time;
        _sawStallRecoverAt = Time.time + SawStallDwellSeconds;
        SetChainsawPropSpinActive(false, $"saw stalled: {reason}");
        // MovementLoopAudioCue is state-dependent; force the RPC so the running->idle switch is
        // audible at the contact moment instead of waiting for the next state edge.
        if (IsServer)
            SetMovementLoopAudioRequested(true, forceUpdate: true);
        LogInfo($"Saw stalled ({reason}); idle loop until pull start, dwell={SawStallDwellSeconds:F2}s.");
    }

    private void EndSawStall(string reason)
    {
        if (!_sawStalled)
            return;

        _sawStalled = false;
        _sawStallRecoverAt = 0f;
        if (IsServer && MovementLoopAudioCue.HasValue && IsMovementLoopAudioWindowReady())
            SetMovementLoopAudioRequested(true, forceUpdate: true);
        LogInfo($"Saw stall ended ({reason}); running loop resumed.");
    }

    // C1.1 (2026-07-30): a stalled saw could persist indefinitely outside the hunt loop.
    // BeginPullStart was only reachable from EnterPursuitMode and TryBeginAttackOpportunity — both
    // hunt-loop paths — so a wall-hit stall that carried into SEARCH/TRACK never cleared (observed:
    // 105s stalled, attacks hard-blocked the whole window via IsMovementLoopAudioWindowReady, and
    // two HUNT acquires with an IDLE saw loop because MovementLoopAudioCue is stall-derived). This
    // watchdog runs regardless of perception state: once the stall dwell plus a short grace has
    // elapsed with no pull-start attempt, he pulls the cord wherever he is. The grace gives the
    // hunt loop first crack so in-combat pull-starts keep their existing timing; the guarantee is
    // that _sawStalled never outlives dwell+grace (~2.3s) without a pull-start attempt or a logged
    // hold.
    // Config-backed since wave 2 (Audio/SawStallRecoveryGraceSeconds, default preserved at 1.5).
    private static float SawStallRecoveryWatchdogGraceSeconds =>
        BundyPlugin.ModConfig?.SawStallRecoveryGraceSeconds?.Value ?? 1.5f;
    private float _sawStalledAt;
    private float _nextSawStallHoldLogAt;

    private void MaybeRecoverStalledSaw()
    {
        if (!_sawStalled || !UsesPullStart || !IsOwner || isEnemyDead)
            return;

        if (Time.time < _sawStallRecoverAt + SawStallRecoveryWatchdogGraceSeconds)
            return;

        // Never while another system owns the root (same guard list as TryBeginDropDownFollow):
        // these windows are all sub-second, so the stall guarantee still holds.
        if (_lungeActive || _finisherLungeActive || _pairedActionRootLockActive || IsTurnClipRootLockActive() || IsDropJumpActive())
            return;

        if (IsActionLocked())
        {
            // An action (stagger, an attack, an in-flight pull) legitimately owns him; the stall is
            // being HELD, not leaked. Say so instead of holding silently (2s throttle).
            if (Time.time >= _nextSawStallHoldLogAt)
            {
                _nextSawStallHoldLogAt = Time.time + 2f;
                LogInfo(
                    $"Saw stall held: action={_actionKind} owns Bundy, " +
                    $"stalledFor={Time.time - _sawStalledAt:F1}s; pull start deferred until the action releases.");
            }
            return;
        }

        if (BeginPullStart(GetCurrentHuntTarget()))
            LogInfo($"Saw stall watchdog pull start: stalledFor={Time.time - _sawStalledAt:F1}s (recovered outside the hunt loop).");
    }

    private bool TryStartMovementLoopAudioWindow(string reason)
    {
        if (!UsesFiniteMovementLoopAudioWindow)
            return false;

        BundyAudioCue? loopCue = MovementLoopAudioCue;
        if (!loopCue.HasValue)
            return false;

        float duration = GetMovementLoopAudioWindowSeconds(loopCue.Value);
        _movementLoopAudioReadyUntil = Time.time + duration;
        SetMovementLoopAudioRequested(true, true);
        LogInfo($"Movement loop audio window start: cue={loopCue.Value}, duration={duration:F2}s, reason={reason}.");
        return true;
    }

    private float GetMovementLoopAudioWindowSeconds(BundyAudioCue cue)
    {
        if (!MovementLoopAudioClipLoops)
        {
            AudioClip clip = BundyAudioCatalog.GetClip(cue, 0);
            if (clip != null && clip.length > 0.1f)
                return clip.length;
        }

        return Mathf.Max(0.5f, MovementLoopAudioWindowFallbackSeconds);
    }

    private void BeginTimedAction(
        ActionKind kind,
        PlayerControllerB target,
        float impactDelay,
        float recoverDelay,
        float hardEndDelay,
        double finisherGrabDelay = double.PositiveInfinity)
    {
        // A stagger, stun hold, knockdown or pull start replaces the action without CompleteAction, so
        // the replaced action's saw contact ends here.
        EndSawContact("new action");

        if (kind != ActionKind.None)
            StopPursuitSearchIfActive();

        // Issue #205: drop the sprint at action START, not at action end. Every action state enters
        // from AnyState, so the Base Layer has already left the gait — but DoAIInterval returns early
        // while an action is locked, so UpdateSprintState never runs and the bool would stay true for
        // the whole swing. It would then still be true when the attack's own exit transition reached
        // Idle/RunForward, and those states enter the sprint on exactly that bool: he would relaunch
        // into a sprint intro for the frame or two before the completion hook cleared it.
        if (kind != ActionKind.None && _sprintPhase != SprintPhase.None)
        {
            // #208: an attack starting out of a RUNNING sprint is the arrival conversion, not a
            // failure case — name it so the log reads as the designed sequence.
            AbandonSprint(kind == ActionKind.Attack && _sprintPhase == SprintPhase.Running
                ? "sprint arrival converted into the swing (#208)"
                : "action started: " + kind);
        }

        // #281: any new action supersedes a live chain — a stagger mid-chain must not leave reps
        // queued to fire into the stagger's animator states. The chain opener re-arms after this.
        ClearChainAttack();

        // Defensive: a new action, including a retriggered stagger, must never inherit the previous
        // stagger's animator speed or agent hold.
        RestoreStaggerAnimatorSpeed();
        _staggerKnockdownActive = false;
        ReleaseStaggerAgentStop();

        _actionKind = kind;
        _actionTarget = target;
        _activeActionSuppressDamage = false;
        _grabbedTarget = null;
        _actionGrabResolved = kind != ActionKind.Finisher;
        _actionImpactResolved = impactDelay <= 0f;
        _actionRecoverResolved = false;
        _actionStartedAt = Time.time;
        _dispatchingAttackImpactFallback = false;
        _chainsawWallImpactResolved = false;
        _finisherBloodVisualStarted = false;
        _finisherBloodVisualPlayedLocal = false;
        if (kind == ActionKind.Finisher)
        {
            // #1702 S11 D1: a finisher's grab/blood/kill/recover are offsets from one server-clock
            // start, never Time.time stamps; ConfigurePairedFinisherTiming swaps in the catalog's.
            _finisherTimeline = BundyFinisherTimeline.Unpaired(
                FinisherClockNow(),
                impactDelay > 0f ? impactDelay : double.PositiveInfinity,
                Mathf.Max(0.01f, recoverDelay > 0f ? recoverDelay : hardEndDelay),
                finisherGrabDelay);
            _actionImpactFallbackAt = float.PositiveInfinity;
            _actionRecoverFallbackAt = float.PositiveInfinity;
        }
        else
        {
            _actionImpactFallbackAt = impactDelay > 0f ? Time.time + impactDelay : float.PositiveInfinity;
            _actionRecoverFallbackAt = recoverDelay > 0f ? Time.time + recoverDelay : Time.time + hardEndDelay;
        }

        bool keepMovementLoopThroughAttackWindup =
            kind == ActionKind.Attack &&
            KeepMovementLoopAudioUntilBasicAttackImpact &&
            _movementLoopAudioRequested;

        if (kind != ActionKind.None && !keepMovementLoopThroughAttackWindup && !UsesFiniteMovementLoopAudioWindow)
            SetMovementLoopAudioRequested(false);
    }

    private void ConfigurePairedFinisherTiming(string actionId, int bodyIndex)
    {
        if (string.IsNullOrEmpty(actionId) ||
            !BundyPairedActionCatalog.TryGet(actionId, out BundyPairedActionDefinition action) ||
            action == null)
        {
            return;
        }

        // Same start, catalog duration and variant kill time (bodyIndex is the one the finisher
        // snapshot carries): the server's action and every client's presentation resolve the
        // identical timeline (ResolveFinisherTimeline).
        _finisherTimeline = BundyFinisherTimeline.FromCatalog(_finisherTimeline.Start, action.duration, bodyIndex);

        LogDiagnostic(
            $"Paired finisher timing '{actionId}': start={_finisherTimeline.Start:F3}, duration={_finisherTimeline.Duration:F2}s, " +
            $"bloodDelay={_finisherTimeline.BloodDelay:F2}s, killDelay={_finisherTimeline.KillDelay:F2}s, " +
            $"recoverDelay={_finisherTimeline.RecoverDelay:F2}s, grabDelay={_finisherTimeline.GrabDelay:F2}s.");
    }

    private void UpdateActionFallbacks()
    {
        if (_actionKind == ActionKind.None)
            return;

        if (_actionKind == ActionKind.Finisher)
        {
            UpdateFinisherTimelineFallbacks();
            return;
        }

        if (!_actionImpactResolved && Time.time >= _actionImpactFallbackAt)
        {
            if (_actionKind == ActionKind.Attack)
            {
                _dispatchingAttackImpactFallback = true;
                OnAttackImpact();
                _dispatchingAttackImpactFallback = false;
            }
            else
                _actionImpactResolved = true;
        }

        if (_actionRecoverResolved || Time.time < _actionRecoverFallbackAt)
            return;

        switch (_actionKind)
        {
            case ActionKind.Attack:
                OnAttackRecover();
                break;
            default:
                CompleteAction("fallback end");
                break;
        }
    }

    // #1702 S11 D1: the owner's finisher milestones, against the server clock. Shipped finisher
    // clips carry no AnimationEvents, so these are the live path, not a fallback.
    private void UpdateFinisherTimelineFallbacks()
    {
        double now = FinisherClockNow();
        if (!_actionGrabResolved && _finisherTimeline.IsDue(now, BundyFinisherMilestone.Grab))
            OnFinisherGrab();

        if (_actionKind == ActionKind.Finisher &&
            !_finisherBloodVisualStarted &&
            _finisherTimeline.IsDue(now, BundyFinisherMilestone.Blood))
        {
            PlayerControllerB victim = _activeFinisherVictim ?? _grabbedTarget ?? _actionTarget;
            TryStartFinisherBlood(victim);
        }

        if (_actionKind == ActionKind.Finisher &&
            !_actionImpactResolved &&
            _finisherTimeline.IsDue(now, BundyFinisherMilestone.Kill))
        {
            OnFinisherImpact();
        }

        if (_actionKind == ActionKind.Finisher &&
            !_actionRecoverResolved &&
            _finisherTimeline.IsDue(now, BundyFinisherMilestone.Recover))
        {
            OnFinisherEnd();
        }
    }

    private bool IsActionLocked()
    {
        return _actionKind != ActionKind.None;
    }

    private void CompleteAction(string reason)
    {
        ActionKind completedKind = _actionKind;
        bool startPostBasicAttackWalk =
            completedKind == ActionKind.Attack &&
            PostBasicAttackWalkSeconds > 0f;
        LogInfo($"Action complete: {completedKind}; reason={reason}.");
        try
        {
            if (completedKind == ActionKind.Finisher)
            {
                ReleaseActivePairedFinisher(_activeFinisherVictim ?? _grabbedTarget ?? _actionTarget, reason);
                // #1702 S11 D3: also when no release RPC went out (grab missed, victim gone), so a
                // client still presenting this generation tears it down off the snapshot.
                ReleaseFinisherSnapshotServer($"action cleanup: {reason}");
            }

            BundyVictimInteractionsBridge.EndForBundy(this, $"Bundy action cleanup: {reason}");
            BundyVictimInteractionsBridge.ClearLocksHeldBy(this);
            // #321 (A1): last-resort restore. Covers every path that never reaches a release RPC —
            // victim despawn, enemy death mid-finisher, timeout cleanup — so an ignored collision
            // pair can never outlive the action that created it.
            BundyFinisherCollisionSuppressor.RestoreAllForBundy(this, $"Bundy action cleanup: {reason}");
            // #322: the gore chute is a per-frame driver, so it follows the same teardown points as
            // #321's collision suppression rather than relying on its own timeout.
            EndFinisherGoreBloodFX($"Bundy action cleanup: {reason}");
            // #323: same teardown point, same argument — the phased gore audio and the engine
            // muffle must not outlive the action either. A no-op when no cut is in flight; when one
            // is, this is what catches a finisher that never reached a release RPC (victim despawn,
            // Bundy killed mid-cut, timeout), and it hard-fades rather than ringing out because by
            // definition the picture stopped early.
            EndSawCuttingLocal($"Bundy action cleanup: {reason}", interrupted: true);
            ResetActionPropVisibility();
        }
        catch (Exception e)
        {
            LogWarning($"Action cleanup exception during {reason}: {e}");
        }
        finally
        {
            _actionKind = ActionKind.None;
            _attackPhase = AttackPhase.None;
            ClearChainAttack();
            _lungeActive = false;
            _finisherLungeActive = false;
            _hasForcedCriticalApproachForward = false;
            _forcedCriticalApproachForward = Vector3.zero;
            ClearLungeAim();
            _actionTarget = null;
            _grabbedTarget = null;
            _actionGrabResolved = false;
            _actionImpactResolved = false;
            _actionRecoverResolved = false;
            _activeAttackIndex = -1;
            _activeAttackCountsAsGrab = false;
            _activeActionSuppressDamage = false;
            _activeBasicVictim = null;
            _sprintArrivalAttackActive = false; // #288: the sprint-attack stun immunity dies with the swing
            _dispatchingAttackImpactFallback = false;
            _attackActiveWindowStartAt = 0f;
            _attackActiveWindowEndAt = 0f;
            _attackHitConfirmed = false;
            _chainsawWallImpactResolved = false;
            _hasLastAttackContactPoint = false;
            ClearChainsawBladeHitboxWindow($"action cleanup: {reason}");
            EndSawContact(reason);
            ClearBasicAttackContactLatch();
            _activeFinisherVictim = null;
            _activeFinisherEntryIndex = -1;
            _activeFinisherBodyIndex = -1;
            _activeFinisherVictimPaired = false;
            _activeChainsawFinisherUsesInteractions = false;
            _finisherBloodVisualStarted = false;
            _finisherBloodVisualPlayedLocal = false;
            _activePairedActionId = null;
            ClearPairedActionRootLock();
            _nextAttackAllowedAt = completedKind == ActionKind.PullStart
                ? Time.time
                : Time.time + (_isAfterlifePossessed ? BundyPossessionPolicy.PostActionAttackGraceSeconds : AttackCooldown);
            // Covers both completion paths: the OnPullStartDone anim event AND the 3.25s fallback
            // (the r40 ship rebake dropped ALL animation events, so the fallback is the live path).
            if (completedKind == ActionKind.PullStart)
                EndSawStall(reason);
            // The door saw is a deliberate stand at the door, not a stall: the movement watchdog's
            // progress clock starts again here instead of counting the saw's seconds.
            if (completedKind == ActionKind.DoorSaw)
                ResetMovementProgressTracker();
            if (startPostBasicAttackWalk)
            {
                _postBasicAttackWalkUntil = Time.time + PostBasicAttackWalkSeconds;
                EnforcePostBasicAttackCalmWindow();
                ClearObservedVelocityIdleDemotionState();
                LogInfo($"BundyPostAttackWalk started: duration={PostBasicAttackWalkSeconds:F2}s, reason={reason}.");
            }
            if (completedKind == ActionKind.Finisher && !_rigCaptured)
                QueueVocal(BundyAudioCue.FinisherVocal, DialogueAfterEventDelaySeconds, "finisher complete");

            if (completedKind == ActionKind.Stagger)
            {
                RestoreStaggerAnimatorSpeed();
                _staggerKnockdownActive = false;
            }
            ReleaseStaggerAgentStop();
            EndStunHold(reason);
            // #288: THE action-exit seam is also the one place every suppression source is
            // guaranteed to have been cleared, so republish here instead of leaving a frame of stale
            // "still paired" on every remote.
            MaintainReactionSuppressionMirror();

            // Job B1: the ONE action-exit seam. Every action — timed action, basic attack, lunge,
            // finisher, forced-critical approach expiry, emote, pull start, stagger and
            // the generic fallback end — funnels through CompleteAction, and this finally block runs
            // even when the cleanup above throws. ResumeMovementAfterAction now releases the agent
            // unconditionally, so nothing leaves here still holding it.
            _lastActionExitKind = completedKind;
            _lastActionExitAt = Time.time;
            // Issue #205: the knockdown-recovery taunt is the sprint's primary trigger, and it starts
            // here rather than when the taunt begins — the taunt still owns the root while it plays,
            // and putting the agent at 7.65 m/s under a held root is how the movement-authority
            // watchdog gets tripped. Any OTHER action ending here means something entered from
            // AnyState and already took the Base Layer off the gait.
            if (!_isAfterlifePossessed)
                OnActionCompletedForSprint(completedKind);
            ResumeMovementAfterAction();
            if (_isAfterlifePossessed)
                PublishPossessionHudStateServer(force: true);
        }
    }

    private void ReleaseStaggerAgentStop()
    {
        if (!_staggerAgentStopApplied)
            return;
        _staggerAgentStopApplied = false;
        if (agent != null && agent.isActiveAndEnabled && agent.isOnNavMesh)
            agent.isStopped = false;
    }

    private void ShowFinisherProp(int bodyIndex)
    {
        SetFinisherPropVisibilityLocal(bodyIndex, true);

        if (IsServer)
            SetFinisherPropVisibilityClientRpc(bodyIndex, true);
    }

    private void ResetActionPropVisibility()
    {
        ResetActionPropVisibilityLocal();

        if (IsServer)
            ResetActionPropsClientRpc();
    }

    [ClientRpc]
    public void SetFinisherPropVisibilityClientRpc(int bodyIndex, bool visible)
    {
        SetFinisherPropVisibilityLocal(bodyIndex, visible);
    }

    [ClientRpc]
    public void ResetActionPropsClientRpc()
    {
        ResetActionPropVisibilityLocal();
    }

    private PlayerControllerB ResolveActionTarget(float range)
    {
        if (IsReachableHuntTarget(_actionTarget) && Vector3.Distance(transform.position, _actionTarget.transform.position) <= range)
            return _actionTarget;

        PlayerControllerB huntTarget = GetCurrentHuntTarget();
        if (IsReachableHuntTarget(huntTarget) && Vector3.Distance(transform.position, huntTarget.transform.position) <= range)
            return huntTarget;

        return FindClosestLivingPlayer(range);
    }

    private PlayerControllerB ResolveBasicAttackImpactTarget()
    {
        if (_activeAttackCountsAsGrab)
            return ResolveLockedActionTarget(BasicAttackRange + 1.5f);

        if (RequiresPhysicalBasicAttackContact)
            return ResolvePhysicalBasicAttackContactTarget();

        return ResolveActionTarget(BasicAttackRange + 0.75f);
    }

    private PlayerControllerB ResolvePhysicalBasicAttackContactTarget()
    {
        if (TryGetLatchedBasicAttackContactTarget(out PlayerControllerB latchedTarget))
            return latchedTarget;

        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null)
            return null;

        if (_chainsawBladeHitbox != null && _chainsawBladeHitbox.IsWindowActive)
        {
            bool sampledBlade = _chainsawBladeHitbox.TryResolveContact(
                players,
                out PlayerControllerB bladeContact,
                out Vector3 bladePoint,
                out float bladeDistance,
                out Bounds bladeBounds,
                out _,
                out _);

            if (sampledBlade)
            {
                if (ShouldLog(BundyLogCategory.Combat, 2))
                {
                    LogDiagnostic(
                        BundyLogCategory.Combat,
                        2,
                        $"BundyBladeHitboxContact hit={(bladeContact != null ? PlayerLabel(bladeContact) : "<none>")}, " +
                        $"distance={bladeDistance:F2}, point={FormatVector(bladePoint)}, " +
                        $"boundsCenter={FormatVector(bladeBounds.center)}, boundsSize={FormatVector(bladeBounds.size)}.");
                }

                _sawBladeContactVictim = bladeContact;
                _sawBladeContactPoint = bladePoint;
                return bladeContact;
            }

            LogDiagnostic(BundyLogCategory.Combat, 2, "BundyBladeHitboxContact hit=<none>, reason=active blade hitbox had no usable geometry; broad fallback suppressed.");
            return null;
        }

        Transform propTx = GetRuntimeChainsawProp();
        Vector3 contactCenter = transform.position +
            (Vector3.up * BasicAttackContactVerticalOffset) +
            (transform.forward * BasicAttackContactForwardOffset);
        float contactRadius = BasicAttackContactRadius;

        if (TryFindClosestPlayerTouchingRuntimeChainsaw(
            players,
            contactRadius,
            out PlayerControllerB sawContact,
            out float sawContactDistance,
            out Vector3 sawContactPoint,
            out Bounds chainsawBounds))
        {
            // Renderer bounds are the authoritative runtime saw contact source; this avoids guessing
            // blade direction from prop.forward, which is not aligned with the actual blade.
            contactCenter = sawContact != null ? sawContactPoint : chainsawBounds.center;

            if (DebugLogs)
            {
                string propFwd = propTx != null ? FormatVector(propTx.forward) : "<n/a>";
                string propUp = propTx != null ? FormatVector(propTx.up) : "<n/a>";
                LogDiagnostic(
                    $"BundyAttackChainsawProp chainsawBoundsCenter={FormatVector(chainsawBounds.center)}, " +
                    $"chainsawBoundsExtents={FormatVector(chainsawBounds.extents)}, " +
                    $"rootFwd={FormatVector(transform.forward)}, propFwd={propFwd}, propUp={propUp}, " +
                    $"attackForwardOffset={BasicAttackContactForwardOffset}, verticalOffset={BasicAttackContactVerticalOffset}, " +
                    $"contactPoint={FormatVector(contactCenter)}, contactRadius={contactRadius:F2}, " +
                    $"rendererContact={(sawContact != null)}, contactDistance={sawContactDistance:F2}.");

                Debug.DrawRay(contactCenter, Vector3.up * 0.35f, sawContact != null ? Color.red : Color.yellow, 0.2f, false);

                if (sawContact == null)
                {
                    LogAnimEvent(
                        nameof(OnAttackImpact),
                        $"physical chainsaw contact miss; runtimeSawBounds center={FormatVector(chainsawBounds.center)}, " +
                        $"size={FormatVector(chainsawBounds.size)}, radius={contactRadius:F2}");
                }
            }

            _sawBladeContactVictim = sawContact;
            _sawBladeContactPoint = sawContactPoint;
            return sawContact;
        }
        else if (propTx != null)
        {
            // Fallback: prop exists but has no renderer bounds (e.g. missing mesh).
            // Use prop position + forward reach instead of the root-based straight-ahead offset.
            contactCenter = propTx.position + propTx.forward * BasicAttackContactForwardOffset;
        }

        Vector3 sweepStart = _hasLastAttackContactPoint ? _lastAttackContactPoint : contactCenter;
        _lastAttackContactPoint = contactCenter;
        _hasLastAttackContactPoint = true;

        PlayerControllerB closest = FindClosestPlayerAlongAttackSweep(players, sweepStart, contactCenter, contactRadius, out float closestContactDistance);

        if (DebugLogs)
        {
            Debug.DrawLine(sweepStart, contactCenter, closest != null ? Color.red : Color.yellow, 0.2f, false);
            Debug.DrawRay(contactCenter, Vector3.up * 0.35f, closest != null ? Color.red : Color.yellow, 0.2f, false);
        }

        if (closest == null && DebugLogs)
        {
            LogAnimEvent(
                nameof(OnAttackImpact),
                $"physical chainsaw contact miss; center={FormatVector(contactCenter)}, radius={contactRadius:F2}, propBased={(propTx != null)}");
        }

        return closest;
    }

    private bool TryLatchPhysicalBasicAttackContact(string source)
    {
        if (_actionKind != ActionKind.Attack ||
            _attackHitConfirmed ||
            _activeAttackCountsAsGrab ||
            !RequiresPhysicalBasicAttackContact ||
            !_lungeActive ||
            Time.time < _attackActiveWindowStartAt)
        {
            return false;
        }

        if (Time.time > _attackActiveWindowEndAt)
            return false;

        if (TryGetLatchedBasicAttackContactTarget(out _))
            return true;

        PlayerControllerB closest = ResolvePhysicalBasicAttackContactTarget();
        if (closest == null)
            return false;

        _latchedBasicAttackContactTarget = closest;
        _latchedBasicAttackContactAt = Time.time;
        _latchedBasicAttackRootDistance = Vector3.Distance(transform.position, closest.transform.position);

        if (DebugLogs)
        {
            LogAnimEvent(
                nameof(OnAttackImpact),
                $"latched physical lunge contact; source={source}, victim={PlayerLabel(closest)}, " +
                $"rootDistance={_latchedBasicAttackRootDistance:F2}m, runtime-saw-contact=true");
        }

        return true;
    }

    private bool TryGetLatchedBasicAttackContactTarget(out PlayerControllerB target)
    {
        target = null;
        if (_latchedBasicAttackContactTarget == null)
            return false;

        if (!IsLivingPlayer(_latchedBasicAttackContactTarget) ||
            Time.time > _latchedBasicAttackContactAt + BasicAttackContactLatchSeconds ||
            Time.time > _attackActiveWindowEndAt + BasicAttackContactLatchSeconds)
        {
            ClearBasicAttackContactLatch();
            return false;
        }

        target = _latchedBasicAttackContactTarget;
        return true;
    }

    private bool IsLatchedBasicAttackContactTarget(PlayerControllerB target)
    {
        return target != null &&
            TryGetLatchedBasicAttackContactTarget(out PlayerControllerB latchedTarget) &&
            latchedTarget == target;
    }

    private void ClearBasicAttackContactLatch()
    {
        _latchedBasicAttackContactTarget = null;
        _latchedBasicAttackContactAt = float.NegativeInfinity;
        _latchedBasicAttackRootDistance = 0f;
    }

    // #276: the runtime chainsaw prop is baked into the prefab and never reparented at runtime, but
    // the contact path used to FindChildRecursive + GetComponentsInChildren<Renderer> for it every
    // lunge frame. Cache both (mirrors BundyChainsawBladeHitbox's renderer cache) and invalidate on
    // attack begin; a destroyed prop transform re-resolves via the Unity null check.
    private Transform _runtimeChainsawPropCache;
    private Renderer[] _runtimeChainsawRendererCache;

    private void InvalidateRuntimeChainsawPropCache()
    {
        _runtimeChainsawPropCache = null;
        _runtimeChainsawRendererCache = null;
    }

    private Transform GetRuntimeChainsawProp()
    {
        if (_runtimeChainsawPropCache == null)
        {
            _runtimeChainsawPropCache = FindChildRecursive(transform, RuntimeChainsawPropName);
            _runtimeChainsawRendererCache = null;
        }

        return _runtimeChainsawPropCache;
    }

    private Renderer[] GetRuntimeChainsawRenderers(Transform prop)
    {
        if (prop == null)
            return null;

        // The saw effects' particle renderers under the prop are not the saw: they stay out of its bounds.
        if (_runtimeChainsawRendererCache == null || _runtimeChainsawRendererCache.Length == 0)
            _runtimeChainsawRendererCache = Array.FindAll(
                prop.GetComponentsInChildren<Renderer>(true), renderer => !(renderer is ParticleSystemRenderer));

        return _runtimeChainsawRendererCache;
    }

    private static PlayerControllerB FindClosestPlayerAlongAttackSweep(
        PlayerControllerB[] players,
        Vector3 start,
        Vector3 end,
        float radius,
        out float closestContactDistance)
    {
        PlayerControllerB closest = null;
        closestContactDistance = radius;
        const int samples = 5;
        for (int step = 0; step < samples; step++)
        {
            float t = samples <= 1 ? 1f : step / (float)(samples - 1);
            Vector3 point = Vector3.Lerp(start, end, t);
            foreach (PlayerControllerB player in players)
            {
                if (player == null || player.isPlayerDead || !player.gameObject.activeInHierarchy)
                    continue;

                float contactDistance = DistanceToPlayerCollision(player, point);
                if (contactDistance <= closestContactDistance)
                {
                    closest = player;
                    closestContactDistance = contactDistance;
                }
            }
        }

        return closest;
    }

    private bool TryFindClosestPlayerTouchingRuntimeChainsaw(
        PlayerControllerB[] players,
        float contactPadding,
        out PlayerControllerB closest,
        out float closestContactDistance,
        out Vector3 closestSawPoint,
        out Bounds aggregateBounds)
    {
        closest = null;
        closestContactDistance = float.PositiveInfinity;
        closestSawPoint = Vector3.zero;
        aggregateBounds = default;

        if (players == null)
            return false;

        Transform prop = GetRuntimeChainsawProp();
        if (prop == null)
            return false;

        Renderer[] renderers = GetRuntimeChainsawRenderers(prop);
        if (renderers == null)
            return false;

        bool foundRenderer = false;
        bool foundNearest = false;
        Vector3 nearestSawPoint = Vector3.zero;
        float nearestDistance = float.PositiveInfinity;

        for (int i = 0; i < renderers.Length; i++)
        {
            Renderer renderer = renderers[i];
            if (renderer == null ||
                !renderer.enabled ||
                !renderer.gameObject.activeInHierarchy ||
                !IsRuntimeChainsawContactRenderer(renderer))
                continue;

            Bounds rendererBounds = renderer.bounds;
            Vector3 rootContactCenter = transform.position + Vector3.up * BasicAttackContactVerticalOffset;
            if (Vector3.Distance(rootContactCenter, rendererBounds.ClosestPoint(rootContactCenter)) > MaxPhysicalBasicAttackRootReach)
                continue;

            if (!foundRenderer)
            {
                aggregateBounds = rendererBounds;
                foundRenderer = true;
            }
            else
            {
                aggregateBounds.Encapsulate(rendererBounds);
            }

            foreach (PlayerControllerB player in players)
            {
                if (player == null || player.isPlayerDead || !player.gameObject.activeInHierarchy)
                    continue;

                Vector3 playerCenter = player.transform.position + Vector3.up * 0.9f;
                Vector3 sawPoint = rendererBounds.ClosestPoint(playerCenter);
                float contactDistance = DistanceToPlayerCollision(player, sawPoint);

                if (contactDistance < nearestDistance)
                {
                    nearestDistance = contactDistance;
                    nearestSawPoint = sawPoint;
                    foundNearest = true;
                }

                if (contactDistance <= contactPadding && contactDistance <= closestContactDistance)
                {
                    closest = player;
                    closestContactDistance = contactDistance;
                    closestSawPoint = sawPoint;
                }
            }
        }

        if (!foundRenderer)
            return false;

        if (closest == null)
        {
            closestContactDistance = foundNearest ? nearestDistance : float.PositiveInfinity;
            closestSawPoint = foundNearest ? nearestSawPoint : aggregateBounds.center;
        }

        return true;
    }

    private static bool IsRuntimeChainsawContactRenderer(Renderer renderer)
    {
        return renderer is MeshRenderer || renderer is SkinnedMeshRenderer;
    }

    private bool TryGetRuntimeChainsawBounds(out Bounds bounds)
    {
        bounds = default;
        Transform prop = GetRuntimeChainsawProp();
        if (prop == null)
            return false;

        Renderer[] renderers = GetRuntimeChainsawRenderers(prop);
        if (renderers == null)
            return false;

        bool found = false;
        for (int i = 0; i < renderers.Length; i++)
        {
            Renderer renderer = renderers[i];
            if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                continue;

            if (!found)
            {
                bounds = renderer.bounds;
                found = true;
            }
            else
            {
                bounds.Encapsulate(renderer.bounds);
            }
        }

        return found;
    }

    internal Vector3 ResolveFinisherBloodContactPoint(PlayerControllerB victim)
    {
        return ResolveFinisherBloodContactPoint(victim, _activeFinisherBodyIndex);
    }

    /// <summary>
    /// Where the blade is currently in the victim. <paramref name="bodyIndex"/> selects the wound
    /// band (#322): the neck slash opens a throat, the saw-middle a chest, the stab-lift a belly, and
    /// clamping all three to one torso band put every variant's blood in the same place.
    /// </summary>
    internal Vector3 ResolveFinisherBloodContactPoint(PlayerControllerB victim, int bodyIndex)
    {
        Vector3 fallback = GetPlayerBloodCenter(victim);
        if (victim == null)
            return fallback;

        Bounds playerBounds = GetPlayerBloodBounds(victim);
        Vector3 playerCenter = GetPlayerBloodCenter(victim);
        GetFinisherBloodBodyBand(bodyIndex, out float minFraction, out float maxFraction);

        if (TryGetRuntimeChainsawBounds(out Bounds chainsawBounds))
        {
            Vector3 pointOnSaw = chainsawBounds.ClosestPoint(playerCenter);
            return ClampFinisherBloodPointToBodyBand(pointOnSaw, playerBounds, playerCenter, minFraction, maxFraction);
        }

        Transform prop = GetRuntimeChainsawProp();
        if (prop != null)
        {
            Vector3 bladeDirection = prop.forward.sqrMagnitude > 0.001f ? prop.forward.normalized : transform.forward;
            Vector3 propPoint = prop.position + bladeDirection * 0.45f;
            return ClampFinisherBloodPointToBodyBand(propPoint, playerBounds, playerCenter, minFraction, maxFraction);
        }

        return fallback;
    }

    /// <summary>
    /// How far the chute is tilted up out of the wound. Purely horizontal reads as a garden hose
    /// aimed at the far wall; straight up reads as a fountain. This is the arc between them.
    /// </summary>
    private const float FinisherBloodUpwardLift = 0.35f;

    /// <summary>
    /// Which way the blood leaves the wound (#322).
    ///
    /// <b>This used to be backwards, and that was the whole visible defect.</b> The old code computed
    /// <c>bundyCenter - contactPoint</c>, i.e. a vector pointing from the victim back INTO Bundy, so
    /// the cone hosed the attacker's chest. Blood comes out of the far side of a wound: the axis is
    /// blade-to-victim, <c>contactPoint - bundyCenter</c>. Every fallback below is outward for the
    /// same reason — Bundy faces his victim during a finisher, so his own forward is outward too.
    /// </summary>
    internal Vector3 ResolveFinisherBloodDirection(Vector3 contactPoint, PlayerControllerB victim)
    {
        Vector3 bundyCenter = transform.position + Vector3.up * 1.05f;
        Vector3 direction = contactPoint - bundyCenter;
        direction.y = 0f;

        if (direction.sqrMagnitude < 0.001f && victim != null)
        {
            direction = victim.transform.position - transform.position;
            direction.y = 0f;
        }

        if (direction.sqrMagnitude < 0.001f)
        {
            direction = transform.forward;
            direction.y = 0f;
        }

        if (direction.sqrMagnitude < 0.001f)
            direction = Vector3.forward;

        direction.Normalize();
        return (direction + Vector3.up * FinisherBloodUpwardLift).normalized;
    }

    internal Quaternion ResolveFinisherBloodRotation(Vector3 contactPoint, PlayerControllerB victim)
    {
        return Quaternion.LookRotation(ResolveFinisherBloodDirection(contactPoint, victim), Vector3.up);
    }

    /// <summary>Vertical wound band as a fraction of the victim's visual height, per finisher variant.</summary>
    private static void GetFinisherBloodBodyBand(int bodyIndex, out float minFraction, out float maxFraction)
    {
        switch (Mathf.Clamp(bodyIndex, 0, 2))
        {
            case 0: // neck slash
                minFraction = 0.74f;
                maxFraction = 0.94f;
                return;
            case 2: // stab lift
                minFraction = 0.38f;
                maxFraction = 0.68f;
                return;
            default: // saw middle
                minFraction = 0.45f;
                maxFraction = 0.80f;
                return;
        }
    }

    // #276: per-player collider arrays for the attack-contact scans. DistanceToPlayerCollision runs
    // up to ~20x per frame during an active swing window (sweep samples x players, plus the blade
    // hitbox calling twice per player), and GetComponentsInChildren<Collider> allocates every call.
    // Membership only changes when colliders are added/destroyed, so cache the arrays for the attack
    // window and rebuild on attack begin / blade-window begin. Destroyed colliders inside a cached
    // array are skipped by the existing per-element null/enabled checks.
    private static readonly Dictionary<PlayerControllerB, Collider[]> s_attackContactColliderCache = new();

    internal static void InvalidateAttackContactColliderCache()
    {
        s_attackContactColliderCache.Clear();
    }

    private static Collider[] GetAttackContactColliders(PlayerControllerB player)
    {
        if (!s_attackContactColliderCache.TryGetValue(player, out Collider[] colliders) || colliders == null)
        {
            colliders = player.GetComponentsInChildren<Collider>(true);
            s_attackContactColliderCache[player] = colliders;
        }

        return colliders;
    }

    internal static float DistanceToPlayerCollision(PlayerControllerB player, Vector3 point)
    {
        if (player == null)
            return float.PositiveInfinity;

        float closest = Vector3.Distance(point, player.transform.position + Vector3.up * 0.9f);
        Collider[] colliders = GetAttackContactColliders(player);
        for (int i = 0; i < colliders.Length; i++)
        {
            Collider collider = colliders[i];
            if (collider == null || !collider.enabled || !collider.gameObject.activeInHierarchy)
                continue;

            Vector3 closestPoint = collider.ClosestPoint(point);
            float distance = Vector3.Distance(point, closestPoint);
            if (distance < closest)
                closest = distance;
        }

        return closest;
    }

    private static Vector3 GetPlayerBloodCenter(PlayerControllerB player)
    {
        if (player == null)
            return Vector3.zero;

        if (TryGetPlayerVisualBloodBounds(player, out Bounds bounds))
            return new Vector3(bounds.center.x, bounds.min.y + bounds.size.y * 0.62f, bounds.center.z);

        Transform body = player.playerBodyAnimator != null ? player.playerBodyAnimator.transform : player.transform;
        return body.position + Vector3.up * 1.18f;
    }

    private static Bounds GetPlayerBloodBounds(PlayerControllerB player)
    {
        if (TryGetPlayerVisualBloodBounds(player, out Bounds bounds))
            return bounds;

        Vector3 center = GetPlayerBloodCenter(player);
        return new Bounds(center, new Vector3(0.9f, 1.4f, 0.9f));
    }

    private static Vector3 ClampFinisherBloodPointToBodyBand(
        Vector3 point, Bounds playerBounds, Vector3 fallbackCenter, float minFraction, float maxFraction)
    {
        if (!IsFinite(point))
            point = fallbackCenter;

        if (playerBounds.size.sqrMagnitude < 0.001f)
            return point;

        float minY = playerBounds.min.y + playerBounds.size.y * minFraction;
        float maxY = playerBounds.min.y + playerBounds.size.y * maxFraction;
        Vector3 torsoPoint = point;
        torsoPoint.y = Mathf.Clamp(torsoPoint.y, minY, maxY);

        Vector3 closestBodyPoint = playerBounds.ClosestPoint(torsoPoint);
        if (Vector3.Distance(torsoPoint, closestBodyPoint) > 0.35f)
            torsoPoint = Vector3.Lerp(torsoPoint, closestBodyPoint, 0.65f);

        torsoPoint.y = Mathf.Clamp(torsoPoint.y, minY, maxY);
        return torsoPoint;
    }

    // #276: the finisher blood VFX resolves these bounds several times per frame for ~3.15s per
    // finisher, and the HashSet + GetComponentsInChildren<Renderer> scans allocated every call.
    // Renderer MEMBERSHIP on a player is stable, so cache the filtered set per victim; the bounds
    // themselves are still recomputed from live renderer.bounds every call. Invalidated at finisher
    // VFX spawn (BundyFinisherBloodVfx.Spawn) and whenever a different player is queried.
    private static PlayerControllerB s_bloodRendererCachePlayer;
    private static Renderer[] s_bloodRendererCache;

    internal static void InvalidatePlayerBloodRendererCache()
    {
        s_bloodRendererCachePlayer = null;
        s_bloodRendererCache = null;
    }

    private static Renderer[] GetPlayerBloodRenderers(PlayerControllerB player)
    {
        if (s_bloodRendererCache == null || !ReferenceEquals(s_bloodRendererCachePlayer, player))
        {
            var renderers = new HashSet<Renderer>();
            AddBloodRenderer(renderers, player.thisPlayerModel);
            AddBloodRenderer(renderers, player.thisPlayerModelLOD1);
            AddBloodRenderer(renderers, player.thisPlayerModelLOD2);
            AddBloodRenderers(renderers, player.thisPlayerBody != null ? player.thisPlayerBody.gameObject : null);
            AddBloodRenderers(renderers, player.playerBodyAnimator != null ? player.playerBodyAnimator.gameObject : null);
            AddBloodRenderers(renderers, player.meshContainer != null ? player.meshContainer.gameObject : null);

            var cached = new Renderer[renderers.Count];
            renderers.CopyTo(cached);
            s_bloodRendererCache = cached;
            s_bloodRendererCachePlayer = player;
        }

        return s_bloodRendererCache;
    }

    private static bool TryGetPlayerVisualBloodBounds(PlayerControllerB player, out Bounds bounds)
    {
        bounds = default;
        if (player == null)
            return false;

        Renderer[] renderers = GetPlayerBloodRenderers(player);

        bool found = false;
        foreach (Renderer renderer in renderers)
        {
            if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                continue;

            if (!found)
            {
                bounds = renderer.bounds;
                found = true;
            }
            else
            {
                bounds.Encapsulate(renderer.bounds);
            }
        }

        return found;
    }

    private static void AddBloodRenderers(HashSet<Renderer> renderers, GameObject root)
    {
        if (renderers == null || root == null)
            return;

        Renderer[] childRenderers = root.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < childRenderers.Length; i++)
            AddBloodRenderer(renderers, childRenderers[i]);
    }

    private static void AddBloodRenderer(HashSet<Renderer> renderers, Renderer renderer)
    {
        if (renderers == null || renderer == null)
            return;

        if (!IsUsablePlayerBloodRenderer(renderer))
            return;

        renderers.Add(renderer);
    }

    private static bool IsUsablePlayerBloodRenderer(Renderer renderer)
    {
        if (renderer == null)
            return false;

        string name = renderer.name ?? string.Empty;
        string objectName = renderer.gameObject != null ? renderer.gameObject.name ?? string.Empty : string.Empty;
        string combined = (name + " " + objectName).ToLowerInvariant();
        if (combined.Contains("arm") || combined.Contains("hand") || combined.Contains("item") || combined.Contains("map"))
            return false;

        return true;
    }

    private PlayerControllerB ResolveLockedActionTarget(float fallbackRange)
    {
        if (IsLivingPlayer(_grabbedTarget))
            return _grabbedTarget;

        if (IsLivingPlayer(_actionTarget))
            return _actionTarget;

        return ResolveActionTarget(fallbackRange);
    }

}
