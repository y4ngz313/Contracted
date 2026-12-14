using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class ContractPerformanceReportUi
    {
        // #1684 S5: the bottom row is five equal cells, SCRAP, CONTRACT, DEATHS, QUOTA and GRADE, in that order; a
        // box without a heading is left out.
        internal static List<ContractPerformanceReportBox> BuildBottomRowBoxes(
            ContractPerformanceReportBox collected, ContractPerformanceReportData report, ContractPerformanceReportBox grade)
        {
            var boxes = new List<ContractPerformanceReportBox>();
            AddBox(boxes, collected);
            if (report != null)
            {
                AddBox(boxes, report.Directive);
                AddBox(boxes, report.CrewLosses);
                AddBox(boxes, report.RevisedQuota);
            }

            AddBox(boxes, grade);
            return boxes;
        }

        private static void AddBox(List<ContractPerformanceReportBox> boxes, ContractPerformanceReportBox box)
        {
            if (boxes == null || box == null)
                return;

            if (string.IsNullOrWhiteSpace(box.Heading))
                return;

            boxes.Add(box);
        }

        private static string FormatAmount(ContractPerformanceReportBox box, int amount)
        {
            if (box == null)
                return string.Empty;

            if (box.Kind == ReportPerformanceBoxKind.Grade)
                return string.IsNullOrWhiteSpace(box.ValueOverride) ? "-----" : box.ValueOverride;

            // #1684 S5: an impact cell (CONTRACT, DEATHS) states its word or count verbatim; without one it is a
            // bare figure like any other.
            if (box.Kind == ReportPerformanceBoxKind.Impact && !string.IsNullOrWhiteSpace(box.ValueOverride))
                return box.ValueOverride;

            int value = Mathf.Max(0, amount);
            if (box.Kind == ReportPerformanceBoxKind.Collected)
            {
                if (string.IsNullOrWhiteSpace(box.SecondaryValue))
                    return value.ToString();

                return $"{value}/{box.SecondaryValue}";
            }

            // #747: a bare figure. The report font's currency glyph draws as a block even
            // though the font reports it present, and the revised quota's direction is the
            // arrow beside it, so neither a sign nor a currency mark is written.
            return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static int GetTargetAmount(ContractPerformanceReportBox box)
        {
            return box != null ? Mathf.Max(0, box.Amount) : 0;
        }

        internal static string FormatFinalAmount(ContractPerformanceReportBox box)
        {
            if (box == null)
                return string.Empty;
            if (!string.IsNullOrWhiteSpace(box.ValueOverride))
                return box.ValueOverride;
            return FormatAmount(box, GetTargetAmount(box));
        }

        // #1523 G3b: each themed cell is the legacy row's heading and value, without the cells only the legacy row draws
        // (DEATHS), so Contracted's themed row reads SCRAP, CONTRACT, QUOTA. #1684 S5: the row has no qualifier band, so
        // every cell's Qualifier is null and the view disables that line. Grade is separate in HudRoundEndState; it must
        // not occupy one of the non-grade cells.
        internal static void FillRoundEndFooterCells(
            List<HudRoundEndFooterCell> cells, IReadOnlyList<ContractPerformanceReportBox> boxes)
        {
            cells.Clear();
            if (boxes == null)
                return;

            for (int i = 0; i < boxes.Count; i++)
            {
                ContractPerformanceReportBox box = boxes[i];
                if (box == null || box.Kind == ReportPerformanceBoxKind.Grade || box.LegacyRowOnly)
                    continue;

                cells.Add(new HudRoundEndFooterCell(box.Heading, FormatFinalAmount(box), null, false, RoundEndCellTone(box)));
            }
        }

        // A themed cell's value reads as the valence its box states (CONTRACT: SUCCESS a success, FAILURE a failure,
        // NONE ink). A valence the report derives from the box's numbers (QUOTA's move) stays ink.
        private static HudRoundEndCellTone RoundEndCellTone(ContractPerformanceReportBox box)
        {
            switch (box.Valence)
            {
                case ReportValence.Benefit:
                    return HudRoundEndCellTone.Success;
                case ReportValence.Penalty:
                    return HudRoundEndCellTone.Failure;
                default:
                    return HudRoundEndCellTone.Ink;
            }
        }

        // #1523 G3e: the themed report's outcome stamp, in the words the legacy title ends with
        // (PerformanceReportCells.Title): SUCCESSFUL or FAILURE for a contract round or a Salvage round, empty (no
        // stamp) for any other round.
        internal static string RoundEndOutcome(ContractPerformanceReportData report) =>
            report == null ? string.Empty : PerformanceReportCells.Outcome(report.HasOutcome, report.Completed);

        // The themed report's title: the displayed title without the " · <outcome>" suffix the stamp now carries, so
        // "BLACKOUT AUDIT · SUCCESSFUL" reads BLACKOUT AUDIT over a SUCCESSFUL stamp. Any other title stays as shown;
        // a blank one is vanilla's header.
        internal static string RoundEndTitle(string displayedTitle, string outcome)
        {
            if (string.IsNullOrWhiteSpace(displayedTitle))
                return "PERFORMANCE REPORT";

            string title = displayedTitle.Trim();
            if (string.IsNullOrEmpty(outcome))
                return title;

            string suffix = " \u00B7 " + outcome;
            return title.Length > suffix.Length && title.EndsWith(suffix, System.StringComparison.OrdinalIgnoreCase)
                ? title.Substring(0, title.Length - suffix.Length).TrimEnd()
                : title;
        }
    }
}
