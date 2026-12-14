namespace Y4NGZCompany.Contracts._Shared
{
    internal readonly struct MoonContractDefinition
    {
        internal readonly string DisplayName;
        // Lawson's short name (#874): at most one word, up to 11 characters. The moons page
        // always shows it in the contract tag (#874 S6); DisplayName is for every other surface.
        internal readonly string ShortName;
        internal readonly string Title;
        // Plain words for what the crew does, shown in the ShipSystems MOONS detail box.
        // Must word-wrap to at most three 58-column lines; ContractCatalogRegression checks it.
        internal readonly string GameplayDescription;
        // One-line objective for the ship monitor.
        internal readonly string Objective;
        internal readonly string Art;

        internal MoonContractDefinition(
            string displayName,
            string shortName,
            string title,
            string gameplayDescription,
            string objective,
            string art = "")
        {
            DisplayName = displayName;
            ShortName = shortName;
            Title = title;
            GameplayDescription = gameplayDescription;
            Objective = objective;
            Art = art ?? string.Empty;
        }
    }
}
