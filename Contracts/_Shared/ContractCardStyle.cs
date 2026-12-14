namespace Y4NGZCompany.Contracts._Shared
{
    // #1684: client-local look of the live card under the Vanilla HUD theme; theme packages ignore it.
    internal enum ContractCardStyle
    {
        /// <summary>The outlined card.</summary>
        Framed = 0,
        /// <summary>A rule under the title, no frame.</summary>
        Minimal = 1,
        /// <summary>An accent bracket on the card's right edge, no frame.</summary>
        Bracket = 2
    }

    /// <summary>#1684. What the live card draws this frame: a theme package's card, or one of the stock looks.</summary>
    internal enum ContractCardPresentation
    {
        Themed = 0,
        Framed = 1,
        Minimal = 2,
        Bracket = 3
    }

    /// <summary>
    /// #1684. The card style's dropdown options, default and the settings page's transient preview. The HUD reads
    /// <see cref="Resolve"/> every frame, so a preview, a config reload or a theme change restyles the visible card.
    /// Engine-free so ContractHudPresentationRegression links it.
    /// </summary>
    internal static class ContractCardStyleSettings
    {
        internal static readonly string[] Options = { "Framed", "Minimal", "Bracket" };
        internal const ContractCardStyle Default = ContractCardStyle.Minimal;

        /// <summary>The style the settings page is previewing; null follows the config.</summary>
        internal static ContractCardStyle? Preview { get; private set; }

        /// <summary>An undefined value falls back to <see cref="Default"/>.</summary>
        internal static ContractCardStyle Normalize(int value)
            => value >= (int)ContractCardStyle.Framed && value <= (int)ContractCardStyle.Bracket
                ? (ContractCardStyle)value
                : Default;

        /// <summary>Previews dropdown <paramref name="index"/>; previewing the committed style clears the preview.</summary>
        internal static void SetPreview(int index, ContractCardStyle committed)
        {
            ContractCardStyle style = Normalize(index);
            Preview = style == Normalize((int)committed) ? (ContractCardStyle?)null : style;
        }

        internal static void ClearPreview() => Preview = null;

        /// <summary>A themed slot draws the theme's card; otherwise the preview wins over the configured style.</summary>
        internal static ContractCardPresentation Resolve(ContractCardStyle configured, ContractCardStyle? preview, bool slotThemed)
            => slotThemed
                ? ContractCardPresentation.Themed
                : (ContractCardPresentation)(1 + (int)Normalize((int)(preview ?? configured)));
    }
}
