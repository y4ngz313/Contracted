using System;
using System.Collections.Generic;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
using Y4NGZCompany.Escalations.Congregation;
using Y4NGZCore.Moons;
namespace Y4NGZCompany.Escalations._Shared
{
    internal static partial class MoonEscalationState
    {
        /// <summary>Set when the round's reset ran at ship-leave and deliberately left the
        /// escalation's entities standing. Cleared by whichever teardown runs first:
        /// <see cref="CompleteDeferredTeardown"/> at vanilla's end-of-round sweep, or a plain
        /// <see cref="ResetRunState"/> from the end-of-game RPC if the sweep never ran.</summary>
        private static bool _departureTeardownPending;

        private static RuntimeEscalationKind _runtimeEscalation = RuntimeEscalationKind.Unrolled;

        // B3-F3: delay The Stranger's HUD belt/card reveal until he closes within 32 m of a local
        // player or 60 s has elapsed, so the HUD does not spoil his spawn across the map.
        internal static bool HasActiveEscalation =>
            IsStrangerHudVisible || IsBlacksiteActive || CongregationEscalationState.IsActive;
        internal static string ActiveTitle =>
            IsStrangerHudVisible
                ? "THE STRANGER"
                : IsBlacksiteActive ? "BLACKSITE RETRIEVAL" : CongregationEscalationState.ActiveTitle;

        /// <summary>Resets the run. <paramref name="deferEntityTeardown"/> keeps the escalation's
        /// spawned entities and props alive instead of retiring them here: the ship-leave
        /// reset leaves them standing until vanilla itself clears the moon, several seconds
        /// after the lever's RPC lands.
        /// Everything else - flags, timers, pending spawns - still resets immediately, and the
        /// round's outcome has already been captured by the caller either way.</summary>
        internal static void ResetRunState(bool deferEntityTeardown = false)
        {
            CancelStrangerSpawn("run reset");
            StopStrangerSpawnPlacementCache("run reset");
            if (deferEntityTeardown)
            {
                _departureTeardownPending = true;
            }
            else
            {
                _departureTeardownPending = false;
                BlacksiteHardDriveObjectiveService.ResetRunState();
                DespawnSpawnedObjects();
            }
            CongregationEscalationState.ResetRunState(deferEntityTeardown);
            _runtimeEscalation = RuntimeEscalationKind.Unrolled;
            _scheduled = false;
            _rollFailed = false;
            _active = false;
            _strangerScheduled = false;
            _strangerActive = false;
            _strangerComplete = false;
            _strangerFailed = false;
            _strangerTriggerTime = 0f;
            _strangerActiveStartTime = 0f;
            _strangerHudRevealed = false;
            _strangerClientActivatedAt = 0f;
            _strangerEnemy = null;
            _strangerTarget = null;
            _strangerTargetPlayerIndex = -1;
            _strangerSpawnRoutine = null;
            _strangerInstantiateOperation = null;
            _strangerSpawnInProgress = false;
            _strangerSpawnPlacementCache = null;
            _strangerBundyPrefabPrewarmed = false;
            _landingInProgress = false;
            _announcementShown = false;
            _complete = false;
            _triggerTime = 0f;
            _landingStartTime = 0f;
            _cratesTotal = 0;
            _cratesOpened = 0;
            _pendingPlan = default;
            _pendingOutsideMain = Vector3.zero;
            _pendingInsideMain = Vector3.zero;
            _pendingInsideFireExit = Vector3.zero;
            _pendingOutsideFireExit = Vector3.zero;
            _pendingInteriorClearRoute = Array.Empty<Vector3>();
            _blacksiteShip = null;
            _blacksiteMission = null;
            BlacksiteSoldiers.Clear();
            _nextExtractionCheckTime = 0f;
            _blacksitePayloadWaitStartedAt = 0f;
            _debugForcedKind = null;
            _debugForcedDelaySeconds = 0f;
            _debugForceLastRefusal = null;
            RoundEntranceCache.Clear();
            BlacksiteWorldLadder.All.Clear();
            // Per round, not per session: an overflow is moon-specific evidence, and a session latch
            // would hide it on every moon after the first one that tripped it.
            ResetLandingPlacementJob();
            ResetSoldierDeployment();
            // The tracer is per round; the next round's first server frame starts another.
            BlacksiteHitchTracer.Stop();
        }

