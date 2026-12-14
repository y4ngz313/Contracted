using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;
using Y4NGZCompany.Escalations.Bundy.HitReactions;
using GameNetcodeStuff;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZCompany.Escalations.Bundy.AI;

public abstract partial class BundyAIBase
{
    protected void SetMotionIdle()
    {
        SetMotionState(BundyAnimatorParams.MotionIdle);
    }

    protected void SetMotionWalk()
    {
        SetMotionState(BundyAnimatorParams.MotionWalk);
    }

    protected void SetMotionRun()
    {
        SetMotionState(BundyAnimatorParams.MotionRun);
    }

    protected void SetMotionState(int motionState)
    {
        SetAnimatorInteger(BundyAnimatorParams.MotionState, motionState);
    }

    protected void PlayAttack(int attackIndex)
    {
        SetAnimatorInteger(BundyAnimatorParams.AttackIndex, attackIndex);
        SetAnimatorTrigger(BundyAnimatorParams.DoAttack);
    }

    public void OnBatterySiegeSwingPulse(Vector3 socketWorldPosition)
    {
        if (!IsServer ||
            isEnemyDead ||
            !IsFiniteVector(socketWorldPosition) ||
            IsActionLocked() ||
            IsTurnClipRootLockActive() ||
            _pairedActionRootLockActive)
        {
            return;
        }

        FaceActionPoint(socketWorldPosition);
        int attackIndex = SelectBasicAttackIndex(1, _lastBatterySiegeSwingAttackIndex);
        _lastBatterySiegeSwingAttackIndex = attackIndex;
        _batterySiegeSwingPoseActive = true;

        float impactDelay = GetBasicAttackImpactDelay(attackIndex);
        PlayBatterySiegeSwingClientRpc(attackIndex, socketWorldPosition);
        PlayRandomVocal(BundyAudioCue.AttackVocal);
        // #2210 D6: schedule the wall impact sound for the swing's actual contact delay instead of
        // frame 0; cancels cleanly on death, siege stop, interrupting actions, or a new swing pulse.
        _pendingBatterySiegeWallImpactAt = BundyGameplayPolishPolicy.ScheduleBatterySiegeImpact(Time.time, impactDelay);
        if (UsesMovementLoopSwingModulation && !_sawStalled)
            PulseChainsawSwellClientRpc(impactDelay + 0.3f);

        if (DebugLogs)
        {
            LogInfo(
                $"[BundySiege] swing pulse socket={FormatVector(socketWorldPosition)}, " +
                $"attackIndex={attackIndex}, impactDelay={impactDelay:F2}s");
        }
    }

    public void OnBatterySiegeAnimationStopped()
    {
        CancelPendingBatterySiegeWallImpact();
        if (!IsServer || !_batterySiegeSwingPoseActive)
            return;

        bool resetAnimator = !IsActionLocked() &&
            !IsTurnClipRootLockActive() &&
            !_pairedActionRootLockActive;
        StopBatterySiegeAnimationClientRpc(resetAnimator);
        _batterySiegeSwingPoseActive = false;
    }

    private void CancelPendingBatterySiegeWallImpact()
    {
        _pendingBatterySiegeWallImpactAt = BundyGameplayPolishPolicy.CancelBatterySiegeImpact();
    }

    private void UpdatePendingBatterySiegeWallImpact()
    {
        bool interrupted = IsActionLocked() || IsTurnClipRootLockActive() || _pairedActionRootLockActive;
        if (!BundyGameplayPolishPolicy.TryConsumeDueBatterySiegeImpact(
                ref _pendingBatterySiegeWallImpactAt,
                Time.time,
                IsServer,
                isEnemyDead,
                _batterySiegeSwingPoseActive,
                interrupted))
        {
            return;
        }

        PlayRandomBundyAudio(BundyAudioCue.ChainsawWallImpact, ChainsawAudioVolume, 0.92f, 1.06f);
    }

    [ClientRpc]
    private void PlayBatterySiegeSwingClientRpc(int attackIndex, Vector3 socketWorldPosition)
    {
        if (isEnemyDead || !IsFiniteVector(socketWorldPosition))
            return;

        FaceActionPoint(socketWorldPosition);
        _batterySiegeSwingPoseActive = true;
        PlayAttack(attackIndex);
    }

    [ClientRpc]
    private void StopBatterySiegeAnimationClientRpc(bool resetAnimator)
    {
        _batterySiegeSwingPoseActive = false;
        if (!resetAnimator || creatureAnimator == null)
            return;

        creatureAnimator.ResetTrigger(BundyAnimatorParams.DoAttack);
        creatureAnimator.CrossFadeInFixedTime(
            BaseLayerIdleStateHash,
            Mathf.Max(0.01f, BasicAttackVisualExitBlendSeconds),
            0,
            0f);
    }

    // State hashes for the cross-faded rep handoff of the chain and spin attacks. Short-name hashes,
    // resolved once, same shape as BaseLayerIdleStateHash.
    private static readonly int ChainAttackLeftSwingStateHash = Animator.StringToHash("Atk_Attack_LeftSwing");
    private static readonly int ChainAttackRightSwingStateHash = Animator.StringToHash("Atk_Attack_RightSwing");
    private static readonly int ChainAttackFullSpinStateHash = Animator.StringToHash("Atk_Attack_FullSpinSwing");
    // Plain idle and locomotion: a peer showing one of these may rejoin the spin.
    private static readonly int IdleStateHash = Animator.StringToHash("Idle");
    private static readonly int WalkForwardStateHash = Animator.StringToHash("WalkForward");
    private static readonly int RunForwardStateHash = Animator.StringToHash("RunForward");
    // NetworkAnimator compares full-path hashes, so marking the spin as reported needs this one.
    private static readonly int ChainAttackFullSpinFullPathHash = Animator.StringToHash("Base Layer.Atk_Attack_FullSpinSwing");

    // NetworkAnimator's per-layer record of the last script cross-fade it reported, resolved once.
    private static FieldInfo _networkAnimatorTransitionHashField;
    private static bool _networkAnimatorTransitionHashResolved;
    private static bool _spinCrossFadeMarkWarned;
    private NetworkAnimator _rootNetworkAnimator;
    private bool _rootNetworkAnimatorResolved;

    /// <summary>
    /// Enters the next chain swing or spin revolution by BLENDING from wherever the previous rep
    /// currently is, partway into the new clip, instead of re-entering it from AnyState at frame 0
    /// (which snaps him back to the clip's opening pose mid-motion). The server fans the blend out
    /// here so every peer, host included, runs it with the same timing. NetworkAnimator also sees a
    /// script cross-fade on the server and re-sends it to clients as its own CrossFade with the wrong
    /// timing: it reads the blend length as a fraction of the clip and starts the clip at the blend's
    /// progress. For spin revolutions the server marks the blend as already reported
    /// (MarkSpinCrossFadeReported), so clients follow only this RPC. Chain swings are not marked, so
    /// clients also receive NetworkAnimator's CrossFade for them.
    /// </summary>
    [ClientRpc]
    private void PlayChainAttackSwingCrossFadeClientRpc(int attackIndex, float blendSeconds, float entryOffsetSeconds)
    {
        ApplyChainAttackSwingCrossFade(attackIndex, blendSeconds, entryOffsetSeconds);
    }

    /// <summary>Local half of the rep handoff. The server invokes it through the RPC above
    /// (which also runs here on the host); a non-server owner still drives its own animator.</summary>
    protected void ApplyChainAttackSwingCrossFade(int attackIndex, float blendSeconds, float entryOffsetSeconds)
    {
        if (creatureAnimator == null)
            return;

        bool spinRevolution = attackIndex == SpinLoopAttackIndex;
        if (spinRevolution)
        {
            string blocker = GetSpinRevolutionBlendBlocker();
            if (blocker != null)
            {
                if (ShouldLog(BundyLogCategory.Combat, 1))
                    LogDiagnostic(BundyLogCategory.Combat, 1, $"BundySpinLoop blend skipped: {blocker}, state={GetCurrentAnimatorStateName()}.");
                return;
            }
        }

        // A DoAttack still queued from the opener (or from a trigger that never consumed) would let
        // the AnyState transition drive the same state from frame 0 and fight this blend.
        creatureAnimator.ResetTrigger(BundyAnimatorParams.DoAttack);

        int stateHash = spinRevolution
            ? ChainAttackFullSpinStateHash
            : attackIndex == 1
                ? ChainAttackRightSwingStateHash
                : ChainAttackLeftSwingStateHash;
        creatureAnimator.CrossFadeInFixedTime(
            stateHash,
            Mathf.Max(0.01f, blendSeconds),
            0,
            Mathf.Max(0f, entryOffsetSeconds));

        if (spinRevolution && IsServer)
            MarkSpinCrossFadeReported();
    }

    // The root NetworkAnimator drives creatureAnimator and reports a script cross-fade once per
    // destination, latched in m_TransitionHash. Latching the spin there right after the server's own
    // cross-fade keeps it from re-sending the blend; the blend itself has already run.
    private void MarkSpinCrossFadeReported()
    {
        if (!_networkAnimatorTransitionHashResolved)
        {
            _networkAnimatorTransitionHashResolved = true;
            _networkAnimatorTransitionHashField = typeof(NetworkAnimator).GetField(
                "m_TransitionHash",
                BindingFlags.Instance | BindingFlags.NonPublic);
        }

        if (!_rootNetworkAnimatorResolved)
        {
            _rootNetworkAnimatorResolved = true;
            _rootNetworkAnimator = GetComponent<NetworkAnimator>();
        }

        int[] transitionHash = _networkAnimatorTransitionHashField != null &&
            _rootNetworkAnimator != null &&
            _rootNetworkAnimator.Animator == creatureAnimator
                ? _networkAnimatorTransitionHashField.GetValue(_rootNetworkAnimator) as int[]
                : null;
        if (transitionHash != null && transitionHash.Length > 0)
        {
            transitionHash[0] = ChainAttackFullSpinFullPathHash;
            return;
        }

        if (!_spinCrossFadeMarkWarned)
        {
            WarnOnce(
                ref _spinCrossFadeMarkWarned,
                $"Spin revolutions are not marked as reported to NetworkAnimator (component={_rootNetworkAnimator != null}, " +
                $"m_TransitionHash={_networkAnimatorTransitionHashField != null}, " +
                $"drivesBody={_rootNetworkAnimator != null && _rootNetworkAnimator.Animator == creatureAnimator}, " +
                $"latchLength={transitionHash?.Length ?? -1}); clients also get its own cross-fade.");
        }
    }

    // Why this peer cannot blend a spin revolution right now, or null when it can. The blend runs from
    // the spin itself or from plain idle/locomotion, so a peer that drifted out of the spin (a local
    // reaction that already ended, an RPC that landed after the clip's exit, a late join) rejoins it at
    // the revolution's clip time. Death, a queued stagger, a running knockdown and every other state
    // (another reaction, a finisher) keep the animator. Literal reasons: nothing is built here.
    private string GetSpinRevolutionBlendBlocker()
    {
        if (creatureAnimator == null)
            return "no animator";
        if (isEnemyDead)
            return "dead";
        if (_staggerKnockdownActive)
            return "knockdown running";
        if (creatureAnimator.GetBool(BundyAnimatorParams.DoStagger))
            return "stagger pending";
        if (!IsSpinRejoinState(creatureAnimator.GetCurrentAnimatorStateInfo(0).shortNameHash))
            return "current state is neither the spin nor idle/locomotion";
        if (creatureAnimator.IsInTransition(0) &&
            !IsSpinRejoinState(creatureAnimator.GetNextAnimatorStateInfo(0).shortNameHash))
            return "transition leads to neither the spin nor idle/locomotion";
        return null;
    }

    private static bool IsSpinRejoinState(int shortNameHash)
    {
        return shortNameHash == ChainAttackFullSpinStateHash ||
            shortNameHash == IdleStateHash ||
            shortNameHash == WalkForwardStateHash ||
            shortNameHash == RunForwardStateHash;
    }

    private static bool IsFiniteVector(Vector3 value)
    {
        return !float.IsNaN(value.x) &&
            !float.IsInfinity(value.x) &&
            !float.IsNaN(value.y) &&
            !float.IsInfinity(value.y) &&
            !float.IsNaN(value.z) &&
            !float.IsInfinity(value.z);
    }

    protected void PlayEmote(int emoteIndex)
    {
        BeginTimedAction(ActionKind.Emote, targetPlayer, 0f, 0f, 2f);
        SetAnimatorInteger(BundyAnimatorParams.EmoteIndex, emoteIndex);
        SetAnimatorTrigger(BundyAnimatorParams.DoEmote);
    }

