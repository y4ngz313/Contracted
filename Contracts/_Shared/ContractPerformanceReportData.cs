using System.Collections.Generic;

namespace Y4NGZCompany.Contracts._Shared
{
    internal sealed class ContractPerformanceReportData
    {
        internal string Title;

        /// <summary>
        /// True for a contract round and a Salvage round, the rounds whose report carries a SUCCESSFUL or FAILURE stamp.
        /// </summary>
        internal bool HasOutcome;

        /// <summary>The contract was completed, or the Salvage round succeeded; meaningless without <see cref="HasOutcome"/>.</summary>
        internal bool Completed;

        internal ContractPerformanceReportBox Directive;
        internal ContractPerformanceReportBox CrewLosses;
        internal ContractPerformanceReportBox RevisedQuota;
        internal IReadOnlyList<string> PlayerNotes;

        /// <summary>
        /// #1684: the host's grade letter (<see cref="PerformanceReportGrade"/>), computed once on the
        /// host and copied to clients through the round-end report. Null or blank when the host sent
        /// none (an older host), in which case the GRADE cell falls back to vanilla's letter.
        /// </summary>
        internal string GradeOverride;

        /// <summary>
        /// #1684/#1702 S2b: the lines under the bottom row, top to bottom, from
        /// <see cref="PerformanceReportCells.FooterLines"/>; null or empty when there are none. First the
        /// optional-objective line when the round had any: it counts the optional side objectives presented to
        /// the crew or completed this round (the Wesley's Interiors or Wesley's Moons trial objective once its
        /// card row was revealed or once it was completed, and the CodeRebirth crashed ship once it impacted)
        /// and how many of them were completed; ship-power faults are not optional and never count. Then what
        /// the contract's reward or penalty effects did, one receipt a line (two when there are too many).
        /// The legacy row shows them all together on the footer beat; the themed (prefab) report has no footer.
        /// </summary>
        internal string[] FooterLines;

        /// <summary>
        /// #1203: set only by the debug report preview. The preview renders through
        /// <see cref="ContractPerformanceReportUi.TryApply"/> like a real report but owns no
        /// round-end state: see <c>PerformanceReportPreview</c>.
        /// </summary>
        internal bool IsPreview;

        /// <summary>
        /// #1203: per-slot stand-ins for this round's XP note candidates, used instead of the
        /// round stats when <see cref="IsPreview"/> is set.
        /// </summary>
        internal IReadOnlyList<PerformanceReportNoteEntry>[] PreviewXpNoteCandidates;
    }

    internal sealed class ContractPerformanceReportBox
    {
        internal string Heading;
        internal string Detail;
        internal int Amount;
        internal int StartAmount;
        internal bool HasStartAmount;
        internal bool Animate;
        internal bool IsFinalQuota;
        internal string ValueOverride;
        internal string SecondaryValue;
        internal ReportPerformanceBoxKind Kind;

        /// <summary>
        /// A cell only the legacy row draws (DEATHS): the themed report publishes no cell and plays no beat for it, and
        /// the cells after it keep their beats.
        /// </summary>
        internal bool LegacyRowOnly;

        /// <summary>
        /// Leave at <see cref="ReportValence.Auto"/> to have the report derive it from the
        /// box's own numbers; set it only when the derivation cannot know better.
        /// </summary>
        internal ReportValence Valence;
    }

    internal enum ReportPerformanceBoxKind
    {
        Amount,
        Collected,
        Impact,
        RevisedQuota,
        Grade,
    }

    /// <summary>
    /// What a cell's primary value means for the crew, which is what colors it. The sign
    /// convention across the whole row is "effect on the quota": a value that raises the
    /// quota is a penalty, a value that lowers it is a benefit.
    /// </summary>
    internal enum ReportValence
    {
        /// <summary>Derive from the box's numbers.</summary>
        Auto,
        /// <summary>The raw figure the math starts from - neither good nor bad.</summary>
        Lead,
        Neutral,
        Benefit,
        Penalty,
    }
}
