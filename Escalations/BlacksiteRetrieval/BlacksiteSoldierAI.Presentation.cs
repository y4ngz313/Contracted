using System;
using GameNetcodeStuff;
using UnityEngine;

using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Experience.Scan;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        private void UpdatePoseFlagsServer(bool forceInactive)
        {
            if (!IsServerAuthority())
                return;

            bool traversalActive = !isEnemyDead && !_spawnState.Value.IsDead && !_boardedShip && !_monsterCaptured;
            _ropeDirection.Value = (byte)(traversalActive && Navigator.IsRappelling ? (Navigator.IsAscendingRope ? 2 : 1) : 0);
            bool dead = forceInactive || isEnemyDead || _spawnState.Value.IsDead;
            bool stunned = _spawnState.Value.IsStunned || stunNormalizedTimer > 0f;
            bool aiming = !dead && !stunned && !HasOccupiedCargoHands && !_climbingPose && _combatController != null
                && ((_watchingMonster && _monsterReaction != null) || (WeaponSnapshot.State != BlacksiteWeaponState.Disabled && _combatController.HasCombatIntent));
            bool crouchEligible = _tacticalRole == BlacksiteSoldierTacticalRole.Support
                || _tacticalRole == BlacksiteSoldierTacticalRole.RearGuard;
            float planarSpeed = GetServerPlanarSpeed();
            bool crouched = _serverCrouched;

            if (dead || stunned || !crouchEligible)
            {
                crouched = false;
            }
            else if (crouched)
            {
                if (planarSpeed > CrouchExitSpeedThreshold)
                {
                    if (float.IsNegativeInfinity(_crouchFastMoveStartedAt))
                        _crouchFastMoveStartedAt = Time.time;
                }
                else
                {
                    _crouchFastMoveStartedAt = float.NegativeInfinity;
                }

                bool minimumHoldComplete = Time.time - _crouchEnteredAt >= CrouchMinimumHoldSeconds;
                bool fastMoveSustained = !float.IsNegativeInfinity(_crouchFastMoveStartedAt)
                    && Time.time - _crouchFastMoveStartedAt >= CrouchFastMoveExitDelaySeconds;
                if (minimumHoldComplete && (!aiming || fastMoveSustained))
                    crouched = false;
            }
            else
            {
                _crouchFastMoveStartedAt = float.NegativeInfinity;
                if (aiming
                    && Time.time >= _crouchReentryAllowedAt
                    && planarSpeed < CrouchEnterSpeedThreshold)
                {
                    crouched = true;
                }
            }

            if (crouched != _serverCrouched)
            {
                _serverCrouched = crouched;
                if (crouched)
                {
                    _crouchEnteredAt = Time.time;
                    _crouchFastMoveStartedAt = float.NegativeInfinity;
                }
                else
                {
                    _crouchReentryAllowedAt = Time.time + CrouchReentryCooldownSeconds;
                    _crouchFastMoveStartedAt = float.NegativeInfinity;
                }
                ApplyAgentMoveSpeed();
            }

            byte poseFlags = 0;
            if (aiming)
                poseFlags |= AimingPoseFlag;
            if (_serverCrouched)
                poseFlags |= CrouchedPoseFlag;
            poseFlags |= (byte)((ResolveServerAnimationStance(dead, stunned) << StancePoseShift) & StancePoseMask);
            if (_boardedShip)
                poseFlags |= BoardedPoseFlag;
            BlacksiteShipCrossingKind? shipCrossing = traversalActive ? _navigator?.ShipCrossingKind : null;
            bool worldClimbing = traversalActive && (_navigator?.IsWorldClimbing ?? false);
            // The rope and the ship ladder publish Climbing, as the world ladder does.
            // A lip drop publishes no pose bit: the drop plays whatever the legs were playing. The
            // ship ladder publishes it only on its rungs; its walked legs keep the rifle (ShipCrossingTakesHands).
            if ((shipCrossing.HasValue && BlacksiteLinkCrossing.ShipCrossingTakesHands(shipCrossing.Value, _navigator.LadderPhase))
                || worldClimbing)
                poseFlags |= ClimbingPoseFlag;
            // Its own bit, from the frame the member steps onto an interior link; the jump clip plays only
            // when the crossing lasts JumpClipMinimumCrossingSeconds (ShowsJumpClip). A dead member publishes neither.
            bool jumping = traversalActive && !shipCrossing.HasValue && (_navigator?.IsJumping ?? false);
            if (jumping)
                poseFlags |= JumpingPoseFlag;
            if (isOutside)
                poseFlags |= OutsidePoseFlag;
            // The kind behind that bit, resolved from the same sources in the
            // same order so the flag and the kind can never disagree on a frame.
            byte traversalKind = (byte)(traversalActive
                ? ResolveServerTraversalKind(shipCrossing, jumping) : BlacksiteTraversalKind.None);
            if (_traversalKind.Value != traversalKind)
                _traversalKind.Value = traversalKind;
            byte ladderPhase = (byte)(traversalActive && _navigator != null ? _navigator.LadderPhase : BlacksiteLadderPhase.None);
            if (_ladderPhase.Value != ladderPhase)
                _ladderPhase.Value = ladderPhase;
            // The clip rate for the whole crossing, jump or rope: clip seconds over crossing seconds.
            bool rope = shipCrossing == BlacksiteShipCrossingKind.RopeDescend || shipCrossing == BlacksiteShipCrossingKind.RopeAscend;
            float crossingPlaybackSpeed = jumping
                ? BlacksiteTraversalPresentation.JumpAnimatorSpeed(_navigator.CrossingSeconds)
                : rope
                    ? BlacksiteTraversalPresentation.CrossingAnimatorSpeed(BlacksiteEquipmentAssets.RopeClipSeconds, _navigator.CrossingSeconds)
                    : 1f;
            if (_crossingPlaybackSpeed.Value != crossingPlaybackSpeed)
                _crossingPlaybackSpeed.Value = crossingPlaybackSpeed;
            if (_poseFlags.Value != poseFlags)
                _poseFlags.Value = poseFlags;
            PublishAimPointServer(aiming);
        }

        // The ship crossing's own kind names the rope's direction and the
        // ladder (which only ever rises); the world ladder carries its direction on the motor's
        // authored points. An interior jump is the only crossing with no ship kind.
        private BlacksiteTraversalKind ResolveServerTraversalKind(BlacksiteShipCrossingKind? shipCrossing, bool jumping)
        {
            if (jumping)
                return _navigator.IsRunningJump ? BlacksiteTraversalKind.JumpRunning : BlacksiteTraversalKind.Jump;
            switch (shipCrossing)
            {
                case BlacksiteShipCrossingKind.RopeAscend: return BlacksiteTraversalKind.RopeAscend;
                case BlacksiteShipCrossingKind.RopeDescend: return BlacksiteTraversalKind.RopeDescend;
                case BlacksiteShipCrossingKind.LadderUp: return BlacksiteTraversalKind.LadderUp;
            }
            if (_navigator?.IsWorldClimbing ?? false)
                return _navigator.IsWorldClimbingUp ? BlacksiteTraversalKind.LadderUp : BlacksiteTraversalKind.LadderDown;
            return BlacksiteTraversalKind.None;
        }

        private int ResolveAnimationStance()
        {
            // The target fields exist on the server only, so remote peers read the
            // stance the server folded into the replicated pose flags.
            if (!IsServerAuthority())
                return (_poseFlags.Value & StancePoseMask) >> StancePoseShift;

            return ResolveServerAnimationStance(
                isEnemyDead || _spawnState.Value.IsDead,
                _spawnState.Value.IsStunned || stunNormalizedTimer > 0f);
        }

        private int ResolveServerAnimationStance(bool dead, bool stunned)
        {
            if (dead)
                return 3;
            if (stunned)
                return 2;
            if (IsCombatEngaged || IsAware)
                return 1;
            return 0;
        }

        /// <summary>
        /// Steps this member's presentation tier on this peer from the local camera's distance
        /// and whether any of its body renderers is visible, and resolves the frame's budget
        /// (<see cref="BlacksiteSoldierLodPolicy"/>). Local and never replicated. On the server-authority
        /// peer the host AI reads the aim pose, the animator state and the equipment writer, so the
        /// budget keeps those at full rate there (<see cref="BlacksiteSoldierLodPolicy.ForServerAuthority"/>).
        /// With the config switch off, or no camera to measure from, the member stays Near.
        /// </summary>
        private BlacksiteSoldierLodFrame TickPresentationLod()
        {
            int frame = Time.frameCount;
            float distance = 0f;
            bool visible = true;
            var lodSwitch = ContractsBootstrap.BlacksiteSoldierPresentationLod;
            if (lodSwitch != null && lodSwitch.Value)
            {
                Camera camera = StartOfRound.Instance != null ? StartOfRound.Instance.activeCamera : null;
                if (camera == null)
                {
                    PlayerControllerB local = GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
                    camera = local != null ? local.gameplayCamera : null;
                }
                if (camera != null)
                {
                    distance = Vector3.Distance(camera.transform.position, transform.position);
                    visible = AnyLodRendererVisible();
                }
            }

            BlacksiteSoldierLodTier previous = _lod.Tier;
            bool stepped = _lod.Initialised;
            BlacksiteSoldierLodTier tier = BlacksiteSoldierLodPolicy.Step(ref _lod, distance, visible, Time.time, frame);
            if (stepped && tier != previous && BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log("Lod",
                    $"member={MemberIndex}, from={previous}, to={tier}, d={distance:0.0}, visible={visible}, frame={frame}");
            BlacksiteSoldierLodFrame budget = BlacksiteSoldierLodPolicy.Budget(in _lod, frame, MemberIndex);
            if (IsServerAuthority())
                budget = BlacksiteSoldierLodPolicy.ForServerAuthority(in budget);
            _lodFrame = budget;
            return budget;
        }

        // Any live body renderer seen by a camera this frame. A body with none left to ask (an
        // unbound rig, or every renderer destroyed by a capture) counts as seen, so it never drops to Far
        // on visibility alone.
        private bool AnyLodRendererVisible()
        {
            Renderer[] renderers = _lodRenderers;
            if (renderers == null)
                return true;
            bool anyAlive = false;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null)
                    continue;
                if (renderer.isVisible)
                    return true;
                anyAlive = true;
            }
            return !anyAlive;
        }

        private void UpdateMuzzleLight()
        {
            if (_muzzleLight != null && _muzzleLight.intensity > 0f && Time.time >= _muzzleLightOffTime)
                _muzzleLight.intensity = 0f;

            if (_muzzleFlashRenderer != null && _muzzleFlashRenderer.enabled && Time.time >= _muzzleVisualOffTime)
                _muzzleFlashRenderer.enabled = false;
        }

        private void ResolveAttachmentAnchors()
        {
            if (_attachmentsResolved)
                return;

            if (_rigBinding == null || !_rigBinding.IsValid)
                return;
            _headAnchor = _rigBinding.Head;
            _muzzleAnchor = _rigBinding.Muzzle;
            _driveCarryAnchor = _rigBinding.CarryAnchor;
            _magazineVisual = _rigBinding.Magazine;
            _attachmentsResolved = true;
        }

        private void AttachMuzzleEffects()
        {
            if (_muzzleAnchor == null)
                return;

            Vector3 localOffset = Vector3.zero;
            if (_muzzleLight != null)
            {
                _muzzleLight.transform.SetParent(_muzzleAnchor, false);
                _muzzleLight.transform.localPosition = localOffset;
                _muzzleLight.transform.localRotation = Quaternion.identity;
            }

            if (_muzzleFlashRenderer != null)
            {
                _muzzleFlashRenderer.transform.SetParent(_muzzleAnchor, false);
                _muzzleFlashRenderer.transform.localPosition = localOffset;
                _muzzleFlashRenderer.transform.localRotation = Quaternion.identity;
            }
        }

        private void UpdateHelmetLightPose()
        {
            if (_helmetLight == null)
                return;

            // The helmet shadow A/B; with the toggle on (default) nothing is written.
            var shadowToggle = ContractsBootstrap.BlacksiteHelmetLightShadows;
            if (shadowToggle != null && !shadowToggle.Value)
            {
                if (_helmetLight.shadows != LightShadows.None)
                {
                    _helmetLight.shadows = LightShadows.None;
                    _helmetLightShadowsForcedOff = true;
                }
            }
            else if (_helmetLightShadowsForcedOff)
            {
                _helmetLight.shadows = _helmetLightBaseShadows;
                _helmetLightShadowsForcedOff = false;
            }

            var clock = TimeOfDay.Instance;
            var level = StartOfRound.Instance?.currentLevel;
            float day = clock != null && clock.totalTime > 0f ? clock.currentDayTime / clock.totalTime : 0f;
            _helmetLight.enabled = BlacksiteHelmetLightPolicy.Enabled(!isEnemyDead, isOutside,
                level != null && level.planetHasTime, day, _helmetLight.enabled);
            if (isEnemyDead || _helmetLightBaseIntensity <= 0f)
                return;

            // HDRP renders from Light.intensity (the lumen value the prefab authored is
            // already converted into it), so scaling the Light is enough and needs no HDRP
            // reference. Role and isOutside are both replicated, so every peer lands on the
            // same power.
            float factor = BlacksiteHelmetLightPolicy.GetPowerFactor(_tacticalRole, isOutside);
            float target = _helmetLightBaseIntensity * factor;
            if (!Mathf.Approximately(_helmetLight.intensity, target))
                _helmetLight.intensity = target;
        }

        private void EnsureScanNode()
        {
            Transform existing = transform.Find("BlacksiteSoldierScanNode");
            GameObject scanObject = existing != null
                ? existing.gameObject
                : new GameObject("BlacksiteSoldierScanNode");
            scanObject.transform.SetParent(transform, false);
            scanObject.transform.localPosition = new Vector3(0f, 1.45f, 0f);

            SphereCollider collider = scanObject.GetComponent<SphereCollider>();
            if (collider == null)
                collider = scanObject.AddComponent<SphereCollider>();
            collider.radius = 0.95f;
            collider.isTrigger = true;

            _scanNode = scanObject.GetComponent<ScanNodeProperties>();
            if (_scanNode == null)
                _scanNode = scanObject.AddComponent<ScanNodeProperties>();

            ScanNodePolicy.Apply(_scanNode, ScanNodeRole.Enemy, ScanNodePolicy.Danger, "BLACKSITE SOLDIER", GetScanSubText());
            _scanNode.scrapValue = 0;
        }

        private string GetScanSubText() => string.Empty;

        private void EnsureCombatController()
        {
            if (_combatController == null)
                _combatController = new BlacksiteCombatController(this);
        }

        private void KickstartAnimator()
        {
            if (IsConverted || _animatorKickstarted || _animator == null || _animator.runtimeAnimatorController == null)
                return;

            using var timing = new MoonContractTimingScope("Soldier.Animator.Kickstart");
            _animatorKickstarted = true;
            try
            {
                // Rebind resets every parameter, so identity has to be re-stamped after it.
                using (new MoonContractTimingScope("Soldier.Animator.Rebind"))
                    _animator.Rebind();
                InvalidateAnimatorParameterCache();
                _animator.speed = GetAnimationSpeedMultiplier();
                TrySetInteger(IdentitySeedHash, _animationSeed & int.MaxValue);
                TrySetFloat(AnimationPhaseHash, _animationPhaseOffset);
                TrySetInteger(DeathVariantHash, (int)((uint)_animationSeed % 4u));
                using (new MoonContractTimingScope("Soldier.Animator.Update"))
                    _animator.Update(0.001f);
                // Always attempt the Play: HasState with a bare-name hash is unreliable when the
                // state lives inside a sub-state machine, so it only gates the warning.
                _animator.Play(StandingPatrolStateHash, 0, GetAnimationStartOffset());
                if (!_animator.HasState(0, StandingPatrolStateHash))
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blacksite] Soldier {_index} animator controller has no 'StandingPatrol' state on layer 0; the authored idle entry is missing.");
                }
                using (new MoonContractTimingScope("Soldier.Animator.Update"))
                    _animator.Update(0.001f);
            }
            catch (Exception e)
            {
                if (LogGate.Once("Contracted.Blacksite.animatorKickstart"))
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blacksite] Soldier {_index} animator kickstart threw {e.GetType().Name}: {e.Message}; the soldier may start without its identity seed or idle pose; check its controller and avatar; later failures this round are not logged.");
            }
        }
    }
}
