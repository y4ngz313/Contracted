using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy;
using Y4NGZCompany.Escalations.Bundy.AI;
using Y4NGZCompany.Facility.Elevators;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZCompany.Escalations.Bundy.AI;

public abstract partial class BundyAIBase
{
    private void ResetDialogueTimer()
    {
        _nextDialogueAt = Time.time + NextSearchChatterIntervalSeconds();
        _queuedDialogueAt = float.PositiveInfinity;
    }

    // ---- C3.6 search-chatter cadence -----------------------------------------------------------
    // The old hardcoded 20s interval is replaced by a state-scaled, jittered clock: actively
    // working a lead talks a lot, cold patrol talks a little, and no two gaps are the same length.
    private const float SearchChatterJitter = 0.3f;
    // How fresh the last-known position must be for SEARCH/TRACK to count as "actively searching".
    private const float SearchChatterRecentKnowledgeSeconds = 45f;
    // Quiet after the end of any line before the next chatter line may start.
    private const float PostEventVocalChatterGapSeconds = 4f;
    // While chatter is held (hunting or fighting) the clock is held at least this far ahead, so
    // leaving the hold never fires a bark on its exit frame.
    private const float ChatterResumeGraceSeconds = 5f;

    private float NextSearchChatterIntervalSeconds()
    {
        bool activelySearching =
            (_strangerPerceptionState == StrangerPerceptionState.Search ||
                _strangerPerceptionState == StrangerPerceptionState.Track) &&
            _hasStrangerLastKnownPosition &&
            Time.time - _strangerLastKnownAt <= SearchChatterRecentKnowledgeSeconds;
        float baseInterval = activelySearching
            ? BundyPlugin.ModConfig?.SearchChatterActiveIntervalSeconds?.Value ?? 13.5f
            : BundyPlugin.ModConfig?.SearchChatterIdleIntervalSeconds?.Value ?? 27.5f;
        return Mathf.Max(3f, baseInterval * UnityEngine.Random.Range(1f - SearchChatterJitter, 1f + SearchChatterJitter));
    }

    // C3.2 Rant integration: search chatter draws from BOTH the Search and Rant folders. A
    // two-slot shuffle bag over the CUES (one of each per refill, random order) guarantees the
    // folders interleave within every pair of consecutive barks without degenerating to strict
    // A-B alternation; PickIndex then applies each pool's own shuffle-bag/cooldown state.
    private readonly List<BundyAudioCue> _searchChatterCueBag = new List<BundyAudioCue>();

    private BundyAudioCue PickSearchChatterCue()
    {
        bool hasSearch = BundyAudioCatalog.HasAny(BundyAudioCue.Search);
        bool hasRant = BundyAudioCatalog.HasAny(BundyAudioCue.Rant);
        if (!hasRant)
            return BundyAudioCue.Search;
        if (!hasSearch)
            return BundyAudioCue.Rant;

        if (_searchChatterCueBag.Count == 0)
        {
            _searchChatterCueBag.Add(BundyAudioCue.Search);
            _searchChatterCueBag.Add(BundyAudioCue.Rant);
            if (UnityEngine.Random.value < 0.5f)
                _searchChatterCueBag.Reverse();
        }

        BundyAudioCue cue = _searchChatterCueBag[_searchChatterCueBag.Count - 1];
        _searchChatterCueBag.RemoveAt(_searchChatterCueBag.Count - 1);
        return cue;
    }

    // #1746 SP4: cue ids are explicit and have gaps (the footstep cues were removed without
    // renumbering, because the ids cross the network), so per-cue arrays are sized by the highest
    // id rather than the member count.
    private static readonly int AudioCueSlotCount = GetAudioCueSlotCount();

    private static int GetAudioCueSlotCount()
    {
        int highest = -1;
        foreach (BundyAudioCue cue in Enum.GetValues(typeof(BundyAudioCue)))
            highest = Mathf.Max(highest, (int)cue);
        return highest + 1;
    }

    private static int[] CreateUnsetIndexArray()
    {
        var values = new int[AudioCueSlotCount];
        for (int i = 0; i < values.Length; i++)
            values[i] = -1;
        return values;
    }

    // Event vocals (Spot on pursuit changes, FinisherVocal after finishers, ...) go through this
    // one-slot queue; the interval timer plays Search chatter.
    private void QueueVocal(BundyAudioCue cue, float delay, string reason)
    {
        // HasAny, not PickIndex: PickIndex is stateful (shuffle bag + 90s per-clip cooldown), so
        // probing it here would consume a draw for a clip that never played.
        if (!BundyAudioCatalog.HasAny(cue))
            return;

        float scheduledAt = Time.time + Mathf.Max(0f, delay);
        bool replaces = BundyVocalPolicy.QueueReplaces(cue, scheduledAt, _queuedVocalCue, _queuedDialogueAt);
        if (replaces)
        {
            _queuedDialogueAt = scheduledAt;
            _queuedVocalCue = cue;
        }
        LogAnimEvent(
            nameof(QueueVocal),
            $"{(replaces ? "queued" : "dropped (queued " + _queuedVocalCue + " keeps the slot)")} {cue} after {delay:F2}s; reason={reason}");
    }

    private void UpdateDialoguePlayback()
    {
        float now = Time.time;
        if (now >= _queuedDialogueAt)
        {
            _queuedDialogueAt = float.PositiveInfinity;
            PlayRandomVocal(_queuedVocalCue);
            return;
        }

        // Less voice in combat, more while searching: both chatter cues (Search and Rant) wait
        // while he hunts his target or fights (PlayRandomVocal holds a queued one too).
        if (!SearchChatterAllowed())
        {
            _nextDialogueAt = Mathf.Max(_nextDialogueAt, now + ChatterResumeGraceSeconds);
            return;
        }

        if (now >= _nextDialogueAt)
        {
            PlayRandomVocal(PickSearchChatterCue());
            _nextDialogueAt = BundyVocalPolicy.NextLineAt(now, _serverVocalEndsAt, NextSearchChatterIntervalSeconds());
        }
    }

    private bool SearchChatterAllowed() =>
        BundyVocalPolicy.ChatterAllowed(
            hunting: _strangerTargetingActive && _strangerPerceptionState == StrangerPerceptionState.Hunt,
            nonTargetInterrupt: _pursuitMode == PursuitMode.NonTargetInterrupt,
            inCombatAction: _actionKind == ActionKind.Attack || _actionKind == ActionKind.Finisher || _actionKind == ActionKind.Stagger,
            knockedDown: _staggerKnockdownActive);

    // Server: the line the server last voiced and when it ends. The server holds the voice channel
    // and the vocal dedup windows for every peer, so a line it drops never draws a clip from the
    // shuffle bag or starts its cooldown.
    private BundyAudioCue _serverVocalCue;
    private float _serverVocalEndsAt = float.NegativeInfinity;

    // Server: one line on the voice channel, unless the line playing outranks it, the cue is inside
    // its dedup window or it is chatter while chatter waits. Every line pushes the chatter clock past
    // its own end.
    private void PlayRandomVocal(
        BundyAudioCue cue,
        float minVolumeScale = 0.88f,
        float maxVolumeScale = 1.05f,
        float pitchJitter = VoicePitchJitter)
    {
        if (!IsServer || isEnemyDead)
            return;
        if (BundyVocalPolicy.IsChatter(cue) && !SearchChatterAllowed())
            return;

        float now = Time.time;
        bool channelBusy = now < _serverVocalEndsAt;
        if (channelBusy && !BundyVocalPolicy.MayInterrupt(cue, _serverVocalCue))
            return;
        if (!TryReserveAudioCue(cue))
            return;

        int cueIndex = (int)cue;
        int avoid = _lastVocalClipIndex[cueIndex];
        int index = BundyAudioCatalog.PickIndex(cue, avoid);
        if (index < 0)
            return;

        _lastVocalClipIndex[cueIndex] = index;
        // Volume and pitch vary per line: identical delivery on every line is a machine tell.
        float pitch = UnityEngine.Random.Range(1f - pitchJitter, 1f + pitchJitter);
        AudioClip clip = BundyAudioCatalog.GetClip(cue, index);
        float lineSeconds = clip != null ? clip.length / pitch : BundyVocalPolicy.FallbackLineSeconds(cue, index, pitch);
        _serverVocalCue = cue;
        _serverVocalEndsAt = now + lineSeconds + (channelBusy ? VocalInterruptFadeSeconds : 0f);
        _nextDialogueAt = Mathf.Max(
            _nextDialogueAt,
            BundyVocalPolicy.NextLineAt(now, _serverVocalEndsAt, PostEventVocalChatterGapSeconds));

        // C1.5: the ONLY voice-cue selection log. Verifies pool selection and exposes A-B-A-B
        // alternation (depth-1 anti-repeat) from a run log. (Audio, 1) prints at the default
        // LogVerbosity=1 without needing the LogAudio reopener.
        if (ShouldLog(BundyLogCategory.Audio, 1))
        {
            LogInfo(
                BundyLogCategory.Audio,
                1,
                $"BundyVocal cue={cue} index={index} avoid={avoid} clip={(clip != null ? clip.name : "<null>")} " +
                $"holds={lineSeconds:F2}s interrupting={channelBusy}");
        }

        // Send ONLY the per-line variation scale on the wire; each peer multiplies by its own
        // client-local BundyVoiceVolume in PlayBundyAudioLocal so host volume never scales clients.
        float lineVolumeScale = BundyVocalPolicy.WireVocalVolumeScale(
            UnityEngine.Random.Range(minVolumeScale, maxVolumeScale));
        PlayBundyAudio(cue, index, lineVolumeScale, pitch);
    }

    private const float MaskedReactionScanIntervalSeconds = 1f;
    private const float MaskedReactionRangeMeters = 14f;
    private const float MaskedReactionCooldownSeconds = 45f;

    // "See a masked player" reaction. Masked mimics are MaskedPlayerEnemy instances, so the
    // spawned-enemy list is the thing to scan, not the player list.
    private void UpdateMaskedReaction()
    {
        if (!IsServer || isEnemyDead)
            return;

        float now = Time.time;
        if (now < _nextMaskedScanAt || now < _nextMaskedReactionAt)
            return;
        _nextMaskedScanAt = now + MaskedReactionScanIntervalSeconds;

        if (RoundManager.Instance == null || RoundManager.Instance.SpawnedEnemies == null)
            return;

        foreach (EnemyAI enemy in RoundManager.Instance.SpawnedEnemies)
        {
            if (enemy == null || enemy.isEnemyDead || !(enemy is MaskedPlayerEnemy))
                continue;
            if (Vector3.Distance(transform.position, enemy.transform.position) > MaskedReactionRangeMeters)
                continue;
            if (!CheckLineOfSightForPosition(enemy.transform.position + Vector3.up * 1.6f, 70f, (int)MaskedReactionRangeMeters))
                continue;

            _nextMaskedReactionAt = now + MaskedReactionCooldownSeconds;
            PlayRandomVocal(BundyAudioCue.Reaction);
            LogAnimEvent(nameof(UpdateMaskedReaction), $"reacted to masked '{enemy.name}'");
            break;
        }
    }

    // Returns the clip index actually played, or -1. #210 needs it: the blood layer's delay is
    // derived from WHICH impact clip was chosen, and the choice is made in here.
    private int PlayRandomBundyAudio(BundyAudioCue cue, float volume, float minPitch, float maxPitch)
    {
        int index = BundyAudioCatalog.PickIndex(cue);
        if (index < 0)
            return -1;

        PlayBundyAudio(cue, index, volume, UnityEngine.Random.Range(minPitch, maxPitch));
        return index;
    }

