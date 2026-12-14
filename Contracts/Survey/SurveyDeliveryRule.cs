namespace Y4NGZCompany.Contracts.Survey
{
    /// <summary>What the host does this frame about delivering the Survey beacons.</summary>
    internal enum SurveyDeliveryStep
    {
        /// <summary>Vanilla is about to land the drop ship with other orders; the beacons ride that ship.</summary>
        Wait,
        /// <summary>An item delivery is in flight with its doors shut; the beacons ride it.</summary>
        Ride,
        /// <summary>The drop ship is idle with nothing ordered; land it for the beacons alone.</summary>
        RequestDropship,
        /// <summary>This moon has no drop ship.</summary>
        NoDropship,
        /// <summary>The drop ship that carried the beacons left without handing them over.</summary>
        DropshipLeftWithoutBeacons,
        /// <summary>The drop ship's doors are open and no beacons came out.</summary>
        DropshipOpenedWithoutBeacons,
        /// <summary>A vehicle order holds the drop ship and no item delivery follows it.</summary>
        VehicleHoldsDropship,
    }

    /// <summary>
    /// The Survey beacon delivery decision, read from vanilla <c>ItemDropship</c> and
    /// <c>Terminal</c> state, and whether the beacons count as drop ship cargo. Pure, so a test can
    /// run it without the game.
    /// </summary>
    internal static class SurveyDeliveryRule
    {
        /// <summary>
        /// The next step. <paramref name="carrying"/> is the round latch: a drop ship has carried,
        /// or was asked to carry, the beacons this round.
        /// </summary>
        internal static SurveyDeliveryStep Next(bool dropshipPresent, bool carrying, bool deliveringOrder, bool deliveringVehicle,
            bool doorsOpened, bool itemOrderPending, bool vehicleOrderPending)
        {
            if (!dropshipPresent)
                return SurveyDeliveryStep.NoDropship;
            // Checked before any pending order, so the fallback comes the frame the carrying ship leaves.
            if (carrying && !deliveringOrder)
                return SurveyDeliveryStep.DropshipLeftWithoutBeacons;
            if (deliveringOrder && !deliveringVehicle)
                return doorsOpened ? SurveyDeliveryStep.DropshipOpenedWithoutBeacons : SurveyDeliveryStep.Ride;
            // Vanilla delivers a vehicle without landing the item ship, then brings pending items after it.
            if (deliveringVehicle || vehicleOrderPending)
                return itemOrderPending ? SurveyDeliveryStep.Wait : SurveyDeliveryStep.VehicleHoldsDropship;
            return itemOrderPending ? SurveyDeliveryStep.Wait : SurveyDeliveryStep.RequestDropship;
        }

        /// <summary>
        /// Whether the beacons are contract cargo still aboard a drop ship, so a landed one opens
        /// itself: a drop ship carries them, or was asked to, and they were neither handed over nor
        /// left in the ship. They exist only for this round's sites, so without sites no drop ship
        /// carries them, even one that opened before the sites were chosen.
        /// </summary>
        internal static bool AwaitDropship(bool sitesReady, bool carrying, bool delivered, bool shipFallbackSpent)
        {
            return sitesReady && carrying && !delivered && !shipFallbackSpent;
        }

        /// <summary>
        /// Whether an <c>ItemDropship.OpenShipDoorsOnServer</c> call actually opened a landed
        /// dropship's doors. Vanilla sets the interact trigger active while the ship is still
        /// descending (<c>shipLanded == false</c>) and guards its own item spawn with
        /// <c>shipLanded &amp;&amp; !shipDoorsOpened</c>; contract cargo must apply the same gate.
        /// </summary>
        internal static bool ShouldOpenDropshipCargo(bool isServer, bool shipLanded, bool shipDoorsOpened)
        {
            return isServer && shipLanded && !shipDoorsOpened;
        }

        /// <summary>
        /// Host-side check for whether enough unplaced beacons still exist to complete the remaining
        /// survey sites, whether a one-time ship replacement drop should cover a shortfall, or
        /// whether the contract is permanently short after the replacement was already spent.
        /// </summary>
        internal static SurveyBeaconSupplyStatus EvaluateLostBeacons(
            bool delivered,
            int remainingSites,
            int availableUnplacedBeacons,
            bool spareAlreadyDelivered)
        {
            if (!delivered || remainingSites <= 0 || availableUnplacedBeacons >= remainingSites)
                return SurveyBeaconSupplyStatus.Sufficient;

            return spareAlreadyDelivered
                ? SurveyBeaconSupplyStatus.UnrecoverableShortfall
                : SurveyBeaconSupplyStatus.NeedsReplacement;
        }
    }

    internal enum SurveyBeaconSupplyStatus
    {
        Sufficient,
        NeedsReplacement,
        UnrecoverableShortfall,
    }
}
