using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy;
using Y4NGZCompany.Escalations.Bundy.AI;
using Y4NGZCompany.Facility.Elevators;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy.AI;

public abstract partial class BundyAIBase
{
    private void TryPlayPursuitTurnClip(
        PlayerControllerB target,
        float distanceToTarget,
        bool allowMovementDirectionFallback = false,
        bool isPursuitLaunch = true)
    {
        if (!TurnClipsEnabled || creatureAnimator == null || IsActionLocked() || !IsLivingPlayer(target))
            return;

        if (ShouldForcePostBasicAttackWalk(target))
            return;

        if (IsTurnClipRootLockActive())
            return;

        if (distanceToTarget <= StopDistance + 0.25f || distanceToTarget > TurnClipMaxDistance)
            return;

        if (Time.time < _nextTurnClipAllowedAt)
            return;

        float planarVelSqr = 0f;
        float planarDesiredSqr = 0f;
        if (agent != null)
        {
            Vector3 v = agent.velocity;
            planarVelSqr = v.x * v.x + v.z * v.z;
            Vector3 dv = agent.desiredVelocity;
            planarDesiredSqr = dv.x * dv.x + dv.z * dv.z;
        }

        if (!BundyLocomotionSmoothing.CanPlayTurnClip(
                TurnClipsEnabled,
                TurnClipsCanInterruptMovement,
                isPursuitLaunch,
                IsLocomotionIntended(),
                planarVelSqr,
                planarDesiredSqr))
        {
            return;
        }

        Vector3 direction;
        float signedYaw;
        if (!TryResolvePursuitTurnDirection(target, allowMovementDirectionFallback, out direction, out signedYaw))
            return;

        float absYaw = Mathf.Abs(signedYaw);
        int turnIndex = absYaw >= 135f
            ? BundyAnimatorParams.Turn180
            : (signedYaw < 0f ? BundyAnimatorParams.TurnLeft90 : BundyAnimatorParams.TurnRight90);

        if (!BeginTurnClipRootSync(direction, turnIndex))
            return;

        _nextTurnClipAllowedAt = Time.time + Mathf.Max(0.1f, TurnClipCooldownSeconds);
        SetAnimatorIntegerThenTrigger(BundyAnimatorParams.TurnIndex, turnIndex, BundyAnimatorParams.DoTurn);
    }

    private bool TryResolvePursuitTurnDirection(
        PlayerControllerB target,
        bool allowMovementDirectionFallback,
        out Vector3 direction,
        out float signedYaw)
    {
        // #306: while he is following a path, the PATH heading is the direction he is about to travel;
        // the straight-line bearing to the target points through whatever wall the corner bends around.
        // Turning to that bearing stopped him, aimed him into the wall and resumed — every cooldown.
        // The bearing still governs the pathless and close-quarters combat cases, where the steering
        // target has collapsed onto him and carries no heading (see the reach gate in the helper).
        if (TryGetPursuitPathHeading(out Vector3 pathHeading))
            return TryUseTurnDirection(pathHeading, out direction, out signedYaw);

        Vector3 targetDirection = target.transform.position - transform.position;
        if (TryUseTurnDirection(targetDirection, out direction, out signedYaw))
            return true;

        if (!allowMovementDirectionFallback || !TurnClipsCanInterruptMovement || agent == null)
            return false;

        if (TryUseTurnDirection(agent.desiredVelocity, out direction, out signedYaw))
            return true;

        if (TryUseTurnDirection(agent.velocity, out direction, out signedYaw))
            return true;

        return false;
    }

    // The reach gate is what keeps this out of the combat case: on the last leg of a path the steering
    // target sits on top of him and its "heading" is noise, so the caller falls through to the bearing.
    private bool TryGetPursuitPathHeading(out Vector3 heading)
    {
        heading = Vector3.zero;
        if (agent == null || !agent.enabled || !agent.isOnNavMesh || !agent.hasPath)
            return false;

        heading = agent.steeringTarget - transform.position;
        heading.y = 0f;
        return heading.sqrMagnitude >= TurnClipPathHeadingMinReach * TurnClipPathHeadingMinReach;
    }