    // ---- Door saw sounds ----------------------------------------------------------------------------
    // The hinge saw's kick and the door breaking away play at the door, the kicked leaf's landing at each peer's own
    // copy of it. Host-triggered once per release through PlayBundyAudio; they raise no noise (BundyAudioNoiseRules).
    private const float DoorKickVolume = 1f;
    private const float DoorBreakawayVolume = 0.7f;
    private const float DoorLandVolume = 0.9f;
    // The kick's contact point in his root frame once he stands aligned on the hinge saw's stand point: straight
    // ahead at the hinge line, at the blade's height. The door emitter is put there at each play, on every peer.
    private static readonly Vector3 DoorEmitterOffset =
        new Vector3(0f, BundyDoorSawRules.HingeSawContactHeightMetres, BundyDoorSawRules.HingeSawStandOffMetres);
    // A landing plays at the copy of the door released nearest the kick (the leaf box the copy spawned from lies within
    // this of the kick point across the floor), within the copy's flight time after the kick.
    private const float DoorLandKickRadiusMetres = 1.5f;
    private AudioSource _doorAudioSource;
    private Vector3 _doorKickPoint;
    private float _doorKickAt = float.NegativeInfinity;

    /// <summary>Host, right after the hinge saw's release: the kick and the breakaway, once each, at the door.</summary>
    internal void PlayDoorReleaseSounds(string doorName, float secondsSinceSawStart)
    {
        PlayDoorSound(BundyAudioCue.DoorKick, DoorKickVolume, doorName, secondsSinceSawStart);
        PlayDoorSound(BundyAudioCue.DoorBreakaway, DoorBreakawayVolume, doorName, secondsSinceSawStart);
    }

    /// <summary>Host, at the kicked leaf's first hard impact: the landing, at every peer's own copy of the leaf.</summary>
    internal void PlayDoorLandSound(string doorName, float secondsSinceRelease)
    {
        PlayDoorSound(BundyAudioCue.DoorLand, DoorLandVolume, doorName, secondsSinceRelease);
    }

    private void PlayDoorSound(BundyAudioCue cue, float volume, string doorName, float seconds)
    {
        if (!IsServer || !IsSpawned || PlayRandomBundyAudio(cue, volume, 1f, 1f) < 0)
            return;
        BundyPlugin.Log?.LogInfo($"[Bundy] Door sound {cue} on '{doorName}' at {seconds:F2}s");
    }

    // The door emitter, a child of his body put at the kick's contact point; the kick also marks where the landing
    // that follows looks for the copy.
    private AudioSource ResolveDoorAudioSource(bool kick)
    {
        if (_doorAudioSource == null)
        {
            var doorObject = new GameObject("BundyDoorAudio");
            doorObject.transform.SetParent(transform, false);
            _doorAudioSource = doorObject.AddComponent<AudioSource>();
            _doorAudioSource.playOnAwake = false;
            _doorAudioSource.loop = false;
            ApplyMixerRoutingToSource(_doorAudioSource, BundyAudioProfile.SawContact, addOcclude: true);
        }

        _doorAudioSource.transform.position = transform.position + transform.rotation * DoorEmitterOffset;
        if (kick)
        {
            _doorKickPoint = _doorAudioSource.transform.position;
            _doorKickAt = Time.time;
        }

        return _doorAudioSource;
    }

    // This peer's copy of the door his last kick released, with an emitter of his routing at its middle; once per
    // kick. A peer that missed the kick or holds no copy plays nothing.
    private AudioSource ResolveDoorLandAudioSource()
    {
        if (Time.time - _doorKickAt > BundyDoorLeafCopy.RestCapSeconds
            || !BundyDoorBreakaway.TryGetCopyNear(_doorKickPoint, DoorLandKickRadiusMetres, out BundyDoorLeafCopy copy))
            return null;

        _doorKickAt = float.NegativeInfinity;
        AudioSource source = copy.GetComponentInChildren<AudioSource>();
        if (source != null)
            return source;

        var landObject = new GameObject("StrangerDoorLeafAudio");
        landObject.transform.SetParent(copy.transform, false);
        BoxCollider box = copy.GetComponent<BoxCollider>();
        if (box != null)
            landObject.transform.localPosition = box.center;
        source = landObject.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.loop = false;
        ApplyMixerRoutingToSource(source, BundyAudioProfile.SawContact, addOcclude: true);
        return source;
    }

    private void UpdateMovementLoopAudioState()
    {
        if (!IsServer)
            return;

        BundyAudioCue? loopCue = MovementLoopAudioCue;
        if (!loopCue.HasValue)
            return;

        if (UsesFiniteMovementLoopAudioWindow)
        {
            // A stalled saw keeps its idle loop audible even if the finite window lapses while stalled.
            bool windowActive = !isEnemyDead && (_sawStalled || Time.time < _movementLoopAudioReadyUntil);
            SetMovementLoopAudioRequested(windowActive);
            return;
        }

        bool movingLoopState = _lastMotionState == BundyAnimatorParams.MotionWalk ||
            _lastMotionState == BundyAnimatorParams.MotionRun;
        bool attackCanKeepLoop =
            KeepMovementLoopAudioUntilBasicAttackImpact &&
            _actionKind == ActionKind.Attack &&
            _movementLoopAudioRequested;
        bool shouldPlay = !isEnemyDead &&
            movingLoopState &&
            (!IsActionLocked() || attackCanKeepLoop);
        SetMovementLoopAudioRequested(shouldPlay);
    }

    private void SetMovementLoopAudioRequested(bool shouldPlay, bool forceUpdate = false)
    {
        BundyAudioCue? loopCue = MovementLoopAudioCue;
        if (!loopCue.HasValue)
            return;

        if (!forceUpdate && _movementLoopAudioRequested == shouldPlay)
            return;

        _movementLoopAudioRequested = shouldPlay;
        SetMovementLoopAudioClientRpc(shouldPlay, (int)loopCue.Value, MovementLoopAudioVolume, forceUpdate);
    }

    [ClientRpc]
    public void SetMovementLoopAudioClientRpc(bool shouldPlay, int cue, float volume, bool forceUpdate)
    {
        SetMovementLoopAudioLocal(shouldPlay, (BundyAudioCue)cue, volume, forceUpdate);
    }

    private void SetMovementLoopAudioLocal(bool shouldPlay, BundyAudioCue cue, float volume, bool forceUpdate = false)
    {
        // #293: any explicit request supersedes a deferred pull-start loop entry in flight.
        if (_pendingLoopStartRoutine != null)
        {
            StopCoroutine(_pendingLoopStartRoutine);
            _pendingLoopStartRoutine = null;
        }

        // The loop yields to a playing catch clip. The clip is the engine starting, so a loop
        // still playing under it (the stall idle) stops now, and the requested running or idle loop
        // enters under the clip's tail (at full pitch; see the ramp arming below) instead of over its
        // sputter. Client-local: each client latched its own entry time when its catch clip started.
        if (shouldPlay &&
            (cue == BundyAudioCue.ChainsawRunningLoop || cue == BundyAudioCue.ChainsawIdle) &&
            Time.time < _pullStartLoopEntryAt)
        {
            StopMovementLoopPlayback();
            _pendingLoopStartRoutine = StartCoroutine(StartLoopAtPullStartEntry(cue, volume));
            return;
        }

        if (!shouldPlay && _movementLoopAudioSource == null)
            return;

        AudioSource source = ResolveMovementLoopAudioSource();
        if (source == null)
            return;

        AudioSource near = _movementLoopNearAudioSource;
        if (!shouldPlay)
        {
            StopMovementLoopPlayback();
            return;
        }

        // #294: the running loop routes to the layered engine when the full layer set is present.
        // The main source carries the LOW layer; chain/high ride extra co-located sources. Gated on
        // UsesMovementLoopSwingModulation because that per-frame writer is the only thing that ever
        // raises the extra layers off their silent entry volume. The stall idle stays single-clip
        // on purpose — dropping from a three-layer machine to the lone idle recording IS the stall.
        bool layered = cue == BundyAudioCue.ChainsawRunningLoop &&
            UsesMovementLoopSwingModulation &&
            LayeredEngineLoopEnabled &&
            BundyAudioCatalog.HasChainsawLayerSet;
        AudioClip clip = layered ? BundyAudioCatalog.ChainsawLayerLowClip : BundyAudioCatalog.GetClip(cue, 0);
        if (clip == null)
            return;

        bool shouldLoopSource = MovementLoopAudioClipLoops || !UsesFiniteMovementLoopAudioWindow;
        if (!forceUpdate && source.clip == clip && source.isPlaying && source.loop == shouldLoopSource)
        {
            // Carry source already correct; make sure the near layer (possibly created later)
            // is running too.
            StartNearFieldLoopPlayback(near, clip, shouldLoopSource, volume, restart: false);
            SyncLoopLayerExtras(layered, shouldLoopSource, restart: false);
            return;
        }

        // C4.2 engine-start ramp: whenever the RUNNING loop (re)starts — pull-start window,
        // stall end's idle->running swap, HUNT-acquire force restart — it enters low and slow
        // and climbs to full over LoopStartRampSeconds. Armed here, applied by the single
        // per-frame writer (UpdateMovementLoopAudioModulation) so nothing fights it; only for
        // variants that HAVE that writer, or the low entry values would never be released.
        // #293: NOT when entering under a catch clip's tail — the clip already performed the
        // spin-up and ends at running RPM, so a pitch ramp here is precisely the tape-speedup
        // tell the authored sequence exists to kill. A short volume-only fade hides the seam.
        // Covers BOTH running-loop entries: the deferred coroutine path (initial pull start) and a
        // direct start landing shortly AFTER the entry point — the stall-recovery swap fires at
        // pull-start completion, past the latched entry, and must not fall back to the ramp.
        bool underPullStartTail = cue == BundyAudioCue.ChainsawRunningLoop &&
            (_loopEntryUnderPullStartTail ||
                (!float.IsNegativeInfinity(_pullStartLoopEntryAt) &&
                    Time.time < _pullStartLoopEntryAt + PullStartTailGraceSeconds));
        bool armStartRamp = UsesMovementLoopSwingModulation &&
            cue == BundyAudioCue.ChainsawRunningLoop &&
            !underPullStartTail;
        if (armStartRamp)
        {
            _loopStartRampBeginAt = Time.time;
        }
        else if (cue != BundyAudioCue.ChainsawRunningLoop)
        {
            _loopStartRampBeginAt = float.NegativeInfinity; // idle loop never ramps
        }
        else if (underPullStartTail)
        {
            _loopStartRampBeginAt = float.NegativeInfinity;
            _loopEntryFadeBeginAt = UsesMovementLoopSwingModulation ? Time.time : float.NegativeInfinity;
        }

        if (forceUpdate && source.isPlaying)
            source.Stop();

        source.loop = shouldLoopSource;
        source.clip = clip;
        float entryVolumeScale = armStartRamp
            ? LoopStartRampVolumeStart
            : (!float.IsNegativeInfinity(_loopEntryFadeBeginAt) && underPullStartTail ? LoopEntryFadeVolumeStart : 1f);
        source.volume = Mathf.Clamp01(volume) * entryVolumeScale;
        source.pitch = armStartRamp ? LoopStartRampPitchStart : 1f; // #293: catch-tail entry is full pitch by design
        source.Play();
        // C2.3: the near layer plays the SAME clip, started the same frame at the same pitch, so
        // the two emitters stay sample-locked (Unity mixes them sample-aligned — pure summation).
        StartNearFieldLoopPlayback(near, clip, shouldLoopSource, volume, restart: true);
        SyncLoopLayerExtras(layered, shouldLoopSource, restart: true);
        // The near layer enters with the carry source on its first frame too: the per-frame
        // modulation takes over from the next frame, but pitch must NEVER diverge between the two
        // emitters, and a start ramp or a catch-tail fade must not leave it at full volume.
        if (near != null && near.isPlaying)
        {
            near.pitch = source.pitch;
            near.volume *= entryVolumeScale;
        }
    }

