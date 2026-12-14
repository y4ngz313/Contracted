namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>Optional reflection entry point; Company owns the final paired-report layout.</summary>
    public static class PerformanceReportXpPresenter
    {
        /// <summary>
        /// The version of this class's by-name contract. Y4NGZUpgrades binds <see cref="TryApplyNotes"/>,
        /// <see cref="IsReportWritePending"/> and <see cref="IsReportApplied"/> by name and reads this constant. A change to the
        /// meaning or signature of a public member of this class that another mod binds by name bumps
        /// it; adding a member does not.
        /// </summary>
        public const int ProtocolVersion = 1;

        /// <summary>
        /// True while a real round-end report is captured but not yet rendered, or its apply retry
        /// is still running. Y4NGZUpgrades waits on this before it writes its XP lines into the report.
        /// </summary>
        public static bool IsReportWritePending() => MoonContractRoundEndState.IsPerformanceReportPendingOrApplying;

        /// <summary>
        /// True when Contracted's own report for a real round is published on the live HUD's endgame panel; false
        /// with no HUD, before the round's report is applied, after the next fill clears it, and for the debug
        /// preview. Y4NGZUpgrades binds it by name to decide who writes crewmates' Notes: while it is true Contracted
        /// writes them (<see cref="TryApplyNotes"/>); otherwise Upgrades writes them itself.
        /// </summary>
        public static bool IsReportApplied()
        {
            ContractPerformanceReportData report = ContractPerformanceReportUi.PublishedReportOn(HUDManager.Instance);
            return report != null && !report.IsPreview;
        }

        public static bool TryApplyNotes(object hud, int playerIndex)
        {
            return hud is HUDManager manager && ContractPerformanceReportUi.TryApplyXpNotes(manager, playerIndex);
        }
    }
}