    // ---- Hit-reaction staggers -----------------------------------------------------------------
    public override void HitEnemy(int force = 1, PlayerControllerB playerWhoHit = null, bool playHitSFX = false, int hitID = -1)
    {
        // Phase 0 diagnostics: event-driven (one line per registered hit) and DebugLogs-gated.
        int hpBeforeHit = enemyHP;
        bool wasDeadBeforeHit = isEnemyDead;
        base.HitEnemy(force, playerWhoHit, playHitSFX, hitID);
        if (DebugLogs)
        {
            LogInfo(
                $"[BundyHit] force={force} player={PlayerLabel(playerWhoHit)} playHitSFX={playHitSFX} hitID={hitID} " +
                $"IsOwner={IsOwner} IsServer={IsServer} actionKind={_actionKind} behaviourState={currentBehaviourStateIndex} " +
                $"enemyHP={hpBeforeHit}->{enemyHP} wasDead={wasDeadBeforeHit} isDead={isEnemyDead} " +
                $"killedByHit={!wasDeadBeforeHit && isEnemyDead}");
        }
        if (!isEnemyDead)
        {
            if (IsOwner && !_isAfterlifePossessed)
                TryEnterNonTargetInterruptFromAttack(playerWhoHit);
            // #288 tier 1: EVERY registered hit flinches, on every client, before the stagger
            // decision below gets a vote. It is additive and never touches the animator state
            // machine, the timed-action system, the agent, or the chain-attack sequence — so a
            // player shooting him mid-combo can always see the hit land without wiping the combo.
            PlayProceduralFlinch(force, playerWhoHit);
            // Vanilla invokes HitEnemy once on every client. Let the server choose one clip and
            // fan it out through the existing audio ClientRpc so the hit cannot double-play.
            // C3.2/C3.3: the Hurt pool belongs to the two NON-knockdown staggers only. A hit that
            // triggers (or lands during) the real knockdown must not bark Hurt on top of the
            // KnockdownScream — the stagger decision therefore runs first and gates the vocal.
            bool knockdown = TriggerStaggerFromDamage(force, playerWhoHit);
            if (IsServer && !knockdown && !_staggerKnockdownActive)
                PlayRandomVocal(BundyAudioCue.Hurt);
        }
    }

    // A stun grenade or zap gun is decided on the server and fanned out (BeginStunHoldClientRpc), so
    // its refusals run in one place and no peer can split from another. Once the rig has captured him
    // every stun is the rig's: the policy never refuses it, and it stays vanilla's stun on every peer,
    // since the rig paces specimens off stunNormalizedTimer and the capture already put him down.
    // Ending a stun is vanilla bookkeeping on every peer.
    public override void SetEnemyStunned(bool setToStunned, float setToStunTime = 1f, PlayerControllerB setStunnedByPlayer = null)
    {
        if (!setToStunned)
        {
            base.SetEnemyStunned(false, setToStunTime, setStunnedByPlayer);
            return;
        }

        bool fromRig = _rigCaptured; // the capture marks him on every peer before the rig's stun
        // A client's own grenade or zap gun call does nothing; the server's fan-out drives it. A re-stun
        // vanilla would drop (the post-stun invincibility of a stun still running) is dropped here too.
        if (!fromRig && (isEnemyDead || !IsServer || enemyType == null || !enemyType.canBeStunned || postStunInvincibilityTimer >= 0f))
            return;

        // The paired finisher and the sprint-arrival chain come from the replicated mirror, like every
        // other reaction guard.
        bool immunity = !_staggerKnockdownActive && Time.time < _knockdownImmunityUntil;
        bool paired = IsReactionSuppressed(ReactionSuppression.PairedAction);
        bool sprintArrival = IsReactionSuppressed(ReactionSuppression.SprintArrivalAttack);
        bool portal = PortalSequenceActive;
        if (!BundyStalkerPolicy.AcceptStun(fromRig, immunity, paired, _staggerKnockdownActive, sprintArrival, portalActive: portal))
        {
            LogInfo(
                BundyLogCategory.Combat, 1,
                $"[BundyStun] refused seconds={setToStunTime:F2} source={PlayerLabel(setStunnedByPlayer)} " +
                $"immunity={immunity} paired={paired} knockdown={_staggerKnockdownActive} sprintArrival={sprintArrival} portal={portal}");
            return;
        }

        // Vanilla on every peer: the rig paces specimens off stunNormalizedTimer.
        if (fromRig)
        {
            base.SetEnemyStunned(true, setToStunTime, setStunnedByPlayer);
            return;
        }

        BeginStunHoldClientRpc(setToStunTime, GetPlayerIndex(setStunnedByPlayer));
    }

    // Every peer, from the server's accepted stun: vanilla's stun timers and stun sound, the stun's bar
    // cost, the flinch and the small stagger. A stun banks its cost but never empties the bar, so the
    // next real hit earns the knockdown. The owner then holds him while vanilla's stun runs.
    [ClientRpc]
    private void BeginStunHoldClientRpc(float stunSeconds, int stunnerPlayerIndex)
    {
        if (isEnemyDead || _rigCaptured)
            return;

        PlayerControllerB stunner = ResolvePlayerByIndex(stunnerPlayerIndex);
        base.SetEnemyStunned(true, stunSeconds, stunner);
        if (IsOwner && !_isAfterlifePossessed)
            TryEnterNonTargetInterruptFromAttack(stunner);
        UpdateStaggerBarRegen();
        _staggerBar = Mathf.Max(1f, _staggerBar - Mathf.Max(0f, StaggerBarStunDeviceCost));
        _lastStaggerBarDamageAt = Time.time;
        PlayProceduralFlinch(1, stunner);
        // A peer whose own knockdown is still running keeps it; the onset stagger would yank him upright.
        if (!StaggersEnabled || creatureAnimator == null || _staggerKnockdownActive)
            return;

        int staggerType = _lastSmallStaggerType = _lastSmallStaggerType == StaggerSmall01Type ? StaggerSmall02Type : StaggerSmall01Type;
        BeginStaggerInternal(staggerType, large: false);
        if (!IsOwner)
            return;

        _stunHoldActive = true;
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
        LogInfo(
            BundyLogCategory.Combat, 1,
            $"[BundyStun] hold begin seconds={stunSeconds:F2} source={PlayerLabel(stunner)} staggerBar={_staggerBar:F0}");
    }

    // Owner, before UpdateActionFallbacks: while vanilla's stun runs here (its timer, or a zap gun still
    // on him) the stagger action stays open, the agent stays held and the pose stays idle. The first
    // frame it is over the action's own window closes (never before the onset stagger's), and the
    // normal action end resumes the hunt. A knockdown or any other action replaces the hold.
    private void MaintainStunHold()
    {
        if (!_stunHoldActive)
            return;

        if (_actionKind != ActionKind.Stagger || _staggerKnockdownActive)
        {
            EndStunHold(_staggerKnockdownActive ? "knockdown" : "action replaced");
            return;
        }

        if (stunNormalizedTimer <= 0f && stunnedIndefinitely <= 0)
        {
            EndStunHold("stun over");
            return;
        }

        HoldAgentForStagger();
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
        _actionRecoverFallbackAt = Mathf.Max(_actionRecoverFallbackAt, Time.time + StunHoldActionWindowLeadSeconds);
    }

    private void EndStunHold(string reason)
    {
        if (!_stunHoldActive)
            return;

        _stunHoldActive = false;
        LogInfo(
            BundyLogCategory.Combat, 1,
            $"[BundyStun] hold end reason={reason} stunTimer={stunNormalizedTimer:F2} zapped={stunnedIndefinitely}");
    }

    public override void DetectNoise(Vector3 noisePosition, float noiseLoudness, int timesPlayedInOneSpot = 0, int noiseID = 0)
    {
        base.DetectNoise(noisePosition, noiseLoudness, timesPlayedInOneSpot, noiseID);
        if (!IsOwner ||
            _isAfterlifePossessed ||
            PortalSequenceActive ||
            !_strangerTargetingActive ||
            _pursuitMode == PursuitMode.NonTargetInterrupt ||
            !BundyGameplayPolishPolicy.PerceptionTicksDuringAction(ToPerceptionActionKind(_actionKind)) ||
            noiseLoudness < StrangerPlayerNoiseMinLoudness ||
            !IsLivingPlayer(_strangerTarget) ||
            Vector3.Distance(transform.position, noisePosition) > HearingRadiusMeters)
        {
            return;
        }

        PlayerControllerB noisePlayer = FindLivingPlayerNearPosition(noisePosition, StrangerNoisePlayerMatchRadius);
        if (noisePlayer != _strangerTarget)
            return;

        // #289: this was the one inference path that wrote the target's EXACT position. Every other
        // one scatters (world noise 8m, pings 12m->4m), and hearing a footstep through two floors is
        // strictly weaker evidence than any of them -- so an unjittered write here was both a hiding
        // leak (a single step gave a pinpoint) and the free restart on the PING->HUNT->TRACK->SEARCH
        // starvation lap. It reuses the world-noise magnitude rather than inventing a constant; the
        // 8s inferred HUNT dwell below is unchanged, he still commits, he just commits to a
        // neighbourhood.
        //
        // Scaled by how far away the noise was, mirroring the world-noise bus's confidence scaling:
        // full jitter at the edge of hearing (a footstep through a floor localises to a region),
        // tapering to nearly nothing at point-blank (a step two metres away localises to a step). Flat
        // 8m would have made corner fights worse than before the fix, which is not what this is for.
        float heardDistance = Vector3.Distance(transform.position, noisePosition);
        float heardJitter = Mathf.Max(0f, WorldNoisePositionNoiseMeters) *
            Mathf.Clamp01(heardDistance / Mathf.Max(1f, HearingRadiusMeters));
        Vector3 heardPosition = ApplyInferredPositionJitter(noisePlayer.transform.position, heardJitter);

        AcquireStrangerContact(
            heardPosition,
            $"heard target noise id={noiseID} loudness={noiseLoudness:F2}",
            StrangerContactQuality.Inferred);
    }

    // ---- #288 reaction-suppression mirror ------------------------------------------------------
    // The problem this exists to solve: vanilla dispatches HitEnemy to EVERY client and each one
    // drives its own animator, but the state that says "this hit must not produce a reaction"
    // (_actionKind, _sprintArrivalAttackActive) is owner-only and reads as
    // None/false everywhere else. A guard reading it directly therefore suppresses on exactly one
    // machine. Two visible consequences, both of which defeat the ruling they implement:
    //   - the player being run down by a sprint arrival swing watched Bundy recoil out of it on his
    //     own screen while the swing still hit him (#208);
    //   - the victim locked into a paired finisher's first-person camera got additive spine/head
    //     offsets on top of the choreographed pose; that camera rides his body animator, which
    //     Y4NGZInteractions drives through a swapped controller evaluated before LateUpdate, so
    //     nothing downstream could correct it.
    // Vehicle: the #281 PlayChainAttackSwingCrossFadeClientRpc precedent — the owner computes, the
    // server fans out, every peer (host included) ends up holding the identical mask.
    //
    // Recomputed from a single place rather than pushed from each begin/complete site: the mask is
    // a pure function of state the owner already maintains, so change-detection catches every path
    // — including ones a hand-placed publish call would miss — and only transitions cost an RPC.
    private ReactionSuppression ComputeLocalReactionSuppression()
    {
        ReactionSuppression mask = ReactionSuppression.None;
        if (_actionKind == ActionKind.Finisher)
        {
            mask |= ReactionSuppression.PairedAction;
        }
        if (_sprintArrivalAttackActive && _actionKind == ActionKind.Attack)
            mask |= ReactionSuppression.SprintArrivalAttack;
        return mask;
    }

    /// <summary>
    /// Owner-side. Cheap and idempotent — safe to call from the per-frame tick AND eagerly from the
    /// hot transitions (attack begin, action cleanup) to close the one-frame publish gap on them.
    /// </summary>
    private void MaintainReactionSuppressionMirror()
    {
        if (!IsOwner)
            return;

        ReactionSuppression mask = ComputeLocalReactionSuppression();
        if (_reactionSuppressionPublished && mask == _reactionSuppression)
            return;

        _reactionSuppression = mask;
        _reactionSuppressionPublished = true;
        if (IsServer)
            SetReactionSuppressionClientRpc((byte)mask);
    }

    [ClientRpc]
    private void SetReactionSuppressionClientRpc(byte mask)
    {
        _reactionSuppression = (ReactionSuppression)mask;
        _reactionSuppressionPublished = true;
    }

    private bool IsReactionSuppressed(ReactionSuppression flag) => (_reactionSuppression & flag) != 0;

