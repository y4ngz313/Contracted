namespace Y4NGZCompany.Contracts._Shared
{
    internal static class ContractActionText
    {
        internal static string SurveyDelivery(bool inShip) =>
            inShip ? "Collect beacons from the ship" : "Collect beacons from the drop ship";

        internal static string DrillDelivery(bool inShip) =>
            inShip ? "Collect the drill from the ship" : "Collect the drill from the drop ship";

        internal static string DockCart(bool inField, bool attached, bool powered, bool pulling)
        {
            if (!inField) return "Park the cart by the ship magnet";
            if (pulling) return "Wait for the cart to dock";
            if (attached) return "Release the cart by the magnet";
            // The replicated pull flag starts at final docking. The cart may already be rolling.
            return powered ? "Keep the path to the magnet clear" : "Pull the ship magnet lever";
        }

        internal static string BeforeLockdown(bool started) =>
            started ? "Stay inside for lockdown" : "Enter the facility";
    }
}
