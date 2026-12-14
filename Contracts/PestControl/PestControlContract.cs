using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// Production lifecycle for the Pest Control directive. The host waits for the shared
    /// facility-placement barrier, resolves one authored/procedural open-area site, reserves
    /// the complete fixture compound, and spawns the artless network prefab. Clients derive
    /// objective progress from the trap's replicated state.
    /// </summary>
    internal static class PestControlContract
    {
        private static bool _spawnAttempted;
        private static Coroutine _spawnRoutine;
        private static MonoBehaviour _spawnHost;
        private static Coroutine _audioRoutine;
        private static MonoBehaviour _prepHost;
        private static readonly MoonContractStepRecorder PrepSteps = new MoonContractStepRecorder(16);
        private static PestControlTrapPlacement _placement;
        private static PestControlTrapController _activeTrap;

        /// <summary>
        /// Sticky "the trap has caught at least one creature this round". It only feeds the locate
        /// latch: a crew that has caught something has found the rig. The count itself survives the
        /// trap's despawn through <see cref="_capturedHighWater"/>.
        /// </summary>
        private static bool _captureSeen;

        /// <summary>
        /// #672. Sticky "this client has actually walked up to the rig". Objectives are derived
        /// locally on every peer, so this latch is deliberately per-client: the locate step is a
        /// reading aid for the player looking at the card, not replicated contract state.
        ///
        /// It can never stall completion. <c>_captureSeen</c> implies located, and completion
        /// depends only on the capture count reaching the required number, so a crew that catches
        /// them without this client approaching the rig still finishes.
        /// </summary>
        private static bool _located;

        /// <summary>
        /// #1878. Sticky high-water of the trap's replicated capture total: it keeps the row's
        /// count after the trap despawns at round end.
        /// </summary>
        private static int _capturedHighWater;

        /// <summary>
        /// #1878. The last required capture count read off a rigged trap (the host's value), so
        /// the row keeps its target once the trap is gone. 0 until a rigged trap has been seen.
        /// </summary>
        private static int _requiredLatched;

        /// <summary>#1197. Read-only view of <see cref="_located"/> for the pity timer. It moves on the
        /// same objective poll that ticks the card row, so the two never disagree.</summary>
        internal static bool Located => _located;

        /// <summary>
        /// Slack past the rig's own footprint before it counts as found. The compound is a large
        /// outdoor structure, so discovery is edge-relative rather than a fixed radius from centre.
        /// </summary>
        private const float LocateMarginMeters = 12f;

        internal static PestControlTrapController ActiveTrap =>
            _activeTrap != null ? _activeTrap : PestControlTrapController.Instance;

        internal static void ResetRunState()
        {
            if (_spawnRoutine != null && _spawnHost != null)
                _spawnHost.StopCoroutine(_spawnRoutine);

            _spawnRoutine = null;
            _spawnHost = null;
            _spawnAttempted = false;
            _captureSeen = false;
            _located = false;
            _capturedHighWater = 0;
            _requiredLatched = 0;

            PestControlTrapController trap = ActiveTrap;
            if (trap != null && IsServerRuntime())
                PestControlTrapRegistry.TryDespawn(trap);

            if (_prepHost != null && _audioRoutine != null)
                _prepHost.StopCoroutine(_audioRoutine);
            _audioRoutine = null;
            _prepHost = null;
            PestControlTrapPlacer.ClearPreparedPoses();

            _activeTrap = null;
            if (_placement != null)
                PestControlTrapPlacer.ReleaseReservation(_placement);
            _placement = null;
        }

        internal static void RegisterTrap(PestControlTrapController trap)
        {
            if (trap != null)
                _activeTrap = trap;
        }

        internal static void UnregisterTrap(PestControlTrapController trap)
        {
            if (_activeTrap == trap)
                _activeTrap = null;
        }

        internal static bool IsCatchableIndoorEntry(SpawnableEnemyWithRarity entry)
        {
            EnemyType enemy = entry?.enemyType;
            return entry != null
                && entry.rarity > 0
                && enemy != null
                && !enemy.spawningDisabled
                && !enemy.isOutsideEnemy
                && !enemy.isDaytimeEnemy
                && enemy.enemyPrefab != null;
        }

        private static bool HasCatchableIndoorEnemyPool(RoundManager round)
        {
            var enemies = round?.currentLevel?.Enemies;
            if (enemies == null || enemies.Count == 0)
                return false;

            for (int i = 0; i < enemies.Count; i++)
            {
                if (IsCatchableIndoorEntry(enemies[i]))
                    return true;
            }
            return false;
        }

        internal static void UpdateRuntime()
        {
            if (!IsRuntimeActive() || !IsServerRuntime())
                return;
            if (_spawnAttempted || _spawnRoutine != null || ActiveTrap != null)
                return;

            // A6-F4: withdraw cleanly to Salvage if the moon has no catchable native indoor enemies.
            if (RoundManager.Instance != null && !HasCatchableIndoorEnemyPool(RoundManager.Instance))
            {
                DisableUnsupportedRound("moon has no catchable indoor enemies");
                return;
            }

            MonoBehaviour host = RoundManager.Instance != null
                ? (MonoBehaviour)RoundManager.Instance
                : StartOfRound.Instance;
            if (host == null)
                return;

            _spawnAttempted = true;
            _spawnHost = host;
            _spawnRoutine = host.StartCoroutine(SpawnProductionTrap());
        }

        /// <summary>
        /// Two rows here, in the sentence case Payload and WasteDisposal already use — this
        /// contract was the only one shouting. The shared departure row is appended after them by
        /// MoonContractState.
        ///
        /// The capture row counts actual captures toward the required number, never presence. It
        /// used to read <c>SpecimenLured</c>, which the server latches the instant any living
        /// enemy's centre point crosses the platform, cage up or down; a creature wandering through
        /// once marked the contract for the rest of the round. <c>SpecimenLured</c> is untouched
        /// and still drives the CCTV trap marker — it simply no longer claims a milestone.
        ///
        /// The locate step used to complete the moment the trap had assembled, on the "it exists"
        /// semantics behind "Locate the waste incinerator". #672: the
        /// host assembles this rig during the placement barrier, and <c>_footprint</c> replicates to
        /// every peer the same frame, so the step arrived on the card already ticked and the crew's
        /// visible first objective was the capture. It now waits for someone to actually reach the
        /// compound, which is what "locate" reads as.
        ///
        /// #1878: the capture step counts up to the host's required count for the moon's risk tier,
        /// and a single drop that catches several monsters counts each.
        /// </summary>
        internal static List<MoonContractObjective> GetObjectives()
        {
            PestControlTrapController trap = ActiveTrap;
            bool rigged = trap != null && trap.FootprintMeters > 0f;
            if (rigged)
                _capturedHighWater = Math.Max(_capturedHighWater, trap.CapturedTotal);
            int required = GetCapturesRequired();
            _captureSeen |= rigged && trap.CapturedTotal > 0;
            bool progressImpliesLocate = _captureSeen || (rigged && trap.SpecimenLured);
            if (progressImpliesLocate)
            {
                MoonContractState.ReportContractSlotLocated(MoonContractType.PestControl, 0, confirmedByProgress: true);
            }
            else if (rigged
                     && !MoonContractState.IsContractSlotLocated(MoonContractType.PestControl, 0)
                     && LocalPlayerHasLocatedTrap(trap))
            {
                MoonContractState.ReportContractSlotLocated(MoonContractType.PestControl, 0);
            }
            _located |= progressImpliesLocate || MoonContractState.IsContractSlotLocated(MoonContractType.PestControl, 0);

            // The departure line is the shared closing objective MoonContractState appends
            // to every contract; Pest Control no longer carries its own departure row.
            // The rows are built in PestControlObjectiveLines so the regression suite drives the same construction.
            return PestControlObjectiveLines.Build(_located, _capturedHighWater, required);
        }

        /// <summary>
        /// #1878. Captures the contract asks for. While a rigged trap exists this is its replicated
        /// host value, latched so the count survives the trap's despawn; before any trap has been
        /// seen, the local config's count for the moon stands in.
        /// </summary>
        internal static int GetCapturesRequired()
        {
            PestControlTrapController trap = ActiveTrap;
            if (trap != null && trap.FootprintMeters > 0f)
            {
                // The config is read only when the trap has no replicated count yet: this runs per frame.
                int replicated = trap.CapturesRequired;
                _requiredLatched = replicated > 0
                    ? PestControlCaptureProgress.ClampRequired(replicated)
                    : PestControlCaptureProgress.ClampRequired(
                        MoonContractState.GetPestControlCapturesRequiredForCurrentMoon());
                return _requiredLatched;
            }

            return _requiredLatched > 0
                ? _requiredLatched
                : MoonContractState.GetPestControlCapturesRequiredForCurrentMoon();
        }

        /// <summary>
        /// #2226 D3 (revising #672): requires camera frustum + unobstructed <c>Physics.Linecast</c>
        /// LOS or direct scan/interaction, never blind 3D distance through walls or floors.
        /// </summary>
        private static bool LocalPlayerHasLocatedTrap(PestControlTrapController trap)
        {
            return trap != null && ContractObjectiveLocateSight.CheckComponent(trap);
        }

        /// <summary>
        /// Every peer that knows this round's contract is Pest Control calls this while the ship is
        /// still descending: the trap's cues load one step per frame (the bundle, then each cue), so
        /// no trap's sound rig loads them in a landed frame. Loading plays nothing.
        /// </summary>
        internal static void PreloadTrapAudio()
        {
            if (MoonContractState.GetCurrentContract() != MoonContractType.PestControl)
                return;

            StartOfRound host = StartOfRound.Instance;
            if (host == null)
                return;

            _prepHost = host;
            if (_audioRoutine == null && !PestControlTrapAudio.IsLoaded)
                _audioRoutine = host.StartCoroutine(PreloadTrapAudioRoutine());
        }

        private static IEnumerator PreloadTrapAudioRoutine()
        {
            bool more = true;
            while (more)
            {
                yield return null;
                long started = MoonContractStepRecorder.Timestamp();
                using (new MoonContractTimingScope.Collection(PrepSteps.Recorder))
                    more = PestControlTrapAudio.LoadNext();
                ReportPrepStep("audio", started);
            }

            _audioRoutine = null;
        }

        /// <summary>
        /// The step's line in the timing log when it cost at least the report floor, with the named
        /// sub-steps it recorded. Landed-frame preparation runs outside the contract runtime pass, so
        /// its steps are reported here rather than in the pass line.
        /// </summary>
        private static void ReportPrepStep(string step, long startTicks)
        {
            double milliseconds = MoonContractStepRecorder.ElapsedMilliseconds(startTicks);
            if (milliseconds >= MoonContractStepRecorder.ReportThresholdMilliseconds)
            {
                var line = new StringBuilder(160);
                line.Append("[MoonContracts.Timing] PestControl ").Append(step).Append(' ')
                    .Append(milliseconds.ToString("0.00")).Append("ms:");
                PrepSteps.AppendTo(line);
                ContractsBootstrap.Log?.LogInfo(line.ToString());
            }

            PrepSteps.Clear();
        }

        private static IEnumerator SpawnProductionTrap()
        {
            PestControlTrapPlacement resolved = null;
            IEnumerator resolver = PestControlTrapPlacer.ResolveProductionBudgeted(
                placement => resolved = placement,
                reserveOnSuccess: true);
            Exception resolverFailure = null;
            while (true)
            {
                long started = MoonContractStepRecorder.Timestamp();
                bool more = false;
                object current = null;
                try
                {
                    using (new MoonContractTimingScope.Collection(PrepSteps.Recorder))
                        more = resolver.MoveNext();
                    if (more)
                        current = resolver.Current;
                }
                catch (Exception exception)
                {
                    resolverFailure = exception;
                }

                ReportPrepStep("placement", started);
                if (resolverFailure != null || !more)
                    break;

                yield return current;
            }

            if (resolverFailure == null && resolved != null)
            {
                // The accepted site holds its claim across the frame break, so a run reset inside it
                // releases the claim through _placement; the spawn gets a frame apart from the validation.
                _placement = resolved;
                yield return null;
            }

            _spawnRoutine = null;
            _spawnHost = null;
            if (resolverFailure != null)
            {
                if (resolved != null)
                    PestControlTrapPlacer.ReleaseReservation(resolved);
                ContractsBootstrap.Log?.LogError(
                    $"[MoonContracts.PestControl] Placement resolver failed: {resolverFailure}");
                if (IsRuntimeActive())
                    DisableUnsupportedRound("the production placement resolver failed");
                yield break;
            }

            if (!IsRuntimeActive())
            {
                if (resolved != null)
                    PestControlTrapPlacer.ReleaseReservation(resolved);
                yield break;
            }

            long spawnStarted = MoonContractStepRecorder.Timestamp();
            using (new MoonContractTimingScope.Collection(PrepSteps.Recorder))
                PestControlSiteResolver.CompleteRound(resolved, TrySpawnResolved, DisableUnsupportedRound);
            ReportPrepStep("spawn", spawnStarted);
        }

        /// <summary>
        /// Network-spawns the resolved trap. A failed spawn releases the site's claim and clears
        /// the placement, so the Salvage fallback that follows leaves nothing held.
        /// </summary>
        private static bool TrySpawnResolved(PestControlTrapPlacement resolved)
        {
            _placement = resolved;
            char risk = MoonContractState.GetCurrentRiskTier();
            int capturesRequired = MoonContractState.GetPestControlCapturesRequiredForCurrentMoon();
            PestControlTrapController trap = null;
            try
            {
                using (new MoonContractTimingScope("PestControl.Spawn"))
                    trap = PestControlTrapRegistry.TrySpawn(resolved, capturesRequired);
            }
            catch (Exception exception)
            {
                ContractsBootstrap.Log?.LogError(
                    $"[MoonContracts.PestControl] Network trap spawn threw: {exception}");
            }

            if (trap == null)
            {
                PestControlTrapPlacer.ReleaseReservation(resolved);
                _placement = null;
                return false;
            }

            _activeTrap = trap;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] Contract trap ready source='{resolved.PlacementSource}' " +
                $"center={resolved.Center} readiness='{resolved.ReadinessStatus}' " +
                $"risk={(risk == '\0' ? '-' : risk)} capturesRequired={trap.CapturesRequired}.");
            return true;
        }

        /// <summary>
        /// #716 (WP-F F4). This is a supported outcome, not a fault. The placement resolver can
        /// only run once the ship has landed and the interior exists, and the contract card is
        /// revealed on that same landing, so "this moon has no site the rig fits on" is knowable
        /// only after the reveal - there is no earlier point in the flow to decide it.
        ///
        /// So it logs as a Warning that says what happened and what replaced it, instead of the
        /// Error that read as a crash in every log. The card does not need any help here:
        /// <c>DisableCurrentContractForRound</c> re-runs the reveal, and
        /// <c>ContractHUDManager.RenderLivePanel</c>'s semantic signature leads with the contract
        /// type, so the swap to Salvage is a semantic change and the card retypes cleanly.
        /// </summary>
        private static void DisableUnsupportedRound(string reason)
        {
            _spawnAttempted = true;
            bool fallbackApplied = MoonContractState.DisableCurrentContractForRound(
                MoonContractType.PestControl,
                reason);
            if (fallbackApplied)
                HUDManager.Instance?.DisplayTip("Pest Control unavailable", "Could not run Pest Control on this moon. Switched to Salvage.", true);
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.PestControl] PEST_TRAP_FAILURE this moon cannot host the containment rig " +
                $"(reason='{reason}'); the directive is withdrawn and fallback=Salvage applied={fallbackApplied}.");
        }

        private static bool IsRuntimeActive()
        {
            StartOfRound start = StartOfRound.Instance;
            return start != null
                   && MoonContractState.GetCurrentContract() == MoonContractType.PestControl
                   && start.shipHasLanded
                   && !start.inShipPhase
                   && !start.shipIsLeaving;
        }

        internal static bool IsServerRuntime()
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && manager.IsServer)
                return true;

            RoundManager round = RoundManager.Instance;
            if (round != null && round.IsServer)
                return true;

            return NetRole.IsServerOrHost();
        }
    }
}