    private void StopMovementLoopPlayback()
    {
        StopLoopLayer(_movementLoopAudioSource);
        StopLoopLayer(_movementLoopNearAudioSource);
        StopLoopLayerExtras();
        _loopLayeredActive = false;
    }

    private void StartNearFieldLoopPlayback(AudioSource near, AudioClip clip, bool loopSource, float baseVolume, bool restart)
    {
        if (near == null)
            return;

        if (!restart && near.clip == clip && near.isPlaying && near.loop == loopSource)
            return;

        if (near.isPlaying)
            near.Stop();
        near.loop = loopSource;
        near.clip = clip;
        near.volume = Mathf.Clamp01(baseVolume * NearFieldLoopVolume);
        near.pitch = 1f;
        near.Play();
        // Re-sync to the carry source's playhead when joining late (created after the loop began).
        AudioSource carry = _movementLoopAudioSource;
        if (carry != null && carry.isPlaying && carry.clip == clip)
            near.timeSamples = carry.timeSamples;
    }

    private static float NearFieldLoopVolume =>
        Mathf.Clamp01(BundyPlugin.ModConfig?.ChainsawNearFieldVolume?.Value ?? 0.6f);

    // C4.2 engine-start ramp state: armed (client-local) when the running loop (re)starts; the
    // per-frame modulation lerps pitch 0.6->1.0 and volume 0.4->1.0 over 0.6s, on the carry AND
    // near-field layers with the identical pitch so they cannot flange.
    private float _loopStartRampBeginAt = float.NegativeInfinity;
    private const float LoopStartRampSeconds = 0.6f;
    private const float LoopStartRampPitchStart = 0.6f;
    private const float LoopStartRampVolumeStart = 0.4f;

    // #293 pull-start loop entry state (client-local). When a ChainsawPullStart clip starts, the
    // client latches the clip's measured loop-entry time; a running-loop start request arriving
    // inside that window defers (coroutine) and then enters at FULL pitch with a short
    // volume-only fade, hidden under the clip's settle tail. The C4.2 pitch ramp is suppressed
    // for that entry — the authored clip IS the spin-up now.
    private float _pullStartLoopEntryAt = float.NegativeInfinity;
    private Coroutine _pendingLoopStartRoutine;
    private bool _loopEntryUnderPullStartTail;
    private float _loopEntryFadeBeginAt = float.NegativeInfinity;
    private const float LoopEntryFadeSeconds = 0.3f;
    private const float LoopEntryFadeVolumeStart = 0.45f;
    // How long past the latched entry point a running-loop start still counts as "under the catch
    // clip" for ramp suppression: the ~0.5s masked overlap plus the settle tail's audible remainder.
    private const float PullStartTailGraceSeconds = 1.5f;

    private IEnumerator StartLoopAtPullStartEntry(BundyAudioCue cue, float volume)
    {
        float wait = _pullStartLoopEntryAt - Time.time;
        if (wait > 0f)
            yield return new WaitForSeconds(wait);

        _pendingLoopStartRoutine = null;
        _loopEntryUnderPullStartTail = true;
        try
        {
            SetMovementLoopAudioLocal(true, cue, volume, forceUpdate: true);
        }
        finally
        {
            _loopEntryUnderPullStartTail = false;
        }
    }

    // ---- #294 layered engine loop -----------------------------------------------------------
    // The running saw is built from three loops playing together — low engine chug (carried by
    // the MAIN loop source, whose isPlaying is the lifecycle signal everything keys on), chain
    // rattle and high-RPM scream on extra co-located sources — crossfaded by a smoothed 0-1
    // throttle. Pitch-warping one clip changes speed; the layer MIX is what changes character,
    // which is what "angrier as he revs" actually is. The near-field emitter gets low + chain
    // (body and mechanical detail are what "at your face" is made of); the scream carries fine
    // on the long-range source. All client-local, derived from replicated loop state.
    private AudioSource _loopChainLayerSource;
    private AudioSource _loopHighLayerSource;
    private AudioSource _nearChainLayerSource;
    private bool _loopLayeredActive;
    private float _loopThrottleSmoothed;
    // Floor keeps a running-but-quiet saw audibly ANGRIER than the stall idle clip (running is a
    // HUNT-only tell); full drive comes from swing speed, the contact swell, or the blade being
    // at the listener. Deliberately quick smoothing: a throttle that lags the swing sounds like
    // an automatic transmission, not a maniac's trigger finger.
    private const float LoopThrottleFloor = 0.3f;
    private const float LoopThrottleSmoothingSeconds = 0.12f;
    private const float LoopThrottleSpeedFullMetersPerSecond = 6f;
    private const float LoopThrottleProximityDrive = 0.6f;
    private const float LayerChainMixFloor = 0.45f;
    private const float LayerHighMixFloor = 0.1f;

    private static bool LayeredEngineLoopEnabled =>
        BundyPlugin.ModConfig?.ChainsawLayeredEngineLoop?.Value ?? true;

    private float ChainLayerMix() => LayerChainMixFloor + (1f - LayerChainMixFloor) * _loopThrottleSmoothed;
    private float HighLayerMix() => LayerHighMixFloor + (1f - LayerHighMixFloor) * _loopThrottleSmoothed;

    private void UpdateLoopThrottle(float dt, float bladeProximity)
    {
        float speedNorm = Mathf.Clamp01(_loopModSmoothedSpeed / LoopThrottleSpeedFullMetersPerSecond);
        float drive = Mathf.Max(speedNorm, _loopSwellCurrent);
        drive = Mathf.Max(drive, bladeProximity * LoopThrottleProximityDrive);
        float target = _sawStalled ? 0f : LoopThrottleFloor + (1f - LoopThrottleFloor) * drive;
        // #297: a bogged engine loses its top end no matter how hard the other signals push —
        // riding the smoothed bog means the ceiling clamps on contact and lifts between cuts.
        target = Mathf.Lerp(target, Mathf.Min(target, CuttingThrottleCeiling), _sawBogCurrent);
        _loopThrottleSmoothed = Mathf.Lerp(
            _loopThrottleSmoothed,
            target,
            1f - Mathf.Exp(-dt / LoopThrottleSmoothingSeconds));
    }

    private void SyncLoopLayerExtras(bool layered, bool loopSource, bool restart)
    {
        if (!layered)
        {
            StopLoopLayerExtras();
            _loopLayeredActive = false;
            return;
        }

        _loopLayeredActive = true;
        EnsureLoopLayerSource(ref _loopChainLayerSource, _movementLoopAudioSource, BundyAudioProfile.Saw);
        EnsureLoopLayerSource(ref _loopHighLayerSource, _movementLoopAudioSource, BundyAudioProfile.Saw);
        if (_movementLoopNearAudioSource != null)
            EnsureLoopLayerSource(ref _nearChainLayerSource, _movementLoopNearAudioSource, BundyAudioProfile.SawNear);

        StartLoopLayer(_loopChainLayerSource, BundyAudioCatalog.ChainsawLayerChainClip, loopSource, restart);
        StartLoopLayer(_loopHighLayerSource, BundyAudioCatalog.ChainsawLayerHighClip, loopSource, restart);
        StartLoopLayer(_nearChainLayerSource, BundyAudioCatalog.ChainsawLayerChainClip, loopSource, restart);
        // The same-clip carry/near chain pair stays phase-locked, like the low pair does.
        if (_loopChainLayerSource != null && _nearChainLayerSource != null &&
            _loopChainLayerSource.isPlaying && _nearChainLayerSource.isPlaying)
            _nearChainLayerSource.timeSamples = _loopChainLayerSource.timeSamples;
    }

    // ---- layer voices ---------------------------------------------------------------------------
    // Every source added beside an emitter lives on its own child object, created inactive: Unity
    // plays a new AudioSource on awake, and a clipless play beside the emitter's built-in filters
    // logs "Only custom filters can be played". The child copies the emitter's low-pass and reverb
    // every frame (SyncLayerVoiceFilters), so a layer keeps the emitter's occlusion, air absorption,
    // finisher muffle and room without a linecast of its own.
    private sealed class LayerVoice
    {
        internal AudioSource Source;
        internal AudioSource Host;
        internal AudioLowPassFilter LowPass;
        internal AudioReverbFilter Reverb;
        internal AudioLowPassFilter HostLowPass;
        internal AudioReverbFilter HostReverb;
    }

    private readonly List<LayerVoice> _layerVoices = new List<LayerVoice>();

    // A source at the host emitter's position on a child of it, routed to the resolved mixer group.
    // The caller sets its shape, clip and playback; it never plays on its own.
    private AudioSource CreateLayerVoice(AudioSource host, string name)
    {
        var voiceObject = new GameObject(name);
        voiceObject.SetActive(false);
        voiceObject.transform.SetParent(host.transform, false);
        AudioSource source = voiceObject.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.dopplerLevel = 0f;
        if (_resolvedAudioMixerGroup != null)
            source.outputAudioMixerGroup = _resolvedAudioMixerGroup;

        var voice = new LayerVoice { Source = source, Host = host };
        // The emitter's OccludeAudio builds its own filters in its Start, so those are looked up
        // when first copied.
        OccludeAudio occlude = host.GetComponent<OccludeAudio>();
        if (occlude != null)
        {
            voice.LowPass = voiceObject.AddComponent<AudioLowPassFilter>();
            voice.LowPass.cutoffFrequency = 20000f;
            if (occlude.useReverb)
                voice.Reverb = voiceObject.AddComponent<AudioReverbFilter>();
        }

        voiceObject.SetActive(true);
        _layerVoices.Add(voice);
        return source;
    }

    private void EnsureLoopLayerSource(ref AudioSource slot, AudioSource host, BundyAudioProfile profile)
    {
        if (slot != null || host == null)
            return;

        slot = CreateLayerVoice(host, host.gameObject.name + "Layer");
        slot.loop = true;
        ApplyMixerRoutingToSource(slot, profile, addOcclude: false);
    }

    // Every peer, after every Update (OccludeAudio writes the emitters' filters in its own Update).
    // Only a playing layer is written; a destroyed one (its emitter went) is dropped.
    private void SyncLayerVoiceFilters()
    {
        for (int i = _layerVoices.Count - 1; i >= 0; i--)
        {
            LayerVoice voice = _layerVoices[i];
            if (voice.Source == null || voice.Host == null)
            {
                _layerVoices.RemoveAt(i);
                continue;
            }

            if (!voice.Source.isPlaying)
                continue;

            if (voice.LowPass != null)
            {
                if (voice.HostLowPass == null)
                    voice.HostLowPass = voice.Host.GetComponent<AudioLowPassFilter>();
                if (voice.HostLowPass != null)
                    voice.LowPass.cutoffFrequency = voice.HostLowPass.cutoffFrequency;
            }

            if (voice.Reverb != null)
            {
                if (voice.HostReverb == null)
                {
                    voice.HostReverb = voice.Host.GetComponent<AudioReverbFilter>();
                    if (voice.HostReverb != null)
                        CopyReverbSettings(voice.HostReverb, voice.Reverb);
                }

                if (voice.HostReverb != null)
                {
                    voice.Reverb.enabled = voice.HostReverb.enabled;
                    voice.Reverb.dryLevel = voice.HostReverb.dryLevel;
                }
            }
        }
    }

