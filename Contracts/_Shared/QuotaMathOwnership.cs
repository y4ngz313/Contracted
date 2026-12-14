using System;

using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>Which parts of Contracted's quota handling run: the quota math, and the performance-report extension.</summary>
    internal readonly struct QuotaOwnership : IEquatable<QuotaOwnership>
    {
        internal QuotaOwnership(bool mathOn, bool reportOn)
        {
            MathOn = mathOn;
            ReportOn = reportOn;
        }

        /// <summary>Contracted writes the quota target: first quota, player scaling, rollover, hazard pay, crew-loss penalty and quota effects.</summary>
        internal bool MathOn { get; }

        /// <summary>Contracted's performance-report extension runs.</summary>
        internal bool ReportOn { get; }

        /// <summary>QuotaOverhaul owns the quota and the report stays.</summary>
        internal bool Yielded => ReportOn && !MathOn;

        public bool Equals(QuotaOwnership other) => MathOn == other.MathOn && ReportOn == other.ReportOn;

        public override bool Equals(object obj) => obj is QuotaOwnership other && Equals(other);

        public override int GetHashCode() => (MathOn ? 1 : 0) | (ReportOn ? 2 : 0);

        public static bool operator ==(QuotaOwnership left, QuotaOwnership right) => left.Equals(right);

        public static bool operator !=(QuotaOwnership left, QuotaOwnership right) => !left.Equals(right);

        public override string ToString() => "math=" + (MathOn ? "on" : "off") + ", report=" + (ReportOn ? "on" : "off");
    }

    /// <summary>Decides who runs the quota when the QuotaOverhaul mod may be loaded next to Contracted.</summary>
    internal static class QuotaMathOwnership
    {
        /// <summary>BepInEx plugin GUID of the QuotaOverhaul mod.</summary>
        internal const string QuotaOverhaulGuid = "luciusoflegend.lethalcompany.quotaoverhaul";

        /// <summary>
        /// A client's verdict until the host's round-end report arrives: report on, math assumed off. It is the
        /// widest verdict any host sends, so the XP hold starts whenever the report could render.
        /// </summary>
        internal static readonly QuotaOwnership AwaitingHost = new QuotaOwnership(mathOn: false, reportOn: true);

        /// <summary>Both parts are off when the quota is disabled, whatever is installed; with QuotaOverhaul loaded the math is off and the report stays.</summary>
        internal static QuotaOwnership Decide(bool quotaEnabled, bool quotaOverhaulLoaded) =>
            new QuotaOwnership(quotaEnabled && !quotaOverhaulLoaded, quotaEnabled);

        /// <summary>The verdict stamped on a round-end outcome: the host decides; a client never asks config or probe.</summary>
        internal static QuotaOwnership AtCapture(bool isHost, Func<QuotaOwnership> hostDecision) =>
            isHost ? hostDecision() : AwaitingHost;

        /// <summary>A host report without the math byte: such a host never yields, so the math follows the report byte.</summary>
        internal static QuotaOwnership FromOlderHost(bool reportOn) => new QuotaOwnership(reportOn, reportOn);

        /// <summary>A client writes the host's round-end quota only when the host ran Contracted's quota math.</summary>
        internal static bool ClientAppliesHostQuota(QuotaOwnership host) => host.MathOn;

        /// <summary>True once per game process, for a yielded verdict only; a verdict that does not yield never spends the key.</summary>
        internal static bool ShouldLogYield(QuotaOwnership ownership) =>
            ownership.Yielded && LogGate.Once("Contracted.Quota.quotaOverhaulYield", LogScope.Session);

        /// <summary>The Info line naming the loaded QuotaOverhaul and what Contracted leaves to it.</summary>
        internal static string YieldNotice(string pluginName, string pluginVersion) =>
            $"[MoonContracts.Quota] {pluginName} {pluginVersion} is loaded: Contracted's quota rules are off (first quota, player scaling, rollover, hazard pay, crew-loss penalty, quota rewards and penalties); the performance report stays.";

        /// <summary>
        /// Computes the first-quota target when the lobby's peak player count rises, applying only the
        /// base-quota delta so contract cuts, penalties, hazard pay, and crew-loss adjustments already
        /// applied to <paramref name="currentProfitQuota"/> are preserved (A7-F2).
        /// </summary>
        internal static int FirstQuotaTargetAfterPlayerCountChange(
            int currentProfitQuota,
            int previousBase,
            int newBase)
        {
            if (currentProfitQuota <= 0)
                return Math.Max(1, newBase);

            return Math.Max(1, currentProfitQuota + (newBase - previousBase));
        }
    }
}
