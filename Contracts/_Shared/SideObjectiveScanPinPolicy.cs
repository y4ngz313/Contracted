namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1614. The rules of the card sections' scan pins (<see cref="SideObjectiveScanPins"/>): how long a
    /// pin holds, which scan node a subject already carries may be pinned in place of our own, and our
    /// node's header. Unity-free so ContractHudPresentationRegression links it.
    /// </summary>
    internal static class SideObjectiveScanPinPolicy
    {
        /// <summary>A section's live reveal pins its subject's node this long.</summary>
        internal const float RevealSeconds = 6f;
        /// <summary>A live completion pins the node again, carrying the completion row, this long.</summary>
        internal const float CompletionSeconds = 3f;
        /// <summary>Vanilla's <c>creatureScanID</c> for a node that names no bestiary creature.</summary>
        internal const int NoCreature = -1;
        /// <summary>Vanilla's <c>nodeType</c> for scrap.</summary>
        internal const int ScrapNodeType = 2;

        /// <summary>
        /// A scan node the subject already carries is pinned instead of a node of our own only when it is a
        /// plain label: active, with its collider on its own GameObject on the ScanNode layer (vanilla reads
        /// the node off the hit collider's GameObject), naming no bestiary creature (a pinned creature node
        /// would reach vanilla's ScanNewCreatureServerRpc) and not scrap (a pinned scrap node would add to
        /// the scan total).
        /// </summary>
        internal static bool CanReuse(bool active, bool scanCollider, int creatureScanID, int nodeType)
            => active && scanCollider && creatureScanID == NoCreature && nodeType != ScrapNodeType;

        /// <summary>Our node's header: the section's source title, or its bare kind label when the source
        /// has none (an interior missing from the copy table), so a pin is never headerless.</summary>
        internal static string Header(ContractHudSideKind kind, string title)
            => ContractHudObjectivePresentation.Escape(
                string.IsNullOrEmpty(title) ? ContractHudSideSection.Header(kind, title) : title);
    }
}