    // The room OccludeAudio set up once in its Start; enabled and dryLevel follow per frame.
    private static void CopyReverbSettings(AudioReverbFilter from, AudioReverbFilter to)
    {
        to.reverbPreset = AudioReverbPreset.User;
        to.room = from.room;
        to.roomHF = from.roomHF;
        to.roomLF = from.roomLF;
        to.decayTime = from.decayTime;
        to.decayHFRatio = from.decayHFRatio;
        to.reflectionsLevel = from.reflectionsLevel;
        to.reflectionsDelay = from.reflectionsDelay;
        to.reverbLevel = from.reverbLevel;
        to.reverbDelay = from.reverbDelay;
        to.hfReference = from.hfReference;
        to.lfReference = from.lfReference;
        to.diffusion = from.diffusion;
        to.density = from.density;
    }

    private static void StartLoopLayer(AudioSource layer, AudioClip clip, bool loopSource, bool restart)
    {
        if (layer == null || clip == null)
            return;
        if (!restart && layer.clip == clip && layer.isPlaying && layer.loop == loopSource)
            return;

        if (layer.isPlaying)
            layer.Stop();
        layer.loop = loopSource;
        layer.clip = clip;
        layer.volume = 0f; // the per-frame modulation writer raises it from the next frame
        layer.pitch = 1f;
        layer.Play();
    }

    private void StopLoopLayerExtras()
    {
        StopLoopLayer(_loopChainLayerSource);
        StopLoopLayer(_loopHighLayerSource);
        StopLoopLayer(_nearChainLayerSource);
    }

    // ---- #297 finisher cutting state ----------------------------------------------------------
    // While the blade is in a body the engine BOGS: pitch drops, the throttle (and with it the
    // scream layer) collapses, and an engine-free grinding-resistance texture plays from the
    // blade. The bog DEEPENS on each finisher damage tick and relaxes between them — bog on
    // contact, scream free between cuts. Armed/disarmed on every client by its finisher presentation
    // begin/release; #1702 S11 both windows are server-clock times on the finisher's timeline, and
    // the presentation's end at recover covers a lost release.
    private double _sawCuttingUntil = double.NegativeInfinity;
    private float _sawBogCurrent;
    private double _sawBogPulseUntil = double.NegativeInfinity;
    private AudioSource _cutResistanceSource;
    private const float SawCuttingMaxSeconds = 12f;
    private const float SawBogBaseline = 0.55f;          // bog depth while cutting, between ticks
    private const float SawBogPulseSeconds = 0.6f;       // full-depth bog after each damage tick
    private const float SawBogAttackSeconds = 0.06f;     // the blade meets the body NOW
    private const float SawBogReleaseSeconds = 0.4f;     // the engine climbs back up, it doesn't snap
    private const float SawBogPitchDrop = 0.16f;         // pitch multiplier = 1 - drop * bog
    private const float CuttingThrottleCeiling = 0.3f;   // a laboring motor loses its top end
    private const float CutResistanceVolume = 0.9f;

    private static bool FinisherCuttingAudioEnabled =>
        BundyPlugin.ModConfig?.ChainsawFinisherCuttingAudio?.Value ?? true;

    private bool IsSawCuttingActive => FinisherCuttingAudioEnabled && FinisherClockNow() < _sawCuttingUntil;

    // #323 is scheduled off the same finisher timeline #297's window is armed from — one lifecycle,
    // one clock.
    private void BeginSawCuttingLocal(
        in BundyFinisherTimeline timeline,
        int bodyIndex,
        string pairedActionId,
        PlayerControllerB victim)
    {
        // #1702 S11 D1: offsets from the finisher's server-clock start, not from this client's begin
        // frame. The entry stab bogs for its first SawBogPulseSeconds; a begin applied after that
        // has elapsed (a late begin, a mid-cut join) starts no bog pulse.
        _sawCuttingUntil = timeline.Start + SawCuttingMaxSeconds;
        _sawBogPulseUntil = timeline.Start + SawBogPulseSeconds;
        BeginFinisherGoreAudioLocal(timeline, bodyIndex, pairedActionId, victim); // #323
    }

    private void EndSawCuttingLocal(string reason = "saw cutting end", bool interrupted = false)
    {
        _sawCuttingUntil = double.NegativeInfinity;
        // #323: an interrupted cut hard-fades the phases; a normal release lets the bed ring out
        // under the removal's tail. The muffle releases either way off IsSawCuttingActive.
        EndFinisherGoreAudioLocal(reason, interrupted);
        // #321: the universal client-local end of a cut is also the end of the pair's separation hold.
        EndPairedFinisherAlignment(reason);
    }

    private void UpdateSawBog(float dt)
    {
        float target = 0f;
        if (IsSawCuttingActive)
            target = FinisherClockNow() < _sawBogPulseUntil ? 1f : SawBogBaseline;

        float smoothing = target > _sawBogCurrent ? SawBogAttackSeconds : SawBogReleaseSeconds;
        _sawBogCurrent = Mathf.Lerp(_sawBogCurrent, target, 1f - Mathf.Exp(-dt / smoothing));
    }

    // The resistance texture rides the smoothed bog, so it fades in with the strain and drains
    // out with it after release instead of gating on and off. Lives on the blade contact emitter:
    // the cutting point, already swing-carried and occlusion-managed.
    private void UpdateCutResistanceLayer()
    {
        bool wanted = IsSawCuttingActive || _sawBogCurrent > 0.02f;
        if (!wanted)
        {
            StopLoopLayer(_cutResistanceSource);
            return;
        }

        AudioClip clip = BundyAudioCatalog.CutResistanceClip;
        if (clip == null)
            return;

        if (_cutResistanceSource == null)
        {
            AudioSource host = ResolveChainsawContactAudioSource();
            if (host == null)
                return;
            EnsureLoopLayerSource(ref _cutResistanceSource, host, BundyAudioProfile.SawContact);
        }

        StartLoopLayer(_cutResistanceSource, clip, loopSource: true, restart: false);
        if (_cutResistanceSource != null && _cutResistanceSource.isPlaying)
            _cutResistanceSource.volume = Mathf.Clamp01(CutResistanceVolume * _sawBogCurrent) * _loopDuckGainCurrent;
    }

    // ---- #296 swing whoosh --------------------------------------------------------------------
    // Client-local, like the taunt stomps: the whoosh must land on the arc THIS client can see,
    // and the swing window (_loopSwellUntil, server-pulsed at swing begin) gates it so locomotion
    // arm-sway can't fire it. Rising-edge detection on the blade emitter's raw world speed marks
    // the fast arc starting; playback is led so the clip's measured PEAK — not its start — lands
    // at the extension apex (Lawson's spec: peak at furthest extension, supplementary volume).
    private float _lastLoopRawSpeed;
    private float _nextSwingWhooshAllowedAt;
    private const float SwingWhooshSpeedThreshold = 4.5f;   // m/s — swing arcs exceed this, gait sway doesn't
    private const float SwingWhooshApexLeadSeconds = 0.12f; // rising edge -> estimated extension apex
    private const float SwingWhooshDedupSeconds = 0.55f;    // one whoosh per rep, even in chain attacks
    private const float SwingWhooshProximityFloor = 0.35f;  // distant swings whisper, close ones crack

    private static bool SwingWhooshEnabled =>
        BundyPlugin.ModConfig?.ChainsawSwingWhoosh?.Value ?? true;

    private static float SwingWhooshVolume =>
        Mathf.Clamp01(BundyPlugin.ModConfig?.ChainsawSwingWhooshVolume?.Value ?? 0.7f);

    private void UpdateSwingWhoosh(float rawSpeed)
    {
        float previousSpeed = _lastLoopRawSpeed;
        _lastLoopRawSpeed = rawSpeed;
        if (!SwingWhooshEnabled || isEnemyDead)
            return;
        if (Time.time >= _loopSwellUntil || Time.time < _nextSwingWhooshAllowedAt)
            return;
        if (previousSpeed >= SwingWhooshSpeedThreshold || rawSpeed < SwingWhooshSpeedThreshold)
            return; // not the rising edge of a fast arc

        int index = BundyAudioCatalog.PickIndex(BundyAudioCue.SawWhoosh);
        if (index < 0)
            return;

        _nextSwingWhooshAllowedAt = Time.time + SwingWhooshDedupSeconds;
        float delay = Mathf.Max(0f, SwingWhooshApexLeadSeconds - BundyAudioCatalog.GetSawWhooshPeakSeconds(index));
        StartCoroutine(PlaySwingWhooshAfter(delay, index));
    }

    private IEnumerator PlaySwingWhooshAfter(float delay, int index)
    {
        if (delay > 0f)
            yield return new WaitForSeconds(delay);
        if (isEnemyDead)
            yield break;

        AudioClip clip = BundyAudioCatalog.GetClip(BundyAudioCue.SawWhoosh, index);
        AudioSource source = ResolveChainsawContactAudioSource() ?? _movementLoopAudioSource;
        if (clip == null || source == null)
            yield break;

        // Proximity read at PLAY time, not detection time — the blade has moved since the edge.
        // Supplementary by design: it garnishes the swing the loop and contact layers carry.
        float volume = SwingWhooshVolume * Mathf.Lerp(SwingWhooshProximityFloor, 1f, _bladeProximity01);
        source.pitch = UnityEngine.Random.Range(0.96f, 1.04f);
        source.PlayOneShot(clip, Mathf.Clamp01(volume));
    }

    private static void StopLoopLayer(AudioSource layer)
    {
        if (layer == null)
            return;
        if (layer.isPlaying)
            layer.Stop();
        layer.clip = null;
    }

    private void PlayBundyAudio(BundyAudioCue cue, int clipIndex, float volume, float pitch)
    {
        if (!IsServer)
            return;

        PlayBundyAudioClientRpc((int)cue, clipIndex, volume, pitch);
    }

    [ClientRpc]
    public void PulseChainsawSwellClientRpc(float seconds)
    {
        // Max, not assign: a swing pulse must never TRUNCATE a contact swell already in flight (C2.2).
        // The longest pulse is the hinge saw's, while its blade is in the hinges.
        _loopSwellUntil = Mathf.Max(_loopSwellUntil, Time.time + Mathf.Clamp(seconds, 0.4f, BundyDoorSawRules.HingeSawContactEndSeconds));
    }

    [ClientRpc]
    public void PlayBundyAudioClientRpc(int cue, int clipIndex, float volume, float pitch)
    {
        PlayBundyAudioLocal((BundyAudioCue)cue, clipIndex, volume, pitch);
    }