    private bool TryUseTurnDirection(
        Vector3 candidate,
        out Vector3 direction,
        out float signedYaw)
    {
        direction = candidate;
        direction.y = 0f;
        signedYaw = 0f;

        if (direction.sqrMagnitude < 0.001f)
            return false;

        direction.Normalize();
        signedYaw = Vector3.SignedAngle(transform.forward, direction, Vector3.up);
        return Mathf.Abs(signedYaw) >= TurnClipMinYawDegrees;
    }

    private bool BeginTurnClipRootSync(Vector3 direction, int turnIndex)
    {
        direction.y = 0f;
        if (direction.sqrMagnitude < 0.001f)
            return false;

        _turnClipRootLockActive = true;
        _turnClipRootLockStartedAt = Time.time;
        _turnClipRootLockUntil = Time.time + Mathf.Max(0.05f, GetTurnClipRootSyncSeconds(turnIndex));
        _turnClipRootStartRotation = transform.rotation;
        _turnClipRootTargetRotation = Quaternion.LookRotation(direction.normalized, Vector3.up);
        _locomotionIntentHoldUntil = 0f;

        if (agent != null && agent.enabled && agent.isOnNavMesh)
        {
            agent.isStopped = true;
            agent.updateRotation = false;
            agent.nextPosition = transform.position;
        }

        UpdateLocomotionSpeedMultiplier(false, false);
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
        return true;
    }

    private void UpdateActiveTurnClipRootSync()
    {
        if (!_turnClipRootLockActive)
            return;

        if (isEnemyDead || IsActionLocked() || _pairedActionRootLockActive)
        {
            EndTurnClipRootSync();
            return;
        }

        float duration = Mathf.Max(0.05f, _turnClipRootLockUntil - _turnClipRootLockStartedAt);
        float t = Mathf.Clamp01((Time.time - _turnClipRootLockStartedAt) / duration);
        float eased = t * t * (3f - 2f * t);
        transform.rotation = Quaternion.Slerp(_turnClipRootStartRotation, _turnClipRootTargetRotation, eased);

        if (agent != null && agent.enabled && agent.isOnNavMesh)
        {
            agent.isStopped = true;
            agent.updateRotation = false;
            agent.nextPosition = transform.position;
        }

        UpdateLocomotionSpeedMultiplier(false, false);
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);

