using System;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compatibility;
using Y4NGZCompany.Escalations._Shared;
namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1195. The side-objective tick, one step of the <c>MoonContractPatches</c> RoundManager.Update
    /// chain.
    ///
    /// Host: reads the sources at most 4 times a second and publishes one of them (the Wesley's
    /// Interiors secondary when it has one, else the Wesley's Moons trial, #1198). Every peer: while
    /// the published objective is unrevealed, runs the local sight check at most 5 times a second and
    /// reports a sighting (the host reveals it for the crew). Client: asks the host for the current
    /// snapshot until one lands this round. Without Wesley's tools installed the step is a handler
    /// check and two cached bools. #1433 S3: the host poll's two reads and the sight check each wait
    /// for a frame with headroom in the shared <see cref="ContractRuntimeFrameBudget"/>.
    /// </summary>
    internal static class SideObjectiveRuntime
    {
        private static float _nextHostPollAt;
        private static float _nextSightCheckAt;
        private static bool _trialPollFailureLogged;
        // #1433 S3: the host poll in flight. It came due on the 4 Hz schedule and publishes only
        // once both halves have read; the interior half's reading waits here for the trial half.
        private static bool _hostPollPending;
        private static bool _interiorPollDone;
        private static SideObjectiveSnapshot _interiorReading;
        private static readonly ContractFrameDeferral _interiorPollDeferral = new ContractFrameDeferral();
        private static readonly ContractFrameDeferral _trialPollDeferral = new ContractFrameDeferral();
        private static readonly ContractFrameDeferral _sightDeferral = new ContractFrameDeferral();

        internal static void ResetRunState()
        {
            _nextHostPollAt = 0f;
            _nextSightCheckAt = 0f;
            AbandonDeferredWork();
            SideObjectiveWesleyInteriorSource.ResetRunState();
            SideObjectiveWesleyTrialSource.ResetRunState();
            WesleyPropReservations.ResetRunState();
            SideObjectiveSight.Reset();
        }

        internal static void UpdateRuntime()
        {
            using (new MoonContractTimingScope("SideObjective.NetworkHandlers"))
                SideObjectiveNetwork.EnsureNetworkHandlers();
            bool interior, trials;
            using (new MoonContractTimingScope("SideObjective.Compatibility"))
            {
                interior = WesleysInteriorToolsCompat.IsUsable;
                trials = WesleysTrialsCompat.IsUsable;
            }
            if (!interior && !trials)
            {
                using var timing = new MoonContractTimingScope("SideObjective.UnavailableSources");
                // #1433 S3: no source is left to finish a half-done poll, so none publishes later.
                AbandonDeferredWork();
                // An adapter that failed mid-round takes its objective off every card rather than
                // freezing it at the last reading.
                if (SideObjectiveNetwork.Current.HasObjective && SideObjectiveNetwork.IsServer)
                    SideObjectiveNetwork.PublishHost(SideObjectiveSnapshot.None);
                return;
            }

            if (!IsRoundLive())
            {
                AbandonDeferredWork();
                return;
            }

            float now = Time.time;
            if (SideObjectiveNetwork.IsServer)
            {
                // #1433 S3: a poll still in flight holds the next one, so polls never stack.
                if (!_hostPollPending && now >= _nextHostPollAt)
                {
                    _nextHostPollAt = now + SideObjectivePolicy.HostPollIntervalSeconds;
                    _hostPollPending = true;
                    // #1702: once per tick, whether or not an interior controller exists.
                    WesleyPropReservations.RetryPending();
                }

                if (_hostPollPending)
                    ContinueHostPoll(now, interior, trials);
            }
            else
            {
                using var timing = new MoonContractTimingScope("SideObjective.ClientReplay");
                SideObjectiveNetwork.TickClientReplay(now);
            }

            SideObjectiveSnapshot current = SideObjectiveNetwork.Current;
            if (!SideObjectivePolicy.NeedsLocalSighting(current) || now < _nextSightCheckAt)
                return;
            // #1433 S3: every peer. A refused frame leaves the check due, so it runs on the next
            // frame with headroom (RefreshSightTargets can search for the controller).
            int frame = Time.frameCount;
            if (!_sightDeferral.TryRun(ContractRuntimeFrameBudget.Shared, frame))
                return;

            _nextSightCheckAt = now + SideObjectivePolicy.SightCheckIntervalSeconds;
            long sightStart = System.Diagnostics.Stopwatch.GetTimestamp();
            using (new MoonContractTimingScope("SideObjective.Interior.RefreshTargets"))
                SideObjectiveWesleyInteriorSource.RefreshSightTargets(current, now);
            using (new MoonContractTimingScope("SideObjective.Trial.RefreshTargets"))
                SideObjectiveWesleyTrialSource.RefreshSightTargets(current, now);
            using (new MoonContractTimingScope("SideObjective.Sight"))
                if (SideObjectiveSight.Check(now))
                    SideObjectiveNetwork.ReportLocalSighting(now);
            ContractRuntimeFrameBudget.Shared.Charge(frame, ContractRuntimeFrameBudget.ElapsedMilliseconds(sightStart));
        }

        /// <summary>
        /// #1433 S3: host-only. The poll in two halves, the interior read then the trial read, each
        /// waiting for a frame with headroom in the shared budget: a controller search or a trial
        /// scan is a 20-40 ms frame on its own. A cheap poll runs both halves and publishes in the
        /// frame it came due, as before. Only a finished poll publishes: one half alone would
        /// publish a transient reading, and a None resets the reveal latch.
        /// </summary>
        private static void ContinueHostPoll(float now, bool interior, bool trials)
        {
            ContractRuntimeFrameBudget budget = ContractRuntimeFrameBudget.Shared;
            int frame = Time.frameCount;
            if (!_interiorPollDone)
            {
                if (interior)
                {
                    if (!_interiorPollDeferral.TryRun(budget, frame))
                        return;

                    // A throw in the read ends this poll unpublished, as it did before; the next
                    // one comes due on the usual schedule.
                    _hostPollPending = false;
                    long interiorStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    using (new MoonContractTimingScope("SideObjective.Interior.PollHost"))
                        _interiorReading = SideObjectiveWesleyInteriorSource.PollHost(now);
                    budget.Charge(frame, ContractRuntimeFrameBudget.ElapsedMilliseconds(interiorStart));
                    _hostPollPending = true;
                }
                else
                {
                    _interiorReading = SideObjectiveSnapshot.None;
                }

                _interiorPollDone = true;
            }

            SideObjectiveSnapshot trialReading = SideObjectiveSnapshot.None;
            if (trials)
            {
                if (!_trialPollDeferral.TryRun(budget, frame))
                    return;

                long trialStart = System.Diagnostics.Stopwatch.GetTimestamp();
                using (new MoonContractTimingScope("SideObjective.Trial.PollHost"))
                    trialReading = PollTrialHost(now);
                budget.Charge(frame, ContractRuntimeFrameBudget.ElapsedMilliseconds(trialStart));
            }

            // An interior adapter that failed since its half read counts as None, as a fresh poll
            // would read it.
            SideObjectiveSnapshot interiorReading = interior ? _interiorReading : SideObjectiveSnapshot.None;
            ClearHostPoll();
            using (new MoonContractTimingScope("SideObjective.PublishHost"))
                SideObjectiveNetwork.PublishHost(SideObjectiveTrialRules.SelectReading(interiorReading, trialReading));
        }

        private static void ClearHostPoll()
        {
            _hostPollPending = false;
            _interiorPollDone = false;
            _interiorReading = SideObjectiveSnapshot.None;
        }

        /// <summary>#1433 S3: drops a half-done host poll and every wait, so nothing stale
        /// publishes or runs later. Round reset and the early-outs that cannot finish a poll.</summary>
        private static void AbandonDeferredWork()
        {
            ClearHostPoll();
            _interiorPollDeferral.Reset();
            _trialPollDeferral.Reset();
            _sightDeferral.Reset();
        }

        /// <summary>
        /// Whether a client applies an incoming state message: not in orbit and not once the ship has
        /// started to leave, so a message still in flight at the round's end cannot bring back a
        /// finished objective after <see cref="SideObjectiveState.ResetRunState"/>.
        /// </summary>
        internal static bool AcceptsState()
        {
            StartOfRound start = StartOfRound.Instance;
            return start != null && !start.inShipPhase && !start.shipIsLeaving;
        }

        /// <summary>
        /// The trial poll, fenced: a throw in it (#1198) costs that tick's trial reading only and can
        /// never stop the interior reading from being published. Logged once per session.
        /// </summary>
        private static SideObjectiveSnapshot PollTrialHost(float now)
        {
            try
            {
                return SideObjectiveWesleyTrialSource.PollHost(now);
            }
            catch (Exception e)
            {
                if (!_trialPollFailureLogged)
                {
                    _trialPollFailureLogged = true;
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Trials] Trial poll failed; the trial is skipped for this tick: {e.GetType().Name}: {e.Message}");
                }

                return SideObjectiveSnapshot.None;
            }
        }

        private static bool IsRoundLive()
        {
            // shipHasLanded is deliberately not required, unlike the contract gates: Wesley picks the
            // entry about 2.5 s after the controller wakes, inside the landing sequence, and the host
            // poll has to be running by then.
            StartOfRound start = StartOfRound.Instance;
            return start != null
                && !start.inShipPhase
                && !start.shipIsLeaving
                && !start.travellingToNewLevel;
        }
    }
}
