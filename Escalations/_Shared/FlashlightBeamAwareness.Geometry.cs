using System;

namespace Y4NGZCompany.Escalations._Shared
{
    /// <summary>
    /// A Unity-free vector for the perception rules, in Unity's axes (x right, y up, z forward), so
    /// the rule the game runs is the rule a plain console test runs.
    /// </summary>
    internal readonly struct PerceptionVector
    {
        internal readonly float X;
        internal readonly float Y;
        internal readonly float Z;

        internal PerceptionVector(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        internal float Magnitude => (float)Math.Sqrt((double)X * X + (double)Y * Y + (double)Z * Z);

        /// <summary>The same vector with Y = 0.</summary>
        internal PerceptionVector Horizontal => new PerceptionVector(X, 0f, Z);

        internal static float Dot(PerceptionVector a, PerceptionVector b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static PerceptionVector operator +(PerceptionVector a, PerceptionVector b) =>
            new PerceptionVector(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

        public static PerceptionVector operator -(PerceptionVector a, PerceptionVector b) =>
            new PerceptionVector(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        public static PerceptionVector operator *(PerceptionVector a, float scale) =>
            new PerceptionVector(a.X * scale, a.Y * scale, a.Z * scale);

        public static PerceptionVector operator *(float scale, PerceptionVector a) => a * scale;
    }

    /// <summary>
    /// Whether a switched-on held flashlight lights a point. This half is the Unity-free rule set:
    /// the cone, the held-beam qualification and the beam caps. The Unity half reads the vanilla
    /// item and light and runs the occlusion rays.
    /// </summary>
    internal static partial class FlashlightBeamAwareness
    {
        /// <summary>A beam counts out to its light's range, never past this.</summary>
        internal const float MaxBeamRange = 20f;

        /// <summary>A beam counts within half its light's spot angle, never wider than this.</summary>
        internal const float MaxBeamHalfAngleDegrees = 18f;

        // Float slack so a point exactly on the cone's edge or exactly at its range counts as inside.
        private const float BoundaryTolerance = 1e-4f;
        // Shorter axes or offsets have no direction to measure an angle from.
        private const float DegenerateLength = 1e-4f;
        private const double DegreesToRadians = Math.PI / 180.0;

        /// <summary>True when <paramref name="point"/> lies inside the cone from
        /// <paramref name="origin"/> along <paramref name="axis"/> (any length): within
        /// <paramref name="range"/> of the origin and within <paramref name="halfAngleDegrees"/> of
        /// the axis, both boundaries inclusive. A degenerate axis, a point at the origin, a
        /// non-positive range or a negative or NaN angle is never inside.</summary>
        internal static bool IsPointInCone(PerceptionVector origin, PerceptionVector axis, PerceptionVector point,
            float halfAngleDegrees, float range)
        {
            if (!(range > 0f) || !(halfAngleDegrees >= 0f))
                return false;

            float axisLength = axis.Magnitude;
            PerceptionVector offset = point - origin;
            float distance = offset.Magnitude;
            if (!(axisLength > DegenerateLength) || !(distance > DegenerateLength))
                return false;
            if (distance > range + BoundaryTolerance)
                return false;
            if (halfAngleDegrees >= 180f)
                return true;

            double cosine = PerceptionVector.Dot(axis, offset) / ((double)axisLength * distance);
            return cosine >= Math.Cos(halfAngleDegrees * DegreesToRadians) - BoundaryTolerance;
        }

        /// <summary>The held-beam rule: the flashlight is the player's held item (not pocketed),
        /// switched on, with a battery that is present and not empty, and this peer shows its light
        /// emitting. All five must hold.</summary>
        internal static bool QualifiesAsActiveHeldBeam(bool heldByThisPlayer, bool pocketed, bool beingUsed,
            bool batteryUsable, bool lightEmitting)
        {
            return heldByThisPlayer && !pocketed && beingUsed && batteryUsable && lightEmitting;
        }

        /// <summary>The beam a light casts for perception: its range capped at
        /// <see cref="MaxBeamRange"/> and half its spot angle capped at
        /// <see cref="MaxBeamHalfAngleDegrees"/>. A non-positive or NaN input gives 0.</summary>
        internal static void ClampBeam(float lightRange, float spotAngle, out float range, out float halfAngleDegrees)
        {
            range = lightRange > 0f ? Math.Min(lightRange, MaxBeamRange) : 0f;
            halfAngleDegrees = spotAngle > 0f ? Math.Min(spotAngle * 0.5f, MaxBeamHalfAngleDegrees) : 0f;
        }
    }
}
