using System;
using System.Collections;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;
using Y4NGZCompany.Facility.Elevators;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy.AI;

public abstract partial class BundyAIBase
{
    // #716 F4: both of these describe a steady state (Y4NGZInteractions absent, or a variant the
    // bundle cannot play), not an event. They fired at Warning on every single finisher; once per
    // Bundy is enough to diagnose either.
    private bool _warnedChainsawInteractionsUnavailable;
    private bool _warnedChainsawVariantSubstituted;

    protected bool BeginChainsawFinisherVictim(PlayerControllerB victim, int bodyIndex)
    {
        if (BundyVictimInteractionsBridge.IsAvailable && BeginChainsawFinisherVictimInteractions(victim, bodyIndex))
            return true;

        WarnOnce(
            ref _warnedChainsawInteractionsUnavailable,
            $"Chainsaw victim Interactions path unavailable for {PlayerLabel(victim)}; " +
            $"bodyIndex={bodyIndex}. No paired finisher; the Stranger's hit lands as a plain attack. " +
            "Logged once per Bundy.");
        _activeChainsawFinisherUsesInteractions = false;
        return false;
    }

    /// <summary>Preload's per-variant verdict, so a variant whose clip cannot load is never selected.</summary>
    protected bool IsChainsawFinisherVictimReady(int bodyIndex)
    {
        return BundyVictimInteractionsBridge.IsAvailable && BundyVictimInteractionsBridge.IsVariantAvailable(bodyIndex);
    }

    protected bool IsChainsawFinisherVictimPoolReady()
    {
        return BundyVictimInteractionsBridge.IsAvailable && BundyVictimInteractionsBridge.IsAnyVariantAvailable();
    }

    /// <summary>
    /// #321 (C6): the body indices this client can actually present, in selection order. Used by
    /// <see cref="BundyAIChainsaw.SelectFinisherBodyIndex"/> so a dead variant is skipped instead of
    /// being picked and playing nothing.
    /// </summary>
    protected bool IsChainsawFinisherBodyIndexSelectable(int bodyIndex)
    {
        return IsChainsawFinisherVictimReady(bodyIndex);
    }

    /// <summary>
    /// #321 (C6): the no-repeat pick assumed all three variants can play. When one cannot — its clip
    /// missing from the animationbundle, or its interaction refused by the API — picking it produced
    /// a finisher where the victim animated nothing, which reads in-game as "only one finisher ever
    /// plays". Skip proven-dead body indices, keeping the rotation across whatever is left.
    /// </summary>
    protected int SelectAvailableChainsawFinisherBodyIndex(int bodyIndex)
    {
        if (IsChainsawFinisherBodyIndexSelectable(bodyIndex))
            return bodyIndex;

        int bodyCount = Mathf.Max(1, FinisherBodyCount);
        for (int offset = 1; offset < bodyCount; offset++)
        {
            int candidate = (bodyIndex + offset) % bodyCount;
            if (!IsChainsawFinisherBodyIndexSelectable(candidate))
                continue;

            WarnOnce(
                ref _warnedChainsawVariantSubstituted,
                $"Chainsaw finisher variant bodyIndex={bodyIndex} is unavailable " +
                $"(interaction='{BundyVictimInteractionsBridge.DescribeInteractionId(bodyIndex)}'); " +
                $"substituting bodyIndex={candidate}. Logged once per Bundy.");
            return candidate;
        }

        LogWarning(
            $"No chainsaw finisher variant is available; keeping bodyIndex={bodyIndex} " +
            $"(interaction='{BundyVictimInteractionsBridge.DescribeInteractionId(bodyIndex)}'). " +
            "The victim will not animate.");
        return bodyIndex;
    }

    protected bool IsChainsawFinisherVictimActive(PlayerControllerB victim, int bodyIndex)
    {
        if (victim == null || victim.isPlayerDead)
            return false;

        // What actually started on this client: the bridge's own tracking, not a local bool set
        // before any client reported back. Tracking (not API liveness) is the question, so a
        // session that reached its natural end just before the release RPC still counts.
        if (_activeChainsawFinisherUsesInteractions)
            return BundyVictimInteractionsBridge.IsVictimFinisherTracked(victim, bodyIndex);

        return BundyVictimInteractionsBridge.IsVictimFinisherActive(victim, bodyIndex);
    }

    protected void ReleaseChainsawFinisherVictim(PlayerControllerB victim, int bodyIndex, string reason)
    {
        int playerIndex = GetPlayerIndex(victim);
        if (playerIndex < 0)
            return;

        string releaseReason = string.IsNullOrEmpty(reason) ? "Bundy chainsaw finisher release" : reason;
        bool interrupted = IsInterruptedReleaseReason(releaseReason);
        if (IsServer)
        {
            uint generation = _finisherSnapshot.Value.Generation;
            ReleaseChainsawVictimInteractionsClientRpc(generation, releaseReason, interrupted);
            // After the RPC: receivers tear down with its reason; the snapshot backs up a missed one.
            ReleaseFinisherSnapshotServer(releaseReason);
        }
        else
        {
            ReleaseFinisherPresentationLocal(releaseReason, interrupted);
        }

        _activeChainsawFinisherUsesInteractions = false;
        if (inSpecialAnimationWithPlayer == victim)
        {
            inSpecialAnimationWithPlayer = null;
            inSpecialAnimation = false;
        }
    }

    private bool BeginChainsawFinisherVictimInteractions(PlayerControllerB victim, int bodyIndex)
    {
        int playerIndex = GetPlayerIndex(victim);
        if (playerIndex < 0 || victim == null || victim.isPlayerDead)
            return false;

        // #1702 S11 D1: the start BeginTimedAction captured for this finisher. The snapshot, the
        // begin RPC and the local begin all reuse it; nothing re-reads the clock here.
        double startTime = _finisherTimeline.Start;
        Quaternion pairedRotation = GetPairedVictimRotation(victim);
        Vector3 pairedOrigin = GetPairedVictimOrigin(victim, pairedRotation);
        string pairedActionId = ChainsawFinisherActionId(bodyIndex);
        // The Interactions lock positions the real player directly, so ChainsawFinisherVictimYawOffset
        // (180 = face Bundy) is folded into the lock rotation here or the victim faces away.
        float victimYawOffset = BundyPlugin.ModConfig?.ChainsawFinisherVictimYawOffset?.Value ?? 180f;
        Quaternion victimLockRotation = pairedRotation * Quaternion.Euler(0f, victimYawOffset, 0f);

        transform.rotation = pairedRotation;
        inSpecialAnimation = true;
        inSpecialAnimationWithPlayer = victim;
        _activePairedActionId = pairedActionId;
        _activeChainsawFinisherUsesInteractions = true;

        LogInfo(
            $"BundyFinisherFlow BeginChainsawFinisherVictimInteractions: player={PlayerLabel(victim)}, " +
            $"bodyIndex={Mathf.Clamp(bodyIndex, 0, 2)}, action='{pairedActionId}', " +
            $"origin={FormatVector(pairedOrigin)}, yaw={pairedRotation.eulerAngles.y:F1}, networkStart={startTime:F3}.");

        WriteFinisherPlaytestLine(
            $"BundyFinisherPair resolved: player={PlayerLabel(victim)}, bodyIndex={Mathf.Clamp(bodyIndex, 0, 2)}, " +
            $"pairScale={GetChainsawFinisherRigScale():F2}, pairDistance={GetChainsawFinisherVictimLocalOffset().z:F2}m.");

        BundyFinisherSnapshot snapshot = BundyFinisherSnapshot.Active(
            0,
            playerIndex,
            bodyIndex,
            startTime,
            pairedOrigin,
            victimLockRotation,
            transform.position,
            pairedRotation);
        if (IsServer)
        {
            // #1702 S11 D3: Active before the begin RPC, so a client that misses the RPC or joins
            // mid-action reconciles to this same finisher.
            uint generation = WriteFinisherSnapshotActiveServer(snapshot);
            BeginChainsawVictimInteractionsClientRpc(
                playerIndex,
                Mathf.Clamp(bodyIndex, 0, 2),
                startTime,
                pairedOrigin,
                victimLockRotation,
                transform.position,
                pairedRotation,
                generation);
            return true;
        }

        // A non-server owner: local-only (no snapshot, no generation), same timeline and the same
        // begin every receiver runs.
        if (!BeginFinisherPresentationLocal(snapshot, "local owner begin"))
        {
            RunFinisherLocalTeardown("chainsaw finisher local start failed");
            _activeChainsawFinisherUsesInteractions = false;
            return false;
        }

        return true;
    }

