using System.Collections;
using HarmonyLib;
using UnityEngine;

using Y4NGZCompany.Contracts.PestControl;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Core.Compatibility;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Experience.UITheme;
using Y4NGZCore.Modules.Monitor;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static class StartOfRoundPatches
    {
        internal static bool OpeningDoorsStartedThisLanding { get; private set; }

        [HarmonyPatch(typeof(StartOfRound), "openingDoorsSequence")]
        [HarmonyPostfix]
        static void AfterOpeningDoorsSequence(ref IEnumerator __result)
        {
            __result = WrapWithContractHUD(__result);
        }

        // The contract card is built while the lobby's ship scene settles, one stage per frame
        // (ContractHUDManager.RunLobbyWarmStage): the manager, the card shell, then its sections.
        // It sits at alpha 0 under the vanilla HUD container, which lives for the whole lobby, and
        // the manager survives the session, so the landing's reveal finds the card built. A card
        // the warm has not finished is finished by the reveal's EnsureCardBuilt. The coroutine
        // runs on this lobby's StartOfRound, so leaving the lobby ends it and the next lobby's
        // Start begins it again under that lobby's HUD.
        [HarmonyPatch(typeof(StartOfRound), "Start")]
        [HarmonyPostfix]
        static void AfterStart(StartOfRound __instance)
        {
            __instance.StartCoroutine(WarmContractHud());
        }

        private static IEnumerator WarmContractHud()
        {
            while (!ContractHUDManager.LobbyWarmInputsReady())
                yield return null;

            for (int stage = 0; stage < ContractHUDManager.LobbyWarmStageCount; stage++)
            {
                ContractHUDManager.RunLobbyWarmStage(stage);
                yield return null;
            }
        }

        private static IEnumerator WrapWithContractHUD(IEnumerator original)
        {
            OpeningDoorsStartedThisLanding = true;
            // A8-F4: StartOfRound.StartGame is host-only; clients run the equivalent round-start
            // report/stats/HUD cleanup here at the start of every landing.
            if (!QuotaOverhaulRules.IsServerRuntime())
                PrepareClientRoundStart();

            // Every peer runs this sequence from the start of the descent; a Pest Control round loads the
            // trap's cues now, one step per frame, instead of in the landed frames.
            PestControlContract.PreloadTrapAudio();

            while (original.MoveNext())
                yield return original.Current;

            // The doors are open and the round end is minutes away; the performance report's
            // sprite readbacks are paid now, one per frame, instead of on its first frame.
            ContractPerformanceReportUi.StartSpritePrewarm("doors open");

            yield return new WaitForSeconds(1.5f);

            var start = StartOfRound.Instance;
            if (start == null || start.inShipPhase || start.shipIsLeaving || !start.shipHasLanded)
                yield break;

            ContractHUDManager.EnsureInstance();
            if (ContractHUDManager.Instance != null)
            {
                ContractHUDManager.Instance.ShowContract();
            }
        }

        [HarmonyPatch(typeof(StartOfRound), "ShipLeave")]
        [HarmonyPostfix]
        static void OnShipLeave()
        {
            ShadowRaidContract.RemoveReturnedDrillsFromShip("ship leave");
            // A departure is the boundary before the round-end popup sequence, so anything a
            // previous round parked is stale. Clearing it here stops a quit inside last round's
            // delay window from making this round's prefix swallow vanilla's days-left and XP popups.
            MoonContractDelayedPopupLifecycle.CancelAll("ship leave");
            // Monster targeting survives the departure so a Blacksite squad left on the moon keeps
            // engaging what is hunting it. MoonEscalationState's deferred teardown resets it once
            // vanilla's end-of-round sweep clears the map.
            if (ContractHUDManager.Instance != null)
            {
                ContractHUDManager.Instance.Hide();
            }
        }

        [HarmonyPatch(typeof(StartOfRound), "ShipLeaveAutomatically")]
        [HarmonyPostfix]
        static void OnShipLeaveAutomatically()
        {
            ShadowRaidContract.RemoveReturnedDrillsFromShip("automatic ship leave");
            // See OnShipLeave.
            MoonContractDelayedPopupLifecycle.CancelAll("automatic ship leave");
            // Monster targeting survives the departure; see OnShipLeave.
            if (ContractHUDManager.Instance != null)
            {
                ContractHUDManager.Instance.Hide();
            }
        }

        // A new lobby's StartOfRound wakes before anything of that lobby reads the contract table, on
        // the host and on every client. The last lobby's disconnect latch ends here too, so the
        // runtime pass runs in orbit as in a first lobby; a join that fails in OnEnable latches again.
        [HarmonyPatch(typeof(StartOfRound), "Awake")]
        [HarmonyPrefix]
        static void BeforeAwake()
        {
            OpeningDoorsStartedThisLanding = false;
            MoonContractState.ResetLobbyState();
            MoonContractRunGate.NoteRunStarted();
        }

        // The host's round start releases the disconnect latch. A prefix, because
        // StartGame's own body is server-only and returns early on a client; a client's round-start
        // release is the SetShipReadyToLand postfix below, which every peer runs.
        [HarmonyPatch(typeof(StartOfRound), "StartGame")]
        [HarmonyPrefix]
        static void BeforeStartGame()
        {
            MoonContractRunGate.NoteRunStarted();
            // A16-F3: replicate host-approved forced interior pool (Blackout / Shadow Raid) before
            // GenerateNewLevelClientRpc triggers GenerateNewFloor on clients.
            MoonContractState.BroadcastApprovedFlowsForStartGame();
        }

        [HarmonyPatch(typeof(StartOfRound), "SetShipReadyToLand")]
        [HarmonyPostfix]
        static void OnSetShipReadyToLand()
        {
            OpeningDoorsStartedThisLanding = false;
            // The round-start release point a client reaches.
            MoonContractRunGate.NoteRunStarted();
            MoonContractState.ClearHostApprovedFlows();
            ShadowRaidContract.RemoveReturnedDrillsFromShip("ship ready to land");
            Y4NGZCompany.Contracts.Survey.SurveyDroneItem.RemoveAll("ship ready to land");
            BlacksiteMonsterTargeting.Reset();
            if (ContractHUDManager.Instance != null)
            {
                ContractHUDManager.Instance.Hide(immediate: true);
            }
        }

        private static void PrepareClientRoundStart()
        {
            MoonContractDaysLeftDelayPatch.ReleaseShipReadyHold();
            PerformanceReportPreview.CloseIfOpen("opening doors");
            MoonContractRoundStats.Reset("opening doors");
            MoonContractRoundEndState.CaptureRoundStartContractSnapshot("opening doors");
            ContractPerformanceReportUi.ForceRestoreRoundEndHudSuppression("opening doors");
            if (!MonitorArbiter.IsAnyHeldAtOrAbove(MonitorPriority.QuotaTakeover))
                HudSuppressionRegistry.ForceRestoreAll("opening doors");
        }

        [HarmonyPatch(typeof(GameNetworkManager), "Disconnect")]
        [HarmonyPostfix]
        static void OnDisconnect()
        {
            OpeningDoorsStartedThisLanding = false;
            // The armed escalation force and its round-ended latch end with the lobby.
            MoonEscalationState.EndDebugForceLobby();

            // A disconnect mid-round ends the round with no rollover, so nothing will ever consume
            // an outcome staged for it. Left behind, it would be summed into whatever rollover the
            // next lobby reaches and attributed to a quota it had nothing to do with.
            Y4NGZCore.Modules.Quota.QuotaRolloverOutcomeStaging.Discard();

            // A quit resets the contract runtime like every other lifecycle path, so the round's
            // blackout zones, whistleblower state, survey targets and escalation runtime do not
            // reach the next lobby. ResetRunState covers MoonEscalationState too and runs once per
            // round, so this is harmless after a ShipLeave that already ran.
            //
            // Latched BEFORE the reset: NetworkManager.IsListening is still true on this frame, so
            // without the latch the next RoundManager.Update postfix would pass its listening guard
            // and re-roll the escalation on a level being torn down. Released by the next session's
            // StartOfRound.Awake, by StartGame or by the ship being made ready to land.
            MoonContractRunGate.NoteDisconnect();
            RunStep("Disconnect.RunReset", "[MoonContracts.Lifecycle] Resetting the contract runtime at disconnect failed; the last "
                + "round's state it had not reached stays until the next round end resets it", () => MoonContractState.ResetRunState());
            // The round stats, the XP amounts and the XP report ledger, which holds crewmates' shared
            // rows too, belong to the lobby being left. A client resets them only at SetShipReadyToLand,
            // so without this a quit before that would carry them into the next lobby's first report
            // as another crew's rows.
            MoonContractRoundStats.Reset("disconnect");
            // Reset session-scoped quota, report, HUD suppression, runtime landing-edge, and
            // Wesley compatibility latches so nothing from the previous lobby/save leaks into the next.
            QuotaOverhaulRules.ResetSessionState();
            MoonContractRuntimePatch.ResetSessionState();
            WesleysInteriorToolsCompat.ResetSessionState();
            WesleysTrialsCompat.ResetSessionState();
            // The performance report's retry runs on the HUD this disconnect destroys, so its
            // finally may never close the report it was assembling. Stopped and torn down here,
            // before the hand-off reset below clears the XP hold that retry never released.
            RunStep("Disconnect.PerformanceReport", "[MoonContracts.Lifecycle] Abandoning the performance report at disconnect failed; "
                + "the last report may stay open and hold off the report sprite prewarm until the next round start or ship-ready-to-land "
                + "discards it", () => MoonContractRoundEndState.ResetSessionState("disconnect"));
            RunStep("Disconnect.ReportUi", "[MoonContracts.Lifecycle] Resetting performance report UI state at disconnect failed; "
                + "round-end HUD suppression or note caches may survive into the next lobby",
                () => ContractPerformanceReportUi.ResetSessionState("disconnect"));
            // A quit inside the round-end popup delay window would otherwise strand these
            // coroutine handles for the life of the process.
            MoonContractDelayedPopupLifecycle.CancelAll("disconnect");

            RunStep("Disconnect.MonsterTargeting", "[MoonContracts.Lifecycle] Resetting Blacksite monster targeting at disconnect failed; "
                + "the last round's monster holds and target leases stay listed until the next round end resets them",
                BlacksiteMonsterTargeting.Reset);
            if (ContractHUDManager.Instance != null)
            {
                RunStep("Disconnect.ContractCard", "[MoonContracts.Lifecycle] Hiding the contract card at disconnect failed; the card "
                    + "may stay up until the next scene load hides it", () => ContractHUDManager.Instance.Hide(immediate: true));
            }

            // The forced contracts end with the lobby.
            RunStep("RoundSetup.LobbyEnd",
                "[RoundSetup] Restoring the rolled contracts at lobby end failed; the forces are dropped, and the table may keep "
                + "a forced pick until the next lobby starts and empties it", () => MoonContractState.ClearForcedContracts(-1, lobbyEnd: true));
        }

        // A disconnect step that can throw runs through this: its failure is reported and the steps after it still run. The
        // steps that cannot throw run bare.
        private static void RunStep(string site, string failure, System.Action step)
        {
            try
            {
                step();
            }
            catch (System.Exception ex)
            {
                MoonContractCatchReporter.Report(site, failure, ex, includeStackOnFirst: true);
            }
        }
    }
}
