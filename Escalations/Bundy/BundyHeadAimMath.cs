using System;

namespace Y4NGZCompany.Escalations.Bundy;

internal struct BundyHeadAimState
{
    internal float SmoothedYawDegrees;
    internal float SmoothedPitchDegrees;

    internal void Reset()
    {
        SmoothedYawDegrees = 0f;
        SmoothedPitchDegrees = 0f;
    }
}

/// <summary>
/// Pure, Unity-free spine-relative partial additive head aim. Scales the look correction to
/// preserve 60% of clip-authored head bob and 100% of authored head roll/cant, clamps within
/// human spine-space limits, and decays smoothed spine-space angles toward zero when disallowed.
/// </summary>
internal static class BundyHeadAimMath
{
    internal const float DefaultYawClampDegrees = 35f;
    internal const float DefaultPitchClampDegrees = 15f;
    internal const float DefaultPartialBlendWeight = 0.40f;
    internal const float DefaultSmoothingSeconds = 0.18f;
    internal const float NeckShareWeight = 0.35f;
    internal const float HeadShareWeight = 0.65f;

    private const float RearFadeStartDegrees = 90f;
    private const float RearFadeEndDegrees = 135f;
    private const float Deg2Rad = (float)(Math.PI / 180.0);
    private const float Rad2Deg = (float)(180.0 / Math.PI);

    internal static void ComputeSpineRelativeTargetOffset(
        BundyIkVec3 toTargetWorld,
        BundyIkVec3 authoredHeadLookWorld,
        BundyIkVec3 spineForward,
        BundyIkVec3 spineUp,
        BundyIkVec3 spineRight,
        float yawClampDegrees,
        float pitchClampDegrees,
        float partialBlendWeight,
        out float targetOffsetYawDegrees,
        out float targetOffsetPitchDegrees)
    {
        targetOffsetYawDegrees = 0f;
        targetOffsetPitchDegrees = 0f;

        if (!BundyIkVec3.IsFinite(toTargetWorld) ||
            !BundyIkVec3.IsFinite(authoredHeadLookWorld) ||
            toTargetWorld.SqrLength < 1e-8f ||
            authoredHeadLookWorld.SqrLength < 1e-8f)
        {
            return;
        }

        BundyHandIkMath.OrthonormalizeFrame(
            spineForward,
            spineUp,
            spineRight,
            out BundyIkVec3 fwd,
            out BundyIkVec3 up,
            out BundyIkVec3 right);

        BundyIkVec3 desired = toTargetWorld * (1f / toTargetWorld.Length);
        BundyIkVec3 authored = authoredHeadLookWorld * (1f / authoredHeadLookWorld.Length);

        float dx = BundyIkVec3.Dot(desired, right);
        float dy = BundyIkVec3.Dot(desired, up);
        float dz = BundyIkVec3.Dot(desired, fwd);
        float desiredYaw = (float)Math.Atan2(dx, dz) * Rad2Deg;
        float desiredHoriz = (float)Math.Sqrt(dx * dx + dz * dz);
        float desiredPitch = (float)Math.Atan2(dy, Math.Max(desiredHoriz, 1e-4f)) * Rad2Deg;

        // Fade out behind the shoulders so the +/-180-degree sign flip at the rear never pops.
        float absDesiredYaw = Math.Abs(desiredYaw);
        float rearFade = absDesiredYaw <= RearFadeStartDegrees
            ? 1f
            : 1f - BundyHandIkMath.Clamp01(
                (absDesiredYaw - RearFadeStartDegrees) / (RearFadeEndDegrees - RearFadeStartDegrees));

        float yawLimit = BundyHandIkMath.Clamp(yawClampDegrees, 0f, 120f);
        float pitchLimit = BundyHandIkMath.Clamp(pitchClampDegrees, 0f, 60f);
        float clampedTargetYaw = BundyHandIkMath.Clamp(desiredYaw, -yawLimit, yawLimit);
        float clampedTargetPitch = BundyHandIkMath.Clamp(desiredPitch, -pitchLimit, pitchLimit);

        float ax = BundyIkVec3.Dot(authored, right);
        float ay = BundyIkVec3.Dot(authored, up);
        float az = BundyIkVec3.Dot(authored, fwd);
        float authoredYaw = (float)Math.Atan2(ax, az) * Rad2Deg;
        float authoredHoriz = (float)Math.Sqrt(ax * ax + az * az);
        float authoredPitch = (float)Math.Atan2(ay, Math.Max(authoredHoriz, 1e-4f)) * Rad2Deg;

        float rawDeltaYaw = DeltaAngleDegrees(authoredYaw, clampedTargetYaw);
        float rawDeltaPitch = clampedTargetPitch - authoredPitch;
        float weight = BundyHandIkMath.Clamp01(partialBlendWeight) * rearFade;

        targetOffsetYawDegrees = BundyHandIkMath.Clamp(rawDeltaYaw, -yawLimit, yawLimit) * weight;
        targetOffsetPitchDegrees = BundyHandIkMath.Clamp(rawDeltaPitch, -pitchLimit, pitchLimit) * weight;
    }

