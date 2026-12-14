using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DunGen;
using GameNetcodeStuff;
using HarmonyLib;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Contracts.Survey;
using Y4NGZCompany.Contracts.Lgu;
using Y4NGZCompany.Contracts.ObjectiveHints;
using Y4NGZCompany.Contracts.PestControl;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCompany.Experience.UITheme;
using Y4NGZCompany.Core.Compatibility;
using Y4NGZCore.Modules.Monitor;
using Y4NGZCore.Diagnostics;
namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Hands the destination's Contracted-assigned contract to Lategame Upgrades so LGU
    /// spawns and plays it.
    ///
    /// The apply has to land before the floor generates: LGU's map objects spawn during
    /// generation and <c>ContractObject.Start</c> despawns each one whose type and moon do not
    /// match the manager, so the <c>StartOfRound.StartGame</c> prefix is the last safe point.
    /// The route-change call keeps the manager honest in orbit as well, which is what LGU's own
    /// terminal commands read.
    ///
    /// Host-only throughout: <see cref="LategameUpgradesCompat"/> replicates the assignment to
    /// clients with LGU's own ClientRpc, and clients must not write it themselves.
    /// </summary>
    internal static class MoonContractLguBridge
    {
        /// <summary>Hard stop on the retry, in case the generation signal never arrives.</summary>
        private const float PendingApplyTimeoutSeconds = 30f;

        private static string _pendingPlanet;
        private static string _pendingType;
        private static string _pendingReason;
        private static float _pendingDeadline;

        /// <summary>True once <c>dungeonFinishedGeneratingForAllPlayers</c> has been seen false
        /// since the pending apply began. Until then the flag is the *previous* round's, still
        /// true from the last landing, and honouring it would abort the retry on frame one.</summary>
        private static bool _pendingSawGenerationReset;

        /// <summary>The one assignment this bridge wrote, so a clear can never take an
        /// assignment somebody else paid for. Null when the bridge holds nothing.</summary>
        private static string _ownedPlanet;
        private static string _ownedType;

        /// <summary>
        /// The fixed Contracted-to-LGU contract-type mapping, with no seam and no side
        /// effects, so the selection pool can ask it once per candidate. The five strings are
        /// spelled exactly as LGU spells them in <c>CommandParser.contracts</c>; anything else
        /// LGU silently ignores. Null means "not LGU-backed".
        /// </summary>
        internal static string LguTypeStringFor(MoonContractType contract)
        {
            switch (contract)
            {
                case MoonContractType.LguDataRetrieval:
                    return "Data";
                case MoonContractType.LguExtermination:
                    return "Exterminator";
                case MoonContractType.LguExtraction:
                    return "Extraction";
                case MoonContractType.LguExorcism:
                    return "Exorcism";
                case MoonContractType.LguDefusal:
                    return "Defusal";
                default:
                    return null;
            }
        }

        /// <summary>True when Lategame Upgrades, not Contracted, owns this contract's
        /// spawning and play.</summary>
        internal static bool IsLguBacked(MoonContractType contract) => LguTypeStringFor(contract) != null;

        /// <summary>
        /// The runtime capability a contract needs before it can roll. Only the LGU-backed
        /// directives have one: Lategame Upgrades must be chainloaded, its members must have
        /// resolved, and it must still offer that contract type - LGU deletes disabled types
        /// from its own list, so a host who turned Exorcism off in LGU never sees it here
        /// either.
        ///
        /// This is the single answer. The eligibility gate in <c>MoonContractState</c>
        /// calls it instead of carrying its own copy; two copies of a three-clause availability
        /// rule is one copy too many.
        /// </summary>
        internal static bool IsContractCapabilityAvailable(MoonContractType contract)
        {
            // A1-F1: if Whistleblower registration ran at startup and failed (missing/invalid bundle),
            // do not roll Whistleblower onto moons where the witness can never spawn. When registration
            // was never invoked (e.g. headless table tests), leave eligibility open.
            if (contract == MoonContractType.Whistleblower)
            {
                return !Y4NGZCompany.Contracts.Whistleblower.WhistleblowerEnemyRegistry.RegistrationAttempted
                    || (Y4NGZCompany.Contracts.Whistleblower.WhistleblowerEnemyRegistry.Registered
                        && Y4NGZCompany.Contracts.Whistleblower.WhistleblowerEnemyRegistry.EnemyType != null);
            }

            string lguType = LguTypeStringFor(contract);
            if (lguType == null)
                return true;

            return LategameUpgradesCompat.IsLoaded
                   && LategameUpgradesCompat.IsUsable
                   && LategameUpgradesCompat.IsContractTypeAvailable(lguType);
        }

        /// <summary>
        /// Pushes the destination's assignment into LGU. <paramref name="allowRetry"/> is the
        /// difference between the two callers: the <c>StartGame</c> prefix is the authoritative
        /// apply and keeps retrying until LGU's manager is spawned, while a route change only
        /// refreshes what is already there and does not arm a retry for a landing that may
        /// never happen.
        /// </summary>
        internal static void ApplyCurrentContractToLGU(string reason, bool allowRetry = true)
        {
            ClearPending();
            if (!LategameUpgradesCompat.IsLoaded)
                return;

            if (!LategameUpgradesCompat.IsUsable)
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts.LGU] Bridge skipped; LGU members did not resolve ({reason}).");
                return;
            }

            if (!NetRole.IsServerOrHost())
                return;

            SelectableLevel destination = StartOfRound.Instance?.currentLevel;
            if (destination == null)
                return;

            string planet = destination.PlanetName;
            string lguType = LguTypeStringFor(MoonContractState.GetContractForLevel(destination));
            bool hasActive = LategameUpgradesCompat.TryGetActiveContract(out string activePlanet, out string activeType);

            if (!string.IsNullOrEmpty(lguType) && LategameUpgradesCompat.IsContractTypeAvailable(lguType))
            {
                // Idempotent on purpose. LGU's SyncContractDetailsClientRpc rewrites its save
                // file on every peer that receives it, so re-sending the assignment the manager
                // already holds would be one disk write per moon the player browses past.
                if (hasActive
                    && string.Equals(activePlanet, planet, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(activeType, lguType, StringComparison.OrdinalIgnoreCase))
                {
                    RecordOwnership(planet, lguType);
                    return;
                }

                if (LategameUpgradesCompat.TryApplyContract(planet, lguType, reason))
                    RecordOwnership(planet, lguType);
                else if (allowRetry)
                    BeginPending(planet, lguType, reason);
                return;
            }

            // Not LGU-backed. Clearing takes something away, so it is allowed only for the one
            // assignment this bridge wrote itself: with the shop suppression off, a crew can
            // buy an LGU contract with their own credits, and a purchase made for this same
            // moon must survive the route. An assignment for anywhere else is LGU's business
            // either way.
            if (!hasActive || !OwnsCurrentAssignment(activePlanet, activeType))
                return;

            if (!string.Equals(activePlanet, planet, StringComparison.OrdinalIgnoreCase))
                return;

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.LGU] Clearing the '{activeType}' contract this bridge assigned on {planet}; Contracted's assignment is not LGU-backed ({reason}).");
            if (LategameUpgradesCompat.TryClearContract(reason))
                ForgetOwnership();
        }

        private static void RecordOwnership(string planet, string lguType)
        {
            _ownedPlanet = planet;
            _ownedType = lguType;
        }

        private static void ForgetOwnership()
        {
            _ownedPlanet = null;
            _ownedType = null;
        }

        /// <summary>True when what LGU holds right now is exactly what this bridge last wrote.
        /// Anything else - a shop purchase, a terminal command, a later bridge write that was
        /// overwritten - is not the bridge's to clear.</summary>
        private static bool OwnsCurrentAssignment(string activePlanet, string activeType)
        {
            return _ownedType != null
                && string.Equals(_ownedPlanet, activePlanet, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_ownedType, activeType, StringComparison.OrdinalIgnoreCase);
        }

        private static void BeginPending(string planet, string lguType, string reason)
        {
            _pendingPlanet = planet;
            _pendingType = lguType;
            _pendingReason = reason;
            _pendingDeadline = Time.realtimeSinceStartup + PendingApplyTimeoutSeconds;
            _pendingSawGenerationReset = false;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.LGU] LGU's contract manager was not ready; retrying '{lguType}' on {planet} until the floor finishes generating ({reason}).");
        }

        private static void ClearPending()
        {
            _pendingPlanet = null;
            _pendingType = null;
            _pendingReason = null;
            _pendingDeadline = 0f;
            _pendingSawGenerationReset = false;
        }

        /// <summary>
        /// Bounded retry, driven from the per-frame contract runtime tick. Gives up once the
        /// floor has finished generating - past that point LGU's objects have already been
        /// despawned and a late write would only mislead the terminal - or after
        /// <see cref="PendingApplyTimeoutSeconds"/> if that signal never arrives.
        /// </summary>
        internal static void TickPendingApply()
        {
            if (_pendingType == null)
                return;

            if (!NetRole.IsServerOrHost())
            {
                ClearPending();
                return;
            }

            if (LategameUpgradesCompat.TryApplyContract(_pendingPlanet, _pendingType, _pendingReason + " (retry)"))
            {
                RecordOwnership(_pendingPlanet, _pendingType);
                ClearPending();
                return;
            }

            // The generated flag is latched, not read raw. StartGame's prefix runs while the
            // previous round's dungeonFinishedGeneratingForAllPlayers is still true, so an
            // unlatched read would end the retry on its first frame - before LGU's manager has
            // any chance to spawn. Only a flag that has been observed false since this pending
            // apply began means "this round's generation", and the 30 s deadline still bounds
            // the case where that observation never happens.
            RoundManager round = RoundManager.Instance;
            bool flag = round != null && round.dungeonFinishedGeneratingForAllPlayers;
            if (!flag)
                _pendingSawGenerationReset = true;

            bool generated = flag && _pendingSawGenerationReset;
            if (!generated && Time.realtimeSinceStartup < _pendingDeadline)
                return;

            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.LGU] Gave up assigning '{_pendingType}' on {_pendingPlanet}: LGU's contract manager never became ready "
                + (generated ? "before the floor finished generating" : "within the retry window")
                + $" ({_pendingReason}).");
            ClearPending();
        }
    }

    [HarmonyPatch(typeof(GrabbableObject), "GrabItem")]
    internal static class MoonContractScrapGrabStatsPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(GrabbableObject __instance)
        {
            BreachHardDriveItem drive = __instance != null
                ? __instance.GetComponent<BreachHardDriveItem>()
                : null;
            return drive == null
                || drive.SoldierCarrierNetworkId == 0UL && !drive.Extracted;
        }

        [HarmonyPostfix]
        private static void Postfix(GrabbableObject __instance)
        {
            BreachHardDriveItem drive = __instance != null
                ? __instance.GetComponent<BreachHardDriveItem>()
                : null;
            if (drive != null
                && (drive.SoldierCarrierNetworkId != 0UL || drive.Extracted))
            {
                return;
            }
            MoonContractRoundStats.RecordScrapGrabbed(__instance);
        }
    }

    [HarmonyPatch]
    internal static class BlacksiteSoldierHeldDriveGrabGuardPatch
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(PlayerControllerB),
                "GrabObjectServerRpc",
                new[] { typeof(NetworkObjectReference) });
        }

        private static bool Prefix(PlayerControllerB __instance, NetworkObjectReference grabbedObject)
        {
            NetworkObjectReference reference = grabbedObject;
            if (!reference.TryGet(out NetworkObject networkObject) || networkObject == null)
                return true;
            BreachHardDriveItem drive = networkObject.GetComponent<BreachHardDriveItem>();
            if (drive == null || (drive.SoldierCarrierNetworkId == 0UL && !drive.Extracted))
                return true;

            // Reject the grab cleanly on the server so the requesting client does not wait on
            // GrabObjectClientRpc (same protocol contract as FuelChuteGrabPatch).
            if (__instance != null && __instance.IsServer)
                __instance.GrabObjectClientRpc(false, grabbedObject);
            return false;
        }
    }

    [HarmonyPatch(typeof(StartOfRound))]
    internal static class MoonContractStartOfRoundPatches
    {
        [HarmonyPatch("SetShipReadyToLand")]
        [HarmonyPostfix]
        private static void SetShipReadyToLand_Postfix()
        {
            // First, so a later call that throws cannot leave the days-left popup held until its 60 s bound.
            MoonContractDaysLeftDelayPatch.ReleaseShipReadyHold();
            // Before the reset, so the preview's saved ledger is handed back and then
            // cleared with the rest of the round rather than restored over the new one.
            PerformanceReportPreview.CloseIfOpen("ship ready to land");
            MoonContractRoundStats.Reset("ship ready to land");
            MoonContractState.ResetRunState();
            // New orbit: release the previous route's contract lock and roll a fresh assignment
            // table after a real moon landing. Returning from a moon without a day clock
            // (The Company / 71-Gordion, 0 days elapsed) keeps the existing table instead of
            // letting crews re-roll contracts for free (B4-F1).
            SelectableLevel previousLevel = StartOfRound.Instance?.currentLevel;
            bool returningFromNoTimeMoon = previousLevel != null && !previousLevel.planetHasTime;
            MoonContractState.RefreshAssignments(
                returningFromNoTimeMoon ? "ship ready to land (no-time moon)" : "ship ready to land",
                force: !returningFromNoTimeMoon,
                clearLocks: !returningFromNoTimeMoon);
            // The round's report moment has passed: a contract outcome no report retry settled is settled
            // here, before the teardown below forgets whether a retry died with its HUD.
            MoonContractRoundEndState.SettleReportLeftPending();
            // Back in orbit is the other quiet moment to warm the report's sprites.
            // Every peer reaches this; a report whose retry died with its HUD is torn down first
            // so it cannot hold the prewarm off. A live retry is left to close its own report.
            // Vanilla calls this while the XP hand-off may still show the report; the card
            // keeps it through EndXp's Hide, and the next clear drops it (the next Fill at the latest).
            MoonContractRoundEndState.AbandonPerformanceReport("ship ready to land", stopLiveRetry: false, keepHandOff: true);
            ContractPerformanceReportUi.StartSpritePrewarm("ship ready to land");
        }

        [HarmonyPatch("ChangeLevel")]
        [HarmonyPostfix]
        private static void ChangeLevel_Postfix()
        {
            MoonContractState.RefreshAssignments("level route changed");
            // Pin the destination's currently-displayed contract on every route
            // path (vanilla `route`, nav mods), not just LGUTerminal's
            // AttemptRoute, so landing reads the same contract the player saw.
            SelectableLevel destination = StartOfRound.Instance?.currentLevel;
            if (destination != null)
            {
                MoonContractState.LockContractForLevelId(destination.levelID, "level route changed");
                // B6-F20: play a subtle confirmation cue when routing to a moon with an active contract.
                if (MoonContractState.GetCurrentContract() != MoonContractType.None)
                    ContractHudAudio.Play(ContractHudAudioKind.Arrival);
            }
            // Refresh only: keeps LGU's terminal commands honest in orbit, but does not arm the
            // retry - StartGame is the authoritative apply, and the assignment is idempotent so
            // browsing moons costs no LGU save writes.
            MoonContractLguBridge.ApplyCurrentContractToLGU("route changed", allowRetry: false);
        }

        [HarmonyPatch("StartGame")]
        [HarmonyPrefix]
        private static void StartGame_Prefix(StartOfRound __instance)
        {
            // First, so a later call that throws cannot leave the days-left popup held until its 60 s bound.
            MoonContractDaysLeftDelayPatch.ReleaseShipReadyHold();
            PerformanceReportPreview.CloseIfOpen("start game");
            MoonContractRoundStats.Reset("start game");
            // The round-setup debug forces belong to this landing before its contract is primed.
            if (__instance.inShipPhase)
            {
                MoonContractState.NoteForcedContractLandingStarted();
                MoonEscalationState.NoteDebugForceLandingStarted();
            }
            MoonContractLguBridge.ApplyCurrentContractToLGU("start game");
            MoonContractState.PrimeCurrentContractForRound();
            MoonContractRoundEndState.CaptureRoundStartContractSnapshot("start game");
            // Nothing from the previous round's presentation may survive into
            // this one. Idempotent — the discard path inside the snapshot capture
            // normally covers it, but a landing is the last point at which a stuck
            // HUD is still recoverable without a restart.
            ContractPerformanceReportUi.ForceRestoreRoundEndHudSuppression("start game");
            // Absolute last resort: a takeover interrupted by a scene change can
            // leave claims behind too. Landing is takeover-free by construction, so
            // anything the registry still holds here is a leak, except a HUD theme's
            // own stock claims (their live attachment releases them, so
            // ForceRestoreAll keeps them), and one log line proves whether there was one.
            // A capability question, not a feature question. "Is anything at least as
            // important as a monitor takeover on screen right now" is answerable by Core with
            // no reference to the takeover's assembly, and reads false in a profile that does
            // not ship one — which is the right answer, not merely a safe one.
            if (!MonitorArbiter.IsAnyHeldAtOrAbove(MonitorPriority.QuotaTakeover))
                HudSuppressionRegistry.ForceRestoreAll("start game");
        }

        // The crew is fired and a new run begins, so a queued days-left popup is dropped. This runs on every
        // peer, twice on the host (the send and the local execute); the cancel is idempotent.
        [HarmonyPatch(nameof(StartOfRound.FirePlayersAfterDeadlineClientRpc))]
        [HarmonyPostfix]
        private static void FirePlayersAfterDeadlineClientRpc_Postfix() => MoonContractDaysLeftDelayPatch.CancelPendingReplay("players fired");

        // A new StartOfRound is a new session on this peer (host, join, rejoin after its own disconnect):
        // a ship-ready hold from the last lobby must not hold a popup call in this one.
        [HarmonyPatch("Awake")]
        [HarmonyPrefix]
        private static void Awake_Prefix() => MoonContractDaysLeftDelayPatch.ForgetShipReadyHold();

        [HarmonyPatch("ShipLeave")]
        [HarmonyPostfix]
        private static void ShipLeave_Postfix()
        {
            // First, so a failure later in this postfix cannot leave the escalation force's
            // round-ended latch unset.
            MoonEscalationState.NoteDebugForceShipLeft();
            PerformanceReportPreview.CloseIfOpen("ship leave");
            MoonContractRoundEndState.CaptureCurrentOutcomeIfMissing("ship leave");
            // B6-F20: audible warning cue when departing with an active contract failed/abandoned.
            if (MoonContractRoundEndState.HasPendingFailedContract)
                ContractHudAudio.Play(ContractHudAudioKind.ObjectiveFailed);
            // The report's optional-objective counts, latched on the host before the reset
            // below wipes the side-objective state (the report is built at EndOfGameClientRpc).
            MoonContractRoundEndState.CaptureSideObjectiveSnapshot("ship leave");
            // The outcome above is captured first, so the round is already decided by the
            // time the escalations are told to hold. Their entities stay on the moon until
            // vanilla's own sweep clears it (MoonContractEscalationDepartureSweepPatch below)
            // rather than blinking out on the frame the lever's RPC lands.
            MoonContractState.ResetRunState(deferEntityTeardown: true);
            MoonContractState.NoteForcedContractShipLeft();
        }

        // The debug report preview hands its borrowed state back (the XP ledger above
        // all) before any plugin records the real round into it. Upgrades records its ledger
        // snapshot from a FillEndGameStats prefix and finalizes from inside
        // EndOfGameClientRpc, with no order pinned against Company's own prefixes, so these
        // closes run first rather than sharing the round-end prefixes further down. Each is
        // a no-op when no preview is open.
        private const string UpgradesPluginGuid = "com.y4ngz.upgrades";

        [HarmonyPatch("EndOfGameClientRpc")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyBefore(UpgradesPluginGuid)]
        private static void EndOfGameClientRpc_ClosePreview()
        {
            PerformanceReportPreview.CloseIfOpen("end game rpc");
        }

        [HarmonyPatch(typeof(HUDManager), nameof(HUDManager.FillEndGameStats))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyBefore(UpgradesPluginGuid)]
        private static void FillEndGameStats_ClosePreview()
        {
            PerformanceReportPreview.CloseIfOpen("fill endgame stats");
        }

        // A disconnect also gives the endgame stats animator back the speed a report held it at;
        // with no preview open and no hold, it does nothing.
        [HarmonyPatch(typeof(GameNetworkManager), "Disconnect")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Disconnect_ClosePreview()
        {
            PerformanceReportPreview.CloseIfOpen("disconnect");
            ContractPerformanceReportUi.ReleaseEndgameStatsSpeed("disconnect");
        }
    }

    [HarmonyPatch(typeof(RoundManager), "GenerateNewFloor")]
    internal static class BlackoutDungeonFlowPatch
    {
        private const string LethalLevelLoaderGuid = "imabatby.lethallevelloader";
        private static SelectableLevel _overrideLevel;
        private static IntWithRarity[] _originalFlows;
        /// <summary>Map seed the floor-generation gate line was last logged for.</summary>
        private static int _floorGenerationGateLoggedSeed = int.MinValue;

        [HarmonyPrefix]
        [HarmonyAfter(LethalLevelLoaderGuid)]
        private static void Prefix(RoundManager __instance)
        {
            Restore();

            try
            {
                if (__instance == null || __instance.currentLevel == null)
                    return;

                // Mainframe and Company Stash authored placements are post-generation
                // candidates only. Do not force their tiles into the dungeon flow.

                MoonContractType contract = MoonContractState.GetCurrentContract();
                // The flow itself is not picked until later inside GenerateNewFloor (vanilla
                // rolls it from currentLevel.dungeonFlowTypes, and LethalLevelLoader's
                // transpiler writes the size scalar after this prefix), so this line carries
                // only what is already known here.
                DungeonGenerator generator = __instance.dungeonGenerator != null
                    ? __instance.dungeonGenerator.Generator
                    : null;
                // GenerateNewFloor re-enters on every generation attempt, so this
                // eight-field line is logged once per round, at Info — it is the anchor for
                // interior investigations — keyed on the map seed that changes with each new round.
                int mapSeed = StartOfRound.Instance != null ? StartOfRound.Instance.randomMapSeed : 0;
                if (mapSeed != _floorGenerationGateLoggedSeed)
                {
                    _floorGenerationGateLoggedSeed = mapSeed;
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts] Floor generation contract gate: roundLevel={MoonContractState.GetLevelDebugName(__instance.currentLevel)}, "
                        + $"{MoonContractState.GetCurrentContractDebugContext()}, "
                        + $"factorySizeMultiplier={__instance.currentLevel.factorySizeMultiplier:0.###}, "
                        + $"mapSizeMultiplier={__instance.mapSizeMultiplier:0.###}, "
                        + $"incomingDungeonSize={(generator != null ? generator.LengthMultiplier.ToString("0.###") : "<no generator>")}, "
                        + $"maxAttemptCount={(generator != null ? generator.MaxAttemptCount.ToString() : "<no generator>")}, "
                        + $"candidateFlows={(__instance.currentLevel.dungeonFlowTypes != null ? __instance.currentLevel.dungeonFlowTypes.Length : 0)}.");
                }

                SelectableLevel generationLevel = __instance.currentLevel;
                MoonContractState.ComputeSourceCandidatesInfo(
                    generationLevel.dungeonFlowTypes,
                    out int sourceCandidateCount,
                    out int sourceCandidateSignature);
                IntWithRarity[] approvedFlows;
                string reason;
                string label;
                if (contract == MoonContractType.BlackoutAudit)
                {
                    label = "Blackout Audit";
                    if (!__instance.IsServer && MoonContractState.TryGetHostApprovedFlows(generationLevel, contract, out approvedFlows, out reason))
                    {
                        MoonContractState.ClearBlackoutFlowScanCache();
                    }
                    else
                    {
                        // Every peer scans at landing: the host's cache holds answers from its orbit roll, and a client has none.
                        MoonContractState.ClearBlackoutFlowScanCache();
                        if (!MoonContractState.TryBuildBlackoutApprovedDungeonPool(__instance, generationLevel, generationLevel, out approvedFlows, out reason))
                        {
                            ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Blackout Audit could not force an approved interior: {reason}.");
                            return;
                        }
                        if (__instance.IsServer)
                            MoonContractState.SendApprovedFlowsSnapshot(generationLevel.levelID, contract, sourceCandidateCount, sourceCandidateSignature, approvedFlows);
                    }
                }
                else if (contract == MoonContractType.ShadowRaid)
                {
                    label = "Shadow Raid";
                    if (!__instance.IsServer && MoonContractState.TryGetHostApprovedFlows(generationLevel, contract, out approvedFlows, out reason))
                    {
                    }
                    else
                    {
                        if (!MoonContractState.TryBuildShadowRaidApprovedDungeonPool(__instance, generationLevel, generationLevel, out approvedFlows, out reason))
                        {
                            ContractsBootstrap.Log?.LogWarning($"[MoonContracts.ShadowRaid] Shadow Raid could not force an authored interior: {reason}.");
                            return;
                        }
                        if (__instance.IsServer)
                            MoonContractState.SendApprovedFlowsSnapshot(generationLevel.levelID, contract, sourceCandidateCount, sourceCandidateSignature, approvedFlows);
                    }
                }
                else
                {
                    return;
                }

                _overrideLevel = __instance.currentLevel;
                _originalFlows = __instance.currentLevel.dungeonFlowTypes;
                __instance.currentLevel.dungeonFlowTypes = approvedFlows;
                if (contract == MoonContractType.ShadowRaid)
                {
                    MoonContractState.ClearBlackoutFlowScanCache();
                    AuthoredInteriorTileInjectionService.ApplyForApprovedFlows(
                        __instance,
                        approvedFlows,
                        false,
                        AuthoredInteriorPlacementKinds.BlacksiteContainer);
                }
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] {label} forcing approved interior pool for {__instance.currentLevel.PlanetName}: {reason}.");
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogError($"[MoonContracts] Contract interior override failed before generation: {e}");
            }
        }

        [HarmonyPostfix]
        private static void Postfix(RoundManager __instance)
        {
            Restore();
            MoonContractState.ForceCurrentBlackoutPowerOff("floor generated");
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception)
        {
            if (__exception != null)
            {
                MoonContractState.ClearBlackoutFlowScanCache();
                AuthoredInteriorTileInjectionService.RestoreInjectedRules("generation finalizer");
            }

            Restore();
            return __exception;
        }

        private static void Restore()
        {
            if (_overrideLevel == null)
                return;

            _overrideLevel.dungeonFlowTypes = _originalFlows;
            _overrideLevel = null;
            _originalFlows = null;
        }
    }

    [HarmonyPatch(typeof(RoundManager), "FinishGeneratingLevel")]
    internal static class BreachAuthoredTileInjectionCleanupPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            MoonContractState.ClearBlackoutFlowScanCache();
            AuthoredInteriorTileInjectionService.RestoreInjectedRules("finished generating level");
            PestControlTrapPlacer.PrepareAuthoredPoses();
            if (MoonContractState.GetCurrentContract() == MoonContractType.BlackoutAudit)
                BlackoutBreakerDistressEffect.Prewarm();
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception)
        {
            if (__exception != null)
            {
                MoonContractState.ClearBlackoutFlowScanCache();
                AuthoredInteriorTileInjectionService.RestoreInjectedRules("generation finalizer");
            }
            return __exception;
        }
    }

    [HarmonyPatch(typeof(RoundManager), "SpawnMapObjects")]
    internal static class BlackoutBreakerSpawnMapObjectPatch
    {
        [HarmonyPrefix]
        private static void Prefix(RoundManager __instance)
        {
            try
            {
                if (MoonContractState.TryPrepareBlackoutVanillaBreakerSpawns(__instance, out string reason))
                {
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout Audit prepared vanilla breaker spawns: {reason}.");
                }
                else if (MoonContractState.GetCurrentContract() == MoonContractType.BlackoutAudit)
                {
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Blackout Audit could not prepare vanilla breaker spawns: {reason}.");
                }
            }
            catch (Exception e)
            {
                MoonContractState.RestoreBlackoutVanillaBreakerSpawnCurves(__instance);
                ContractsBootstrap.Log?.LogError($"[MoonContracts] Blackout Audit breaker spawn preparation failed: {e}");
            }
        }

        [HarmonyPostfix]
        private static void Postfix(RoundManager __instance)
        {
            MoonContractState.RestoreBlackoutVanillaBreakerSpawnCurves(__instance);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(RoundManager __instance, Exception __exception)
        {
            MoonContractState.RestoreBlackoutVanillaBreakerSpawnCurves(__instance);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(RoundManager), "RefreshLightsList")]
    internal static class BlackoutRefreshLightsPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            MoonContractState.ForceCurrentBlackoutPowerOff("lights list refreshed", validateSupport: false);
            MoonContractState.LogInteriorPowerState("lights list refreshed");
        }
    }

    [HarmonyPatch(typeof(BreakerBox), nameof(BreakerBox.SwitchBreaker))]
    internal static class BlackoutBreakerSwitchPatch
    {
        [HarmonyPostfix]
        private static void Postfix(BreakerBox __instance, bool on)
        {
            if (on)
                MoonContractState.NotifyBreakerPowerRestored(__instance);
        }
    }

    /// <summary>
    /// Latches who flipped a breaker switch so the Blackout Audit completion is attributed.
    /// Both hooks are prefixes because the switch's UnityEvent reaches
    /// <c>BreakerBox.SwitchBreaker</c> from inside the patched bodies - a postfix would latch the
    /// actor after the audit had already decided it was complete.
    /// </summary>
    [HarmonyPatch(typeof(AnimatedObjectTrigger), nameof(AnimatedObjectTrigger.TriggerAnimation))]
    internal static class BlackoutBreakerLocalTriggerPatch
    {
        [HarmonyPrefix]
        private static void Prefix(AnimatedObjectTrigger __instance, PlayerControllerB playerWhoTriggered)
        {
            if (playerWhoTriggered == null || !BlackoutBreakerActorHooks.IsBreakerSwitch(__instance))
                return;

            BlackoutBreakerActorLatch.Latch(playerWhoTriggered);
        }
    }

    /// <summary>
    /// The replicated half: this RPC carries the actor index to every machine, so a switch a
    /// remote client flipped is still attributable on the host, which is the only machine allowed
    /// to author a progression event.
    /// </summary>
    [HarmonyPatch(typeof(AnimatedObjectTrigger), "UpdateAnimClientRpc")]
    internal static class BlackoutBreakerReplicatedTriggerPatch
    {
        [HarmonyPrefix]
        private static void Prefix(AnimatedObjectTrigger __instance, int playerWhoTriggered)
        {
            if (playerWhoTriggered < 0 || !BlackoutBreakerActorHooks.IsBreakerSwitch(__instance))
                return;

            BlackoutBreakerActorLatch.LatchByPlayerIndex(playerWhoTriggered);
        }
    }

    internal static class BlackoutBreakerActorHooks
    {
        /// <summary>
        /// Cheap gate first: almost every animated trigger in a run is a door, and only a
        /// Blackout Audit round cares who touched a breaker at all.
        /// </summary>
        internal static bool IsBreakerSwitch(AnimatedObjectTrigger trigger)
        {
            if (trigger == null || MoonContractState.GetCurrentContract() != MoonContractType.BlackoutAudit)
                return false;

            try
            {
                return trigger.GetComponentInParent<BreakerBox>() != null;
            }
            catch (Exception e)
            {
                if (LogGate.Once("Contracted.Blackout.breakerSwitchCheck"))
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blackout] Breaker switch check threw {e.GetType().Name}: {e.Message}; " +
                        "this switch press is not credited to a player, so breaker progress may go unattributed; " +
                        "check for another mod that changes the breaker box or its switches; later failures this round are not logged.");
                }

                return false;
            }
        }
    }

    [HarmonyPatch(typeof(Terminal), "TextPostProcess")]
    internal static class MoonContractTerminalTextPatch
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Terminal __instance, ref string __result, TerminalNode node)
        {
            if (string.IsNullOrEmpty(__result))
                return;

            if (IsMoonCatalogueNode(__instance, node))
                AddCatalogueLabels(__instance, ref __result);

            AppendPlanetInfoContract(ref __result, node);
        }

        /// <summary>
        /// Shared output adapter used by vanilla TextPostProcess and optional terminal
        /// replacements that return a fully-rendered catalogue without calling vanilla.
        /// </summary>
        internal static void AddCatalogueLabels(Terminal terminal, ref string text, bool detailRows = false)
        {
            if (string.IsNullOrEmpty(text))
                return;

            try
            {
                MoonContractState.RefreshAssignments("terminal moon catalogue");
                List<MoonContractCatalogueLabel> labels = BuildCatalogueLabels(terminal);
                var screen = terminal?.screenText?.textComponent;
                if (detailRows || screen == null)
                {
                    text = MoonContractCatalogueFormatter.AddLabels(text, labels, detailRows);
                }
                else
                {
                    // TMP's preferred width includes positive margins. Measure content only;
                    // the screen budget below already subtracts those margins once.
                    float margins = Mathf.Max(0f, screen.margin.x) + Mathf.Max(0f, screen.margin.z);
                    text = MoonContractCatalogueFormatter.AddArrangedLabels(text, labels,
                        screen.rectTransform.rect.width - screen.margin.x - screen.margin.z,
                        value => Mathf.Max(0f, screen.GetPreferredValues(value, float.PositiveInfinity, float.PositiveInfinity).x - margins));
                }
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.TerminalCompat] Failed to annotate moon catalogue: {e.Message}");
            }
        }

        private static List<MoonContractCatalogueLabel> BuildCatalogueLabels(Terminal terminal)
        {
            var identities = new List<CatalogueLevelIdentity>();
            SelectableLevel[] startLevels = StartOfRound.Instance?.levels;

            if (startLevels != null)
            {
                foreach (SelectableLevel level in startLevels)
                    AddLevelIdentity(identities, level);
            }

            if (terminal?.moonsCatalogueList != null)
            {
                foreach (SelectableLevel level in terminal.moonsCatalogueList)
                    AddLevelIdentity(identities, level);
            }

            TerminalKeyword routeKeyword = terminal?.terminalNodes?.allKeywords?
                .FirstOrDefault(keyword => keyword != null
                    && keyword.isVerb
                    && string.Equals(keyword.word, "route", StringComparison.OrdinalIgnoreCase));
            if (routeKeyword?.compatibleNouns != null)
            {
                foreach (CompatibleNoun compatibleNoun in routeKeyword.compatibleNouns)
                {
                    TerminalNode routeNode = compatibleNoun?.result;
                    if (routeNode == null || routeNode.buyRerouteToMoon < 0)
                        continue;

                    SelectableLevel level = ResolveRouteLevel(
                        startLevels,
                        identities,
                        routeNode.buyRerouteToMoon);
                    CatalogueLevelIdentity identity = AddLevelIdentity(identities, level);
                    if (identity != null && !string.IsNullOrWhiteSpace(compatibleNoun.noun?.word))
                        identity.Aliases.Add(compatibleNoun.noun.word.Trim());
                }
            }

            return identities.Select(identity => new MoonContractCatalogueLabel(
                MoonContractState.GetDisplayNameForLevel(identity.Level),
                MoonContractState.GetShortNameForLevel(identity.Level),
                identity.Aliases)).ToList();
        }

        private static CatalogueLevelIdentity AddLevelIdentity(
            List<CatalogueLevelIdentity> identities,
            SelectableLevel level)
        {
            if (level == null)
                return null;

            CatalogueLevelIdentity identity = identities
                .FirstOrDefault(candidate => ReferenceEquals(candidate.Level, level));
            if (identity == null)
            {
                identity = new CatalogueLevelIdentity(level);
                identities.Add(identity);
            }

            if (!string.IsNullOrWhiteSpace(level.PlanetName))
            {
                identity.Aliases.Add(level.PlanetName.Trim());
                identity.Aliases.Add(MoonContractCatalogueFormatter.NumberlessMoonName(level.PlanetName));
            }

            return identity;
        }

        private static SelectableLevel ResolveRouteLevel(
            SelectableLevel[] startLevels,
            List<CatalogueLevelIdentity> identities,
            int routeIndex)
        {
            if (startLevels != null && routeIndex >= 0 && routeIndex < startLevels.Length)
                return startLevels[routeIndex];

            SelectableLevel byLevelId = startLevels?
                .FirstOrDefault(level => level != null && level.levelID == routeIndex);
            return byLevelId ?? identities
                .Select(identity => identity.Level)
                .FirstOrDefault(level => level != null && level.levelID == routeIndex);
        }

        private static bool IsMoonCatalogueNode(Terminal terminal, TerminalNode node)
        {
            if (node == null)
                return false;

            string nodeName = node.name ?? string.Empty;
            if (nodeName.IndexOf("moon", StringComparison.OrdinalIgnoreCase) >= 0
                && nodeName.IndexOf("catalog", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            TerminalKeyword moonsKeyword = terminal?.terminalNodes?.allKeywords?
                .FirstOrDefault(keyword => keyword != null
                    && string.Equals(keyword.word, "moons", StringComparison.OrdinalIgnoreCase));
            return ReferenceEquals(moonsKeyword?.specialKeywordResult, node);
        }

        private static void AppendPlanetInfoContract(ref string text, TerminalNode node)
        {
            if (node == null || node.displayPlanetInfo < 0)
                return;

            if (text.IndexOf("Contract:", StringComparison.OrdinalIgnoreCase) >= 0)
                return;

            SelectableLevel[] levels = StartOfRound.Instance?.levels;
            SelectableLevel level = null;
            if (levels != null && node.displayPlanetInfo < levels.Length)
                level = levels[node.displayPlanetInfo];
            if (level == null && levels != null)
                level = levels.FirstOrDefault(candidate => candidate != null && candidate.levelID == node.displayPlanetInfo);

            string displayName = level != null
                ? MoonContractState.GetDisplayNameForLevel(level)
                : MoonContractState.GetDisplayNameForLevelId(node.displayPlanetInfo);
            // Upper-case label to sit with the fuel block's labels, and the same bracketed
            // cyan tag the catalogue uses so a contract reads identically on both screens.
            // The idempotency guard above matches "Contract:" case-insensitively, so this
            // still self-guards, and the fuel panel still recognises the line by "contract:".
            text += $"\nCONTRACT: {MoonContractCatalogueFormatter.FormatContractTag(displayName)}\n";
        }

        private sealed class CatalogueLevelIdentity
        {
            internal CatalogueLevelIdentity(SelectableLevel level)
            {
                Level = level;
            }

            internal SelectableLevel Level { get; }
            internal HashSet<string> Aliases { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Retires the escalation entities that <c>ShipLeave_Postfix</c> deliberately left
    /// standing.
    ///
    /// <para>Vanilla reaches this as follows: the ship-leave animation event calls
    /// <c>ElevatorAnimationEvents.ElevatorFullyRunning</c>, which calls
    /// <c>RoundManager.DetectElevatorIsRunning</c>, whose coroutine waits 1.5s and then runs
    /// <c>UnloadSceneObjectsEarly</c> to despawn every <c>EnemyAI</c> on the map. Escalation
    /// entities are all <c>EnemyAI</c> spawned through <c>SpawnEnemyGameObject</c>, so vanilla
    /// already collects them and this postfix only has to retire the props vanilla ignores - the
    /// Blacksite helicopter, the mission drive, the ritual fire - and clear the registries.</para>
    ///
    /// <para><c>UnloadSceneObjectsEarly</c> is server-only, so this never fires on a client; the
    /// <c>EndOfGameClientRpc</c> reset below is what drains a client, and it is also the net if the
    /// sweep never runs at all (host disconnect, aborted departure).</para></summary>
    [HarmonyPatch(typeof(RoundManager), "UnloadSceneObjectsEarly")]
    internal static class MoonContractEscalationDepartureSweepPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            MoonEscalationState.CompleteDeferredTeardown("vanilla end-of-round sweep");
        }
    }

    [HarmonyPatch(typeof(StartOfRound), "EndOfGameClientRpc")]
    internal static class MoonContractEndOfRoundPatch
    {
        [HarmonyPrefix]
        private static void Prefix(StartOfRound __instance, int bodiesInsured, int connectedPlayersOnServer)
        {
            ContractHUDManager.Instance?.Hide(immediate: true);
            ShadowRaidContract.RemoveReturnedDrillsFromShip("end game");
            // Vanilla keeps carried and in-ship items through the night; a beacon belongs to its round.
            // Each peer removes the beacons in its own player's slots, then the host the rest.
            SurveyDroneItem.DestroyLocalPlayerBeacons();
            SurveyDroneItem.RemoveAll("end game");
            int totalPlayers = Mathf.Max(1, connectedPlayersOnServer + 1);
            int playersDead = __instance != null
                ? Mathf.Max(0, totalPlayers - __instance.livingPlayers)
                : 0;
            if (__instance == null || !__instance.isChallengeFile)
            {
                MoonContractRoundEndState.CaptureCurrentOutcomeIfMissing("end game rpc");
                MoonContractRoundEndState.CaptureCrewLosses(playersDead, bodiesInsured, totalPlayers, "end game rpc");
                // This prefix runs before the game's quota-rollover check, so a payout applied here
                // is inside the value that check sees.
                MoonContractRoundEndState.ApplyEndOfRoundEffects(beforeQuotaRolloverCheck: true);
            }
            MoonContractRoundStats.CaptureEndOfRound(playersDead, bodiesInsured, totalPlayers);
            MoonContractState.ResetRunState();
        }
    }

    [HarmonyPatch]
    internal static class QuotaOverhaulPlayerCountPatch
    {
        [HarmonyPatch(typeof(StartOfRound), "OnClientConnect")]
        [HarmonyPrefix]
        private static void OnClientConnect_Prefix(StartOfRound __instance)
        {
            if (__instance == null)
                return;

            QuotaOverhaulRules.RecordCurrentPlayerCountForFirstQuota(
                Mathf.Max(1, __instance.connectedPlayersAmount + 2),
                "client connect");
        }

        [HarmonyPatch(typeof(StartOfRound), "OnClientDisconnect")]
        [HarmonyPostfix]
        private static void OnClientDisconnect_Postfix()
        {
            QuotaOverhaulRules.RecordCurrentPlayerCountForFirstQuota();
            QuotaOverhaulRules.RecordCurrentPlayerCountForMoon();
        }

        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.StartGame))]
        [HarmonyPostfix]
        private static void StartGame_Postfix()
        {
            QuotaOverhaulRules.RecordCurrentPlayerCountForMoon();
        }
    }

    [HarmonyPatch(typeof(TimeOfDay), nameof(TimeOfDay.SetNewProfitQuota))]
    internal static class QuotaOverhaulSetNewProfitQuotaPatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(TimeOfDay __instance, out int __state)
        {
            __state = __instance != null ? __instance.timesFulfilledQuota : 0;
            QuotaOverhaulRules.PrepareNextBaseQuotaAfterCompletion(__instance);
        }

        // The Y4NGZ postfixes on SetNewProfitQuota, sorted by priority across owners so the order
        // holds regardless of module init order: Ship Systems' fuel refill (Priority.First),
        // Monitor Takeover's deadline window (Priority.HigherThanNormal), this rewrite of the next
        // quota value (Priority.Last), then Monitor Takeover's rollover publisher (-10); quota
        // milestone grants subscribe to the publisher's event. The prefix only computes the next
        // quota; this postfix commits it once the quota advanced.
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(TimeOfDay __instance, int __state)
        {
            QuotaOverhaulRules.ApplyPreparedRolloverQuota(__instance, __state);
        }
    }

    [HarmonyPatch(typeof(TimeOfDay), nameof(TimeOfDay.SyncNewProfitQuotaClientRpc))]
    internal static class QuotaOverhaulSyncNewProfitQuotaPatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(ref int newProfitQuota)
        {
            QuotaOverhaulRules.OverrideSyncedRolloverQuota(ref newProfitQuota);
        }
    }

    [HarmonyPatch(typeof(HUDManager), nameof(HUDManager.FillEndGameStats))]
    internal static class MoonContractPrePerformanceReportPatch
    {
        private const string CoronerPluginGuid = "com.elitemastereric.coroner";

        [HarmonyPrefix]
        private static void Prefix(HUDManager __instance)
        {
            MoonContractUpgradesXpUiDelayPatch.RetryApplyIfNeeded();
            MoonContractRoundEndState.CaptureCurrentOutcomeIfMissing("fill endgame stats");
            // The rollover check has already happened by the time the end-game stats are
            // filled, so anything finalized here is banked against the next quota. In practice
            // the applied-flags above make this a no-op whenever the end-game RPC ran first;
            // the flag matters for the path where it did not.
            MoonContractRoundEndState.ApplyEndOfRoundEffects(beforeQuotaRolloverCheck: false);
            MoonContractRoundEndState.BeginPerformanceReportDelayIfNeeded(__instance, "fill endgame stats prefix");
        }

        // Coroner rewrites the same playerNotesText slots this report writes, so the snapshot
        // below is only worth anything once Coroner has had its turn. Postfix order between two
        // mods is otherwise arbitrary, and on the losing order the cause of death is captured
        // before it exists and the report shows our note alone.
        [HarmonyPostfix]
        [HarmonyAfter(CoronerPluginGuid)]
        private static void Postfix(HUDManager __instance)
        {
            MoonContractDaysLeftDelayPatch.HoldUntilShipReady();
            ContractPerformanceReportUi.CaptureForeignPlayerNotes(__instance);
            // The report queued below starts about a second before vanilla's displayStats
            // (StartOfRound.cs:3099, then :3233), while the endgame animator still holds the last
            // round's finished clip; its clock follows only a stats trigger set from here on.
            ContractPerformanceReportUi.BeginEndgameStatsEpoch();
            MoonContractRoundEndState.QueuePerformanceReportApply(__instance);
        }
    }

    [HarmonyPatch(typeof(HUDManager), nameof(HUDManager.DisplayDaysLeft))]
    internal static class MoonContractDaysLeftDelayPatch
    {
        private static readonly DaysLeftPopupReplayGate ReplayGate =
            new DaysLeftPopupReplayGate(message => ContractsBootstrap.Log?.LogInfo(message));
        private static Coroutine _delayCoroutine;
        private static HUDManager _delayHost;
        private static bool _replaying;

        internal static void HoldUntilShipReady() => ReplayGate.HoldUntilShipReady();

        internal static void ReleaseShipReadyHold() => ReplayGate.ReleaseShipReadyHold(Time.realtimeSinceStartup);

        internal static void ForgetShipReadyHold() => ReplayGate.ForgetShipReadyHold();

        // The coroutine runs on its HUD and dies with it, so its tail runs only after the replay. A lost HUD or
        // a quit inside the hold leaves the gate queued and the handle set until this clears both: the ship
        // leaving, an automatic leave, a disconnect (through CancelAll) and the crew being fired.
        internal static void CancelPendingReplay(string reason)
        {
            ContractPerformanceReportUi.EndChromeHoldForQueuedDaysLeft();
            ReplayGate.Reset();
            if (_delayCoroutine == null && !_replaying)
                return;

            MoonContractDelayedPopupLifecycle.StopDelayCoroutine(ref _delayHost, ref _delayCoroutine, "days-left", reason);
            _replaying = false;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(HUDManager __instance, int daysLeft)
        {
            if (_replaying
                || __instance == null
                || daysLeft < 0
                || !ReplayGate.TryQueue(daysLeft, ContractPerformanceReportUi.ShouldDelayDaysLeftPopup(__instance), out bool startRun))
            {
                return true;
            }

            if (startRun)
            {
                _delayHost = __instance;
                _delayCoroutine = __instance.StartCoroutine(ReplayWhenClear(__instance));
            }

            return false;
        }

        private static IEnumerator ReplayWhenClear(HUDManager hud)
        {
            while (hud != null)
            {
                ContractPerformanceReportUi.HoldChromeWhileDaysLeftQueued(hud);
                if (ReplayGate.Step(Time.realtimeSinceStartup, ContractPerformanceReportUi.ShouldDelayDaysLeftPopup(hud), out int daysLeft, out bool holdChrome))
                {
                    _replaying = true;
                    try
                    {
                        ContractsBootstrap.Log?.LogInfo(
                            "[MoonContracts.ReportDiag] Replaying delayed vanilla days-left popup: " +
                            $"daysLeft={daysLeft}.");
                        ContractPerformanceReportUi.HoldDaysLeftPopupSequence(hud, holdChrome);
                        hud.DisplayDaysLeft(daysLeft);
                    }
                    finally
                    {
                        _replaying = false;
                    }

                    break;
                }

                yield return null;
            }

            // Reached only after the replay: a destroyed or deactivated HUD stops this coroutine first, and CancelPendingReplay clears up then.
            ReplayGate.Reset();
            ContractPerformanceReportUi.EndChromeHoldForQueuedDaysLeft();
            _delayCoroutine = null;
            _delayHost = null;
        }
    }

    /// <summary>
    /// Shared teardown for the round-end popup delays. The days-left patch parks a
    /// coroutine handle that its own tail is the only thing that clears, and the report-to-XP
    /// hand-off parks the queued XP call; a quit or a round boundary inside that window
    /// has to clear both from outside, or they outlive the lobby and the next round's prefix
    /// suppresses a popup it will never replay.
    /// </summary>
    internal static class MoonContractDelayedPopupLifecycle
    {
        internal static void StopDelayCoroutine(ref HUDManager host, ref Coroutine handle, string label, string reason)
        {
            if (handle != null)
            {
                MonoBehaviour runner = host != null ? host : HUDManager.Instance;
                if (runner != null)
                {
                    try { runner.StopCoroutine(handle); }
                    catch (Exception e) { ContractsBootstrap.Log?.LogDebug($"[MoonContracts.ReportDiag] Could not stop the pending {label} popup replay ({reason}): {e.Message}"); }
                }

                ContractsBootstrap.Log?.LogDebug(
                    $"[MoonContracts.ReportDiag] Cleared pending {label} popup replay ({reason}).");
            }

            handle = null;
            host = null;
        }

        /// <summary>Clears every parked replay. Safe to call repeatedly and on any peer.</summary>
        internal static void CancelAll(string reason)
        {
            MoonContractDaysLeftDelayPatch.CancelPendingReplay(reason);
            ContractPerformanceReportUi.XpHandoff.Reset(reason);
        }
    }

    /// <summary>
    /// Y4NGZUpgrades' round XP presentation goes through the report-to-XP hand-off.
    /// Under the report's hold the call is queued with its original arguments and replayed by
    /// <see cref="ReportXpHandoff.Tick"/> right after the ready mark; the replay re-enters this
    /// prefix after the hold has dropped, so it runs.
    /// </summary>
    internal static class MoonContractUpgradesXpUiDelayPatch
    {
        private static MethodInfo _showRoundXpMethod;
        private static MethodInfo _markPresentationWindowReadyMethod;

        private static Harmony _harmony;

        internal static bool IsApplied => _showRoundXpMethod != null;

        // The initial Apply runs during this plugin's Awake, which can precede
        // the Y4NGZUpgrades assembly load (it depends on us, so it initializes
        // later). Retried at round end, by which point the type is resolvable.
        internal static void RetryApplyIfNeeded()
        {
            if (!IsApplied)
                Apply(_harmony);
        }

        internal static void Apply(Harmony harmony)
        {
            harmony = harmony ?? _harmony;
            if (harmony == null || IsApplied)
                return;

            _harmony = harmony;
            _showRoundXpMethod = AccessTools.Method("Y4NGZUpgrades.ProgressionXpBarUi:ShowRoundXp");
            if (_showRoundXpMethod == null)
            {
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.ReportDiag] Y4NGZUpgrades ShowRoundXp not found; direct XP UI delay patch skipped.");
                Y4NGZCore.Interop.PluginPresence.WarnShapeChanged(
                    ContractsBootstrap.Log,
                    "MoonContracts.ReportDiag",
                    "Round XP bar delay",
                    "com.y4ngz.upgrades",
                    "Y4NGZUpgrades.ProgressionXpBarUi.ShowRoundXp",
                    "the XP bar delay patch is skipped, so round XP may show before the performance report finishes",
                    Plugin.Name,
                    Plugin.Version);
                return;
            }

            _markPresentationWindowReadyMethod = _showRoundXpMethod.DeclaringType?.GetMethod(
                "MarkPresentationWindowReady",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(HUDManager) },
                null);
            if (_markPresentationWindowReadyMethod == null)
            {
                ContractsBootstrap.Log?.LogInfo(
                    "[MoonContracts.ReportDiag] Y4NGZUpgrades MarkPresentationWindowReady(HUDManager) not found; " +
                    "the XP handoff replays ShowRoundXp without the ready mark.");
            }

            var prefix = AccessTools.Method(typeof(MoonContractUpgradesXpUiDelayPatch), nameof(Prefix));
            harmony.Patch(_showRoundXpMethod, prefix: new HarmonyMethod(prefix) { priority = Priority.First });
            ContractsBootstrap.Log?.LogInfo("[MoonContracts.ReportDiag] Patched Y4NGZUpgrades ProgressionXpBarUi:ShowRoundXp for performance report sequencing.");
        }

        private static bool Prefix(HUDManager hud, object log)
        {
            if (hud == null)
                return true;

            Action markReady = _markPresentationWindowReadyMethod != null
                ? () => _markPresentationWindowReadyMethod.Invoke(null, new object[] { hud })
                : (Action)null;
            bool queued = ContractPerformanceReportUi.XpHandoff.TryQueue(
                "Y4NGZUpgrades",
                markReady,
                () => _showRoundXpMethod.Invoke(null, new[] { hud, log }),
                Time.realtimeSinceStartup);
            ContractsBootstrap.Log?.LogInfo(
                "[MoonContracts.ReportDiag] Y4NGZUpgrades XP/token request: " +
                $"queued={queued}, logPresent={log != null}, " +
                ContractPerformanceReportUi.XpHandoff.FormatForLog() + ".");
            return !queued;
        }
    }

    /// <summary>
    /// Vanilla's level-up when Y4NGZUpgrades does not own the XP presentation. Queued
    /// under the report's hold and replayed by the hand-off; a dropped call would lose the
    /// round's XP, because SetPlayerLevelSmoothly is the only writer of the local level.
    /// </summary>
    [HarmonyPatch(typeof(HUDManager), nameof(HUDManager.SetPlayerLevel))]
    internal static class MoonContractPlayerLevelDelayPatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyAfter(new[] { "com.y4ngz.upgrades" })]
        private static bool Prefix(HUDManager __instance, bool isDead, bool mostProfitable, bool allPlayersDead)
        {
            if (__instance == null)
                return true;

            if (MoonContractUpgradesXpUiDelayPatch.IsApplied)
            {
                if (ContractPerformanceReportUi.XpHandoff.HoldsPresentation)
                    ContractsBootstrap.Log?.LogInfo("[MoonContracts.ReportDiag] Vanilla XP delay yielded; Y4NGZUpgrades ShowRoundXp owns XP replay.");
                return true;
            }

            return !QueueVanillaLevelUp(__instance, isDead, mostProfitable, allPlayersDead);
        }

        // Separate from the prefix so the replay closure is only built for a call that reaches
        // the hand-off.
        private static bool QueueVanillaLevelUp(HUDManager hud, bool isDead, bool mostProfitable, bool allPlayersDead)
        {
            bool queued = ContractPerformanceReportUi.XpHandoff.TryQueue(
                "vanilla",
                null,
                () => hud.SetPlayerLevel(isDead, mostProfitable, allPlayersDead),
                Time.realtimeSinceStartup);
            ContractsBootstrap.Log?.LogInfo(
                "[MoonContracts.ReportDiag] Vanilla XP request: " +
                $"queued={queued}, isDead={isDead}, mostProfitable={mostProfitable}, allPlayersDead={allPlayersDead}, " +
                ContractPerformanceReportUi.XpHandoff.FormatForLog() + ".");
            return queued;
        }
    }

    /// <summary>
    /// The end-of-round stats fill that actually ran, last of every postfix, so every other
    /// report writer has had its turn, arms the report and XP reveals of a HUD theme drawing them while
    /// Contracted owns them. The XP box arms here because Y4NGZUpgrades replaces the level-up; its page
    /// stays hidden until shown. A fill another mod's prefix skipped arms nothing.
    /// </summary>
    [HarmonyPatch(typeof(HUDManager), nameof(HUDManager.FillEndGameStats))]
    internal static class MoonContractRoundEndThemeReportPatch
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(HUDManager __instance, bool __runOriginal)
        {
            Animator endgameStats = __instance != null ? __instance.endgameStatsAnimator : null;
            Animator levelUp = __instance != null ? __instance.playerLevelBoxAnimator : null;
            ContractPerformanceReportUi.RoundEndTheme.OnFillEndGameStats(
                endgameStats != null ? endgameStats.transform : null,
                levelUp != null ? levelUp.transform : null,
                __runOriginal);
        }
    }

    /// <summary>
    /// The level-up that actually ran, last of every postfix, hands the round end from the
    /// report to the XP box for a HUD theme drawing both while Contracted owns them; the XP box the
    /// report fill already armed is not armed again. The call
    /// <see cref="MoonContractPlayerLevelDelayPatch"/> queues under the report's hold skips the
    /// original, so only its replay, on the frame the box is shown, reaches the binding.
    /// </summary>
    [HarmonyPatch(typeof(HUDManager), nameof(HUDManager.SetPlayerLevel))]
    internal static class MoonContractRoundEndThemeXpPatch
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(HUDManager __instance, bool __runOriginal)
        {
            if (!__runOriginal)
                return;

            Animator levelUp = __instance != null ? __instance.playerLevelBoxAnimator : null;
            if (levelUp != null)
                ContractPerformanceReportUi.RoundEndTheme.BeginXp(levelUp.transform);
        }
    }

    [HarmonyPatch(typeof(Animator), nameof(Animator.SetTrigger), new[] { typeof(string) })]
    internal static class MoonContractPenaltyAnimationPatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(Animator __instance, string name)
        {
            if (name != ContractPerformanceReportUi.VanillaEndgameStatsPenaltyTriggerName
                || HUDManager.Instance == null
                || __instance != HUDManager.Instance.endgameStatsAnimator)
            {
                return true;
            }

            // Vanilla plays the fines panel after the level box; under the report it
            // would cut the XP window short, so it waits for the window to close. The re-fired
            // trigger re-enters this prefix after the window has ended, and passes.
            if (DeferUntilXpWindowCloses(__instance))
                return false;

            return true;
        }

        // Separate from the prefix (which runs for every SetTrigger in the game) so the
        // re-fire closure is only built for the endgame animator's fines trigger.
        private static bool DeferUntilXpWindowCloses(Animator animator)
        {
            return ContractPerformanceReportUi.XpHandoff.TryDeferPenalty(
                () => animator.SetTrigger(ContractPerformanceReportUi.VanillaEndgameStatsPenaltyTriggerName),
                Time.realtimeSinceStartup);
        }

        // Stamps the stats triggers the performance report's clock follows
        // (ContractPerformanceReportUi.NoteEndgameStatsTrigger). Only a trigger that was actually
        // set counts. Every SetTrigger in the game passes here, so the endgame animator is matched
        // by reference (no native Unity-null check) before anything else.
        [HarmonyPostfix]
        private static void StampStatsTrigger(Animator __instance, string name, bool __runOriginal)
        {
            HUDManager hud = HUDManager.Instance;
            if (ReferenceEquals(hud, null) || !ReferenceEquals(__instance, hud.endgameStatsAnimator) || !__runOriginal)
                return;

            ContractPerformanceReportUi.NoteEndgameStatsTrigger(name);
        }
    }

    [HarmonyPatch(typeof(ItemDropship), "OpenShipDoorsOnServer")]
    internal static class SurveyDropshipOpenPatch
    {
        [HarmonyPrefix]
        private static void Prefix(ItemDropship __instance, out bool __state)
        {
            // NEW-01: vanilla enables the dropship trigger while still descending (shipLanded == false)
            // and guards its own item spawn with shipLanded && !shipDoorsOpened. Mirror that gate so
            // interacting with a descending dropship never spawns beacons or the raid drill mid-air.
            __state = __instance != null && SurveyDeliveryRule.ShouldOpenDropshipCargo(
                __instance.IsServer,
                __instance.shipLanded,
                __instance.shipDoorsOpened);
            if (!__state)
                return;

            try
            {
                ShadowRaidContract.PrepareDropshipDoorOpen(__instance);
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogError($"[MoonContracts] Dropship door-open preparation failed: {e}");
            }
        }

        [HarmonyPostfix]
        private static void Postfix(ItemDropship __instance, bool __state)
        {
            if (!__state)
                return;

            // One try per contract, so a Survey failure cannot skip the drill.
            try
            {
                MoonContractState.TrySpawnSurveyDronesFromDropship(__instance);
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogError($"[MoonContracts] Survey dropship spawn failed: {e}");
            }

            try
            {
                ShadowRaidContract.TrySpawnDrillFromDropship(__instance);
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogError($"[MoonContracts] Shadow Raid dropship drill spawn failed: {e}");
            }
        }
    }

    /// <summary>
    /// Host-side: a landed item drop ship carrying contract cargo (the Shadow Raid drill or the
    /// Survey beacons) opens its own doors shortly before vanilla sends it away, so that cargo and
    /// everything else aboard drop instead of leaving with it. Every other drop ship and every
    /// vehicle delivery keeps vanilla's behaviour. One attempt per landing.
    /// </summary>
    [HarmonyPatch(typeof(ItemDropship), "Update")]
    internal static class ContractDropshipAutoOpenPatch
    {
        private static bool _attemptedThisLanding;

        [HarmonyPrefix]
        private static void Prefix(ItemDropship __instance)
        {
            if (!__instance.shipLanded)
            {
                _attemptedThisLanding = false;
                return;
            }

            if (_attemptedThisLanding || !__instance.IsServer)
                return;

            bool drill = ShadowRaidContract.DrillAwaitsDropshipDelivery();
            bool beacons = MoonContractState.SurveyBeaconsAwaitDropshipDelivery();
            float shipTimer = __instance.shipTimer;
            float deltaTime = Time.deltaTime;
            if (!ContractDropshipAutoOpenRule.ShouldOpen(__instance.shipLanded, __instance.shipDoorsOpened,
                    __instance.deliveringVehicle, drill || beacons, shipTimer, deltaTime))
                return;

            _attemptedThisLanding = true;
            try
            {
                __instance.TryOpeningShip();
                float secondsLeft = Mathf.Max(0f, ContractDropshipAutoOpenRule.VanillaLeaveSeconds - (shipTimer + deltaTime));
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Contract drop ship opened itself {secondsLeft:0.0} s before leaving " +
                    $"(shipTimer={shipTimer:0.0}, drill={(drill ? "yes" : "no")}, beacons={(beacons ? "yes" : "no")}).");
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts] Contract drop ship failed to open itself (drill={(drill ? "yes" : "no")}, beacons={(beacons ? "yes" : "no")}): {e}; " +
                    "it leaves with its cargo unless a player opens it; check the exception.");
            }
        }
    }

    [HarmonyPatch(typeof(RoundManager), "Update")]
    internal static class MoonContractRuntimePatch
    {
        /// <summary>Diagnostic timing: profiler hitch lines show
        /// a single ~25 ms RoundManager.Update call about once per second, but method-level data
        /// cannot say whether this chain owns it. When one postfix pass exceeds this threshold,
        /// the per-step breakdown below names the owner — or exonerates the chain entirely.</summary>
        private const double SlowPassLogThresholdMilliseconds = 5.0;
        /// <summary>Threshold used when the diagnostics toggle is off. 5 ms is an
        /// investigation threshold, not a problem threshold: it fires on passes a player
        /// would never notice. One frame at 60 fps is the point where a pass is a real
        /// problem, so that is what an ordinary session reports on.</summary>
        private const double SlowPassPlayThresholdMilliseconds = 16.0;
        /// <summary>Rate limit so a persistently slow step reports, not spams.</summary>
        private const float SlowPassLogIntervalSeconds = 5f;

        private static readonly string[] StepNames =
        {
            "MoonContractState.UpdateActiveContractMechanics",
            "MoonEscalationState.UpdateRuntime",
            "CodeRebirthCrashedShipObjectiveState.UpdateRuntime",
            "ShipPowerEscalationObjectiveState.UpdateRuntime",
            "BlacksiteMonsterTargeting.UpdateRuntime",
            "ShadowRaidContract.UpdateRuntime",
            "MoonContractRoundStats.UpdateRuntime",
            "AuthoredPlacementRoundReport.FlushHostIfReady",
            "SideObjectiveRuntime.UpdateRuntime",
            "ObjectiveHintRuntime.UpdateRuntime",
        };

        // Sized from StepNames so adding a step cannot silently desync the two.
        private static readonly double[] StepMilliseconds = new double[StepNames.Length];
        // A catch site and message per step, built once from StepNames: each step's first fault
        // warns on its own, so a second step's fault is not hidden behind an earlier one's.
        private static readonly string[] StepFailureSites = Array.ConvertAll(StepNames, name => "runtime-update." + name);
        private static readonly string[] StepFailureMessages =
            Array.ConvertAll(StepNames, name => "[MoonContracts] Runtime contract update failed in " + name);
        // Children of the monster and side-objective steps use the same slow-pass line.
        // Repeated per-target work is aggregated into fixed storage, never formatted on a fast pass.
        private static readonly MoonContractStepRecorder SubSteps = new MoonContractStepRecorder(64);
        // Internal so the Blackout Audit init, which runs inside the mechanics step, can put
        // its BlackoutAudit.Init.* phases on this line too.
        internal static readonly Action<string, long, bool> SubStepRecorder = SubSteps.Recorder;
        private static float _nextSlowPassLogAt;
        private static bool _patchOwnersLogged;
        /// <summary>Landed-edge tracking for the landing-hitch instrumentation.</summary>
        private static bool _shipWasLanded;
        /// <summary>Frames the contract mechanics chain stands aside for after
        /// <c>shipHasLanded</c> flips. Vanilla stacks its own landing work — several
        /// <c>ES3.Save</c> calls among it — on that exact frame, and the contract runtime
        /// transition (Blackout zone init, the Whistleblower guard sweep, first-frame
        /// contract spawns) would pile onto the same one. Nothing in the chain or its consumers
        /// reads a mechanics result before the next frame: the objective queries the HUD
        /// runs call their own Ensure* entry points, and the other steps in this
        /// postfix are independent subsystems.</summary>
        private const int LandedTransitionDeferFrames = 2;
        /// <summary>Frames still to skip before the mechanics step resumes. Counts down on
        /// each postfix after the landed edge; the pass that takes it to zero is the one
        /// that runs the chain, and that pass is what the landed-frame report describes.</summary>
        private static int _landedDeferFramesRemaining;
        /// <summary>Frame the HUD reveal ran on, published by <see cref="ContractHUDManager"/>.
        /// The reveal is driven from a coroutine, so it can land either side of this postfix
        /// within its frame; the report treats that frame and the next one as the reveal.</summary>
        private static int _revealFrame = -1000;

        /// <summary>Called by the HUD as it reveals the contract card, so the pass covering
        /// the reveal frame escapes the rate limit that would otherwise silence it.</summary>
        internal static void MarkRevealFrame()
        {
            _revealFrame = Time.frameCount;
        }

        internal static void ResetSessionState()
        {
            _shipWasLanded = false;
            _landedDeferFramesRemaining = 0;
            _revealFrame = -1000;
        }

        [HarmonyPostfix]
        private static void Postfix()
        {
            // The whole runtime pass stands down while netcode is not listening: RoundManager.Update
            // still ticks on the teardown frame after NetworkManager has stopped (PayloadContract.TrySpawnCart
            // threw NotListeningException there), and every step below can reach a spawn, a despawn or an RPC.
            // This is the same guard ContractProgressionNetwork.EnsureNetworkHandlers uses (ContractProgressionNetwork.cs:67):
            // Singleton null-check plus IsListening, nothing weaker. Not a shutdown-only check -
            // it is also false before the session starts, which is the other frame range where the
            // chain has nothing to act on.
            //
            // It also stands down while a disconnect is in flight. IsListening is
            // still true on the frame GameNetworkManager.Disconnect resets the run state, which is
            // exactly when the chain has the most to break: it could re-roll Blacksite and re-run
            // interior injection on a level already being torn down. The rule itself is MoonContractRunGate, pinned by
            // BlacksiteTierTwoThreeRegression.
            NetworkManager network = NetworkManager.Singleton;
            if (!MoonContractRunGate.ShouldRunRuntimePass(network != null && network.IsListening, MoonContractRunGate.Disconnecting))
                return;

            LogRoundManagerUpdatePatchOwnersOnce();
            // Outside the timed step chain on purpose - it is a no-op on every frame
            // but the few between StartGame and the floor finishing generation, and giving it
            // a timed step of its own would add a slow-pass report column for a line that never
            // costs anything.
            MoonContractLguBridge.TickPendingApply();

            var round = StartOfRound.Instance;
            bool landed = round != null && round.shipHasLanded;
            if (landed != _shipWasLanded)
            {
                _shipWasLanded = landed;
                // +1 because the counter also covers the pass that resumes the chain: the
                // landed frame and the one after it are skipped, and landed + 2 runs it.
                _landedDeferFramesRemaining = landed ? LandedTransitionDeferFrames + 1 : 0;
                // Keep unclaimed preparation off the landing and contract-transition frames.
                if (landed)
                    BlacksitePreparationLane.Shared.HoldThrough(Time.frameCount + LandedTransitionDeferFrames);
                if (!landed)
                    _revealFrame = -1000;
            }

            // The landed frame and the one after it run the rest of the chain but
            // leave the contract mechanics alone, so the transition lands clear of vanilla's
            // landing burst. "Landed-frame" in the report means the frame the contract
            // transition actually ran on — landed + LandedTransitionDeferFrames — so the
            // line keeps measuring the pass that owns the transition cost.
            bool runMechanics = true;
            bool landedFrame = false;
            if (_landedDeferFramesRemaining > 0)
            {
                _landedDeferFramesRemaining--;
                if (_landedDeferFramesRemaining > 0)
                    runMechanics = false;
                else
                    landedFrame = true;
            }

            int sinceReveal = Time.frameCount - _revealFrame;
            bool revealFrame = sinceReveal >= 0 && sinceReveal <= 1;

            long passStart = MoonContractStepRecorder.Timestamp();
            // Each step has its own catch, so a step that throws every frame still lets every later
            // step run, and the step that threw is charged its time up to the end of its catch.
            long t0 = passStart;
            try
            {
                if (runMechanics)
                    MoonContractState.UpdateActiveContractMechanics();
            }
            catch (Exception e)
            {
                ReportStepFailure(0, e);
            }
            t0 = MarkStep(0, t0);
            try
            {
                MoonEscalationState.UpdateRuntime();
            }
            catch (Exception e)
            {
                ReportStepFailure(1, e);
            }
            t0 = MarkStep(1, t0);
            try
            {
                CodeRebirthCrashedShipObjectiveState.UpdateRuntime();
            }
            catch (Exception e)
            {
                ReportStepFailure(2, e);
            }
            t0 = MarkStep(2, t0);
            try
            {
                ShipPowerEscalationObjectiveState.UpdateRuntime();
            }
            catch (Exception e)
            {
                ReportStepFailure(3, e);
            }
            t0 = MarkStep(3, t0);
            try
            {
                using (new MoonContractTimingScope.Collection(SubStepRecorder))
                    BlacksiteMonsterTargeting.UpdateRuntime();
            }
            catch (Exception e)
            {
                ReportStepFailure(4, e);
            }
            t0 = MarkStep(4, t0);
            // InteriorSupportSpawner.UpdateRuntime runs from LethalCCTV's own RoundManager.Update postfix,
            // so it is not one of this chain's timed steps.
            // The Shadow Raid placement children (ShadowRaid.Place.*) join the slow-pass line.
            try
            {
                using (new MoonContractTimingScope.Collection(SubStepRecorder))
                    ShadowRaidContract.UpdateRuntime();
            }
            catch (Exception e)
            {
                ReportStepFailure(5, e);
            }
            t0 = MarkStep(5, t0);
            try
            {
                MoonContractRoundStats.UpdateRuntime();
            }
            catch (Exception e)
            {
                ReportStepFailure(6, e);
            }
            t0 = MarkStep(6, t0);
            try
            {
                AuthoredPlacementRoundReport.FlushHostIfReady();
            }
            catch (Exception e)
            {
                ReportStepFailure(7, e);
            }
            t0 = MarkStep(7, t0);
            // Wesley's Interiors side objective - host poll, local sight check, replay.
            try
            {
                using (new MoonContractTimingScope.Collection(SubStepRecorder))
                    SideObjectiveRuntime.UpdateRuntime();
            }
            catch (Exception e)
            {
                ReportStepFailure(8, e);
            }
            t0 = MarkStep(8, t0);
            // The local objective pity timer - reads the locate row, sends nothing.
            try
            {
                ObjectiveHintRuntime.UpdateRuntime();
            }
            catch (Exception e)
            {
                ReportStepFailure(9, e);
            }
            MarkStep(9, t0);

            ReportIfSlow(MoonContractStepRecorder.ElapsedMilliseconds(passStart), landedFrame, revealFrame);
        }

        private static long MarkStep(int index, long stepStart)
        {
            long now = MoonContractStepRecorder.Timestamp();
            StepMilliseconds[index] = MoonContractStepRecorder.ToMilliseconds(now - stepStart);
            return now;
        }

        /// <summary>This is a per-frame path. A fault that reproduces every frame would write a full
        /// stack trace 60 times a second, which buries the first occurrence — the only one that
        /// carries the state that caused it — so each step warns once with the stack, then logs at
        /// Debug.</summary>
        private static void ReportStepFailure(int step, Exception e)
        {
            MoonContractCatchReporter.Report(StepFailureSites[step], StepFailureMessages[step], e, includeStackOnFirst: true);
        }

        private static void ReportIfSlow(double passMilliseconds, bool landedFrame, bool revealFrame)
        {
            bool diagnostics = ContractsBootstrap.PerformanceTimingLogging?.Value == true;
            double threshold = diagnostics
                ? SlowPassLogThresholdMilliseconds
                : SlowPassPlayThresholdMilliseconds;
            bool overThreshold = passMilliseconds >= threshold;

            // The landed frame and the reveal frame are the two frames the landing-hitch
            // investigation needs, and the 5 s rate limit would silence them —
            // the landed frame arms the limit and the reveal 1.5 s later falls inside it. Both
            // are exempt from the limit, and the landed frame reports once per round even when
            // it is under threshold so the baseline is on record rather than inferred from
            // silence. Neither line is on the diagnostics toggle: they are once per round.
            if (landedFrame || (revealFrame && overThreshold))
            {
                if (revealFrame)
                    _revealFrame = -1000;
                EmitPass(passMilliseconds, landedFrame ? "Landed-frame" : "Reveal-frame", warn: false);
                return;
            }

            if (!overThreshold || Time.unscaledTime < _nextSlowPassLogAt)
            {
                ClearStepTimes();
                return;
            }

            _nextSlowPassLogAt = Time.unscaledTime + SlowPassLogIntervalSeconds;
            EmitPass(passMilliseconds, "Slow", warn: diagnostics);
        }

        private static void EmitPass(double passMilliseconds, string kind, bool warn)
        {
            var line = new System.Text.StringBuilder(256);
            line.Append("[MoonContracts.Timing] ");
            line.Append(kind);
            line.Append(" contract runtime pass ");
            line.Append(passMilliseconds.ToString("0.00"));
            line.Append("ms:");
            for (int i = 0; i < StepMilliseconds.Length; i++)
            {
                if (StepMilliseconds[i] < MoonContractStepRecorder.ReportThresholdMilliseconds)
                    continue;
                line.Append(' ');
                line.Append(StepNames[i]);
                line.Append('=');
                line.Append(StepMilliseconds[i].ToString("0.00"));
                line.Append("ms");
                // The contract mechanics step owns a whole chain of its own, so when it
                // is the reported step its nested breakdown is inlined right behind it.
                if (i == 0)
                {
                    line.Append(" [");
                    MoonContractState.AppendMechanicsBreakdown(line, MoonContractStepRecorder.ReportThresholdMilliseconds);
                    line.Append(" ]");
                }
            }
            SubSteps.AppendTo(line);

            if (warn)
                ContractsBootstrap.Log?.LogWarning(line.ToString());
            else
                ContractsBootstrap.Log?.LogInfo(line.ToString());
            ClearStepTimes();
        }

        private static void ClearStepTimes()
        {
            SubSteps.Clear();
            for (int i = 0; i < StepMilliseconds.Length; i++)
                StepMilliseconds[i] = 0.0;
            MoonContractState.ClearMechanicsStepTimes();
        }

        /// <summary>One-time census of every Harmony patch attached to RoundManager.Update. If a
        /// slow pass never reports while the profiler still shows ~25 ms RoundManager.Update
        /// calls, the stall belongs to vanilla or to one of the owners named here.</summary>
        private static void LogRoundManagerUpdatePatchOwnersOnce()
        {
            if (_patchOwnersLogged)
                return;

            _patchOwnersLogged = true;
            try
            {
                MethodBase update = AccessTools.Method(typeof(RoundManager), "Update");
                Patches patches = update != null ? Harmony.GetPatchInfo(update) : null;
                if (patches == null)
                {
                    ContractsBootstrap.Log?.LogInfo("[MoonContracts.Timing] No Harmony patch info for RoundManager.Update.");
                    return;
                }

                string owners =
                    "prefixes[" + string.Join(", ", patches.Prefixes.Select(p => p.owner)) + "] " +
                    "postfixes[" + string.Join(", ", patches.Postfixes.Select(p => p.owner)) + "] " +
                    "transpilers[" + string.Join(", ", patches.Transpilers.Select(p => p.owner)) + "]";
                // A census is diagnostic detail, not a fault, so it only reaches the console
                // at Warning while the diagnostics toggle is on.
                string census = $"[MoonContracts.Timing] RoundManager.Update patch owners: {owners}";
                if (ContractsBootstrap.PerformanceTimingLogging?.Value == true)
                    ContractsBootstrap.Log?.LogWarning(census);
                else
                    ContractsBootstrap.Log?.LogDebug(census);
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Timing] Patch owner census failed: {e.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.HitEnemy))]
    internal static class MoonContractEnemyHitStatsPatch
    {
        [HarmonyPostfix]
        private static void Postfix(EnemyAI __instance, PlayerControllerB playerWhoHit)
        {
            try
            {
                MoonContractRoundStats.RecordEnemyHit(__instance, playerWhoHit);
            }
            catch (Exception e)
            {
                // One hit per swing, so a persistent fault repeats indefinitely at
                // Debug and is never seen. Surface the first one.
                MoonContractCatchReporter.Report(
                    "enemy-hit-stats",
                    "[MoonContracts.ReportStats] Enemy hit stat capture failed",
                    e);
            }
        }
    }

    [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.KillEnemy))]
    internal static class MoonContractEnemyKillStatsPatch
    {
        [HarmonyPostfix]
        private static void Postfix(EnemyAI __instance)
        {
            try
            {
                MoonContractRoundStats.NotifyEnemyKilled(__instance);
                // The extermination cull is counted off this same postfix. Vanilla drives
                // KillEnemy through KillEnemyClientRpc on every peer, so each machine arrives at
                // the same count without any Contracted networking. It filters on the contract
                // and the species itself, so this is a per-kill dictionary miss on every other
                // round.
                LguContractRuntime.NotifyEnemyKilled(__instance);
            }
            catch (Exception e)
            {
                // See the hit-stat postfix above.
                MoonContractCatchReporter.Report(
                    "enemy-kill-stats",
                    "[MoonContracts.ReportStats] Enemy kill stat capture failed",
                    e);
            }
        }
    }

    // MoonContractRuntimePatch reaches EnsureWhistleblowerTarget every frame through
    // UpdateActiveContractMechanics -> UpdateWhistleblowerContract, so the mechanics branch is its
    // single owner; a second RoundManager.Update postfix would only add a duplicate spawned-enemy scan
    // per frame and, being ungated, run the whole placement search during descent and in orbit.

    [HarmonyPatch]
    internal static class WhistleblowerEnemySpawnGuardPatch
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(RoundManager),
                "SpawnEnemyGameObject",
                new[] { typeof(Vector3), typeof(float), typeof(int), typeof(EnemyType) });
        }

        private static bool Prefix(EnemyType enemyType, ref NetworkObjectReference __result)
        {
            if (MoonContractState.ShouldAllowWhistleblowerSpawn(enemyType))
                return true;

            __result = default;
            return false;
        }
    }
}
