using System;
using System.Collections.Generic;
using System.Globalization;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1684: the performance report's CONTRACT, DEATHS and QUOTA cells and the footer lines under
    /// them, built from the round's outcome. Plain data and engine-free
    /// so tests/PerformanceReportRegression builds them; the real report and the debug preview
    /// both call these, so the preview's cells are the real cells.
    ///
    /// <para>CONTRACT and DEATHS state a word or a count, not a quota effect: the quota math is
    /// unchanged and the QUOTA cell shows where it landed. They use
    /// <see cref="ReportPerformanceBoxKind.Impact"/> with a <c>ValueOverride</c> because that is the
    /// kind every renderer path (prepared text, reveal, settled footer) draws verbatim and never
    /// counts.</para>
    /// </summary>
    internal static class PerformanceReportCells
    {
        // #1684 S9: the SCRAP and GRADE cells are built Unity-side from vanilla's own fields
        // (ContractPerformanceReportUi.CreateCollectedBox, CreateGradeBox); their headings live here so the
        // heading-fit row in tests/PerformanceReportRegression reads the words the row ships.
        internal const string ScrapHeading = "SCRAP";
        internal const string GradeHeading = "GRADE";

        /// <summary>The outcome stamp's word for a successful round.</summary>
        internal const string OutcomeSuccess = "SUCCESSFUL";

        /// <summary>The outcome stamp's word for a failed round.</summary>
        internal const string OutcomeFailure = "FAILURE";

        /// <summary>A Salvage round succeeds unless the whole crew died; no crew count reads as a success.</summary>
        internal static bool SalvageSucceeded(int playersDead, int playerCount) =>
            !(playerCount > 0 && playersDead >= playerCount);

        /// <summary>
        /// Whether the round's report carries an outcome, and in <paramref name="completed"/> whether it succeeded: a
        /// contract round reads its contract's result, a Salvage round <see cref="SalvageSucceeded"/>, and any other
        /// round (a no-contract moon's "-") has no outcome.
        /// </summary>
        internal static bool RoundOutcome(
            bool hasContract, bool contractCompleted, bool salvage, int playersDead, int playerCount, out bool completed)
        {
            completed = hasContract ? contractCompleted : salvage && SalvageSucceeded(playersDead, playerCount);
            return hasContract || salvage;
        }

        /// <summary>
        /// The outcome stamp: <see cref="OutcomeSuccess"/> or <see cref="OutcomeFailure"/> for a contract round or a
        /// Salvage round, empty (no stamp) for any other round.
        /// </summary>
        internal static string Outcome(bool hasOutcome, bool completed) =>
            !hasOutcome ? string.Empty : completed ? OutcomeSuccess : OutcomeFailure;

        /// <summary>
        /// The report title: PERFORMANCE REPORT for a round with no outcome, else the contract or Salvage name, a middle
        /// dot and the outcome. The vanilla title slot is one 22pt ellipsized line, too short for
        /// "CONTRACT COMPLETE: CONTAINMENT BREACH", so the title is subject, middle dot, status; the status words
        /// match the CONTRACT cell's vocabulary rather than naming the outcome a second way.
        /// </summary>
        internal static string Title(bool hasOutcome, bool completed, string displayName)
        {
            if (!hasOutcome)
                return "PERFORMANCE REPORT";

            return (displayName ?? string.Empty).ToUpperInvariant() + " \u00B7 " + Outcome(true, completed);
        }

        /// <summary>CONTRACT over SUCCESS, FAILURE, or NONE on a round with no outcome.</summary>
        internal static ContractPerformanceReportBox Contract(bool hasOutcome, bool completed)
        {
            return new ContractPerformanceReportBox
            {
                Heading = "CONTRACT",
                ValueOverride = !hasOutcome ? "NONE" : completed ? "SUCCESS" : "FAILURE",
                Valence = !hasOutcome
                    ? ReportValence.Neutral
                    : completed ? ReportValence.Benefit : ReportValence.Penalty,
                Kind = ReportPerformanceBoxKind.Impact,
            };
        }

        /// <summary>
        /// DEATHS over the number of players who died this round, on the legacy row only: the themed report's crew rows
        /// mark who died. #1684 S9: was CASUALTIES, which ran past its heading band on the vanilla grid's cell and ended
        /// in an ellipsis.
        /// </summary>
        internal static ContractPerformanceReportBox Casualties(int playersDead)
        {
            int dead = Math.Max(0, playersDead);
            return new ContractPerformanceReportBox
            {
                Heading = "DEATHS",
                ValueOverride = dead.ToString(CultureInfo.InvariantCulture),
                Valence = dead > 0 ? ReportValence.Penalty : ReportValence.Neutral,
                Kind = ReportPerformanceBoxKind.Impact,
                LegacyRowOnly = true,
            };
        }

        /// <summary>QUOTA, counting from the quota before this round's modifiers to the revised one.</summary>
        internal static ContractPerformanceReportBox Quota(int quotaBefore, int revisedQuota)
        {
            int start = Math.Max(0, quotaBefore);
            int amount = Math.Max(0, revisedQuota);
            return new ContractPerformanceReportBox
            {
                Heading = "QUOTA",
                Detail = string.Empty,
                StartAmount = start,
                HasStartAmount = true,
                Amount = amount,
                Animate = start != amount,
                IsFinalQuota = true,
                Kind = ReportPerformanceBoxKind.RevisedQuota,
            };
        }

        /// <summary>
        /// #1702 S2b: the most footer lines the report stacks under its cells. The panel's bottom band holds the
        /// cells and one line; the rest hang below the drawn panel (<c>PerformanceReportCellLayout.PlaceRowInBlock</c>),
        /// so the stack is bounded: five lines (the optional-objective line and <c>QuotaRoundEndReportCodec.MaxReceipts</c>
        /// receipts two to a line) end four 15-unit lines under the vanilla grid's COLLECTED block.
        /// </summary>
        internal const int MaxFooterLines = 5;

        /// <summary>#1702 S2b: between two receipts that share a footer line.</summary>
        internal const string FooterReceiptSeparator = " \u00B7 ";

        /// <summary>
        /// #1702 S2b: the report's footer lines, top to bottom; never null, empty when there is nothing to say.
        /// First <c>Optional objectives: {completed} of {available} completed</c> when at least one optional
        /// objective was presented this round (<paramref name="completed"/> clamped to 0..<paramref name="available"/>;
        /// the counting rule is on <see cref="ContractPerformanceReportData.FooterLines"/>), then each non-blank
        /// entry of <paramref name="receiptLines"/> in order, one to a line while they fit in
        /// <see cref="MaxFooterLines"/>, otherwise as many to a line, joined by <see cref="FooterReceiptSeparator"/>,
        /// as it takes to fit.
        /// </summary>
        internal static string[] FooterLines(int available, int completed, IEnumerable<string> receiptLines)
        {
            var receipts = new List<string>();
            if (receiptLines != null)
            {
                foreach (string line in receiptLines)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        receipts.Add(line);
                }
            }

            bool hasObjectives = available >= 1;
            int room = MaxFooterLines - (hasObjectives ? 1 : 0);
            int perLine = receipts.Count <= room ? 1 : (receipts.Count + room - 1) / room;
            var lines = new List<string>(1 + receipts.Count);
            if (hasObjectives)
                lines.Add(OptionalObjectivesLine(available, completed));
            for (int first = 0; first < receipts.Count; first += perLine)
                lines.Add(string.Join(FooterReceiptSeparator, receipts.GetRange(first, Math.Min(perLine, receipts.Count - first))));

            return lines.ToArray();
        }

        private static string OptionalObjectivesLine(int available, int completed)
        {
            int done = completed < 0 ? 0 : completed > available ? available : completed;
            return "Optional objectives: " + done.ToString(CultureInfo.InvariantCulture)
                + " of " + available.ToString(CultureInfo.InvariantCulture) + " completed";
        }
    }
}
