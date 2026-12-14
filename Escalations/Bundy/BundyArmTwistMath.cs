using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// Pure, Unity-free singularity-free swing-twist math for the Stranger's four procedural arm
/// twist bones (<c>upperarm_twist_01_l/r</c> and <c>lowerarm_twist_01_l/r</c>).
/// </summary>
internal static class BundyArmTwistMath
{
    internal const float DefaultTwistFactor = 0.5f;
    internal const float MaxTwistCorrectionDegrees = 110f;

    private const float Deg2Rad = (float)(Math.PI / 180.0);
    private const float Rad2Deg = (float)(180.0 / Math.PI);

    /// <summary>
    /// Extracts the shortest-arc signed twist component of <paramref name="delta"/> around
    /// <paramref name="localAxis"/> using quaternion vector projection. Returns identity safely
    /// near 180-degree pure swings and clamps twist magnitude to <paramref name="maxTwistDegrees"/>.
    /// </summary>
    internal static BundyIkQuat ExtractSignedTwist(
        BundyIkQuat delta,
        BundyIkVec3 localAxis,
        float maxTwistDegrees,
        out float signedTwistDegrees)
    {
        signedTwistDegrees = 0f;
        if (!BundyIkQuat.IsFinite(delta) || !BundyIkVec3.IsFinite(localAxis))
            return BundyIkQuat.Identity;

        float axisLen = localAxis.Length;
        if (axisLen < 1e-6f)
            return BundyIkQuat.Identity;

        BundyIkVec3 axis = localAxis * (1f / axisLen);
        BundyIkQuat q = BundyIkQuat.Normalize(delta);
        if (q.W < 0f)
            q = new BundyIkQuat(-q.X, -q.Y, -q.Z, -q.W);

        float proj = q.X * axis.X + q.Y * axis.Y + q.Z * axis.Z;
        double normSq = (double)proj * proj + (double)q.W * q.W;
        if (normSq < 1e-12)
            return BundyIkQuat.Identity;

        double invNorm = 1.0 / Math.Sqrt(normSq);
        double sinHalf = proj * invNorm;
        double cosHalf = q.W * invNorm;
        float rawDegrees = (float)(2.0 * Math.Atan2(sinHalf, cosHalf) * Rad2Deg);
        float limit = maxTwistDegrees > 0f ? maxTwistDegrees : 0f;
        signedTwistDegrees = BundyHandIkMath.Clamp(rawDegrees, -limit, limit);
        return BundyHandIkMath.AngleAxis(signedTwistDegrees * Deg2Rad, axis);
    }

    /// <summary>
    /// Computes <c>upperarm_twist_01</c>'s local rotation as a <c>-factor</c> counter-twist in
    /// <c>upperarm</c> local space, leaving <c>+factor</c> (default 50%) net axial roll relative
    /// to <c>clavicle</c> while preserving non-identity rest local rotations.
    /// </summary>
    internal static BundyIkQuat ComputeUpperArmCounterTwistLocal(
        BundyIkQuat upperarmRestLocalRot,
        BundyIkQuat upperarmCurrentLocalRot,
        BundyIkQuat upperarmTwistRestLocalRot,
        BundyIkVec3 upperarmLocalAxis,
        float factor = DefaultTwistFactor,
        float maxTwistDegrees = MaxTwistCorrectionDegrees)
    {
        if (!BundyIkQuat.IsFinite(upperarmRestLocalRot) ||
            !BundyIkQuat.IsFinite(upperarmCurrentLocalRot) ||
            !BundyIkQuat.IsFinite(upperarmTwistRestLocalRot))
        {
            return BundyIkQuat.Normalize(upperarmTwistRestLocalRot);
        }

        BundyIkQuat deltaUpper = BundyIkQuat.Inverse(upperarmRestLocalRot) * upperarmCurrentLocalRot;
        BundyIkQuat twistUpper = ExtractSignedTwist(deltaUpper, upperarmLocalAxis, maxTwistDegrees, out _);
        BundyIkQuat halfInverse = BundyIkQuat.Slerp(
            BundyIkQuat.Identity,
            BundyIkQuat.Inverse(twistUpper),
            BundyHandIkMath.Clamp01(factor));
        return BundyIkQuat.Normalize(halfInverse * upperarmTwistRestLocalRot);
    }

    /// <summary>
    /// Computes <c>lowerarm_twist_01</c>'s local rotation as <c>+factor</c> (default 50%) of
    /// <c>hand</c>'s axial wrist roll expressed in <c>lowerarm</c> local space while preserving
    /// non-identity rest local rotations.
    /// </summary>
    internal static BundyIkQuat ComputeForearmWristTwistLocal(
        BundyIkQuat handRestLocalRot,
        BundyIkQuat handCurrentLocalRot,
        BundyIkQuat lowerarmTwistRestLocalRot,
        BundyIkVec3 forearmLocalAxis,
        float factor = DefaultTwistFactor,
        float maxTwistDegrees = MaxTwistCorrectionDegrees)
    {
        if (!BundyIkQuat.IsFinite(handRestLocalRot) ||
            !BundyIkQuat.IsFinite(handCurrentLocalRot) ||
            !BundyIkQuat.IsFinite(lowerarmTwistRestLocalRot))
        {
            return BundyIkQuat.Normalize(lowerarmTwistRestLocalRot);
        }

        BundyIkQuat deltaHandInLower = handCurrentLocalRot * BundyIkQuat.Inverse(handRestLocalRot);
        BundyIkQuat twistForearm = ExtractSignedTwist(deltaHandInLower, forearmLocalAxis, maxTwistDegrees, out _);
        BundyIkQuat halfForearm = BundyIkQuat.Slerp(
            BundyIkQuat.Identity,
            twistForearm,
            BundyHandIkMath.Clamp01(factor));
        return BundyIkQuat.Normalize(halfForearm * lowerarmTwistRestLocalRot);
    }
}
