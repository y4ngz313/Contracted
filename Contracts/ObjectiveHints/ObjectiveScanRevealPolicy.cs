using UnityEngine;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.ShipSystems.Rendering.Outlines;

namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    /// <summary>
    /// The scan reveal's rules, engine-free. The local player's accepted scan press (<see cref="Accepted"/>)
    /// outlines each unfound objective nearer the player than the objective scan range and inside vanilla's
    /// scan tube (<see cref="Reveals"/>), with or without line of sight. The locate row's targets count only
    /// for a contract whose row names fixed objects (<see cref="RevealsLocateRow"/>). The outline is the stock
    /// halo: the vanilla pop-in, a hold of <see cref="HoldSeconds"/> from the press, then the vanilla fade.
    /// </summary>
    internal static class ObjectiveScanRevealPolicy
    {
        /// <summary>The request's length from the press; the <see cref="OutlineHaloStyle.FadeOutSeconds"/> fade follows it.</summary>
        internal const float HoldSeconds = 3f;

        /// <summary>Vanilla <c>HUDManager.AssignNewNodes</c> sweeps its sphere from this far in front of the camera,</summary>
        internal const float TubeStartMeters = 20f;

        /// <summary>with this radius,</summary>
        internal const float TubeRadiusMeters = 20f;

        /// <summary>this far along the camera's forward.</summary>
        internal const float TubeLengthMeters = 80f;

        /// <summary>
        /// Whether vanilla accepted the press, from <c>HUDManager.playerPingingScan</c> read around
        /// <c>PingScan_performed</c>: an accepted press raises it from its idle value; a refused or cooling-down
        /// press, or one a prefix skipped, leaves it. False when it was not read before (<paramref name="before"/> null).
        /// </summary>
        internal static bool Accepted(float? before, float after)
        {
            return before.HasValue && after > before.Value;
        }

        /// <summary>
        /// Whether <paramref name="point"/> lies in the volume vanilla's scan sweeps: the capsule around the
        /// segment from <see cref="TubeStartMeters"/> to <see cref="TubeStartMeters"/> + <see cref="TubeLengthMeters"/>
        /// along the unit <paramref name="forward"/> from <paramref name="eye"/>, <see cref="TubeRadiusMeters"/> wide
        /// (the sweep reports colliders its start sphere already overlaps).
        /// </summary>
        internal static bool InScanTube(Vector3 eye, Vector3 forward, Vector3 point)
        {
            Vector3 start = eye + forward * TubeStartMeters;
            float along = Vector3.Dot(point - start, forward);
            if (along < 0f)
                along = 0f;
            else if (along > TubeLengthMeters)
                along = TubeLengthMeters;

            return (point - (start + forward * along)).sqrMagnitude <= TubeRadiusMeters * TubeRadiusMeters;
        }

        /// <summary>
        /// Whether an unfound objective at <paramref name="point"/> is revealed: nearer the player's
        /// <paramref name="feet"/> than <paramref name="rangeMeters"/> (vanilla measures a node's range from there)
        /// and in the scan tube of the camera at <paramref name="eye"/> looking along <paramref name="forward"/>.
        /// </summary>
        internal static bool Reveals(Vector3 feet, Vector3 eye, Vector3 forward, Vector3 point, float rangeMeters)
        {
            return (point - feet).sqrMagnitude < rangeMeters * rangeMeters && InScanTube(eye, forward, point);
        }

        /// <summary>
        /// Whether the unfound targets of <paramref name="contract"/>'s locate row are revealed. Survey sites,
        /// the exorcism pentagram and Containment Breach are areas or have no target; the rest are fixed
        /// objects, the Witness and LGU's contract objects.
        /// </summary>
        internal static bool RevealsLocateRow(MoonContractType contract)
        {
            switch (contract)
            {
                case MoonContractType.WasteDisposal:
                case MoonContractType.PestControl:
                case MoonContractType.Payload:
                case MoonContractType.BlackoutAudit:
                case MoonContractType.ShadowRaid:
                case MoonContractType.Whistleblower:
                case MoonContractType.LguDataRetrieval:
                case MoonContractType.LguExtermination:
                case MoonContractType.LguExtraction:
                case MoonContractType.LguDefusal:
                    return true;
                default:
                    return false;
            }
        }
    }
}