        /// <summary>Retires whatever the ship-leave reset left standing. Called from vanilla's own
        /// end-of-round sweep, so escalation entities live exactly as long as vanilla enemies do.
        /// Idempotent: the sweep already despawned every <c>EnemyAI</c> before this runs, so most of
        /// what remains is null, and only the props vanilla ignores - the Blacksite ship, the
        /// mission drive, the ritual fire - are still standing.</summary>
        internal static void CompleteDeferredTeardown(string reason)
        {
            if (!_departureTeardownPending)
                return;

            _departureTeardownPending = false;
            int standing = 0;
            for (int i = 0; i < SpawnedObjects.Count; i++)
            {
                if (SpawnedObjects[i] != null)
                    standing++;
            }

            BlacksiteHardDriveObjectiveService.ResetRunState();
            DespawnSpawnedObjects();
            CongregationEscalationState.CompleteDeferredTeardown(reason);
            BlacksiteMonsterTargeting.Reset();
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Escalation] Deferred departure teardown ran ({reason}); " +
                $"{standing} object(s) still standing when it did.");
        }

        private static void UpdateRuntimeCore()
        {
            long stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
            EnsureNetworkHandlers();
            RecordRuntimeStep("EnsureNetworkHandlers", stepStart);

            stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
            CongregationEscalationState.UpdateRuntime(canSchedule: false);
            RecordRuntimeStep("Congregation.UpdateRuntime(idle)", stepStart);

            // Peer-local preparation starts as soon as the existing escalation snapshot names
            // Blacksite, before preflight/inbound deployment and before the server authority gate.
            // Both owners run units in BlacksitePreparationLane, never in the same frame.
            stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
            BlacksiteAudioPolicy.PrepareRuntimeAudio(
                _runtimeEscalation == RuntimeEscalationKind.BlacksiteRetrieval && !_complete);
            RecordRuntimeStep("Blacksite.AudioPreparation", stepStart);

            // The squad's first-use costs (method compilation, the soldier controller's
            // animation events), paid on frames with headroom ahead of the first stow on every peer.
            stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
            BlacksiteRuntimePrewarm.Advance(
                _runtimeEscalation == RuntimeEscalationKind.BlacksiteRetrieval && !_complete);
            RecordRuntimeStep("Blacksite.Prewarm", stepStart);

            if (!IsRoundRuntimeActive())
                return;

            if (!IsServer())
                return;

            // The hitch tracer lives on the server for the round while Blacksite debug
            // logging is on; with logging off this is one config read per frame and nothing else.
            BlacksiteHitchTracer.EnsureServer();

            stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
            UpdateStrangerReference();
            RecordRuntimeStep("UpdateStrangerReference", stepStart);

            if (_runtimeEscalation == RuntimeEscalationKind.Unrolled)
            {
                stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
                RollRuntimeEscalation();
                RecordRuntimeStep("RollRuntimeEscalation", stepStart);
            }

            switch (_runtimeEscalation)
            {
                case RuntimeEscalationKind.None:
                    return;
                case RuntimeEscalationKind.Stranger:
                    stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    UpdateStrangerEscalation();
                    RecordRuntimeStep("UpdateStrangerEscalation", stepStart);
                    return;
                case RuntimeEscalationKind.Congregation:
                    if (!CongregationEscalationState.HasRolledOrActive)
                    {
                        stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        CongregationEscalationState.ScheduleRuntimeSelection();
                        RecordRuntimeStep("Congregation.ScheduleRuntimeSelection", stepStart);
                    }

                    stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    CongregationEscalationState.UpdateRuntime(canSchedule: true);
                    RecordRuntimeStep("Congregation.UpdateRuntime(schedule)", stepStart);
                    return;
                case RuntimeEscalationKind.BlacksiteRetrieval:
                    stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    UpdateBlacksiteRetrievalEscalation();
                    RecordRuntimeStep("UpdateBlacksiteRetrievalEscalation", stepStart);
                    return;
                default:
                    return;
            }
        }

        internal static List<MoonContractObjective> GetActiveObjectives()
        {
            if (IsStrangerHudVisible)
            {
                // The Stranger hunts one specific player. That player is told so; the
                // rest of the crew reads a plain survive line. The keys differ so a retarget
                // registers as a semantic change on the card.
                bool hunted = IsLocalPlayerStrangerTarget();
                return new List<MoonContractObjective>
                {
                    new MoonContractObjective(
                        hunted ? "IT IS HUNTING YOU" : "SURVIVE THE HUNT",
                        _strangerComplete ? 1 : 0,
                        1,
                        kind: MoonContractObjectiveKind.Status,
                        key: hunted ? "stranger.hunted" : "stranger.hunt",
                        lethal: true)
                };
            }

            BlacksiteRetrievalMissionController mission =
                BlacksiteHardDriveObjectiveService.ActiveMission;
            if (mission != null)
                return new List<MoonContractObjective> { mission.BuildObjective() };

            if (!_active)
                return CongregationEscalationState.GetActiveObjectives();

            return new List<MoonContractObjective>
            {
                new MoonContractObjective("Locate the blacksite hard drive", 0, 1, key: "blacksite.locate")
            };
        }

        // Cached so the roll does not allocate a delegate for Unity's global draw.
        private static readonly Func<float> UnityRandomValue = () => UnityEngine.Random.value;

        private static void RollRuntimeEscalation()
        {
            // A kind armed for this landing replaces the roll; refused, the reason is logged and kept
            // for the debug state, and the round rolls as usual.
            bool armedForceApplied = false;
            if (ArmedDebugForce.TryUse(out (RuntimeEscalationKind Kind, float DelaySeconds) armed))
            {
                string refusal = ApplyDebugForce(armed.Kind, armed.DelaySeconds);
                armedForceApplied = refusal == null;
                if (!armedForceApplied)
                {
                    _debugForceLastRefusal = refusal;
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Escalation] Armed debug force of {FormatRuntimeEscalation(armed.Kind)} refused: {refusal}");
                }
            }

            // Each input is read only once the draw's steps before it have passed: reading the
            // round's contract can roll the contract table.
            bool levelEligible = !armedForceApplied && CanCurrentLevelReceiveEscalation();
            MoonContractType currentContract = MoonContractType.None;
            bool blacksiteContractResolved = false;
            RuntimeEscalationSwitches switches = default;
            if (levelEligible)
            {
                currentContract = MoonContractState.GetCurrentContract();
                // A no-contract round raids, so the gate needs the pair, not the value. This
                // runs host-side and only while the round is underway (UpdateRuntimeCore's IsServer and
                // IsRoundRuntimeActive guards), which is after StartGame primed and locked the round's
                // contract - the resolved flag is what proves that rather than assuming it, and refuses
                // a None that only means the table has not been rolled or the snapshot has not landed.
                blacksiteContractResolved = MoonContractState.IsCurrentContractResolved();
                switches = new RuntimeEscalationSwitches
                {
                    StrangerEnabled = ContractsBootstrap.StrangerEscalationEnabled.Value,
                    StrangerForce = ContractsBootstrap.StrangerEscalationForce.Value,
                    CongregationEnabled = ContractsBootstrap.CultEscalationEnabled.Value,
                    CongregationForce = ContractsBootstrap.CultEscalationForce.Value,
                    BlacksiteEnabled = ContractsBootstrap.BlacksiteRetrievalEnabled.Value,
                    BlacksiteForce = ContractsBootstrap.BlacksiteRetrievalForce.Value,
                    BlacksiteContractEligible = BlacksiteRetrievalRules.IsContractReadyToSchedule(currentContract, blacksiteContractResolved)
                };
            }

            RuntimeEscalationDrawStep step = RuntimeEscalationDraw.Forces(
                armedForceApplied, levelEligible, switches, out RuntimeEscalationKind kind, out string reason);
            if (step == RuntimeEscalationDrawStep.ArmedForce)
                return;

            if (step == RuntimeEscalationDrawStep.MoonGate)
            {
                _runtimeEscalation = kind;
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.Escalation] Runtime escalation skipped; current moon is not eligible.");
                SendStateToAll();
                return;
            }

            if (step == RuntimeEscalationDrawStep.Roll)
            {
                if (switches.BlacksiteEnabled && !switches.BlacksiteContractEligible)
                {
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts.Blacksite] Selection gate rejected contract {currentContract}; " +
                        $"force={switches.BlacksiteForce}, " +
                        // The rejection reason, since None can be rejected for either of two
                        // reasons. resolved=False on a None line means "not told yet", not "no contract".
                        $"resolved={blacksiteContractResolved}, weight=0.");
                }

                // Asked only for an enabled Congregation, because the weather ban logs.
                float congregationWeight = 0f;
                if (switches.CongregationEnabled)
                {
                    congregationWeight = CongregationWeatherGate.CurrentWeight(
                        ContractsBootstrap.CultEscalationChance.Value, out string bannedWeather);
                    if (bannedWeather != null)
                        ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Weight 0 this round: weather '{bannedWeather}' is in Congregation Banned Weathers.");
                }

                var weights = new RuntimeEscalationWeights
                {
                    None = ContractsBootstrap.EscalationNoneChance.Value,
                    Stranger = ContractsBootstrap.StrangerEscalationChance.Value,
                    Congregation = congregationWeight,
                    Blacksite = ContractsBootstrap.BlacksiteRetrievalChance.Value
                };
                kind = RuntimeEscalationDraw.Roll(switches, weights, UnityRandomValue, out reason);
            }

            SelectRuntimeEscalation(kind, reason);
        }

        /// <summary>
        /// True while a Blacksite raid can still happen this round (host view). Unrolled counts as possible,
        /// so a caller that runs before the per-round roll keeps the raid-safe behaviour.
        /// </summary>
        internal static bool BlacksiteRaidPossibleThisRound()
        {
            // Unbound config (no bootstrap, e.g. a fixture) runs no escalation, so no raid.
            if (ContractsBootstrap.BlacksiteRetrievalEnabled == null || ContractsBootstrap.BlacksiteRetrievalForce == null
                || ContractsBootstrap.BlacksiteRetrievalChance == null)
                return false;

            // _rollFailed and _complete (the raid ship already left) both end the raid for the round.
            // A debug-forced raid, or one armed for this landing before the roll, skips the config
            // switches and the moon-name list.
            bool debugForced = IsDebugForced(RuntimeEscalationKind.BlacksiteRetrieval)
                || (_runtimeEscalation == RuntimeEscalationKind.Unrolled && ArmedDebugForce.BoundToLanding
                    && ArmedDebugForce.Value.Kind == RuntimeEscalationKind.BlacksiteRetrieval);
            return (debugForced || ContractsBootstrap.BlacksiteRetrievalEnabled.Value)
                && CanCurrentLevelReceiveEscalation(debugForced)
                && BlacksiteRetrievalRules.IsContractReadyToSchedule(MoonContractState.GetCurrentContract(), MoonContractState.IsCurrentContractResolved())
                && (debugForced || ContractsBootstrap.BlacksiteRetrievalForce.Value || ContractsBootstrap.BlacksiteRetrievalChance.Value > 0f)
                && (_runtimeEscalation == RuntimeEscalationKind.Unrolled || _runtimeEscalation == RuntimeEscalationKind.BlacksiteRetrieval)
                && !_rollFailed
                && !_complete;
        }

        private static void SelectRuntimeEscalation(RuntimeEscalationKind kind, string reason)
        {
            _runtimeEscalation = kind;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Escalation] Runtime escalation selected: {FormatRuntimeEscalation(kind)} ({reason}).");
            SendStateToAll();
        }

        private static string FormatRuntimeEscalation(RuntimeEscalationKind kind)
        {
            switch (kind)
            {
                case RuntimeEscalationKind.None:
                    return "none";
                case RuntimeEscalationKind.Stranger:
                case RuntimeEscalationKind.Congregation:
                case RuntimeEscalationKind.BlacksiteRetrieval:
                    return EscalationForceRule.Title(kind);
                default:
                    return "unrolled";
            }
        }

        /// <summary>
        /// The moon gate every escalation shares: a level that spawns no enemies or scrap takes none,
        /// and neither do the named Company moons unless the kind is debug-forced
        /// (<paramref name="debugForced"/>).
        /// </summary>
        internal static bool CanCurrentLevelReceiveEscalation(bool debugForced = false)
        {
            var level = StartOfRound.Instance?.currentLevel;
            if (level == null || !level.spawnEnemiesAndScrap)
                return false;
            if (debugForced)
                return true;

            return !MoonExclusionRule.IsExcluded(level, includeSpecialMoons: false);
        }

        private static bool IsRoundRuntimeActive()
        {
            var start = StartOfRound.Instance;
            return start != null
                && !start.inShipPhase
                && !start.shipIsLeaving
                && start.shipHasLanded;
        }
    }
}
