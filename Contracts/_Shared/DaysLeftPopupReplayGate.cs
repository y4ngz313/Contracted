using System;
using Y4NGZCore.Modules.Monitor;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// When the vanilla days-left popup held back at the round end may replay. Three kinds of hold
    /// keep it queued, all re-read every frame, and any hold coming back restarts the wait: the
    /// report's own gates (the report and XP window, its buffer, a fines panel the hand-off fired,
    /// the new-quota banner), passed in by the caller; a monitor lease at
    /// <see cref="MonitorPriority.QuotaAnnouncement"/> or stronger on any surface (a quota takeover,
    /// its reward screen, a battery warning), read from <see cref="MonitorArbiter"/>; and the
    /// ship-ready hold, set when the round-end stats are filled and released when the ship is
    /// ready to land (<see cref="HoldUntilShipReady"/>, <see cref="ReleaseShipReadyHold"/>).
    ///
    /// <para>The popup replays exactly once. Until the bound below it starts no earlier than the
    /// release plus <see cref="LeaseSettleSeconds"/> and no earlier than every other hold clearing
    /// plus <see cref="ReportBufferSeconds"/>; the later of the two wins and the ship-ready hold never
    /// sets the lease settle. Once a takeover or reward screen has won a monitor during this queue,
    /// the wait after every hold has cleared is <see cref="LeaseSettleSeconds"/> instead of the
    /// buffer: a client's reward screen takes its lease when the host's message arrives, which can
    /// be after its own takeover released the wall, and the takeover's video prime can differ
    /// between peers by up to a second; the settle covers both gaps. A battery warning holds the
    /// popup while it wins a monitor and sets no settle. A popup that already started cannot be
    /// stopped, so only its start waits.</para>
    ///
    /// <para>The replay hides the HUD chrome again only when nothing but the report held the popup:
    /// no takeover or reward screen was seen and no lease, battery warning or ship-ready hold
    /// held it once the report had cleared, because the HUD is back by then and hiding it again
    /// would blink.</para>
    ///
    /// <para><see cref="LeaseBoundSeconds"/> after the first frame with the report clear on which a
    /// lease or the ship-ready hold held, the ship-ready hold and its settle stop applying and,
    /// besides the report's own gates, only a takeover or reward screen that wins a monitor holds
    /// the popup, so a ship that never becomes ready or a battery warning that keeps re-arming
    /// cannot hold it for good.</para>
    ///
    /// <para>Local presentation only. Pure on purpose (no Unity types) so
    /// <c>tests/PerformanceReportRegression</c> drives it against the real arbiter.</para>
    /// </summary>
    internal sealed class DaysLeftPopupReplayGate
    {
        internal const float ReportBufferSeconds = 0.15f;
        internal const float LeaseSettleSeconds = 2f;
        internal const float LeaseBoundSeconds = 60f;

        private const string LogPrefix = "[MoonContracts.ReportDiag] ";
        private const float NotSet = -1f;

        private readonly Action<string> _info;

        private bool _queued;
        private int _daysLeft;
        private bool _leaseSeen;
        private bool _narrowed;
        private bool _awaitingShipReady;
        private bool _heldPastReport;
        private float _shipReadyAt = NotSet;
        private float _clearSince = NotSet;
        private float _boundFrom = NotSet;

        /// <param name="info">Receives the queue, lease-wait and bound log lines.</param>
        internal DaysLeftPopupReplayGate(Action<string> info)
        {
            _info = info;
        }

        /// <summary>Holds the popup until <see cref="ReleaseShipReadyHold"/>; a new hold forgets the last release.</summary>
        internal void HoldUntilShipReady()
        {
            _awaitingShipReady = true;
            _shipReadyAt = NotSet;
        }

        /// <summary>
        /// The ship is ready to land, <paramref name="now"/> in realtime seconds: ends the ship-ready
        /// hold and starts the settle that follows it. Does nothing when no hold is set.
        /// </summary>
        internal void ReleaseShipReadyHold(float now)
        {
            if (!_awaitingShipReady)
                return;

            _awaitingShipReady = false;
            _shipReadyAt = now;
        }

        /// <summary>A new session: a hold or release from the last lobby must not reach this one.</summary>
        internal void ForgetShipReadyHold()
        {
            _awaitingShipReady = false;
            _shipReadyAt = NotSet;
        }

        /// <summary>
        /// One vanilla DisplayDaysLeft call. False when nothing holds the popup and nothing is
        /// queued: the caller lets it run. True when the caller must skip it; a call while queued
        /// replaces the value, and <paramref name="startRun"/> is true only for the call that
        /// opened the queue.
        /// </summary>
        internal bool TryQueue(int daysLeft, bool reportHeld, out bool startRun)
        {
            bool shipHeld = _awaitingShipReady && !_narrowed;
            bool leaseHeld = MonitorLeaseHolds(_narrowed);
            startRun = !_queued && (reportHeld || leaseHeld || shipHeld);
            if (!_queued && !startRun)
                return false;

            _queued = true;
            _daysLeft = daysLeft;
            if (leaseHeld && !_leaseSeen)
                _leaseSeen = _narrowed || CeremonyWinsAMonitor();
            _info?.Invoke(reportHeld || leaseHeld || shipHeld
                ? $"{LogPrefix}Delaying vanilla days-left popup until after {DescribeHolds(reportHeld, leaseHeld, shipHeld)}: daysLeft={daysLeft}."
                : $"{LogPrefix}Folding vanilla days-left popup into the queued replay: daysLeft={daysLeft}.");
            return true;
        }

        /// <summary>
        /// One frame while queued, <paramref name="now"/> in realtime seconds. True exactly once,
        /// on the frame the popup must replay with <paramref name="daysLeft"/>; the gate is idle
        /// from then on. <paramref name="holdChrome"/> is true when the replay must hide the HUD
        /// chrome again: no takeover or reward screen was seen and only the report held the popup
        /// once it had cleared; otherwise the HUD is normally back on by then.
        /// </summary>
        internal bool Step(float now, bool reportHeld, out int daysLeft, out bool holdChrome)
        {
            daysLeft = _daysLeft;
            holdChrome = false;
            if (!_queued)
                return false;

            if (!_narrowed && _boundFrom >= 0f && now - _boundFrom >= LeaseBoundSeconds)
            {
                _narrowed = true;
                _info?.Invoke(
                    $"{LogPrefix}Queued days-left popup has waited {LeaseBoundSeconds:0} s on monitor leases since the report cleared; " +
                    "from now on only a takeover or reward screen on a monitor holds it.");
                if (_awaitingShipReady)
                {
                    _info?.Invoke(
                        $"{LogPrefix}The ship was not ready to land {LeaseBoundSeconds:0} s after the report cleared; " +
                        "the queued days-left popup no longer waits for it.");
                }
            }

            bool shipHeld = _awaitingShipReady && !_narrowed;
            bool shipSettling = !_narrowed && _shipReadyAt >= 0f && now - _shipReadyAt < LeaseSettleSeconds;
            bool leaseHeld = MonitorLeaseHolds(_narrowed);
            if (leaseHeld && !_leaseSeen && (_narrowed || CeremonyWinsAMonitor()))
            {
                _leaseSeen = true;
                _info?.Invoke(
                    $"{LogPrefix}Queued days-left popup now waits on the takeover/reward screen; " +
                    $"it replays {LeaseSettleSeconds:0.0} s after every hold has cleared.");
            }

            if (!reportHeld)
            {
                if (leaseHeld || shipHeld || shipSettling)
                    _heldPastReport = true;
                if ((leaseHeld || shipHeld) && _boundFrom < 0f)
                    _boundFrom = now;
            }

            if (reportHeld || leaseHeld || shipHeld)
            {
                _clearSince = NotSet;
                return false;
            }

            if (_clearSince < 0f)
                _clearSince = now;

            if (shipSettling || now - _clearSince < (_leaseSeen ? LeaseSettleSeconds : ReportBufferSeconds))
                return false;

            holdChrome = !_leaseSeen && !_heldPastReport;
            Reset();
            return true;
        }

        /// <summary>
        /// Drops the queue: after the replay, or when <c>CancelPendingReplay</c> cancels it (ship leave,
        /// automatic leave, disconnect, a firing). The ship-ready hold is not touched: only
        /// <see cref="ReleaseShipReadyHold"/> ends it, <see cref="ForgetShipReadyHold"/> drops it for a new session, and the
        /// next round end's <see cref="HoldUntilShipReady"/> re-arms it.
        /// </summary>
        internal void Reset()
        {
            _queued = false;
            _leaseSeen = false;
            _narrowed = false;
            _heldPastReport = false;
            _clearSince = NotSet;
            _boundFrom = NotSet;
        }

        private static string DescribeHolds(bool reportHeld, bool leaseHeld, bool shipHeld)
        {
            string holds = reportHeld ? "the performance report/XP" : null;
            if (leaseHeld)
                holds = holds == null ? "the takeover/reward screen" : holds + " and the takeover/reward screen";
            if (shipHeld)
                holds = holds == null ? "ship-ready" : holds + " and ship-ready";
            return holds;
        }

        // Before the bound: any surface won at QuotaAnnouncement or stronger. After it: a surface
        // whose winner is a takeover or a reward screen, so a Safety winner alone no longer holds.
        internal static bool MonitorLeaseHolds(bool narrowed)
        {
            if (narrowed)
                return CeremonyWinsAMonitor();

            return MonitorArbiter.IsAnyHeldAtOrAbove(MonitorPriority.QuotaAnnouncement);
        }

        private static bool CeremonyWinsAMonitor()
        {
            string[] surfaces = MonitorSurfaces.All;
            for (int i = 0; i < surfaces.Length; i++)
            {
                if (MonitorArbiter.TryGetOwner(surfaces[i], out MonitorLease winner)
                    && (winner.Priority == MonitorPriority.QuotaTakeover
                        || winner.Priority == MonitorPriority.QuotaAnnouncement))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