    // The tier 2/3 half of the hit reaction. Tier 1 (the additive procedural flinch) already played in
    // HitEnemy and is unconditional; this decides whether the hit ALSO earns a small stagger (bar at or
    // under the stun threshold) or the fall-to-ground knockdown (bar empty). Returns true when this call
    // started (or restarted) the real knockdown, so HitEnemy can keep the Hurt pool off the knockdown's
    // scream.
    private bool TriggerStaggerFromDamage(int force, PlayerControllerB source)
    {
        if (!StaggersEnabled || creatureAnimator == null)
            return false;

        // Fold the elapsed regen in BEFORE this hit's drain, so a hit that lands the frame the
        // regen delay lapses cannot be evaluated against a stale bar. Runs identically on every
        // client (vanilla replicates HitEnemy with the same force to all of them).
        UpdateStaggerBarRegen();

        float barBefore = _staggerBar;
        float cost = Mathf.Clamp(Mathf.Max(0, force) * StaggerBarDamagePerForce, StaggerBarDamageMin, StaggerBarDamageMax);
        _staggerBar = Mathf.Max(0f, _staggerBar - cost);
        _lastStaggerBarDamageAt = Time.time;

        // The post-recovery immunity window and a portal sequence suppress tiers 2 AND 3 (below), so letting the bar
        // sit at 0 through them would fire the knockdown on the very frame they lapsed. Clamping to 1 rather than
        // refilling keeps the banked damage: the next real hit lands the knockdown immediately.
        bool immune = !_staggerKnockdownActive && Time.time < _knockdownImmunityUntil;
        bool portal = PortalSequenceActive;
        if ((immune || portal) && _staggerBar <= 0f)
            _staggerBar = 1f;

        bool large = _staggerBar <= 0f;
        float barAfterDrain = _staggerBar; // logging only: the shared consumption below refills it

        // C3.3 down-hold interaction (defined behavior for "player keeps hitting me while he is
        // down"): while the knockdown is live — falling, held on the floor, or rising — a small
        // hit is ABSORBED (no fresh flinch may yank a grounded man upright; the bar still drained
        // above, and tier 1 still played), and a second EARNED knockdown — i.e. the player emptied
        // the refilled bar all over again while he lay there — RESTARTS the hold instead of
        // replaying the fall from the ground.
        if (_staggerKnockdownActive)
        {
            if (!large)
            {
                if (DebugLogs)
                {
                    LogInfo(
                        $"[BundyStagger] bar={barBefore:F0}->{barAfterDrain:F0}/{StaggerBarMax:F0} force={force} " +
                        $"decision=absorbed-during-knockdown phase={_knockdownPhase}");
                }
                return false;
            }

            ResetStaggerBar();
            RestartKnockdownHold(force);
            return true;
        }

        // DETERMINISM GATE. Everything below this line may return early on OWNER-ONLY state
        // (_actionKind is written only behind IsOwner gates and is permanently None on
        // remotes), so every mutation of the SHARED, all-clients-simulated
        // stagger bar has to be finished before we reach it. Consuming the earned knockdown here is
        // what the old accumulator did for the same reason ("consume the decision before owner-only
        // action checks so every client keeps the accumulator identical"), and dropping that
        // ordering was a real divergence: a shot that emptied the bar while the owner was mid-paired
        // -finisher left the owner at bar=0 and every remote at bar=100.
        //
        // Refilling at knockdown START (not only in FinishKnockdownExit) is also what stops the bar
        // sitting at 0 for the whole down-hold, where every follow-up hit would re-earn a knockdown
        // and restart the hold forever. Refilled, "keep shooting him while he is down" has to empty a
        // fresh bar to buy the restart, which is the intended price.
        if (large)
            ResetStaggerBar();

        if (!large)
        {
            // Tier 2 gates. A hit that fails any of them has already produced its tier 1 flinch, so
            // it is never a "nothing happened" hit.
            if (_staggerBar > StaggerBarStunThreshold)
            {
                if (DebugLogs)
                {
                    LogInfo(
                        $"[BundyStagger] bar={barBefore:F0}->{barAfterDrain:F0}/{StaggerBarMax:F0} force={force} " +
                        $"decision=flinch-only threshold={StaggerBarStunThreshold:F0}");
                }
                return false;
            }
            if (Time.time < _nextStaggerAllowedAt)
                return false;
            // Post-recovery immunity suppresses the STUN tier too, not just the knockdown: a man
            // who just climbed off the floor should not be staggerable straight back into it.
            if (immune)
            {
                if (DebugLogs)
                {
                    LogInfo(
                        $"[BundyStagger] bar={barBefore:F0}->{barAfterDrain:F0}/{StaggerBarMax:F0} force={force} " +
                        $"decision=flinch-only-knockdown-immune remaining={_knockdownImmunityUntil - Time.time:F1}s");
                }
                return false;
            }
            // #208 sprint arrival swing is uninterruptible: the gait's entire point is catching a
            // fast player and hitting him AT speed, and a stun mid-conversion drops the swing after
            // the sprint has already been abandoned — he pays the run and lands nothing. Emptying
            // the bar still puts him down (that branch never reaches here).
            // Reads the REPLICATED mirror, not _sprintArrivalAttackActive/_actionKind: the player
            // being run down is usually not the owner, and it is his screen the ruling is about.
            if (IsReactionSuppressed(ReactionSuppression.SprintArrivalAttack))
            {
                if (DebugLogs)
                {
                    LogInfo(
                        $"[BundyStagger] bar={barBefore:F0}->{barAfterDrain:F0}/{StaggerBarMax:F0} force={force} " +
                        "decision=flinch-only-sprint-attack");
                }
                return false;
            }
        }
        // Never interrupt a paired finisher — it would break the locked actor
        // pairing. Replicated mirror again: the pairing's victim is on another machine, and it was
        // his view of the choreography this has always been protecting. Nor a portal sequence: its
        // scripted walk owns his root, and players cannot stop him leaving.
        if (portal || IsReactionSuppressed(ReactionSuppression.PairedAction))
            return false;

        bool fromBehind = source != null &&
            Vector3.Dot(transform.forward, (source.transform.position - transform.position).normalized) < -0.2f;

        int staggerType;
        if (large)
        {
            staggerType = fromBehind ? StaggerLargeFromBehindType : StaggerLargeType;
        }
        else
        {
            staggerType = _lastSmallStaggerType == StaggerSmall01Type ? StaggerSmall02Type : StaggerSmall01Type;
            _lastSmallStaggerType = staggerType;
        }

        BeginStaggerInternal(staggerType, large);
        if (DebugLogs)
        {
            bool slowdownWillApply = large &&
                StaggerKnockdownImpactSlowdown < 1f &&
                StaggerKnockdownSlowdownStartFraction < 1f;
            LogInfo(
                $"[BundyStagger] bar={barBefore:F0}->{barAfterDrain:F0}/{StaggerBarMax:F0} force={force} cost={cost:F0} " +
                $"decision={(large ? "knockdown" : "stun")} type={staggerType} " +
                $"fromBehind={fromBehind} slowdownApplied={slowdownWillApply} lock={StaggerMovementLockEnabled}");
        }

        return large;
    }

    // The shared "a stagger starts NOW" body, extracted from TriggerStaggerFromDamage so the #318
    // forced knockdown enters through exactly the same seams instead of a parallel copy. Everything
    // in here is client-simulated (each client drives its own animator through the reaction); the
    // owner-only block is the authoritative movement/action half. Callers own the decision — the
    // bar arithmetic, the tier gates and the immunity window all live above this.
    private void BeginStaggerInternal(int staggerType, bool large)
    {
        _nextStaggerAllowedAt = Time.time + StaggerCooldownSeconds;
        // A retriggered stagger is also a new action visually on non-owners. Route the previous
        // knockdown's teardown (animator speed, phase state, armed recovery taunt) through the ONE
        // exit function — never clear _staggerKnockdownActive directly (C1.2).
        ExitStaggerKnockdown("preempted by new stagger");

        // HitEnemy already runs once on every client through vanilla's hit RPC flow, so every client
        // drives its own Animator. Only the owner may change authoritative movement/action state.
        if (IsOwner)
        {
            _lungeActive = false;
            _finisherLungeActive = false;
            float duration = large ? 1.6f : 1.0f;
            // The impact slowdown stretches real-time playback of the knockdown tail; the action
            // window must cover the stretched clip or the AI resumes mid-animation.
            float slowdown = StaggerKnockdownImpactSlowdown;
            if (large && slowdown < 1f && slowdown > 0f)
                duration *= 1f + (1f - StaggerKnockdownSlowdownStartFraction) * (1f / slowdown - 1f);
            BeginTimedAction(ActionKind.Stagger, _actionTarget, 0f, duration, duration);
            if (StaggerMovementLockEnabled)
                HoldAgentForStagger();
            if (large)
                WipeStrangerKnowledgeAfterKnockdown();
        }

        if (large)
        {
            // (the bar was already consumed by the caller, above the determinism gate)
            _staggerKnockdownActive = true;
            _staggerKnockdownStateSeen = false;
            _staggerKnockdownStartedAt = Time.time;
            _knockdownPhase = KnockdownPhase.None;
            _knockdownStateHash = 0;
            _knockdownHoldOverrideSeconds = -1f;
            _knockdownDownEnteredAt = float.NegativeInfinity;
            // C1.2 fix: arm the recovery taunt at knockdown START. It fires from whichever path
            // ends the knockdown — the phase machine's own exit, a preempting stagger, the
            // defensive clears in BeginTimedAction/CompleteAction/death cleanup — instead of
            // depending on one specific exit branch that a follow-up hit could bypass.
            _knockdownRecoveryTauntArmed = true;
            // #188: pin from the hit frame, not from the ground pose — the fall is part of the window
            // a player can shove him through, and the spot he goes down at IS the spot he must rise at.
            BeginKnockdownRootPin();
        }

        PlayStaggerAnimation(staggerType);
    }

    // ---- Spike roof trap -----------------------------------------------------------------------
    // Vanilla SpikeRoofTrap.OnTriggerStay calls KillEnemyOnOwnerClient on anything with canDie, every
    // physics frame of the overlap; KillEnemy would turn that into a bare knockdown. The trap is
    // suppressed in BundySpikeTrapPatch and lands here instead — a real registered hit plus a
    // knockdown he has to climb out of, one per slam.
    //
    // OWNER ONLY. The patch enforces it (the vanilla gate it replaces was owner-gated too), and the
    // work below is a fan-out from the owner: the hit goes through vanilla's own hit RPC and the
    // knockdown through the RPC pair below, so every client still runs the identical reaction.
    internal void OnSpikeTrapSlam(SpikeRoofTrap trap)
    {
        if (!IsOwner || isEnemyDead)
            return;

        // OnTriggerStay refires every physics frame for the whole overlap; without this one slam
        // would land dozens of hits and restart the knockdown until the spikes retracted.
        int trapId = trap != null ? trap.GetInstanceID() : 0;
        if (trapId == _lastSpikeTrapSlamTrapId && Time.time - _lastSpikeTrapSlamAt < SpikeTrapSlamDedupSeconds)
            return;

        _lastSpikeTrapSlamTrapId = trapId;
        _lastSpikeTrapSlamAt = Time.time;

        // playerWhoHit null on purpose: with no player the local call is a pure
        // ServerRpc -> ClientRpc round trip, so HitEnemy runs EXACTLY once on every client (including
        // this one) and the deterministic stagger bar stays in sync. Passing a player would double it
        // here. Nothing decrements enemyHP — the trap must not be able to kill him.
        ReportSpikeTrapDamageBlood(trap);
        HitEnemyOnLocalClient(SpikeTrapHitForce, Vector3.down, null, playHitSFX: true, hitID: -1);

        // A paired finisher owns both actors' poses; flooring him mid-pairing would strand the victim
        // in a choreography with no partner. A portal sequence's scripted walk owns his root the same
        // way. The damage above still lands — only the knockdown is skipped, matching the tier 2/3
        // ruling in TriggerStaggerFromDamage. A variant with no stagger set at all takes the
        // damage-only branch for the same reason.
        bool portal = PortalSequenceActive;
        if (!StaggersEnabled || IsReactionSuppressed(ReactionSuppression.PairedAction) || portal)
        {
            LogInfo(
                BundyLogCategory.Combat, 1,
                $"[BundySpikeTrap] slam trap={trapId} force={SpikeTrapHitForce} knockdown=skipped " +
                $"staggersEnabled={StaggersEnabled} paired={IsReactionSuppressed(ReactionSuppression.PairedAction)} portal={portal}");
            return;
        }

        LogInfo(
            BundyLogCategory.Combat, 1,
            $"[BundySpikeTrap] slam trap={trapId} force={SpikeTrapHitForce} knockdown=forced " +
            $"IsServer={IsServer} knockdownActive={_staggerKnockdownActive}");

        if (IsServer)
            ForceKnockdownClientRpc(StaggerLargeType);
        else
            ForceKnockdownServerRpc(StaggerLargeType);
    }

    // Ownership of an enemy can sit on a client, so the owner is not necessarily the server and
    // cannot invoke a ClientRpc itself. RequireOwnership stays on: nothing but the owner may force
    // a knockdown.
    [ServerRpc]
    private void ForceKnockdownServerRpc(int staggerType)
    {
        ForceKnockdownClientRpc(staggerType);
    }

    // The forced counterpart of TriggerStaggerFromDamage's tier 3. Fanned out rather than run
    // owner-side because the whole stagger/knockdown machine is client-simulated (see the
    // DETERMINISM GATE above): every client has to start the same knockdown on its own animator.
    [ClientRpc]
    private void ForceKnockdownClientRpc(int staggerType)
    {
        if (!StaggersEnabled || creatureAnimator == null || isEnemyDead || _rigCaptured)
            return;

        // Deliberately bypasses the bar threshold AND _knockdownImmunityUntil: a slamming spike trap or a
        // converted kill floors him regardless of how recently he last got up.
        ResetStaggerBar();

        // Already down (the hit above can have earned its own knockdown a moment earlier, or a
        // player put him there): reuse the C3.3 restart instead of replaying the fall from the
        // ground pose.
        if (_staggerKnockdownActive)
        {
            RestartKnockdownHold(SpikeTrapHitForce);
            return;
        }

        BeginStaggerInternal(staggerType, large: true);
    }