        if (t >= 1f)
        {
            transform.rotation = _turnClipRootTargetRotation;
            EndTurnClipRootSync();
        }
    }

    private bool IsTurnClipRootLockActive()
    {
        if (!_turnClipRootLockActive)
            return false;

        if (Time.time >= _turnClipRootLockUntil)
        {
            transform.rotation = _turnClipRootTargetRotation;
            EndTurnClipRootSync();
            return false;
        }

        return true;
    }

    private void EndTurnClipRootSync()
    {
        if (!_turnClipRootLockActive)
            return;

        _turnClipRootLockActive = false;

        if (agent != null && agent.enabled && agent.isOnNavMesh && !IsActionLocked())
            agent.isStopped = false;
    }

    private void ApplyMotionStateFromMovement()
    {
        if (IsTurnClipRootLockActive())
        {
            UpdateLocomotionSpeedMultiplier(false, false);
            SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
            return;
        }

        if (_batterySabotageRouteActive && RoundReady() && AgentReadyForMovement() && !IsActionLocked())
        {
            float batteryDistance = Vector3.Distance(transform.position, _batterySabotageDestination);
            bool batteryMovingByIntent = IsLocomotionIntended() || HasRecentLocomotionIntent();
            if (batteryDistance <= StopDistance && !batteryMovingByIntent)
            {
                UpdateLocomotionSpeedMultiplier(false, false);
                SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
                return;
            }

            bool batteryRun = batteryDistance > RunThreshold;
            agent.speed = batteryRun ? RunSpeed : WalkSpeed;
            agent.angularSpeed = AgentAngularSpeedDegrees;
            agent.acceleration = Mathf.Max(agent.acceleration, AgentAcceleration);
            if (!UsesManualTargetFacing)
                agent.updateRotation = !ManualPursuitControlsAgentRotation;
            UpdateLocomotionSpeedMultiplier(true, batteryRun);
            SetMotionStateIfChanged(batteryRun ? BundyAnimatorParams.MotionRun : BundyAnimatorParams.MotionWalk);
            return;
        }

        PlayerControllerB huntTarget = GetCurrentHuntTarget();
        if (!RoundReady() || !AgentReadyForMovement() || !IsLivingPlayer(huntTarget))
        {
            UpdateLocomotionSpeedMultiplier(false, false);
            SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
            return;
        }

        if (IsActionLocked())
        {
            // During a lunge keep the leg playback synced to the (fast) lunge velocity so the
            // override-layer run legs don't slide; otherwise neutralize during stationary actions.
            UpdateLocomotionSpeedMultiplier(_lungeActive, _lungeActive);
            return;
        }

        float distance = GetCurrentHuntDistance(huntTarget);
        bool movingByIntent = IsLocomotionIntended() || HasRecentLocomotionIntent();
        if (distance <= StopDistance && !movingByIntent)
        {
            UpdateLocomotionSpeedMultiplier(false, false);
            SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
            return;
        }

        bool running = ShouldRun(huntTarget);
        ApplyGaitSpeed(running);
        agent.angularSpeed = AgentAngularSpeedDegrees;
        agent.acceleration = Mathf.Max(agent.acceleration, AgentAcceleration);
        if (!UsesManualTargetFacing)
            agent.updateRotation = !ManualPursuitControlsAgentRotation;
        UpdateLocomotionSpeedMultiplier(true, running);
        SetMotionStateIfChanged(running ? BundyAnimatorParams.MotionRun : BundyAnimatorParams.MotionWalk);
    }

    // Issue #205: the ONE place agent.speed is chosen. It was assigned from nine sites as
    // `running ? RunSpeed : WalkSpeed`, and the sprint cannot be a tenth special case: its clips are
    // in-place, so the stance foot only stops skating when the agent is actually moving at the speed
    // the cycle was authored for. A single site that missed the sprint would slide his feet for the
    // whole gait.
    //
    // Only the RUNNING phase takes sprint speed. The wind-down deliberately falls back to the run,
    // because the outro is authored at 2.43 m/s in armature units — 4.25 m/s once the 1.75x animator
    // scale is applied, which is ChainsawRunSpeed exactly. The clip is what decelerates him, and it
    // was built to hand him over at the run's speed.
    //
    // Issue #207: the sprint's own speed is not one number. GetSprintGroundSpeed follows the intro's
    // authored acceleration ramp and returns the loop's constant everywhere else — this is called
    // every frame from Update (Core.cs) via ApplyMotionStateFromMovement, not at DoAIInterval, so the
    // ramp is smooth rather than five steps across a one-second intro.
    protected void ApplyGaitSpeed(bool running)
    {
        if (agent == null)
            return;

        agent.speed = IsSprintDrivingGroundSpeed() ? GetSprintGroundSpeed() : (running ? RunSpeed : WalkSpeed);
    }

    private bool IsLocomotionIntended()
    {
        if (!AgentReadyForMovement())
            return false;

        Vector3 velocity = agent.velocity;
        velocity.y = 0f;
        if (velocity.sqrMagnitude > DirectionalMoveDeadband * DirectionalMoveDeadband)
            return true;

        Vector3 desired = agent.desiredVelocity;
        desired.y = 0f;
        if (desired.sqrMagnitude > DirectionalMoveDeadband * DirectionalMoveDeadband)
            return true;

        if (!agent.isStopped && agent.hasPath && agent.remainingDistance > Mathf.Max(0.1f, agent.stoppingDistance + 0.1f))
            return true;

        return false;
    }

    private void HoldLocomotionIntent(float seconds)
    {
        if (!UsesDirectionalLocomotion || seconds <= 0f)
            return;

        _locomotionIntentHoldUntil = Mathf.Max(_locomotionIntentHoldUntil, Time.time + seconds);
    }

    private bool HasRecentLocomotionIntent()
    {
        return UsesDirectionalLocomotion && Time.time < _locomotionIntentHoldUntil;
    }

    private void ResetDirectionalLocomotionSmoothing()
    {
        _directionalVelocitySmoother.Reset();
        _smoothedDirectionalVelocity = Vector3.zero;
        _lastDirectionalSampleFrame = -1;
        _planarSpeedSmoother.Reset();
        _moveX = 0f;
        _moveY = 0f;
        _moveMag = 0f;
    }

    private Vector3 SampleSmoothedPlanarVelocityThisFrame()
    {
        int frame = Time.frameCount;
        if (_lastDirectionalSampleFrame == frame)
            return _smoothedDirectionalVelocity;

        _lastDirectionalSampleFrame = frame;
        Vector3 currentPosition = transform.position;
        _directionalVelocitySmoother.Sample(
            currentPosition.x,
            currentPosition.y,
            currentPosition.z,
            Time.deltaTime,
            out float vx,
            out float vz);
        _smoothedDirectionalVelocity = new Vector3(vx, 0f, vz);
        return _smoothedDirectionalVelocity;
    }

    private void UpdateObservedLocomotionVisuals()
    {
        if (creatureAnimator == null)
            return;

        Vector3 worldVelocity = SampleSmoothedPlanarVelocityThisFrame();
        float observedSpeed = worldVelocity.magnitude;
        bool moving = observedSpeed > DirectionalMoveDeadband;
        bool running = observedSpeed >= Mathf.Max(WalkSpeed + 0.25f, RunSpeed * 0.65f);

        UpdateLocomotionSpeedMultiplierFromSpeed(moving, running, observedSpeed);
        SetMotionStateIfChanged(moving
            ? (running ? BundyAnimatorParams.MotionRun : BundyAnimatorParams.MotionWalk)
            : BundyAnimatorParams.MotionIdle);
        UpdateDirectionalLocomotionFromWorldVelocity(worldVelocity, allowDesiredVelocityFallback: false);
    }

    // Drive the "Speed" float into the Walk/Run states' Speed Multiplier using exponentially
    // smoothed planar speed guarded to step at most once per frame so multiple callers in one
    // Update cannot double-step or pollute the smoother.
    private void UpdateLocomotionSpeedMultiplier(bool moving, bool running)
    {
        if (!UsesLocomotionSpeedMultiplier)
            return;

        float planarSpeed = 0f;
        if (moving)
        {
            Vector3 v = agent != null ? agent.velocity : Vector3.zero;
            planarSpeed = new Vector3(v.x, 0f, v.z).magnitude;
            if (agent != null && planarSpeed <= DirectionalMoveDeadband)
            {
                Vector3 desired = agent.desiredVelocity;
                desired.y = 0f;
                if (desired.sqrMagnitude > v.sqrMagnitude)
                    planarSpeed = desired.magnitude;
            }
        }

        float smoothedSpeed = _planarSpeedSmoother.Sample(Time.frameCount, moving, planarSpeed, Time.deltaTime);
        UpdateLocomotionSpeedMultiplierFromSpeed(moving, running, smoothedSpeed);
    }

    private void UpdateLocomotionSpeedMultiplierFromSpeed(bool moving, bool running, float planarSpeed)
    {
        if (!UsesLocomotionSpeedMultiplier || !HasAnimatorFloatParameter(BundyAnimatorParams.Speed, ref _hasSpeedParameter))
            return;

        float multiplier = 1f;
        bool keepSourcePlayback =
            UsesSourcePackNormalLocomotionPlayback &&
            !_lungeActive &&
            !_finisherLungeActive;

        if (moving && !keepSourcePlayback)
        {
            // Issue #205: the sprint has its own authored cadence. Without this branch a sprinting
            // Bundy divides 7.65 m/s by the RUN's 3.6 and plays the sprint loop at 2.1x.
            float reference = IsSprintDrivingGroundSpeed()
                ? LocomotionSprintClipCadence
                : (running ? LocomotionRunClipCadence : LocomotionWalkClipCadence);
            multiplier = reference > 0.01f ? planarSpeed / reference : 1f;
            multiplier = Mathf.Clamp(multiplier, LocomotionSpeedMultiplierMin, LocomotionSpeedMultiplierMax);
        }

        SetAnimatorFloat(BundyAnimatorParams.SpeedHash, BundyAnimatorParams.Speed, multiplier);
    }

    // Stage 2: drive the LungeLowerBody override layer weight. While lunging AND actually moving fast,
    // the legs run on top of the base-layer swing; as he arrives/stops the weight fades so the base
    // attack's own legs take over (the "stop & recover" feel). Owner-driven; the NetworkAnimator
    // replicates the layer weight to remote clients.
    private void UpdateLungeLayerWeight()
    {
        if (!UsesAttackLunge || creatureAnimator == null)
            return;

        if (_lungeLayerIndex < 0)
        {
            if (_lungeLayerIndex == -2)
                return;

            _lungeLayerIndex = creatureAnimator.GetLayerIndex(LungeLowerBodyLayer);
            if (_lungeLayerIndex < 0)
            {
                _lungeLayerIndex = -2;
                WarnOnce(ref _lungeLayerMissingLogged, $"Animator layer '{LungeLowerBodyLayer}' missing; lunge lower-body override disabled.");
                return;
            }
        }

        float planarSpeed = agent != null
            ? new Vector3(agent.velocity.x, 0f, agent.velocity.z).magnitude
            : 0f;
        float target = (_lungeActive && !_finisherLungeActive && planarSpeed > 1.5f) ? 1f : 0f;
        _lungeLayerWeight = BundyLocomotionSmoothing.StepLungeLayerWeight(
            _lungeLayerWeight,
            target,
            Time.deltaTime);
        creatureAnimator.SetLayerWeight(_lungeLayerIndex, _lungeLayerWeight);
    }

    // Feed the directional blend tree with Bundy's exponentially smoothed planar velocity in his
    // own local frame (right = MoveX, forward = MoveY). Resets cleanly on teleports and spawn.
    private void UpdateDirectionalLocomotion()
    {
        if (!UsesDirectionalLocomotion || creatureAnimator == null)
            return;

        Vector3 worldVelocity = SampleSmoothedPlanarVelocityThisFrame();
        UpdateDirectionalLocomotionFromWorldVelocity(worldVelocity, allowDesiredVelocityFallback: true);
    }

    private void UpdateDirectionalLocomotionFromWorldVelocity(Vector3 worldVelocity, bool allowDesiredVelocityFallback)
    {
        if (!UsesDirectionalLocomotion || creatureAnimator == null)
            return;

        if (!HasAnimatorFloatParameter(BundyAnimatorParams.MoveX, ref _hasMoveXParameter) ||
            !HasAnimatorFloatParameter(BundyAnimatorParams.MoveY, ref _hasMoveYParameter))
            return;

        float actualSpeed = worldVelocity.magnitude;
        UpdateObservedVelocityIdleDemotion(actualSpeed, allowDemotion: allowDesiredVelocityFallback);

        Vector3 headingVelocity = worldVelocity;
        if (allowDesiredVelocityFallback && actualSpeed <= DirectionalMoveDeadband && agent != null)
        {
            Vector3 desired = agent.desiredVelocity;
            desired.y = 0f;
            if (desired.sqrMagnitude > actualSpeed * actualSpeed)
                headingVelocity = desired;
        }

        Vector3 magnitudeVelocity = actualSpeed > DirectionalMoveDeadband ? worldVelocity : headingVelocity;
        Vector3 magnitudeLocalVelocity = transform.InverseTransformDirection(magnitudeVelocity);
        Vector2 localBlendVelocity = new Vector2(magnitudeLocalVelocity.x, magnitudeLocalVelocity.z);
        if (LockDirectionalLocomotionToForward)
            localBlendVelocity = new Vector2(0f, localBlendVelocity.magnitude);
        float axisYaw = _lastMotionState == BundyAnimatorParams.MotionRun
            ? DirectionalRunLocomotionAxisYawDegrees
            : DirectionalLocomotionAxisYawDegrees;
        if (Mathf.Abs(axisYaw) > 0.001f)
            localBlendVelocity = RotatePlanarBlend(localBlendVelocity, axisYaw);

        Vector2 targetBlend = magnitudeVelocity.magnitude <= DirectionalMoveDeadband
            ? Vector2.zero
            : localBlendVelocity;
        targetBlend = KeepDirectionalBlendOffOrigin(targetBlend, axisYaw);
        float maxDelta = Mathf.Max(0.01f, DirectionalLocomotionResponse) * Time.deltaTime;
        _moveX = Mathf.MoveTowards(_moveX, targetBlend.x, maxDelta);
        _moveY = Mathf.MoveTowards(_moveY, targetBlend.y, maxDelta);
        _moveMag = new Vector2(_moveX, _moveY).magnitude;
        SetAnimatorFloat(BundyAnimatorParams.MoveXHash, BundyAnimatorParams.MoveX, _moveX);
        SetAnimatorFloat(BundyAnimatorParams.MoveYHash, BundyAnimatorParams.MoveY, _moveY);
    }

    private void UpdateObservedVelocityIdleDemotion(float observedSpeed, bool allowDemotion)
    {
        if (!UsesObservedVelocityIdleDemotion || IsPostBasicAttackCalmWindowActive())
        {
            ClearObservedVelocityIdleDemotionState();
            return;
        }

        if (observedSpeed > DirectionalMoveDeadband)
        {
            _observedStationarySince = -1f;
            if (!_observedVelocityIdleDemotionActive)
                return;

            _observedVelocityIdleDemotionActive = false;
            int pendingMotionState = _pendingObservedVelocityMotionState;
            _pendingObservedVelocityMotionState = -1;
            if (IsDirectionalLocomotionMotionState(pendingMotionState))
                SetMotionStateIfChanged(pendingMotionState);
            return;
        }

        if (!allowDemotion)
            return;

        if (_observedStationarySince < 0f)
            _observedStationarySince = Time.time;

        if (_observedVelocityIdleDemotionActive)
        {
            UpdateLocomotionSpeedMultiplier(false, false);
            return;
        }

        // The observed hold deliberately ignores HasRecentLocomotionIntent: intent already gets a
        // short grace period from this timer, while renewing it indefinitely would recreate the
        // stationary Walk/Run state this ground-truth gate exists to correct.
        if (Time.time - _observedStationarySince < Mathf.Max(0f, ObservedVelocityIdleDemotionHoldSeconds) ||
            !IsDirectionalLocomotionMotionState(_lastMotionState))
        {
            return;
        }

        _pendingObservedVelocityMotionState = _lastMotionState;
        _observedVelocityIdleDemotionActive = true;
        UpdateLocomotionSpeedMultiplier(false, false);
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);
    }

    private void ClearObservedVelocityIdleDemotionState()
    {
        _observedStationarySince = -1f;
        _observedVelocityIdleDemotionActive = false;
        _pendingObservedVelocityMotionState = -1;
    }

    private Vector2 KeepDirectionalBlendOffOrigin(Vector2 targetBlend, float axisYaw)
    {
        if (targetBlend.sqrMagnitude > 0.000001f)
        {
            _lastNonZeroDirectionalBlend = targetBlend;
            _hasLastNonZeroDirectionalBlend = true;
            return targetBlend;
        }

        if (!IsDirectionalLocomotionMotionState(_lastMotionState))
            return Vector2.zero;

        if (_hasLastNonZeroDirectionalBlend)
            return _lastNonZeroDirectionalBlend;

        Vector2 currentBlend = new Vector2(_moveX, _moveY);
        if (currentBlend.sqrMagnitude > 0.000001f)
        {
            _lastNonZeroDirectionalBlend = currentBlend;
            _hasLastNonZeroDirectionalBlend = true;
            return currentBlend;
        }

        float authoredCadence = _lastMotionState == BundyAnimatorParams.MotionRun
            ? LocomotionRunClipCadence
            : LocomotionWalkClipCadence;
        Vector2 authoredForward = new Vector2(0f, Mathf.Max(DirectionalMoveDeadband, authoredCadence));
        if (Mathf.Abs(axisYaw) > 0.001f)
            authoredForward = RotatePlanarBlend(authoredForward, axisYaw);

        _lastNonZeroDirectionalBlend = authoredForward;
        _hasLastNonZeroDirectionalBlend = true;
        return authoredForward;
    }

    private static bool IsDirectionalLocomotionMotionState(int motionState)
    {
        return motionState == BundyAnimatorParams.MotionWalk ||
            motionState == BundyAnimatorParams.MotionRun;
    }

    private static Vector2 RotatePlanarBlend(Vector2 value, float degrees)
    {
        float radians = degrees * Mathf.Deg2Rad;
        float sin = Mathf.Sin(radians);
        float cos = Mathf.Cos(radians);
        return new Vector2(
            value.x * cos + value.y * sin,
            -value.x * sin + value.y * cos);
    }
}