    private void PlayBundyAudioLocal(BundyAudioCue cue, int clipIndex, float volume, float pitch)
    {
        ResolveRuntimeReferences();
        AudioSource source = ResolveAudioSourceForCue(cue);
        if (source == null)
            return;

        bool vocal = BundyVocalPolicy.IsVocal(cue);
        AudioClip clip = BundyAudioCatalog.GetClip(cue, clipIndex);
        float clampedPitch = Mathf.Clamp(pitch, 0.5f, 1.5f);
        bool played = vocal
            ? PlayVocalLocal(
                source,
                cue,
                clip,
                BundyVocalPolicy.ResolveLocalVocalVolume(volume, VoiceAudioVolume),
                clampedPitch)
            : PlayCueOneShotLocal(source, cue, clipIndex, clip, Mathf.Clamp01(volume), clampedPitch);

        // The noise of a line is the server's decision to voice it: every peer raises it, played here
        // or not (BundyAudioNoiseRules.ReceivedNoiseRange).
        float noiseRange = BundyAudioNoiseRules.ReceivedNoiseRange(cue, vocal, played);
        if (noiseRange > 0f && RoundManager.Instance != null)
            RoundManager.Instance.PlayAudibleNoise(source.transform.position, noiseRange, 0.65f);
    }

    // The server frees its channel the moment a line ends; a peer that received that line later than
    // the next one (network jitter) still has its tail playing, so the last quarter second of a local
    // line counts as free and a line the server voiced up to that much early fades the tail out.
    private const float VocalChannelJitterToleranceSeconds = 0.25f;

    // Every peer: a line the server voiced. The server already applied the channel rule and the
    // dedup windows; this peer applies the channel rule again to what it is playing itself.
    private bool PlayVocalLocal(AudioSource source, BundyAudioCue cue, AudioClip clip, float volume, float pitch)
    {
        // The vanilla-friendly Stranger is mute on this peer only. A muted line takes no
        // channel and no speech duck: the saw does not let off the throttle for words nobody hears.
        if (BundyStrangerSack.VoicelinesMuted || clip == null)
            return false;

        // Single-vocal channel: one voiceline at a time. A line whose start is still waiting on an
        // interrupt fade holds the channel as well.
        bool channelBusy = Time.time < _vocalChannelEndsAt - VocalChannelJitterToleranceSeconds &&
            (source.isPlaying || _vocalInterruptFadeRoutine != null);
        if (channelBusy && !BundyVocalPolicy.MayInterrupt(cue, _vocalChannelCue))
            return false;

        // A pending fade would start its own line over this one when it ends.
        StopVocalInterruptFade();
        bool interrupting = source.isPlaying;
        float lineSeconds = clip.length / pitch;
        _vocalChannelCue = cue;
        _vocalChannelEndsAt = Time.time + lineSeconds + (interrupting ? VocalInterruptFadeSeconds : 0f);

        // While he talks, the chainsaw loop ducks (he "lets off the throttle") so the voice
        // sits in the mix like a person over a machine, not a clip over a bed.
        _movementLoopSpeechDuckUntil = Time.time + lineSeconds;

        if (interrupting)
        {
            // A hard digital cutoff mid-word is the loudest "soundboard" tell there is.
            // Fade the current line out over ~70ms before the new one starts.
            _vocalInterruptFadeRoutine = StartCoroutine(FadeOutThenPlayVocal(source, clip, pitch, volume));
        }
        else
        {
            StartVocalPlayback(source, clip, pitch, volume);
        }

        return true;
    }

    private void StopVocalInterruptFade()
    {
        if (_vocalInterruptFadeRoutine == null)
            return;

        StopCoroutine(_vocalInterruptFadeRoutine);
        _vocalInterruptFadeRoutine = null;
    }

    private bool PlayCueOneShotLocal(AudioSource source, BundyAudioCue cue, int clipIndex, AudioClip clip, float volume, float pitch)
    {
        if (clip == null || !TryReserveAudioCue(cue))
            return false;

        source.pitch = pitch;
        source.PlayOneShot(clip, volume);

        // Latch when THIS client's catch clip started and where its loop entry point is. The
        // loop's start request (arriving right behind this RPC) defers to it — computed locally
        // from the received clip index, same trick as the blood layer, so nothing
        // timing-critical crosses the network.
        if (cue == BundyAudioCue.ChainsawPullStart)
        {
            float entry = BundyAudioCatalog.GetPullStartLoopEntrySeconds(clipIndex) / pitch;
            _pullStartLoopEntryAt = entry > 0.05f ? Time.time + entry : float.NegativeInfinity;
        }

        // Contact swells the loop rather than ducking it: the blade meeting flesh or a wall is the
        // one moment the saw should be loudest. The attack-swell window extends through the
        // transient; the one-shot rides on its own emitter so it still reads on top. Ducking is
        // reserved for speech. The two chainsaw damage cues swell it too: a finisher's
        // saw-through-flesh moment is the loudest thing he does.
        if (cue == BundyAudioCue.PlayerHit ||
            cue == BundyAudioCue.ChainsawWallImpact ||
            cue == BundyAudioCue.ChainsawBasicAttack ||
            cue == BundyAudioCue.ChainsawFinisherDamage)
        {
            _loopSwellUntil = Mathf.Max(_loopSwellUntil, Time.time + ContactSwellSeconds);
        }

        // Each finisher damage tick is a cut going in: pulse the bog to full depth. It rides the
        // damage one-shot each client plays (a presented finisher's from that client's own
        // timeline), so the bog lands on the impact each listener hears, with no extra RPC.
        if (cue == BundyAudioCue.ChainsawFinisherDamage && IsSawCuttingActive)
            _sawBogPulseUntil = FinisherClockNow() + SawBogPulseSeconds;
        return true;
    }

    // On the server for vocal cues (PlayRandomVocal), on every peer for the rest.
    private bool TryReserveAudioCue(BundyAudioCue cue)
    {
        int cueIndex = (int)cue;
        if (cueIndex < 0 || cueIndex >= _nextAudioCueAllowedAt.Length)
            return true;

        float now = Time.time;
        if (now < _nextAudioCueAllowedAt[cueIndex])
            return false;

        _nextAudioCueAllowedAt[cueIndex] = now + GetAudioCueDedupSeconds(cue);
        return true;
    }

    private static float GetAudioCueDedupSeconds(BundyAudioCue cue)
    {
        if (BundyVocalPolicy.IsVocal(cue))
            return BundyVocalPolicy.DedupSeconds(cue);

        switch (cue)
        {
            case BundyAudioCue.Throw:
                return BundyVocalPolicy.VoiceDedupSeconds;
            // A pull start's cord-rip collapses same-beat double-fires into one; well under
            // the 2s attack cooldown.
            case BundyAudioCue.ChainsawRev:
            // #293: the pull-start sequence shares the rev's window — a doubled catch (stall
            // watchdog + hunt loop racing to pull the same cord) must collapse to one.
            case BundyAudioCue.ChainsawPullStart:
                return ChainsawRevDedupSeconds;
            case BundyAudioCue.ChainsawWallImpact:
                return ChainsawWallImpactCooldownSeconds;
            default:
                return ShortAudioDedupSeconds;
        }
    }

    // Taunt stomps. The taunt clip carries no OnFootstep events, so a foot-plant detector drives it
    // instead of an event table: a plant is the frame a DESCENDING foot stops descending while it is
    // near the ground, which is the impact frame regardless of how the clip is timed. Runs on EVERY
    // client off the base-layer clip name (the action state is owner-side only).
    private void UpdateTauntStompFootsteps()
    {
        if (!TauntStompFootstepsEnabled || !IsTauntClipPlaying())
        {
            _hasFootHeightSample = false;
            return;
        }

        EnsureFootBones();
        if (_leftFootBone == null && _rightFootBone == null)
        {
            _hasFootHeightSample = false;
            return;
        }

        float dt = Time.deltaTime;
        if (dt <= 0f)
            return;

        float rootY = transform.position.y;
        float leftHeight = _leftFootBone != null ? _leftFootBone.position.y - rootY : 0f;
        float rightHeight = _rightFootBone != null ? _rightFootBone.position.y - rootY : 0f;
        if (!_hasFootHeightSample)
        {
            _hasFootHeightSample = true;
            _leftFootLastHeight = leftHeight;
            _rightFootLastHeight = rightHeight;
            _leftFootDescending = false;
            _rightFootDescending = false;
            return;
        }

        bool planted = DetectFootPlant(_leftFootBone, leftHeight, dt, ref _leftFootLastHeight, ref _leftFootDescending);
        planted |= DetectFootPlant(_rightFootBone, rightHeight, dt, ref _rightFootLastHeight, ref _rightFootDescending);
        if (!planted)
            return;

        // Local, on every client: the rev has to land on the stomp this client is watching, and
        // #1746 SP4 plays the stomp itself here too, through the same vanilla footstep path.
        _tauntLoopStompBlipAt = Time.time;
        PlayVanillaFootstepLocal(tauntStomp: true);
    }

    private bool DetectFootPlant(Transform foot, float height, float dt, ref float lastHeight, ref bool descending)
    {
        if (foot == null)
            return false;

        float verticalSpeed = (height - lastHeight) / dt;
        lastHeight = height;

        bool falling = verticalSpeed < -TauntFootDescendSpeed;
        bool planted = descending && !falling && height <= TauntFootPlantMaxHeight;
        descending = falling;
        return planted;
    }

    // Humanoid avatar first; the direct-sampled transform bundles are avatarless, so fall back to
    // the authored foot_l / foot_r bone names. Latched on the animator so
    // a rig that has neither does not pay for a full recursive hierarchy scan every taunt frame,
    // while a rebuilt visual (new animator instance) still re-resolves.
    private void EnsureFootBones()
    {
        if ((_leftFootBone != null && _rightFootBone != null) || creatureAnimator == null)
            return;
        if (_footBoneSearchAnimator == creatureAnimator)
            return;

        _footBoneSearchAnimator = creatureAnimator;
        if (creatureAnimator.isHuman)
        {
            if (_leftFootBone == null)
                _leftFootBone = creatureAnimator.GetBoneTransform(HumanBodyBones.LeftFoot);
            if (_rightFootBone == null)
                _rightFootBone = creatureAnimator.GetBoneTransform(HumanBodyBones.RightFoot);
        }

        if (_leftFootBone == null)
            _leftFootBone = FindChildRecursive(creatureAnimator.transform, "foot_l");
        if (_rightFootBone == null)
            _rightFootBone = FindChildRecursive(creatureAnimator.transform, "foot_r");
    }

    private void StartVocalPlayback(AudioSource source, AudioClip clip, float pitch, float volume)
    {
        source.pitch = pitch;
        source.clip = clip;
        // The outdoor lift is applied HERE and not at the call site because the call site is the
        // server: the environment that matters is each listener's own, and this method is what runs
        // on every client. #186 could only compensate for the missing outdoor reverb send with
        // range because AudioSource.volume clamps at 1 — but BundyVoiceVolume sits at 0.75, so
        // there was headroom under that ceiling the range fix never spent.
        source.volume = Mathf.Clamp01(volume * CurrentVoiceEnvironmentVolumeScale());
        source.loop = false;
        source.Play();

        // Vanilla enemies transmit their voice over held walkie-talkies; do the same so Bundy's
        // lines exist in the world's comms layer, not just at his head. A transmitted clip cannot be
        // stopped, so a long line (a rant) stays off the walkies rather than outliving its own cutoff.
        if (BundyVocalPolicy.TransmitsOverWalkie(clip.length))
            WalkieTalkie.TransmitOneShotAudio(source, clip, volume);

        // Vocals drive the amplitude-follow lipsync from clip data; GetOutputData on the
        // spatialized CreatureVoice reads ~0 (proven in-game 2026-07-22), so the jaw must
        // be fed the clip directly.
        NotifyLipsyncVocal(clip);
    }

