using System;
using System.Collections.Generic;
using System.Linq;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
using Y4NGZCompany.Contracts.ContainmentBreach;
using Y4NGZCompany.Contracts.Payload;
using Y4NGZCompany.Contracts.WasteDisposal;
using Y4NGZCompany.Contracts.PestControl;
using Y4NGZCompany.Contracts.Lgu;
using Y4NGZCompany.Contracts.ObjectiveHints;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Contracts.Survey;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCompany.Facility.Lockdown;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Moons;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static MoonContractType _lastRuntimeContract = MoonContractType.None;

        // Round end reaches ResetRunState from the ShipLeave postfix (an automatic departure gets
        // there too, through ShipLeaveAutomatically's gameOverAnimation), the EndOfGameClientRpc
        // prefix and the SetShipReadyToLand postfix, and a disconnect adds one more call. Every
        // pass would re-run ResetBlackoutRuntimeState, which restores the blackout power while a
        // blackout is set up, and MoonEscalationState.ResetRunState. Only the first pass of a
        // round has anything to do, apart from the deferred teardown below. The guard is keyed on
        // the round's identity rather than a bare flag so a lobby that never reaches
        // PrimeCurrentContractForRound still recovers: a new seed or level is by itself enough to
        // release it.
        //
        // The deferral mode is part of the key, because within one round the two calls are not
        // interchangeable. MoonContractPatches' ShipLeave_Postfix calls
        // ResetRunState(deferEntityTeardown: true), which sets MoonEscalationState's
        // _departureTeardownPending and deliberately leaves the escalation entities standing;
        // the EndOfGameClientRpc prefix then calls ResetRunState() with defer=false,
        // and THAT call is the only teardown a client ever gets - vanilla's
        // UnloadSceneObjectsEarly sweep, which MoonContractEscalationDepartureSweepPatch rides,
        // is server-only - as well as the safety net on the host when the sweep never runs
        // (host disconnect, aborted departure). Collapsing it into the deferred pass would
        // strand a client's escalation entities for the rest of the session.
        //
        // So: a defer=false pass always runs after a defer=true one for the same round, and
        // clears the mirrored pending flag; a defer=true pass after a defer=false one is the
        // no-op. _runResetDeferralPending mirrors MoonEscalationState._departureTeardownPending
        // (which is private to that type), and the guard never skips while it is set.
        private static long _lastRunResetRoundKey = long.MinValue;
        private static bool _runResetDeferralPending;

        private static long GetRunResetRoundKey()
        {
            StartOfRound start = StartOfRound.Instance;
            int seed = start != null ? start.randomMapSeed : 0;
            int level = start?.currentLevel != null ? start.currentLevel.levelID : -1;
            return ((long)seed << 32) ^ (uint)level;
        }

        /// <summary>Releases the <see cref="ResetRunState"/> per-round guard. Called when a
        /// round or a lobby starts, so the next round end resets for real.</summary>
        private static void ReleaseRunResetGuard()
        {
            _lastRunResetRoundKey = long.MinValue;
            _runResetDeferralPending = false;
        }

        /// <summary>Resets the round's contract runtime. <paramref name="deferEntityTeardown"/> is
        /// passed straight through to the escalations: at ship-leave their spawned entities
        /// stay standing until vanilla's own end-of-round sweep clears the moon, while every flag,
        /// timer and ledger here still resets on the spot.</summary>
        internal static void ResetRunState(bool deferEntityTeardown = false)
        {
            // The objective hint is local presentation, so it is torn down on every reset
            // call, ahead of the once-per-round dedupe below: an open blink window must never
            // outlive the round, a disconnect or a lobby change.
            ObjectiveHintRuntime.ResetRunState();
            if (MoonContractRunGate.Disconnecting)
            {
                AssignmentEffectSummaries.Clear();
                // The host's verdicts belong to the lobby being left.
                HostNoContractVerdicts.Clear();
                SentNoContractVerdicts.Clear();
            }
            _locateTileBoundsCount = 0;
            _locateTileBoundsDungeon = null;
            BlackoutFlowScans.Clear();
            ClearHostApprovedFlows();
            ResetCrewLocateState();
            long roundKey = GetRunResetRoundKey();
            // A non-deferred pass owes the escalations an entity teardown that the deferred
            // pass explicitly did not do, so it is never skipped while that debt is open.
            bool owesEntityTeardown = !deferEntityTeardown && _runResetDeferralPending;
            if (roundKey == _lastRunResetRoundKey && !owesEntityTeardown)
            {
                ContractsBootstrap.Log?.LogDebug(
                    $"[MoonContracts] Contract run state already reset for this round (deferEntityTeardown={deferEntityTeardown}); skipping duplicate reset.");
                return;
            }

            _lastRunResetRoundKey = roundKey;
            _runResetDeferralPending = deferEntityTeardown;
            // The progression replay ledger is deliberately NOT cleared here. This method is
            // called from ShipLeave_Postfix immediately after the round's ContractCompleted /
            // ContractFailed events are published, so clearing it here would delete exactly the
            // events a client is most likely to still be missing. The ledger is keyed by round id
            // inside ContractProgressionNetwork and expires on the next round's first event.
            BlackoutBreakerActorLatch.Clear();
            _containmentCreditedWave = 0;
            MoonEscalationState.ResetRunState(deferEntityTeardown);
            PayloadContract.ResetRunState(deferEntityTeardown);
            WasteDisposalContract.ResetRunState();
            PestControlContract.ResetRunState();
            // Ensure Y4NGZCore's placement reservations and cached grids always clear on round end
            // even when LethalCCTV is not installed (previously only InteriorSupportSpawner called this).
            Y4NGZCompany.Facility.Interior.Placement.InteriorPlacementService.ResetRunState();
            _lastRuntimeContract = MoonContractType.None;
            _nextWhistleblowerGuardSweepAt = 0f;
            WhistleblowerEnemySweepBuffer.Clear();
            WhistleblowerScanRejectedEnemies.Clear();
            _nextWhistleblowerEnemyScanAt = 0f;
            ClearWhistleblowerEnemyReference();
            _whistleblowerEscapeCount = 0;
            _whistleblowerNeutralized = false;
            // The extraction latch dies with the run it belongs to, beside the two
            // latches it sits next to.
            _whistleblowerExtracted = false;
            _blacksiteDepartedPublished.Clear();
            ResetBlackoutRuntimeState("run reset");
            _salvageKnownTotalValue = 0;
            InvalidateSalvageScrapCache();
            _containmentStarted = false;
            _containmentCompleted = false;
            _containmentFailed = false;
            _containmentInsideSeconds = 0f;
            _containmentNextUpdateTime = 0f;
            _containmentLastUpdateTime = 0f;
            _containmentLockdownStartTime = 0f;
            _containmentNextPowerRestoreTime = 0f;
            _containmentBreakerBox = null;
            _containmentNextBreakerSearch = 0f;
            _containmentWave = 0;
            _containmentPendingWaveSpawns = 0;
            _containmentPendingWave = 0;
            _containmentSpawnDeadline = 0f;
            _containmentPoolRetryAt = 0f;
            _containmentApproach = null;
            _containmentWithdrawn = false;
            _containmentWarningStage = 0;
            _containmentLastVent = default;
            _containmentRandom = null;
            _containmentEnemyPool = null;
            _containmentLockedDown = false;
            _containmentPowerRestored = false;
            _containmentHostWaveCount = 0;
            _containmentHostWaveDurationSeconds = 0;
            _containmentClientSynced = false;
            _containmentClientPhase = ContainmentBreachPhase.Idle;
            _containmentNextSnapshotAt = 0f;
            _containmentEmptyInsideSince = -1f;
            ContainmentWaveHunter.ResetRunState();
            LockdownGates.End();
            // The CCTV round reset lives in LethalCCTV's own CctvRoundLifecyclePatches, which
            // hooks the same vanilla moments this method is called from. Reaching across for it
            // would be a hard reference to an optional plugin, and a reflective call would only
            // re-time work that plugin already does.
            InteriorAnchorService.ResetRunState();
            ShadowRaidContract.ResetRunState();
            AuthoredInteriorTileInjectionService.ResetRunState();
            AuthoredPlacementRoundReport.ResetRound();
            ResetSurveyTargetScan();
            ResetWhistleblowerPlacementScan();
            _surveyExteriorEntrance = null;
            _surveyExteriorEntranceRetryAt = 0f;
            _surveyTargets = null;
            _surveyTargetsInitialized = false;
            _surveyDropshipCarrying = false;
            _surveyDronesDelivered = false;
            _surveyShipFallbackSpent = false;
            _surveyBeaconsInShip = false;
            _surveyBeaconGrabbed = false;
            _surveySpareDelivered = false;
            _surveyBeaconsLostShortfall = false;
            _surveyDeliveredAt = 0f;
            _surveyShortfallSince = -1f;
            // Clears the LGU objective latches, the cached LGU components and the
            // hoarding-bug cull count. A component cached across a round would be a destroyed
            // Unity object that only the overloaded null operator rejects.
            LguContractRuntime.ResetRunState();
            ContractSpatialAudio.ResetRunState();
            // The scaled shot copies belong to the round whose clips they were built from.
            Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteAudioPolicy.ResetRunState();
            // The voice-clip stage re-checks the next round's clips; compilation is per process.
            Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteRuntimePrewarm.ResetRunState();
            CodeRebirthCrashedShipObjectiveState.ResetRunState();
            // The Wesley side objective, its reveal latch and its cached controller and props.
            SideObjectiveState.ResetRunState();
            ShipPowerEscalationObjectiveState.ResetRunState();
            ResetCrewLocateState();
        }

        internal static char GetCurrentRiskTier()
        {
            return GetRiskTier(StartOfRound.Instance?.currentLevel);
        }

        internal static char GetRiskTier(SelectableLevel level)
        {
            return ContractConfigRules.ResolveRiskTier(level?.riskLevel ?? string.Empty);
        }

        internal static string GetCurrentContractDebugContext()
        {
            var start = StartOfRound.Instance;
            SelectableLevel currentLevel = start?.currentLevel;
            MoonContractType contract = currentLevel != null ? GetContractForLevel(currentLevel) : MoonContractType.None;
            return $"current={FormatLevelForLog(currentLevel)}, contract={contract}, display='{MoonContractCatalog.Get(contract).DisplayName}'";
        }

        internal static string GetLevelDebugName(SelectableLevel level)
        {
            return FormatLevelForLog(level);
        }

        internal static List<MoonContractObjective> GetCurrentObjectives()
        {
            return GetObjectives(GetCurrentContract());
        }

        /// <summary>Text and key of the shared closing objective every contract ends on. The key's one
        /// definition is <see cref="MoonContractObjective.ReturnObjectiveKey"/>, which the card's step-sound rule reads.</summary>
        internal const string ReturnObjectiveText = "Return to orbit";
        internal const string ReturnObjectiveKey = MoonContractObjective.ReturnObjectiveKey;

        /// <summary>
        /// The contract's objective list plus the shared closing line. Every contract ends on
        /// <see cref="ReturnObjectiveText"/>: it completes once the rest of the list is complete
        /// and the ship is on its way out, which is the same <c>shipIsLeaving</c> gate the
        /// round-end outcome capture runs on. This is the one place that line lives; contracts
        /// carry no departure rows of their own.
        /// Salvage (no contract) has its own scrap telemetry and takes no closing line.
        /// </summary>
        internal static List<MoonContractObjective> GetObjectives(MoonContractType contractType)
        {
            List<MoonContractObjective> objectives = GetContractObjectives(contractType);
            if (contractType == MoonContractType.None || objectives == null || objectives.Count == 0)
                return objectives;

            bool othersComplete = true;
            for (int i = 0; i < objectives.Count; i++)
                othersComplete &= objectives[i].IsComplete;

            StartOfRound start = StartOfRound.Instance;
            bool departed = othersComplete && start != null && start.shipIsLeaving;
            objectives.Add(new MoonContractObjective(ReturnObjectiveText, departed ? 1 : 0, 1, key: ReturnObjectiveKey));
            return objectives;
        }

        private static List<MoonContractObjective> GetContractObjectives(MoonContractType contractType)
        {
            switch (contractType)
            {
                case MoonContractType.Whistleblower:
                    return GetWhistleblowerObjectives();
                case MoonContractType.BlackoutAudit:
                    return GetBlackoutAuditObjectives();
                case MoonContractType.ShadowRaid:
                    return GetShadowRaidObjectives();
                case MoonContractType.ContainmentBreach:
                    return GetContainmentBreachObjectives();
                case MoonContractType.Survey:
                    return GetSurveyObjectives();
                case MoonContractType.Payload:
                    return PayloadContract.GetObjectives();
                case MoonContractType.WasteDisposal:
                    return WasteDisposalContract.GetObjectives();
                case MoonContractType.PestControl:
                    return PestControlContract.GetObjectives();
                // The LGU-backed directives derive every line from state Lategame Upgrades
                // has already replicated. They must not fall through to the Salvage objectives
                // below - that would put "Recover valuable scrap" on a contract that is not
                // about scrap.
                case MoonContractType.LguDataRetrieval:
                case MoonContractType.LguExtermination:
                case MoonContractType.LguExtraction:
                case MoonContractType.LguExorcism:
                case MoonContractType.LguDefusal:
                    return LguContractRuntime.GetObjectives(contractType);
                default:
                    return GetSalvageObjectives();
            }
        }

        internal static void UpdateActiveContractMechanics()
        {
            long passStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                UpdateActiveContractMechanicsCore();
            }
            finally
            {
                // Every exit charges the shared frame budget the later contract runtime steps defer against.
                ContractRuntimeFrameBudget.Shared.Charge(Time.frameCount, ContractRuntimeFrameBudget.ElapsedMilliseconds(passStart));
            }
        }

        private static void UpdateActiveContractMechanicsCore()
        {
            long step = System.Diagnostics.Stopwatch.GetTimestamp();
            TryRegisterAssignmentSnapshotHandler();
            step = MarkMechanicsStep(MechanicsStepRegisterHandler, step);
            // TryRegisterAssignmentSnapshotHandler short-circuits once its own messaging
            // manager is latched, so the progression channel needs its own tick to retry the
            // replay request a client's first attempt may have raced. The departure and Survey
            // in-ship subscribers go up BEFORE the transport, so a replayed event cannot land on a
            // peer that has nothing listening for it. All are idempotent and all run on clients.
            EnsureBlacksiteDepartureHandler();
            EnsureSurveyBeaconsInShipHandler();
            ContractProgressionNetwork.EnsureNetworkHandlers();
            step = MarkMechanicsStep(MechanicsStepProgressionHandlers, step);
            // Runs above the runtime-active gate below - the round-end report has to be
            // retried while the crew is in orbit, when no contract runtime is active.
            MoonContractRoundEndState.TickPendingRoundEndBroadcast();
            ContractEffectRuntime.Tick(); // Owed contract effects retry in orbit and ride the dropship once landed.
            step = MarkMechanicsStep(MechanicsStepRoundEndBroadcast, step);
            bool runtimeActive = IsContractRuntimeActive();
            if (NetworkManager.Singleton?.IsServer == true && Time.realtimeSinceStartup >= _nextAssignmentSnapshotAt)
            {
                _nextAssignmentSnapshotAt = Time.realtimeSinceStartup + 5f;
                // A15-F16: skip contract-specific broadcasts while in orbit and skip periodic
                // orbit assignment broadcasts when solo (no remote peers to sync).
                bool hasRemoteClients = NetworkManager.Singleton.ConnectedClientsList != null
                    && NetworkManager.Singleton.ConnectedClientsList.Count > 1;
                if (runtimeActive || hasRemoteClients)
                    SendAssignmentSnapshot();
                if (runtimeActive)
                {
                    SendBlackoutZoneSnapshot();
                    SendSurveyStateSnapshot();
                    SendContainmentStateSnapshot();
                    SendCrewLocateStateSnapshot();
                }
                step = MarkMechanicsStep(MechanicsStepSnapshotBroadcast, step);
            }
            if (runtimeActive)
                TickCrewLocateSync();
            if (!runtimeActive)
            {
                if (HasInactiveBlackoutState())
                    ClearInactiveBlackoutState("contract runtime inactive");
                if (_lastRuntimeContract == MoonContractType.ContainmentBreach)
                    ReleaseInterruptedContainment();
                _lastRuntimeContract = MoonContractType.None;
                _nextWhistleblowerGuardSweepAt = 0f;
                _mechanicsBranchLabel = null;
                return;
            }

            MoonContractType currentContract = GetCurrentContract();
            HandleRuntimeContractTransition(currentContract);
            step = MarkMechanicsStep(MechanicsStepContractTransition, step);
            // The branch cost is meaningless without knowing which contract paid it, so the
            // active contract's name rides along into the slow-pass line.
            _mechanicsBranchLabel = currentContract.ToString();

            switch (currentContract)
            {
                case MoonContractType.BlackoutAudit:
                    UpdateBlackoutAudit();
                    break;
                case MoonContractType.ShadowRaid:
                    UpdateShadowRaidMarkerState();
                    break;
                case MoonContractType.Whistleblower:
                    UpdateWhistleblowerContract();
                    break;
                case MoonContractType.ContainmentBreach:
                    UpdateContainmentBreach();
                    break;
                case MoonContractType.Survey:
                    UpdateSurvey();
                    break;
                case MoonContractType.Payload:
                    PayloadContract.UpdateRuntime();
                    break;
                case MoonContractType.WasteDisposal:
                    // The landing branch's children (WasteDisposal.Landing.*) join the slow-pass line.
                    using (new MoonContractTimingScope.Collection(MoonContractRuntimePatch.SubStepRecorder))
                        WasteDisposalContract.UpdateRuntime();
                    break;
                case MoonContractType.PestControl:
                    PestControlContract.UpdateRuntime();
                    break;
                // LGU drives the contract itself; Contracted's tick only reads it. It runs
                // on clients too, because every objective on these cards is derived locally.
                case MoonContractType.LguDataRetrieval:
                case MoonContractType.LguExtermination:
                case MoonContractType.LguExtraction:
                case MoonContractType.LguExorcism:
                case MoonContractType.LguDefusal:
                    LguContractRuntime.UpdateRuntime(currentContract);
                    break;
            }

            MarkMechanicsStep(MechanicsStepContractBranch, step);
        }

        private static void HandleRuntimeContractTransition(MoonContractType currentContract)
        {
            bool runtimeContractChanged = _lastRuntimeContract != currentContract;
            if (runtimeContractChanged)
            {
                if ((_lastRuntimeContract == MoonContractType.BlackoutAudit || currentContract != MoonContractType.BlackoutAudit)
                    && HasInactiveBlackoutState())
                {
                    ClearInactiveBlackoutState($"contract changed from {_lastRuntimeContract} to {currentContract}");
                }
                if (_lastRuntimeContract == MoonContractType.ContainmentBreach)
                    ReleaseInterruptedContainment();
                _lastRuntimeContract = currentContract;
            }
            else if (currentContract != MoonContractType.BlackoutAudit && HasInactiveBlackoutState())
            {
                ClearInactiveBlackoutState($"active contract is {currentContract}");
            }

            if (ShouldRunWhistleblowerGuardSweep(currentContract, runtimeContractChanged))
            {
                RemoveWhistleblowerFromLevelSpawnPools(currentContract);
                RemoveNonContractWhistleblowers(currentContract);
            }
        }

        private static bool IsContractRuntimeActive()
        {
            var start = StartOfRound.Instance;
            return start != null
                && !start.inShipPhase
                && !start.shipIsLeaving
                && start.shipHasLanded;
        }

        internal static void PrimeCurrentContractForRound()
        {
            // A round is starting, so the previous round's reset guard is spent.
            ReleaseRunResetGuard();
            MoonContractType currentContract = GetCurrentContract();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Priming round contract: {GetCurrentContractDebugContext()}.");

            switch (currentContract)
            {
                case MoonContractType.BlackoutAudit:
                    _blackoutNextPowerForceTime = 0f;
                    if (IsContractRuntimeActive())
                        UpdateBlackoutAudit();
                    break;
                case MoonContractType.ContainmentBreach:
                    if (IsContractRuntimeActive())
                    {
                        EnsureContainmentInteriorPowerOn("round prime");
                        LockdownGates.EnsurePrepared();
                    }
                    break;
                case MoonContractType.Whistleblower:
                    if (IsContractRuntimeActive())
                        UpdateWhistleblowerContract();
                    break;
            }

            StartOfRound start = StartOfRound.Instance;
            FreezeEffectRollForRound(start != null ? start.currentLevel : null);
        }

        /// <summary>One Warning per session per member when vanilla's <c>ItemDropship</c> lacks something Contracted reaches by reflection.</summary>
        internal static void WarnItemDropshipMemberMissing(string member, string effect)
        {
            if (!LogGate.Once("Contracted.ItemDropship." + member, LogScope.Session))
                return;

            GameNetworkManager network = GameNetworkManager.Instance;
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.Dropship] ItemDropship.{member} was not found (game version {(network != null ? network.gameVersionNum.ToString() : "unknown")}); "
                + $"{effect}; check that Contracted supports this Lethal Company version.");
        }

        private static string FormatCountdown(int seconds)
        {
            seconds = Mathf.Max(0, seconds);
            int minutes = seconds / 60;
            int remainder = seconds % 60;
            return $"{minutes:00}:{remainder:00}";
        }

        private static SelectableLevel FindLevelById(int levelId)
        {
            var levels = StartOfRound.Instance?.levels;
            if (levels == null)
                return null;

            foreach (var level in levels)
            {
                if (level != null && level.levelID == levelId)
                    return level;
            }

            if (levelId >= 0 && levelId < levels.Length && levels[levelId] != null)
                return levels[levelId];

            return null;
        }

        private static int GetAssignmentKey(SelectableLevel level)
        {
            int index = FindLevelIndex(level);
            if (index >= 0)
                return index;

            return level != null ? level.levelID : -1;
        }

        internal static int FindLevelIndex(SelectableLevel level)
        {
            var levels = StartOfRound.Instance?.levels;
            if (level == null || levels == null)
                return -1;

            for (int i = 0; i < levels.Length; i++)
            {
                if (ReferenceEquals(levels[i], level))
                    return i;
            }

            return -1;
        }

        private static string FormatLevelForLog(SelectableLevel level)
        {
            if (level == null)
                return "<none>";

            string planet = string.IsNullOrWhiteSpace(level.PlanetName)
                ? level.name ?? "<unnamed>"
                : level.PlanetName;

            return $"{planet} (index={FindLevelIndex(level)}, levelID={level.levelID}, asset='{level.name ?? "<unnamed>"}')";
        }

        private static List<IntWithRarity> FilterDungeonFlowsForContract(
            RoundManager round,
            SelectableLevel level,
            MoonContractType contract,
            List<IntWithRarity> entries,
            out string reason)
        {
            reason = string.Empty;
            if (entries == null || entries.Count == 0 || contract == MoonContractType.None)
                return entries ?? new List<IntWithRarity>();

            ContractSelectionProfile profile = ContractsBootstrap.ContractSelection?.Get(contract);
            bool hasWhitelist = profile != null && profile.InteriorAllows.Count > 0;

            var kept = new List<IntWithRarity>();
            var filtered = new List<string>();
            var inputs = new ContractRollInputs();
            for (int i = 0; i < entries.Count; i++)
            {
                IntWithRarity entry = entries[i];
                if (entry == null)
                    continue;

                string flowName = GetDungeonFlowName(round, entry.id);
                ContractEligibilityDecision eligibility = EvaluateContractEligibility(level, contract, inputs, flowName, includeWeight: false);
                if (!eligibility.Allowed)
                {
                    filtered.Add(flowName);
                    continue;
                }

                kept.Add(entry);
            }

            if (filtered.Count > 0 || hasWhitelist)
            {
                reason = $"interior config kept {kept.Count}/{entries.Count}";
                if (filtered.Count > 0)
                    reason += $" (filtered: {string.Join(", ", filtered.Distinct(StringComparer.OrdinalIgnoreCase))})";
            }

            return kept;
        }

        private static string GetDungeonFlowName(RoundManager round, int dungeonTypeId)
        {
            if (round?.dungeonFlowTypes == null || dungeonTypeId < 0 || dungeonTypeId >= round.dungeonFlowTypes.Length)
                return $"#{dungeonTypeId}";

            string name = round.dungeonFlowTypes[dungeonTypeId]?.dungeonFlow?.name;
            return string.IsNullOrWhiteSpace(name) ? $"#{dungeonTypeId}" : $"{name}#{dungeonTypeId}";
        }

        // This machine's own "never takes a contract" rule: Core's moon exclusion with every
        // Special Moon included, which reads this machine's Special Moons list. The host's answer is
        // authoritative: it gates the roll and travels in the assignment snapshot (IsNoContractLevel).
        private static bool IsNoContractLevelLocally(SelectableLevel level)
        {
            return MoonExclusionRule.IsExcluded(level, includeSpecialMoons: true);
        }
    }
}
