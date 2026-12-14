using System;

namespace Y4NGZCompany.Escalations.Bundy;

internal readonly struct BundyIkVec3
{
    internal readonly float X;
    internal readonly float Y;
    internal readonly float Z;

    internal BundyIkVec3(float x, float y, float z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    internal float SqrLength => X * X + Y * Y + Z * Z;
    internal float Length => (float)Math.Sqrt(SqrLength);

    public static BundyIkVec3 operator +(BundyIkVec3 a, BundyIkVec3 b) => new BundyIkVec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static BundyIkVec3 operator -(BundyIkVec3 a, BundyIkVec3 b) => new BundyIkVec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static BundyIkVec3 operator -(BundyIkVec3 v) => new BundyIkVec3(-v.X, -v.Y, -v.Z);
    public static BundyIkVec3 operator *(BundyIkVec3 v, float s) => new BundyIkVec3(v.X * s, v.Y * s, v.Z * s);
    public static BundyIkVec3 operator *(float s, BundyIkVec3 v) => new BundyIkVec3(v.X * s, v.Y * s, v.Z * s);

    internal static float Dot(BundyIkVec3 a, BundyIkVec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    internal static BundyIkVec3 Cross(BundyIkVec3 a, BundyIkVec3 b) => new BundyIkVec3(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);

    internal static float Distance(BundyIkVec3 a, BundyIkVec3 b) => (a - b).Length;

    internal static bool IsFinite(BundyIkVec3 v) =>
        !float.IsNaN(v.X) && !float.IsInfinity(v.X) &&
        !float.IsNaN(v.Y) && !float.IsInfinity(v.Y) &&
        !float.IsNaN(v.Z) && !float.IsInfinity(v.Z);
}

internal readonly struct BundyIkQuat
{
    internal static readonly BundyIkQuat Identity = new BundyIkQuat(0f, 0f, 0f, 1f);

    internal readonly float X;
    internal readonly float Y;
    internal readonly float Z;
    internal readonly float W;

    internal BundyIkQuat(float x, float y, float z, float w)
    {
        X = x;
        Y = y;
        Z = z;
        W = w;
    }

    internal static bool IsFinite(BundyIkQuat q) =>
        !float.IsNaN(q.X) && !float.IsInfinity(q.X) &&
        !float.IsNaN(q.Y) && !float.IsInfinity(q.Y) &&
        !float.IsNaN(q.Z) && !float.IsInfinity(q.Z) &&
        !float.IsNaN(q.W) && !float.IsInfinity(q.W);

    public static BundyIkQuat operator *(BundyIkQuat a, BundyIkQuat b) => new BundyIkQuat(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    internal static float Dot(BundyIkQuat a, BundyIkQuat b) =>
        a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

    internal static BundyIkQuat Normalize(BundyIkQuat q)
    {
        double normSq = (double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W;
        if (normSq < 1e-12 || double.IsNaN(normSq) || double.IsInfinity(normSq))
            return Identity;
        float inv = (float)(1.0 / Math.Sqrt(normSq));
        return new BundyIkQuat(q.X * inv, q.Y * inv, q.Z * inv, q.W * inv);
    }

    internal static BundyIkQuat Inverse(BundyIkQuat q)
    {
        BundyIkQuat unit = Normalize(q);
        return new BundyIkQuat(-unit.X, -unit.Y, -unit.Z, unit.W);
    }

    internal static float AngleDegrees(BundyIkQuat a, BundyIkQuat b)
    {
        BundyIkQuat diff = Inverse(a) * Normalize(b);
        double sinHalf = Math.Sqrt((double)diff.X * diff.X + (double)diff.Y * diff.Y + (double)diff.Z * diff.Z);
        double cosHalf = Math.Abs((double)diff.W);
        return (float)(2.0 * Math.Atan2(sinHalf, cosHalf) * (180.0 / Math.PI));
    }

    internal static BundyIkQuat Slerp(BundyIkQuat a, BundyIkQuat b, float t)
    {
        float clampedT = t <= 0f ? 0f : (t >= 1f ? 1f : t);
        BundyIkQuat na = Normalize(a);
        BundyIkQuat nb = Normalize(b);
        double dot = Dot(na, nb);
        if (dot < 0.0)
        {
            nb = new BundyIkQuat(-nb.X, -nb.Y, -nb.Z, -nb.W);
            dot = -dot;
        }

        if (dot > 0.999995)
        {
            return Normalize(new BundyIkQuat(
                na.X + (nb.X - na.X) * clampedT,
                na.Y + (nb.Y - na.Y) * clampedT,
                na.Z + (nb.Z - na.Z) * clampedT,
                na.W + (nb.W - na.W) * clampedT));
        }

        double theta = Math.Acos(Math.Min(1.0, dot));
        double sinTheta = Math.Sin(theta);
        float w0 = (float)(Math.Sin((1.0 - clampedT) * theta) / sinTheta);
        float w1 = (float)(Math.Sin(clampedT * theta) / sinTheta);
        return Normalize(new BundyIkQuat(
            na.X * w0 + nb.X * w1,
            na.Y * w0 + nb.Y * w1,
            na.Z * w0 + nb.Z * w1,
            na.W * w0 + nb.W * w1));
    }
}

internal readonly struct BundyTwoBoneIkResult
{
    internal readonly bool Solved;
    internal readonly BundyIkVec3 ClampedTarget;
    internal readonly BundyIkVec3 DesiredElbow;
    internal readonly BundyIkVec3 AnatomicalPole;
    internal readonly BundyIkVec3 ProjectedPole;
    internal readonly BundyIkQuat UpperDeltaRotation;
    internal readonly BundyIkQuat LowerDeltaRotation;
    internal readonly float FlexionDegrees;
    internal readonly float UpperArmTwistDegrees;

    internal BundyTwoBoneIkResult(
        bool solved,
        BundyIkVec3 clampedTarget,
        BundyIkVec3 desiredElbow,
        BundyIkVec3 anatomicalPole,
        BundyIkVec3 projectedPole,
        BundyIkQuat upperDeltaRotation,
        BundyIkQuat lowerDeltaRotation,
        float flexionDegrees,
        float upperArmTwistDegrees)
    {
        Solved = solved;
        ClampedTarget = clampedTarget;
        DesiredElbow = desiredElbow;
        AnatomicalPole = anatomicalPole;
        ProjectedPole = projectedPole;
        UpperDeltaRotation = upperDeltaRotation;
        LowerDeltaRotation = lowerDeltaRotation;
        FlexionDegrees = flexionDegrees;
        UpperArmTwistDegrees = upperArmTwistDegrees;
    }
}

/// <summary>
/// Anatomical pole-vector and hinge-constrained two-bone arm IK solver (#2210 D3).
/// Pure math (zero UnityEngine dependency) so headless tests prove exact bone lengths,
/// strictly positive anatomical elbow flexion, and posterior-lateral pole orientation
/// across the full sphere including collinear and hyperextended input seeds.
/// </summary>
internal static class BundyHandIkMath
{
    /// <summary>Human elbow cannot hyperextend past 0 deg; keep strict positive flexion.</summary>
    internal const float MinFlexionDegrees = 5f;

    /// <summary>Anatomical flexion ceiling so the forearm never folds through the biceps.</summary>
    internal const float MaxFlexionDegrees = 150f;

    /// <summary>Maximum axial humeral twist used to align the elbow hinge plane without deltoid candy-wrap.</summary>
    internal const float MaxUpperArmTwistDegrees = 45f;

    // Anatomical pole weights in upper-body space: posterior (-forward), lateral (±right), downward (-up).
    private const float BasePolePosteriorWeight = 0.70f;
    private const float BasePoleLateralWeight = 0.55f;
    private const float BasePoleDownwardWeight = 0.45f;

    // Orthogonal fallback pole (lateral-downward, linearly independent of base pole) when target is collinear with base pole.
    private const float FallbackPoleLateralWeight = 0.80f;
    private const float FallbackPoleDownwardWeight = 0.60f;

    // Gentle animated-elbow blend, applied ONLY when the animated elbow itself sits strictly in the valid pole cone.
    private const float ValidAnimatedPoleMinDot = 0.25f;
    private const float MaxAnimatedPoleBlendWeight = 0.35f;

    private const float Deg2Rad = (float)(Math.PI / 180.0);
    private const float Rad2Deg = (float)(180.0 / Math.PI);

    internal static void ComputeReachLimits(float upperLen, float lowerLen, out float minReach, out float maxReach)
    {
        double l1 = upperLen;
        double l2 = lowerLen;
        double sumSq = l1 * l1 + l2 * l2;
        double twoProd = 2.0 * l1 * l2;

        // Law of cosines for exterior flexion angle theta in [MinFlexionDegrees, MaxFlexionDegrees]:
        // d^2 = L1^2 + L2^2 + 2 * L1 * L2 * cos(theta).
        double minSq = sumSq + twoProd * Math.Cos(MaxFlexionDegrees * Deg2Rad);
        double maxSq = sumSq + twoProd * Math.Cos(MinFlexionDegrees * Deg2Rad);

        float geomMin = Math.Abs(upperLen - lowerLen) + 1e-4f;
        float geomMax = upperLen + lowerLen - 1e-4f;

        minReach = Clamp((float)Math.Sqrt(Math.Max(0.0, minSq)), geomMin, geomMax);
        maxReach = Clamp((float)Math.Sqrt(Math.Max(0.0, maxSq)), minReach, geomMax);
    }

    internal static BundyIkVec3 ComputeAnatomicalPole(
        BundyIkVec3 chestForward,
        BundyIkVec3 chestUp,
        BundyIkVec3 chestRight,
        bool isRightArm)
    {
        OrthonormalizeFrame(chestForward, chestUp, chestRight, out BundyIkVec3 fwd, out BundyIkVec3 up, out BundyIkVec3 right);
        float lateralSign = isRightArm ? 1f : -1f;
        BundyIkVec3 raw = (-BasePolePosteriorWeight * fwd) +
            (BasePoleLateralWeight * lateralSign * right) -
            (BasePoleDownwardWeight * up);
        return NormalizeOr(raw, -fwd);
    }

    internal static BundyTwoBoneIkResult SolveTwoBoneArm(
        BundyIkVec3 shoulder,
        BundyIkVec3 currentElbow,
        BundyIkVec3 currentHand,
        BundyIkVec3 target,
        float upperLen,
        float lowerLen,
        BundyIkVec3 chestForward,
        BundyIkVec3 chestUp,
        BundyIkVec3 chestRight,
        bool isRightArm)
    {
        if (upperLen < 1e-4f || lowerLen < 1e-4f ||
            !BundyIkVec3.IsFinite(shoulder) ||
            !BundyIkVec3.IsFinite(currentElbow) ||
            !BundyIkVec3.IsFinite(currentHand) ||
            !BundyIkVec3.IsFinite(target))
        {
            return default;
        }

        BundyIkVec3 curUpper = currentElbow - shoulder;
        BundyIkVec3 curLower = currentHand - currentElbow;
        if (curUpper.Length < 1e-4f || curLower.Length < 1e-4f)
            return default;

        OrthonormalizeFrame(chestForward, chestUp, chestRight, out BundyIkVec3 fwd, out BundyIkVec3 up, out BundyIkVec3 right);
        float lateralSign = isRightArm ? 1f : -1f;

        ComputeReachLimits(upperLen, lowerLen, out float minReach, out float maxReach);

        BundyIkVec3 toTarget = target - shoulder;
        float rawDistance = toTarget.Length;
        BundyIkVec3 dir = rawDistance > 1e-5f ? toTarget * (1f / rawDistance) : fwd;
        float clampedDistance = Clamp(rawDistance, minReach, maxReach);
        BundyIkVec3 clampedTarget = shoulder + dir * clampedDistance;

        // 1. Anatomical posterior-lateral-downward pole in upper-body space.
        BundyIkVec3 basePole = NormalizeOr(
            (-BasePolePosteriorWeight * fwd) +
            (BasePoleLateralWeight * lateralSign * right) -
            (BasePoleDownwardWeight * up),
            -fwd);

        BundyIkVec3 fallbackPole = NormalizeOr(
            (FallbackPoleLateralWeight * lateralSign * right) -
            (FallbackPoleDownwardWeight * up),
            lateralSign * right);

        // 2. Project anatomical pole perpendicular to the shoulder-to-target axis, with deterministic
        // orthogonal fallback when target is collinear with the primary pole.
        BundyIkVec3 projectedBase = basePole - dir * BundyIkVec3.Dot(basePole, dir);
        float projectedBaseLen = projectedBase.Length;

        BundyIkVec3 projectedFallback = fallbackPole - dir * BundyIkVec3.Dot(fallbackPole, dir);
        if (projectedFallback.Length < 1e-4f)
            projectedFallback = (-fwd) - dir * BundyIkVec3.Dot(-fwd, dir);
        if (projectedFallback.Length < 1e-4f)
            projectedFallback = AnyPerpendicular(dir);
        projectedFallback = NormalizeOr(projectedFallback, AnyPerpendicular(dir));

        bool basePoleUsable = projectedBaseLen > 0.05f;
        BundyIkVec3 anatomicalPole = basePoleUsable
            ? projectedBase * (1f / projectedBaseLen)
            : projectedFallback;

        // Blend gently with the animated elbow ONLY when the animated elbow is itself anatomically
        // valid (strictly on the pole half-space, never flipped anteriorly or hyperextended).
        BundyIkVec3 finalPole = anatomicalPole;
        BundyIkVec3 animOffset = curUpper - dir * BundyIkVec3.Dot(curUpper, dir);
        float animOffsetLen = animOffset.Length;
        if (animOffsetLen > 1e-4f)
        {
            BundyIkVec3 animPole = animOffset * (1f / animOffsetLen);
            float animPoleDot = BundyIkVec3.Dot(animPole, anatomicalPole);
            bool animInAnatomicalHalfSpace = animPoleDot > ValidAnimatedPoleMinDot &&
                (!basePoleUsable || BundyIkVec3.Dot(animPole, basePole) > 0f);
            if (animInAnatomicalHalfSpace)
            {
                float blend = MaxAnimatedPoleBlendWeight *
                    Clamp01((animPoleDot - ValidAnimatedPoleMinDot) / (1f - ValidAnimatedPoleMinDot));
                finalPole = NormalizeOr(anatomicalPole * (1f - blend) + animPole * blend, anatomicalPole);
            }
        }

        // Re-orthogonalize against dir so the bend plane is numerically exact.
        finalPole = NormalizeOr(finalPole - dir * BundyIkVec3.Dot(finalPole, dir), anatomicalPole);

        // 3. Solve triangle on the STRICT anatomical pole side (+finalPole, never picking a flipped elbowB).
        float along = (upperLen * upperLen - lowerLen * lowerLen + clampedDistance * clampedDistance) /
            (2f * clampedDistance);
        float heightSq = upperLen * upperLen - along * along;
        float height = (float)Math.Sqrt(Math.Max(0f, heightSq));
        BundyIkVec3 desiredElbow = shoulder + dir * along + finalPole * height;

        // 4. Compute bone delta rotations while aligning the elbow hinge plane with bounded humeral twist.
        BundyIkVec3 desiredUpper = desiredElbow - shoulder;
        BundyIkVec3 desiredLower = clampedTarget - desiredElbow;
        BundyIkVec3 desiredUpperDir = NormalizeOr(desiredUpper, dir);
        BundyIkVec3 hingeAxis = NormalizeOr(BundyIkVec3.Cross(dir, finalPole), up);

        BundyIkQuat upperSwing = FromToRotation(curUpper, desiredUpper, hingeAxis);
        BundyIkVec3 midLower = Rotate(upperSwing, curLower);

        BundyIkQuat upperTwist = BundyIkQuat.Identity;
        float appliedTwistDeg = 0f;
        BundyIkVec3 perpMidLower = midLower - desiredUpperDir * BundyIkVec3.Dot(midLower, desiredUpperDir);
        BundyIkVec3 perpDesiredLower = desiredLower - desiredUpperDir * BundyIkVec3.Dot(desiredLower, desiredUpperDir);
        if (perpMidLower.Length > 0.05f * lowerLen && perpDesiredLower.Length > 1e-5f)
        {
            BundyIkVec3 midDir = perpMidLower * (1f / perpMidLower.Length);
            BundyIkVec3 desDir = perpDesiredLower * (1f / perpDesiredLower.Length);
            float cosAngle = Clamp(BundyIkVec3.Dot(midDir, desDir), -1f, 1f);
            float sinAngle = BundyIkVec3.Dot(BundyIkVec3.Cross(midDir, desDir), desiredUpperDir);
            float signedAngleDeg = (float)Math.Atan2(sinAngle, cosAngle) * Rad2Deg;
            appliedTwistDeg = Clamp(signedAngleDeg, -MaxUpperArmTwistDegrees, MaxUpperArmTwistDegrees);
            upperTwist = AngleAxis(appliedTwistDeg * Deg2Rad, desiredUpperDir);
        }

        BundyIkQuat upperDelta = NormalizeQuat(upperTwist * upperSwing);
        BundyIkVec3 postUpperLower = Rotate(upperDelta, curLower);
        BundyIkQuat lowerDelta = FromToRotation(postUpperLower, desiredLower, hingeAxis);

        float flexionDeg = ComputeFlexionDegrees(shoulder, desiredElbow, clampedTarget);

        return new BundyTwoBoneIkResult(
            solved: true,
            clampedTarget: clampedTarget,
            desiredElbow: desiredElbow,
            anatomicalPole: anatomicalPole,
            projectedPole: finalPole,
            upperDeltaRotation: upperDelta,
            lowerDeltaRotation: lowerDelta,
            flexionDegrees: flexionDeg,
            upperArmTwistDegrees: appliedTwistDeg);
    }

    internal static float ComputeFlexionDegrees(BundyIkVec3 shoulder, BundyIkVec3 elbow, BundyIkVec3 hand)
    {
        BundyIkVec3 upper = elbow - shoulder;
        BundyIkVec3 lower = hand - elbow;
        float uLen = upper.Length;
        float lLen = lower.Length;
        if (uLen < 1e-6f || lLen < 1e-6f)
            return 0f;

        float cosTheta = Clamp(BundyIkVec3.Dot(upper * (1f / uLen), lower * (1f / lLen)), -1f, 1f);
        return (float)Math.Acos(cosTheta) * Rad2Deg;
    }

    internal static BundyIkVec3 Rotate(BundyIkQuat q, BundyIkVec3 v)
    {
        BundyIkVec3 qv = new BundyIkVec3(q.X, q.Y, q.Z);
        BundyIkVec3 t = 2f * BundyIkVec3.Cross(qv, v);
        return v + q.W * t + BundyIkVec3.Cross(qv, t);
    }

    internal static BundyIkQuat FromToRotation(BundyIkVec3 from, BundyIkVec3 to, BundyIkVec3 fallbackAxis)
    {
        float fLen = from.Length;
        float tLen = to.Length;
        if (fLen < 1e-6f || tLen < 1e-6f)
            return BundyIkQuat.Identity;

        BundyIkVec3 a = from * (1f / fLen);
        BundyIkVec3 b = to * (1f / tLen);
        float dot = Clamp(BundyIkVec3.Dot(a, b), -1f, 1f);
        if (dot >= 1f - 1e-6f)
            return BundyIkQuat.Identity;

        if (dot <= -1f + 1e-6f)
        {
            BundyIkVec3 axis = fallbackAxis - a * BundyIkVec3.Dot(fallbackAxis, a);
            if (axis.SqrLength < 1e-6f)
                axis = AnyPerpendicular(a);
            axis = NormalizeOr(axis, AnyPerpendicular(a));
            return new BundyIkQuat(axis.X, axis.Y, axis.Z, 0f);
        }

        BundyIkVec3 cross = BundyIkVec3.Cross(a, b);
        return NormalizeQuat(new BundyIkQuat(cross.X, cross.Y, cross.Z, 1f + dot));
    }

    internal static BundyIkQuat AngleAxis(float angleRadians, BundyIkVec3 axis)
    {
        float len = axis.Length;
        if (len < 1e-6f || Math.Abs(angleRadians) < 1e-7f)
            return BundyIkQuat.Identity;

        BundyIkVec3 u = axis * (1f / len);
        float half = angleRadians * 0.5f;
        float s = (float)Math.Sin(half);
        float c = (float)Math.Cos(half);
        return NormalizeQuat(new BundyIkQuat(u.X * s, u.Y * s, u.Z * s, c));
    }

    internal static void OrthonormalizeFrame(
        BundyIkVec3 forward,
        BundyIkVec3 up,
        BundyIkVec3 right,
        out BundyIkVec3 outFwd,
        out BundyIkVec3 outUp,
        out BundyIkVec3 outRight)
    {
        outFwd = NormalizeOr(forward, new BundyIkVec3(0f, 0f, 1f));
        BundyIkVec3 upPerp = up - outFwd * BundyIkVec3.Dot(up, outFwd);
        outUp = NormalizeOr(upPerp, AnyPerpendicular(outFwd));

        // Unity's left-handed frame satisfies Cross(up, forward) == right.
        BundyIkVec3 derivedRight = NormalizeOr(BundyIkVec3.Cross(outUp, outFwd), AnyPerpendicular(outFwd));
        BundyIkVec3 rightPerp = right - outFwd * BundyIkVec3.Dot(right, outFwd) - outUp * BundyIkVec3.Dot(right, outUp);
        outRight = rightPerp.Length > 1e-4f
            ? rightPerp * (1f / rightPerp.Length)
            : derivedRight;
    }

    private static BundyIkVec3 AnyPerpendicular(BundyIkVec3 unitDir)
    {
        BundyIkVec3 refAxis = Math.Abs(unitDir.Y) < 0.9f
            ? new BundyIkVec3(0f, 1f, 0f)
            : new BundyIkVec3(1f, 0f, 0f);
        BundyIkVec3 perp = BundyIkVec3.Cross(refAxis, unitDir);
        return NormalizeOr(perp, new BundyIkVec3(1f, 0f, 0f));
    }

    internal static BundyIkVec3 NormalizeOr(BundyIkVec3 v, BundyIkVec3 fallback)
    {
        float len = v.Length;
        if (len > 1e-6f && !float.IsNaN(len) && !float.IsInfinity(len))
            return v * (1f / len);
        return fallback;
    }

    internal static BundyIkQuat NormalizeQuat(BundyIkQuat q) => BundyIkQuat.Normalize(q);

    internal static float Clamp(float value, float min, float max)
    {
        if (value < min)
            return min;
        if (value > max)
            return max;
        return value;
    }

    internal static float Clamp01(float value) => Clamp(value, 0f, 1f);
}