    private static float CurrentVoiceEnvironmentVolumeScale()
    {
        return IsLocalListenerInsideFactory() ? 1f : VoiceOutdoorVolumeScale;
    }

    private IEnumerator FadeOutThenPlayVocal(AudioSource source, AudioClip clip, float pitch, float volume)
    {
        float startVolume = source.volume;
        float elapsed = 0f;
        while (elapsed < VocalInterruptFadeSeconds && source != null && source.isPlaying && !isEnemyDead)
        {
            elapsed += Time.deltaTime;
            source.volume = Mathf.Lerp(startVolume, 0f, elapsed / VocalInterruptFadeSeconds);
            yield return null;
        }

        _vocalInterruptFadeRoutine = null;
        if (source == null || isEnemyDead)
            yield break;

        source.Stop();
        StartVocalPlayback(source, clip, pitch, volume);
    }

    private void NotifyLipsyncVocal(AudioClip clip)
    {
        if (_lipsyncForVocals == null)
            _lipsyncForVocals = GetComponentInChildren<BundyLipsync>(true);
        if (_lipsyncForVocals != null)
            _lipsyncForVocals.NotifyVocal(clip);
    }

    private AudioSource ResolveAudioSourceForCue(BundyAudioCue cue)
    {
        switch (cue)
        {
            case BundyAudioCue.DoorKick:
            case BundyAudioCue.DoorBreakaway:
                return ResolveDoorAudioSource(kick: cue == BundyAudioCue.DoorKick);
            case BundyAudioCue.DoorLand:
                return ResolveDoorLandAudioSource();
            case BundyAudioCue.ChainsawBasicAttack:
            case BundyAudioCue.ChainsawFinisherDamage:
            case BundyAudioCue.PlayerHit:
            // #323: the gore phases play client-locally through PlayFinisherGoreOneShot, which
            // resolves the same emitter directly. Listed here so the mapping is correct anyway if
            // one is ever routed through the generic RPC path.
            case BundyAudioCue.FinisherGoreImpact:
            case BundyAudioCue.FinisherGoreDuration:
            case BundyAudioCue.FinisherGoreRemove:
                // #187: the three CONTACT cues moved off creatureSFX onto a blade-anchored emitter with
                // the steep SawContact curve. On the carry source their point-blank/10m ratio was ~7 dB,
                // which is why a saw filling the screen sounded no louder than a saw one room away.
                // Everything else on the saw (rev, wall impact) stays on the carry source: those are
                // "he is over there" tells and want the long range.
                return ResolveChainsawContactAudioSource() ?? creatureSFX ?? _footstepAudioSource;
            case BundyAudioCue.Punch:
            case BundyAudioCue.ChainsawRev:
            case BundyAudioCue.ChainsawPullStart:
            case BundyAudioCue.ChainsawWallImpact:
                return creatureSFX ?? _footstepAudioSource;
            default:
                // The voice source belongs to speech: a one-shot played on it would set its pitch
                // mid-line.
                return BundyVocalPolicy.IsVocal(cue)
                    ? creatureVoice ?? creatureSFX ?? _footstepAudioSource
                    : creatureSFX ?? _footstepAudioSource;
        }
    }

    private AudioSource ResolveMovementLoopAudioSource()
    {
        if (_movementLoopAudioSource != null)
            return _movementLoopAudioSource;

        ResolveRuntimeReferences();
        var sourceObject = new GameObject("BundyMovementLoopAudio");
        // The loop is the chainsaw idle — anchor it to the saw prop so it tracks the hand.
        Transform loopParent = transform;
        foreach (Transform t in GetComponentsInChildren<Transform>(true))
        {
            if (t.name == "BundyProp_Chainsaw")
            {
                loopParent = t;
                break;
            }
        }
        sourceObject.transform.SetParent(loopParent, false);
        _movementLoopAudioSource = sourceObject.AddComponent<AudioSource>();
        _movementLoopAudioSource.playOnAwake = false;
        _movementLoopAudioSource.loop = true;

        AudioSource template = creatureSFX ?? creatureVoice ?? _footstepAudioSource;
        if (template != null)
        {
            _movementLoopAudioSource.spatialBlend = template.spatialBlend;
            _movementLoopAudioSource.minDistance = template.minDistance;
            _movementLoopAudioSource.maxDistance = template.maxDistance;
            _movementLoopAudioSource.rolloffMode = template.rolloffMode;
            _movementLoopAudioSource.dopplerLevel = template.dopplerLevel;
        }
        else
        {
            _movementLoopAudioSource.spatialBlend = 1f;
            _movementLoopAudioSource.minDistance = 2f;
            _movementLoopAudioSource.maxDistance = 24f;
            _movementLoopAudioSource.rolloffMode = AudioRolloffMode.Linear;
        }

        _movementLoopAudioSource.dopplerLevel = 0f;

        // Mixer routing usually runs before this source exists; apply group (if resolved yet)
        // and the saw spatial profile now. The profile is deterministic, so applying it here
        // unconditionally keeps the loop correct even if routing is still retrying.
        ApplyMixerRoutingToSource(_movementLoopAudioSource, BundyAudioProfile.Saw, addOcclude: true);

        // Only on the real prop: with the root fallback the tip-offset scan would pick a corner
        // of Bundy's whole body. EnsureAudioSourceAnchors retries once the prop resolves.
        if (loopParent != null && loopParent.name == RuntimeChainsawPropName)
            EnsureNearFieldLoopSource(loopParent);

        // #276: a source created after the anchor latch needs the full anchor pass once.
        InvalidateAudioSourceAnchors();

        return _movementLoopAudioSource;
    }

    // C2.3 (2026-07-30): near-field/carry split. All Bundy sources use Custom rolloff evaluated
    // over d/maxDistance, so minDistance is inert and the Job 4 range stretch (30 -> 60/85m)
    // flattened close-range contrast on the single loop source. This second, short-range emitter
    // layers a steep 0-7m curve OVER the carry source and is parented at the BLADE TIP (computed
    // from the prop's renderer geometry, capped at the modeled 1.2m contact reach) so every swing
    // arc physically moves the loudest emitter. Same clip, started the same frame and driven with
    // the identical per-frame pitch as the carry source, so the two layers stay sample-locked and
    // sum instead of flanging.
    private void EnsureNearFieldLoopSource(Transform chainsawProp)
    {
        if (_movementLoopNearAudioSource != null || chainsawProp == null)
            return;
        if (!(BundyPlugin.ModConfig?.ChainsawNearFieldLayer?.Value ?? true))
            return;

        _nearLoopLocalOffset = ComputeChainsawTipLocalOffset(chainsawProp);
        var nearObject = new GameObject("BundyChainsawNearAudio");
        nearObject.transform.SetParent(chainsawProp, false);
        nearObject.transform.localPosition = _nearLoopLocalOffset;
        _movementLoopNearAudioSource = nearObject.AddComponent<AudioSource>();
        _movementLoopNearAudioSource.playOnAwake = false;
        _movementLoopNearAudioSource.loop = true;
        _movementLoopNearAudioSource.dopplerLevel = 0f;

        // Mixer group + OccludeAudio + the SawNear spatial profile (steep short curve). Occlusion
        // IS wanted even at 6-8m: facility walls/doors inside that radius are common, and an
        // unmuffled point-blank layer through a wall would be the loudest wrong thing in the mix.
        ApplyMixerRoutingToSource(_movementLoopNearAudioSource, BundyAudioProfile.SawNear, addOcclude: true);

        LogInfo(
            BundyLogCategory.Audio,
            1,
            $"Near-field saw layer created: tipOffset={FormatVector(_nearLoopLocalOffset)} " +
            $"({_nearLoopLocalOffset.magnitude:F2}m), max={_movementLoopNearAudioSource.maxDistance:F1}m.");

        // Created late while the loop is already running (prop resolved after loop start):
        // join immediately, synced to the carry source's playhead.
        AudioSource carry = _movementLoopAudioSource;
        if (carry != null && carry.isPlaying && carry.clip != null)
            StartNearFieldLoopPlayback(_movementLoopNearAudioSource, carry.clip, carry.loop, MovementLoopAudioVolume, restart: true);
    }

    // #187: the contact emitter. Lives at the same blade anchor as the C2.3 near-field loop layer and
    // is parented to the saw prop, which is itself hand-parented — so every swing, spin and finisher
    // physically carries the emitter with the blade instead of leaving hits at the prop origin.
    private AudioSource ResolveChainsawContactAudioSource()
    {
        if (!ContactBladeEmitterEnabled)
            return null;
        if (_chainsawContactAudioSource != null)
            return _chainsawContactAudioSource;

        Transform prop = FindChildRecursive(transform, RuntimeChainsawPropName);
        if (prop == null)
            return null;

        Vector3 offset = ComputeChainsawTipLocalOffset(prop);
        var contactObject = new GameObject("BundyChainsawContactAudio");
        contactObject.transform.SetParent(prop, false);
        contactObject.transform.localPosition = offset;
        _chainsawContactAudioSource = contactObject.AddComponent<AudioSource>();
        _chainsawContactAudioSource.playOnAwake = false;
        _chainsawContactAudioSource.loop = false;
        _chainsawContactAudioSource.dopplerLevel = 0f;
        _chainsawContactLocalOffset = offset;

        ApplyMixerRoutingToSource(_chainsawContactAudioSource, BundyAudioProfile.SawContact, addOcclude: true);
        LogInfo(
            BundyLogCategory.Audio,
            1,
            $"Blade contact emitter created: offset={FormatVector(offset)} ({offset.magnitude:F2}m), " +
            $"max={_chainsawContactAudioSource.maxDistance:F1}m, mixer=" +
            $"{(_chainsawContactAudioSource.outputAudioMixerGroup != null ? _chainsawContactAudioSource.outputAudioMixerGroup.name : "<pending>")}.");
        return _chainsawContactAudioSource;
    }

    // The blade anchor, in prop-local space. Prefers the authored blade transform the damage hitbox
    // already resolves (BundyBootstrap.FindChainsawBladeRoot) — that is the actual cutting end, and it
    // is what the contact test uses, so audio and damage now come from the same point. Falls back to
    // the furthest renderer-bounds corner (the mesh's longest reach) when the hitbox has not resolved
    // yet. Capped at 1.2m — the modeled blade-contact distance — and zeroed when the prop has no
    // meaningful geometry resolved yet.
    private Vector3 ComputeChainsawTipLocalOffset(Transform prop)
    {
        if (_chainsawBladeHitbox != null &&
            _chainsawBladeHitbox.bladeRoot != null &&
            _chainsawBladeHitbox.bladeRoot != prop &&
            _chainsawBladeHitbox.bladeRoot.IsChildOf(prop))
        {
            Vector3 bladeLocal = prop.InverseTransformPoint(_chainsawBladeHitbox.bladeRoot.position);
            float bladeLength = bladeLocal.magnitude;
            if (bladeLength > 0.05f)
                return bladeLength > 1.2f ? bladeLocal * (1.2f / bladeLength) : bladeLocal;
        }

        return ComputeChainsawTipLocalOffsetFromRenderers(prop);
    }

