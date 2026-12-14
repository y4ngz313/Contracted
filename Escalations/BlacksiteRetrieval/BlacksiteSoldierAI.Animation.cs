using UnityEngine;

using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        private void UpdateAnimation()
        {
            if (IsConverted || _animator == null)
                return;

            // A vanilla Masked's victim stands rigid facing it, so while one holds this member nothing
            // writes his animator, aims, steps or turns; only
            // the sample clock follows the pinning, so the rescue's first frame samples no velocity.
            if (HeldStill)
            {
                ReseatAnimationClock();
                return;
            }
            if (_heldStillResume)
            {
                _heldStillResume = false;
                ReseatAnimationClock();
            }

            // The frame's presentation budget (TickPresentationLod). Everything here that owns
            // replicated or host-read state runs whatever it says - the role speed, the velocity sample, the
            // pose latches, the traversal writer, the stance owner, the turn angle and the footsteps. Only the
            // animator parameter writes, the locomotion clock, the aim pose and the two state nudges wait.
            BlacksiteSoldierLodFrame lod = _lodFrame;
            bool write = lod.AnimatorWrites;

            if (IsServerAuthority())
            {
                float roleSpeed = GetRoleMoveSpeed();
                if (_animationRoleSpeed.Value != roleSpeed)
                    _animationRoleSpeed.Value = roleSpeed;
            }

            float now = Time.time;
            float delta = Mathf.Max(now - _lastAnimationSampleTime, 0.001f);
            Vector3 worldVelocity = (transform.position - _lastPosition) / delta;
            // A rider's deltas are the hull's flight, not his walk. Stowed (not yet configured)
            // or boarded, he stands on every peer; a client takes the zero unsmoothed, so no run tail plays.
            bool riding = !HasReplicatedIdentity || EffectiveLifecycle == BlacksiteLifecycleState.Boarded;
            Vector3 planarVelocity = riding ? Vector3.zero : Vector3.ProjectOnPlane(worldVelocity, Vector3.up);
            if (riding || IsServerAuthority())
            {
                _smoothedPlanarVelocity = planarVelocity;
            }
            else
            {
                // Replicated transforms arrive as catch-up bursts; without smoothing the
                // run/idle blend snaps between the bursts and the idle frames after them.
                float velocitySmoothing = 1f - Mathf.Exp(-delta / ClientVelocitySmoothingSeconds);
                _smoothedPlanarVelocity = Vector3.Lerp(
                    _smoothedPlanarVelocity,
                    planarVelocity,
                    velocitySmoothing);
                planarVelocity = _smoothedPlanarVelocity;
            }
            float speed = planarVelocity.magnitude;
            if (write)
                UpdateCalibratedAnimationSpeed();
            _currentMoveSpeed = speed;
            _lastPosition = transform.position;
            _lastAnimationSampleTime = now;
            float presentedDelta = _unpresentedAnimationSeconds + delta;
            _unpresentedAnimationSeconds = write || lod.AimPose ? 0f : presentedDelta;

            // The one normalisation. MoveX/MoveZ/Speed are the body's planar velocity in
            // its own frame over the replicated role speed, through BlacksiteLocomotionSpeedTable, and
            // the rest and aimed trees read the same values, so a stance change never re-normalises.
            float maxSpeed = Mathf.Max(0.1f, AnimationRoleMoveSpeed);
            Vector3 localPlanarVelocity = transform.InverseTransformDirection(planarVelocity);
            BlacksiteLocomotionSpeedTable.Blend(localPlanarVelocity.x, localPlanarVelocity.z, AnimationRoleMoveSpeed,
                out float moveX, out float moveZ, out float normalizedSpeed);
            _normalizedMoveSpeed = normalizedSpeed;
            if (normalizedSpeed >= BlacksiteLocomotionSpeedTable.StationaryBlend) _stationarySince = -1f;
            else if (_stationarySince < 0f) _stationarySince = now;
            float currentYaw = transform.eulerAngles.y;
            float turnAngle = Mathf.DeltaAngle(_lastAnimationYaw, currentYaw);
            float yawRate = turnAngle / delta;
            float normalizedTurnRate = Mathf.Clamp(
                yawRate / 360f,
                -1f,
                1f);
            _lastAnimationYaw = currentYaw;

            bool grounded = _agent != null && _agent.enabled && _agent.isOnNavMesh;

            if (write)
            {
                TrySetPresentedFloat(MoveSpeedHash, normalizedSpeed, presentedDelta, lod.Snap);
                TrySetPresentedFloat(PlanarVelocityXHash, moveX, presentedDelta, lod.Snap);
                TrySetPresentedFloat(PlanarVelocityYHash, moveZ, presentedDelta, lod.Snap);
                TrySetPresentedFloat(TurnRateHash, normalizedTurnRate, presentedDelta, lod.Snap);
            }
            byte poseFlags = _poseFlags.Value;
            bool aimingIntent = (poseFlags & AimingPoseFlag) != 0;
            bool crouched = (poseFlags & CrouchedPoseFlag) != 0;
            bool climbing = (poseFlags & ClimbingPoseFlag) != 0;
            // Replicated, so a client picks the jump state on the frame the bit arrives.
            _jumpingPose = (poseFlags & JumpingPoseFlag) != 0;
            // A rope crossing whose sidecar has no BatonRope gets a code-only stand-in, a slow walk at
            // the climb rate. A ladder has none; a controller without LadderClimb shows plain StandingPatrol.
            bool ropeWalks = _ropeDirection.Value != 0 && RopeStateMissing;
            float climbBlend = climbing && ropeWalks
                ? BlacksiteTraversalPresentation.LadderFallbackBlend(maxSpeed)
                : float.NaN;
            if (write)
            {
                TrySetBool(GroundedHash, grounded);
                TrySetInteger(StanceHash, ResolveAnimationStance());
                TrySetInteger(IdentitySeedHash, _animationSeed & int.MaxValue);
                TrySetFloat(AnimationPhaseHash, Mathf.Repeat(_animationPhaseOffset + now * 0.01f, 1f));
            }

            // Damp the body-frame velocity BEFORE mapping it onto the stroll axis, so the
            // map never interpolates through the run child. Other trees retain their parameter damping.
            float strollX = moveX, strollZ = moveZ;
            if (!UsesBaton && !aimingIntent && !crouched && !climbing && !_jumpingPose
                && _strollCapability.IsValid
                && ReferenceEquals(_animator.runtimeAnimatorController, _restStanceController))
            {
                float smoothing = 1f - Mathf.Exp(-delta / AnimationFloatDampTime);
                _strollRawMoveX = Mathf.Lerp(_strollRawMoveX, moveX, smoothing);
                _strollRawMoveZ = Mathf.Lerp(_strollRawMoveZ, moveZ, smoothing);
                strollX = _strollRawMoveX; strollZ = _strollRawMoveZ;
                BlacksiteLocomotionSpeedTable.StrollBlend(_strollCapability, ref strollX, ref strollZ);
                if (write)
                {
                    TrySetFloat(MoveXHash, strollX);
                    TrySetFloat(MoveZHash, strollZ);
                }
            }
            else
            {
                _strollRawMoveX = moveX; _strollRawMoveZ = moveZ;
                if (write)
                {
                    TrySetPresentedFloat(MoveXHash, moveX, presentedDelta, lod.Snap);
                    TrySetPresentedFloat(MoveZHash, float.IsNaN(climbBlend) ? moveZ : climbBlend, presentedDelta, lod.Snap);
                }
            }
            if (write)
            {
                TrySetPresentedFloat(SpeedHash, float.IsNaN(climbBlend) ? normalizedSpeed : climbBlend, presentedDelta, lod.Snap);
                TrySetBool(CrouchedHash, crouched);
                TrySetBool(ClimbingHash, climbing);
            }
            // Every frame: it also latches _ladderTopsOut, which the traversal writer below reads.
            WriteLadderClimbRate();
            if (write)
            {
                TrySetInteger(DeathVariantHash, (int)((uint)_animationSeed % 4u));
                TrySetBool(DeadHash, isEnemyDead);
            }
            _climbingPose = climbing;
            // The rifle traversal presentation, from replicated state only (the pose flags and
            // the traversal kind), so a client shows what the host shows; the baton's is UpdateEquipmentPresentation.
            bool traversalHoldsBody = UsesBaton
                ? climbing || _jumpingPose
                : DriveRifleTraversalPresentation(climbing, maxSpeed);
            if (!UsesBaton && !_guardTraversalActive)
                BindRestStanceStates();
            BlacksiteStance stance = ApplyStance(aimingIntent, traversalHoldsBody);
            PublishTurnAngleServer(stance, crouched, normalizedSpeed);
            float turnAngleValue = _turnAngle.Value;
            if (write)
                TrySetFloat(TurnAngleHash, turnAngleValue);
            if (lod.AimPose)
                DriveAimPose(stance.Aiming, presentedDelta);
            using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierAudio))
                TickFootstepAudio(speed);
            if (write)
            {
                DriveRestIdleVariant(stance, crouched, now);
                ReleasePlantedFireClip(stance.Aiming, crouched);
            }
            // The gait sample, LAST so it records the state this frame leaves behind. Without the Shadow
            // Raid switch and an open per-member detail window nothing is sampled or allocated.
            if (BlacksiteDiagnostics.Enabled && BlacksiteDiagnostics.IsDetailOpen(DiagnosticIdentity) && AllowGaitSample())
            {
                using (BlacksiteHitchTracer.Scope(BlacksiteHitchScope.SoldierDiagnostics))
                    SampleGait(
                        delta,
                        worldVelocity,
                        planarVelocity,
                        localPlanarVelocity,
                        strollX,
                        strollZ,
                        normalizedSpeed,
                        maxSpeed,
                        climbBlend,
                        normalizedTurnRate,
                        turnAngleValue,
                        grounded);
            }
        }

        /// <summary>
        /// The controller gives RestIdleVariant no incoming transition, so the
        /// runtime cross-fades into it once the member has stood still in StandingPatrol for
        /// <see cref="BlacksiteStancePolicy.IdleVariantAfterSeconds"/>; the authored exits bring it
        /// back to StandingPatrol at the clip's end (or to RestToAim / RestToSlung). Peer-local and
        /// cosmetic by design: every peer runs its own still-clock from the same replicated inputs.
        /// </summary>
        private void DriveRestIdleVariant(in BlacksiteStance stance, bool crouched, float now)
        {
            // Only a controller that carries the rest states has the variant. The current state,
            // never a transition: a StandingPatrol that is already leaving (for RestTurn90,
            // RestToAim) must not be cut, and a variant already leaving must not be re-issued.
            if (UsesBaton || !_restStanceAuthored || !_animator.isInitialized || _animator.IsInTransition(0))
            { _idleVariantStillSince = -1f; return; }
            bool rest = stance.Reason == BlacksiteStanceReason.Rest && !crouched
                && !isEnemyDead && !ReplicatedDead && !ReplicatedStunned;
            int state = _animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
            bool hasSpeed = HasParameter(SpeedHash, AnimatorControllerParameterType.Float);
            float dampedSpeed = hasSpeed ? _animator.GetFloat(SpeedHash) : 0f;
            // The variant's only authored exits are Aiming, HandsUnavailable and
            // the clip's end; a walk or turn during it is taken back to StandingPatrol here.
            if (state == RestIdleVariantStateHash)
            {
                if (BlacksiteStancePolicy.IdleVariantCancel(true, dampedSpeed >= BlacksiteLocomotionSpeedTable.StationaryBlend,
                        _turnAngle.Value != 0f, rest, stance.Aiming || stance.HandsUnavailable))
                    _animator.CrossFadeInFixedTime(StandingPatrolStateHash, .2f, 0);
                _idleVariantStillSince = -1f;
                return;
            }
            // An in-place turn (TurnAngle live) is movement.
            bool still = rest && _turnAngle.Value == 0f && state == StandingPatrolStateHash
                && hasSpeed && dampedSpeed < BlacksiteLocomotionSpeedTable.StationaryBlend;
            if (!still) { _idleVariantStillSince = -1f; return; }
            if (_idleVariantStillSince < 0f) { _idleVariantStillSince = now; return; }
            if (!BlacksiteStancePolicy.IdleVariantDue(now - _idleVariantStillSince, MemberIndex, true, rest, stance.HandsUnavailable))
                return;
            _animator.CrossFadeInFixedTime(RestIdleVariantStateHash, .25f, 0);
            _idleVariantStillSince = -1f;
        }

        /// <summary>
        /// StandingFire and CrouchFire (BlacksiteInsurgentRuntime, read offline from the
        /// pinned bundle) are single full-body clips - StandingFire 1.17 s, CrouchRapidFire 0.77 s -
        /// whose only exits are at exit time 0.92, to StandingAimed/StandingPatrol on Aiming and to
        /// CrouchedLocomotion. A rifleman who fired standing and then takes a combat step inside
        /// that window would slide on planted legs until the clip ran out. Once the body is
        /// actually moving, the base layer is handed to the state the authored exit would have
        /// chosen, whose MoveX/MoveZ blend tree carries the step. Only the presentation changes:
        /// the rounds are released on the host's own clock and every fire gate is untouched.
        /// Peer-local and cosmetic like DriveRestIdleVariant: every peer reads the same replicated
        /// Speed and pose flags, so no RPC is involved.
        /// </summary>
        private void ReleasePlantedFireClip(bool aiming, bool crouched)
        {
            if (UsesBaton || _guardTraversalActive || !_animator.isInitialized || _animator.IsInTransition(0)
                || !HasParameter(SpeedHash, AnimatorControllerParameterType.Float)
                || _animator.GetFloat(SpeedHash) < BlacksiteLocomotionSpeedTable.StationaryBlend)
                return;
            int state = _animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
            if (state != StandingFireStateHash && state != CrouchFireStateHash) return;
            int locomotion = crouched ? CrouchedLocomotionStateHash : aiming ? StandingAimedStateHash : StandingPatrolStateHash;
            if (HasAnimatorState(locomotion))
                _animator.CrossFadeInFixedTime(locomotion, .15f, 0);
        }

        // A dismount that does not top out holds the rise state still. Resolved for ResolveLadderState on the
        // bound controller: by UpdateAnimation every frame, and again by a baton member's rifle-pair writer, whose swap
        // runs after UpdateAnimation.
        private void WriteLadderClimbRate()
        {
            _ladderTopsOut = BlacksiteTraversalPresentation.TopsOut(TraversalKind, HasAnimatorState(RifleLadderTopOutStateHash));
            TrySetFloat(ClimbRateHash, LadderPhase == BlacksiteLadderPhase.Dismounting && !_ladderTopsOut
                ? 0f : BlacksiteTraversalPresentation.LadderClimbRate);
        }

        // The rifle loadout's ladder, rope and jump presentation and the animator speed
        // that goes with it. Returns whether a traversal state owns the whole body this frame (an
        // authored rung state, or the jump or rope on the shared controller) rather than locomotion.
        private bool DriveRifleTraversalPresentation(bool climbing, float roleMoveSpeed)
        {
            if (_animator == null)
                return false;

            // The shared controller's jump and its rope, both at the
            // crossing rate. TickJump and HandleWorldLadder exclude each other, so _jumpingPose and
            // _climbingPose are never both set. A sidecar with no BatonRope walks the legs at the
            // rope stand-in's rate. The speed is held so it is handed back exactly once.
            bool rope = climbing && BlacksiteTraversalPresentation.IsRope(TraversalKind);
            if (rope || (_jumpingPose && BlacksiteTraversalPresentation.IsJump(TraversalKind)))
            {
                ApplyGuardTraversalAnimation();
                if (rope && RopeStateMissing)
                    _animator.speed = BlacksiteTraversalPresentation.LadderFallbackSpeed(roleMoveSpeed);
                _traversalSpeedHeld = true;
                return _guardTraversalActive;
            }

            // A controller without the ladder states keeps plain locomotion (StandingPatrol) on its own clock.
            if (climbing && !BlacksiteTraversalPresentation.IsRope(TraversalKind) && DriveRifleLadderState())
            {
                _animator.speed = BlacksiteTraversalPresentation.LadderPlaybackSpeed;
                _traversalSpeedHeld = true;
                return true;
            }

            if (_traversalSpeedHeld)
            {
                _traversalSpeedHeld = false;
                // UpdateCalibratedAnimationSpeed already ran this frame and owns the value on a
                // calibrated controller; on one without the calibration nothing else writes it.
                if (!_strideCalibrated)
                    _animator.speed = 1f;
                else
                    UpdateCalibratedAnimationSpeed();
            }
            return _guardTraversalActive;
        }

        /// <summary>
        /// The one stance owner. Every peer, every frame, from retained intent alone:
        /// the host's replicated aiming bit (a target the member intends to engage), the replicated
        /// weapon action, and the resolved hand owner. It is the only writer of the animator's
        /// <c>Aiming</c> and <c>HandsUnavailable</c>; nothing in presentation or movement sets either,
        /// and the controller's RestToAim / AimToRest / RestToSlung / SlungToRest states present every
        /// change. The rule, per hand owner, is <see cref="BlacksiteStancePolicy.Resolve"/>.
        /// </summary>
        private BlacksiteStance ApplyStance(bool targetIntent, bool traversalHoldsBody)
        {
            BlacksiteWeaponState weapon = WeaponSnapshot.State;
            bool weaponAction = weapon == BlacksiteWeaponState.FiringBurst || weapon == BlacksiteWeaponState.Recovering
                || weapon == BlacksiteWeaponState.Reloading || weapon == BlacksiteWeaponState.GrenadeCommitted;
            BlacksiteHandOwner owner = CurrentHandOwner;
            BlacksiteStance stance = BlacksiteStancePolicy.Resolve(targetIntent, weaponAction, owner, !traversalHoldsBody, ReplicatedStunned);
            TrySetBool(AimingHash, stance.Aiming);
            TrySetBool(HandsUnavailableHash, stance.HandsUnavailable);
            if (!_hasStance || stance.Aiming != _stance.Aiming || stance.HandsUnavailable != _stance.HandsUnavailable
                || stance.Reason != _stance.Reason)
            {
                _hasStance = true;
                _stance = stance;
                if (BlacksiteDiagnostics.Enabled && IsServerAuthority())
                    BlacksiteDiagnostics.Log("Stance",
                        $"member={MemberIndex}, aiming={stance.Aiming}, handsUnavailable={stance.HandsUnavailable}, "
                        + $"reason={stance.Reason}, owner={owner}, intent={targetIntent}, weapon={weapon}, "
                        + $"restStates={(_restStanceAuthored ? "present" : "absent")}");
            }
            return stance;
        }

        /// <summary>
        /// Resolves the rest-stance states once per bound rifle controller. A controller
        /// without them (an older bundle) keeps working on the parameters alone - it has no
        /// transition that reads <c>HandsUnavailable</c> - and says so in one warning per asset.
        /// It also resolves the stroll capability of its StandingPatrol tree, which the probe reports in
        /// one bind line per asset naming the chosen walk and run children.
        /// </summary>
        private void BindRestStanceStates()
        {
            RuntimeAnimatorController controller = _animator.runtimeAnimatorController;
            if (controller == null || ReferenceEquals(controller, _restStanceController) || !_animator.isInitialized)
                return;
            _restStanceController = controller;
            _strollCapability = BlacksiteStrollCapabilityProbe.Resolve(controller);
            _strollRawMoveX = _strollRawMoveZ = 0f;
            string missing = null;
            for (int i = 0; i < RestStanceStateHashes.Length; i++)
            {
                if (HasAnimatorState(RestStanceStateHashes[i])) continue;
                string name = BlacksiteStancePolicy.RestStanceStateNames[i];
                missing = missing == null ? name : missing + ", " + name;
            }
            _restStanceAuthored = missing == null;
            if (missing == null || ReferenceEquals(_restStanceReportedController, controller))
                return;
            _restStanceReportedController = controller;
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.Blacksite] Soldier controller '{controller.name}' has no rest-stance state(s) {missing};"
                + " Aiming and HandsUnavailable are still written, but the rifle raise, lower, stow, draw and rest turns"
                + " are not presented. Rebuild the contracts bundle that carries the #874 Q7 controller.");
        }

        /// <summary>
        /// The host latches the in-place turn the facing request asked for
        /// (<see cref="BlacksiteStancePolicy.TurnAngle"/>) and replicates it, whatever the stance and
        /// whatever the bound controller: the rest turns and the aimed/crouched turns each read it
        /// from their own base state. The rest-set mirror applies only on a controller that authors
        /// the rest states. The facing error is recorded by <see cref="FaceCombatPoint"/>
        /// on the frame before this one.
        /// </summary>
        private void PublishTurnAngleServer(in BlacksiteStance stance, bool crouched, float normalizedSpeed)
        {
            if (!IsServerAuthority())
                return;
            bool facedInPlace = _facingYawFrame >= Time.frameCount - 1;
            float value = BlacksiteStancePolicy.TurnAngle(_turnAngle.Value, _facingYawError, facedInPlace,
                _restStanceAuthored && BlacksiteStancePolicy.IsRestClipSet(stance, crouched), stance.HandsUnavailable, normalizedSpeed);
            if (_turnAngle.Value != value)
                _turnAngle.Value = value;
        }

        // The base layer is on, and if blending still going to, a state whose rest/aimed
        // presentation belongs to the stance owner.
        private bool InStanceOwnedState()
        {
            if (!ContainsHash(StanceOwnedStateHashes, _animator.GetCurrentAnimatorStateInfo(0).shortNameHash))
                return false;
            return !_animator.IsInTransition(0)
                || ContainsHash(StanceOwnedStateHashes, _animator.GetNextAnimatorStateInfo(0).shortNameHash);
        }

        private static bool ContainsHash(int[] hashes, int hash)
        {
            for (int i = 0; i < hashes.Length; i++)
                if (hashes[i] == hash) return true;
            return false;
        }

        private static int[] HashStates(string[] names)
        {
            var hashes = new int[names.Length];
            for (int i = 0; i < names.Length; i++)
                hashes[i] = Animator.StringToHash(names[i]);
            return hashes;
        }

        // The aim overlay, look-at and torso pitch run on every peer from the replicated
        // aiming flag and aim point. The server substitutes the live point it publishes
        // (TryGetServerAimPoint) so the host never lags its own shots. delta is the time since
        // the aim pose was last presented, and the frame a soldier leaves Far lands the weights on their
        // targets (the presentation budget's Snap, never set on the server-authority peer).
        private void DriveAimPose(bool aiming, float delta)
        {
            if (_aimPose == null)
                return;

            // Only hands on the rifle aim: a climb's are on the rungs, and a member in the air is not aiming
            // (the jump states are outside OverlayStateNames). Resolved locally from replicated state,
            // so it holds on a client and on a frame the host's aiming bit still trails.
            bool traversing = _climbingPose || _jumpingPose;
            bool engaged = aiming && !traversing && AllowsCombatLifecycle;
            bool hasPoint = false;
            Vector3 point = Vector3.zero;
            if (engaged)
            {
                if (IsServerAuthority() && _combatController != null && TryGetServerAimPoint(out point))
                {
                    hasPoint = true;
                }
                else
                {
                    point = _aimPoint.Value;
                    hasPoint = point != Vector3.zero;
                }
            }
            if (_weaponVisual != null && _weaponVisual.HasModel && _rigBinding != null)
                _aimPose.BindRifle(_rigBinding.WeaponRoot, _weaponVisual.Model.transform);
            BlacksiteHandOwner owner = CurrentHandOwner;
            BlacksiteWeaponState state = WeaponSnapshot.State; // Only busy hands release the support grip
            _aimPose.SetHandState(owner != BlacksiteHandOwner.Weapon, CarryClipHeld);
            _aimPose.Drive(engaged && !UsesBaton && owner == BlacksiteHandOwner.Weapon, hasPoint, point, delta,
                state == BlacksiteWeaponState.Reloading || state == BlacksiteWeaponState.GrenadeCommitted, _lodFrame.Snap);
        }

        private void EnsureAimPoseHelper()
        {
            if (_animator == null || _animator.runtimeAnimatorController == null)
                return;

            var helper = _animator.GetComponent<BlacksiteSoldierAimPose>();
            if (helper == null)
                helper = _animator.gameObject.AddComponent<BlacksiteSoldierAimPose>();
            helper.Configure(_animator, transform, _headAnchor);
            _aimPose = helper;
            _strideCalibrated = ControllerDeclaresStrideCalibration(_animator);
        }

        // Animator.parameters builds a fresh array on every read; the answer belongs to the
        // controller asset, so it is read once per controller rather than once per soldier.
        private static RuntimeAnimatorController _strideProbeController;
        private static bool _strideProbeAnswer;

        private static bool ControllerDeclaresStrideCalibration(Animator animator)
        {
            RuntimeAnimatorController controller = animator.runtimeAnimatorController;
            if (ReferenceEquals(controller, _strideProbeController))
                return _strideProbeAnswer;
            bool declared = false;
            foreach (var parameter in animator.parameters)
                if (parameter.name == "StrideCalibrated") { declared = true; break; }
            // An animator that has not built its controller yet reports no parameters; that answer
            // is not the controller's, so it is not kept.
            if (animator.parameterCount > 0)
            {
                _strideProbeController = controller;
                _strideProbeAnswer = declared;
            }
            return declared;
        }

        private void PublishAimPointServer(bool aiming)
        {
            if (!aiming)
            {
                if (_aimPoint.Value != Vector3.zero)
                    _aimPoint.Value = Vector3.zero;
                return;
            }

            if (Time.time < _nextAimPointSyncTime || _combatController == null
                || !TryGetServerAimPoint(out Vector3 point))
                return;
            if ((point - _aimPoint.Value).sqrMagnitude < AimPointSyncDistance * AimPointSyncDistance)
                return;

            _nextAimPointSyncTime = Time.time + AimPointSyncInterval;
            _aimPoint.Value = point;
        }

        // The server's aim point follows whoever turns the body - the Coil-Head while the
        // watch faces it, the combat aim otherwise. Callers hold a combat controller.
        private bool TryGetServerAimPoint(out Vector3 point)
        {
            if (!WatchFaces)
                return _combatController.TryGetAimPoint(out point);
            point = WatchPoint;
            return true;
        }

        /// <summary>
        /// The one ladder resolver both loadouts use. It never returns a rope
        /// state: the two rope kinds are resolved before this is reached.
        ///
        /// It returns a POSE, not a bare state, and the absence of the authored climb is
        /// part of it: "this controller has no climb clip" and "this member is walking to a
        /// ladder foot" are different facts, and a member climbing a column with a stale sidecar
        /// would otherwise be presented as a completed climb in a slow walk with nothing said
        /// about it anywhere the game was not running with diagnostics on. The capability travels
        /// with the state (<see cref="BlacksiteLadderPose.ClimbAuthored"/>), and the absence is
        /// REPORTED whether or not diagnostics are enabled, because a missing authored state is a
        /// build defect and not a diagnostic.
        /// </summary>
        private BlacksiteLadderPose ResolveLadderState(string mountState, string climbState, string descendState)
        {
            if (!HasAnimatorState(Animator.StringToHash(climbState)))
            {
                ReportLadderPresentation(false, climbState);
                return BlacksiteTraversalPresentation.LadderPoseForPhase(
                    LadderPhase, TraversalKind, climbState, climbState, descendState, climbState, climbAuthored: false);
            }

            ReportLadderPresentation(true, climbState);
            // A descent is the ascent clip authored once more at the negated rate; a controller
            // without that second state plays the ascent forwards rather than freezing, because
            // Animator.speed refuses a negative.
            string riseState = BlacksiteTraversalPresentation.LadderRiseState(TraversalKind, climbState, descendState);
            if (riseState != climbState && !HasAnimatorState(Animator.StringToHash(riseState)))
                riseState = climbState;
            if (!HasAnimatorState(Animator.StringToHash(mountState)))
                mountState = riseState;
            // An ascent's top step plays the top-out where authored, else the rise state held still.
            string topOutState = _ladderTopsOut ? BlacksiteTraversalPresentation.RifleLadderTopOut : riseState;
            return BlacksiteTraversalPresentation.LadderPoseForPhase(
                LadderPhase, TraversalKind, mountState, riseState, riseState, topOutState, climbAuthored: true);
        }

        // The jump pose, resolved the way the ladder pose is - by asking the bound controller
        // whether it can actually play the clip, never by asking whether a parameter exists. A
        // sidecar without the jump states has neither, and the member then slides across the
        // arc in its locomotion clip with one warning, which is a look defect and not a crash.
        private string ResolveJumpState(string standingState, string runningState)
        {
            string state = BlacksiteTraversalPresentation.JumpState(TraversalKind, standingState, runningState);
            if (HasAnimatorState(Animator.StringToHash(state)))
            {
                ReportJumpPresentation(state, true);
                return state;
            }
            // A controller with the standing jump but not the running one plays the standing clip,
            // exactly as a ladder without a descend state plays the ascent forwards.
            if (state != standingState && HasAnimatorState(Animator.StringToHash(standingState)))
            {
                ReportJumpPresentation(standingState, true);
                return standingState;
            }
            ReportJumpPresentation(state, false);
            return BlacksiteTraversalPresentation.Fallback;
        }

        // The rifle ladder pose; stale bundles keep the diagnosed substitute.
        // It plays whatever the pose resolves to and returns whether that is a ladder
        // (BlacksiteLadderPose.PresentsLadder). A world ladder's approach and an unauthored
        // climb resolve to the locomotion substitute and are still driven: an early return would leave a
        // member that has left the ladder in its rise clip. The dismount (the step over the top)
        // plays LadderTopOut where authored, else holds the rise state at ClimbRate 0. A LadderUp's
        // approach and deck legs never reach here: ClimbingPoseFlag is off on them (ShipCrossingTakesHands),
        // and the animator leaves LadderClimb through its authored `IfNot Climbing` exit.
        private bool DriveRifleLadderState()
        {
            BlacksiteLadderPose pose = ResolveLadderState(
                BlacksiteTraversalPresentation.RifleLadderMount,
                BlacksiteTraversalPresentation.RifleLadderClimb,
                BlacksiteTraversalPresentation.RifleLadderDescend);
            int hash = Animator.StringToHash(pose.State);
            if (!HasAnimatorState(hash)) return false;
            if (_animator.GetCurrentAnimatorStateInfo(0).shortNameHash == hash)
                return pose.PresentsLadder;
            if (_animator.IsInTransition(0) && _animator.GetNextAnimatorStateInfo(0).shortNameHash == hash)
                return pose.PresentsLadder;
            // The substitute for an approach or a dismount is the locomotion tree, and the
            // rest/aimed family already is it; cutting to StandingPatrol from there would bypass
            // AimToRest and SlungToRest. Only a member leaving a ladder state is cut back.
            if (!pose.PresentsLadder && InStanceOwnedState())
                return false;
            _animator.CrossFadeInFixedTime(hash, .1f, 0);
            return pose.PresentsLadder;
        }

        private float GetAnimationStartOffset()
        {
            return Mathf.Repeat(_animationPhaseOffset, 1f);
        }

        private void UpdateCalibratedAnimationSpeed()
        {
            if (_animator == null || !_animator.isActiveAndEnabled) return;
            if (!_strideCalibrated || UsesBaton || _guardTraversalActive) return;
            var state = _animator.IsInTransition(0) ? _animator.GetNextAnimatorStateInfo(0) : _animator.GetCurrentAnimatorStateInfo(0);
            int hash = state.shortNameHash;
            bool locomotion = hash == StandingPatrolStateHash || hash == CrouchedLocomotionStateHash
                || hash == StandingAimedStateHash;
            // The calibrated trees run on the speed table's clock; actions retain
            // authored real-time pacing.
            _animator.speed = locomotion ? BlacksiteLocomotionSpeedTable.AnimatorSpeed(AnimationRoleMoveSpeed) : 1f;
        }

        private float GetAnimationSpeedMultiplier()
        {
            return Mathf.Clamp(
                0.97f + Mathf.Repeat(_animationPhaseOffset, 1f) * 0.08f,
                0.97f,
                1.05f);
        }
    }
}
