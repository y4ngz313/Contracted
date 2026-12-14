using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.WasteDisposal;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    internal static class MoonContractRoundEndState
    {
        private struct Outcome
        {
            internal bool HasContract;
            internal MoonContractType Type;
            internal string DisplayName;
            internal bool Completed;
            internal bool RewardApplied;
            internal int RewardAmount;
            internal bool PenaltyApplied;
            internal int PenaltyAmount;
            internal int QuotaBeforeModifiers;
            internal int NewQuota;
            internal int DirectivePercent;
            internal int RevisedQuota;
            internal bool CrewLossCaptured;
            internal bool CrewLossApplied;
            internal int CrewLossPlayersDead;
            internal int CrewLossBodiesInsured;
            internal int CrewLossPlayerCount;
            internal float CrewLossPenaltyFraction;
            internal int CrewLossPenaltyAmount;
            internal bool HazardPayChecked;
            internal bool HazardPayApplied;
            internal string HazardPayWeather;
            internal int HazardPayPercent;
            internal int HazardPayAmount;
            // The host's quota verdict at capture: whether Contracted runs the quota math and whether the
            // performance-report extension runs. On a client it is QuotaMathOwnership.AwaitingHost until the
            // host's round-end report replaces it; never the client's own config or probe.
            internal QuotaOwnership Ownership;
            // The host's grade letter (PerformanceReportGrade) and this round's optional
            // objective counts. Computed on the host only (ApplyHostGrade) and mirrored to clients
            // through QuotaRoundEndReport; a client never grades from its own inputs.
            internal string Grade;
            internal int SideObjectivesAvailable;
            internal int SideObjectivesCompleted;
            // The host's contract effect receipts for this round, in plan order (null or
            // empty = none). Written once by the host's settlement (SettleContractEffects) and
            // mirrored to clients through QuotaRoundEndReport; a client never settles.
            internal ContractEffectReceipt[] Receipts;
        }

        private static Outcome _pending;
        // The host's verdict, asked only by a host capture (QuotaMathOwnership.AtCapture).
        private static readonly Func<QuotaOwnership> HostOwnership = () => QuotaOverhaulRules.Ownership;
        private static bool _hasPending;
        // Numbers each captured outcome, so its report lines take gate keys of their own: the
        // ship-ready-to-land settle (SettleReportLeftPending) runs after Core re-arms the round's
        // log keys, and a round-wide key would spend the next round's line.
        private static int _outcomeSerial;
        // The host's authoritative round-end report. Kept separate from _pending
        // because the named message can land before this machine has captured an outcome.
        private static QuotaRoundEndReport _serverReport;
        private static bool _hasServerReport;
        private static bool _roundEndReportBroadcast;

        /// <summary>
        /// One staging per outcome. ApplyEndOfRoundEffects runs twice per round
        /// and the second pass still sees the same amounts on _pending, so without this the
        /// objective delta handed to the rollover publisher would be counted twice. Reset
        /// wherever <see cref="_roundEndReportBroadcast"/> is, because both latch the same
        /// thing: this outcome has already been handed on.
        ///
        /// <para><b>Clearing this is not enough on its own</b> — every site that resets it also
        /// calls <c>QuotaRolloverOutcomeStaging.Discard()</c>. Most rounds do not end in a
        /// rollover, so nothing consumes the Core staging slot; resetting only this latch would
        /// let the next round stage a second delta on top of the first, and the slot accumulates
        /// by design. The delta at the eventual rollover would then be the sum over every round
        /// since the last one, with an OR'd "counted toward quota" flag that is true if any of
        /// them happened to land before a check. The two must be cleared together.</para>
        /// </summary>
        private static bool _outcomeStaged;
        /// <summary>
        /// The host's one application of this outcome's contract effects
        /// (<see cref="SettleContractEffects"/>); <see cref="ApplyEndOfRoundEffects"/> runs twice per
        /// round. Reset wherever a new outcome is captured and with the round-start clear
        /// (<see cref="ClearServerRoundEndReport"/>), never by <see cref="CaptureCrewLosses"/>, which
        /// amends the outcome it already has.
        /// </summary>
        private static readonly ContractEffectSettlement EffectSettlement = new ContractEffectSettlement();
        // The host's built-but-unsent report. The broadcast can fail (no messaging manager
        // yet, write error), and the two call sites of ApplyEndOfRoundEffects are one-shot, so
        // the payload is parked here and retried from the per-frame contract runtime pass until
        // it lands or the next round starts.
        private static QuotaRoundEndReport _roundEndReportPayload;
        private static bool _hasRoundEndReportPayload;
        private static float _nextRoundEndBroadcastRetryAt;
        private static float _roundEndBroadcastGiveUpAt;
        private const float RoundEndBroadcastRetryIntervalSeconds = 0.5f;
        private const float RoundEndBroadcastRetryWindowSeconds = 30f;
        private static Coroutine _performanceReportApplyCoroutine;
        private static HUDManager _performanceReportApplyHost;
        // The report the retry is assembling over several frames, held so every stage
        // builds the same one.
        private static ContractPerformanceReportData _stagedReport;
        private static bool _hasRoundStartContractSnapshot;
        private static MoonContractType _roundStartContractType;
        private static string _roundStartContractDisplayName;
        // The host's optional-objective snapshot for this round (CaptureSideObjectiveSnapshot).
        // Kept apart from _pending because it is latched at ship leave and must outlive every
        // capture until the report is built; cleared when the next round starts.
        private static bool _hasSideObjectiveSnapshot;
        private static int _sideObjectivesAvailable;
        private static int _sideObjectivesCompleted;

        internal static void CaptureCurrentOutcomeIfMissing(string reason)
        {
            if (_hasPending)
                return;

            CaptureCurrentOutcome(reason);
        }

        internal static bool HasPendingFailedContract =>
            _hasPending && _pending.HasContract && _pending.Type != MoonContractType.None && !_pending.Completed;

        internal static void CaptureRoundStartContractSnapshot(string reason)
        {
            DiscardStaleRoundEndState(reason);

            MoonContractType type = MoonContractState.GetCurrentContract();
            if (type == MoonContractType.None)
            {
                ClearRoundStartContractSnapshot($"{reason}: no contract");
                return;
            }

            ClearServerRoundEndReport("round-start snapshot captured");
            _hasRoundStartContractSnapshot = true;
            _roundStartContractType = type;
            _roundStartContractDisplayName = MoonContractCatalog.Get(type).DisplayName;

            ContractsBootstrap.Log?.LogDebug(
                "[MoonContracts.ReportDiag] Captured round-start contract snapshot: " +
                $"type={type}, display='{_roundStartContractDisplayName}' ({reason}).");
        }

        internal static void ClearRoundStartContractSnapshot(string reason)
        {
            if (_hasRoundStartContractSnapshot)
            {
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] Cleared round-start contract snapshot: " +
                    $"type={_roundStartContractType}, display='{_roundStartContractDisplayName}' ({reason}).");
            }

            _hasRoundStartContractSnapshot = false;
            _roundStartContractType = MoonContractType.None;
            _roundStartContractDisplayName = string.Empty;
            ClearServerRoundEndReport(reason);
        }

        /// <summary>
        /// A new round is starting, so anything left over from the previous one is dead weight.
        /// The important half is <see cref="_hasPending"/>: it gates
        /// <see cref="CaptureCurrentOutcomeIfMissing"/>, so an outcome that was never rendered -
        /// a client whose host report never arrived leaves exactly that - would otherwise block
        /// every future capture for the rest of the session.
        /// </summary>
        private static void DiscardStaleRoundEndState(string reason)
        {
            if (_hasPending)
            {
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts.ReportDiag] Discarding an unrendered round-end outcome from the previous round " +
                    $"({reason}): pending={DescribeOutcome(_pending)}.");
            }

            ClearPendingOutcome();

            if (_hasRoundEndReportPayload)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Quota] Dropping an unsent round-end quota report from the previous round ({reason}).");
            }

            _roundEndReportPayload = default;
            _hasRoundEndReportPayload = false;
            _nextRoundEndBroadcastRetryAt = 0f;
            _roundEndBroadcastGiveUpAt = 0f;
            _hasSideObjectiveSnapshot = false;
            _sideObjectivesAvailable = 0;
            _sideObjectivesCompleted = 0;

            // An outcome discarded before it rendered leaves nobody to
            // release the HUD chrome the presentation suppressed, and the
            // report's XP hold (ContractPerformanceReportUi.XpHandoff) stays set —
            // pinning GameplayUiVisibility false for the rest of the session. This
            // is the one place that provably runs after every such discard.
            ContractPerformanceReportUi.ForceRestoreRoundEndHudSuppression(
                $"stale round-end state discarded ({reason})");
            // A report whose retry died with its HUD still holds the report
            // window shut against the sprite prewarm.
            AbandonPerformanceReport(reason, stopLiveRetry: false, keepHandOff: false);
        }

        private static void SetPendingOutcome(Outcome outcome)
        {
            _pending = outcome;
            _hasPending = true;
            _outcomeSerial++;
        }

        private static void ClearPendingOutcome()
        {
            _pending = default;
            _hasPending = false;
        }

        /// <summary>
        /// Lifecycle teardown for the performance report's retry and the report it was
        /// assembling. The retry closes its own report from its finally, but it runs on the HUD,
        /// and a disconnect or scene unload that destroys the HUD mid-report never reaches that
        /// finally. <paramref name="stopLiveRetry"/> is the disconnect: the retry is stopped even
        /// on a live HUD, which would otherwise start a fresh assembly on its next frame and leave
        /// that one behind instead. A new round passes false and leaves a live retry alone; it
        /// closes its report itself. <paramref name="keepHandOff"/> is the ship being made ready to
        /// land: a report the XP hand-off still shows stays on the card through its Hide;
        /// <see cref="ContractRoundEndThemeBinding.EndXp"/> drops it as a rebuild candidate and the
        /// next clear (Fill, round discard, disconnect) drops the override.
        /// </summary>
        internal static void AbandonPerformanceReport(string reason, bool stopLiveRetry, bool keepHandOff)
        {
            // A live retry may close itself, but the previous report must stop being a theme-swap
            // rebuild candidate as soon as the round is discarded or the client disconnects.
            // Ship-ready-to-land can land mid hand-off; clearing then would repaint the
            // still-shown card with vanilla's report, so the override outlives the hand-off.
            if (keepHandOff)
                ContractPerformanceReportUi.RoundEndTheme.ClearReportOverrideOrDefer(ContractPerformanceReportUi.XpHandoff.OwnsScreen);
            else
                ContractPerformanceReportUi.RoundEndTheme.ClearReportOverride();
            // Unity's null: a destroyed HUD reads null, and its coroutine died with it.
            bool retryAlive = _performanceReportApplyCoroutine != null && _performanceReportApplyHost != null;
            if (retryAlive && !stopLiveRetry)
                return;

            // Released before the stop, so a stopped retry's finally, if it runs, settles nothing: a
            // disconnect is not a report that failed to fill in.
            HUDManager host = _performanceReportApplyHost;
            Coroutine retry = _performanceReportApplyCoroutine;
            _performanceReportApplyCoroutine = null;
            _performanceReportApplyHost = null;
            if (retryAlive)
                host.StopCoroutine(retry);
            _stagedReport = null;
            ContractPerformanceReportUi.AbandonStagedReport(reason);
        }

        private static void ClearServerRoundEndReport(string reason)
        {
            if (_hasServerReport)
            {
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Quota] Cleared host round-end quota report ({reason}).");
            }

            _serverReport = default;
            _hasServerReport = false;
            _roundEndReportBroadcast = false;
            _outcomeStaged = false;
            Y4NGZCore.Modules.Quota.QuotaRolloverOutcomeStaging.Discard();
            EffectSettlement.Reset();
        }

        internal static void ResetSessionState(string reason)
        {
            ClearPendingOutcome();
            ClearRoundStartContractSnapshot(reason);
            _roundEndReportPayload = default;
            _hasRoundEndReportPayload = false;
            _nextRoundEndBroadcastRetryAt = 0f;
            _roundEndBroadcastGiveUpAt = 0f;
            _hasSideObjectiveSnapshot = false;
            _sideObjectivesAvailable = 0;
            _sideObjectivesCompleted = 0;
            AbandonPerformanceReport(reason, stopLiveRetry: true, keepHandOff: false);
        }

        internal static void CaptureCurrentOutcome(string reason)
        {
            // Challenge files never settle or broadcast a Contracted round-end report; skipping
            // capture keeps clients from stalling 90 frames waiting for a host report that will never arrive.
            if (StartOfRound.Instance != null && StartOfRound.Instance.isChallengeFile)
                return;

            if (!TryResolveReportContract(out var type, out string displayName, out bool fromSnapshot))
            {
                int quota = TimeOfDay.Instance != null ? Mathf.Max(0, TimeOfDay.Instance.profitQuota) : 0;
                SetPendingOutcome(new Outcome
                {
                    HasContract = false,
                    DisplayName = NoContractDisplayName(),
                    Completed = false,
                    QuotaBeforeModifiers = quota,
                    NewQuota = quota,
                    RevisedQuota = quota,
                    Ownership = QuotaMathOwnership.AtCapture(QuotaOverhaulRules.IsServerRuntime(), HostOwnership),
                });
                _roundEndReportBroadcast = false;
                _outcomeStaged = false;
                Y4NGZCore.Modules.Quota.QuotaRolloverOutcomeStaging.Discard();
                EffectSettlement.Reset();
                MergeServerRoundEndReportIntoPending("no-contract outcome captured");
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] Captured no-contract round-end outcome: " +
                    $"quota={quota}, ownership={_pending.Ownership}, " +
                    $"current={MoonContractState.GetCurrentContractDebugContext()}, " +
                    $"snapshot={DescribeRoundStartContractSnapshot()} ({reason}).");
                return;
            }

            SetPendingOutcome(new Outcome
            {
                HasContract = true,
                Type = type,
                DisplayName = displayName,
                Completed = IsContractComplete(type),
                QuotaBeforeModifiers = TimeOfDay.Instance != null ? Mathf.Max(0, TimeOfDay.Instance.profitQuota) : 0,
                NewQuota = TimeOfDay.Instance != null ? Mathf.Max(0, TimeOfDay.Instance.profitQuota) : 0,
                RevisedQuota = TimeOfDay.Instance != null ? Mathf.Max(0, TimeOfDay.Instance.profitQuota) : 0,
                Ownership = QuotaMathOwnership.AtCapture(QuotaOverhaulRules.IsServerRuntime(), HostOwnership),
            });
            _roundEndReportBroadcast = false;
            _outcomeStaged = false;
            Y4NGZCore.Modules.Quota.QuotaRolloverOutcomeStaging.Discard();
            EffectSettlement.Reset();
            MergeServerRoundEndReportIntoPending("contract outcome captured");
            ContractProgressionEvents.PublishContractResolved(type, _pending.Completed, reason);

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Captured round-end outcome for {_pending.DisplayName}: " +
                $"completed={_pending.Completed} ({reason}, source={(fromSnapshot ? "round-start snapshot" : "current contract")}).");
        }

        private static bool TryResolveReportContract(out MoonContractType type, out string displayName, out bool fromSnapshot)
        {
            if (_hasRoundStartContractSnapshot && _roundStartContractType != MoonContractType.None)
            {
                type = _roundStartContractType;
                displayName = !string.IsNullOrWhiteSpace(_roundStartContractDisplayName)
                    ? _roundStartContractDisplayName
                    : MoonContractCatalog.Get(type).DisplayName;
                fromSnapshot = true;
                MoonContractType current = MoonContractState.GetCurrentContract();
                if (current != type)
                {
                    ContractsBootstrap.Log?.LogDebug(
                        "[MoonContracts.ReportDiag] Using round-start contract snapshot for report capture: " +
                        $"type={type}, display='{displayName}', current={MoonContractState.GetCurrentContractDebugContext()}.");
                }

                return true;
            }

            type = MoonContractState.GetCurrentContract();
            fromSnapshot = false;
            if (type != MoonContractType.None)
            {
                displayName = MoonContractCatalog.Get(type).DisplayName;
                return true;
            }

            displayName = string.Empty;
            return false;
        }

        /// <summary>
        /// A round with no contract reads Salvage, or "-" on a moon that never takes a
        /// contract (the host's verdict); a "-" round never renders the Salvage performance report.
        /// </summary>
        private static string NoContractDisplayName()
        {
            SelectableLevel level = StartOfRound.Instance != null ? StartOfRound.Instance.currentLevel : null;
            return MoonContractNoContractRule.Present(MoonContractType.None, MoonContractState.IsNoContractLevel(level)).DisplayName;
        }

        private static bool IsContractComplete(MoonContractType type)
        {
            var objectives = MoonContractState.GetObjectives(type);
            if (objectives.Count == 0)
                return true;

            foreach (var objective in objectives)
            {
                if (!objective.IsComplete)
                    return false;
            }

            return true;
        }

        private static string DescribeRoundStartContractSnapshot()
        {
            return _hasRoundStartContractSnapshot
                ? $"type={_roundStartContractType}, display='{_roundStartContractDisplayName}'"
                : "<none>";
        }

        internal static void CaptureCrewLosses(int playersDead, int bodiesInsured, int playerCount, string reason)
        {
            if (!_hasPending)
                CaptureCurrentOutcome(reason);

            if (!_hasPending)
                return;

            _pending.CrewLossCaptured = true;
            _pending.CrewLossPlayersDead = Mathf.Max(0, playersDead);
            _pending.CrewLossBodiesInsured = Mathf.Clamp(bodiesInsured, 0, _pending.CrewLossPlayersDead);
            _pending.CrewLossPlayerCount = Mathf.Max(1, playerCount);
            _roundEndReportBroadcast = false;
            _outcomeStaged = false;
            Y4NGZCore.Modules.Quota.QuotaRolloverOutcomeStaging.Discard();
            // Server-gated internally; a client's recorded moon player count is never used.
            QuotaOverhaulRules.RecordCurrentPlayerCountForMoon(_pending.CrewLossPlayerCount);
            // These counts are derived from local livingPlayers, so on a client the host's
            // report wins whenever it has already arrived.
            MergeServerRoundEndReportIntoPending("crew losses captured");
        }

        /// <summary>
        /// Client-side entry point for the host's authoritative round-end quota report.
        /// Writes the host's revised quota at once when the host ran Contracted's quota math - the
        /// performance report may never render, but the quota must still be right - and leaves the quota
        /// alone otherwise (the QuotaOverhaul mod owns it, or the host switched the quota off). Folds the
        /// presentational fields into the pending outcome as soon as one exists.
        /// </summary>
        internal static void ApplyServerRoundEndReport(QuotaRoundEndReport report)
        {
            _serverReport = report;
            _hasServerReport = true;

            if (QuotaMathOwnership.ClientAppliesHostQuota(report.Ownership))
                QuotaOverhaulRules.ApplyReplicatedQuota(report.RevisedQuota, "round-end report");
            ContractsBootstrap.Log?.LogInfo(
                "[MoonContracts.Quota] Received host round-end quota report: " +
                $"revisedQuota={report.RevisedQuota}, before={report.QuotaBeforeModifiers}, " +
                $"hasContract={report.HasContract}, completed={report.Completed}, " +
                $"reward={report.RewardAmount}, penalty={report.PenaltyAmount}, " +
                $"hazard={report.HazardPayAmount}, crewPenalty={report.CrewLossPenaltyAmount}, " +
                $"ownership={report.Ownership}, " +
                $"receipts={ContractEffectDisplay.Describe(report.Receipts)}, pendingCaptured={_hasPending}.");

            MergeServerRoundEndReportIntoPending("host round-end report received");
        }

        /// <summary>
        /// Idempotent: re-running it writes the same host-authored values over the same fields,
        /// so it is safe to call from every point where either half of the pair (the report or
        /// the pending outcome) can appear or be locally overwritten.
        /// </summary>
        private static void MergeServerRoundEndReportIntoPending(string reason)
        {
            if (!_hasServerReport || !_hasPending)
                return;

            QuotaRoundEndReport report = _serverReport;
            MoonContractType type = MoonContractType.None;
            if (report.HasContract && Enum.IsDefined(typeof(MoonContractType), report.ContractType))
                type = (MoonContractType)report.ContractType;

            _pending.HasContract = report.HasContract && type != MoonContractType.None;
            _pending.Type = _pending.HasContract ? type : MoonContractType.None;
            _pending.DisplayName = _pending.HasContract ? MoonContractCatalog.Get(_pending.Type).DisplayName : NoContractDisplayName();
            _pending.Completed = report.Completed;
            _pending.RewardApplied = report.RewardApplied;
            _pending.RewardAmount = report.RewardAmount;
            _pending.PenaltyApplied = report.PenaltyApplied;
            _pending.PenaltyAmount = report.PenaltyAmount;
            _pending.QuotaBeforeModifiers = report.QuotaBeforeModifiers;
            _pending.NewQuota = report.NewQuota;
            _pending.DirectivePercent = report.DirectivePercent;
            _pending.RevisedQuota = report.RevisedQuota;
            _pending.HazardPayChecked = true;
            _pending.HazardPayApplied = report.HazardPayApplied;
            _pending.HazardPayWeather = string.IsNullOrWhiteSpace(report.HazardPayWeather)
                ? "Eclipse"
                : report.HazardPayWeather.Trim();
            _pending.HazardPayPercent = report.HazardPayPercent;
            _pending.HazardPayAmount = report.HazardPayAmount;
            _pending.CrewLossCaptured = report.CrewLossCaptured;
            _pending.CrewLossApplied = true;
            _pending.CrewLossPlayersDead = report.CrewLossPlayersDead;
            _pending.CrewLossBodiesInsured = report.CrewLossBodiesInsured;
            _pending.CrewLossPlayerCount = report.CrewLossPlayerCount;
            _pending.CrewLossPenaltyFraction = report.CrewLossPenaltyFraction;
            _pending.CrewLossPenaltyAmount = report.CrewLossPenaltyAmount;
            _pending.Grade = report.Grade;
            _pending.SideObjectivesAvailable = report.SideObjectivesAvailable;
            _pending.SideObjectivesCompleted = report.SideObjectivesCompleted;
            ContractEffectDisplay.CopyEffectsFromReport(report, out _pending.Ownership, out _pending.Receipts);

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Quota] Merged host round-end report into pending outcome ({reason}): " +
                DescribeOutcome(_pending) + ".");
        }

        private static QuotaRoundEndReport BuildRoundEndReport(Outcome outcome)
        {
            var report = new QuotaRoundEndReport
            {
                HasContract = outcome.HasContract,
                ContractType = (int)outcome.Type,
                Completed = outcome.Completed,
                RewardApplied = outcome.RewardApplied,
                RewardAmount = outcome.RewardAmount,
                // Fixed wire slots are retained but do not drive settlement.
                UsesExactQuotaCredit = false,
                SuccessfulBurnValue = 0,
                PenaltyApplied = outcome.PenaltyApplied,
                PenaltyAmount = outcome.PenaltyAmount,
                QuotaBeforeModifiers = outcome.QuotaBeforeModifiers,
                NewQuota = outcome.NewQuota,
                DirectivePercent = outcome.DirectivePercent,
                RevisedQuota = outcome.RevisedQuota,
                HazardPayApplied = outcome.HazardPayApplied,
                HazardPayWeather = outcome.HazardPayWeather,
                HazardPayPercent = outcome.HazardPayPercent,
                HazardPayAmount = outcome.HazardPayAmount,
                CrewLossCaptured = outcome.CrewLossCaptured,
                CrewLossPlayersDead = outcome.CrewLossPlayersDead,
                CrewLossBodiesInsured = outcome.CrewLossBodiesInsured,
                CrewLossPlayerCount = outcome.CrewLossPlayerCount,
                CrewLossPenaltyFraction = outcome.CrewLossPenaltyFraction,
                CrewLossPenaltyAmount = outcome.CrewLossPenaltyAmount,
                Grade = outcome.Grade,
                SideObjectivesAvailable = outcome.SideObjectivesAvailable,
                SideObjectivesCompleted = outcome.SideObjectivesCompleted,
            };
            ContractEffectDisplay.CopyEffectsToReport(ref report, outcome.Ownership, outcome.Receipts);
            return report;
        }

        /// <summary>
        /// Finalizes this round's contract outcome against the quota.
        ///
        /// <para><paramref name="beforeQuotaRolloverCheck"/> reports which of the two call
        /// sites is running. The <c>EndOfGameClientRpc</c> prefix executes before the game
        /// compares <c>quotaFulfilled</c> against <c>profitQuota</c>, so a payout applied there
        /// could be what carried the crew over the line; the <c>FillEndGameStats</c> prefix
        /// runs after that comparison, so an outcome finalized there is banked against the
        /// <em>next</em> quota instead. Nothing downstream can work out which happened after
        /// the fact, which is why it is reported rather than inferred -- see
        /// <c>QuotaRolloverFinalized.OutcomeCountedTowardQuota</c>. It also picks who pays reward XP: only the
        /// <c>EndOfGameClientRpc</c> pass does, because it publishes before that RPC is queued to any client and before
        /// any peer's Y4NGZUpgrades closes its round, so a first settle from <c>FillEndGameStats</c> refuses xp.</para>
        /// </summary>
        internal static void ApplyEndOfRoundEffects(bool beforeQuotaRolloverCheck = false)
        {
            if (!_hasPending)
                return;

            var time = TimeOfDay.Instance;
            if (time == null || StartOfRound.Instance == null || StartOfRound.Instance.isChallengeFile)
                return;

            // Every input below diverges per machine (config values, locally evaluated
            // objective completion, livingPlayers-derived crew losses, per-machine recorded
            // player counts, companion-mod penalty modifiers).
            // Only the host computes; clients wait for the broadcast rather than computing a
            // local answer and correcting it later, which would race and flicker the HUD.
            if (!QuotaOverhaulRules.IsServerRuntime())
            {
                MergeServerRoundEndReportIntoPending("client round end");
                return;
            }

            if (_pending.QuotaBeforeModifiers <= 0)
                _pending.QuotaBeforeModifiers = Mathf.Max(0, time.profitQuota);

            // The contract's reward plan on success, its penalty plan on failure. The
            // direction's applied flag latches the outcome, so the second call per round (and any
            // call after it) settles nothing again. The challenge-file return above keeps every
            // effect off a challenge file, whose credits vanilla resets.
            if (_pending.HasContract && !(_pending.Completed ? _pending.RewardApplied : _pending.PenaltyApplied))
                SettleContractEffects(beforeQuotaRolloverCheck);

            ApplyHazardPayModifier(time);
            ApplyCrewLossQuotaPenalty(time);
            // One read feeds the QUOTA cell. Under yield its start and end are both the quota captured at round
            // end, so the cell never counts up even when QuotaOverhaul moves the quota after capture; otherwise it
            // reads the live quota at settle.
            _pending.RevisedQuota = _pending.Ownership.Yielded ? _pending.QuotaBeforeModifiers : Mathf.Max(0, time.profitQuota);

            // Hand the net contract outcome to the rollover publisher.
            //
            // Reward and penalty are expressed as movements of the quota *target*: completing a
            // contract lowers it, failing raises it. In "credit toward the quota" terms -- which
            // is what ObjectiveOutcomeDelta means -- lowering the target by N is worth +N, so
            // the delta is reward minus penalty. Hazard pay and the crew-loss penalty are
            // deliberately excluded: neither is an objective outcome, and both are already in
            // the report the performance screen renders.
            //
            // Staged, not published: the publisher runs later, in the quota patch layer, after
            // the game has applied the rollover, and it is the only thing that may decide a
            // rollover happened at all. Host-only, matching the guard above.
            //
            // Latched for the same reason the broadcast below is. This method runs TWICE per
            // round - the EndOfGameClientRpc prefix and the FillEndGameStats prefix - and the
            // applied-flags above make the second pass recompute nothing, so it would arrive
            // here with the same RewardAmount still on _pending. Staging accumulates by design
            // (a payout and a penalty are two legs of one outcome), so an unlatched second call
            // would double the delta the reward screen attributes to this quota.
            if (!_outcomeStaged)
            {
                _outcomeStaged = true;
                Y4NGZCore.Modules.Quota.QuotaRolloverOutcomeStaging.ReportObjectiveOutcome(
                    _pending.RewardAmount - _pending.PenaltyAmount,
                    beforeQuotaRolloverCheck);
            }

            // One packet per outcome. The second call (HUDManager.FillEndGameStats prefix)
            // recomputes nothing thanks to the applied-flags above, so it must not re-send.
            if (!_roundEndReportBroadcast)
            {
                // The latch closes on a confirmed send, never before it: latching first would leave
                // every client without the authoritative quota forever after a broadcast that silently
                // failed - no messaging manager, a swallowed write error.
                // Graded here, on the host, from the inputs this report carries out.
                ApplyHostGrade();
                _roundEndReportPayload = BuildRoundEndReport(_pending);
                _hasRoundEndReportPayload = true;
                _nextRoundEndBroadcastRetryAt = 0f;
                _roundEndBroadcastGiveUpAt = Time.realtimeSinceStartup + RoundEndBroadcastRetryWindowSeconds;
                TryBroadcastRoundEndReport("round end");
            }
        }

        /// <summary>
        /// Host only, from <see cref="ApplyEndOfRoundEffects"/>. Applies the current moon's
        /// plan for this outcome's direction once (<see cref="EffectSettlement"/>), hands what is still
        /// owed to the host ledger before anything reads the receipts (an entry the ledger refuses
        /// turns Rejected in the cached application, so both passes and the broadcast agree), and
        /// writes the results onto <c>_pending</c>: the quota-kind delta as RewardAmount or
        /// PenaltyAmount (all the rollover staging counts), the quota after the effects, the applied
        /// percent and the receipts every round-end surface prints. Reward XP is paid only when
        /// <paramref name="paysRewardXp"/>.
        /// </summary>
        private static void SettleContractEffects(bool paysRewardXp)
        {
            ContractEffectDirection direction = _pending.Completed
                ? ContractEffectDirection.Reward
                : ContractEffectDirection.Penalty;
            bool firstSettle = !EffectSettlement.IsSettled;
            ContractEffectApplication application = firstSettle
                ? EffectSettlement.Settle(
                    MoonContractState.GetContractEffectPlanForCurrentMoon(direction, _pending.Ownership.Yielded),
                    _pending.Ownership.MathOn,
                    ContractEffectRuntime.NewActionPrefix(direction),
                    ContractEffectRuntime.Host(paysRewardXp))
                : EffectSettlement.Application;

            if (firstSettle)
                ContractEffectRuntime.KeepOwed(application);

            int quotaAfter = Mathf.Max(0, application.QuotaAfter);
            if (direction == ContractEffectDirection.Reward)
            {
                _pending.RewardApplied = true;
                _pending.RewardAmount = application.QuotaReduced;
            }
            else
            {
                _pending.PenaltyApplied = true;
                _pending.PenaltyAmount = application.QuotaIncreased;
            }

            _pending.NewQuota = quotaAfter;
            _pending.RevisedQuota = quotaAfter;
            _pending.DirectivePercent = application.DirectivePercent;
            _pending.Receipts = application.Receipts;

            if (!firstSettle)
                return;

            ContractsBootstrap.Log?.LogInfo(direction == ContractEffectDirection.Reward
                ? $"[MoonContracts] {_pending.DisplayName} completed - {application.Receipts.Length} reward effect(s), quota reduced by ${application.QuotaReduced} to ${quotaAfter}."
                : $"[MoonContracts] {_pending.DisplayName} failed - {application.Receipts.Length} penalty effect(s), quota increased by ${application.QuotaIncreased} to ${quotaAfter}.");
            for (int i = 0; i < application.Receipts.Length; i++)
            {
                string actionId = i < application.ActionIds.Length ? application.ActionIds[i] : "?";
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Effects] {actionId}: {ContractEffectText.Format(application.Receipts[i])}");
            }
        }

        /// <summary>
        /// Per-frame retry for a round-end report whose first send did not land. Driven
        /// from <c>MoonContractState.UpdateActiveContractMechanics</c>, which is the only
        /// always-running update path this state has; it gives up after
        /// <see cref="RoundEndBroadcastRetryWindowSeconds"/> so a permanently unsendable payload
        /// cannot retry for the rest of the session.
        /// </summary>
        internal static void TickPendingRoundEndBroadcast()
        {
            if (!_hasRoundEndReportPayload || _roundEndReportBroadcast)
                return;

            float now = Time.realtimeSinceStartup;
            if (now < _nextRoundEndBroadcastRetryAt)
                return;

            _nextRoundEndBroadcastRetryAt = now + RoundEndBroadcastRetryIntervalSeconds;
            if (TryBroadcastRoundEndReport("retry"))
                return;

            if (now >= _roundEndBroadcastGiveUpAt)
            {
                _hasRoundEndReportPayload = false;
                _roundEndReportPayload = default;
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts.Quota] Gave up mirroring the round-end quota report; clients keep their last synced quota.");
            }
        }

        private static bool TryBroadcastRoundEndReport(string reason)
        {
            if (!_hasRoundEndReportPayload)
                return true;

            if (!QuotaSyncNetwork.BroadcastRoundEndReport(_roundEndReportPayload))
            {
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Quota] Round-end quota report not mirrored yet ({reason}); will retry.");
                return false;
            }

            _roundEndReportBroadcast = true;
            _hasRoundEndReportPayload = false;
            _roundEndReportPayload = default;
            return true;
        }

        /// <summary>
        /// This round's optional side objectives, latched once on the host. Called from
        /// <c>MoonContractPatches.ShipLeave_Postfix</c> before <c>MoonContractState.ResetRunState</c>
        /// wipes the side-objective state; the report is built much later, in the
        /// <c>EndOfGameClientRpc</c> prefix, after the moon scene unloads.
        ///
        /// <para>Available counts each optional side objective presented to the crew or completed
        /// this round: the Wesley objective the host publishes (<c>SideObjectiveNetwork.Current</c>, a
        /// Wesley's Interiors objective or a Wesley's Moons trial; it holds at most one) once it is
        /// revealed, which is when the contract card shows it (<c>SideObjectivePolicy.SelectPhase</c>),
        /// or once it is completed, because both sources credit a completion even before the reveal
        /// and every credited completion must also be counted; plus the CodeRebirth crashed ship once
        /// it impacted this round (the card's own condition). A trial behind an interior objective is
        /// never published, so it is neither counted nor credited. Completed counts the Wesley
        /// objective's completion and the searched wreck. The ship-power fault is not optional and
        /// never counts.</para>
        ///
        /// <para>Latched: a later call (after the reset, with everything reading empty) never
        /// overwrites it. Cleared when the next round starts (<see cref="DiscardStaleRoundEndState"/>).
        /// A client never snapshots; it copies the host's counts from the report.</para>
        /// </summary>
        internal static void CaptureSideObjectiveSnapshot(string reason)
        {
            if (_hasSideObjectiveSnapshot || !QuotaOverhaulRules.IsServerRuntime())
                return;

            int available = 0;
            int completed = 0;
            SideObjectiveSnapshot wesley = SideObjectiveNetwork.Current;
            if (wesley.HasObjective && (wesley.Revealed || wesley.Completed))
            {
                available++;
                if (wesley.Completed)
                    completed++;
            }

            if (CodeRebirthCrashedShipObjectiveState.IsActive)
            {
                available++;
                if (CodeRebirthCrashedShipObjectiveState.IsSearched)
                    completed++;
            }

            _hasSideObjectiveSnapshot = true;
            _sideObjectivesAvailable = available;
            _sideObjectivesCompleted = completed;
            ContractsBootstrap.Log?.LogDebug(
                "[MoonContracts.ReportDiag] Captured optional objectives: " +
                $"completed={completed}, available={available}, wesley={wesley.Source}:{wesley.Entry} " +
                $"(revealed={wesley.Revealed}, completed={wesley.Completed}), " +
                $"crashedShip={CodeRebirthCrashedShipObjectiveState.IsActive} ({reason}).");
        }

        /// <summary>
        /// Host only (the caller is past <see cref="ApplyEndOfRoundEffects"/>'s
        /// <c>IsServerRuntime</c> gate). Folds the optional-objective snapshot into the outcome and
        /// grades the round. It runs again only when the report is rebuilt for a resend, from the
        /// same inputs, so the stored letter does not change. Clients copy the letter in
        /// <see cref="MergeServerRoundEndReportIntoPending"/>.
        /// </summary>
        private static void ApplyHostGrade()
        {
            _pending.SideObjectivesAvailable = _sideObjectivesAvailable;
            _pending.SideObjectivesCompleted = _sideObjectivesCompleted;

            RoundManager round = RoundManager.Instance;
            StartOfRound start = StartOfRound.Instance;
            PerformanceReportContractResult contract = !_pending.HasContract
                ? PerformanceReportContractResult.None
                : _pending.Completed ? PerformanceReportContractResult.Success : PerformanceReportContractResult.Failure;
            char grade = PerformanceReportGrade.Compute(
                round != null ? round.scrapCollectedInLevel : 0,
                round != null ? round.totalScrapValueInLevel : 0f,
                _pending.CrewLossPlayerCount,
                _pending.CrewLossPlayersDead,
                start != null && start.allPlayersDead,
                contract,
                _pending.SideObjectivesAvailable,
                _pending.SideObjectivesCompleted);
            _pending.Grade = grade.ToString();
        }

        private static void ApplyHazardPayModifier(TimeOfDay time)
        {
            if (_pending.HazardPayChecked || !HazardPayRule.Pays(_pending.HasContract, _pending.Completed, _pending.Ownership.MathOn))
                return;

            _pending.HazardPayChecked = true;
            StartOfRound start = StartOfRound.Instance;
            if (!QuotaOverhaulRules.TryGetHazardPayPercent(start != null ? start.currentLevel : null, out int percent, out string weatherName))
                return;

            int currentQuota = Mathf.Max(0, time.profitQuota);
            int reward = currentQuota <= 0 || percent <= 0 ? 0 : Mathf.Max(1, Mathf.CeilToInt(currentQuota * (percent / 100f)));
            int newQuota = QuotaOverhaulRules.ClampQuotaTarget(currentQuota - reward, "hazard pay");

            time.profitQuota = newQuota;
            time.UpdateProfitQuotaCurrentTime();

            _pending.HazardPayApplied = true;
            _pending.HazardPayWeather = string.IsNullOrWhiteSpace(weatherName) ? "Eclipse" : weatherName.Trim();
            _pending.HazardPayPercent = percent;
            _pending.HazardPayAmount = reward;
            _pending.RevisedQuota = newQuota;

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Hazard Pay ({_pending.HazardPayWeather}) reduced quota by ${reward} to ${newQuota}.");
        }

        private static void ApplyCrewLossQuotaPenalty(TimeOfDay time)
        {
            if (_pending.CrewLossApplied || !_pending.CrewLossCaptured || !_pending.Ownership.MathOn)
                return;

            // A8-F3: Vanilla never displays FillEndGameStats on moons without a day clock (The Company).
            // Charging a crew-loss quota penalty there would silently raise the quota with no report.
            SelectableLevel level = StartOfRound.Instance != null ? StartOfRound.Instance.currentLevel : null;
            if (!_pending.HasContract && level != null && !level.planetHasTime)
            {
                _pending.CrewLossApplied = true;
                _pending.RevisedQuota = Mathf.Max(0, time.profitQuota);
                return;
            }

            _pending.CrewLossApplied = true;
            float fraction = QuotaOverhaulRules.CalculateDeathPenaltyFraction(
                _pending.CrewLossPlayersDead,
                _pending.CrewLossBodiesInsured,
                _pending.CrewLossPlayerCount);
            // Companion seam (Y4NGZUpgrades' Veteran): may reduce the fraction,
            // never increase it. Null-safe and exception-safe inside the helper.
            fraction = QuotaOverhaulRules.ApplyDeathPenaltyFractionModifier(fraction);
            _pending.CrewLossPenaltyFraction = fraction;

            int currentQuota = Mathf.Max(0, time.profitQuota);
            int penalty = currentQuota <= 0 || fraction <= 0f ? 0 : Mathf.Max(1, Mathf.CeilToInt(currentQuota * fraction));
            if (penalty <= 0)
            {
                _pending.RevisedQuota = currentQuota;
                return;
            }

            int newQuota = QuotaOverhaulRules.ClampQuotaTarget(currentQuota + penalty, "crew loss penalty");
            time.profitQuota = newQuota;
            time.UpdateProfitQuotaCurrentTime();

            _pending.CrewLossPenaltyAmount = penalty;
            _pending.RevisedQuota = newQuota;

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Crew losses increased quota by ${penalty} to ${newQuota}.");
        }

        private const string HudClosedCause = "the end-of-round screen closed before the report was filled in";

        /// <summary>
        /// The ship is ready to land, so the round's report moment has passed. A contract outcome still
        /// pending here had no report retry to settle it: the game never asked for the report or the retry
        /// died with its HUD. A live retry settles its own. Vanilla fills the end-of-round stats only on a
        /// moon with a day clock (<c>StartOfRound.EndOfGameClientRpc</c>), so on a moon without one the
        /// outcome is cleared with one Info line instead of the Warning; the host settled its effects in the
        /// <c>EndOfGameClientRpc</c> prefix, which runs on every moon.
        /// </summary>
        internal static void SettleReportLeftPending()
        {
            if (!_hasPending)
                return;
            // Unity's null: a destroyed HUD reads null, and its coroutine died with it.
            if (_performanceReportApplyCoroutine != null && _performanceReportApplyHost != null)
                return;

            if (!_pending.HasContract)
            {
                ClearPendingOutcome();
                return;
            }

            SelectableLevel level = StartOfRound.Instance != null ? StartOfRound.Instance.currentLevel : null;
            if (_performanceReportApplyCoroutine == null && level != null && !level.planetHasTime)
            {
                if (LogGate.Once($"Contracted.Report.noEndOfRoundScreen.{_outcomeSerial}"))
                {
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts.Report] No performance report for {_pending.DisplayName} on {level.PlanetName}: " +
                        "this moon shows no end-of-round report; the host settled the contract's result without it.");
                }

                ClearPendingOutcome();
                return;
            }

            SettleUnfilledReport(_performanceReportApplyCoroutine != null
                ? HudClosedCause
                : "the game never asked for the report");
        }

        /// <summary>
        /// The round's report did not fill in, for <paramref name="cause"/>, in words a player can report.
        /// Logs the outcome's one Warning when the report had something to show (a contract or a quota
        /// change), and clears the outcome of every kind, so the report preview can open and nothing waits on
        /// it (Y4NGZUpgrades writes the local player's XP lines once <see cref="IsPerformanceReportPendingOrApplying"/>
        /// reads false). Every capture runs earlier in the round, so nothing makes the outcome pending again
        /// before the next round; a host report that arrives later finds no outcome to merge into.
        /// </summary>
        private static void SettleUnfilledReport(string cause)
        {
            if (!_hasPending)
                return;

            Outcome outcome = _pending;
            if ((outcome.HasContract || outcome.RevisedQuota != outcome.QuotaBeforeModifiers)
                && LogGate.Once($"Contracted.Report.unfilled.{_outcomeSerial}"))
            {
                string which = outcome.HasContract ? outcome.DisplayName : "a round without a contract";
                string moon = StartOfRound.Instance?.currentLevel?.PlanetName ?? "an unknown moon";
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Report] Performance report not filled in for {which} on {moon}: {cause}; " +
                    "this round's contract result and quota change are not shown; check for another mod that " +
                    "changes the end-of-round screen, and that every player runs the host's Contracted version.");
            }

            ClearPendingOutcome();
        }

        internal static void BeginPerformanceReportDelayIfNeeded(HUDManager hud, string reason)
        {
            if (hud == null || !_hasPending || !ShouldRenderPerformanceReport(_pending))
                return;

            ContractPerformanceReportUi.BeginPerformanceReportDelay(
                hud,
                reason,
                DescribeOutcome(_pending));
        }

        internal static void QueuePerformanceReportApply(HUDManager hud)
        {
            if (hud == null)
            {
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.ReportDiag] QueuePerformanceReportApply skipped: hud=null.");
                SettleUnfilledReport("the end-of-round screen was missing when the report was asked for");
                return;
            }

            if (!_hasPending)
            {
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.ReportDiag] QueuePerformanceReportApply has no pending report; restoring vanilla report UI.");
                ContractPerformanceReportUi.Restore(hud);
                ContractPerformanceReportUi.CancelPerformanceReportDelay(hud, "queue requested with no pending report");
                return;
            }

            if (_performanceReportApplyCoroutine != null && _performanceReportApplyHost == hud)
            {
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.ReportDiag] QueuePerformanceReportApply skipped: retry coroutine already running.");
                return;
            }

            if (_performanceReportApplyCoroutine != null && _performanceReportApplyHost != null)
            {
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.ReportDiag] QueuePerformanceReportApply stopping previous retry coroutine on old HUD host.");
                // Released before the stop, so the old retry's finally, if it runs, leaves this report to the new one.
                HUDManager previousHost = _performanceReportApplyHost;
                _performanceReportApplyHost = null;
                previousHost.StopCoroutine(_performanceReportApplyCoroutine);
                // A stopped coroutine is not guaranteed to run its finally, so its
                // part-built report goes here.
                ContractPerformanceReportUi.DiscardStagedAssemblyFor(previousHost, "retry moved to a new HUD host");
            }

            ContractsBootstrap.Log?.LogDebug(
                "[MoonContracts.ReportDiag] QueuePerformanceReportApply queued: " +
                $"pending={DescribeOutcome(_pending)}.");
            BeginPerformanceReportDelayIfNeeded(hud, "performance report apply queued");
            // A retry whose HUD was torn down never reached its own close; this
            // report's timing and readback count start from zero.
            ContractPerformanceReportUi.CloseReportWindow();
            _performanceReportApplyHost = hud;
            _performanceReportApplyCoroutine = hud.StartCoroutine(ApplyToPerformanceReportWhenReady(hud));
        }

        private static IEnumerator ApplyToPerformanceReportWhenReady(HUDManager hud)
        {
            bool applied = false;
            bool delayCancelled = false;
            // Why the report did not fill in, for the round's one Warning (SettleUnfilledReport).
            string unfilled = "the report stopped before it was filled in";
            try
            {
                yield return new WaitForEndOfFrame();

                const int MaxAttempts = 90;
                // Frames one report may spend being assembled (three stages) before it
                // is dropped. Assembling is not a failed attempt and does not spend MaxAttempts.
                const int MaxAssemblyFrames = 12;
                int assemblyFrames = 0;
                bool aborted = false;
                string notReady = null;
                for (int attempt = 0; attempt < MaxAttempts;)
                {
                    if (hud == null)
                    {
                        ContractsBootstrap.Log?.LogDebug($"[MoonContracts.ReportDiag] Retry coroutine stopped at attempt {attempt}: hud=null.");
                        unfilled = HudClosedCause;
                        break;
                    }

                    bool lastAttempt = attempt == MaxAttempts - 1;
                    PerformanceReportApplyResult result;
                    try
                    {
                        result = TryApplyToPerformanceReport(hud, out notReady);
                    }
                    catch (Exception ex)
                    {
                        unfilled = $"filling it in threw {ex.GetType().Name}: {ex.Message}";
                        aborted = true;
                        break;
                    }

                    if (result == PerformanceReportApplyResult.Applied)
                    {
                        applied = true;
                        ContractsBootstrap.Log?.LogDebug($"[MoonContracts.ReportDiag] Retry coroutine applied report at attempt {attempt + 1}/{MaxAttempts}.");
                        break;
                    }

                    if (result == PerformanceReportApplyResult.InProgress)
                    {
                        if (++assemblyFrames >= MaxAssemblyFrames)
                        {
                            unfilled = $"it was still being built after {MaxAssemblyFrames} frames";
                            ContractPerformanceReportUi.DiscardStagedAssemblyFor(hud, "assembly frame budget spent");
                            ContractPerformanceReportUi.CancelPerformanceReportDelay(hud, "performance report assembly never finished");
                            delayCancelled = true;
                            aborted = true;
                            break;
                        }

                        yield return null;
                        continue;
                    }

                    assemblyFrames = 0;
                    if (attempt == 0 || lastAttempt)
                        ContractsBootstrap.Log?.LogDebug($"[MoonContracts.ReportDiag] Retry coroutine attempt {attempt + 1}/{MaxAttempts} did not apply report.");

                    attempt++;
                    yield return null;
                }

                if (!aborted)
                {
                    if (hud != null && _hasPending)
                    {
                        unfilled = notReady ?? "the end-of-round screen never became ready";
                        ContractPerformanceReportUi.CancelPerformanceReportDelay(hud, "performance report hierarchy never ready");
                        delayCancelled = true;
                    }
                    else if (!applied)
                    {
                        ContractPerformanceReportUi.CancelPerformanceReportDelay(hud, "performance report retry stopped before apply");
                        delayCancelled = true;
                    }
                }
            }
            finally
            {
                // The report hold Y4NGZUpgrades reads must always reach its close, so any
                // exit that neither applied nor already closed the report closes it here.
                if (!applied && !delayCancelled)
                    ContractPerformanceReportUi.CancelPerformanceReportDelay(hud, "performance report apply aborted");

                // An exit before the final stage leaves no part-built report behind, and gives
                // vanilla's report back so a previous round's injected row never stays on screen (A8-F2).
                if (!applied)
                {
                    ContractPerformanceReportUi.DiscardStagedAssemblyFor(hud, "performance report retry ended");
                    if (hud != null)
                        ContractPerformanceReportUi.Restore(hud);
                }
                ContractPerformanceReportUi.CloseReportWindow();

                // A newer retry on another HUD host owns the fields; leave them to it.
                if (ReferenceEquals(_performanceReportApplyHost, hud))
                {
                    _performanceReportApplyCoroutine = null;
                    _performanceReportApplyHost = null;
                    if (!applied)
                        SettleUnfilledReport(unfilled);
                }
            }
        }

        private static PerformanceReportApplyResult TryApplyToPerformanceReport(HUDManager hud, out string notReadyCause)
        {
            notReadyCause = null;
            if (hud == null)
            {
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.ReportDiag] TryApplyToPerformanceReport skipped: hud=null.");
                notReadyCause = HudClosedCause;
                return PerformanceReportApplyResult.NotReady;
            }

            if (!_hasPending)
            {
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.ReportDiag] TryApplyToPerformanceReport has no pending report; restoring vanilla report UI.");
                ContractPerformanceReportUi.Restore(hud);
                ContractPerformanceReportUi.CancelPerformanceReportDelay(hud, "try apply with no pending report");
                return PerformanceReportApplyResult.Applied;
            }

            // On a client the pending outcome is not final until the host's report
            // lands. Returning false keeps the caller's 90-frame retry loop polling instead
            // of rendering locally-computed quota numbers that would then have to change.
            // If the report never arrives the loop gives up and vanilla's report is left
            // alone, which is preferable to showing a wrong revised quota.
            if (!_hasServerReport && !QuotaOverhaulRules.IsServerRuntime())
            {
                notReadyCause = "the host's round-end report never reached this player";
                return PerformanceReportApplyResult.NotReady;
            }

            MergeServerRoundEndReportIntoPending("performance report apply");

            var outcome = _pending;
            if (!ShouldRenderPerformanceReport(outcome))
            {
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] Performance report injection skipped: " +
                    $"no visible contract/quota modifier. pending={DescribeOutcome(outcome)}.");
                ContractPerformanceReportUi.Restore(hud);
                ContractPerformanceReportUi.CancelPerformanceReportDelay(hud, "pending report skipped");
                ClearPendingOutcome();
                ClearRoundStartContractSnapshot("performance report skipped");
                return PerformanceReportApplyResult.Applied;
            }

            // A report part-way through its assembly keeps the data it started with;
            // the next stage must build the same report, not a fresh copy of it.
            ContractPerformanceReportData report = _stagedReport;
            double dataMilliseconds = 0.0;
            if (report == null || !ContractPerformanceReportUi.IsStagedAssemblyFor(hud, report))
            {
                long dataStart = PerformanceReportAssemblyTiming.Now();
                report = BuildPerformanceReportData(outcome);
                dataMilliseconds = PerformanceReportAssemblyTiming.MillisecondsSince(dataStart);
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] TryApplyToPerformanceReport attempting: " +
                    $"pending={DescribeOutcome(outcome)}, reportTitle='{report.Title}', " +
                    $"directive={DescribeBox(report.Directive)}, crew={DescribeBox(report.CrewLosses)}, " +
                    $"quota={DescribeBox(report.RevisedQuota)}.");
            }

            PerformanceReportApplyResult result = ContractPerformanceReportUi.TryApplyStage(hud, report, dataMilliseconds);
            _stagedReport = result == PerformanceReportApplyResult.InProgress ? report : null;
            if (result == PerformanceReportApplyResult.NotReady)
            {
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.ReportDiag] TryApplyToPerformanceReport UI apply returned false.");
                notReadyCause = ContractPerformanceReportUi.NotReadyCause;
                return result;
            }

            if (result == PerformanceReportApplyResult.InProgress)
                return result;

            ClearPendingOutcome();
            ClearRoundStartContractSnapshot("performance report applied");
            // Debug, because the report's final assembly stage
            // (ContractPerformanceReportUi.ShowStagedReport, reached through TryApplyStage) emits
            // the one Info summary the round end is entitled to, and that line already carries
            // the contract name (it is in the report title) plus the cell count this one lacks.
            ContractsBootstrap.Log?.LogDebug(outcome.HasContract
                ? $"[MoonContracts] Injected {outcome.DisplayName} result into performance report."
                : "[MoonContracts] Injected quota overhaul details into performance report.");
            return PerformanceReportApplyResult.Applied;
        }

        private static bool ShouldRenderPerformanceReport(Outcome outcome) =>
            ContractEffectDisplay.ShouldRenderPerformanceReport(
                outcome.Ownership, outcome.HasContract,
                outcome.Ownership.ReportOn && !outcome.HasContract && ShouldRenderSalvagePerformanceReport(outcome),
                outcome.HazardPayApplied, outcome.CrewLossPenaltyAmount, outcome.CrewLossPlayersDead, outcome.Receipts);

        // A no-contract moon's round reads "-" (NoContractDisplayName), so it is not a Salvage report.
        private static bool ShouldRenderSalvagePerformanceReport(Outcome outcome)
        {
            return !outcome.HasContract
                && string.Equals(
                    outcome.DisplayName,
                    MoonContractCatalog.Get(MoonContractType.None).DisplayName,
                    StringComparison.OrdinalIgnoreCase);
        }

        private static string DescribeOutcome(Outcome outcome)
        {
            return $"hasContract={outcome.HasContract}, display='{outcome.DisplayName}', completed={outcome.Completed}, " +
                $"rewardApplied={outcome.RewardApplied}, penaltyApplied={outcome.PenaltyApplied}, " +
                $"reward={outcome.RewardAmount}, " +
                $"penalty={outcome.PenaltyAmount}, quotaBefore={outcome.QuotaBeforeModifiers}, revisedQuota={outcome.RevisedQuota}, " +
                $"hazardApplied={outcome.HazardPayApplied}, crewPenalty={outcome.CrewLossPenaltyAmount}, " +
                $"ownership={outcome.Ownership}, grade={outcome.Grade ?? "<none>"}, " +
                $"sideObjectives={outcome.SideObjectivesCompleted}/{outcome.SideObjectivesAvailable}, " +
                $"receipts={ContractEffectDisplay.Describe(outcome.Receipts)}";
        }

        private static string DescribeBox(ContractPerformanceReportBox box)
        {
            if (box == null)
                return "<null>";

            string value = !string.IsNullOrWhiteSpace(box.ValueOverride)
                ? box.ValueOverride
                : $"${Mathf.Max(0, box.Amount)}";
            return $"[{box.Heading}|{box.Detail}|{value}|animate={box.Animate}]";
        }

        // PerformanceReportCells.RoundOutcome sets the stamp, title and CONTRACT cell; the XP notes still read the
        // contract's own result.
        private static ContractPerformanceReportData BuildPerformanceReportData(Outcome outcome)
        {
            bool hasOutcome = PerformanceReportCells.RoundOutcome(
                outcome.HasContract, outcome.Completed, ShouldRenderSalvagePerformanceReport(outcome),
                outcome.CrewLossPlayersDead, outcome.CrewLossPlayerCount, out bool completed);
            return new ContractPerformanceReportData
            {
                Title = PerformanceReportCells.Title(hasOutcome, completed, outcome.DisplayName),
                HasOutcome = hasOutcome,
                Completed = completed,
                Directive = PerformanceReportCells.Contract(hasOutcome, completed),
                CrewLosses = PerformanceReportCells.Casualties(outcome.CrewLossPlayersDead),
                PlayerNotes = MoonContractRoundStats.BuildPlayerNotes(
                    outcome.Type,
                    outcome.Completed,
                    outcome.CrewLossPlayersDead,
                    outcome.RevisedQuota),
                GradeOverride = outcome.Grade,
                FooterLines = PerformanceReportCells.FooterLines(
                    outcome.SideObjectivesAvailable, outcome.SideObjectivesCompleted, ContractEffectDisplay.ReceiptLines(outcome.Receipts)),
                RevisedQuota = PerformanceReportCells.Quota(outcome.QuotaBeforeModifiers, outcome.RevisedQuota),
            };
        }

        /// <summary>
        /// True from the round-end capture until Contracted's report is applied, skipped, or settled unfilled
        /// (the apply retry gave up or the end-of-round screen was missing), for every outcome kind, and while
        /// the apply retry runs. Once the ship can land again, <see cref="SettleReportLeftPending"/>
        /// silently clears a no-contract outcome without a live retry. The debug preview refuses
        /// to open while a report is pending.
        /// </summary>
        internal static bool IsPerformanceReportPendingOrApplying =>
            _hasPending || _performanceReportApplyCoroutine != null;

        /// <summary>
        /// The debug preview's report, built from sample figures by the same cell
        /// builders a real outcome goes through, so the preview's cells are the real cells.
        /// Reads and writes no round-end state: the outcome is local and <c>_pending</c> is
        /// never touched. Notes, the grade and the XP note candidates come from the sample
        /// rather than from this round's stats.
        /// </summary>
        internal static ContractPerformanceReportData BuildPreviewReportData(PerformanceReportPreviewSample sample, int slotCount)
        {
            var candidates = new IReadOnlyList<PerformanceReportNoteEntry>[Mathf.Max(0, slotCount)];
            foreach (PerformanceReportPreviewRow row in sample.Rows)
            {
                if (row.Slot >= 0 && row.Slot < candidates.Length)
                    candidates[row.Slot] = row.XpNoteCandidates;
            }

            return new ContractPerformanceReportData
            {
                Title = PerformanceReportCells.Title(hasOutcome: true, completed: true, sample.ContractName),
                HasOutcome = true,
                Completed = true,
                Directive = PerformanceReportCells.Contract(hasOutcome: true, completed: true),
                CrewLosses = PerformanceReportCells.Casualties(sample.PlayersDead),
                RevisedQuota = PerformanceReportCells.Quota(sample.QuotaBeforeModifiers, sample.RevisedQuota),
                PlayerNotes = sample.BuildPlayerNotes(slotCount),
                GradeOverride = sample.Grade,
                FooterLines = PerformanceReportCells.FooterLines(
                    sample.SideObjectivesAvailable, sample.SideObjectivesCompleted, sample.FooterReceiptLines),
                IsPreview = true,
                PreviewXpNoteCandidates = candidates,
            };
        }
    }
}