    // ---- Pest Control rig capture --------------------------------------------------------------
    // Every peer, from the rig's zap RPC and before its stun. The capture is the one mark that lets the
    // rig's kill through (KillEnemy); until that kill he lies in the knockdown and nothing but the rig
    // ends it. A finisher in flight is released in full first, so its victim walks free. A peer that
    // joined after the zap has no mark: the rig's kill is a no-op there and the despawn removes him.
    internal void BeginPestControlCapture()
    {
        if (isEnemyDead || _rigCaptured)
            return;

        _rigCaptured = true;
        if (IsServer)
            EndSawContact("pest control capture");
        const string reason = "interrupted by pest control capture";
        // The owner's finisher action ends through the one action-exit seam, which also sends the
        // paired release and frees the victim's locks. The rest is the teardown a death runs, on every
        // peer, and is a no-op when no finisher is in flight.
        if (IsOwner && _actionKind == ActionKind.Finisher)
            CompleteAction(reason);
        ClearForcedCriticalFinisherStateOnTeardown(reason);
        ReleaseFinisherSnapshotServer(reason);
        RunFinisherLocalTeardown(reason);
        BundyVictimInteractionsBridge.EndForBundy(this, reason);
        BundyVictimInteractionsBridge.ClearLocksHeldBy(this);
        EndStunHold(reason);
        ResetStaggerBar();
        bool alreadyDown = _staggerKnockdownActive;
        if (!alreadyDown && StaggersEnabled && creatureAnimator != null)
            BeginStaggerInternal(StaggerLargeType, large: true);
        if (IsServer)
            PlayKnockdownScream();
        LogInfo(
            BundyLogCategory.Combat, 1,
            $"[BundyStalker] pest control capture alreadyDown={alreadyDown} phase={_knockdownPhase} IsServer={IsServer}");
    }

    // #288 tier 1. All clients, every registered hit, before any tier 2/3 decision. Suppressed while
    // he is already on the floor or locked into a paired action — those poses are choreographed
    // against a partner and an extra bone offset would fight the pairing — and the suppression is a
    // gate on NEW flinches only, so a live one blends out instead of popping to zero.
    private void PlayProceduralFlinch(int force, PlayerControllerB source)
    {
        if (!ProceduralFlinchEnabled || creatureAnimator == null)
            return;

        // _staggerKnockdownActive is client-simulated (set inside the all-clients `if (large)` block),
        // so it is safe to read directly. The paired half must come from the replicated mirror: the
        // victim of a paired finisher is on another machine, watching the pose from a first-person
        // camera that rides his body animator, which Y4NGZInteractions drives through a swapped
        // controller evaluated BEFORE LateUpdate — an additive offset applied in LateUpdate is
        // uncorrectable, and reading _actionKind would only ever have suppressed it on the owner.
        // Suppression is a gate on NEW flinches; a live one still blends out.
        if (_staggerKnockdownActive || IsReactionSuppressed(ReactionSuppression.PairedAction))
            return;

        BundyProceduralFlinch flinch = EnsureProceduralFlinch();
        if (flinch == null)
            return;

        Vector3 direction = source != null
            ? transform.position - source.transform.position
            : -transform.forward;
        flinch.Flinch(force, direction, ProceduralFlinchIntensityScale);
        if (DebugLogs)
            LogInfo($"[BundyFlinch] force={force} scale={ProceduralFlinchIntensityScale:F2} source={PlayerLabel(source)}");
    }

    // #288: replaces ResetExpiredStaggerDamageAccumulator. Ticked from Core.Update on every client.
    private void UpdateStaggerBarRegen()
    {
        float max = StaggerBarMax;
        if (float.IsNaN(_staggerBar))
        {
            // Lazy seed: StaggerBarMax is config-driven and the config is not necessarily bound
            // when the field initializer runs.
            _staggerBar = max;
            return;
        }

        if (_staggerBar >= max)
        {
            if (_staggerBar > max)
                _staggerBar = max;
            return;
        }

        if (Time.time - _lastStaggerBarDamageAt < StaggerBarRegenDelaySeconds)
            return;

        _staggerBar = Mathf.Min(max, _staggerBar + Mathf.Max(0f, StaggerBarRegenPerSecond) * Time.deltaTime);
    }

    private void ResetStaggerBar()
    {
        _staggerBar = StaggerBarMax;
        _lastStaggerBarDamageAt = float.NegativeInfinity;
    }

    // Owner-side hard hold for the stagger window: no residual slide, no turning.
    private void HoldAgentForStagger()
    {
        // #188: while the knockdown pin owns the root, MaintainKnockdownRootPin is the single writer.
        // This one only stops the agent — it leaves updatePosition on, which is exactly the hole the
        // pin closes, so it must not run alongside it.
        if (_knockdownRootPinActive)
            return;
        if (agent == null || !agent.isActiveAndEnabled || !agent.isOnNavMesh)
            return;
        agent.isStopped = true;
        agent.velocity = Vector3.zero;
        _staggerAgentStopApplied = true;
    }

    // ---- Knockdown root pin (#188) -------------------------------------------------------------
    // A downed Bundy is furniture: nothing may move him until he stands. The old hold set only
    // `agent.isStopped` and left `updatePosition`/`updateRotation` on, so the root could still be
    // displaced during a knockdown that runs up to 18 s — and once the root and `agent.nextPosition`
    // diverged (or the root left the NavMesh), the get-up handed him to a recovery Warp:
    // `UnlockAgentForMovement` warps on any desync past 0.5 m, and `EnsureAgentOnNavMesh` warps up to
    // 35 m. That is the ~15 m jump Lawson saw, and the same hole is why a player could shove the body.
    //
    // Same shape as MaintainPairedActionRootLock, which already solved this for paired actions: pin
    // the transform, take `updatePosition`/`updateRotation` away from the agent, and glue
    // `nextPosition` to the pin so the two can never disagree. Runs on EVERY client (each drives its
    // own animator through the knockdown), and the release re-seats from the pin so there is nothing
    // left for any warp path to correct.
    private bool _knockdownRootPinActive;
    private Vector3 _knockdownRootPinPosition;
    private Quaternion _knockdownRootPinRotation = Quaternion.identity;
    private bool _knockdownPinSavedAgentUpdatePosition;
    private bool _knockdownPinSavedAgentUpdateRotation;
    private Rigidbody _knockdownPinRigidbody;
    private bool _knockdownPinSavedRigidbodyKinematic;

    private static bool KnockdownRootPinEnabled =>
        BundyPlugin.ModConfig?.KnockdownRootPin?.Value ?? true;

    private void BeginKnockdownRootPin()
    {
        if (_knockdownRootPinActive || !KnockdownRootPinEnabled)
            return;

        bool interruptedPossessedJump = false;
        if (_possessedJumpActive)
        {
            interruptedPossessedJump = true;
            _possessedJumpActive = false;
            SetFallingAnimatorFlag(false);
        }

        // Sample the graph once, here: a pin that sits on the NavMesh keeps `agent.isOnNavMesh` true
        // for the whole hold, which is what stops EnsureAgentOnNavMesh from ever looking at him.
        Vector3 pin = transform.position;
        if (agent != null && agent.enabled &&
            NavMesh.SamplePosition(pin, out NavMeshHit hit, 1.5f, agent.areaMask))
        {
            pin = hit.position;
        }

        _knockdownRootPinActive = true;
        _knockdownRootPinPosition = pin;
        _knockdownRootPinRotation = transform.rotation;

        if (!interruptedPossessedJump && agent != null && agent.enabled)
        {
            _knockdownPinSavedAgentUpdatePosition = agent.updatePosition;
            _knockdownPinSavedAgentUpdateRotation = agent.updateRotation;
        }
        else
        {
            _knockdownPinSavedAgentUpdatePosition = true;
            _knockdownPinSavedAgentUpdateRotation = !ManualPursuitControlsAgentRotation;
        }

        // The prefab root ships a kinematic Rigidbody, but a downed body is exactly the case where a
        // stray non-kinematic state would show, so assert it rather than trust it.
        _knockdownPinRigidbody = GetComponent<Rigidbody>();
        if (_knockdownPinRigidbody != null)
        {
            _knockdownPinSavedRigidbodyKinematic = _knockdownPinRigidbody.isKinematic;
            _knockdownPinRigidbody.isKinematic = true;
        }

        MaintainKnockdownRootPin();
        LogInfo(
            BundyLogCategory.Combat, 1,
            $"[BundyKnockdown] root pinned at {FormatVector(_knockdownRootPinPosition)} " +
            $"(sampled {Vector3.Distance(transform.position, _knockdownRootPinPosition):F2}m), " +
            $"rigidbody={(_knockdownPinRigidbody != null ? (_knockdownPinSavedRigidbodyKinematic ? "already-kinematic" : "forced-kinematic") : "<none>")}.");
    }

    private void MaintainKnockdownRootPin()
    {
        if (!_knockdownRootPinActive)
            return;

        transform.SetPositionAndRotation(_knockdownRootPinPosition, _knockdownRootPinRotation);

        if (agent == null || !agent.enabled)
            return;

        agent.updatePosition = false;
        agent.updateRotation = false;
        if (!agent.isOnNavMesh)
            return;

        agent.isStopped = true;
        agent.velocity = Vector3.zero;
        agent.nextPosition = _knockdownRootPinPosition;
    }

    private void EndKnockdownRootPin(string reason)
    {
        if (!_knockdownRootPinActive)
            return;

        _knockdownRootPinActive = false;

        if (_knockdownPinRigidbody != null)
        {
            _knockdownPinRigidbody.isKinematic = _knockdownPinSavedRigidbodyKinematic;
            _knockdownPinRigidbody = null;
        }

        // He stands up where he fell. Restoring from the pin (rather than from wherever the transform
        // happens to be) is what leaves ResumeMovementAfterAction's desync check nothing to warp.
        transform.position = _knockdownRootPinPosition;

        if (agent == null || !agent.enabled)
            return;

        agent.updatePosition = _knockdownPinSavedAgentUpdatePosition;
        agent.updateRotation = _knockdownPinSavedAgentUpdateRotation;
        if (agent.isOnNavMesh)
            agent.nextPosition = _knockdownRootPinPosition;
        else
        {
            agent.Warp(_knockdownRootPinPosition);
            ResetDirectionalLocomotionSmoothing();
        }

        LogInfo(
            BundyLogCategory.Combat, 1,
            $"[BundyKnockdown] root released at {FormatVector(_knockdownRootPinPosition)}; " +
            $"agentDesync={(agent.isOnNavMesh ? Vector3.Distance(agent.nextPosition, transform.position).ToString("F2") + "m" : "<off-mesh>")}, reason={reason}.");
    }

    // ---- Real knockdown (C3.3) -----------------------------------------------------------------
    // The 3rd stagger animation (type 2/3, Stagger_Large[FromBehind]) is a full knock-to-ground.
    // All clients drive the same phase machine off their own animator (animation events are dead
    // on Bundy clips — r40 rebake — so ALL timing comes from normalized state time and timers):
    //   Fall  — the clip plays; the existing impact slowdown weights the landing.
    //   Down  — animator crawling at the ground pose; he screams (KnockdownScream); the hold is
    //           8-10 s, chosen by the server and replicated.
    //   GetUp — animator resumes at a slowed speed while KnockdownRecover plays; the agent stays
    //           hard-held the whole time (Core.Update re-applies HoldAgentForStagger every frame
    //           while _actionKind == Stagger), so he cannot translate during the rise.
    // Release is the STANDARD unconditional unlock: the owner clamps the stagger action's recover
    // fallback so UpdateActionFallbacks -> CompleteAction("fallback end") -> ResumeMovementAfterAction
    // runs the same frame. No new exit seam; the post-action BUG SIGNAL must stay at 0.
    //
    private static float KnockdownDownPoseNormalizedTime =>         // ground-pose moment in the clip
        Mathf.Clamp(BundyPlugin.ModConfig?.KnockdownDownPoseFraction?.Value ?? 0.60f, 0.05f, 0.95f);
    private const float KnockdownGetUpCompleteNormalizedTime = 0.99f;
    // A crawl rather than a freeze keeps the ground pose alive; KnockdownHoldMaxCreepNormalizedTime caps
    // how far it may travel so even a 10 s hold cannot advance the clip into its own get-up.
    private static float KnockdownHoldAnimatorSpeed =>
        Mathf.Clamp(BundyPlugin.ModConfig?.KnockdownHoldAnimatorSpeed?.Value ?? 0.06f, 0f, 0.5f);
    private static float KnockdownHoldMaxCreepNormalizedTime =>
        Mathf.Clamp(BundyPlugin.ModConfig?.KnockdownHoldMaxCreepFraction?.Value ?? 0.12f, 0.01f, 0.35f);
    private static float KnockdownGetUpAnimatorSpeed =>             // slowed, labored rise
        Mathf.Clamp(BundyPlugin.ModConfig?.KnockdownGetUpSlowdown?.Value ?? 0.55f, 0.1f, 1f);
    private float KnockdownImmunitySeconds =>                // no re-knockdown after recovery
        UseSyncedHostConfig
            ? _syncedHostConfig.Value.KnockdownImmunitySeconds
            : (BundyPlugin.ModConfig?.KnockdownImmunitySeconds?.Value ?? 30f);
    private const float KnockdownHoldMinSeconds = 8f;               // the server picks the hold in [min, max]
    private const float KnockdownHoldMaxSeconds = 10f;
    // Watchdog on the whole knockdown. Both knockdown clips are 4.0 s: the fall to the 0.60 ground pose
    // takes 2.6 s, the hold at most 10 s, the get-up at most 2.9 s (0.60 -> 0.99 at 0.55 speed), so
    // 15.5 s worst case. RestartKnockdownHold re-feeds the clock, so a restart never trips it.
    private const float KnockdownMaxTotalSeconds = 18f;
    private const float KnockdownActionWindowLeadSeconds = 0.75f;   // rolling stagger-action extension
    private const float StunHoldActionWindowLeadSeconds = 0.1f;      // the stun hold's rolling extension
    private const float KnockdownRecoveryTauntCooldownSeconds = 8f;

