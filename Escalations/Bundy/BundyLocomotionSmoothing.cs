using System;

namespace Y4NGZCompany.Escalations.Bundy;

internal struct BundyPlanarVelocitySmoother
{
    internal bool HasLastPosition;
    internal float LastX;
    internal float LastY;
    internal float LastZ;
    internal float VelocityX;
    internal float VelocityZ;

    internal void Reset()
    {
        HasLastPosition = false;
        LastX = 0f;
        LastY = 0f;
        LastZ = 0f;
        VelocityX = 0f;
        VelocityZ = 0f;
    }

    internal void Sample(
        float posX,
        float posY,
        float posZ,
        float deltaTime,
        out float outVelX,
        out float outVelZ)
    {
        if (!HasLastPosition)
        {
            LastX = posX;
            LastY = posY;
            LastZ = posZ;
            HasLastPosition = true;
            VelocityX = 0f;
            VelocityZ = 0f;
            outVelX = 0f;
            outVelZ = 0f;
            return;
        }

        float dx = posX - LastX;
        float dy = posY - LastY;
        float dz = posZ - LastZ;
        LastX = posX;
        LastY = posY;
        LastZ = posZ;

        if (dx * dx + dy * dy + dz * dz > BundyLocomotionSmoothing.TeleportResetSqrDistance)
        {
            VelocityX = 0f;
            VelocityZ = 0f;
            outVelX = 0f;
            outVelZ = 0f;
            return;
        }

        if (deltaTime <= 0.0001f)
        {
            outVelX = VelocityX;
            outVelZ = VelocityZ;
            return;
        }

        float rawVx = dx / deltaTime;
        float rawVz = dz / deltaTime;
        float alpha = BundyLocomotionSmoothing.ComputeAlpha(
            deltaTime,
            BundyLocomotionSmoothing.VelocitySmoothingTimeConstantSeconds);
        VelocityX += (rawVx - VelocityX) * alpha;
        VelocityZ += (rawVz - VelocityZ) * alpha;
        outVelX = VelocityX;
        outVelZ = VelocityZ;
    }
}

internal struct BundyPlanarSpeedSmoother
{
    internal bool Initialized;
    internal float Value;
    internal int LastSampleFrame;

    internal void Reset()
    {
        Initialized = false;
        Value = 0f;
        LastSampleFrame = -1;
    }

    /// <summary>
    /// Steps the smoothed planar speed at most once per frame. Subsequent calls in the same
    /// <paramref name="frameCount"/> return the already-stepped value (or 0 when
    /// <paramref name="moving"/> is false) without double-stepping or overwriting state.
    /// </summary>
    internal float Sample(int frameCount, bool moving, float targetSpeed, float deltaTime)
    {
        if (!moving)
        {
            if (LastSampleFrame != frameCount)
            {
                LastSampleFrame = frameCount;
                Value = BundyLocomotionSmoothing.SmoothScalar(
                    Value,
                    0f,
                    deltaTime,
                    BundyLocomotionSmoothing.VelocitySmoothingTimeConstantSeconds,
                    ref Initialized);
                if (Value < 0.001f)
                    Value = 0f;
            }
            return 0f;
        }

        if (LastSampleFrame != frameCount)
        {
            LastSampleFrame = frameCount;
            Value = BundyLocomotionSmoothing.SmoothScalar(
                Value,
                Math.Max(0f, targetSpeed),
                deltaTime,
                BundyLocomotionSmoothing.VelocitySmoothingTimeConstantSeconds,
                ref Initialized);
        }

        return Value;
    }
}

/// <summary>
/// Pure, Unity-free locomotion parameter smoothing, lunge override fade timing, and movement turn
/// defaults shared between runtime AI and headless regression suites.
/// </summary>
internal static class BundyLocomotionSmoothing
{
    internal const float VelocitySmoothingTimeConstantSeconds = 0.08f;
    internal const float TeleportResetSqrDistance = 4f;
    internal const float LungeLowerBodyEnterSeconds = 0.12f;
    internal const float LungeLowerBodyExitSeconds = 0.22f;
    internal const float DefaultAttackVisualExitBlendSeconds = 0.20f;
    internal const bool TurnClipsCanInterruptChainsawMovement = false;
    internal const float StationaryTurnClipMaxSpeedSqr = 0.09f;
    // Unified V3 chainsaw 8-way BlendTrees in bundy.bundle align Forward to 0 deg (+Y),
    // with Walk* authored at 1.40 m/s cadence and Run* authored at 4.25 m/s cadence.
    internal const float ChainsawWalkAxisYawDegrees = 0f;
    internal const float ChainsawRunAxisYawDegrees = 0f;
    internal const float ChainsawWalkClipCadence = 1.4f;
    internal const float ChainsawRunClipCadence = 4.25f;

    /// <summary>
    /// Decides whether a turn one-shot may fire and lock root sync. When
    /// <paramref name="canInterruptMovement"/> is false, pursuit launches and active movement
    /// rotate smoothly via root yaw while genuinely stationary idle pivots remain eligible.
    /// </summary>
    internal static bool CanPlayTurnClip(
        bool turnClipsEnabled,
        bool canInterruptMovement,
        bool isPursuitLaunch,
        bool locomotionIntended,
        float planarVelocitySqr,
        float planarDesiredVelocitySqr)
    {
        if (!turnClipsEnabled)
            return false;

        if (canInterruptMovement)
            return true;

        if (isPursuitLaunch || locomotionIntended)
            return false;

        return planarVelocitySqr <= StationaryTurnClipMaxSpeedSqr &&
            planarDesiredVelocitySqr <= StationaryTurnClipMaxSpeedSqr;
    }

    internal static float ComputeAlpha(float deltaTime, float timeConstant)
    {
        if (deltaTime <= 0f)
            return 0f;
        return 1f - (float)Math.Exp(-deltaTime / Math.Max(0.0001f, timeConstant));
    }

    internal static float SmoothScalar(
        float current,
        float target,
        float deltaTime,
        float timeConstant,
        ref bool initialized)
    {
        if (!initialized)
        {
            initialized = true;
            return target;
        }

        float alpha = ComputeAlpha(deltaTime, timeConstant);
        return current + (target - current) * alpha;
    }

    internal static float StepLungeLayerWeight(float current, float target, float deltaTime)
    {
        float duration = target < current ? LungeLowerBodyExitSeconds : LungeLowerBodyEnterSeconds;
        float maxDelta = Math.Max(0f, deltaTime) / Math.Max(0.001f, duration);
        float delta = target - current;
        if (Math.Abs(delta) <= maxDelta)
            return target;
        return current + Math.Sign(delta) * maxDelta;
    }
}
