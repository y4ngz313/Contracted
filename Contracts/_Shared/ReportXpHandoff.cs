using System;
using System.Reflection;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The one owner of the hand-off from the performance report to the XP presentation.
    /// The sequence is fixed: the report opens, plays and closes; the caller re-shows the vanilla
    /// level box once; on the first frame that box is active, visible and in bounds the hold
    /// drops, the ready mark runs, then the queued XP call with its original arguments - in that
    /// order, inside one <see cref="Tick"/>. The window the report owns outlives that frame
    /// until the endgame clip has finished, so a vanilla fines panel deferred under it plays
    /// after the XP, as it does without the report.
    ///
    /// No timer and no deadline release anything here: every exit is a named fact the caller
    /// decides (<see cref="Tick"/>, <see cref="ReleaseWithoutWindow"/>,
    /// <see cref="FinishWindow"/>) or a round boundary (<see cref="Reset"/>). The times passed
    /// in only feed durations in log lines. Pure on purpose: no Unity types, so
    /// <c>tests/PerformanceReportRegression</c> drives it on the round-end timelines from the log.
    /// </summary>
    internal sealed class ReportXpHandoff
    {
        private const string LogPrefix = "[MoonContracts.ReportDiag] ";

        private readonly Action<string> _info;
        private readonly Action<string> _warning;

        private string _pendingOwner;
        private Action _pendingMarkReady;
        private Action _pendingInvoke;
        private Action _deferredPenalty;
        private float _openedAt;
        private float _closedAt;

        internal ReportXpHandoff(Action<string> info, Action<string> warning)
        {
            _info = info;
            _warning = warning;
        }

        /// <summary>
        /// True from <see cref="OpenReport"/> until the hand-off frame (or a release or reset).
        /// Y4NGZUpgrades reads this through <c>ShouldHoldXpPresentation</c>.
        /// </summary>
        internal bool HoldsPresentation { get; private set; }

        /// <summary>True from <see cref="OpenReport"/> until <see cref="CloseReport"/>.</summary>
        internal bool ReportOpen { get; private set; }

        /// <summary>
        /// True from <see cref="OpenReport"/> until <see cref="FinishWindow"/>,
        /// <see cref="ReleaseWithoutWindow"/> or <see cref="Reset"/>. Always a superset of
        /// <see cref="HoldsPresentation"/>: the hand-off drops the hold but not the window.
        /// </summary>
        internal bool OwnsScreen { get; private set; }

        internal bool HasPending => _pendingInvoke != null;

        /// <summary>
        /// True once this round's hand-off has fired a fines panel it deferred
        /// (<see cref="FinishWindow"/> or <see cref="ReleaseWithoutWindow"/>), until the next
        /// report window opens or <see cref="Reset"/>. A vanilla fines panel the hand-off never
        /// deferred leaves it false, so callers only wait on fines the report reordered.
        /// </summary>
        internal bool FiredDeferredPenalty { get; private set; }

        /// <summary>Idempotent. Opens the report and takes the hold and the window.</summary>
        internal void OpenReport(float now)
        {
            if (ReportOpen)
                return;

            if (!OwnsScreen)
            {
                _openedAt = now;
                _closedAt = 0f;
                FiredDeferredPenalty = false;
            }

            ReportOpen = true;
            HoldsPresentation = true;
            OwnsScreen = true;
        }

        /// <summary>
        /// The report is done. The hold stays until <see cref="Tick"/> sees the level box.
        /// </summary>
        internal void CloseReport(float now)
        {
            if (!ReportOpen)
                return;

            ReportOpen = false;
            _closedAt = now;
        }

        /// <summary>
        /// Queues an XP presentation request while the hold is up. True means the caller must
        /// skip the original; a later request replaces the earlier one.
        /// </summary>
        internal bool TryQueue(string owner, Action markReady, Action invoke, float now)
        {
            if (invoke == null)
                throw new ArgumentNullException(nameof(invoke));
            if (!HoldsPresentation)
                return false;

            string name = string.IsNullOrWhiteSpace(owner) ? "unspecified" : owner;
            string replaced = _pendingOwner;
            bool coalesced = _pendingInvoke != null;
            _pendingOwner = name;
            _pendingMarkReady = markReady;
            _pendingInvoke = invoke;

            _info?.Invoke(coalesced
                ? $"{LogPrefix}XP handoff: coalesced '{name}' over the earlier '{replaced}' request, {now - _openedAt:0.00}s after the report opened."
                : $"{LogPrefix}XP handoff: queued '{name}' {now - _openedAt:0.00}s after the report opened; it runs once the report has closed and the level box is visible.");
            return true;
        }

        /// <summary>
        /// Defers the vanilla fines panel while the report owns the screen. True means the
        /// caller must skip the trigger; a later one replaces the earlier.
        /// </summary>
        internal bool TryDeferPenalty(Action firePenalty, float now)
        {
            if (firePenalty == null)
                throw new ArgumentNullException(nameof(firePenalty));
            if (!OwnsScreen)
                return false;

            bool first = _deferredPenalty == null;
            _deferredPenalty = firePenalty;
            if (first)
            {
                _info?.Invoke(
                    $"{LogPrefix}Vanilla fines panel deferred until the XP window closes: {now - _openedAt:0.00}s after the report opened.");
            }

            return true;
        }

        /// <summary>
        /// One frame of the hand-off. On the first frame the report is closed and the box is
        /// visible: drops the hold, then runs the ready mark and the queued call. True on that
        /// frame only.
        /// </summary>
        internal bool Tick(bool boxVisible, float now)
        {
            if (!HoldsPresentation || ReportOpen || !boxVisible)
                return false;

            HoldsPresentation = false;
            TakePending(out string owner, out Action markReady, out Action invoke);

            string outcome;
            if (invoke == null)
                outcome = "no queued presentation";
            else if (markReady != null)
                outcome = $"marked ready and replayed '{owner}'";
            else
                outcome = $"replayed '{owner}' with no ready mark";
            _info?.Invoke(
                $"{LogPrefix}XP handoff: report closed and level box visible after {now - _closedAt:0.00}s; {outcome}.");

            if (invoke != null)
            {
                if (markReady != null)
                    Run(markReady, owner, "MarkPresentationWindowReady");
                Run(invoke, owner, "presentation");
            }

            return true;
        }

        /// <summary>
        /// The level box cannot be shown (a named animator or hierarchy fact the caller decided,
        /// never a clock). Drops the hold and ends the window, runs the queued call without the
        /// ready mark - a dropped vanilla SetPlayerLevel would lose the round's XP - and then
        /// fires any deferred fines panel. Only after the report has closed.
        /// </summary>
        internal bool ReleaseWithoutWindow(string reason, float now)
        {
            if (!HoldsPresentation || ReportOpen)
                return false;

            HoldsPresentation = false;
            OwnsScreen = false;
            TakePending(out string owner, out _, out Action invoke);
            Action penalty = TakeDeferredPenalty();

            _info?.Invoke(
                $"{LogPrefix}XP handoff: released without a level box window {now - _closedAt:0.00}s after the report closed " +
                $"({reason ?? "unspecified"}); " +
                (invoke != null ? $"replayed '{owner}' with no ready mark" : "no queued presentation") + "; " +
                DescribePenalty(penalty) + ".");

            if (invoke != null)
                Run(invoke, owner, "presentation");
            if (penalty != null)
            {
                FiredDeferredPenalty = true;
                Run(penalty, "vanilla", "fines panel");
            }
            return true;
        }

        /// <summary>
        /// The XP window is over (the endgame clip finished or left the stats state). Ends the
        /// window first, then fires a deferred fines panel once. Only after the hand-off.
        /// </summary>
        internal bool FinishWindow(string reason, float now)
        {
            if (!OwnsScreen || HoldsPresentation)
                return false;

            OwnsScreen = false;
            Action penalty = TakeDeferredPenalty();

            _info?.Invoke(
                $"{LogPrefix}XP handoff: XP window closed {now - _closedAt:0.00}s after the report closed " +
                $"({reason ?? "unspecified"}); {DescribePenalty(penalty)}.");

            if (penalty != null)
            {
                FiredDeferredPenalty = true;
                Run(penalty, "vanilla", "fines panel");
            }
            return true;
        }

        /// <summary>
        /// A round boundary (round start, ship leave, disconnect, forced HUD restore): drops
        /// the queued call, the deferred fines panel, the hold, the window and
        /// <see cref="FiredDeferredPenalty"/>.
        /// </summary>
        internal void Reset(string reason)
        {
            FiredDeferredPenalty = false;
            bool hadState = ReportOpen || HoldsPresentation || OwnsScreen
                || _pendingInvoke != null || _deferredPenalty != null;
            if (!hadState)
                return;

            string dropped = _pendingInvoke != null ? $"'{_pendingOwner}' presentation" : "no queued presentation";
            bool hadPenalty = _deferredPenalty != null;
            string state = $"reportOpen={ReportOpen}, holding={HoldsPresentation}, ownsScreen={OwnsScreen}";

            ReportOpen = false;
            HoldsPresentation = false;
            OwnsScreen = false;
            TakePending(out _, out _, out _);
            TakeDeferredPenalty();

            _info?.Invoke(
                $"{LogPrefix}XP handoff reset ({reason ?? "unspecified"}): dropped {dropped}" +
                (hadPenalty ? " and a deferred fines panel" : string.Empty) + $"; was {state}.");
        }

        internal string FormatForLog()
        {
            return $"xpHandoff(holding={HoldsPresentation}, reportOpen={ReportOpen}, ownsScreen={OwnsScreen}, " +
                $"pending='{_pendingOwner ?? "<none>"}', finesDeferred={_deferredPenalty != null}, " +
                $"firedDeferredFines={FiredDeferredPenalty}, " +
                $"openedAt={_openedAt:0.00}, closedAt={_closedAt:0.00})";
        }

        private void TakePending(out string owner, out Action markReady, out Action invoke)
        {
            owner = _pendingOwner;
            markReady = _pendingMarkReady;
            invoke = _pendingInvoke;
            _pendingOwner = null;
            _pendingMarkReady = null;
            _pendingInvoke = null;
        }

        private Action TakeDeferredPenalty()
        {
            Action penalty = _deferredPenalty;
            _deferredPenalty = null;
            return penalty;
        }

        private static string DescribePenalty(Action penalty)
        {
            return penalty != null ? "fired the deferred fines panel" : "no fines panel deferred";
        }

        // Each call runs in its own catch so a throwing ready mark cannot stop the replay,
        // and a reflected call reports the exception it actually threw.
        private void Run(Action action, string owner, string stage)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Exception thrown = ex is TargetInvocationException wrapped && wrapped.InnerException != null
                    ? wrapped.InnerException
                    : ex;
                _warning?.Invoke(
                    $"{LogPrefix}XP handoff: '{owner}' {stage} threw {thrown.GetType().Name}: {thrown.Message}.");
            }
        }
    }
}
