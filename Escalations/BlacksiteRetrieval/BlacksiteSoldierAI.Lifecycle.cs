using System;
using System.Collections.Generic;
using UnityEngine;

using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        internal void ApplyRigBinding(BlacksiteSoldierRigBinding binding)
        {
            using var timing = new MoonContractTimingScope("Soldier.Rig.ApplyBinding");
            if (binding == null || !binding.IsValid)
                return;

            long copyStart = MoonContractTimingScope.Timestamp();
            _strollRawMoveX = _strollRawMoveZ = 0f;
            _restStanceController = null;
            _strollCapability = BlacksiteStrollCapability.None;
            _rigBinding = binding;
            _animator = binding.Animator;
            if (IsConverted)
                _animator.enabled = false;
            InvalidateAnimatorParameterCache();
            _audioSource = binding.WeaponSource;
            _voiceSource = binding.VoiceSource;
            _footstepSource = binding.FootstepSource;
            _headAnchor = binding.Head;
            _muzzleAnchor = binding.Muzzle;
            _driveCarryAnchor = binding.CarryAnchor;
            _magazineVisual = binding.Magazine;
            _helmetLight = binding.HelmetLight;
            if (_helmetLight != null && _helmetLightBaseSource != _helmetLight)
            {
                // Capture once per light instance, before any power scaling has touched it; a
                // re-bind to the same light must not read back an already halved value.
                _helmetLightBaseSource = _helmetLight;
                _helmetLightBaseIntensity = _helmetLight.intensity;
                _helmetLightBaseShadows = _helmetLight.shadows;
                _helmetLightShadowsForcedOff = false;
                _helmetLight.range *= BlacksiteHelmetLightPolicy.RangeMultiplier;
                _helmetLight.spotAngle = Mathf.Min(100f, _helmetLight.spotAngle * 1.2f);
            }
            _muzzleLight = binding.MuzzleLight;
            _muzzleFlashRenderer = binding.MuzzleFlash;
            _footstepLowPass = _footstepSource != null
                ? _footstepSource.GetComponent<AudioLowPassFilter>()
                : null;
            creatureAnimator = _animator;
            creatureSFX = _audioSource;
            creatureVoice = _voiceSource;
            _attachmentsResolved = true;
            MoonContractTimingScope.Record("Soldier.Rig.CopyBinding", copyStart);

            // Routed after the plain ref copy so the timing parents stay disjoint; it only reads
            // _audioSource and MemberIndex and writes the weapon propagation driver.
            ConfigureWeaponAudio();

            // The body the presentation LOD asks "is it seen"; the list is the one
            // Resolve already collected under the same root, not a second walk.
            long lodStart = MoonContractTimingScope.Timestamp();
            _lodRenderers = binding.VisualRenderers;
            MoonContractTimingScope.Record("Soldier.Rig.LodRenderers", lodStart);

            // The hosted MX16A4 is built on every peer from local data the moment the rig is
            // known, and it re-seats the muzzle anchor onto the model's real barrel - so this has to
            // run before the muzzle light and flash renderer are parented to that anchor.
            //
            // A corpse never gets one. HandleDeadState destroys the model exactly once (it is latched
            // behind _deadStateApplied), so a rig that binds late - a late-joiner, or a retry that
            // lands after death - would arm a body that nothing will ever disarm.
            using (new MoonContractTimingScope("Soldier.Rig.HostedWeapon"))
                TryAttachHostedWeapon();
        }

        /// <summary>
        /// Gives the hosted MX16A4 a chance to attach. Called on every rig bind, on every
        /// runtime-component pass, and from <see cref="Update"/> until the visual settles, because
        /// the first attempt can legitimately miss - the bridge throttles its type lookup to one
        /// every couple of seconds, and a whole squad binds in the same frame. The visual latches
        /// itself once the answer is definitive, so this stops costing anything the moment the weapon
        /// is on or the pack is established as absent.
        ///
        /// Nothing is built before the replicated equipment says what this member
        /// carries: the host's rig binds inside SpawnEnemyGameObject, one call before
        /// InitializeServer writes the state, and a baton raider (five of six) must not get a
        /// hosted rifle there. A rifle guard gets its rifle from <see cref="BindEquipment"/> on the same frame.
        /// </summary>
        private void TryAttachHostedWeapon()
        {
            if (_rigBinding == null || !_rigBinding.IsValid)
                return;
            if (isEnemyDead || _deadHandled || !_spawnState.Value.IsConfigured || UsesBaton)
                return;
            if (_weaponVisual != null && _weaponVisual.HasModel)
                return;
            if (Time.time < _nextHostedWeaponAttachTime)
                return;
            _nextHostedWeaponAttachTime = Time.time + RigBindRetryInterval;
            using var timing = new MoonContractTimingScope("Soldier.Equipment.AttachHostedWeapon");

            _weaponVisual = _weaponVisual ?? new BlacksiteSoldierWeaponVisual(this);
            _weaponVisual.TryAttach(_rigBinding);
        }

        private void OnSpawnStateChanged(BlacksiteSoldierSpawnState previous, BlacksiteSoldierSpawnState current)
        {
            ApplySpawnState(current, current.ReactionSequence != previous.ReactionSequence);
        }

        private void OnWeaponStateChanged(BlacksiteWeaponSnapshot previous, BlacksiteWeaponSnapshot current)
        {
            // Live transitions already carry reliable presentation RPCs. Replicated
            // state is applied here only where it must immediately suppress effects;
            // OnNetworkSpawn applies the full snapshot for late joiners.
            if (previous.State != current.State && current.State == BlacksiteWeaponState.Disabled)
                ApplyWeaponStateVisual(current);
        }

        private void OnPoseFlagsChanged(byte previous, byte current)
        {
            if (!IsServerAuthority())
                isOutside = (current & OutsidePoseFlag) != 0;
            ApplyBoardedVisualState((current & BoardedPoseFlag) != 0);
        }

        // The local immediate apply the boarding completion, the pose-flag subscription and the
        // un-board path use so the host frame is never one behind its own decision. Every state
        // decision itself belongs to ApplyLifecyclePresentation.
        private void ApplyBoardedVisualState(bool boarded)
        {
            _boardedVisualsApplied = boarded;
            if (IsServerAuthority())
            {
                bool held = boarded && !isEnemyDead;
                Navigator.SetPassengerHold(held);
                if (TryGetMission(out var mission) && mission.Objectives.Ship != null)
                {
                    // The reserved seat. The board crossing walks the deck to this same
                    // seat (BlacksiteNavigator.TryBeginShipCrossing), so the write finds the body on it; SeatPassengerServer is idempotent.
                    if (held) mission.Objectives.Ship.SeatPassengerServer(NetworkObjectId, this, mission.Objectives.Ship.BoardingSlot(this));
                    else mission.Objectives.Ship.ReleasePassengerServer(NetworkObjectId);
                }
            }
            ApplyLifecyclePresentation(boarded ? "boarded" : "un-boarded");
        }

        private BlacksiteLifecycleState _lifecycle = BlacksiteLifecycleState.Active;
        private bool _lifecycleApplied;
        private int _lifecycleHierarchy = -1, _lifecycleWalks;
        private const string LifecycleFrameReason = "frame";
        private readonly Dictionary<Renderer, bool> _lifecycleRenderers = new Dictionary<Renderer, bool>();
        private readonly Dictionary<Collider, bool> _lifecycleColliders = new Dictionary<Collider, bool>();

        // The single presentation writer. It runs last in the frame's presentation pass,
        // so a late weapon attach, vanilla's own mesh toggle and the equipment writer cannot undo
        // it, and it is idempotent - re-applying the same state changes nothing.
        /// <summary>
        /// The reason a lifecycle TRANSITION is logged with has to describe the transition,
        /// not whichever of the nine callers happened to observe it. Any of the nine call sites
        /// can win the `changed` branch: on a monster kill the kill path flips the boarded pose
        /// flag first, so ApplyBoardedVisualState(false) reaches the applier before the intended
        /// "dead" call and the log would read `from=Captured, to=Dead, reason=un-boarded` - a label
        /// that misleads anyone reading the log for why a soldier died.
        ///
        /// The state owner is this object's own flags, so the cause is derived from them rather than
        /// plumbed through every caller. A caller whose label already explains the state it is
        /// reporting keeps that label untouched (the "dead", "consumed" and "monster capture" sites
        /// all do), so this only ever replaces a PRESENTATION label that cannot explain a terminal
        /// state - "boarded", "un-boarded", "frame" and "network spawn".
        /// </summary>
        private string DescribeLifecycleTransition(BlacksiteLifecycleState state, string reason)
        {
            switch (state)
            {
                case BlacksiteLifecycleState.Consumed:
                    return "consumed";
                case BlacksiteLifecycleState.Converted:
                    return "masked conversion";
                case BlacksiteLifecycleState.Dead:
                    // A body the monster still holds, or one it had hold of when the kill landed, is
                    // a monster kill; anything else is a plain death and keeps the generic label.
                    return _monsterCaptured ? "monster kill" : "dead";
                case BlacksiteLifecycleState.Captured:
                    return "monster capture";
                default:
                    return reason;
            }
        }

        private void ApplyLifecyclePresentation(string reason)
        {
            BlacksiteLifecycleState state = EffectiveLifecycle;
            bool changed = !_lifecycleApplied || state != _lifecycle;
            if (changed)
            {
                if (_lifecycleApplied)
                    BlacksiteDiagnostics.Log("Lifecycle", $"member={MemberIndex}, from={_lifecycle}, to={state}, reason={DescribeLifecycleTransition(state, reason)}");
                _lifecycle = state;
                _lifecycleApplied = true;
            }

            bool hidden = BlacksiteLifecycle.Hides(state);
            // Walking the hierarchy is the only allocating work here, and a hidden actor is
            // otherwise inert, so it is done on a transition, on an explicit apply, and when the
            // hierarchy itself changed - which is exactly the late attach a rig bind or a hosted
            // weapon makes. An unchanged hidden frame does the direct writes below and nothing else.
            if (hidden)
            {
                if (changed || !string.Equals(reason, LifecycleFrameReason, StringComparison.Ordinal)
                    || transform.hierarchyCount != _lifecycleHierarchy)
                    CaptureAndHide();
            }
            else if (_lifecycleRenderers.Count > 0 || _lifecycleColliders.Count > 0)
                ReleaseLifecycleSnapshot(BlacksiteLifecycle.Restores(state));

            if (!BlacksiteLifecycle.HasLight(state))
            {
                if (_helmetLight != null)
                    _helmetLight.enabled = false;
                if (_muzzleLight != null)
                    _muzzleLight.intensity = 0f;
                if (_muzzleFlashRenderer != null)
                    _muzzleFlashRenderer.enabled = false;
            }
            if (hidden)
            {
                if (_weaponVisual != null && _weaponVisual.Model != null)
                    _weaponVisual.Model.SetActive(false);
                _batonEffects?.Power(false, false);
            }
            if (_batonModel != null)
                _batonModel.SetActive(!hidden && !isEnemyDead && !ReplicatedDead);
            if (_batonHolster != null)
                _batonHolster.SetActive(!hidden);
            if (_rigBinding != null && _rigBinding.HitCapsule != null)
                _rigBinding.HitCapsule.enabled = BlacksiteLifecycle.HasHitPresence(state);
            if (_scanNode != null)
                _scanNode.gameObject.SetActive(!hidden);
            SetBodyCollision(true, state.ToString());
        }

        // The snapshot is the intent each renderer carried when it went out of the world, re-read
        // every hidden frame so a renderer that attaches later is captured with the state its own
        // writer just gave it. Renderers under the weapon root are excluded: the rifle branch owns
        // their baseline and restores it itself, and recording the off state it writes while hidden
        // would overwrite that baseline with the hiding.
        private void CaptureAndHide()
        {
            using var timing = new MoonContractTimingScope("Soldier.CaptureAndHide");
            _lifecycleHierarchy = transform.hierarchyCount;
            _lifecycleWalks++;
            Transform weaponRoot = _rigBinding != null ? _rigBinding.WeaponRoot : null;
            foreach (Renderer renderer in GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null) continue;
                if (weaponRoot != null && renderer.transform.IsChildOf(weaponRoot)) { renderer.enabled = false; continue; }
                if (!_lifecycleRenderers.ContainsKey(renderer)) _lifecycleRenderers[renderer] = renderer.enabled;
                renderer.enabled = false;
            }
            foreach (Collider collider in GetComponentsInChildren<Collider>(true))
            {
                if (collider == null || BlacksiteBodyCollision.IsBody(collider)) continue;
                if (!_lifecycleColliders.ContainsKey(collider)) _lifecycleColliders[collider] = collider.enabled;
                collider.enabled = false;
            }
        }

        private void ReleaseLifecycleSnapshot(bool restore)
        {
            if (restore)
            {
                foreach (var entry in _lifecycleRenderers)
                    if (entry.Key != null) entry.Key.enabled = entry.Value;
                foreach (var entry in _lifecycleColliders)
                    if (entry.Key != null) entry.Key.enabled = entry.Value;
            }
            _lifecycleRenderers.Clear();
            _lifecycleColliders.Clear();
            _lifecycleHierarchy = -1;
        }

        private CapsuleCollider _bodyCollider;

        // The only writer for the solid torso capsule. A boarded, dead, captured or
        // consumed actor has no body presence; every other state does, including the hand-driven
        // ship passage and rappel (a player standing in the landing spot is pushed out by its own
        // CharacterController.Move, never by a position write). The lifecycle applier drives it
        // and reports the resolved state as the reason.
        internal void SetBodyCollision(bool active, string reason)
        {
            if (_bodyCollider == null)
            {
                _bodyCollider = EnemyBodyCollision.Ensure(gameObject, BlacksiteBodyCollision.ObjectName,
                    BlacksiteBodyCollision.Radius, BlacksiteBodyCollision.Height, BlacksiteBodyCollision.CenterY, kinematic: false);
                BlacksiteBodyCollision.AttachMarker(_bodyCollider);
            }
            if (_bodyCollider == null)
                return;

            bool wanted = active && BlacksiteLifecycle.HasBodyPresence(EffectiveLifecycle);
            if (_bodyCollider.enabled == wanted)
                return;

            _bodyCollider.enabled = wanted;
            BlacksiteDiagnostics.Log("BodyCollision", $"member={MemberIndex}, active={wanted}, reason={reason}");
        }

        private void ApplyWeaponStateVisual(BlacksiteWeaponSnapshot state)
        {
            if (UsesBaton || HasOccupiedCargoHands || _climbingPose) return;
            switch (state.State)
            {
                case BlacksiteWeaponState.FiringBurst:
                    TryTrigger(FireHash);
                    break;
                case BlacksiteWeaponState.Reloading:
                    TryTrigger(ReloadHash);
                    break;
                case BlacksiteWeaponState.Disabled:
                    if (_muzzleLight != null)
                        _muzzleLight.intensity = 0f;
                    if (_muzzleFlashRenderer != null)
                        _muzzleFlashRenderer.enabled = false;
                    break;
            }
        }

        private void ApplySpawnState(BlacksiteSoldierSpawnState state, bool applyReaction)
        {
            if (!state.IsConfigured)
                return;

            bool identityChanged = !_initialized
                || _index != state.MemberIndex
                || _animationSeed != state.AnimationSeed;

            _initialized = true;
            _index = state.MemberIndex;
            _tacticalRole = state.TacticalRole;
            _animationSeed = state.AnimationSeed;
            RefreshDeathSfx();
            _movementAcceleration = BlacksiteRetrievalTuning.GetMovementAcceleration(_animationSeed);
            _animationPhaseOffset = BlacksiteRetrievalTuning.GetAnimationPhase(_animationSeed);
            enemyHP = Mathf.Max(0, state.Health);
            gameObject.name = $"BlacksiteRetrieval_{_tacticalRole}_{_index + 1}";

            Navigator.ApplySpawnMovement();

            if (_scanNode != null)
                _scanNode.subText = GetScanSubText();

            // A reaction during a Masked's hold must not move AnimationPhase; UpdateAnimation rewrites all three every frame once it ends.
            if (!HeldStill)
            {
                TrySetInteger(IdentitySeedHash, _animationSeed & int.MaxValue);
                TrySetFloat(AnimationPhaseHash, _animationPhaseOffset);
                TrySetInteger(DeathVariantHash, (int)((uint)_animationSeed % 4u));
            }
            ApplyReplicatedStun(state);

            if (identityChanged && _animator != null)
            {
                _animatorKickstarted = false;
                KickstartAnimator();
            }
            if (identityChanged)
            {
                // The equipment bind belongs to the frame the equipment becomes known -
                // InitializeServer on the host, the state's arrival on a client or late-joiner -
                // not to the first Update.
                BindEquipment();
                _diagnosticOrderInitialized = false;
                if (BlacksiteDiagnostics.Enabled)
                {
                    BlacksiteDiagnostics.Log(
                        "Member",
                        $"identity index={_index}, role={_tacticalRole}, slot={state.FormationSlot}, seed={_animationSeed}, health={enemyHP}, network={NetworkObjectId}.");
                }
            }

            if (applyReaction && state.ReactionSequence != _lastAppliedReactionSequence)
                ApplyReactionVisual(state);
            _lastAppliedReactionSequence = state.ReactionSequence;

            // A converted state is applied before and instead of the ordinary death, so no
            // peer - a late joiner included, whose first state already says IsDead - ever plays the death
            // path for a soldier a Masked turned. KillEnemy's own _deadHandled latch keeps any later vanilla
            // kill a no-op; a soldier who died of anything else still dies the ordinary way.
            if (state.IsConverted)
            {
                if (!_convertedApplied) ApplyConvertedState();
            }
            else if (state.IsDead && !_deadHandled)
                KillEnemy(destroy: false);
        }

        private void ApplyReplicatedStun(BlacksiteSoldierSpawnState state)
        {
            if (!state.IsStunned)
            {
                if (stunNormalizedTimer > 0f)
                    base.SetEnemyStunned(false);
                return;
            }

            float remaining = Mathf.Max(0.05f, (float)(state.StunEndServerTime - GetServerTime()));
            base.SetEnemyStunned(true, remaining);
            stunNormalizedTimer = Mathf.Max(stunNormalizedTimer, remaining);
        }

        private void ApplyReactionVisual(BlacksiteSoldierSpawnState state)
        {
            switch (state.Reaction)
            {
                case BlacksiteSoldierReactionKind.DirectDamage:
                case BlacksiteSoldierReactionKind.Explosion:
                case BlacksiteSoldierReactionKind.Stun:
                    if (UsesBaton)
                    {
                        if (!HeldStill) { _batonHitUntil = Time.time + .45f; _batonHitSequence++; } // The held victim stands rigid, no flinch.
                        if (IsServerAuthority() && BlacksiteBatonPolicy.DamageRequiresStow(state.Reaction == BlacksiteSoldierReactionKind.Stun, HandsUnavailable)) SetBatonPhase(BlacksiteBatonPhase.Stowed);
                    }
                    else PresentRifleHit(state.Reaction == BlacksiteSoldierReactionKind.Stun, Time.time);
                    break;
            }

            if (state.Reaction != BlacksiteSoldierReactionKind.DirectDamage)
                return;

            if (Time.time < _nextHitReactionAt)
                return;
            AudioClip[] clips = ContractAssetLoader.BlacksiteHitReactionClips;
            if (clips == null || clips.Length == 0)
                return;
            int index = (int)(((uint)_animationSeed + state.ReactionSequence) % (uint)clips.Length);
            _nextHitReactionAt = Time.time + HitReactionCooldownSeconds;
            PlayReactionClipLocal(clips[index], 0.62f, 1f);
        }

        private double GetServerTime()
        {
            return NetworkManager != null && NetworkManager.IsListening
                ? NetworkManager.ServerTime.Time
                : Time.timeAsDouble;
        }

        private void EnsureBehaviourStates()
        {
            if (enemyBehaviourStates != null && enemyBehaviourStates.Length >= 4)
                return;

            enemyBehaviourStates = new[]
            {
                new EnemyBehaviourState { name = "Deploying", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Moving", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Contact", IsAnimTrigger = true, parameterString = FireParameter },
                new EnemyBehaviourState { name = "Dead", IsAnimTrigger = false, parameterString = DeadParameter, boolValue = true },
            };
        }

        private void EnsureHitDetectionWired()
        {
            EnemyAICollisionDetect existingDetect = GetComponentInChildren<EnemyAICollisionDetect>(true);
            if (existingDetect != null)
            {
                existingDetect.mainScript = this;
                existingDetect.canCollideWithEnemies = true;
                existingDetect.onlyCollideWhenGrounded = false;
                TrySetEnemyTag(existingDetect.gameObject);
                return;
            }
            if (!_rigFailureLogged)
            {
                _rigFailureLogged = true;
                ContractsBootstrap.Log?.LogError(
                    $"[MoonContracts.Blacksite] Soldier {_index} has no authored EnemyAICollisionDetect on its hit capsule.");
            }
        }

        private static void TrySetEnemyTag(GameObject target)
        {
            if (target == null)
                return;

            try
            {
                target.tag = "Enemy";
            }
            catch (UnityException e)
            {
                if (LogGate.Once("Contracted.Blacksite.enemyTag"))
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Tag 'Enemy' was not found; leaving '{target.name}' tag unchanged; check the game defines an 'Enemy' tag; later failures this round are not logged. {e.Message}");
            }
        }

        private void DisableImportedSceneComponents()
        {
            _sceneComponentsDisabled = true;
            foreach (Camera camera in GetComponentsInChildren<Camera>(true))
            {
                if (camera == null)
                    continue;
                camera.enabled = false;
                camera.gameObject.SetActive(false);
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Disabled imported soldier camera '{camera.name}' to keep the player view active.");
            }

            foreach (AudioListener listener in GetComponentsInChildren<AudioListener>(true))
            {
                if (listener == null)
                    continue;
                listener.enabled = false;
                listener.gameObject.SetActive(false);
            }

            foreach (Light light in GetComponentsInChildren<Light>(true))
            {
                if (light == null
                    || light == _muzzleLight
                    || light == _helmetLight
                    || string.Equals(light.name, BlacksiteSoldierRigBinding.MuzzleLightName, StringComparison.Ordinal)
                    || string.Equals(light.name, BlacksiteSoldierRigBinding.HelmetLightName, StringComparison.Ordinal))
                    continue;
                light.enabled = false;
                light.gameObject.SetActive(false);
            }
        }
    }
}
