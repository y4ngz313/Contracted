using System;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1684. Motion constants and curves of the Vanilla card styles (Framed, Minimal, Bracket): the settle and hide
    /// flicker, the Minimal title rule, the Bracket segment timings and the settle/hide timeline per presentation.
    /// Times are unscaled seconds, distances card units. Engine-free so ContractHudPresentationRegression links it.
    /// </summary>
    internal static class ContractHudStyleMotion
    {
        /// <summary>Minimal and Bracket flicker once when the card settles and once when it starts to hide.</summary>
        internal const float FlickerSeconds = .10f;

        /// <summary>The flicker's sideways blip toward the screen centre (-x) while its alpha is down.</summary>
        internal const float FlickerBlipUnits = 4f;

        private const float FlickerFirstKey = .025f;
        private const float FlickerSecondKey = .05f;
        private const float FlickerThirdKey = .075f;

        /// <summary>Minimal: the accent rule under the title draws left to right over this many seconds.</summary>
        internal const float RuleDrawSeconds = .25f;

        /// <summary>Minimal: the main row starts typing once the rule has drawn this fraction.</summary>
        internal const float RuleTypewriterFill = .40f;

        /// <summary>Bracket: line thickness, end tick length and the gap between two segments.</summary>
        internal const float BracketLineUnits = 2f;
        internal const float BracketEndTickUnits = 8f;
        internal const float BracketSegmentGapUnits = 6f;

        /// <summary>Bracket build: a centre tick this long holds for two 60 Hz frames, then grows to the span.</summary>
        internal const float BracketTickUnits = 4f;
        internal const float BracketTickSeconds = 2f / 60f;
        internal const float BracketGrowSeconds = .30f;

        /// <summary>Bracket: the row under a growing segment starts typing at this fraction of the growth.</summary>
        internal const float BracketTypewriterAt = .5f;

        /// <summary>Bracket: a built segment eases to a changed span over this long; a hiding one collapses over this long.</summary>
        internal const float BracketRespanSeconds = .24f;
        internal const float BracketCollapseSeconds = .20f;

        /// <summary>The first time <see cref="RuleFill"/> reaches <see cref="RuleTypewriterFill"/> after the rule starts.</summary>
        internal static readonly float RuleTypewriterDelay = RuleTimeAt(RuleTypewriterFill);

        /// <summary>
        /// The flicker's alpha factor <paramref name="seconds"/> after it starts: keys at 0/.025/.05/.075/.10 s read
        /// 1/.745/.545/.745/1, held stepwise; exactly 1 outside [0, .10) and for NaN.
        /// </summary>
        internal static float FlickerAlpha(float seconds)
        {
            if (!(seconds >= FlickerFirstKey) || seconds >= FlickerSeconds) return 1f;
            if (seconds < FlickerSecondKey) return .745f;
            if (seconds < FlickerThirdKey) return .545f;
            return .745f;
        }

        /// <summary>The flicker's x offset: -<see cref="FlickerBlipUnits"/> while t is in [.025, .10), else exactly 0.</summary>
        internal static float FlickerOffset(float seconds)
            => seconds >= FlickerFirstKey && seconds < FlickerSeconds ? -FlickerBlipUnits : 0f;

        /// <summary>The drawn fraction of the Minimal rule <paramref name="seconds"/> after it starts: ease-out 1-(1-u)^2.</summary>
        internal static float RuleFill(float seconds)
        {
            if (float.IsNaN(seconds) || seconds <= 0f) return 0f;
            float u = Math.Min(1f, seconds / RuleDrawSeconds);
            float rest = 1f - u;
            return 1f - rest * rest;
        }

        /// <summary>Minimal and Bracket flicker as they settle and as they start to hide; Framed and a theme's card never do.</summary>
        internal static bool FlickersOnSettle(ContractCardPresentation presentation)
            => presentation == ContractCardPresentation.Minimal || presentation == ContractCardPresentation.Bracket;

        /// <summary>Seconds after the settle frame until the rule or bracket starts: the settle flicker runs first.</summary>
        internal static float ChromeStartDelay(ContractCardPresentation presentation)
            => FlickersOnSettle(presentation) ? FlickerSeconds : 0f;

        /// <summary>
        /// Seconds after the settle frame until the main row types: Framed and Themed at once; Minimal once the rule
        /// reaches <see cref="RuleTypewriterFill"/>; Bracket at <see cref="BracketTypewriterAt"/> of the growth.
        /// </summary>
        internal static float TypewriterDelay(ContractCardPresentation presentation)
        {
            switch (presentation)
            {
                case ContractCardPresentation.Minimal:
                    return FlickerSeconds + RuleTypewriterDelay;
                case ContractCardPresentation.Bracket:
                    return FlickerSeconds + BracketTickSeconds + BracketTypewriterAt * BracketGrowSeconds;
                default:
                    return 0f;
            }
        }

        /// <summary>Seconds a hide spends before the card's .5 s fade: Minimal flickers; Bracket collapses, then flickers.</summary>
        internal static float HideDelayBeforeFade(ContractCardPresentation presentation)
        {
            switch (presentation)
            {
                case ContractCardPresentation.Minimal:
                    return FlickerSeconds;
                case ContractCardPresentation.Bracket:
                    return BracketCollapseSeconds + FlickerSeconds;
                default:
                    return 0f;
            }
        }

        /// <summary>Smoothstep of <paramref name="u"/> clamped to [0, 1]; NaN reads 0.</summary>
        internal static float Smoothstep(float u)
        {
            if (!(u > 0f)) return 0f;
            if (u >= 1f) return 1f;
            return u * u * (3f - 2f * u);
        }

        /// <summary>
        /// Bracket: where two stacked segments meet. The gap between the upper block's bottom and the lower block's top
        /// is split around its middle, so the two segments sit exactly <see cref="BracketSegmentGapUnits"/> apart
        /// whatever the blocks' own spacing (or overlap, mid layout tween). Units run down the card.
        /// </summary>
        internal static void BracketJoin(float upperBottom, float lowerTop, out float upperEnd, out float lowerStart)
        {
            float middle = (upperBottom + lowerTop) * .5f;
            upperEnd = middle - BracketSegmentGapUnits * .5f;
            lowerStart = middle + BracketSegmentGapUnits * .5f;
        }

        // The ease-out's inverse, nudged up a float step at a time while rounding leaves the fill short.
        private static float RuleTimeAt(float fill)
        {
            float seconds = (float)(RuleDrawSeconds * (1.0 - Math.Sqrt(1.0 - fill)));
            while (RuleFill(seconds) < fill)
                seconds = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(seconds) + 1);
            return seconds;
        }
    }

    /// <summary>#1684. Where a Bracket segment is in its life.</summary>
    internal enum ContractHudBracketPhase
    {
        /// <summary>Not built: nothing drawn.</summary>
        Hidden = 0,
        /// <summary>The 4-unit centre tick, for <see cref="ContractHudStyleMotion.BracketTickSeconds"/>.</summary>
        Tick = 1,
        /// <summary>Growing from the tick to the target span.</summary>
        Grow = 2,
        /// <summary>Spans its block with end ticks; a changed target re-spans over .24 s.</summary>
        Built = 3,
        /// <summary>Shrinking to its centre for the hide.</summary>
        Collapsing = 4,
        /// <summary>Collapsed to nothing; stays until <see cref="ContractHudBracketSegment.Begin"/> or Reset.</summary>
        Collapsed = 5,
    }

    /// <summary>
    /// #1684. One Bracket segment (the vertical accent line beside a card block) driven by the caller's unscaled clock:
    /// <see cref="Begin"/> starts the build, every frame <see cref="Step"/> passes the block's current centre and
    /// half-span and reads back what to draw. A building segment follows its target live; a built one eases to a
    /// changed target; a collapse keeps the centre it had. A non-finite clock reading is ignored, and a clock that
    /// runs backwards counts as no time passed.
    /// </summary>
    internal sealed class ContractHudBracketSegment
    {
        private const float TickHalfSpan = ContractHudStyleMotion.BracketTickUnits * .5f;
        // A target this close to the current one is not a change (layout float noise must not restart the tween).
        private const float RespanEpsilon = .01f;

        private float _buildStart, _respanStart, _collapseStart;
        private float _fromCentre, _fromHalfSpan, _toCentre, _toHalfSpan, _collapseFrom;

        internal ContractHudBracketPhase Phase { get; private set; }

        /// <summary>The segment's centre (card units, the caller's axis) after the last step.</summary>
        internal float Centre { get; private set; }

        /// <summary>Half the segment's length after the last step; 0 while hidden or collapsed.</summary>
        internal float HalfSpan { get; private set; }

        /// <summary>Latched once the growth passes <see cref="ContractHudStyleMotion.BracketTypewriterAt"/>, until Begin or Reset.</summary>
        internal bool TypewriterReady { get; private set; }

        /// <summary>The 8-unit end ticks snap in when the growth ends and stay through re-spans and the collapse.</summary>
        internal bool EndTicksVisible => Phase == ContractHudBracketPhase.Built || Phase == ContractHudBracketPhase.Collapsing;

        internal bool Visible => Phase != ContractHudBracketPhase.Hidden && Phase != ContractHudBracketPhase.Collapsed;

        internal bool IsCollapsed => Phase == ContractHudBracketPhase.Collapsed;

        /// <summary>Starts (or restarts) the build at <paramref name="now"/> with the centre tick.</summary>
        internal void Begin(float now)
        {
            Phase = ContractHudBracketPhase.Tick;
            _buildStart = now;
            HalfSpan = TickHalfSpan;
            TypewriterReady = false;
        }

        /// <summary>Shrinks a drawn segment from its current span to its current centre; nothing drawn, nothing to do.</summary>
        internal void Collapse(float now)
        {
            if (!Visible || Phase == ContractHudBracketPhase.Collapsing) return;
            Phase = ContractHudBracketPhase.Collapsing;
            _collapseStart = now;
            _collapseFrom = HalfSpan;
        }

        internal void Reset()
        {
            Phase = ContractHudBracketPhase.Hidden;
            Centre = 0f;
            HalfSpan = 0f;
            TypewriterReady = false;
        }

        /// <summary>Advances to <paramref name="now"/> toward the block's current centre and half-span.</summary>
        internal void Step(float now, float targetCentre, float targetHalfSpan)
        {
            if (float.IsNaN(now) || float.IsInfinity(now)) return;
            float centre = float.IsNaN(targetCentre) || float.IsInfinity(targetCentre) ? Centre : targetCentre;
            float halfSpan = targetHalfSpan > 0f && !float.IsInfinity(targetHalfSpan) ? targetHalfSpan : 0f;
            switch (Phase)
            {
                case ContractHudBracketPhase.Tick:
                case ContractHudBracketPhase.Grow:
                    StepBuild(now, centre, halfSpan);
                    break;
                case ContractHudBracketPhase.Built:
                    StepBuilt(now, centre, halfSpan);
                    break;
                case ContractHudBracketPhase.Collapsing:
                    float collapse = Elapsed(ref _collapseStart, now) / ContractHudStyleMotion.BracketCollapseSeconds;
                    if (collapse >= 1f)
                    {
                        Phase = ContractHudBracketPhase.Collapsed;
                        HalfSpan = 0f;
                    }
                    else
                    {
                        HalfSpan = _collapseFrom * (1f - ContractHudStyleMotion.Smoothstep(collapse));
                    }
                    break;
            }
        }

        private void StepBuild(float now, float centre, float halfSpan)
        {
            Centre = centre;
            float elapsed = Elapsed(ref _buildStart, now);
            if (elapsed < ContractHudStyleMotion.BracketTickSeconds)
            {
                Phase = ContractHudBracketPhase.Tick;
                HalfSpan = TickHalfSpan;
                return;
            }
            float growth = (elapsed - ContractHudStyleMotion.BracketTickSeconds) / ContractHudStyleMotion.BracketGrowSeconds;
            if (growth >= ContractHudStyleMotion.BracketTypewriterAt) TypewriterReady = true;
            if (growth < 1f)
            {
                Phase = ContractHudBracketPhase.Grow;
                HalfSpan = TickHalfSpan + (halfSpan - TickHalfSpan) * ContractHudStyleMotion.Smoothstep(growth);
                return;
            }
            Phase = ContractHudBracketPhase.Built;
            HalfSpan = halfSpan;
            _fromCentre = _toCentre = centre;
            _fromHalfSpan = _toHalfSpan = halfSpan;
            _respanStart = now;
        }

        private void StepBuilt(float now, float centre, float halfSpan)
        {
            float eased = ContractHudStyleMotion.Smoothstep(
                Elapsed(ref _respanStart, now) / ContractHudStyleMotion.BracketRespanSeconds);
            float shownCentre = _fromCentre + (_toCentre - _fromCentre) * eased;
            float shownHalfSpan = _fromHalfSpan + (_toHalfSpan - _fromHalfSpan) * eased;
            if (Math.Abs(centre - _toCentre) > RespanEpsilon || Math.Abs(halfSpan - _toHalfSpan) > RespanEpsilon)
            {
                // A new target eases from where the segment is drawn now, mid-tween or not.
                _fromCentre = shownCentre;
                _fromHalfSpan = shownHalfSpan;
                _toCentre = centre;
                _toHalfSpan = halfSpan;
                _respanStart = now;
            }
            Centre = shownCentre;
            HalfSpan = shownHalfSpan;
        }

        // Seconds since the anchor; an anchor taken from a non-finite clock re-anchors to now.
        private static float Elapsed(ref float anchor, float now)
        {
            if (float.IsNaN(anchor) || float.IsInfinity(anchor)) anchor = now;
            float elapsed = now - anchor;
            return elapsed > 0f ? elapsed : 0f;
        }
    }
}