    internal static void StepSmoothedAngles(
        ref BundyHeadAimState state,
        bool allowed,
        bool hasTarget,
        float targetYawDegrees,
        float targetPitchDegrees,
        float deltaTime,
        float smoothingSeconds)
    {
        float goalYaw = allowed && hasTarget ? targetYawDegrees : 0f;
        float goalPitch = allowed && hasTarget ? targetPitchDegrees : 0f;
        float alpha = ComputeDampingAlpha(deltaTime, BundyHandIkMath.Clamp(smoothingSeconds, 0.01f, 2f));

        state.SmoothedYawDegrees += (goalYaw - state.SmoothedYawDegrees) * alpha;
        state.SmoothedPitchDegrees += (goalPitch - state.SmoothedPitchDegrees) * alpha;

        if (!allowed || !hasTarget)
        {
            if (Math.Abs(state.SmoothedYawDegrees) < 0.001f)
                state.SmoothedYawDegrees = 0f;
            if (Math.Abs(state.SmoothedPitchDegrees) < 0.001f)
                state.SmoothedPitchDegrees = 0f;
        }
    }

    internal static float ComputeAuthoredYawDegrees(
        BundyIkVec3 authoredHeadLookWorld,
        BundyIkVec3 spineForward,
        BundyIkVec3 spineUp,
        BundyIkVec3 spineRight)
    {
        if (!BundyIkVec3.IsFinite(authoredHeadLookWorld) || authoredHeadLookWorld.SqrLength < 1e-8f)
            return 0f;

        BundyHandIkMath.OrthonormalizeFrame(
            spineForward,
            spineUp,
            spineRight,
            out BundyIkVec3 fwd,
            out _,
            out BundyIkVec3 right);

        BundyIkVec3 authored = authoredHeadLookWorld * (1f / authoredHeadLookWorld.Length);
        float ax = BundyIkVec3.Dot(authored, right);
        float az = BundyIkVec3.Dot(authored, fwd);
        if (ax * ax + az * az < 1e-8f)
            return 0f;

        return (float)Math.Atan2(ax, az) * Rad2Deg;
    }

    internal static BundyIkQuat BuildSpineSpaceWorldOffset(
        float yawDegrees,
        float pitchDegrees,
        float authoredYawDegrees,
        BundyIkVec3 spineForward,
        BundyIkVec3 spineUp,
        BundyIkVec3 spineRight)
    {
        if (Math.Abs(yawDegrees) < 1e-4f && Math.Abs(pitchDegrees) < 1e-4f)
            return BundyIkQuat.Identity;

        BundyHandIkMath.OrthonormalizeFrame(
            spineForward,
            spineUp,
            spineRight,
            out _,
            out BundyIkVec3 up,
            out BundyIkVec3 right);

        BundyIkQuat yawRot = BundyHandIkMath.AngleAxis(yawDegrees * Deg2Rad, up);
        // Pitch about the post-yaw horizontal head right axis (authored yaw + offset yaw) so
        // pitching a clip-yawed head introduces zero parasitic roll.
        BundyIkQuat totalYawRot = BundyHandIkMath.AngleAxis((authoredYawDegrees + yawDegrees) * Deg2Rad, up);
        BundyIkVec3 pitchedRight = BundyHandIkMath.Rotate(totalYawRot, right);
        BundyIkQuat pitchRot = BundyHandIkMath.AngleAxis(-pitchDegrees * Deg2Rad, pitchedRight);
        return BundyIkQuat.Normalize(pitchRot * yawRot);
    }

    internal static float ComputeDampingAlpha(float deltaTime, float timeConstant)
    {
        if (deltaTime <= 0f)
            return 0f;
        return 1f - (float)Math.Exp(-deltaTime / Math.Max(0.0001f, timeConstant));
    }

    private static float DeltaAngleDegrees(float current, float target)
    {
        float delta = (target - current) % 360f;
        if (delta > 180f)
            delta -= 360f;
        else if (delta < -180f)
            delta += 360f;
        return delta;
    }
}
