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
    private void UpdateAttackPhase()
    {
        if (_actionKind != ActionKind.Attack)
            return;

        UpdateChainsawBladeHitboxWindow();
        UpdateSawSweepProbe();

        float now = Time.time;
        if (!_attackHitConfirmed && RequiresPhysicalBasicAttackContact && !_activeAttackCountsAsGrab)
        {
            if (TryLatchPhysicalBasicAttackContact("lunge-contact"))
            {
                EnterAttackPhase(AttackPhase.Active, "lunge-contact");
                ResolveBasicAttackImpact("lunge-contact", finalizeMissImmediately: false);
                return;
            }

            if (TryResolveChainsawWallImpact())
                return;

            if (_attackPhase == AttackPhase.Windup && now >= _attackActiveWindowStartAt)
                EnterAttackPhase(AttackPhase.Active, "window start");

            if (_attackPhase == AttackPhase.Active)
            {
                if (now > _attackActiveWindowEndAt)
                {
                    if (TryGetLatchedBasicAttackContactTarget(out _))
                        ResolveBasicAttackImpact("latched-window-contact", finalizeMissImmediately: false);

                    if (!_attackHitConfirmed)
                        FinalizeAttackMiss("active-window-expired", now - _actionStartedAt);
                }
                else
                {
                    ResolveBasicAttackImpact("active-window", finalizeMissImmediately: false);
                }

                if (!_attackHitConfirmed && now >= _attackActiveWindowEndAt && !_actionImpactResolved)
                    FinalizeAttackMiss("active-window-expired", now - _actionStartedAt);
            }
        }

        if (_actionImpactResolved && _attackPhase != AttackPhase.Recovery)
            EnterAttackPhase(AttackPhase.Recovery, "impact resolved");
    }

    private void UpdateChainsawBladeHitboxWindow()
    {
        if (_chainsawBladeHitbox == null)
            return;

        bool shouldBeActive =
            _actionKind == ActionKind.Attack &&
            !_attackHitConfirmed &&
            !_activeAttackCountsAsGrab &&
            RequiresPhysicalBasicAttackContact &&
            Time.time >= _attackActiveWindowStartAt &&
            Time.time <= _attackActiveWindowEndAt;

        if (shouldBeActive && !_chainsawBladeWindowActive)
        {
            _chainsawBladeWindowActive = true;
            _sawBladeContactVictim = null;
            _chainsawBladeHitbox.BeginWindow(_activeAttackIndex, _attackActiveWindowEndAt + BasicAttackContactLatchSeconds);
        }
        else if (!shouldBeActive && _chainsawBladeWindowActive)
        {
            ClearChainsawBladeHitboxWindow("window closed");
        }
    }

    private void ClearChainsawBladeHitboxWindow(string reason)
    {
        if (_chainsawBladeHitbox != null)
            _chainsawBladeHitbox.EndWindow(reason);
        _chainsawBladeWindowActive = false;
    }

    private bool TryResolveChainsawWallImpact()
    {
        if (!CanResolveChainsawWallImpact())
            return false;

        if (Time.time < _attackActiveWindowStartAt)
        {
            if (DebugLogs && Time.time >= _nextWallImpactSuppressedLogAt)
            {
                _nextWallImpactSuppressedLogAt = Time.time + 0.25f;
                LogAnimEvent(
                    nameof(OnAttackImpact),
                    $"wall impact probe suppressed before active window; remaining={_attackActiveWindowStartAt - Time.time:F2}s");
            }

            return false;
        }

        if (!TryGetChainsawWallImpact(out Vector3 hitPoint, out Vector3 hitNormal, out Collider hitCollider, out bool surfaceFound))
            return false;

        ResolveChainsawWallImpact(hitPoint, hitNormal, hitCollider, "chainsaw wall probe", surfaceFound);
        return true;
    }

    private bool CanResolveChainsawWallImpact()
    {
        return !_chainsawWallImpactResolved &&
            _actionKind == ActionKind.Attack &&
            !_attackHitConfirmed &&
            !_actionImpactResolved &&
            !_activeAttackCountsAsGrab &&
            RequiresPhysicalBasicAttackContact &&
            _lungeActive &&
            Time.time >= _actionStartedAt + 0.08f &&
            Time.time >= _lastChainsawWallImpactAt + ChainsawWallImpactCooldownSeconds;
    }

    // surfaceFound false: hitPoint is a stand-in, so the contact carries NoMark and no peer tries a chop mark.
    private void ResolveChainsawWallImpact(Vector3 hitPoint, Vector3 hitNormal, Collider hitCollider, string source, bool surfaceFound)
    {
        _chainsawWallImpactResolved = true;
        _lastChainsawWallImpactAt = Time.time;
        _lungeActive = false;
        _actionImpactResolved = true;
        _actionRecoverResolved = false;
        ClearChainsawBladeHitboxWindow($"chainsaw wall impact: {source}");
        _actionRecoverFallbackAt = Mathf.Max(
            _actionRecoverFallbackAt,
            Time.time + SawStallDwellSeconds);
        ClearBasicAttackContactLatch();
        HoldAgentWithoutReset();

        BeginSawStall(source);
        BundySawContactMaterial material = ClassifySawSurface(hitCollider);
        // A stall holds the contact until the stall or the attack ends; without the stall cycle it is a short hold.
        BundySawContactFlags impactFlags = _sawStalled ? BundySawContactFlags.Impact | BundySawContactFlags.Stalled : BundySawContactFlags.Impact;
        if (!surfaceFound)
            impactFlags |= BundySawContactFlags.NoMark;
        SetSawContactServer(
            SawContactSource.WallImpact,
            material,
            hitPoint,
            hitNormal,
            _sawStalled ? 0f : BundySawContactSender.WallHoldSecondsWithoutStall,
            impactFlags);
        EnterAttackPhase(AttackPhase.Recovery, "chainsaw wall impact");
        LogAnimEvent(
            nameof(OnAttackImpact),
            $"chainsaw wall impact miss; source={source}, collider={ColliderLabel(hitCollider)}, material={material}, point={FormatVector(hitPoint)}, normal={FormatVector(hitNormal)}");
    }

    private bool TryGetChainsawWallImpact(out Vector3 hitPoint, out Vector3 hitNormal, out Collider hitCollider, out bool surfaceFound)
    {
        hitPoint = Vector3.zero;
        hitNormal = -transform.forward;
        hitCollider = null;
        surfaceFound = false;

        Vector3 direction = GetCommittedAttackDirection();
        if (direction.sqrMagnitude < 0.001f)
            return false;

        Vector3 origin = transform.position +
            Vector3.up * BasicAttackContactVerticalOffset +
            direction * BasicAttackContactForwardOffset;
        float radius = ChainsawWallImpactProbeRadius;

        if (TryGetRuntimeChainsawBounds(out Bounds sawBounds))
        {
            Vector3 reachPoint = transform.position +
                Vector3.up * BasicAttackContactVerticalOffset +
                direction * MaxPhysicalBasicAttackRootReach;
            origin = sawBounds.ClosestPoint(reachPoint);
            radius = Mathf.Clamp(
                Mathf.Min(sawBounds.extents.x, Mathf.Min(sawBounds.extents.y, sawBounds.extents.z)) * 0.85f,
                0.16f,
                ChainsawWallImpactProbeRadius);
        }

        // 2026-08-04 audit fix (#284): probe the room/collider/default layers instead of ~0 so the
        // sweep stops paying for trigger-heavy layers; IsChainsawWallImpactSurface still post-filters.
        int mask = GetWorldCollisionMask();
        Vector3 castOrigin = origin - direction * 0.12f;
        float castDistance = ChainsawWallImpactProbeDistance + 0.12f;
        int hitCount = Physics.SphereCastNonAlloc(
            castOrigin,
            radius,
            direction,
            ChainsawWallImpactHits,
            castDistance,
            mask,
            QueryTriggerInteraction.Ignore);

        int bestIndex = -1;
        float bestDistance = float.PositiveInfinity;
        RaycastHit best = default;
        for (int i = 0; i < hitCount; i++)
        {
            RaycastHit candidate = ChainsawWallImpactHits[i];
            ChainsawWallImpactHits[i] = default;
            if (!IsChainsawWallImpactSurface(candidate.collider, candidate.normal, direction))
                continue;

            if (candidate.distance >= bestDistance)
                continue;

            bestDistance = candidate.distance;
            bestIndex = i;
            best = candidate;
        }

        if (bestIndex < 0)
            return false;

        // A cast that started inside the wall whose surface cannot be recovered still strikes it; its effects
        // sit at the cast origin, facing back along the swing.
        surfaceFound = TryGetCastHitSurface(best, castOrigin, direction, castDistance, out Vector3 point, out Vector3 normal);
        hitPoint = surfaceFound ? point : castOrigin;
        hitNormal = surfaceFound && normal.sqrMagnitude > 0.001f ? normal.normalized : -direction;
        hitCollider = best.collider;
        return true;
    }

    private Vector3 GetCommittedAttackDirection()
    {
        Vector3 direction = LungeAimActive && _hasLungeAttackDirection
            ? _lungeAttackDirection
            : LungeAimActive
            ? _lungeTargetPoint - transform.position
            : transform.forward;
        direction.y = 0f;
        if (direction.sqrMagnitude < 0.001f)
            direction = transform.forward;
        direction.y = 0f;
        if (direction.sqrMagnitude < 0.001f)
            direction = Vector3.forward;

        return direction.normalized;
    }

    private bool IsChainsawWallImpactSurface(Collider collider, Vector3 hitNormal, Vector3 attackDirection)
    {
        if (!IsBundyMovementBlockingCollider(collider))
            return false;

        Vector3 normal = hitNormal.sqrMagnitude > 0.001f ? hitNormal.normalized : -attackDirection;
        if (Mathf.Abs(normal.y) > ChainsawWallImpactMaxVerticalNormal)
            return false;

        Vector3 planarNormal = normal;
        planarNormal.y = 0f;
        Vector3 planarAttack = attackDirection;
        planarAttack.y = 0f;
        if (planarNormal.sqrMagnitude < 0.001f || planarAttack.sqrMagnitude < 0.001f)
            return false;

        float facingDot = Vector3.Dot(planarNormal.normalized, -planarAttack.normalized);
        if (facingDot < ChainsawWallImpactMinFacingDot)
            return false;

        return true;
    }

    private void EnterAttackPhase(AttackPhase phase, string source)
    {
        if (_attackPhase == phase)
            return;

        _attackPhase = phase;
        if (phase == AttackPhase.Active)
            _hasLastAttackContactPoint = false;
        else if (phase == AttackPhase.Recovery)
            BeginAttackRecoveryHold(source);

        if (DebugLogs)
            LogDiagnostic($"BundyAttackPhase phase={phase}, source={source}, activeWindow=({_attackActiveWindowStartAt - Time.time:F2},{_attackActiveWindowEndAt - Time.time:F2}), lunge={_lungeActive}, finisherLunge={_finisherLungeActive}");
    }

    private void BeginAttackRecoveryHold(string source)
    {
        if (_actionKind != ActionKind.Attack)
            return;

        bool wasLunging = _lungeActive || _finisherLungeActive;
        _lungeActive = false;
        _finisherLungeActive = false;
        ClearLungeAim();

        // A spin in its walking advance keeps closing on the victim through the recovery, capped at
        // walk speed from this frame so the opener's lunge speed does not carry into the advance.
        if (IsSpinAdvanceActive())
        {
            if (agent != null && agent.enabled && agent.isOnNavMesh)
                agent.speed = Mathf.Min(agent.speed, Mathf.Max(1f, WalkSpeed));
        }
        else
        {
            HoldAgentWithoutReset();
        }
        UpdateLocomotionSpeedMultiplier(false, false);
        SetMotionStateIfChanged(BundyAnimatorParams.MotionIdle);

        if (DebugLogs)
        {
            LogDiagnostic(
                $"BundyAttackRecoveryHold source={source}, wasLunging={wasLunging}, " +
                $"agentStopped={(agent != null && agent.enabled && agent.isOnNavMesh ? agent.isStopped.ToString() : "<n/a>")}");
        }
    }

}