    private enum KnockdownPhase { None, Fall, Down, GetUp }

    private KnockdownPhase _knockdownPhase;
    private float _knockdownDownEnteredAt = float.NegativeInfinity;
    private float _knockdownHoldOverrideSeconds = -1f;  // the server's pick, replicated
    private int _knockdownStateHash;                    // which knockdown state actually played
    private bool _knockdownRecoveryTauntArmed;          // C1.2: armed at knockdown start
    private float _nextKnockdownRecoveryTauntAt;
    private float _knockdownImmunityUntil = float.NegativeInfinity; // no re-knockdown until then

    // All clients: animator speed control + phase machine for the knockdown. External writers
    // (BeginTimedAction, CompleteAction, death cleanup in Core.Update) still clear
    // _staggerKnockdownActive + RestoreStaggerAnimatorSpeed directly; the !active branch below
    // catches those so the armed taunt still fires and no phase state leaks into the next knockdown.
    private void UpdateStaggerImpactSlowdown()
    {
        if (!_staggerKnockdownActive)
        {
            if (_knockdownPhase != KnockdownPhase.None || _knockdownRecoveryTauntArmed)
                FinishKnockdownExit("external clear");
            // Backstop for every path that clears _staggerKnockdownActive without going through
            // FinishKnockdownExit (BeginTimedAction, CompleteAction, the death cleanup in Core.Update):
            // the pin must never outlive the knockdown by more than the frame that ended it.
            EndKnockdownRootPin("knockdown no longer active");
            if (_staggerAnimatorSlowdownActive)
                RestoreStaggerAnimatorSpeed();
            return;
        }

        // Re-asserted before the phase machine and before any early return below, so a watchdog or
        // animator-loss exit still leaves from a pinned root rather than a drifted one.
        MaintainKnockdownRootPin();

        if (creatureAnimator == null)
        {
            ExitStaggerKnockdown("no animator");
            return;
        }

        // Watchdog: no phase wedge may hold the animator (or, through the rolling action window,
        // the agent) hostage. Forces the standard release rather than trusting the phase math. A
        // captured Stranger is exempt: only the rig ends his knockdown.
        if (!_rigCaptured && Time.time - _staggerKnockdownStartedAt > KnockdownMaxTotalSeconds)
        {
            ExitStaggerKnockdown("watchdog timeout");
            return;
        }

        AnimatorStateInfo state = creatureAnimator.GetCurrentAnimatorStateInfo(0);
        bool inKnockdownState =
            state.shortNameHash == StaggerLargeStateHash ||
            state.shortNameHash == StaggerLargeFromBehindStateHash;

        if (inKnockdownState)
        {
            _staggerKnockdownStateSeen = true;
            _knockdownStateHash = state.shortNameHash;
            UpdateKnockdownPhases(state);
            MaintainKnockdownActionWindow();
            return;
        }

        // The DoStagger transition takes a few frames to land in the state; give up quietly if it
        // never arrives (e.g. trigger consumed by a competing transition). After the get-up,
        // leaving the state IS the natural completion path.
        if (_staggerKnockdownStateSeen || Time.time - _staggerKnockdownStartedAt > 2.5f)
            ExitStaggerKnockdown(_staggerKnockdownStateSeen ? "left knockdown state" : "state never entered");
    }

    private void UpdateKnockdownPhases(AnimatorStateInfo state)
    {
        float normalized = state.normalizedTime;
        switch (_knockdownPhase)
        {
            case KnockdownPhase.None:
                _knockdownPhase = KnockdownPhase.Fall;
                goto case KnockdownPhase.Fall;

            case KnockdownPhase.Fall:
                if (normalized >= KnockdownDownPoseNormalizedTime)
                {
                    BeginKnockdownDownPhase("fall reached ground pose");
                    break;
                }
                // Pre-ground: the original impact slowdown weights the landing.
                if (normalized >= StaggerKnockdownSlowdownStartFraction)
                    SetStaggerAnimatorSpeed(StaggerKnockdownImpactSlowdown);
                break;

            case KnockdownPhase.Down:
                // Re-assert every frame: a defensive RestoreStaggerAnimatorSpeed elsewhere must not
                // silently unfreeze a man who is still supposed to be on the floor. The hold is a crawl,
                // hard-stopped once it has crept its allowance past the ground pose, so the clip cannot
                // outrun the hold into the get-up. A captured Stranger never gets up.
                SetStaggerAnimatorSpeed(
                    normalized >= KnockdownDownPoseNormalizedTime + KnockdownHoldMaxCreepNormalizedTime
                        ? 0f
                        : KnockdownHoldAnimatorSpeed);
                if (!_rigCaptured && Time.time >= _knockdownDownEnteredAt + CurrentKnockdownHoldSeconds())
                    BeginKnockdownGetUpPhase();
                break;

            case KnockdownPhase.GetUp:
                // A capture mid-rise holds him where the zap caught him.
                SetStaggerAnimatorSpeed(_rigCaptured ? 0f : KnockdownGetUpAnimatorSpeed);
                if (!_rigCaptured && normalized >= KnockdownGetUpCompleteNormalizedTime)
                    ExitStaggerKnockdown("get-up complete");
                break;
        }
    }

    private void BeginKnockdownDownPhase(string reason)
    {
        _knockdownPhase = KnockdownPhase.Down;
        _knockdownDownEnteredAt = Time.time;
        SetStaggerAnimatorSpeed(KnockdownHoldAnimatorSpeed);

        // The scream and the hold are server-authoritative and replicate through ClientRpcs; the server
        // also sets its own pick here so its log line reads it. A captured Stranger screamed at the
        // capture and is held until the rig removes him.
        if (IsServer && !_rigCaptured)
        {
            PlayKnockdownScream();
            _knockdownHoldOverrideSeconds = UnityEngine.Random.Range(KnockdownHoldMinSeconds, KnockdownHoldMaxSeconds);
            SetKnockdownHoldClientRpc(_knockdownHoldOverrideSeconds);
        }

        LogInfo(
            BundyLogCategory.Combat, 1,
            $"[BundyKnockdown] hold-begin holdSeconds={CurrentKnockdownHoldSeconds():F2} captured={_rigCaptured} " +
            $"reason={reason} sinceKnockdown={Time.time - _staggerKnockdownStartedAt:F2}s");
    }

    // Server: one knockdown scream through the replicated vocal route, unpitched.
    private void PlayKnockdownScream()
    {
        PlayRandomVocal(BundyAudioCue.KnockdownScream, 0.95f, 1.05f, pitchJitter: 0f);
    }

    private void BeginKnockdownGetUpPhase()
    {
        float heldFor = Time.time - _knockdownDownEnteredAt;
        _knockdownPhase = KnockdownPhase.GetUp;
        SetStaggerAnimatorSpeed(KnockdownGetUpAnimatorSpeed);

        if (IsServer)
            PlayRandomVocal(BundyAudioCue.KnockdownRecover, 0.95f, 1.05f, pitchJitter: 0f);

        LogInfo(
            BundyLogCategory.Combat, 1,
            $"[BundyKnockdown] getup-begin heldFor={heldFor:F2}s target={CurrentKnockdownHoldSeconds():F2}s " +
            $"getUpSpeed={KnockdownGetUpAnimatorSpeed:F2}");
    }

    // A second earned or forced knockdown while he is already down restarts the hold. During the fall
    // the hold has not begun (nothing to restart); during the hold the timer and scream reset; during
    // the get-up the animator rewinds to the ground pose first. A captured Stranger's knockdown never
    // restarts: only the rig ends it.
    private void RestartKnockdownHold(int force)
    {
        if (_rigCaptured)
            return;

        _nextStaggerAllowedAt = Time.time + StaggerCooldownSeconds;
        _staggerKnockdownStartedAt = Time.time; // re-feed the watchdog for the extended stay
        _staggerKnockdownStateSeen = true;      // only reachable after the state actually played
        _knockdownRecoveryTauntArmed = true;

        switch (_knockdownPhase)
        {
            case KnockdownPhase.GetUp:
                if (creatureAnimator != null && _knockdownStateHash != 0)
                    creatureAnimator.Play(_knockdownStateHash, 0, KnockdownDownPoseNormalizedTime);
                _knockdownHoldOverrideSeconds = -1f;
                BeginKnockdownDownPhase($"knockdown restart during get-up (force={force})");
                break;
            case KnockdownPhase.Down:
                _knockdownHoldOverrideSeconds = -1f;
                BeginKnockdownDownPhase($"knockdown restart during hold (force={force})");
                break;
            default:
                // Fall (or the pre-state gap): the fall is still playing and the hold will begin
                // on its own; the reset watchdog above is the whole restart.
                if (DebugLogs)
                    LogInfo($"[BundyStagger] decision=knockdown-restart-absorbed phase={_knockdownPhase} force={force}");
                break;
        }

        if (IsOwner)
            WipeStrangerKnowledgeAfterKnockdown();
    }

    // Owner: the stagger action window rolls forward while the knockdown lives, so the standard
    // UpdateActionFallbacks release cannot fire mid-hold; ExitStaggerKnockdown clamps it back to
    // "now" and the very same CompleteAction("fallback end") seam releases him. Zero new seams.
    private void MaintainKnockdownActionWindow()
    {
        if (!IsOwner || _actionKind != ActionKind.Stagger)
            return;

        float minEnd = Time.time + KnockdownActionWindowLeadSeconds;
        if (_actionRecoverFallbackAt < minEnd)
            _actionRecoverFallbackAt = minEnd;
    }

    // Before the server's pick arrives, the shortest hold.
    private float CurrentKnockdownHoldSeconds()
    {
        return _knockdownHoldOverrideSeconds > 0f ? _knockdownHoldOverrideSeconds : KnockdownHoldMinSeconds;
    }

    [ClientRpc]
    private void SetKnockdownHoldClientRpc(float holdSeconds)
    {
        _knockdownHoldOverrideSeconds = Mathf.Clamp(holdSeconds, KnockdownHoldMinSeconds, KnockdownHoldMaxSeconds);
    }

    // THE knockdown exit (C1.2): every internal path that ends the knockdown funnels through here —
    // phase completion, state-never-entered timeout, watchdog, animator loss, preempting stagger,
    // the dead anim-event OnStaggerEnd. Restores animator speed, fires the armed recovery taunt,
    // and hands the agent back through the standard action seam.
    private void ExitStaggerKnockdown(string reason)
    {
        bool endedLiveKnockdown = _staggerKnockdownActive;
        RestoreStaggerAnimatorSpeed();
        _staggerKnockdownActive = false;
        FinishKnockdownExit(reason);

        // Owner: clamp the stagger action window to now so UpdateActionFallbacks (later this same
        // frame) completes it through CompleteAction -> ResumeMovementAfterAction — the ONE
        // unconditional unlock. Only when a LIVE knockdown ended here: the routine "preempted by
        // new stagger" call while no knockdown is running must never truncate the small staggers'
        // own action windows.
        if (endedLiveKnockdown &&
            IsOwner &&
            _actionKind == ActionKind.Stagger &&
            _actionRecoverFallbackAt > Time.time)
        {
            _actionRecoverFallbackAt = Time.time;
        }
    }

