using System;
using System.Collections.Generic;
using System.Globalization;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// How a round's settled contract effects read at round end - the performance
    /// report's footer lines and render rule, and the log form. Every line is
    /// <see cref="ContractEffectText.Format(ContractEffectReceipt)"/> of one receipt, in plan order,
    /// so the host and every client (which take the receipts from the host's round-end report) print
    /// the same words. Engine-free so tests/PerformanceReportRegression runs it.
    /// </summary>
    internal static class ContractEffectDisplay
    {
        /// <summary>
        /// Each receipt's text in plan order; a receipt with no text (an undefined kind) is left
        /// out. Null or empty reads as no lines. Never null.
        /// </summary>
        internal static string[] ReceiptLines(IReadOnlyList<ContractEffectReceipt> receipts)
        {
            if (receipts == null || receipts.Count == 0)
                return Array.Empty<string>();

            var lines = new List<string>(receipts.Count);
            for (int i = 0; i < receipts.Count; i++)
            {
                string line = ContractEffectText.Format(receipts[i]);
                if (line.Length > 0)
                    lines.Add(line);
            }

            return lines.ToArray();
        }

        /// <summary>
        /// True when any receipt is of a kind Quota "Enabled" never switches off - credits, an item,
        /// an upgrade, XP - whatever its status: owed and refused effects are still news to the crew.
        /// </summary>
        internal static bool HasNonQuotaReceipt(IReadOnlyList<ContractEffectReceipt> receipts)
        {
            if (receipts == null)
                return false;

            for (int i = 0; i < receipts.Count; i++)
            {
                if (!ContractEffectKinds.IsQuotaEffect(receipts[i].Planned.Kind))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Whether the performance report renders when the host's Quota "Enabled" is
        /// off. The extension stands down then, except for a contract round whose settlement carries a
        /// non-quota receipt (<see cref="HasNonQuotaReceipt"/>): those effects still act with Quota off,
        /// and the report's footer is where the crew reads them. Quota-only receipts are all Suppressed
        /// with Quota off, so they never bring the report back.
        /// </summary>
        internal static bool RendersWithQuotaOff(bool hasContract, IReadOnlyList<ContractEffectReceipt> receipts) =>
            hasContract && HasNonQuotaReceipt(receipts);

        /// <summary>
        /// The host's quota verdict gates every report entry point. With the report off (Quota "Enabled"
        /// false), only a contract's non-quota receipts bring the extension back. With it on, a contract,
        /// salvage, hazard pay or crew losses render it whatever the receipts: while Contracted runs the quota
        /// math, crew losses count once they raised the quota; while the QuotaOverhaul mod owns the quota,
        /// Contracted charges no crew-loss penalty, so any death counts.
        /// </summary>
        internal static bool ShouldRenderPerformanceReport(
            QuotaOwnership ownership, bool hasContract, bool isSalvageReport, bool hazardPayApplied,
            int crewLossPenaltyAmount, int crewLossPlayersDead, IReadOnlyList<ContractEffectReceipt> receipts)
        {
            if (!ownership.ReportOn)
                return RendersWithQuotaOff(hasContract, receipts);

            return hasContract
                || isSalvageReport
                || hazardPayApplied
                || (ownership.MathOn ? crewLossPenaltyAmount > 0 : crewLossPlayersDead > 0);
        }

        /// <summary>Capture the host's quota verdict and settled receipts without changing either.</summary>
        internal static void CopyEffectsToReport(
            ref QuotaRoundEndReport report, QuotaOwnership ownership, ContractEffectReceipt[] receipts)
        {
            report.Ownership = ownership;
            report.Receipts = receipts;
        }

        /// <summary>Use the host's verdict and receipts on the client; an absent receipt list is empty.</summary>
        internal static void CopyEffectsFromReport(
            in QuotaRoundEndReport report, out QuotaOwnership ownership, out ContractEffectReceipt[] receipts)
        {
            ownership = report.Ownership;
            receipts = report.Receipts ?? Array.Empty<ContractEffectReceipt>();
        }

        /// <summary>Log form: the receipt count, then each receipt's text in plan order.</summary>
        internal static string Describe(IReadOnlyList<ContractEffectReceipt> receipts)
        {
            int count = receipts != null ? receipts.Count : 0;
            return count == 0
                ? "0"
                : count.ToString(CultureInfo.InvariantCulture) + " [" + string.Join("; ", ReceiptLines(receipts)) + "]";
        }
    }
}