    private static Vector3 ComputeChainsawTipLocalOffsetFromRenderers(Transform prop)
    {
        Renderer[] renderers = prop.GetComponentsInChildren<Renderer>(true);
        Vector3 bestLocal = Vector3.zero;
        float bestSq = 0f;
        for (int r = 0; r < renderers.Length; r++)
        {
            // The saw effects' particle renderers under the prop are not the saw.
            if (renderers[r] == null || renderers[r] is ParticleSystemRenderer)
                continue;
            Bounds bounds = renderers[r].bounds;
            Vector3 center = bounds.center;
            Vector3 extents = bounds.extents;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3(
                    center.x + (((i & 1) == 0) ? -extents.x : extents.x),
                    center.y + (((i & 2) == 0) ? -extents.y : extents.y),
                    center.z + (((i & 4) == 0) ? -extents.z : extents.z));
                Vector3 local = prop.InverseTransformPoint(corner);
                float sq = local.sqrMagnitude;
                if (sq > bestSq)
                {
                    bestSq = sq;
                    bestLocal = local;
                }
            }
        }

        if (bestSq < 0.25f)
            return Vector3.zero;

        float length = Mathf.Sqrt(bestSq);
        return length > 1.2f ? bestLocal * (1.2f / length) : bestLocal;
    }

    // Task D (2026-07-22): swing feel. The loop source is anchored to the saw prop, so its world
    // speed captures every swing — attacks, turns, locomotion arm swing. Pitch/volume track that
    // speed (client-side, animation-driven, no RPC needed). C2.2 (2026-07-30): PlayerHit/WallImpact
    // now EXTEND the swell (contact is the loudest moment); the duck path is speech-only. Runs on
    // ALL clients every frame and drives both the carry loop and the C2.3 near-field layer.
    private void UpdateMovementLoopAudioModulation()
    {
        if (!UsesMovementLoopSwingModulation)
            return;

        AudioSource source = _movementLoopAudioSource;
        if (source == null || !source.isPlaying || source.clip == null)
        {
            _loopModHasLastPosition = false;
            _loopModSmoothedSpeed = 0f;
            StopLoopLayer(_cutResistanceSource); // #297: no engine, no strain texture
            return;
        }

        float dt = Time.deltaTime;
        if (dt <= 0f)
            return;

        Vector3 position = source.transform.position;
        if (!_loopModHasLastPosition)
        {
            _loopModHasLastPosition = true;
            _loopModLastPosition = position;
            return;
        }

        float rawSpeed = (position - _loopModLastPosition).magnitude / dt;
        _loopModLastPosition = position;
        if (rawSpeed > 30f)
            rawSpeed = 0f; // teleport/warp frame; ignore

        // #296: swing-arc rising-edge detection wants the RAW speed — the smoothed term below
        // lags by design and would put the whoosh after the blade.
        UpdateSwingWhoosh(rawSpeed);

        _loopModSmoothedSpeed = Mathf.Lerp(
            _loopModSmoothedSpeed,
            rawSpeed,
            1f - Mathf.Exp(-dt / LoopModulationSmoothingSeconds));

        // How close the cutting end is to THIS listener, resolved before the swell because the
        // swell now rides it. Purely local: every client computes it against its own listener.
        float bladeProximity = UpdateBladeProximity(dt);

        // #297: the bog envelope must resolve before the throttle reads it.
        UpdateSawBog(dt);

        // #294: the throttle that crossfades the engine layers. Fed by the same signals the
        // pitch/volume modulation already trusts; must run before the layer-mix writes below.
        if (_loopLayeredActive)
            UpdateLoopThrottle(dt, bladeProximity);

        // Attack swell: server pulses at swing begin; the loop revs into the hit and settles after.
        // Computed BEFORE the duck since #187 — the duck target now reads it.
        //
        // 2026-07-31: the window used to drive the swell to a flat 1. That made the saw jump the
        // frame the animation changed — with the blade still cocked behind him — and then hold,
        // which is loud but is not localised, and reads as a mix event rather than as a blade
        // arriving. Ride the open window on blade proximity instead, so the loudest instant of the
        // swing is the instant the blade is nearest your head. A distant swing still swells (the
        // floor), it just no longer swells like one at your face.
        float swellWindow = Time.time < _loopSwellUntil ? 1f : 0f;
        float swellTarget = BladeProximityModulationEnabled
            ? swellWindow * Mathf.Lerp(SwingSwellProximityFloor, 1f, bladeProximity)
            : swellWindow;
        _loopSwellCurrent = Mathf.Lerp(
            _loopSwellCurrent,
            swellTarget,
            1f - Mathf.Exp(-dt / LoopSwellLerpSeconds));

        // C2.2: ducking is speech-only now — contact transients swell instead (see PlayBundyAudioLocal).
        // #187: and the swell now OUTRANKS the duck. The attack vocal is queued at windup + 0.45s while
        // the blade lands at 1.17-1.55s, so a talking Bundy was always mid-line at contact and the duck
        // multiplied the swell straight back out — the loop sat at 35% for the one frame it was supposed
        // to be loudest. Speech still ducks the loop everywhere else (chatter, spots, finisher lines).
        float duckTarget = Time.time < _movementLoopSpeechDuckUntil ? LoopSpeechDuckGain : 1f;
        if (ContactSwellOverridesSpeechDuck)
            duckTarget = Mathf.Lerp(duckTarget, 1f, _loopSwellCurrent);
        _loopDuckGainCurrent = Mathf.Lerp(
            _loopDuckGainCurrent,
            duckTarget,
            1f - Mathf.Exp(-dt / LoopDuckLerpSeconds));

        bool swingTrackingEnabled = BundyPlugin.ModConfig?.ChainsawSwingAudioModulation?.Value ?? true;
        float pitch = 1f;
        float volumeBoost = 0f;
        if (swingTrackingEnabled && !_sawStalled)
        {
            pitch = Mathf.Min(LoopModulationMaxPitch, 1f + _loopModSmoothedSpeed * LoopModulationPitchPerSpeed);
            volumeBoost = Mathf.Min(LoopModulationMaxVolumeBoost, _loopModSmoothedSpeed * LoopModulationVolumePerSpeed);
            pitch = Mathf.Min(LoopModulationAbsoluteMaxPitch, pitch + LoopSwellPitchBoost * _loopSwellCurrent);
            volumeBoost += LoopSwellVolumeBoost * _loopSwellCurrent;

            // A blade genuinely at your head is brighter as well as louder — the pitch lift is what
            // separates "close" from "loud" when the two would otherwise be the same knob.
            if (BladeProximityModulationEnabled)
                pitch = Mathf.Min(LoopModulationAbsoluteMaxPitch, pitch + BladeProximityPitchBoost * bladeProximity);

            // Taunt: he performs it standing still, so _loopModSmoothedSpeed is ~0 and the motor
            // flatlines through the one animation that exists to show off. Idle oscillation keeps it
            // breathing; the stomp blip (armed locally by the same foot-plant detection that fires the
            // footstep, so it lands on the stomp every client can see) is the throttle being cracked.
            if (TauntLoopOscillationEnabled && IsTauntClipPlaying())
            {
                float idle = Mathf.Sin(Time.time * TauntLoopIdleOscillationHz * Mathf.PI * 2f) * 0.5f + 0.5f;
                pitch = Mathf.Min(LoopModulationAbsoluteMaxPitch, pitch + TauntLoopIdleOscillationPitch * idle);
                volumeBoost += TauntLoopIdleOscillationVolume * idle;

                float sinceBlip = Time.time - _tauntLoopStompBlipAt;
                if (sinceBlip >= 0f && sinceBlip < TauntLoopStompBlipSeconds)
                {
                    // Instant attack, squared decay: a rev, not a fade.
                    float blip = 1f - (sinceBlip / TauntLoopStompBlipSeconds);
                    blip *= blip;
                    pitch = Mathf.Min(LoopModulationAbsoluteMaxPitch, pitch + TauntLoopStompBlipPitch * blip);
                    volumeBoost += TauntLoopStompBlipVolume * blip;
                }
            }
        }

        // #298: the carry loop gets a direct proximity lift. It had NO proximity term — the near
        // layer was assumed to own closeness, but its budget (see below) couldn't deliver. Applied
        // OUTSIDE the swing-tracking gate on purpose: a stalled/idling saw at your face wants this
        // exactly as much as a running one, and a frozen Bundy has no speed/swell boost to spend
        // the Clamp01 headroom the 0.65 base deliberately leaves.
        if (BladeProximityModulationEnabled)
            volumeBoost += BladeProximityCarryVolumeBoost * bladeProximity;

        if (swingTrackingEnabled)
        {
            // Engine irregularity: a real motor never holds pitch perfectly. Applies while
            // running AND while stalled-idling (an idling saw wobbles the most).
            if (_loopWobbleSeed == 0f)
                _loopWobbleSeed = (GetInstanceID() & 1023) * 0.117f + 0.313f;
            float wobble = (Mathf.PerlinNoise(Time.time * LoopWobbleRate, _loopWobbleSeed) - 0.5f) * 2f * LoopWobbleDepth;
            pitch = Mathf.Clamp(pitch + wobble, 0.85f, LoopModulationAbsoluteMaxPitch);
        }

        // C4.2 engine-start ramp: multiplies the fully-modulated pitch/volume so the start still
        // carries speed/swell/wobble character, just scaled up from the sputtering entry. Applied
        // AFTER the wobble clamp — the 0.6 entry pitch is deliberately below that clamp's floor.
        float rampPitchMul = 1f;
        float rampVolumeMul = 1f;
        if (!float.IsNegativeInfinity(_loopStartRampBeginAt))
        {
            float rampT = (Time.time - _loopStartRampBeginAt) / LoopStartRampSeconds;
            if (rampT >= 1f)
            {
                _loopStartRampBeginAt = float.NegativeInfinity;
            }
            else
            {
                rampT = Mathf.Clamp01(rampT);
                rampPitchMul = Mathf.Lerp(LoopStartRampPitchStart, 1f, rampT);
                rampVolumeMul = Mathf.Lerp(LoopStartRampVolumeStart, 1f, rampT);
            }
        }

        // #293: the catch-tail entry fade — volume only, full pitch. Rides the same multiplier
        // slot as the ramp (the two are mutually exclusive by arming), so every layer downstream
        // inherits it identically.
        if (!float.IsNegativeInfinity(_loopEntryFadeBeginAt))
        {
            float fadeT = (Time.time - _loopEntryFadeBeginAt) / LoopEntryFadeSeconds;
            if (fadeT >= 1f)
                _loopEntryFadeBeginAt = float.NegativeInfinity;
            else
                rampVolumeMul *= Mathf.Lerp(LoopEntryFadeVolumeStart, 1f, Mathf.Clamp01(fadeT));
        }

        pitch *= rampPitchMul;
        // #297: RPM drop under load. Multiplicative and applied LAST so it overrides the swell's
        // pitch boost — the blade in a body is the one moment the engine must not scream higher.
        pitch *= 1f - SawBogPitchDrop * _sawBogCurrent;
        source.pitch = pitch;
        // C2.1: MovementLoopAudioVolume now defaults to 0.65, so the boost band (speed up to +0.30,
        // swell +0.25) actually lands inside Clamp01 instead of being flattened at 1.0.
        float carryEnvelope = Mathf.Clamp01(MovementLoopAudioVolume * (1f + volumeBoost)) * _loopDuckGainCurrent * rampVolumeMul;
        source.volume = carryEnvelope;

        // #294: chain/high layers share the carry envelope and pitch (one machine, one occlusion
        // answer) — only their MIX differs, and the throttle is what moves it. Low stays at the
        // full envelope: the engine body is the constant the other two layers get angry on top of.
        if (_loopLayeredActive)
        {
            AudioSource chainLayer = _loopChainLayerSource;
            if (chainLayer != null && chainLayer.isPlaying)
            {
                chainLayer.pitch = pitch;
                chainLayer.volume = carryEnvelope * ChainLayerMix();
            }

            AudioSource highLayer = _loopHighLayerSource;
            if (highLayer != null && highLayer.isPlaying)
            {
                highLayer.pitch = pitch;
                highLayer.volume = carryEnvelope * HighLayerMix();
            }
        }

        // C2.3: the near-field layer shares pitch (keeps the layers phase-locked) and the same
        // boost/duck envelope, scaled by its own gain — a different volume CURVE (steep, 7m)
        // does the near/far separation, not a different modulation.
        AudioSource near = _movementLoopNearAudioSource;
        if (near != null && near.isPlaying)
        {
            // The near layer's 7m curve already collapses with distance, but between 2.5m and 0.6m —
            // the whole span of a swing landing — it only moves ~4dB, which is not enough to read as
            // the blade arriving rather than as the saw being on. This gain is the difference.
            float nearVolume = MovementLoopAudioVolume * NearFieldLoopVolume * (1f + volumeBoost);
            if (BladeProximityModulationEnabled)
            {
                // #298: at the blade, this layer commands the FULL volume budget. The old purely
                // multiplicative gain (max 1.45x on a 0.39 base) capped the one layer that owns
                // close contrast at ~0.57 — point-blank could never dominate the mix by
                // construction. BladeProximityNearGain still shapes the mid-approach; the lerp
                // drives the ceiling itself to 1.0 as the blade reaches the listener.
                nearVolume = Mathf.Lerp(
                    nearVolume * (1f + BladeProximityNearGain * bladeProximity),
                    1f,
                    bladeProximity);
            }

            near.pitch = pitch; // ramp already folded in — identical pitch, no flanging
            float nearFinal = Mathf.Clamp01(nearVolume) * _loopDuckGainCurrent * rampVolumeMul;
            near.volume = nearFinal;

            // #294: the near emitter's chain layer. Created lazily here as well because the near
            // source itself can appear mid-loop (prop resolves late) — without this it would wait
            // silent until the next loop state edge.
            if (_loopLayeredActive)
            {
                if (_nearChainLayerSource == null)
                {
                    EnsureLoopLayerSource(ref _nearChainLayerSource, near, BundyAudioProfile.SawNear);
                    StartLoopLayer(_nearChainLayerSource, BundyAudioCatalog.ChainsawLayerChainClip, near.loop, restart: true);
                    if (_nearChainLayerSource != null && _loopChainLayerSource != null && _loopChainLayerSource.isPlaying)
                        _nearChainLayerSource.timeSamples = _loopChainLayerSource.timeSamples;
                }

                AudioSource nearChain = _nearChainLayerSource;
                if (nearChain != null && nearChain.isPlaying)
                {
                    nearChain.pitch = pitch;
                    nearChain.volume = nearFinal * ChainLayerMix();
                }
            }
        }

        // #297: the strain texture rides the bog envelope this frame just wrote.
        UpdateCutResistanceLayer();
    }

    // 0 at BladeProximityZeroMeters, 1 at BladeProximityFullMeters, squared so the term is
    // effectively inert across a room and does all its work in the final metre. Measured from the
    // blade-anchored emitter (which the prop carries bodily through every swing) to THIS client's
    // listener, so it is a real geometric fact rather than an animation timestamp.
    private float UpdateBladeProximity(float dt)
    {
        if (!BladeProximityModulationEnabled)
        {
            _bladeProximity01 = 0f;
            return 0f;
        }

        Transform listener = StartOfRound.Instance?.audioListener != null
            ? StartOfRound.Instance.audioListener.transform
            : null;
        AudioSource blade = _movementLoopNearAudioSource ?? _chainsawContactAudioSource ?? _movementLoopAudioSource;

        float target = 0f;
        if (listener != null && blade != null)
        {
            float distance = Vector3.Distance(listener.position, blade.transform.position);
            target = 1f - Mathf.InverseLerp(BladeProximityFullMeters, BladeProximityZeroMeters, distance);
            target *= target;
        }

        _bladeProximity01 = Mathf.Lerp(
            _bladeProximity01,
            target,
            1f - Mathf.Exp(-dt / BladeProximitySmoothingSeconds));
        return _bladeProximity01;
    }

    // Base-layer clip identity, sampled once per frame. The taunt stomp detector, the heavy-gait
    // noise, the loop modulation and the pull-start completion need it, all run every frame, and
    // GetCurrentAnimatorClipInfo allocates unless given a List<AnimatorClipInfo> buffer (A15-F13).
    private readonly List<AnimatorClipInfo> _baseLayerClipInfoBuffer = new List<AnimatorClipInfo>(4);

    private string GetBaseLayerClip()
    {
        if (_baseLayerClipFrame == Time.frameCount)
            return _baseLayerClipName;

        _baseLayerClipFrame = Time.frameCount;
        _baseLayerClipName = string.Empty;
        _baseLayerClipLength = 0f;
        if (creatureAnimator != null &&
            creatureAnimator.runtimeAnimatorController != null &&
            creatureAnimator.layerCount > 0)
        {
            _baseLayerClipInfoBuffer.Clear();
            creatureAnimator.GetCurrentAnimatorClipInfo(0, _baseLayerClipInfoBuffer);
            if (_baseLayerClipInfoBuffer.Count > 0 && _baseLayerClipInfoBuffer[0].clip != null)
            {
                _baseLayerClipName = _baseLayerClipInfoBuffer[0].clip.name;
                _baseLayerClipLength = _baseLayerClipInfoBuffer[0].clip.length;
            }
        }

        return _baseLayerClipName;
    }

    // Clip name rather than _actionKind: the modulation and the stomp detection both run on every
    // client, and the action state is owner-side only.
    private bool IsTauntClipPlaying()
    {
        return GetBaseLayerClip().IndexOf("Taunt", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// Issue #213: the two gaits Lawson asked to announce themselves — "especially audible and travel
    /// further outside when bundy is performing his sprint and his taunt animations." Since #1746 SP4
    /// this only scales the AI noise below; the audible step is vanilla's at every gait.
    ///
    /// Read off the base-layer CLIP for the same reason the taunt's own detection is: this has to be
    /// true on every client, and sprint phase (<c>_sprintPhase</c>) is owner-side state.
    /// </summary>
    private bool IsHeavyGaitFootstep()
    {
        string clip = GetBaseLayerClip();
        return clip.IndexOf("Sprint_Overhead", StringComparison.OrdinalIgnoreCase) >= 0 ||
            clip.IndexOf("Taunt", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// Issue #212/#213: a footstep's AI/mechanic noise propagation, in ONE place.
    ///
    /// This is NOT the player-audibility dial. <c>PlayAudibleNoise</c> is what other enemies and the
    /// radar react to; what a player hears is the vanilla movementAudio emitter (#1746 SP4).
    /// </summary>
    private void EmitFootstepNoise(Vector3 position)
    {
        if (RoundManager.Instance == null)
            return;

        float gait = IsHeavyGaitFootstep() ? HeavyGaitFootstepNoiseScale : 1f;
        RoundManager.Instance.PlayAudibleNoise(
            position,
            FootstepNoiseRange * gait,
            Mathf.Clamp01(FootstepNoiseLoudness * gait));
    }

    /// <summary>
    /// Issue #210: the blood take, layered under an impact that has already started.
    ///
    /// Server-authored and fanned out through its own ClientRpc so it replicates like every other
    /// Bundy cue. The DELAY is not sent — each client derives it from the same measured clip data, so
    /// there is nothing to keep in sync and a client with a different clip set still lands the layer
    /// against the impact it is actually hearing.
    /// </summary>
    private void PlayBloodLayerForImpact(BundyAudioCue impactCue, int impactClipIndex)
    {
        if (!IsServer || !BloodLayerEnabled || impactCue != BundyAudioCue.PlayerHit || impactClipIndex < 0)
            return;

        if (!BundyAudioCatalog.HasAny(BundyAudioCue.Blood))
            return;

        int bloodIndex = BundyAudioCatalog.PickIndex(BundyAudioCue.Blood);
        if (bloodIndex < 0)
            return;

        PlayBundyBloodLayerClientRpc(impactClipIndex, bloodIndex);
    }

    [ClientRpc]
    public void PlayBundyBloodLayerClientRpc(int impactClipIndex, int bloodClipIndex)
    {
        // Cause and effect, not a thicker single hit: the blood starts a beat AFTER the impact's
        // loudest point, and that point is measured per clip because across the shipped pool it
        // ranges from 0.038 s to 0.301 s. Then each blood take's own audible onset is subtracted, so
        // blood_01 (audible 15 ms in) and blood_02 (61 ms in) land in the same place relative to the
        // impact instead of 46 ms apart.
        float delay = BundyAudioCatalog.GetPlayerHitPeakSeconds(impactClipIndex)
            + BloodLayerGapSeconds
            - BundyAudioCatalog.GetBloodOnsetSeconds(bloodClipIndex);
        StartCoroutine(PlayBloodLayerAfter(Mathf.Max(0f, delay), bloodClipIndex));
    }

    private System.Collections.IEnumerator PlayBloodLayerAfter(float delay, int bloodClipIndex)
    {
        if (delay > 0f)
            yield return new WaitForSeconds(delay);

        if (isEnemyDead)
            yield break;

        AudioClip clip = BundyAudioCatalog.GetClip(BundyAudioCue.Blood, bloodClipIndex);
        if (clip == null)
            yield break;

        ResolveRuntimeReferences();
        // The same blade-anchored emitter the hit itself rode, so the two are co-located and share
        // one occlusion/absorption answer — a bleed that arrives from a different point in space
        // reads as a second event somewhere else rather than as a consequence of this one.
        AudioSource source = ResolveAudioSourceForCue(BundyAudioCue.PlayerHit);
        if (source == null)
            yield break;

        // Like the impact it rides, the blood stays off the walkie-talkies: they carry his voice only.
        source.PlayOneShot(clip, Mathf.Clamp01(BasicAttackDamageAudioVolume * BloodLayerVolumeScale));
    }

    // Every peer, once, when he dies: from KillEnemy before vanilla plays its death sound on the voice
    // source, and from Update's death branch as the backstop. A pending interrupt fade, his voice and
    // every one-shot emitter stop with him, so no line or saw transient plays on from the body.
    private bool _deathAudioStopped;

    private void StopAudioOnDeathLocal()
    {
        if (_deathAudioStopped)
            return;

        _deathAudioStopped = true;
        StopVocalInterruptFade();
        if (creatureVoice != null)
            creatureVoice.Stop();
        if (creatureSFX != null)
            creatureSFX.Stop();
        if (_chainsawContactAudioSource != null)
            _chainsawContactAudioSource.Stop();
        if (_doorAudioSource != null)
            _doorAudioSource.Stop();
    }

    private void ReleaseActivePairedFinisher(PlayerControllerB victim, string reason)
    {
        if (!_activeFinisherVictimPaired)
            return;

        PlayerControllerB pairedVictim = victim ?? _activeFinisherVictim;
        if (pairedVictim != null)
            ReleasePairedFinisher(pairedVictim, _activeFinisherEntryIndex, _activeFinisherBodyIndex, reason);

        _activeFinisherVictimPaired = false;
        _activeFinisherVictim = null;
    }

}