    // Shared teardown for both the internal exit above and externally-observed clears. Resets the
    // phase state and fires the armed taunt exactly once per knockdown.
    private void FinishKnockdownExit(string reason)
    {
        KnockdownPhase endedPhase = _knockdownPhase;
        bool wasDown = endedPhase == KnockdownPhase.Down || endedPhase == KnockdownPhase.GetUp;
        float heldFor = wasDown && !float.IsNegativeInfinity(_knockdownDownEnteredAt)
            ? Time.time - _knockdownDownEnteredAt
            : 0f;

        _knockdownPhase = KnockdownPhase.None;
        _knockdownHoldOverrideSeconds = -1f;
        _knockdownDownEnteredAt = float.NegativeInfinity;
        // Release the root BEFORE the action seam runs: CompleteAction -> ResumeMovementAfterAction ->
        // UnlockAgentForMovement warps on any agent/transform desync past 0.5 m, and re-seating from the
        // pin first is what guarantees that check finds nothing to correct.
        EndKnockdownRootPin(reason);

        if (endedPhase != KnockdownPhase.None)
        {
            // A knockdown that actually put him down grants the post-recovery immunity window
            // (runs identically on every client — the decision gate is client-local anyway).
            _knockdownImmunityUntil = Time.time + KnockdownImmunitySeconds;
            // #288: he stands up with a full stagger bar. Whatever damage was banked into it while
            // he lay there is spent — the knockdown WAS the payoff for it.
            ResetStaggerBar();
            LogInfo(
                BundyLogCategory.Combat, 1,
                $"[BundyKnockdown] release reason={reason} endedPhase={endedPhase} " +
                $"downFor={heldFor:F2}s total={Time.time - _staggerKnockdownStartedAt:F2}s " +
                $"immuneFor={KnockdownImmunitySeconds:F0}s staggerBar={_staggerBar:F0}");
        }

        if (_knockdownRecoveryTauntArmed)
        {
            _knockdownRecoveryTauntArmed = false;
            if (!isEnemyDead)
                QueueKnockdownRecoveryTaunt();
        }
    }

    private void SetStaggerAnimatorSpeed(float speed)
    {
        if (creatureAnimator == null)
            return;

        creatureAnimator.speed = speed;
        // Flag any non-1 speed (including the frozen 0 hold) so every RestoreStaggerAnimatorSpeed
        // caller — including the defensive ones in Actions/Core — puts it back. Speed != 1 must
        // never survive a knockdown exit.
        _staggerAnimatorSlowdownActive = !Mathf.Approximately(speed, 1f);
    }

    // Getting put on the floor and climbing back up is the loudest provocation in the fight, so he
    // answers it. Armed at knockdown START (_knockdownRecoveryTauntArmed) and fired from
    // FinishKnockdownExit on EVERY recovery path, including external clears, so "player keeps hitting
    // me" cannot disarm it. Only on a knockdown that actually played (_staggerKnockdownStateSeen): the
    // "DoStagger never landed" timeout is a non-event with nothing to react to. Owner-only because
    // TryPlayPendingTaunt runs behind Core.Update's owner gate, while this method runs on every client.
    //
    // Its own cooldown keeps a frustration cluster (stagger, recover, stagger again) from chaining
    // taunts back to back, which reads as a stutter instead of a threat.
    private void QueueKnockdownRecoveryTaunt()
    {
        if (!IsOwner || _isAfterlifePossessed || !_staggerKnockdownStateSeen || !TauntsEnabled || !BasicActionsEnabled)
            return;

        if (Time.time < _nextKnockdownRecoveryTauntAt)
            return;

        _nextKnockdownRecoveryTauntAt = Time.time + KnockdownRecoveryTauntCooldownSeconds;
        _tauntPending = true;
        // Issue #205: tag the SOURCE. _tauntPending is shared with the first-attack and fresh-kill
        // taunts, and only this one — being put on the floor and climbing back up — promotes him to
        // the overhead sprint. Consumed when the taunt's action completes (Actions.cs CompleteAction).
        _sprintPendingFromTaunt = UsesOverheadSprint && SprintAfterKnockdownTauntEnabled;
        LogInfo("Taunt queued: knockdown recovery." + (_sprintPendingFromTaunt ? " Sprint armed." : string.Empty));
    }

    private void RestoreStaggerAnimatorSpeed()
    {
        if (creatureAnimator != null && _staggerAnimatorSlowdownActive)
            creatureAnimator.speed = 1f;
        _staggerAnimatorSlowdownActive = false;
    }

    // ---- Intimidation taunt --------------------------------------------------------------------
    // Fires when free (not action-locked) if a taunt was queued by the first attack or a kill.
    private bool TryPlayPendingTaunt()
    {
        if (!_tauntPending || !TauntsEnabled || !BasicActionsEnabled || creatureAnimator == null)
            return false;

        _tauntPending = false;
        PlayEmote(TauntEmoteIndex);
        LogInfo("Taunt: playing Taunt_Stomp (first attack / kill).");
        return true;
    }

    protected void SetAnimatorIntegerThenTrigger(string integerParameterName, int value, string triggerParameterName)
    {
        SetAnimatorInteger(integerParameterName, value);
        SetAnimatorTrigger(triggerParameterName);
    }

    protected void SetAnimatorTriggerOnly(string triggerParameterName)
    {
        SetAnimatorTrigger(triggerParameterName);
    }

    protected abstract int SelectBasicAttackIndex(int nearbyLivingPlayerCount, int lastAttackIndex);
    protected virtual int SelectFinisherBodyIndex(int lastBodyIndex)
    {
        return PickNoRepeatIndex(Mathf.Max(1, FinisherBodyCount), lastBodyIndex);
    }

    protected virtual int SelectFinisherEntryIndex(int bodyIndex)
    {
        return 0;
    }

    protected abstract void PlayFinisherAnimation(int entryIndex, int bodyIndex);

    protected virtual bool TryBeginPairedFinisher(PlayerControllerB victim, int entryIndex, int bodyIndex)
    {
        return false;
    }

    protected virtual bool IsPairedFinisherVictimReady(PlayerControllerB victim, int entryIndex, int bodyIndex)
    {
        return true;
    }

    protected virtual void ReleasePairedFinisher(PlayerControllerB victim, int entryIndex, int bodyIndex, string reason)
    {
    }

    protected virtual bool IsPairedFinisherVictimActive(PlayerControllerB victim)
    {
        return _activeFinisherVictimPaired;
    }

    protected virtual float GetBasicAttackStartRange(float baseRange)
    {
        return baseRange;
    }

    protected virtual float GetBasicAttackImpactDelay(int attackIndex)
    {
        return AttackImpactFallbackSeconds;
    }

    protected virtual float GetBasicAttackRecoverDelay(int attackIndex)
    {
        return AttackRecoverFallbackSeconds;
    }

    protected virtual void PlayPullStartAnimation()
    {
    }

    public void OnAttackImpact()
    {
        if (_actionKind != ActionKind.Attack || _attackHitConfirmed || _actionImpactResolved)
            return;

        string damageSource = _dispatchingAttackImpactFallback ? "fallback timer" : "AnimationEvent";
        if (RequiresPhysicalBasicAttackContact &&
            !_activeAttackCountsAsGrab &&
            Time.time > _attackActiveWindowEndAt &&
            !TryGetLatchedBasicAttackContactTarget(out _))
        {
            FinalizeAttackMiss($"{damageSource}: late impact event", Time.time - _actionStartedAt);
            return;
        }

        EnterAttackPhase(AttackPhase.Active, damageSource);
        UpdateChainsawBladeHitboxWindow();

        if (_activeAttackCountsAsGrab || !RequiresPhysicalBasicAttackContact)
        {
            ResolveBasicAttackImpact(damageSource, finalizeMissImmediately: true);
            return;
        }

        if (ResolveBasicAttackImpact(damageSource, finalizeMissImmediately: false))
            return;

        if (DebugLogs)
        {
            LogAnimEvent(
                nameof(OnAttackImpact),
                $"active window opened without contact; phase={_attackPhase}, remaining={Mathf.Max(0f, _attackActiveWindowEndAt - Time.time):F2}s");
        }
    }

    private bool ResolveBasicAttackImpact(string damageSource, bool finalizeMissImmediately)
    {
        if (_actionKind != ActionKind.Attack || _attackHitConfirmed || _actionImpactResolved)
            return false;

        float elapsed = Time.time - _actionStartedAt;
        if (RequiresActiveMovementLoopAudioForAttacks && !IsMovementLoopAudioWindowReady())
        {
            FinalizeAttackMiss($"{damageSource}: movement-loop audio expired", elapsed);
            return false;
        }

        if (RequiresPhysicalBasicAttackContact &&
            !_activeAttackCountsAsGrab &&
            Time.time > _attackActiveWindowEndAt &&
            !TryGetLatchedBasicAttackContactTarget(out _))
        {
            if (finalizeMissImmediately)
                FinalizeAttackMiss($"{damageSource}: late physical impact", elapsed);
            return false;
        }

        PlayerControllerB victim = ResolveBasicAttackImpactTarget();
        bool usingLatchedPhysicalContact = IsLatchedBasicAttackContactTarget(victim);

        // Actual runtime blade contact is authoritative, but still bounded by the attack's start range so
        // a legitimate long blade swing is not vetoed by Bundy's root while impossible far hits stay blocked.
        if (victim != null && RequiresPhysicalBasicAttackContact && !_activeAttackCountsAsGrab)
        {
            float rootReach = MaxPhysicalBasicAttackRootReach;
            float reach = usingLatchedPhysicalContact ? MaxLatchedPhysicalBasicAttackRootReach : rootReach;
            float rootDistance = Vector3.Distance(transform.position, victim.transform.position);
            if (rootDistance > reach)
            {
                LogAnimEvent(
                    nameof(OnAttackImpact),
                    $"rejected far victim {PlayerLabel(victim)}: {rootDistance:F2}m > reach {reach:F2}m; " +
                    $"latchedBladeContact={usingLatchedPhysicalContact}");
                victim = null;
            }
            else if (usingLatchedPhysicalContact && rootDistance > rootReach)
            {
                LogAnimEvent(
                    nameof(OnAttackImpact),
                    $"accepted latched blade contact beyond root reach {PlayerLabel(victim)}: " +
                    $"{rootDistance:F2}m > rootReach {rootReach:F2}m <= latchedReach {reach:F2}m; runtime-saw-contact=true");
            }
        }

        if (victim == null)
        {
            if (finalizeMissImmediately)
                FinalizeAttackMiss(damageSource, elapsed);
            return false;
        }

        _attackHitConfirmed = true;
        _actionImpactResolved = true;
        ClearChainsawBladeHitboxWindow($"impact resolved: {damageSource}");

        if (BundyPossessionPolicy.ShouldSuppressBasicAttackDamage(_activeActionSuppressDamage, _isAfterlifePossessed, _possessedAllowLethal))
        {
            PlayRandomBundyAudio(BasicAttackDamageAudioCue, BasicAttackDamageAudioVolume, 0.96f, 1.05f);
            EnterAttackPhase(AttackPhase.Recovery, damageSource);
            return true;
        }

        float victimDistance = usingLatchedPhysicalContact
            ? _latchedBasicAttackRootDistance
            : Vector3.Distance(transform.position, victim.transform.position);

        Vector3 knockbackStart = victim.transform.position;
        Vector3 knockbackDirection = victim.transform.position - transform.position;
        knockbackDirection.y = 0f;
        if (knockbackDirection.sqrMagnitude < 0.001f)
            knockbackDirection = transform.forward;
        knockbackDirection.y = 0f;
        if (knockbackDirection.sqrMagnitude < 0.001f)
            knockbackDirection = Vector3.forward;
        knockbackDirection.Normalize();

        int forcedCriticalGeneration = _forcedCriticalGeneration;
        bool victimMayDie = victim.health <= BasicAttackDamage;
        ApplyBundyBasicAttackDamage(victim, BasicAttackDamage);
        StartCoroutine(GuardPlayerKnockback(victim, knockbackStart, knockbackDirection, KnockbackGuardSeconds, 0));
        if (victimMayDie)
            StartCoroutine(ConfirmBasicAttackKill(victim));
        ApplyBasicAttackBlood(victim);
        if (KeepMovementLoopAudioUntilBasicAttackImpact && !UsesFiniteMovementLoopAudioWindow)
            SetMovementLoopAudioRequested(false);

        int impactClipIndex = PlayRandomBundyAudio(BasicAttackDamageAudioCue, BasicAttackDamageAudioVolume, 0.96f, 1.05f);
        // Issue #210: blood follows the impact rather than joining it, offset past that clip's own
        // measured peak so the pair reads as "the hit caused this" instead of as one thicker hit.
        PlayBloodLayerForImpact(BasicAttackDamageAudioCue, impactClipIndex);
        // A hit that opened a forced-critical window hands off to the finisher, which has its own grind.
        if (_forcedCriticalGeneration == forcedCriticalGeneration)
            BeginSawFleshContact(victim);
        // contactToDamage: latency between the first physical blade overlap (latch) and damage
        // application — the Task B "exact moment" verification number. 0.000 = same frame.
        float contactToDamage = usingLatchedPhysicalContact && !float.IsNegativeInfinity(_latchedBasicAttackContactAt)
            ? Mathf.Max(0f, Time.time - _latchedBasicAttackContactAt)
            : -1f;
        // Job 1, verbosity 0 and staying there: this is the ONLY reliable hit marker Bundy emits.
        // attackHitConfirmed never prints true and cost an entire session a false "zero hits" reading.
        // Nothing about combat can be judged from a log that does not carry this line.
        LogInfo(BundyLogCategory.Combat, 0, $"BundyBasicAttackDamage attackIndex={_activeAttackIndex}, source={damageSource}, elapsed={elapsed:F3}s, victim={PlayerLabel(victim)}, victimDistance={victimDistance:F2}m, damage={BasicAttackDamage}, contactToDamage={(contactToDamage >= 0f ? contactToDamage.ToString("F3") + "s" : "<non-latched>")}.");
        _consecutiveAttackMisses = 0;
        // Issue #205: the no-contact sprint trigger measures from a LANDED hit, and this is the only
        // place one is confirmed. Sitting it beside the miss counter keeps the two readings of "did
        // that swing connect" in the same place.
        NoteLandedHitOnPlayer();
        if (!_isAfterlifePossessed && BundyGameplayPolishPolicy.TryArmFirstAttackTaunt(hitLanded: true, ref _hasActedOnce))
            _tauntPending = true;
        EnterAttackPhase(AttackPhase.Recovery, damageSource);
        return true;
    }