    private static string ChainsawFinisherActionId(int bodyIndex)
    {
        return $"chainsaw.finisher.body{Mathf.Clamp(bodyIndex, 0, 2)}";
    }

    private static bool IsChainsawFinisherActionId(string actionId)
    {
        return !string.IsNullOrEmpty(actionId) &&
            actionId.StartsWith("chainsaw.finisher.", StringComparison.Ordinal);
    }

    /// <summary>
    /// The finisher variant as THIS client can know it. <c>_activeFinisherBodyIndex</c> is set by
    /// the server-side action start only; the paired action id is replicated by every begin RPC, so
    /// it is the client-side source of truth. Falls back to the throat band when neither is known.
    /// </summary>
    private int ResolveLocalFinisherBodyIndex()
    {
        if (_activeFinisherBodyIndex >= 0)
            return Mathf.Clamp(_activeFinisherBodyIndex, 0, 2);

        return IsChainsawFinisherActionId(_activePairedActionId)
            ? GetChainsawFinisherBodyIndexFromActionId(_activePairedActionId)
            : 0;
    }

    private static int GetChainsawFinisherBodyIndexFromActionId(string actionId)
    {
        if (string.IsNullOrEmpty(actionId))
            return 0;

        int bodyMarker = actionId.LastIndexOf("body", StringComparison.Ordinal);
        if (bodyMarker < 0 || bodyMarker + 4 >= actionId.Length)
            return 0;

        return int.TryParse(actionId.Substring(bodyMarker + 4), out int bodyIndex)
            ? Mathf.Clamp(bodyIndex, 0, 2)
            : 0;
    }

    private Vector3 GetPairedVictimOrigin(PlayerControllerB victim, Quaternion pairedRotation)
    {
        return GetPairedVictimOrigin(victim, pairedRotation, transform.position);
    }

    private Vector3 GetPairedVictimOrigin(PlayerControllerB victim, Quaternion pairedRotation, Vector3 attackerRoot)
    {
        return ResolveGroundedPairedRoot(attackerRoot + pairedRotation * GetChainsawFinisherVictimLocalOffset(), victim);
    }

    private float GetChainsawFinisherRigScale()
    {
        return BundyFinisherPairFrame.ResolveRigScale(
            creatureAnimator != null ? creatureAnimator.transform.lossyScale.x : 1f);
    }

    private Vector3 GetChainsawFinisherVictimLocalOffset()
    {
        BundyConfig config = BundyPlugin.ModConfig;
        // #1746 SP7, PAIR-FK-FINDINGS.md: Visual's 1.75x scale must also scale the pair,
        // not just Bundy's bones. Height remains a world-space ground adjustment.
        var offset = BundyFinisherPairFrame.ScalePlanar(
            config?.ChainsawFinisherVictimOffsetX.Value ?? 0f,
            config?.ChainsawFinisherVictimOffsetY.Value ?? 0f,
            config?.ChainsawFinisherVictimOffsetZ.Value ?? 1.15f,
            GetChainsawFinisherRigScale());
        return new Vector3(offset.X, offset.Y, offset.Z);
    }

    private Quaternion GetPairedVictimRotation(PlayerControllerB victim)
    {
        return GetPairedVictimRotation(victim, transform.position, transform.forward);
    }

    private Quaternion GetPairedVictimRotation(PlayerControllerB victim, Vector3 attackerRoot, Vector3 attackerForward)
    {
        Vector3 direction;
        if (IsLivingPlayer(victim))
            direction = victim.transform.position - attackerRoot;
        else
            direction = attackerForward;

        direction.y = 0f;
        if (direction.sqrMagnitude < 0.001f)
            direction = attackerForward;

        return Quaternion.LookRotation(direction.normalized, Vector3.up);
    }

    [ClientRpc]
    public void BeginChainsawVictimInteractionsClientRpc(
        int playerIndex,
        int bodyIndex,
        double networkStartTime,
        Vector3 pairedOrigin,
        Quaternion pairedRotation,
        Vector3 attackerRootPosition,
        Quaternion attackerRootRotation,
        uint generation)
    {
        ApplyFinisherSnapshot(
            BundyFinisherSnapshot.Active(
                generation,
                playerIndex,
                bodyIndex,
                networkStartTime,
                pairedOrigin,
                pairedRotation,
                attackerRootPosition,
                attackerRootRotation),
            "begin rpc");
    }

    [ClientRpc]
    public void ReleaseChainsawVictimInteractionsClientRpc(uint generation, string reason, bool interrupted)
    {
        ReceiveFinisherRelease(generation, reason, interrupted);
    }

    // ---- #1702 S11: one local apply per finisher generation ------------------------------------

    /// <summary>Server: issue the next generation and publish it Active. Call BEFORE the begin RPC.</summary>
    private uint WriteFinisherSnapshotActiveServer(BundyFinisherSnapshot snapshot)
    {
        uint generation = Math.Max(_finisherGenerationCounter, _finisherSnapshot.Value.Generation) + 1u;
        _finisherGenerationCounter = generation;
        snapshot.Generation = generation;
        snapshot.Phase = BundyFinisherSnapshot.PhaseActive;
        // The host applies its own presentation from here (OnValueChanged fires on the writer), so
        // the begin RPC it also receives is a no-op there.
        _finisherSnapshot.Value = snapshot;
        LogInfo(
            $"BundyFinisherFlow snapshot active: generation={generation}, victimIndex={snapshot.VictimIndex}, " +
            $"bodyIndex={snapshot.BodyIndex}, start={snapshot.Start:F3}.");
        return generation;
    }

    /// <summary>
    /// Server: the current generation was issued its kill. Returns the generation the kill RPC
    /// carries; 0 (ungated) when no paired chainsaw finisher is live.
    /// </summary>
    private uint MarkFinisherSnapshotKilledServer()
    {
        BundyFinisherSnapshot snapshot = _finisherSnapshot.Value;
        uint generation = LiveFinisherGenerationServer;
        if (generation == 0 || snapshot.Phase != BundyFinisherSnapshot.PhaseActive)
            return generation;

        snapshot.Phase = BundyFinisherSnapshot.PhaseKilled;
        _finisherSnapshot.Value = snapshot;
        LogInfo($"BundyFinisherFlow snapshot killed: generation={generation}.");
        return generation;
    }

