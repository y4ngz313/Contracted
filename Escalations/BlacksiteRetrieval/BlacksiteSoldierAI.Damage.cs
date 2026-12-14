using GameNetcodeStuff;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        public override void HitEnemy(int force = 1, PlayerControllerB playerWhoHit = null, bool playHitSFX = false, int hitID = -1)
        {
            if (isEnemyDead)
                return;

            base.HitEnemy(force, playerWhoHit, playHitSFX, hitID);
            if (IsServerAuthority())
                ApplyDamageServer(force, playerWhoHit);
        }

        public override void SetEnemyStunned(
            bool setToStunned,
            float setToStunTime = 1f,
            PlayerControllerB setStunnedByPlayer = null)
        {
            base.SetEnemyStunned(setToStunned, setToStunTime, setStunnedByPlayer);
            if (!IsServerAuthority() || isEnemyDead || !_spawnState.Value.IsConfigured)
                return;

            BlacksiteSoldierSpawnState state = _spawnState.Value;
            state.IsStunned = setToStunned;
            state.StunEndServerTime = setToStunned
                ? GetServerTime() + Mathf.Max(0.1f, setToStunTime) * Mathf.Max(0.1f, enemyType.stunTimeMultiplier)
                : 0d;

            if (setToStunned)
            {
                Vector3 stimulus = setStunnedByPlayer != null
                    ? setStunnedByPlayer.transform.position
                    : transform.position - transform.forward * 2f;
                StampReaction(
                    ref state,
                    BlacksiteSoldierReactionKind.Stun,
                    stimulus,
                    setStunnedByPlayer != null ? setStunnedByPlayer.playerClientId : ulong.MaxValue);
            }

            _spawnState.Value = state;
            EnsureCombatController();
            _combatController.TickServer(disabled: setToStunned);
            if (setToStunned)
            {
                // A committed ride is atomic, as a transport detach already
                // leaves it (DetachFromTransportServer); the stunned-elevator-ride branch ticks it on.
                if (!HasCommittedJobTraversal) _interactionCoordinator?.Interrupt("stunned");
                if (setToStunTime >= BlacksiteDriveCarrier.QualifyingHeavyStunSeconds)
                    DropCarriedDriveServer(BlacksiteReleaseCause.Stunned, "qualifying heavy stun");
                InterruptForStimulusServer(state.StimulusPosition);
                BroadcastSquadStimulusServer(
                    BlacksiteSoldierReactionKind.Stun,
                    state.StimulusPosition,
                    this);
            }
        }

        public override void DetectNoise(
            Vector3 noisePosition,
            float noiseLoudness,
            int timesPlayedInOneSpot = 0,
            int noiseID = 0)
        {
            base.DetectNoise(noisePosition, noiseLoudness, timesPlayedInOneSpot, noiseID);
            // A squadmate's boot or rifle is not a stimulus (see _squadNoiseInFlight).
            if (_squadNoiseInFlight != null || !IsServerAuthority() || noiseLoudness <= 0.05f)
                return;

            float hearingRadius = Mathf.Lerp(6f, MaxStimulusOffset, Mathf.Clamp01(noiseLoudness));
            if (Vector3.Distance(transform.position, noisePosition) > hearingRadius)
                return;

            ReactToStimulusServer(
                BlacksiteSoldierReactionKind.Noise,
                noisePosition,
                ulong.MaxValue,
                broadcastToSquad: true);
        }

        public override void ReceiveLoudNoiseBlast(Vector3 position, float angle)
        {
            if (!IsServerAuthority() || Vector3.Distance(transform.position, position) > 60f)
                return;

            ReactToStimulusServer(
                BlacksiteSoldierReactionKind.LoudNoise,
                position,
                ulong.MaxValue,
                broadcastToSquad: true);
        }

        public override void HitFromExplosion(float distance)
        {
            base.HitFromExplosion(distance);
            if (!IsServerAuthority())
                return;

            Vector3 known = _combatController != null ? _combatController.GetCurrentAimPoint() : Vector3.zero;
            Vector3 stimulus = known != Vector3.zero
                ? known
                : transform.position - transform.forward * Mathf.Clamp(distance, 1f, MaxStimulusOffset);
            ReactToStimulusServer(
                BlacksiteSoldierReactionKind.Explosion,
                stimulus,
                ulong.MaxValue,
                broadcastToSquad: true);
        }

        public override void KillEnemy(bool destroy = false)
        {
            if (_deadHandled)
                return;

            _deadHandled = true;
            if (IsServerAuthority() && TryGetMission(out var casualtyMission)) casualtyMission.Objectives.RequestGuardBackup(this, true);
            _interactionCoordinator?.Interrupt("soldier died");
            if (IsServerAuthority())
            {
                EnsureCombatController();
                // The one combat disable of this death; nothing ticks combat after it.
                _combatController.DisableForDeath();
                UpdatePoseFlagsServer(forceInactive: true);
            }
            if (IsServerAuthority())
                DropCarriedDriveServer(BlacksiteReleaseCause.HolderLost, "carrier death");
            // The corpse leaves a real, pickable MX16A4 with the rounds he had left. Server
            // only, and a no-op when Y4NGZUpgrades is absent.
            // A baton member never has a weapon visual (TryAttachHostedWeapon skips him),
            // so his stun baton drops on every death, outside the rifle's visual gate.
            if (IsServerAuthority())
                if (UsesBaton) BlacksiteEquipmentAssets.DropServer(this);
                else if (_weaponVisual != null && _weaponVisual.HasModel) BlacksiteSoldierWeaponVisual.TrySpawnDeathDropServer(this);
            if (IsServerAuthority() && _spawnState.Value.IsConfigured && !_spawnState.Value.IsDead)
            {
                BlacksiteSoldierSpawnState state = _spawnState.Value;
                state.Health = 0;
                state.IsDead = true;
                state.IsStunned = false;
                state.StunEndServerTime = 0d;
                _spawnState.Value = state;
            }

            // Vanilla KillEnemy stops creatureVoice and then PlayOneShot(dieSFX) on it.
            // creatureVoice IS _voiceSource, and PlaySquadVoiceLocal/PlayReactionClipLocal leave
            // whatever pitch their last line used on it (0.85-1.15), so the death clip would
            // inherit a pitch that belongs to an unrelated radio line. Restore the neutral pitch
            // here so the clip vanilla is about to start sounds the same whatever the soldier last said.
            if (_voiceSource != null)
                _voiceSource.pitch = 1f;
            base.KillEnemy(destroy);
            isEnemyDead = true;
            BlacksiteMonsterTargeting.NotifySoldierUnavailable(this);
            HandleDeadState();
            if (IsServerAuthority())
            {
                // A corpse owes no decision.
                if (TryGetMission(out var deadMission)) deadMission.DecisionQueue?.Remove(NetworkObjectId);
                if (TryGetSquadDirector(out BlacksiteSquadDirector director))
                    director.ReportCasualty(this);
            }
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Soldier {_index} killed.");
        }

        /// <summary>
        /// Host: a Masked turns this soldier in place - MaskedVsSoldiers.TryConvert calls it in
        /// the frame the Masked <paramref name="maskedId"/> spawned on his spot. The ordinary death's bookkeeping
        /// (<see cref="KillEnemy"/>) without its presentation: guard backup, interaction, combat and pose flags,
        /// cargo, the baton or rifle drop (vanilla's turned player drops what he held too), ONE spawn-state write,
        /// decision queue and squad casualty - and never base.KillEnemy (the death sound) nor HandleDeadState (the
        /// Dead clip and the seeded death sound). He stays spawned and hidden until round teardown: the squad
        /// director keeps a dead member registered until despawn, the manifest and raid-duty math count
        /// casualties among registered members, and his spawn state carries the Masked link late joiners need.
        /// False on a client, for an unconfigured body, or when a death (or an earlier turn) was already handled.
        /// </summary>
        internal bool ConvertToMaskedServer(ulong maskedId)
        {
            if (!IsServerAuthority() || _deadHandled || !_spawnState.Value.IsConfigured)
                return false;

            _deadHandled = true;
            if (TryGetMission(out var casualtyMission)) casualtyMission.Objectives.RequestGuardBackup(this, true);
            _interactionCoordinator?.Interrupt("soldier converted");
            EnsureCombatController();
            _combatController.TickServer(disabled: true);
            UpdatePoseFlagsServer(forceInactive: true);
            DropCarriedDriveServer(BlacksiteReleaseCause.HolderLost, "carrier converted");
            // Exactly KillEnemy's drop: the baton always, the rifle when he carried its visual.
            if (UsesBaton) BlacksiteEquipmentAssets.DropServer(this);
            else if (_weaponVisual != null && _weaponVisual.HasModel) BlacksiteSoldierWeaponVisual.TrySpawnDeathDropServer(this);
            // One write, so every peer receives dead and converted together and none ever sees an ordinary death.
            BlacksiteSoldierSpawnState state = _spawnState.Value;
            state.Health = 0;
            state.IsDead = true;
            state.IsConverted = true;
            state.ConvertedIntoId = maskedId;
            state.IsStunned = false;
            state.StunEndServerTime = 0d;
            _spawnState.Value = state;
            // When the change callback already applied it (ApplySpawnState), this is the latch's no-op.
            ApplyConvertedState();
            // A converted member owes no decision.
            if (TryGetMission(out var deadMission)) deadMission.DecisionQueue?.Remove(NetworkObjectId);
            if (TryGetSquadDirector(out BlacksiteSquadDirector director))
                director.ReportCasualty(this);
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Soldier {_index} turned by a Masked (id {maskedId}).");
            return true;
        }

        /// <summary>
        /// Every peer, idempotent: a soldier a Masked turned leaves the world without falling - no
        /// death clip, no death sound, no corpse. Reached from <see cref="ConvertToMaskedServer"/> on the host and
        /// from the replicated spawn state (ApplySpawnState, before and instead of the ordinary death) on every
        /// client and late joiner. The lifecycle then resolves Converted, which hides the whole body (renderers,
        /// helmet light, scan node, equipment and weapon visuals) on every reapply and never restores it.
        ///
        /// <para>Vanilla EnemyAI.KillEnemy (EnemyAI.cs:2012-2057), effect by effect. Reproduced: isEnemyDead;
        /// CancelSpecialAnimationWithPlayer; agent.enabled off (the Masked spawns on his exact spot, so his agent
        /// must not push it); the scan node's collider off, inside the every-child-collider pass below. Skipped on
        /// purpose: creatureVoice.PlayOneShot(dieSFX), the death sound; every animator write - the stun bools, the
        /// "KillEnemy" trigger and "Dead" - the fall; and SubtractFromPowerLevel, which is private and, for the
        /// soldier type's PowerLevel 0, only latches removedPowerLevel, as EnemyAI.OnDestroy does at teardown.
        /// The destroy branch never applies (the soldier type cannot be destroyed).</para>
        ///
        /// <para>HandleDeadState likewise: its navigator seat, every child collider off and the cosmetic weapon
        /// destroyed; not DeadHash and not its seeded death sound. HandleDeadState itself refuses a converted
        /// soldier.</para>
        /// </summary>
        internal void ApplyConvertedState()
        {
            if (_convertedApplied)
                return;

            _convertedApplied = true;
            _deadHandled = true;
            // No line continues from a hidden body; the pitch goes back to neutral, as KillEnemy leaves it.
            if (_voiceSource != null)
            {
                _voiceSource.Stop();
                _voiceSource.pitch = 1f;
            }
            isEnemyDead = true;
            // Hidden is not stopped: the rig must not evaluate clips or their animation events after a turn.
            if (_animator != null)
                _animator.enabled = false;
            CancelSpecialAnimationWithPlayer();
            if (agent != null)
                agent.enabled = false;
            BlacksiteMonsterTargeting.NotifySoldierUnavailable(this);
            Navigator.BeginSeat("converted");
            foreach (Collider collider in GetComponentsInChildren<Collider>(true))
            {
                if (collider != null)
                    collider.enabled = false;
            }
            _weaponVisual?.Destroy();
            ApplyLifecyclePresentation("converted");
            // Every peer, late joiners included - the Masked wears his body, from the replicated link.
            if (ConvertedIntoId != 0)
                MaskedSoldierLook.Request(this, ConvertedIntoId);
        }

        private void ApplyDamageServer(int force, PlayerControllerB attacker)
        {
            if (!_spawnState.Value.IsConfigured || _spawnState.Value.IsDead)
                return;

            BlacksiteSoldierSpawnState state = _spawnState.Value;
            int previousHealth = state.Health;
            // The damage clock the behaviour loop reads. Stamped where the hit is applied
            // rather than where it is reported, so it is live on the same frame the member is bitten
            // and cannot be lost to a squad-memory round trip.
            if (force > 0) _lastDamageTakenAt = Time.time;
            if (force > 0) ArmCargoThreatServer(Time.time, "direct damage; freeing hands for defence");
            if (force > 0 && TryGetMission(out var damageMission)) damageMission.Objectives.RequestGuardBackup(this, false);
            state.Health = Mathf.Max(0, state.Health - Mathf.Max(1, force));
            var nativeShot = BlacksiteNativeShotgun.Current;
            if (nativeShot != null)
            {
                NotifyAttackedByEnemy(nativeShot.Enemy);
                BlacksiteDiagnostics.Log("NativeShot", $"shot={nativeShot.Id}, enemy={nativeShot.Enemy.GetInstanceID()}, member={MemberIndex}, hp={previousHealth}->{state.Health}, force={force}, source=native-shotgun.");
            }
            state.IsDead = state.Health <= 0;
            if (state.IsDead)
            {
                state.IsStunned = false;
                state.StunEndServerTime = 0d;
            }

            Vector3 known = attacker == null && _combatController != null ? _combatController.GetCurrentAimPoint() : Vector3.zero;
            Vector3 stimulus = attacker != null
                ? attacker.transform.position
                : (known != Vector3.zero
                    ? known
                    : transform.position - transform.forward * 2f);
            StampReaction(
                ref state,
                BlacksiteSoldierReactionKind.DirectDamage,
                stimulus,
                attacker != null ? attacker.playerClientId : ulong.MaxValue);
            _spawnState.Value = state;

            if (attacker != null && CanConsiderPlayer(attacker))
            {
                // Being shot is a first-hand sense: he knows exactly who hit him even without a
                // clean line of sight back. The attacker's row is Heard where he stands;
                // the perception pass's eyes make it Saw.
                NoteHeardServer(attacker.NetworkObjectId, attacker, BlacksiteWorldClass.Player,
                    attacker.transform.position, !attacker.isInsideFactory);
                EnsureCombatController();
                _combatController.NotifyImmediateAttacker(attacker);
            }

            if (attacker != null && !IsPlayerCombatEligible(attacker)) return;
            InterruptForStimulusServer(state.StimulusPosition);
            BroadcastSquadStimulusServer(
                BlacksiteSoldierReactionKind.DirectDamage,
                state.StimulusPosition,
                this);
        }

        private void ReactToStimulusServer(
            BlacksiteSoldierReactionKind reaction,
            Vector3 stimulusPosition,
            ulong attackerClientId,
            bool broadcastToSquad)
        {
            if (!IsServerAuthority()
                || !_spawnState.Value.IsConfigured
                || _spawnState.Value.IsDead
                || isEnemyDead)
            {
                return;
            }

            Vector3 boundedPosition = ClampStimulusPosition(stimulusPosition);
            if (!_reactionCooldown.TryAccept((int)reaction, 0, Time.time, reaction == BlacksiteSoldierReactionKind.Noise ? 1.5f : StimulusDebounceSeconds))
            {
                return;
            }

            _lastStimulusKind = reaction;
            _lastStimulusTime = Time.time;

            BlacksiteSoldierSpawnState state = _spawnState.Value;
            StampReaction(ref state, reaction, boundedPosition, attackerClientId);
            _spawnState.Value = state;
            if (BlacksiteDiagnostics.Enabled)
            {
                BlacksiteDiagnostics.Log(
                    "Reaction",
                    $"member={_index}, role={_tacticalRole}, reaction={reaction}, sequence={state.ReactionSequence}, point={state.StimulusPosition}, attacker={attackerClientId}.");
            }
            // Hearing a sound updates awareness; it must not abort a doorway or elevator ride.
            if (reaction != BlacksiteSoldierReactionKind.Noise)
                InterruptForStimulusServer(state.StimulusPosition);

            if (broadcastToSquad)
                BroadcastSquadStimulusServer(reaction, state.StimulusPosition, this);
        }

        private void StampReaction(
            ref BlacksiteSoldierSpawnState state,
            BlacksiteSoldierReactionKind reaction,
            Vector3 stimulusPosition,
            ulong attackerClientId)
        {
            state.ReactionValue = (byte)reaction;
            unchecked
            {
                state.ReactionSequence++;
            }
            state.StimulusPosition = ClampStimulusPosition(stimulusPosition);
            state.LastAttackerClientId = attackerClientId;
        }

        private Vector3 ClampStimulusPosition(Vector3 stimulusPosition)
        {
            Vector3 offset = stimulusPosition - transform.position;
            if (offset.sqrMagnitude > MaxStimulusOffset * MaxStimulusOffset)
                offset = offset.normalized * MaxStimulusOffset;
            return transform.position + offset;
        }

        private void InterruptForStimulusServer(Vector3 stimulusPosition)
        {
            if (!IsServerAuthority() || isEnemyDead)
                return;

            if (_interactionCoordinator != null && _interactionCoordinator.IsCommittedTraversal) return;
            _interactionCoordinator?.Interrupt("damage or forced reaction");

            Vector3 investigationPoint = ResolveNavMeshPosition(stimulusPosition, 6f);
            Navigator.PauseForStimulus();
            RequestDecision(BlacksiteDecisionCause.Stimulus);
            // The brief hold is enough to sell the reaction; wiping the path here would make a
            // whole squad stutter every time a player walked past.
            FacePoint(investigationPoint);
        }

        private void BroadcastSquadStimulusServer(
            BlacksiteSoldierReactionKind reaction,
            Vector3 stimulusPosition,
            BlacksiteSoldierAI source)
        {
            if (IsServerAuthority()
                && _spawnState.Value.IsConfigured
                && TryGetSquadDirector(out BlacksiteSquadDirector director))
                director.ReportStimulus(source ?? this, reaction, stimulusPosition);
        }

        internal void ReceiveSquadStimulusFromDirector(
            BlacksiteSoldierReactionKind sourceReaction,
            Vector3 stimulusPosition)
        {
            BlacksiteSoldierReactionKind reaction = sourceReaction == BlacksiteSoldierReactionKind.Explosion
                || sourceReaction == BlacksiteSoldierReactionKind.LoudNoise
                    ? sourceReaction
                    : BlacksiteSoldierReactionKind.Noise;
            ReactToStimulusServer(
                reaction,
                stimulusPosition,
                ulong.MaxValue,
                broadcastToSquad: false);
        }

        private void RefreshStunStateServer()
        {
            if (!_spawnState.Value.IsConfigured
                || !_spawnState.Value.IsStunned
                || stunnedIndefinitely > 0
                || GetServerTime() < _spawnState.Value.StunEndServerTime)
            {
                return;
            }

            BlacksiteSoldierSpawnState state = _spawnState.Value;
            state.IsStunned = false;
            state.StunEndServerTime = 0d;
            _spawnState.Value = state;
            // The stun's end ends its dwell and is an Outcome for planner and brain.
            _navigator?.EndDwell();
            RequestDecision(BlacksiteDecisionCause.Outcome);
        }

        private void HandleDeadState()
        {
            // A converted soldier never falls - no Dead clip, no death sound. ApplyConvertedState
            // owns his one-time work, so this path refuses him whatever reaches it.
            if (_deadStateApplied || IsConverted)
                return;

            _deadStateApplied = true;
            // A corpse is seated; nothing moves it but the death handler below.
            Navigator.BeginSeat("dead");
            // Vanilla EnemyAI.KillEnemy stops creatureVoice and then PlayOneShot(dieSFX)
            // unconditionally. RefreshDeathSfx assigns the SAME seeded
            // clip this block would have chosen, and creatureVoice IS _voiceSource, so vanilla plays
            // it through the same source: the reaction below would be a second, layered copy of the
            // clip vanilla just started. Play it only when vanilla could not.
            if (dieSFX == null || creatureVoice == null)
            {
                AudioClip[] deathClips = ContractAssetLoader.BlacksiteDeathReactionClips;
                if (deathClips != null && deathClips.Length > 0)
                {
                    int deathIndex = (int)((uint)_animationSeed % (uint)deathClips.Length);
                    PlayReactionClipLocal(deathClips[deathIndex], 0.72f, 1f);
                }
            }
            TrySetBool(DeadHash, true);
            foreach (Collider collider in GetComponentsInChildren<Collider>(true))
            {
                if (collider != null)
                    collider.enabled = false;
            }
            // The cosmetic weapon goes in the same frame the corpse settles, on every peer.
            // The server's drop (if any) already spawned the real item; a client that somehow has no
            // hosted weapon simply has nothing to destroy.
            _weaponVisual?.Destroy();
            // The one-time corpse work above, then the applier owns lights, capsules and
            // body presence for the Dead state; nothing here fights it on later frames.
            ApplyLifecyclePresentation("dead");
        }

        // How long this peer's animator holds Dead before its corpse may settle - longer than any
        // transition into a death state, so the state it then reports is the one Dead led to.
        private const float CorpseSettleMinimumSeconds = .5f;

        /// <summary>
        /// This peer's ordinary corpse needs nothing more from the frame, so UpdateSpawned runs only
        /// vanilla's Update and the capture pose for it. It settles once, on THIS peer and only after: the death
        /// setup ran here (HandleDeadState, a late joiner's from the replicated spawn state), the host's one-time
        /// release ran, the animator has held Dead for <see cref="CorpseSettleMinimumSeconds"/> and played the
        /// state it reached to its end, the aim and carry layers and the spine pitch have faded to rest, the hands
        /// hold no carry clip and the weapon source is silent. Until then every step runs in full, so the death
        /// clip gets its parameter writes, the baton crossfade, the layer fade and the lifecycle applier. A
        /// converted soldier never settles (the conversion path owns him), and a corpse whose lifecycle leaves Dead (consumed)
        /// takes the full pass again.
        /// </summary>
        private bool IsSettledCorpse()
        {
            if (!_deadStateApplied)
                return false;
            // NEW-14c: a converted soldier's body is hidden and replaced by a Masked; once server
            // release has run, settle it instead of running the full invisible update loop all round.
            if (IsConverted)
                return !IsServerAuthority() || _deadServerReleased;
            if (EffectiveLifecycle != BlacksiteLifecycleState.Dead)
                return false;
            if (_corpseSettled)
                return true;
            if (IsServerAuthority() && !_deadServerReleased)
                return false;
            if (_animator == null || !_animator.isActiveAndEnabled || !_animator.isInitialized
                || !HasParameter(DeadHash, AnimatorControllerParameterType.Bool) || !_animator.GetBool(DeadHash))
            {
                _corpseDeadSince = -1f;
                return false;
            }
            float now = Time.time;
            if (_corpseDeadSince < 0f)
                _corpseDeadSince = now;
            if (now - _corpseDeadSince < CorpseSettleMinimumSeconds
                || _animator.IsInTransition(0)
                || _animator.GetCurrentAnimatorStateInfo(0).normalizedTime < 1f
                || CarryClipHeld
                || (_aimPose != null && (_aimPose.LayerWeight > .001f || _aimPose.CarryLayerWeight > .001f
                    || Mathf.Abs(_aimPose.PitchDegrees) >= .01f))
                || (_audioSource != null && _audioSource.isPlaying))
                return false;
            _corpseSettled = true;
            return true;
        }
    }
}