    // Vanilla DamagePlayer can crit-save a would-be-lethal hit (the player survives at 5 HP,
    // critically injured), and a real kill can resolve through an RPC a few frames later. The kill
    // must therefore be confirmed on the actual death flag; predicting it from pre-damage health
    // made Bundy drop his still-living target and stall waiting for a replacement assignment.
    private IEnumerator ConfirmBasicAttackKill(PlayerControllerB victim)
    {
        float deadline = Time.time + 1.5f;
        while (Time.time < deadline)
        {
            if (victim == null)
                yield break;

            if (victim.isPlayerDead)
            {
                if (!_isAfterlifePossessed)
                    _tauntPending = true; // taunt over a fresh kill
                HandleKilledTarget(victim, "basic attack");
                yield break;
            }

            yield return null;
        }

        LogInfo($"Basic attack was predicted lethal but {PlayerLabel(victim)} survived (crit-save); keeping target.");
    }

    private void FinalizeAttackMiss(string damageSource, float elapsed)
    {
        if (_actionKind != ActionKind.Attack || _attackHitConfirmed)
            return;

        _actionImpactResolved = true;
        ClearChainsawBladeHitboxWindow($"miss: {damageSource}");
        _consecutiveAttackMisses++;
        EnterAttackPhase(AttackPhase.Recovery, damageSource);
        string targetMode = RequiresPhysicalBasicAttackContact && !_activeAttackCountsAsGrab
            ? "no physical contact"
            : "no valid target in range";
        LogAnimEvent(nameof(OnAttackImpact), $"missed; source={damageSource}, elapsed={elapsed:F3}s, {targetMode}, missCount={_consecutiveAttackMisses}");
    }

    public void OnAttackRecover()
    {
        if (_actionKind != ActionKind.Attack || _actionRecoverResolved)
            return;

        _actionRecoverResolved = true;
        CompleteAction("attack recover");
    }

    public void OnFinisherGrab()
    {
        if (_actionKind != ActionKind.Finisher || _actionGrabResolved)
            return;

        _actionGrabResolved = true;
        PlayerControllerB victim = ResolveLockedActionTarget(FinisherAttackRange + 0.75f);
        if (BundyFinisherGenerationGate.IsFinisherOwnVictim(GetPlayerIndex(victim), GetPlayerIndex(_activeFinisherVictim)))
        {
            _actionTarget = victim;
            _grabbedTarget = victim;
            MarkGrabConnected(victim);
            string pairedStatus = _activeFinisherVictimPaired
                ? "paired victim animation active"
                : "paired victim animation unavailable";
            LogAnimEvent(nameof(OnFinisherGrab), $"grabbed {PlayerLabel(victim)}; {pairedStatus}");
        }
        else
        {
            _activeFinisherVictimPaired = false;
            LogAnimEvent(nameof(OnFinisherGrab), victim == null
                ? "no valid victim; paired victim animation unavailable"
                : $"resolved {PlayerLabel(victim)} is not this finisher's victim {PlayerLabel(_activeFinisherVictim)}; no grab, paired victim animation unavailable");
        }
    }

    public void OnFinisherImpact()
    {
        if (_actionKind != ActionKind.Finisher || _actionImpactResolved)
            return;

        PlayerControllerB victim = ResolveLockedActionTarget(FinisherAttackRange + 1f);
        int victimIndex = GetPlayerIndex(victim);
        int finisherVictimIndex = GetPlayerIndex(_activeFinisherVictim);
        bool ownVictim = BundyFinisherGenerationGate.IsFinisherOwnVictim(victimIndex, finisherVictimIndex);
        // #1702 S11 D1: an early AnimationEvent requests the kill; the server-clock timeline decides it.
        if (_activeFinisherVictimPaired &&
            _finisherTimeline.ShouldDeferEvent(FinisherClockNow(), BundyFinisherMilestone.Kill, out double remaining))
        {
            if (ownVictim)
                TryStartFinisherBlood(victim);
            LogAnimEvent(nameof(OnFinisherImpact), $"early paired impact deferred for {remaining:F2}s");
            return;
        }

        _actionImpactResolved = true;
        // #1702 S11 D3: a paired chainsaw finisher Released before its kill (interrupted) never kills.
        bool releasedBeforeKill = IsServer &&
            IsChainsawFinisherActionId(_activePairedActionId) &&
            _finisherSnapshot.Value.Phase == BundyFinisherSnapshot.PhaseReleased;
        bool victimAnimationActive = victim != null && _activeFinisherVictimPaired && IsPairedFinisherVictimActive(victim);
        if (!BundyFinisherGenerationGate.ShouldLandFinisherKill(victimIndex, finisherVictimIndex, releasedBeforeKill, victimAnimationActive))
        {
            LogAnimEvent(nameof(OnFinisherImpact), victim == null
                ? "missed; no valid victim in range"
                : !ownVictim
                    ? $"resolved {PlayerLabel(victim)} is not this finisher's victim {PlayerLabel(_activeFinisherVictim)}; miss"
                    : $"lethal impact suppressed for {PlayerLabel(victim)}; finisher generation released");
            return;
        }

        if (!victimAnimationActive)
            LogAnimEvent(nameof(OnFinisherImpact), $"lethal impact for {PlayerLabel(victim)} as a plain hit; paired victim animation inactive on this peer");

        TryStartFinisherBlood(victim);
        ApplyFinisherBlood(victim);

        // #1863 D2: the away direction is horizontal, so the launch is BundyFinisherLaunch.LevelSpeed
        // (~5.5 m/s) for every pair, however the two roots differ in height, and stays a BloodVFX blast.
        Vector3 away = victim.transform.position - transform.position;
        away.y = 0f;
        if (away.sqrMagnitude < 1e-4f)
        {
            away = transform.forward;
            away.y = 0f;
            if (away.sqrMagnitude < 1e-4f)
                away = Vector3.forward;
        }

        away.Normalize();
        Vector3 force = away * BundyFinisherLaunch.AwaySpeed + Vector3.up * BundyFinisherLaunch.UpSpeed;
        // #323: this one-shot fires at the kill frame, which is exactly where the gore soundtrack's
        // REMOVE phase already lands its pull-out. Two hits on the same frame read as one smeared
        // hit, not as two events, and the removal is the authored one — so when the phased set is
        // live this is suppressed rather than layered. It stays as the whole finisher's audio when
        // ChainsawFinisherCuttingAudio is off or the gore clips are missing, which is the only
        // reason not to simply delete it. (ChainsawFinisherDamage also backs the basic-attack pool;
        // that path is untouched.)
        //
        // Gated on the LIVE phase state, not on the static config+asset check: the phases are only
        // scheduled when BeginSawCuttingLocal ran, which needs a presented paired finisher. A
        // finisher with no presentation here (an unpaired finisher, or a victim never presented on
        // this peer) has no removal to collide with, and gating on the static flag would leave it
        // with no finisher audio at all.
        //
        // #1702 S11 D1: a presented, generation-gated finisher plays this cue locally on every peer —
        // here on the AI owner at its kill, on every other client from its own timeline at the same
        // server time (UpdateFinisherKillCueLocal) — so it is not broadcast and a listen host hears it
        // once. Anything else keeps the broadcast.
        if (FinisherDamageAudioCue.HasValue &&
            !TryPlayOwnerFinisherKillCueLocal() &&
            !_finisherGoreAudioActive)
        {
            PlayRandomBundyAudio(FinisherDamageAudioCue.Value, ChainsawAudioVolume, 0.98f, 1.02f);
        }

        if (IsServer)
        {
            // #1702 S11 D3: Killed before the kill RPC; the generation makes a late or repeated kill
            // RPC harmless on every receiver. D4: the kill carries its generation's variant, captured
            // here once, so the retry after CompleteAction cleared the action's fields asks the
            // victim's owner for the same gib.
            uint generation = MarkFinisherSnapshotKilledServer();
            BundyFinisherSnapshot killedSnapshot = _finisherSnapshot.Value;
            byte bodyIndex = (byte)BundyFinisherGenerationGate.KillBodyIndex(
                generation, killedSnapshot.Generation, killedSnapshot.BodyIndex, ResolveLocalFinisherBodyIndex());
            KillFinisherVictimClientRpc(victimIndex, force, generation, bodyIndex);
            // KillPlayer executes on the victim owner's client, so the server must confirm the real
            // death flag before retargeting — otherwise a lagged/disconnected owner leaves a live
            // player Bundy has already stopped targeting (issue #275).
            StartCoroutine(ConfirmFinisherKill(victim, victimIndex, force, generation, bodyIndex));
        }
        else
        {
            KillLocalVictim(victimIndex, force, repeat: false, generation: 0u, ResolveLocalFinisherBodyIndex());
            HandleKilledTarget(victim, "finisher");
        }

        LogAnimEvent(nameof(OnFinisherImpact), $"kill issued for {PlayerLabel(victim)}");
    }

    // Finisher counterpart of ConfirmBasicAttackKill: the kill RPC only takes effect on the victim
    // owner's client, so retarget/teardown must wait for the replicated death flag. On timeout the
    // RPC is re-issued once (covers a dropped/late delivery), then the fallback is server-visible
    // lethal damage — the victim either dies or is re-acquired, never silently ignored while alive.
    // #1702 S11: the retry and the fallback belong to one finisher generation; a newer finisher on
    // this Bundy ends them. The 1.5 s windows are server-local retry timeouts, not milestones.
    private IEnumerator ConfirmFinisherKill(PlayerControllerB victim, int playerIndex, Vector3 force, uint generation, byte bodyIndex)
    {
        float deadline = Time.time + 1.5f;
        while (Time.time < deadline)
        {
            if (victim == null || !IsFinisherGenerationCurrentServer(generation))
                yield break;

            if (victim.isPlayerDead)
            {
                HandleKilledTarget(victim, "finisher");
                yield break;
            }

            yield return null;
        }

        if (!IsFinisherGenerationCurrentServer(generation))
            yield break;

        LogWarning($"Finisher kill unconfirmed for {PlayerLabel(victim)} after 1.5s; re-issuing kill RPC (generation={generation}).");
        KillFinisherVictimClientRpc(playerIndex, force, generation, bodyIndex);

        deadline = Time.time + 1.5f;
        while (Time.time < deadline)
        {
            if (victim == null || !IsFinisherGenerationCurrentServer(generation))
                yield break;

            if (victim.isPlayerDead)
            {
                HandleKilledTarget(victim, "finisher");
                yield break;
            }

            yield return null;
        }

        // The owner never executed the kill (lagged out or disconnected mid-finisher). Lethal
        // damage through the replicated damage path keeps the outcome server-visible; sized past
        // both current health and the 50-damage crit-save threshold so it cannot be survived.
        if (!IsFinisherGenerationCurrentServer(generation))
            yield break;

        LogWarning($"Finisher kill still unconfirmed for {PlayerLabel(victim)}; falling back to server-visible lethal damage before retargeting.");
        if (IsLivingPlayer(victim))
            ApplyBundyBasicAttackDamage(victim, Mathf.Max(100, victim.health));
        HandleKilledTarget(victim, "finisher kill fallback");
    }

    public void OnFinisherEnd()
    {
        if (_actionKind != ActionKind.Finisher || _actionRecoverResolved)
            return;

        if (_activeFinisherVictimPaired &&
            _finisherTimeline.ShouldDeferEvent(FinisherClockNow(), BundyFinisherMilestone.Recover, out double remaining))
        {
            LogAnimEvent(nameof(OnFinisherEnd), $"early paired end deferred for {remaining:F2}s");
            return;
        }

        _actionRecoverResolved = true;
        CompleteAction("finisher end");
    }

    // AnimationEvent entry point, kept parameterless and named for the animator: the 14 directional
    // locomotion clips bake OnFootstep (BundyAnimationEventForwarder relays it) and
    // EnsureLocomotionFootstepEvents adds it to the four clips that ship without. #1746 SP4: every
    // client runs it off its own animator, so no footstep crosses the network.
    public void OnFootstep()
    {
        if (isEnemyDead)
            return;

        PlayVanillaFootstepLocal(tauntStomp: false);
    }