    /// <summary>Server: the generation of the live (Active or Killed) finisher, else 0.</summary>
    private uint LiveFinisherGenerationServer
    {
        get
        {
            BundyFinisherSnapshot snapshot = _finisherSnapshot.Value;
            return IsServer &&
                (snapshot.Phase == BundyFinisherSnapshot.PhaseActive || snapshot.Phase == BundyFinisherSnapshot.PhaseKilled)
                ? snapshot.Generation
                : 0u;
        }
    }

    /// <summary>
    /// Server: the current generation is over - completion, interruption, enemy death, despawn
    /// (the round-end reset). Same generation, idempotent. After any release RPC, so receivers
    /// tear down with that RPC's reason and this only backs up a missed one.
    /// </summary>
    private void ReleaseFinisherSnapshotServer(string reason)
    {
        if (!IsServer || !IsSpawned)
            return;

        BundyFinisherSnapshot snapshot = _finisherSnapshot.Value;
        if (snapshot.Generation == 0 || snapshot.Phase == BundyFinisherSnapshot.PhaseReleased)
            return;

        snapshot.Phase = BundyFinisherSnapshot.PhaseReleased;
        try
        {
            _finisherSnapshot.Value = snapshot;
        }
        catch (Exception e)
        {
            // Netcode can already be gone on a shutdown despawn; the local teardown still runs.
            LogWarning($"BundyFinisherFlow snapshot release skipped ({reason}): {e.GetType().Name}: {e.Message}");
            return;
        }

        LogInfo($"BundyFinisherFlow snapshot released: generation={snapshot.Generation}, reason={reason}.");
    }

    private bool IsFinisherGenerationCurrentServer(uint generation) =>
        generation == 0 || _finisherSnapshot.Value.Generation == generation;

    private void OnFinisherSnapshotChanged(BundyFinisherSnapshot previous, BundyFinisherSnapshot current)
    {
        ApplyFinisherSnapshot(current, "snapshot change");
    }

    /// <summary>
    /// The one local apply for a replicated finisher: the begin RPC, a snapshot change and spawn
    /// reconciliation land here, and the generation gate makes every repeat a no-op. A snapshot
    /// whose victim this client cannot resolve yet (late join) stays pending and is retried from
    /// Update until its timeline has nothing left to present.
    /// </summary>
    private void ApplyFinisherSnapshot(BundyFinisherSnapshot snapshot, string source)
    {
        if (snapshot.Generation == 0)
            return;

        if (snapshot.Phase == BundyFinisherSnapshot.PhaseActive || snapshot.Phase == BundyFinisherSnapshot.PhaseKilled)
        {
            if (snapshot.Generation <= _finisherGate.Newest)
            {
                _finisherReconcilePending = false;
                return;
            }

            BundyFinisherTimeline timeline = ResolveFinisherTimeline(snapshot.BodyIndex, snapshot.Start);
            if (timeline.IsPresentationOver(FinisherClockNow()))
            {
                // D3: past recover nothing is left to present - no lock, root lock, sampler or audio.
                // The generation is recorded begun and ended, so its begin RPC or a later snapshot
                // change is a no-op, while a kill for it still lands (an end is not a release).
                _finisherReconcilePending = false;
                if (_finisherGate.TryBegin(snapshot.Generation))
                {
                    _finisherGate.EndPresentation(snapshot.Generation);
                    ReleaseFinisherPresentationLocal("superseded by a newer finisher", interrupted: true);
                    LogInfo(
                        $"BundyFinisherFlow apply past recover: generation={snapshot.Generation}, source={source}, " +
                        $"elapsed={FinisherClockNow() - snapshot.Start:F2}s; nothing left to present.");
                }

                return;
            }

            // A joining client is ready once its own player is bound; until then, and until the
            // victim's slot exists, the apply waits (retried from Update).
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null || StartOfRound.Instance.localPlayerController == null ||
                snapshot.VictimIndex < 0 || snapshot.VictimIndex >= players.Length ||
                players[snapshot.VictimIndex] == null)
            {
                if (!_finisherReconcilePending)
                    LogInfo($"BundyFinisherFlow apply deferred: generation={snapshot.Generation}, source={source}; victim not resolvable yet.");
                _finisherReconcilePending = true;
                return;
            }

            _finisherReconcilePending = false;
            if (_finisherGate.TryBegin(snapshot.Generation))
                BeginFinisherPresentationLocal(snapshot, source);
            return;
        }

