using Y4NGZCompany.Experience.Fonts;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Where a card colour comes from: the three HUD sources the card reads and the two
    /// semantics. Every one follows the colour preset.
    /// </summary>
    internal enum ContractHudColorRole
    {
        HudAccent,
        HudFrame,
        AccentDim,
        Warning,
        Danger
    }

    /// <summary>The repaint a colour preset change needs.</summary>
    internal enum ContractHudSkinRepaint
    {
        None,
        Live
    }

    /// <summary>The card's colour sources.</summary>
    internal readonly struct ContractHudCardLook
    {
        /// <summary>Title, body, icon, check marks, battery and SIDE text.</summary>
        internal readonly ContractHudColorRole TextRole;
        /// <summary>The struck title and completed, lost and voided lines.</summary>
        internal readonly ContractHudColorRole DimRole;
        /// <summary>The alert belt's label, warning glyph and inline tags.</summary>
        internal readonly ContractHudColorRole EmphasisRole;
        /// <summary>The card frame's resting tint.</summary>
        internal readonly ContractHudColorRole FrameRole;
        /// <summary>The alert belt's edges. The card reads the clock frame tint here.</summary>
        internal readonly ContractHudColorRole BeltFrameRole;

        internal ContractHudCardLook(ContractHudColorRole textRole, ContractHudColorRole dimRole,
            ContractHudColorRole emphasisRole, ContractHudColorRole frameRole,
            ContractHudColorRole beltFrameRole)
        {
            TextRole = textRole;
            DimRole = dimRole;
            EmphasisRole = emphasisRole;
            FrameRole = frameRole;
            BeltFrameRole = beltFrameRole;
        }
    }

    /// <summary>
    /// Unity-free policy for the contract card's look. The card always draws the Vanilla
    /// look, whatever HUD theme is in effect; a
    /// theme package that takes the card over does so through its ContractCard renderer
    /// (ContractHudThemeBinding), never through these values. Nothing here changes the card's size;
    /// only the settled push-down and the prompt reservation follow a themed belt's measured placement.
    /// </summary>
    internal static class ContractHudSkinPolicy
    {
        /// <summary>The docked card's scale; the footprint reserves it during arrival.</summary>
        internal const float SettledScale = 0.75f;
        /// <summary>The rounded-ring fallback's stroke when the clock sprite is missing, px at 1080.</summary>
        internal const float ClockFallbackStrokePx = 4.5f;
        /// <summary>The rounded-ring fallback's corner radius as a multiple of its stroke.</summary>
        internal const float ClockFallbackRadiusFactor = 1.5f;

        // The card's text sizes, authored in card units so that times SettledScale they land on Core's
        // vanilla HUD text table (effective px at 1080p).
        /// <summary>The title's docked size, every presentation: VanillaHudText.Large (24 px), 32 units.</summary>
        internal const float TitleFontSize = VanillaHudText.Large / SettledScale;
        /// <summary>#2226 D2: the Vanilla card styles' body and fault/section row size at 1080p (18 px).</summary>
        internal const float VanillaBodyPx = 18f;
        /// <summary>#2226 D2: 18 px effective at SettledScale (0.75) -> 24 authored units.</summary>
        internal const float StackBodyFontSize = VanillaBodyPx / SettledScale;
        /// <summary>
        /// The Vanilla card styles' small status text (Framed, Minimal, Bracket): the status line at
        /// VanillaHudText.Small (16 px), 21.33 units.
        /// </summary>
        internal const float SmallFontSize = VanillaHudText.Small / SettledScale;
        /// <summary>
        /// A theme's card body and section row (Themed presentation): the Hairline look
        /// keeps 22 units.
        /// </summary>
        internal const float ThemedBodyFontSize = 22f;

        /// <summary>Keep secondary rows compact while giving the instruction its own measured size.</summary>
        internal static float ActionFontSize(bool stackStyled, int outputHeight) =>
            stackStyled ? (outputHeight > 0 && outputHeight <= 800 ? 27f : 23f) / SettledScale : ThemedBodyFontSize;

        /// <summary>Base body size used by side sections before any dedicated row styling.</summary>
        internal static float BodyFontSize(bool stackStyled) => stackStyled ? StackBodyFontSize : ThemedBodyFontSize;

        /// <summary>In-card fault and side-section row size: 18 px (24 units) in the Vanilla card styles, 22 on a theme's card.</summary>
        internal static float SubBlockFontSize(bool stackStyled) => stackStyled ? StackBodyFontSize : ThemedBodyFontSize;

        private static readonly ContractHudCardLook Vanilla = new ContractHudCardLook(
            ContractHudColorRole.HudAccent, ContractHudColorRole.AccentDim,
            ContractHudColorRole.HudAccent, ContractHudColorRole.HudFrame,
            ContractHudColorRole.HudFrame);

        /// <summary>The card's colour sources: the Vanilla look in every HUD theme.</summary>
        internal static ContractHudCardLook CardLook => Vanilla;

        /// <summary>The repaint a colour preset change needs: none while no card is built, otherwise the live card.</summary>
        internal static ContractHudSkinRepaint RepaintPath(bool cardBuilt)
            => cardBuilt ? ContractHudSkinRepaint.Live : ContractHudSkinRepaint.None;

        /// <summary>
        /// How far an active or reserved belt pushes the settled card down. Unthemed: the
        /// Vanilla strip above the card, <paramref name="stockUnits"/> at <paramref name="scale"/>, whatever
        /// was measured. Themed: the belt's measured reach above the card top (0 for a belt docked under it).
        /// </summary>
        internal static float BeltPushDown(bool themed, float stockUnits, float measuredAbove, float scale)
        {
            if (!themed)
                return stockUnits * scale;
            return measuredAbove > 0f ? measuredAbove * scale : 0f;
        }

        /// <summary>
        /// The first free prompt-stack Y below the card. During arrival it reserves the measured
        /// docked height at the docked scale rather than the transient intro. A themed belt
        /// docked under the card adds its measured depth, <paramref name="beltBelowUnits"/>, at the same scale.
        /// </summary>
        internal static float ReservedPromptTop(bool showing, bool visible, float alpha, bool settled,
            float localScaleY, float sizeY, float dockedHeight, float settledTopAbs, float clearance,
            float beltBelowUnits = 0f)
        {
            if (!showing || !visible || alpha <= 0.001f)
                return 0f;
            float scale = settled ? localScaleY : SettledScale;
            float effectiveHeight = (settled ? sizeY : dockedHeight) * scale;
            float reserved = settledTopAbs + effectiveHeight + clearance;
            return beltBelowUnits > 0f ? reserved + beltBelowUnits * scale : reserved;
        }
    }
}