    /// <summary>
    /// #1746 SP4: vanilla <c>PlayerControllerB.PlayFootstepSound</c> (PCB:4314-4351) on Bundy's own
    /// emitter, played locally on every client with no owner/server gate and no RPC: the surface from
    /// <see cref="ResolveVanillaFootstepSurfaceIndex"/>, a random clip that never repeats the previous
    /// one, pitch 0.93-1.07, 0.9 sprinting / 0.6 walking, PlayOneShot and the walkie-talkie relay. A
    /// taunt stomp plays at the sprint volume times TauntStompVolumeScale (clamped to 1) and is pitched
    /// down by TauntStompPitchScale.
    /// </summary>
    private void PlayVanillaFootstepLocal(bool tauntStomp)
    {
        // Per client: blend trees, crossfades and the LungeLowerBody layer can raise two events for
        // one plant.
        if (Time.time < _nextFootstepAudioAt)
            return;

        StartOfRound round = StartOfRound.Instance;
        FootstepSurface[] surfaces = round != null ? round.footstepSurfaces : null;
        if (surfaces == null || surfaces.Length == 0)
            return;

        // A fresh AudioSource is 2D at full volume: never play on one the vanilla profile has not reached.
        EnsureFootstepAudioSource();
        AudioSource source = _footstepAudioSource;
        if (source == null || !TryApplyVanillaMovementAudioProfile())
            return;

        int surfaceIndex = ResolveVanillaFootstepSurfaceIndex(round, surfaces);
        AudioClip[] clips = surfaces[surfaceIndex].clips;
        if (clips == null || clips.Length == 0)
            return;

        // PCB:4324-4328, stepping past null entries the way WhistleblowerEnemyAI.TryPlayVanillaFootstep does.
        int clipIndex = UnityEngine.Random.Range(0, clips.Length);
        if (clipIndex == _lastFootstepClipIndex)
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
            return;

        _nextFootstepAudioAt = Time.time + FootstepAudioMinInterval;
        _lastFootstepClipIndex = clipIndex;
        float volume = tauntStomp
            ? Mathf.Clamp01(SprintFootstepVolume * TauntStompVolumeScale)
            : IsFootstepSprinting() ? SprintFootstepVolume : WalkFootstepVolume;
        float pitch = UnityEngine.Random.Range(0.93f, 1.07f) * (tauntStomp ? TauntStompPitchScale : 1f);
        source.pitch = pitch;
        source.PlayOneShot(clip, volume);
        WalkieTalkie.TransmitOneShotAudio(source, clip, volume);
        EmitFootstepNoise(source.transform.position);

        if (_loggedFirstLocalFootstep)
            return;

        _loggedFirstLocalFootstep = true;
        WriteFootstepLine(
            $"first footstep played locally ({(tauntStomp ? "taunt foot-plant" : "animation event")}, no RPC): " +
            $"surface '{surfaces[surfaceIndex].surfaceTag}' clip '{clip.name}' volume {volume:F2} pitch {pitch:F2} " +
            $"mixer='{(source.outputAudioMixerGroup != null ? source.outputAudioMixerGroup.name : "<none>")}' isServer={IsServer}");
    }

    // #1746 SP4: vanilla asks a remote player's body animator (IsTag("Sprinting"), PCB:4330). Bundy asks
    // his own body animator's parameters, which agree on every client: MotionState is written locally on
    // every peer (the owner's AI, observers' UpdateObservedLocomotionVisuals) and the root's NetworkAnimator
    // drives the Visual Animator (bundy.bundle), so the owner's Sprinting bool reaches every client too.
    private bool IsFootstepSprinting()
    {
        if (creatureAnimator == null || creatureAnimator.runtimeAnimatorController == null)
            return false;

        if (creatureAnimator.GetInteger(BundyAnimatorParams.MotionState) == BundyAnimatorParams.MotionRun)
            return true;

        return HasAnimatorBoolParameter(BundyAnimatorParams.Sprinting, ref _hasSprintingParameter) &&
            creatureAnimator.GetBool(BundyAnimatorParams.Sprinting);
    }

    /// <summary>
    /// #1746 SP4: vanilla <c>PlayerControllerB.GetCurrentMaterialStandingOn</c> (PCB:4251-4312) from the
    /// Bundy root: the same 6 m ray from a metre up, walkable-surfaces mask and trigger rule; on terrain
    /// outside the ship phase the dominant splat layer picks surface 5 or 4; otherwise the current
    /// surface's tag is checked first, then the first CompareTag match. A miss keeps the previous
    /// surface. Vanilla's slippery index 12 is left out on purpose: it is forced from the local
    /// player's slipperyFloor / slimeSlipAudioVolumeSync (PCB:4316-4319), state Bundy does not have.
    /// </summary>
    private int ResolveVanillaFootstepSurfaceIndex(StartOfRound round, FootstepSurface[] surfaces)
    {
        var ray = new Ray(transform.position + Vector3.up, -Vector3.up);
        if (Physics.Raycast(ray, out RaycastHit hit, 6f, round.walkableSurfacesMask, QueryTriggerInteraction.Ignore))
        {
            if (hit.collider.GetComponent<Terrain>() != null && !round.inShipPhase)
            {
                if (TryGetDominantTerrainLayer(round, hit.point, out int dominantLayer))
                {
                    // PCB:4284-4296: level 2's terrain keeps that surface on splat layer 2, every other moon on 1.
                    int surfaceFiveLayer = round.currentLevel != null && round.currentLevel.levelID == 2 ? 2 : 1;
                    _vanillaFootstepSurfaceIndex = dominantLayer == surfaceFiveLayer ? 5 : 4;
                }
            }
            else if (!hit.collider.CompareTag(surfaces[Mathf.Clamp(_vanillaFootstepSurfaceIndex, 0, surfaces.Length - 1)].surfaceTag))
            {
                for (int i = 0; i < surfaces.Length; i++)
                {
                    if (hit.collider.CompareTag(surfaces[i].surfaceTag))
                    {
                        _vanillaFootstepSurfaceIndex = i;
                        break;
                    }
                }
            }
        }

        return Mathf.Clamp(_vanillaFootstepSurfaceIndex, 0, surfaces.Length - 1);
    }

    // PCB:4265-4283 against vanilla's own once-per-round alphamap cache on StartOfRound
    // (gotCurrentTerrainAlphamaps / currentTerrainAlphaMaps, cleared by SetShipReadyToLand back in
    // orbit): whichever of Bundy or a player steps on terrain first fills it, and no
    // footstep after that allocates. The bounds check stands in for the exception vanilla would throw
    // on a point off Terrain.activeTerrain's splat map; the caller then keeps the previous surface.
    private static bool TryGetDominantTerrainLayer(StartOfRound round, Vector3 worldPoint, out int dominantLayer)
    {
        dominantLayer = 0;
        Terrain terrain = Terrain.activeTerrain;
        TerrainData data = terrain != null ? terrain.terrainData : null;
        if (data == null)
            return false;

        if (!round.gotCurrentTerrainAlphamaps)
        {
            round.gotCurrentTerrainAlphamaps = true;
            round.currentTerrainAlphaMaps = data.GetAlphamaps(0, 0, data.alphamapWidth, data.alphamapHeight);
        }

        float[,,] alphaMaps = round.currentTerrainAlphaMaps;
        if (alphaMaps == null)
            return false;

        // ConvertToSplatMapCoordinate (PCB:4242-4249).
        Vector3 origin = terrain.transform.position;
        int x = (int)((worldPoint.x - origin.x) / data.size.x * data.alphamapWidth);
        int z = (int)((worldPoint.z - origin.z) / data.size.z * data.alphamapHeight);
        if (z < 0 || z >= alphaMaps.GetLength(0) || x < 0 || x >= alphaMaps.GetLength(1))
            return false;

        float strongest = 0f;
        int layers = alphaMaps.GetLength(2);
        for (int i = 0; i < layers; i++)
        {
            if (strongest < alphaMaps[z, x, i])
            {
                strongest = alphaMaps[z, x, i];
                dominantLayer = i;
            }
        }

        return true;
    }

    // #1746 SP4: the four locomotion clips bundy.bundle ships without OnFootstep events, as fractions
    // of clip length: the steady-state plants the replaced per-frame replay produced, as confirmed in
    // game. Its walk 0.090 and run 0.096 entries re-fired the previous cycle's last plant and the 0.18 s
    // debounce always ate them, so they are gone. The sprint plants come from author_bundy_sprint_set.py:
    // the loop's two stride_phase contacts, and the intro's one audible plant (its right foot; the
    // left's first contact is a standing pose and its next one is the loop's own first plant).
    private static readonly float[] WalkForwardFootstepFractions = { 0.525f, 0.960f };
    private static readonly float[] RunForwardFootstepFractions = { 0.504f, 0.912f };
    private static readonly float[] SprintLoopFootstepFractions = { 0.020f, 0.520f };
    private static readonly float[] SprintIntroFootstepFractions = { 0.646f };

    // Process-wide: the clips are shared bundle assets, so one pass per clip serves every spawn.
    private static readonly HashSet<int> FootstepEventPreparedClipIds = new HashSet<int>();

    private static float[] GetMissingFootstepEventFractions(string clipName)
    {
        switch (clipName)
        {
            case "Chainsaw_WalkForward":
                return WalkForwardFootstepFractions;
            case "Chainsaw_RunForward":
                return RunForwardFootstepFractions;
            case "Chainsaw_Sprint_Overhead_Loop":
                return SprintLoopFootstepFractions;
            case "Chainsaw_Sprint_Overhead_Intro":
                return SprintIntroFootstepFractions;
            default:
                return null;
        }
    }

    /// <summary>
    /// #1746 SP4: adds the missing OnFootstep events once per clip per process (the
    /// BlacksiteSoldierAI.PrepareControllerAnimationEvents pattern). A clip that already carries one is
    /// left alone, so the directional clips keep their baked events and a bundle that bakes these four
    /// wins. Called from ResolveRuntimeReferences; the per-spawn controller latch keeps it to one walk.
    /// </summary>
    private void EnsureLocomotionFootstepEvents()
    {
        // Null when the animator has no controller yet.
        RuntimeAnimatorController controller = creatureAnimator != null ? creatureAnimator.runtimeAnimatorController : null;
        if (controller == null || ReferenceEquals(controller, _footstepEventsController))
            return;

        _footstepEventsController = controller;
        StringBuilder added = null;
        int addedEvents = 0;
        AnimationClip[] clips = controller.animationClips;
        for (int i = 0; i < clips.Length; i++)
        {
            AnimationClip clip = clips[i];
            float[] fractions = clip != null ? GetMissingFootstepEventFractions(clip.name) : null;
            if (fractions == null || !FootstepEventPreparedClipIds.Add(clip.GetInstanceID()) || ClipHasFootstepEvent(clip))
                continue;

            int clipEvents = 0;
            try
            {
                float length = Mathf.Max(clip.length, 0.1f);
                for (int f = 0; f < fractions.Length; f++)
                {
                    clip.AddEvent(new AnimationEvent
                    {
                        functionName = nameof(BundyAnimationEventForwarder.OnFootstep),
                        time = Mathf.Clamp(length * fractions[f], 0.01f, Mathf.Max(0.01f, length - 0.01f)),
                    });
                    clipEvents++;
                }
            }
            catch (Exception e)
            {
                LogWarning($"[BundyFootsteps] OnFootstep event injection failed on '{clip.name}' after {clipEvents} event(s): {e.Message}");
            }

            if (clipEvents == 0)
                continue;

            added ??= new StringBuilder();
            if (added.Length > 0)
                added.Append(", ");
            added.Append(clip.name).Append(" x").Append(clipEvents);
            addedEvents += clipEvents;
        }

        if (added != null)
            WriteFootstepLine($"OnFootstep AnimationEvents added at runtime (once per session): {added} ({addedEvents} events).");
    }

    private static bool ClipHasFootstepEvent(AnimationClip clip)
    {
        AnimationEvent[] events = clip.events;
        if (events == null)
            return false;

        for (int i = 0; i < events.Length; i++)
        {
            if (events[i] != null && events[i].functionName == nameof(BundyAnimationEventForwarder.OnFootstep))
                return true;
        }

        return false;
    }

    // #1746 SP4: the footstep playtest lines are ungated on purpose and each fires once (per spawn, or
    // per session for the event injection), so Lawson's log shows which path ran with DebugLogs off.
    private void WriteFootstepLine(string message)
    {
        if (BundyPlugin.Log != null)
            BundyPlugin.Log.LogInfo($"[{VariantName}] [BundyFootsteps] {message}");
        else
            Debug.Log($"[{VariantName}] [BundyFootsteps] {message}", this);
    }

    public void OnPullStartDone()
    {
        if (_actionKind != ActionKind.PullStart)
            return;

        CompleteAction("pull start done");
    }

    public void OnStaggerEnd()
    {
        // Dead in production (r40 rebake stripped all animation events) but kept wired: if events
        // ever return, this must still route through the ONE knockdown exit (C1.2).
        // A stun hold or the rig's capture outlasts the clip, so neither ends here.
        if (_rigCaptured || _stunHoldActive)
            return;

        ExitStaggerKnockdown("stagger end anim event");
        if (_actionKind != ActionKind.Stagger)
            return;

        CompleteAction("stagger end");
    }

    // Job 1: per-swing AnimationEvent tracing — 147 lines in run 5, every one at Warning level, which
    // is why they survived earlier attempts to thin the log by severity. Anim category, per-tick tier.
    protected void LogAnimEvent(string eventName, string message)
    {
        if (!ShouldLog(BundyLogCategory.Anim, 2)) return;
        LogWarning($"AnimationEvent {eventName}: {message}");
    }

    private bool DebugLogs => BundyPlugin.DebugLogsEnabled;
}
