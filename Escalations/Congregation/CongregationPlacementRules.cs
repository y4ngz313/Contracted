using UnityEngine;

namespace Y4NGZCompany.Escalations.Congregation
{
    internal enum RitualSpotVerdict
    {
        Accepted,
        TooFarFromIdeal,
        TooFarFromSiteHeight
    }

    /// <summary>
    /// Pure acceptance rules for ritual spots (#1702 D2). Only <see cref="Vector3"/> is used so the
    /// headless suite can link this file against a Vector3 stub.
    /// </summary>
    internal static class CongregationPlacementRules
    {
        /// <summary>Metres, 3D distance from the ideal point to the NavMesh-snapped point, inclusive.</summary>
        internal const float MaxSpotOffsetFromIdeal = 0.70f;

        /// <summary>Metres, vertical distance from the snapped point to the site height, inclusive.</summary>
        internal const float MaxSpotHeightFromSite = 0.50f;

        internal const float ArrivalRadius = 0.32f;
        internal const float DrumArrivalRadius = 0.075f;
        internal const float MaxDrumSeatError = 0.08f;

        internal static bool AtSlot(float planarDistance, float height, bool drummer) =>
            planarDistance <= (drummer ? DrumArrivalRadius : ArrivalRadius)
            && System.Math.Abs(height) <= (drummer ? 0.12f : 0.35f);

        // Two 0.437 m body capsules and both arrival tolerances, plus some clearance.
        internal static bool Separated(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return dx * dx + dz * dz >= 1.55f * 1.55f;
        }

        internal static bool Ready(int living, int settled, bool waitingForSpawns, bool drummerReady) =>
            !waitingForSpawns && drummerReady && living >= 2 && settled == living;

        /// <summary>The offset is checked first, then the height.</summary>
        internal static RitualSpotVerdict EvaluateSpot(Vector3 ideal, Vector3 snapped, float siteHeight)
        {
            float dx = snapped.x - ideal.x;
            float dy = snapped.y - ideal.y;
            float dz = snapped.z - ideal.z;
            if (dx * dx + dy * dy + dz * dz > MaxSpotOffsetFromIdeal * MaxSpotOffsetFromIdeal)
                return RitualSpotVerdict.TooFarFromIdeal;

            float heightDelta = snapped.y - siteHeight;
            if (heightDelta < 0f)
                heightDelta = -heightDelta;
            return heightDelta > MaxSpotHeightFromSite
                ? RitualSpotVerdict.TooFarFromSiteHeight
                : RitualSpotVerdict.Accepted;
        }
    }
}