        _finisherReconcilePending = false;
        if (_finisherGate.TryRelease(snapshot.Generation))
        {
            // A snapshot release backs up a missed release RPC. Before the kill time it was an
            // interruption; after it, the normal end.
            bool interrupted = !_finisherLocalTimeline.IsDue(FinisherClockNow(), BundyFinisherMilestone.Kill);
            ReleaseFinisherPresentationLocal($"finisher snapshot released ({source})", interrupted);
        }
    }

    private void ReceiveFinisherRelease(uint generation, string reason, bool interrupted)
    {
        if (!_finisherGate.TryRelease(generation))
        {
            LogDiagnostic($"BundyFinisherFlow release ignored: generation={generation}, newest={_finisherGate.Newest}, reason={reason}.");
            return;
        }

        _finisherReconcilePending = false;
        ReleaseFinisherPresentationLocal(reason, interrupted);
    }

    /// <summary>
    /// #1702 S11 D2/D3: THE local begin of a paired chainsaw finisher on this client, for every
    /// source (the begin RPC, a snapshot change, spawn reconciliation, the non-server owner's
    /// local begin). Everything runs off <see cref="BundyFinisherSnapshot.Start"/>; a client that
    /// arrives late starts only what remains. Returns whether a victim presentation started.
    /// </summary>
    private bool BeginFinisherPresentationLocal(BundyFinisherSnapshot snapshot, string source)
    {
        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        PlayerControllerB victim = players != null && snapshot.VictimIndex >= 0 && snapshot.VictimIndex < players.Length
            ? players[snapshot.VictimIndex]
            : null;
        int bodyIndex = Mathf.Clamp(snapshot.BodyIndex, 0, 2);
        string pairedActionId = ChainsawFinisherActionId(bodyIndex);
        BundyFinisherTimeline timeline = ResolveFinisherTimeline(bodyIndex, snapshot.Start);
        double now = FinisherClockNow();

        // A presentation whose release never reached this client ends before the next one starts.
        ReleaseFinisherPresentationLocal("superseded by a newer finisher", interrupted: true);

        _finisherLocalPresentationActive = true;
        _finisherLocalSnapshot = snapshot;
        _finisherLocalTimeline = timeline;
        _finisherBloodVisualPlayedLocal = false;
        _activePairedActionId = pairedActionId;
        _activeChainsawFinisherUsesInteractions = true;
        BeginPairedActionRootLock(snapshot.AttackerRootPosition, snapshot.PairedRotation);
        StartFinisherAttackerPlayback(bodyIndex, timeline, now);

        // Never lock, camera or cut a dead victim, or one past the kill: a late joiner gets only the
        // attacker's remaining choreography.
        bool victimPresentable = victim != null && !victim.isPlayerDead &&
            snapshot.Phase == BundyFinisherSnapshot.PhaseActive &&
            !timeline.IsDue(now, BundyFinisherMilestone.Kill);
        if (!victimPresentable)
        {
            LogInfo(
                $"BundyFinisherFlow attacker-only presentation: generation={snapshot.Generation}, source={source}, " +
                $"victim={PlayerLabel(victim)}, phase={timeline.PhaseAt(now)}, elapsed={now - snapshot.Start:F2}s.");
            return false;
        }

        // #321 (A1): every client owns its own physics, so the ignore-pairs must be established on
        // every client, not just the server. ReleaseFinisherPresentationLocal / KillLocalVictim /
        // action cleanup are the restore halves.
        BundyFinisherCollisionSuppressor.Suppress(this, victim, $"chainsaw finisher begin ({pairedActionId})");

        // #297: the blade is about to be in a body — every client arms the saw's cutting state
        // (engine bog + resistance texture) off the same begin that starts the choreography.
        // #323 rides the same call: every client has the paired-action catalog, so each one
        // schedules the gore phases itself — #1702 S11 on this finisher's server-clock timeline.
        BeginSawCuttingLocal(timeline, bodyIndex, pairedActionId, victim);
        bool started = TryStartChainsawVictimInteractionsLocal(
            victim,
            bodyIndex,
            snapshot.Start,
            snapshot.PairedOrigin,
            snapshot.VictimLockRotation,
            pairedActionId);
        if (!started)
        {
            EndPairedFinisherAlignment("victim start failed");
            LogWarning(
                $"Chainsaw victim Interactions client start failed for {PlayerLabel(victim)}; " +
                $"bodyIndex={bodyIndex}, action='{pairedActionId}', " +
                $"interaction='{BundyVictimInteractionsBridge.DescribeInteractionId(bodyIndex)}'. " +
                "No victim animation on this client; the victim is released at the finisher's end " +
                "and dies from the server's kill.");
            // A lock left over from an earlier finisher would freeze the body for this one and keep
            // inSpecialInteractAnimation asserted, so drop it.
            BundyVictimInteractionsBridge.ReleaseStaleVictimLock(victim, "victim start failed");
        }

        // #321: arm the per-frame separation hold once the lock this client will retarget exists.
        if (started)
            BeginPairedFinisherAlignment(victim, snapshot.PairedOrigin, pairedActionId, bodyIndex);

        // #321 (C7): one line per finisher per client. Together with the bridge's start-rejection
        // warning this is the acceptance evidence that all three variants play.
        LogInfo(
            $"BundyFinisherVariant: bodyIndex={bodyIndex}, " +
            $"interaction='{BundyVictimInteractionsBridge.DescribeInteractionId(bodyIndex)}', " +
            $"action='{pairedActionId}', apiStarted={started}, " +
            $"victim={PlayerLabel(victim)}, isServer={IsServer}, generation={snapshot.Generation}, source={source}.");
        return started;
    }

    /// <summary>
    /// #1702 S11: THE local end of this client's finisher presentation. The release RPC, a
    /// Released snapshot, the timeline end at recover and every teardown path run this body. A
    /// no-op when nothing is presented.
    /// </summary>
    private void ReleaseFinisherPresentationLocal(string reason, bool interrupted)
    {
        if (!_finisherLocalPresentationActive)
            return;

        _finisherLocalPresentationActive = false;
        int bodyIndex = Mathf.Clamp(_finisherLocalSnapshot.BodyIndex, 0, 2);
        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        int playerIndex = _finisherLocalSnapshot.VictimIndex;
        PlayerControllerB victim = players != null && playerIndex >= 0 && playerIndex < players.Length
            ? players[playerIndex]
            : null;
        if (victim != null)
            StopChainsawVictimInteractionsLocal(victim, bodyIndex, reason, interrupted);

        // #321 (A1): RestoreAllForBundy rather than the single pair, so a victim who died and
        // respawned (or whose index moved) cannot strand an entry.
        BundyFinisherCollisionSuppressor.RestoreAllForBundy(this, $"chainsaw finisher release: {reason}");
        EndFinisherGoreBloodFX($"chainsaw finisher release: {reason}"); // #322
        StopFinisherAttackerPlayback(reason);
        ClearPairedActionRootLock();
        _activeChainsawFinisherUsesInteractions = false;
        EndSawCuttingLocal($"chainsaw finisher release: {reason}", interrupted); // #297/#323
        LogInfo(
            $"BundyFinisherFlow presentation released: generation={_finisherLocalSnapshot.Generation}, " +
            $"reason={reason}, interrupted={interrupted}.");
    }

    /// <summary>
    /// D2: the attacker's one writer on this client. The ServerTime sampler when it binds; only
    /// when it cannot, one explicit trigger - and never once the kill has passed, where a trigger
    /// would restart the whole clip.
    /// </summary>
    private void StartFinisherAttackerPlayback(int bodyIndex, BundyFinisherTimeline timeline, double now)
    {
        StopFinisherAttackerPlayback("re-entry");
        if (BundyFinisherPlaybackSync.TryCreateAttacker(creatureAnimator, bodyIndex, timeline.Start,
                out _finisherAttackerSampler, out string reason))
        {
            // The one writer for the whole clip, kill included; at its end the controller's own
            // 0.98 exit takes the attacker out, as for an untouched clip.
            _finisherAttackerSampleUntil = timeline.Start + timeline.Duration;
            LogInfo($"BundyFinisherClock attacker bound: {reason}, start={timeline.Start:F3}, elapsed={now - timeline.Start:F2}s.");
            TickFinisherAttackerPlayback(now);
            return;
        }

        if (timeline.IsDue(now, BundyFinisherMilestone.Kill))
        {
            LogWarning($"BundyFinisherClock attacker unavailable past the kill; no trigger replay: {reason}");
            return;
        }

        LogWarning($"BundyFinisherClock attacker unavailable; one trigger fallback: {reason}");
        PlayFinisherAnimation(Mathf.Max(0, _activeFinisherEntryIndex), bodyIndex);
    }

    private void TickFinisherAttackerPlayback(double now)
    {
        if (_finisherAttackerSampler == null)
            return;

        if (!_finisherAttackerSampler.Tick(now))
        {
            StopFinisherAttackerPlayback("attacker animator no longer ours");
            return;
        }

        if (now >= _finisherAttackerSampleUntil)
            StopFinisherAttackerPlayback("clip end");
    }

    private void StopFinisherAttackerPlayback(string reason)
    {
        if (_finisherAttackerSampler == null)
            return;

        _finisherAttackerSampler = null;
        LogDiagnostic($"BundyFinisherClock attacker released: {reason}.");
    }

    /// <summary>Per frame, every client (Core Update, before the owner gate).</summary>
    private void UpdateFinisherLocalTimeline()
    {
        if (_finisherReconcilePending)
            ApplyFinisherSnapshot(_finisherSnapshot.Value, "late-join reconcile");

        double now = FinisherClockNow();
        TickFinisherAttackerPlayback(now);
        if (!_finisherLocalPresentationActive)
            return;

        // #1702 S11 D1: the presented finisher's timed cues, on every client off the same clock.
        TryPresentFinisherBloodOnsetLocal(now, "timeline", hint: false);
        UpdateFinisherKillCueLocal(now);
        // D3: the presentation ends on recover's own frame - its normal end, never an interruption,
        // and not a release: the gate keeps accepting this generation's kill, so a kill RPC that
        // reaches a high-latency client after its own recover still kills a living victim once. The
        // peer running the finisher's action leaves the end to that action's completion (this same
        // frame, later in Update), which sends the release RPC and the Released snapshot; on every
        // other client those arrive after this end and change nothing.
        if (!_finisherLocalTimeline.EndsPresentationLocally(now, runsAction: IsOwner && _actionKind == ActionKind.Finisher))
            return;

        _finisherGate.EndPresentation(_finisherLocalSnapshot.Generation);
        ReleaseFinisherPresentationLocal("finisher timeline end", interrupted: false);
    }

    /// <summary>The finisher clock: the server's, on every peer.</summary>
    private static double FinisherClockNow()
    {
        return NetworkManager.Singleton != null
            ? NetworkManager.Singleton.ServerTime.Time
            : Time.timeAsDouble;
    }

    /// <summary>
    /// The same timeline the server's action runs, from this client's catalog copy and the
    /// replicated snapshot's body index.
    /// </summary>
    private static BundyFinisherTimeline ResolveFinisherTimeline(int bodyIndex, double start)
    {
        return BundyPairedActionCatalog.TryGet(ChainsawFinisherActionId(bodyIndex), out BundyPairedActionDefinition action) &&
            action != null
            ? BundyFinisherTimeline.FromCatalog(start, action.duration, bodyIndex)
            : BundyFinisherTimeline.Unpaired(
                start,
                BundyFinisherTimeline.FallbackDurationSeconds,
                BundyFinisherTimeline.FallbackRecoverSeconds,
                BundyFinisherTimeline.GrabFallbackSeconds);
    }

    private bool TryStartChainsawVictimInteractionsLocal(
        PlayerControllerB victim,
        int bodyIndex,
        double networkStartTime,
        Vector3 pairedOrigin,
        Quaternion pairedRotation,
        string pairedActionId)
    {
        if (victim == null)
            return false;

        bool started = BundyVictimInteractionsBridge.TryStartVictimFinisher(
            victim,
            this,
            bodyIndex,
            pairedOrigin,
            pairedRotation,
            networkStartTime,
            out object handle);
        LogInfo(
            $"Chainsaw victim Interactions local start: player={PlayerLabel(victim)}, " +
            $"bodyIndex={Mathf.Clamp(bodyIndex, 0, 2)}, action='{pairedActionId}', started={started}, " +
            $"networkStart={networkStartTime:F3}, origin={FormatVector(pairedOrigin)}, " +
            $"yaw={pairedRotation.eulerAngles.y:F1}, handle={(handle != null ? handle.ToString() : "<null>")}.");
        return started;
    }

    private void StopChainsawVictimInteractionsLocal(
        PlayerControllerB victim,
        int bodyIndex,
        string reason,
        bool interrupted)
    {
        bool stopped = BundyVictimInteractionsBridge.TryStopVictimFinisher(victim, bodyIndex, interrupted);
        LogInfo(
            $"Chainsaw victim Interactions local stop: player={PlayerLabel(victim)}, " +
            $"bodyIndex={Mathf.Clamp(bodyIndex, 0, 2)}, stopped={stopped}, interrupted={interrupted}, reason={reason}.");
    }

    private static bool IsInterruptedReleaseReason(string reason)
    {
        if (string.IsNullOrEmpty(reason))
            return false;

        return reason.IndexOf("interrupt", StringComparison.OrdinalIgnoreCase) >= 0 ||
            reason.IndexOf("cancel", StringComparison.OrdinalIgnoreCase) >= 0 ||
            reason.IndexOf("invalid", StringComparison.OrdinalIgnoreCase) >= 0 ||
            reason.IndexOf("destroy", StringComparison.OrdinalIgnoreCase) >= 0 ||
            reason.IndexOf("death", StringComparison.OrdinalIgnoreCase) >= 0 ||
            reason.IndexOf("cleanup", StringComparison.OrdinalIgnoreCase) >= 0 ||
            reason.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    [ClientRpc]
    public void KillFinisherVictimClientRpc(int playerIndex, Vector3 force, uint generation, byte bodyIndex)
    {
        // #1702 S11 D3: one kill per generation. The server's retry of an applied kill (Repeat) only
        // re-kills a still-living victim on its owner, without a second round of visuals; a kill
        // older than the newest generation, or for one released first (interrupted), is dropped.
        // D4: bodyIndex is the kill's generation's variant, captured with the kill on the server.
        BundyFinisherKillVerdict verdict = generation == 0
            ? BundyFinisherKillVerdict.First
            : _finisherGate.TryKill(generation);
        if (verdict == BundyFinisherKillVerdict.Reject)
        {
            LogInfo($"BundyFinisherFlow kill rejected: generation={generation}, newest={_finisherGate.Newest}, playerIndex={playerIndex}.");
            return;
        }

        KillLocalVictim(playerIndex, force, repeat: verdict == BundyFinisherKillVerdict.Repeat, generation, bodyIndex);
    }

    /// <summary>
    /// #322: <paramref name="bodyIndex"/> rides along so every client picks the same wound band and
    /// chute weight as the server did. It is not read from <c>_activeFinisherBodyIndex</c> on the
    /// receiving end because a remote client can see the blood RPC before (or after) its own paired
    /// action state has settled. #1702 S11 D1/D3: for the generation this client presents it is only
    /// a hint; the onset is that presentation's timeline's (<see cref="ReceiveFinisherBloodHint"/>).
    /// </summary>
    [ClientRpc]
    public void PlayFinisherBloodClientRpc(int playerIndex, int bodyIndex, uint generation)
    {
        ReceiveFinisherBloodHint(playerIndex, bodyIndex, generation, "blood RPC");
    }

    private bool TryStartFinisherBlood(PlayerControllerB victim)
    {
        if (_finisherBloodVisualStarted || victim == null)
            return false;

        int playerIndex = GetPlayerIndex(victim);
        int bodyIndex = Mathf.Clamp(_activeFinisherBodyIndex, 0, 2);
        _finisherBloodVisualStarted = true;

        if (IsServer && playerIndex >= 0)
        {
            uint generation = LiveFinisherGenerationServer;
            PlayFinisherBloodClientRpc(playerIndex, bodyIndex, generation);
            if (IsHost)
                ReceiveFinisherBloodHint(playerIndex, bodyIndex, generation, "host");
        }
        else if (playerIndex >= 0)
        {
            ReceiveFinisherBloodHint(playerIndex, bodyIndex, 0u, "local owner");
        }
        else
        {
            _finisherBloodVisualPlayedLocal = true;
            ApplyFinisherBloodVisuals(victim, this, bodyIndex, bursts: true);
        }

        return true;
    }

    /// <summary>
    /// #1702 S11 D1: the server's blood RPC, and the host's or a non-server owner's own call, as a
    /// hint. For the finisher this client presents, the onset belongs to that presentation's
    /// timeline and the hint only stands in where the timeline has no blood milestone. Generation 0
    /// with nothing presented (an unpaired finisher) plays at once; any other
    /// generation is stale or was never begun here.
    /// </summary>
    private void ReceiveFinisherBloodHint(int playerIndex, int bodyIndex, uint generation, string source)
    {
        if (_finisherLocalPresentationActive && _finisherLocalSnapshot.Generation == generation)
        {
            TryPresentFinisherBloodOnsetLocal(FinisherClockNow(), source, hint: true);
            return;
        }

        if (generation != 0)
        {
            LogDiagnostic(
                $"BundyFinisherFlow blood hint ignored: generation={generation}, newest={_finisherGate.Newest}, " +
                $"presenting={_finisherLocalPresentationActive}, source={source}.");
            return;
        }

        PlayFinisherBloodLocal(playerIndex, bodyIndex);
    }

    /// <summary>
    /// #1702 S11 D1: this client's blood onset for the finisher it presents, at its timeline's Blood
    /// time: per frame from the local timeline, or from a hint. One onset per generation per client:
    /// the timeline, the hint and the kill's 'no blood yet' fallback share one claim — the generation
    /// gate's for a gated generation, the presentation's own flag for generation 0 (a non-server
    /// owner's local finisher). Within the one-shot grace it plays in full; later but before the kill
    /// only the sustained wound opens; from the kill on, or for a presentation begun after the kill
    /// was issued, the onset is spent without playing.
    /// </summary>
    private void TryPresentFinisherBloodOnsetLocal(double now, string source, bool hint)
    {
        if (!_finisherLocalPresentationActive || _finisherBloodVisualPlayedLocal)
            return;

        double bloodAt = _finisherLocalTimeline.At(BundyFinisherMilestone.Blood);
        // A timeline with no blood milestone (a catalog this client could not resolve) takes the
        // server's hint as its onset.
        if (hint && double.IsPositiveInfinity(bloodAt))
            bloodAt = now;

        BundyFinisherBloodOnset onset = _finisherLocalSnapshot.Phase == BundyFinisherSnapshot.PhaseKilled
            ? BundyFinisherBloodOnset.Skip
            : BundyFinisherClock.BloodOnset(
                now,
                bloodAt,
                _finisherLocalTimeline.At(BundyFinisherMilestone.Kill),
                BundyFinisherClock.OneShotGraceSeconds);
        if (onset == BundyFinisherBloodOnset.NotYet)
            return;

        uint generation = _finisherLocalSnapshot.Generation;
        _finisherBloodVisualPlayedLocal = true;
        bool claimed = generation == 0 || _finisherGate.TryBlood(generation);
        bool presented = claimed &&
            onset != BundyFinisherBloodOnset.Skip &&
            PresentFinisherBloodLocal(
                _finisherLocalSnapshot.VictimIndex,
                _finisherLocalSnapshot.BodyIndex,
                bursts: onset == BundyFinisherBloodOnset.Full);
        LogInfo(
            $"BundyFinisherFlow blood onset: generation={generation}, source={source}, onset={onset}, " +
            $"claimed={claimed}, presented={presented}, late={now - bloodAt:F2}s.");
    }

    /// <summary>The blood onset's visuals on this client; false when the victim is gone or dead.</summary>
    private bool PresentFinisherBloodLocal(int playerIndex, int bodyIndex, bool bursts)
    {
        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null || playerIndex < 0 || playerIndex >= players.Length)
            return false;

        PlayerControllerB victim = players[playerIndex];
        if (victim == null || victim.isPlayerDead)
            return false;

        _finisherBloodVisualPlayedLocal = true;
        ApplyFinisherBloodVisuals(victim, this, bodyIndex, bursts);
        return true;
    }

    /// <summary>Generation 0 (ungated): the full onset, unless this client already played one.</summary>
    private void PlayFinisherBloodLocal(int playerIndex, int bodyIndex)
    {
        if (_finisherBloodVisualPlayedLocal)
            return;

        if (PresentFinisherBloodLocal(playerIndex, bodyIndex, bursts: true))
            _finisherBloodVisualStarted = true;
    }

    // ----------------------------------------------------------------- #322 gore chute

    /// <summary>
    /// Default-on switch for the BloodFX wound chute. Off falls back to the legacy runtime particle
    /// rig (<see cref="BundyFinisherBloodVfx"/>) rather than to no gore.
    /// </summary>
    private static bool ChainsawFinisherUsesBloodFX =>
        BundyPlugin.ModConfig?.ChainsawFinisherUsesBloodFX?.Value ?? true;

    /// <summary>
    /// Open the sustained BloodFX chute at the blade contact point (#322). Returns false when
    /// BloodFX is disabled or its bundle is missing, which is the caller's cue to run the legacy
    /// particle rig instead.
    /// </summary>
    internal bool TryStartFinisherGoreBloodFX(PlayerControllerB victim, int bodyIndex)
    {
        if (victim == null || !ChainsawFinisherUsesBloodFX || !BundyBloodFXBridge.FinisherGoreReady)
            return false;

        // #276: start each finisher with a fresh victim renderer scan; the pose provider below
        // re-reads the cached set every pulse (see BundyAIBase.GetPlayerBloodRenderers).
        InvalidatePlayerBloodRendererCache();

        int clampedBodyIndex = Mathf.Clamp(bodyIndex, 0, 2);
        PlayerControllerB pinned = victim;
        bool started = BundyBloodFXBridge.BeginFinisherGore(
            GetInstanceID(),
            victim.transform,
            delegate (out Vector3 origin, out Vector3 direction)
            {
                return ResolveFinisherWoundPose(pinned, clampedBodyIndex, out origin, out direction);
            },
            victim,
            ResolveFinisherBodyAnchor(victim, clampedBodyIndex),
            clampedBodyIndex,
            GetFinisherGoreScale(clampedBodyIndex),
            $"bundy finisher body{clampedBodyIndex} on {PlayerLabel(victim)}");

        if (started)
            ApplyFinisherBloodConsequencesLocal(victim, clampedBodyIndex);

        LogInfo(
            $"Finisher gore chute start: player={PlayerLabel(victim)}, bodyIndex={clampedBodyIndex}, " +
            $"started={started}, source=BloodFX.");
        return started;
    }

    private static Transform ResolveFinisherBodyAnchor(PlayerControllerB victim, int bodyIndex)
    {
        if (victim == null)
            return null;

        if (Mathf.Clamp(bodyIndex, 0, 2) == 2)
        {
            if (victim.lowerSpine != null)
                return victim.lowerSpine;
            if (victim.upperSpine != null)
                return victim.upperSpine;
        }
        else
        {
            if (victim.upperSpine != null)
                return victim.upperSpine;
            if (victim.lowerSpine != null)
                return victim.lowerSpine;
        }

        return victim.playerBodyAnimator != null
            ? victim.playerBodyAnimator.transform
            : victim.transform;
    }

    /// <summary>Close this Bundy's chute. Safe to call when none is open, and called from every
    /// finisher exit path for the same reason #321's collision suppressor is.</summary>
    private void EndFinisherGoreBloodFX(string reason)
    {
        BundyBloodFXBridge.EndFinisherGore(GetInstanceID(), reason);
    }

    // ---- client-local finisher teardown ---------------------------------------------------------
    //
    // #321/#322/#323 all establish per-client state from the begin (ignored collider pairs, the
    // gore chute, the cut's audio phases + engine muffle). ANY client when Bundy dies mid-finisher
    // (Update early-returns on isEnemyDead and CompleteAction never runs) still has to undo them;
    // a dropped release is covered by the presentation's own end at recover (#1702 S11 D3). This is
    // the one teardown every interruption path calls.

    /// <summary>
    /// Undo everything the finisher established on THIS client: #1702 S11 the same full teardown a
    /// release RPC runs, then the trio for anything armed outside a presentation. A no-op when
    /// nothing is in flight, so every teardown site can call it unconditionally.
    /// </summary>
    /// <param name="stopAudioImmediately">Destruction paths get no further Update, so the bed cannot
    /// be left to fade out under the per-frame driver.</param>
    private void RunFinisherLocalTeardown(string reason, bool stopAudioImmediately = false)
    {
        ReleaseFinisherPresentationLocal(reason, interrupted: true);
        _finisherReconcilePending = false;
        BundyFinisherCollisionSuppressor.RestoreAllForBundy(this, reason); // #321
        EndFinisherGoreBloodFX(reason);                                    // #322
        EndSawCuttingLocal(reason, interrupted: true);                     // #297/#323
        if (stopAudioImmediately)
            StopFinisherGoreAudioNow(reason);
    }

    /// <summary>Live wound pose for the chute. False ends it.</summary>
    private bool ResolveFinisherWoundPose(
        PlayerControllerB victim, int bodyIndex, out Vector3 origin, out Vector3 direction)
    {
        origin = Vector3.zero;
        direction = Vector3.forward;

        if (victim == null || this == null)
            return false;

        origin = ResolveFinisherBloodContactPoint(victim, bodyIndex);
        if (!IsFinite(origin))
            return false;

        direction = ResolveFinisherBloodDirection(origin, victim);
        return true;
    }

    /// <summary>Chute size per variant. A throat opens wider than a belly.</summary>
    private static float GetFinisherGoreScale(int bodyIndex)
    {
        switch (Mathf.Clamp(bodyIndex, 0, 2))
        {
            case 0: return 1.2f;
            case 2: return 0.95f;
            default: return 1.05f;
        }
    }

    private void KillLocalVictim(int playerIndex, Vector3 force, bool repeat, uint generation, int bodyIndex)
    {
        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null || playerIndex < 0 || playerIndex >= players.Length)
            return;

        PlayerControllerB victim = players[playerIndex];
        if (victim == null || victim.isPlayerDead)
            return;

        // #1863 D5: what each step of the kill frame costs on this client, logged once per kill
        // below. A step this client does not run (a repeat, a non-owner's gib and kill) reads 0.
        long costStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        long bloodTicks = 0, poseTicks = 0, stopTicks = 0, restoreTicks = 0, goreTicks = 0, clearTicks = 0, gibTicks = 0, killTicks = 0;

        // #1702 S11: a Repeat kill re-kills on the owner only; the visuals and teardown below
        // already ran on this client for this generation.
        if (!repeat)
        {
            long costStep = costStarted;
            // Blood visuals: the 'no blood yet' fallback, on ALL clients so every player sees it.
            // #322 / #1702 S11 D4: the band, like the gib below, is the kill's own variant (bodyIndex
            // travels with the kill), never the action's fields: _activeFinisherBodyIndex is server-only
            // and CompleteAction clears it before the server's retry.
            // #1702 S11: the fallback takes the same per-generation claim as the timeline onset and the
            // blood hint, so an onset this client already played - or spent as past its time - is
            // never doubled here, and a presentation that ended at recover (or a snapshot first
            // applied past it) never reopens the wound: the kill still lands below, the blood does not.
            // A gated generation's claim is the gate's (this kill was just accepted for it);
            // generation 0 keeps the presentation flag.
            if (generation == 0)
                PlayFinisherBloodLocal(playerIndex, bodyIndex);
            else if (_finisherGate.TryKillBlood(generation))
                PresentFinisherBloodLocal(playerIndex, bodyIndex, bursts: true);
            costStep = LapFinisherKillCost(costStep, out bloodTicks);

            // #1746 SP7 (Q1a): the stop below restores the session-entry standing pose, which the
            // corpse would copy on its first Start; keep the clip pose the body holds now for the
            // corpse instead. A victim whose animation never started on this client holds no clip
            // pose, so it keeps nothing.
            if (BundyVictimInteractionsBridge.IsVictimPresentationLive(victim))
                BundyFinisherDeathPose.Capture(victim, playerIndex);
            costStep = LapFinisherKillCost(costStep, out poseTicks);
            // A11-F8: on 3rd-party observers (!victim.IsOwner), defer stopping the victim finisher
            // animation until SpawnDeadBody (or 2s fallback) so the remote player does not snap back
            // to an upright standing pose during the RTT before KillPlayerClientRpc arrives.
            bool deferRemoteStop = !victim.IsOwner && !victim.isPlayerDead;
            if (deferRemoteStop)
                BundyVictimInteractionsBridge.DeferStopUntilDeathOrTimeout(victim, bodyIndex, 2.0f);
            else
                BundyVictimInteractionsBridge.TryStopVictimFinisher(victim, bodyIndex, interrupted: false);
            costStep = LapFinisherKillCost(costStep, out stopTicks);
            // #321 (A1): the ragdoll swap destroys the player's colliders, so the ignore-pairs must be
            // dropped here as well as on release — otherwise a finisher that ends in death (the normal
            // case) leaves Bundy's registry holding a dead pair until the next action cleanup.
            BundyFinisherCollisionSuppressor.RestoreAllForBundy(this, "finisher victim death");
            costStep = LapFinisherKillCost(costStep, out restoreTicks);
            // #322: the chute ends here and BloodFX's own KillPlayerClientRpc patch takes over with the
            // death burst and floor puddle.
            EndFinisherGoreBloodFX("finisher victim death");
            costStep = LapFinisherKillCost(costStep, out goreTicks);
            // #321 (A2): the lock asserts inSpecialInteractAnimation every LateUpdate; dying with it
            // set survives the ragdoll swap and leaves the respawn unable to interact. Clear it (and
            // any lock still re-asserting it) before KillPlayer rather than after.
            if (!deferRemoteStop)
                BundyVictimInteractionsBridge.ClearVictimSpecialAnimationForDeath(victim, "finisher victim death");
            LapFinisherKillCost(costStep, out clearTicks);
        }

        // The cost line reports the frame and ownership the kill ran under, read before KillPlayer.
        int costFrame = Time.frameCount;
        bool owner = victim.IsOwner;
        if (!owner)
        {
            LogFinisherKillCost(costFrame, victim, bodyIndex, owner, repeat, costStarted,
                bloodTicks, poseTicks, stopTicks, restoreTicks, goreTicks, clearTicks, gibTicks, killTicks);
            return;
        }

        long costGibStarted = System.Diagnostics.Stopwatch.GetTimestamp();

        // #1702 S11 D4: the victim's owner (the host for a controlled dummy) tags this death as a
        // BloodFX gib right before KillPlayer resolves it. A failing BloodFX never blocks the death.
        // The variant is the kill's generation's, the same on the first kill and the server's retry.
        if (ChainsawFinisherUsesBloodFX)
        {
            int gibBodyIndex = Mathf.Clamp(bodyIndex, 0, 2);
            bool gibAccepted = BundyBloodFXBridge.RequestFinisherGib(victim, gibBodyIndex, out int gibKind, out string gibFailure);
            LogInfo(
                $"BundyFinisherFlow gib request: victim={PlayerLabel(victim)}, bodyIndex={gibBodyIndex}, " +
                $"kind={gibKind}, accepted={gibAccepted}, repeat={repeat}" +
                (gibFailure != null ? $", failure={gibFailure}." : "."));
        }

        long costKillStarted = LapFinisherKillCost(costGibStarted, out gibTicks);
        victim.KillPlayer(force, true, CauseOfDeath.Mauling, 0, Vector3.zero);
        LapFinisherKillCost(costKillStarted, out killTicks);
        LogFinisherKillCost(costFrame, victim, bodyIndex, owner, repeat, costStarted,
            bloodTicks, poseTicks, stopTicks, restoreTicks, goreTicks, clearTicks, gibTicks, killTicks);
    }

    private static long LapFinisherKillCost(long since, out long ticks)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        ticks = now - since;
        return now;
    }

    /// <summary>
    /// #1863 D5: one line per kill per client with the kill frame's cost by step, so a gib-frame
    /// spike can be attributed in a Pilot run. Frame and ownership are the values read before
    /// KillPlayer; total runs from the first step to this line.
    /// Ungated like the other [BundyFinisherPlaytest] lines, so Lawson's logs carry it with debug logs off.
    /// </summary>
    private void LogFinisherKillCost(
        int frame,
        PlayerControllerB victim,
        int bodyIndex,
        bool owner,
        bool repeat,
        long started,
        long bloodTicks,
        long poseTicks,
        long stopTicks,
        long restoreTicks,
        long goreTicks,
        long clearTicks,
        long gibTicks,
        long killTicks)
    {
        long totalTicks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
        WriteFinisherPlaytestLine(
            $"BundyFinisherFlow kill cost: frame={frame} victim={PlayerLabel(victim)} bodyIndex={bodyIndex} " +
            $"owner={owner} repeat={repeat} blood={FinisherCostMilliseconds(bloodTicks)}ms " +
            $"pose={FinisherCostMilliseconds(poseTicks)}ms stop={FinisherCostMilliseconds(stopTicks)}ms " +
            $"restore={FinisherCostMilliseconds(restoreTicks)}ms gore={FinisherCostMilliseconds(goreTicks)}ms " +
            $"clear={FinisherCostMilliseconds(clearTicks)}ms gib={FinisherCostMilliseconds(gibTicks)}ms " +
            $"killPlayer={FinisherCostMilliseconds(killTicks)}ms total={FinisherCostMilliseconds(totalTicks)}ms");
    }

    private static string FinisherCostMilliseconds(long ticks) =>
        (ticks * 1000d / System.Diagnostics.Stopwatch.Frequency).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    private IEnumerator GuardPlayerKnockback(
        PlayerControllerB victim,
        Vector3 startRootPosition,
        Vector3 knockbackDirection,
        float duration,
        int wallImpactDamage)
    {
        if (!IsLivingPlayer(victim) || !victim.IsOwner)
            yield break;

        knockbackDirection.y = 0f;
        if (knockbackDirection.sqrMagnitude < 0.001f)
            knockbackDirection = victim.transform.position - startRootPosition;
        knockbackDirection.y = 0f;
        if (knockbackDirection.sqrMagnitude < 0.001f)
            knockbackDirection = Vector3.forward;
        knockbackDirection.Normalize();

        Vector3 previousProbe = ThrowImpactProbePosition(victim);
        float startedAt = Time.time;
        bool wallDamageApplied = false;

        while (Time.time - startedAt <= Mathf.Max(0.05f, duration))
        {
            yield return null;

            if (!IsLivingPlayer(victim) || !victim.IsOwner)
                yield break;

            Vector3 currentProbe = ThrowImpactProbePosition(victim);
            if (TryClampPlayerKnockbackSegment(victim, previousProbe, currentProbe, knockbackDirection, out RaycastHit hit, out Vector3 safeRoot))
            {
                PlacePlayerRoot(victim, safeRoot);
                victim.externalForceAutoFade = Vector3.zero;
                if (!wallDamageApplied && wallImpactDamage > 0)
                {
                    victim.DamagePlayer(wallImpactDamage, true, true, CauseOfDeath.Bludgeoning);
                    wallDamageApplied = true;
                }

                LogInfo(
                    $"Knockback guard clamped {PlayerLabel(victim)} before wall; " +
                    $"collider={ColliderLabel(hit.collider)}.");
                yield break;
            }

            previousProbe = currentProbe;
        }
    }

    private bool TryClampPlayerKnockbackSegment(
        PlayerControllerB victim,
        Vector3 previousProbe,
        Vector3 currentProbe,
        Vector3 knockbackDirection,
        out RaycastHit hit,
        out Vector3 safeRoot)
    {
        hit = default;
        safeRoot = victim != null ? victim.transform.position : Vector3.zero;

        Vector3 sweep = currentProbe - previousProbe;
        float sweepDistance = sweep.magnitude;
        if (sweepDistance <= 0.025f)
            return false;

        if (!Physics.SphereCast(
                previousProbe,
                KnockbackGuardSphereRadius,
                sweep / sweepDistance,
                out hit,
                sweepDistance + KnockbackGuardWallPadding,
                GetWorldCollisionMask(),
                QueryTriggerInteraction.Ignore) ||
            !IsThrowImpactDamageSurface(victim, hit.collider))
        {
            return false;
        }

        Vector3 safeProbe = previousProbe + (sweep / sweepDistance) * Mathf.Max(0f, hit.distance - KnockbackGuardWallPadding);
        safeRoot = safeProbe - Vector3.up * 0.8f;
        safeRoot -= knockbackDirection.normalized * 0.03f;
        return true;
    }

    private static void PlacePlayerRoot(PlayerControllerB victim, Vector3 rootPosition)
    {
        if (victim == null)
            return;

        victim.transform.position = rootPosition;
        victim.serverPlayerPosition = victim.transform.localPosition;
        victim.ResetFallGravity();
    }

    private static Vector3 ThrowImpactProbePosition(PlayerControllerB victim)
    {
        return victim != null ? victim.transform.position + Vector3.up * 0.8f : Vector3.zero;
    }

    private bool IsThrowImpactDamageSurface(PlayerControllerB victim, Collider collider)
    {
        if (collider == null)
            return false;

        Transform hitTransform = collider.transform;
        if (hitTransform == null)
            return false;

        if (victim != null && hitTransform.IsChildOf(victim.transform))
            return false;

        if (hitTransform.IsChildOf(transform))
            return false;

        return true;
    }

    private static int GetWorldCollisionMask()
    {
        return StartOfRound.Instance != null
            ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
            : Physics.DefaultRaycastLayers;
    }

    private static string ColliderLabel(Collider collider)
    {
        return collider != null ? collider.name : "<null>";
    }

    private static int GetPlayerIndex(PlayerControllerB player)
    {
        PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
        if (players == null || player == null)
            return -1;

        for (int i = 0; i < players.Length; i++)
        {
            if (players[i] == player)
                return i;
        }

        return -1;
    }

}
