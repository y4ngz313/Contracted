using System;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1684. The Vanilla card styles fit the card to its widest line: the line plus both side paddings, at least
    /// <see cref="MinUnits"/>, above that rounded up to the next <see cref="StepUnits"/>, never more than
    /// <see cref="MaxUnits"/> (longer lines wrap). Engine-free so ContractHudPresentationRegression links it.
    /// </summary>
    internal static class ContractHudCardWidth
    {
        internal const float StepUnits = 40f;
        internal const float MinUnits = 320f;
        internal const float MaxUnits = 500f;

        /// <summary>The fixed live-card width while a theme package owns the card slot (the legacy card's width).</summary>
        internal const float ThemedCardWidth = 500f;

        /// <summary>
        /// The card width for <paramref name="widestLine"/> (a <see cref="ContractHudCardStackComposer.LineExtent"/>).
        /// Without <paramref name="rebound"/> it never drops below <paramref name="previous"/>. A NaN, infinite or
        /// negative measurement counts as an empty line.
        /// </summary>
        internal static float Compute(float widestLine, float sidePadding, float previous, bool rebound)
        {
            float content = Measured(widestLine) + 2f * Measured(sidePadding);
            float width = content > MinUnits ? (float)(Math.Ceiling(content / (double)StepUnits) * StepUnits) : MinUnits;
            if (!rebound && previous > width) width = previous;
            return Math.Min(width, MaxUnits);
        }

        /// <summary>The room a line's text has before it wraps: the card's inner width less the line's indent.</summary>
        internal static float TextRoom(float cardWidth, float sidePadding, float indent)
            => Math.Max(0f, cardWidth - 2f * Measured(sidePadding) - Measured(indent));

        private static float Measured(float value) => value > 0f && !float.IsInfinity(value) ? value : 0f;
    }

    /// <summary>
    /// #1684. The card's width for one showing: it only grows while the card shows, so a row that shortens never
    /// jitters the card. <see cref="Rebound"/> (a new contract, a result, a presentation change) lets the next
    /// <see cref="Next"/> fit the content again, smaller or not.
    /// </summary>
    internal sealed class ContractHudCardWidthTracker
    {
        private bool _rebound = true;

        /// <summary>The width the last <see cref="Next"/> returned; <see cref="ContractHudCardWidth.MinUnits"/> before any.</summary>
        internal float Current { get; private set; } = ContractHudCardWidth.MinUnits;

        internal void Rebound() => _rebound = true;

        internal float Next(float widestLine, float sidePadding)
        {
            Current = ContractHudCardWidth.Compute(widestLine, sidePadding, Current, _rebound);
            _rebound = false;
            return Current;
        }
    }

    /// <summary>
    /// #1684. The card's vertical rhythm and side padding per presentation. Framed and Themed keep the legacy card's
    /// numbers (inner side padding 20, top 16, title 40, title gap 12, section gap 10, bottom 14, minimum heights
    /// 176/112); Minimal and Bracket are tighter and follow their content (no minimum height).
    /// </summary>
    internal readonly struct ContractHudCardMetrics
    {
        /// <summary>Minimal: the accent rule's thickness and its offset under the title box.</summary>
        internal const float RuleThickness = 2f;
        internal const float RuleOffset = 6f;

        private static readonly ContractHudCardMetrics Stock = new ContractHudCardMetrics(20f, 16f, 40f, 12f, 10f, 14f, 176f, 112f);
        private static readonly ContractHudCardMetrics MinimalMetrics = new ContractHudCardMetrics(8f, 8f, 40f, 16f, 10f, 8f, 0f, 0f);
        private static readonly ContractHudCardMetrics BracketMetrics = new ContractHudCardMetrics(8f, 8f, 40f, 10f, 10f, 8f, 0f, 0f);

        internal readonly float SidePadding;
        internal readonly float TopPadding;
        internal readonly float TitleHeight;
        /// <summary>From the title box to the first body line.</summary>
        internal readonly float TitleGap;
        /// <summary>Between the main block and each sub block.</summary>
        internal readonly float BlockGap;
        internal readonly float BottomPadding;
        internal readonly float MinHeight;
        internal readonly float CompactMinHeight;

        private ContractHudCardMetrics(float sidePadding, float topPadding, float titleHeight, float titleGap,
            float blockGap, float bottomPadding, float minHeight, float compactMinHeight)
        {
            SidePadding = sidePadding;
            TopPadding = topPadding;
            TitleHeight = titleHeight;
            TitleGap = titleGap;
            BlockGap = blockGap;
            BottomPadding = bottomPadding;
            MinHeight = minHeight;
            CompactMinHeight = compactMinHeight;
        }

        internal static ContractHudCardMetrics For(ContractCardPresentation presentation)
        {
            switch (presentation)
            {
                case ContractCardPresentation.Minimal:
                    return MinimalMetrics;
                case ContractCardPresentation.Bracket:
                    return BracketMetrics;
                default:
                    return Stock;
            }
        }
    }
}
