using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>#1195. Where one of the card's in-card sections is in its life.</summary>
    internal enum ContractHudSideStage
    {
        /// <summary>No revealed side objective: nothing drawn, no height.</summary>
        Hidden = 0,
        /// <summary>Progress or the claim step is on the card.</summary>
        Shown = 1,
        /// <summary>The completion row ("Reward recovered") holds, dimmed, for <see cref="ContractHudSideSection.RecoveredHoldSeconds"/>.</summary>
        Recovered = 2,
        /// <summary>The section fades out in place for <see cref="ContractHudSideSection.FadeSeconds"/>.</summary>
        Fading = 3,
        /// <summary>Done for this objective: no height until a different phase is published.</summary>
        Collapsed = 4,
    }

    /// <summary>#1614. What an in-card section reports, which decides its header form.</summary>
    internal enum ContractHudSideKind
    {
        /// <summary>Optional work beside the contract; its header is the bare name (<c>OPTIONAL</c> when it has none).</summary>
        Optional = 0,
        /// <summary>A ship fault the crew has to fix, under <c>FAILURE</c>.</summary>
        Fault = 1,
    }

    /// <summary>
    /// #1195/#1614. The presentation policy of one of the card's in-card sections: the Wesley side
    /// objective (Contract S, <c>SideObjectiveState</c>, each time its revision moves) and the local
    /// sources <see cref="SideObjectiveLocalPolicy"/> resolves (ship power, the crashed ship).
    /// Unity-free and Netcode-free so ContractHudPresentationRegression links it;
    /// ContractHUDManager.SideObjective.cs draws it.
    ///
    /// <para>Progress and the claim step show as one card row. Recovered shows only as a transition
    /// from a phase this card drew: it holds, dims out and collapses. A section first observed
    /// already recovered (a late join, a card that was hidden and reset) never shows, so nobody is
    /// shown a finished objective they never saw. The row reaches the card and the #1196 cue
    /// tracker as it is: side rows never pass through the #880 completion pins, because the count
    /// can fall.</para>
    /// </summary>
    internal sealed class ContractHudSideSection
    {
        /// <summary>How long the completion row stays on the card before it dims out.</summary>
        internal const float RecoveredHoldSeconds = 3f;
        /// <summary>How long the recovered section takes to fade before its height is removed.</summary>
        internal const float FadeSeconds = .35f;
        /// <summary>#1684. The bare header of an optional section whose source has no title (an
        /// interior missing from the copy table); an optional section with a title shows the name alone.</summary>
        internal const string OptionalHeaderPrefix = "OPTIONAL";
        /// <summary>#1684. The label of a fault section's header, before the middle dot and the
        /// fault's name (<c>FAILURE · SHIP POWER</c>), or alone when the fault has no name.</summary>
        internal const string FaultHeaderPrefix = "FAILURE";

        private static readonly MoonContractObjective[] NoRows = new MoonContractObjective[0];
        private readonly MoonContractObjective[] _row = new MoonContractObjective[1];
        private float _recoveredAt;

        internal ContractHudSideStage Stage { get; private set; }
        internal SideObjectivePhase Phase { get; private set; }
        internal ContractHudSideKind Kind { get; private set; }
        internal string Title { get; private set; } = string.Empty;
        internal MoonContractObjective Row => _row[0];

        /// <summary>Needs a per-frame look: anything but Hidden or Collapsed.</summary>
        internal bool Active => Stage != ContractHudSideStage.Hidden && Stage != ContractHudSideStage.Collapsed;

        /// <summary>Occupies height on the card.</summary>
        internal bool Reserved => Stage == ContractHudSideStage.Shown
            || Stage == ContractHudSideStage.Recovered
            || Stage == ContractHudSideStage.Fading;

        /// <summary>Opens a card with no contract, and keeps one open. A fading section does not:
        /// a card it holds alone closes as a whole instead.</summary>
        internal bool HoldsCard => Stage == ContractHudSideStage.Shown || Stage == ContractHudSideStage.Recovered;

        /// <summary>The recovered section is drawn in the dim tier.</summary>
        internal bool Dimmed => Stage == ContractHudSideStage.Recovered || Stage == ContractHudSideStage.Fading;

        /// <summary>What the section's row-cue tracker observes: the one published row while the
        /// section takes height, otherwise nothing.</summary>
        internal IReadOnlyList<MoonContractObjective> CueRows => Reserved ? _row : NoRows;

        /// <summary>
        /// Takes a new reading. True when anything the card draws changed (phase, kind, header
        /// payload, row or stage), so a poll that repeats its last reading costs no text rebuild.
        /// </summary>
        internal bool Observe(SideObjectivePhase phase, ContractHudSideKind kind, string title, in MoonContractObjective row, float now)
        {
            bool hidden = phase == SideObjectivePhase.Hidden;
            string shownTitle = hidden ? string.Empty : title ?? string.Empty;
            MoonContractObjective shownRow = hidden ? default : row;
            ContractHudSideStage before = Stage;
            // A hidden section draws nothing, so only a drawn reading's kind can change the card.
            bool changed = phase != Phase || (!hidden && kind != Kind)
                || !string.Equals(shownTitle, Title, StringComparison.Ordinal)
                || !SideObjectivePublication.SameRow(shownRow, _row[0]);
            Phase = phase;
            Kind = kind;
            Title = shownTitle;
            _row[0] = shownRow;
            switch (phase)
            {
                case SideObjectivePhase.Progress:
                case SideObjectivePhase.ClaimReward:
                    Stage = ContractHudSideStage.Shown;
                    break;
                case SideObjectivePhase.Recovered:
                    if (Stage == ContractHudSideStage.Shown)
                    {
                        Stage = ContractHudSideStage.Recovered;
                        _recoveredAt = now;
                    }
                    else if (Stage == ContractHudSideStage.Hidden)
                    {
                        Stage = ContractHudSideStage.Collapsed;
                    }
                    break;
                default:
                    Stage = ContractHudSideStage.Hidden;
                    break;
            }
            return changed || Stage != before;
        }

        /// <summary>Advances the recovered hold, fade and collapse. True when the stage changed.</summary>
        internal bool Tick(float now)
        {
            if (Stage == ContractHudSideStage.Recovered && now - _recoveredAt >= RecoveredHoldSeconds)
            {
                Stage = ContractHudSideStage.Fading;
                return true;
            }
            if (Stage == ContractHudSideStage.Fading && now - _recoveredAt >= RecoveredHoldSeconds + FadeSeconds)
            {
                Stage = ContractHudSideStage.Collapsed;
                return true;
            }
            return false;
        }

        /// <summary>The section's opacity: 1 while it takes height, falling to 0 across the fade.</summary>
        internal float Alpha(float now)
        {
            if (Stage == ContractHudSideStage.Fading)
            {
                float t = (now - _recoveredAt - RecoveredHoldSeconds) / FadeSeconds;
                return t <= 0f ? 1f : t >= 1f ? 0f : 1f - t;
            }
            return Reserved ? 1f : 0f;
        }

        /// <summary>Forgets everything; the next reading is a first sighting.</summary>
        internal void Reset()
        {
            Stage = ContractHudSideStage.Hidden;
            Phase = SideObjectivePhase.Hidden;
            Title = string.Empty;
            _row[0] = default;
        }

        /// <summary>
        /// #1614. The live completion a section cues on: a reading turns a drawn (Shown) section
        /// Recovered. A first sighting of an objective already recovered (late join, hydration, a card
        /// that hid and reset) goes Hidden to Collapsed, and a repeated Recovered reading or the hold's
        /// own fade and collapse never pass Shown to Recovered, so none of them cues.
        /// </summary>
        internal static bool CompletedEdge(ContractHudSideStage before, ContractHudSideStage after)
            => before == ContractHudSideStage.Shown && after == ContractHudSideStage.Recovered;

        /// <summary>
        /// #1614. A completion the card announces (the confirm, the checkbox strike, the scan pin): a
        /// <see cref="CompletedEdge"/> on a row whose reveal has played. A row whose reveal is still
        /// pending or typing has not been announced, so neither is its completion.
        /// </summary>
        internal static bool AnnouncedCompletion(ContractHudSideStage before, ContractHudSideStage after, bool revealUnderway)
            => !revealUnderway && CompletedEdge(before, after);

        /// <summary>#1614/#1684. The section header. An optional section reads as its name alone in
        /// upper case (<c>GRAND ARMORY</c>, a trial's moon <c>CROWD</c>), or <c>OPTIONAL</c> when its
        /// source has no title. A fault reads <c>FAILURE · NAME</c>, or <c>FAILURE</c> with no name.</summary>
        internal static string Header(ContractHudSideKind kind, string title)
        {
            if (kind == ContractHudSideKind.Fault)
                return string.IsNullOrEmpty(title) ? FaultHeaderPrefix : FaultHeaderPrefix + " \u00B7 " + title.ToUpperInvariant();
            return string.IsNullOrEmpty(title) ? OptionalHeaderPrefix : title.ToUpperInvariant();
        }

        /// <summary>
        /// The one rule for a card opened with no contract, over every in-card section: kept while
        /// any section holds it, faded out whole while one is fading, closed at once otherwise.
        /// </summary>
        internal static ContractHudSectionsOnlyClose CloseSectionsOnlyCard(IReadOnlyList<ContractHudSideSection> sections)
        {
            bool fading = false;
            for (int i = 0; i < sections.Count; i++)
            {
                if (sections[i].HoldsCard)
                    return ContractHudSectionsOnlyClose.Keep;
                fading |= sections[i].Stage == ContractHudSideStage.Fading;
            }
            return fading ? ContractHudSectionsOnlyClose.Fade : ContractHudSectionsOnlyClose.Immediate;
        }
    }

    /// <summary>
    /// Tracks an actual host reveal separately from a first already-revealed reading. Card hides
    /// do not reset this per-round history; a network reset (no objective) does.
    /// </summary>
    internal sealed class ContractHudSideRevealPolicy
    {
        private readonly List<SideObjectiveSnapshot> _seen = new List<SideObjectiveSnapshot>(2);
        private SideObjectiveSnapshot _armed;

        /// <summary>True only for the first hidden-to-visible transition of this source key.</summary>
        internal bool Observe(in SideObjectiveSnapshot snapshot, SideObjectivePhase phase)
        {
            if (!snapshot.HasObjective)
            {
                _armed = SideObjectiveSnapshot.None;
                _seen.Clear();
                return false;
            }

            if (phase == SideObjectivePhase.Hidden)
            {
                _armed = snapshot.Revealed ? SideObjectiveSnapshot.None : snapshot;
                return false;
            }

            bool seen = Seen(snapshot);
            bool firstReveal = (phase == SideObjectivePhase.Progress || phase == SideObjectivePhase.ClaimReward)
                && _armed.HasObjective && _armed.SameObjective(snapshot) && !seen;
            _armed = SideObjectiveSnapshot.None;
            if (!seen)
                _seen.Add(snapshot);
            return firstReveal;
        }

        private bool Seen(in SideObjectiveSnapshot snapshot)
        {
            for (int i = 0; i < _seen.Count; i++)
                if (_seen[i].SameObjective(snapshot))
                    return true;
            return false;
        }

        /// <summary>
        /// #1523 W7-2. How much of a section's row a prefab card shows (<c>HudContractCardState.SideVisibleCharacters</c>),
        /// so the prefab row types in with the stock one: none while its reveal waits to start
        /// (<paramref name="revealPending"/>, the opening phase included), the stock text's
        /// <paramref name="stockMaxVisible"/> while the reveal types it (<paramref name="typing"/>; the stock typewriter
        /// ends at <see cref="int.MaxValue"/>, which is all), and all (-1) otherwise, so a section with no reveal under
        /// way, a late join's included, shows at once. The stock count includes the section's header, so the prefab row
        /// finishes first.
        /// </summary>
        internal static int CardVisibleCharacters(bool revealPending, bool typing, int stockMaxVisible)
        {
            if (revealPending)
                return 0;
            if (!typing)
                return -1;
            return stockMaxVisible >= int.MaxValue ? -1 : Math.Max(0, stockMaxVisible);
        }
    }

    /// <summary>
    /// #1614. The reveal rule for a section this peer reads from its own state (ship power, the
    /// crashed ship), which has no host reveal: the section types in when its work appears while the
    /// card watches, that is on a working reading after one with no work (hidden or recovered). The
    /// first reading is a silent seed, and a card hide does not re-arm it, so a reopened card never
    /// replays the reveal. A new session (<see cref="Reseed"/>) opens a seed window: readings inside it
    /// only seed, so the local source catching up with the host's state after a join (ShipSystems'
    /// power snapshot arrives a round trip after its "not broken" default) is hydration, not a reveal.
    /// </summary>
    internal sealed class ContractHudLocalRevealPolicy
    {
        private bool _armed;
        private float _seedUntil = float.NegativeInfinity;

        /// <summary>A new session: readings before <paramref name="until"/> only seed.</summary>
        internal void Reseed(float until)
        {
            _seedUntil = until;
        }

        /// <summary>Takes every poll's phase. True only when work appears after a reading without any,
        /// outside a seed window.</summary>
        internal bool Observe(SideObjectivePhase phase, float now)
        {
            bool working = phase == SideObjectivePhase.Progress || phase == SideObjectivePhase.ClaimReward;
            bool reveal = working && _armed && now >= _seedUntil;
            _armed = !working;
            return reveal;
        }
    }

    /// <summary>#1195. What happens to a card that only its in-card sections opened.</summary>
    internal enum ContractHudSectionsOnlyClose
    {
        Keep = 0,
        /// <summary>Close with the card's fade-out.</summary>
        Fade = 1,
        /// <summary>Close at once: nothing on it is on its way out.</summary>
        Immediate = 2,
    }

    /// <summary>
    /// #1195/#1614. Stacking of the card's in-card sections. They stack top to bottom in slot order
    /// directly beneath the main objective body, the last one on the card's bottom padding. Heights
    /// are per section in that order: the measured height while the section takes room on the card,
    /// otherwise 0. Each section draws its top divider only when something is drawn above it.
    /// </summary>
    internal static class ContractHudSideSectionLayout
    {
        /// <summary>The room every section together takes on the card.</summary>
        internal static float StackHeight(IReadOnlyList<float> heights)
        {
            float total = 0f;
            for (int i = 0; i < heights.Count; i++)
                total += Math.Max(0f, heights[i]);
            return total;
        }

        /// <summary>Bottom edge of section <paramref name="index"/>, measured up from the card's bottom
        /// edge: the padding plus every section below it.</summary>
        internal static float SectionBottom(float bottomPadding, IReadOnlyList<float> heights, int index)
        {
            float bottom = bottomPadding;
            for (int i = index + 1; i < heights.Count; i++)
                bottom += Math.Max(0f, heights[i]);
            return bottom;
        }

        /// <summary>Bottom edge of the main objective body, above the whole stack.</summary>
        internal static float BodyBottom(float bottomPadding, float stackHeight)
            => bottomPadding + Math.Max(0f, stackHeight);

        /// <summary>Height of a card opened by its sections alone, with no contract.</summary>
        internal static float SectionsOnlyHeight(float bottomPadding, float stackHeight)
            => BodyBottom(bottomPadding, stackHeight);

        /// <summary>Section <paramref name="index"/> draws its top divider under a shown main objective
        /// or under another section that takes room above it.</summary>
        internal static bool Divider(bool mainObjectiveShown, IReadOnlyList<float> heights, int index)
        {
            if (mainObjectiveShown)
                return true;
            for (int i = 0; i < index && i < heights.Count; i++)
                if (heights[i] > 0f)
                    return true;
            return false;
        }
    }
}
