using System;
using System.Collections.Generic;
using System.Linq;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
using Y4NGZCompany.Escalations.Congregation;
namespace Y4NGZCompany.Escalations._Shared
{
    internal static partial class MoonEscalationState
    {
        private static bool _scheduled;
        private static bool _rollFailed;
        private static bool _active;

        private static bool _landingInProgress;
        private static bool _announcementShown;
        private static bool _complete;
        private static float _triggerTime;
        private static float _landingStartTime;
        private static int _cratesTotal;
        private static int _cratesOpened;
        // The landing plan the search sealed, carried to the ship and its touchdown.
        private static BlacksiteLandingPlan _pendingPlan;
        private static Vector3 _pendingOutsideMain;
        private static Vector3 _pendingInsideMain;
        private static Vector3 _pendingInsideFireExit;
        private static Vector3 _pendingOutsideFireExit;
        private static Vector3[] _pendingInteriorClearRoute = Array.Empty<Vector3>();
        private static BlacksiteShipController _blacksiteShip;
        private static BlacksiteRetrievalMissionController _blacksiteMission;
        private static readonly List<BlacksiteSoldierAI> BlacksiteSoldiers = new List<BlacksiteSoldierAI>();
        private static float _nextExtractionCheckTime;
        private static float _blacksitePayloadWaitStartedAt;

        internal static bool HasLivingBlacksiteSoldiers => BlacksiteSoldiers.Exists(s => s != null && !s.isEnemyDead && !s.HasBoardedShip && s.IsSpawned);

        internal static bool IsBlacksiteActive =>
            _active || BlacksiteHardDriveObjectiveService.ActiveMission != null;

        private static void UpdateBlacksiteRetrievalEscalation()
        {
            if (!ContractsBootstrap.BlacksiteRetrievalEnabled.Value && !IsDebugForced(RuntimeEscalationKind.BlacksiteRetrieval))
                return;

            if (_landingInProgress && Time.time - _landingStartTime >= BlacksiteExtractionSequence.ShipLandingTimeoutSeconds)
            {
                using var timing = new MoonContractTimingScope("Blacksite.LandingTimeout");
                AbortBlacksiteLanding("ship landing timed out");
                return;
            }

            if (_landingInProgress || _active)
            {
                // The squad is stowed aboard during the flight and released at the door.
                if (_soldierDeployment != null)
                {
                    long deployStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    BlacksiteHitchScope scope = _landingInProgress ? BlacksiteHitchScope.AircraftInbound : BlacksiteHitchScope.SoldierDeploySlice;
                    bool ok;
                    using (BlacksiteHitchTracer.Scope(scope))
                        ok = DrainSoldierDeployment();
                    RecordRuntimeStep(BlacksiteHitchLedger.Name(scope), deployStart, subStep: true);
                    if (!ok)
                    {
                        using var timing = new MoonContractTimingScope("Blacksite.DeploymentAbort");
                        AbortBlacksiteLanding("native soldier deployment failed mid-slice");
                        return;
                    }
                }

                if (_active)
                {
                    using var timing = new MoonContractTimingScope("Blacksite.Extraction");
                    UpdateBlacksiteExtraction();
                }
                return;
            }

            if (_complete)
                return;

            if (_rollFailed)
                return;

            if (_active)
                return;

            // A Payload raid is scheduled only on a cart that exists; NEW-14d: cap the wait at
            // 30 s so a failed cart spawn does not silently stall escalation scheduling forever.
            if (!_scheduled && BlacksiteRetrievalRules.WaitsForPayloadCart(
                    MoonContractState.GetCurrentContract(), Y4NGZCompany.Contracts.Payload.PayloadContract.CartSpawned))
            {
                if (_blacksitePayloadWaitStartedAt <= 0f)
                    _blacksitePayloadWaitStartedAt = Time.time;
                if (Time.time - _blacksitePayloadWaitStartedAt < 30f)
                    return;

                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts.Blacksite] Payload cart did not spawn within 30s; ending silent Payload wait and proceeding with scheduling.");
            }

            if (!_scheduled)
            {
                using var timing = new MoonContractTimingScope("Blacksite.Schedule");
                ScheduleBlacksiteRetrieval();
            }

            if (_scheduled && Time.time >= _triggerTime)
            {
                using var timing = new MoonContractTimingScope("Blacksite.TryStart");
                TryStartBlacksiteRetrieval();
            }
        }

        internal static void RequestOpenBlacksiteCrate(ShadowRaidCargoCrate crate)
        {
            if (crate == null || crate.Opened)
                return;

            if (IsServer())
            {
                PlayerControllerB opener = GameNetworkManager.Instance?.localPlayerController
                                           ?? StartOfRound.Instance?.localPlayerController;
                crate.OpenFromServer(opener);
                return;
            }

            EnsureNetworkHandlers();
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.CustomMessagingManager == null || !manager.IsClient || !manager.IsListening)
                return;

            using (var writer = new FastBufferWriter(sizeof(ulong), Allocator.Temp))
            {
                ulong id = crate.NetworkId;
                writer.WriteValueSafe(id);
                manager.CustomMessagingManager.SendNamedMessage(MsgCrateOpenRequest, NetworkManager.ServerClientId, writer);
            }
        }

        internal static void NotifyBlacksiteCrateOpened(ShadowRaidCargoCrate crate)
        {
            BlacksiteRetrievalMissionController mission =
                BlacksiteHardDriveObjectiveService.ActiveMission;
            if (mission == null)
                return;

            SendCrateOpened(crate != null ? crate.NetworkId : 0UL);
            if (mission.IsServer)
                BlacksiteHardDriveObjectiveService.UpdateMissionServer(mission);
        }

        private static void ScheduleBlacksiteRetrieval()
        {
            MoonContractType contract = MoonContractState.GetCurrentContract();
            bool debugForced = IsDebugForced(RuntimeEscalationKind.BlacksiteRetrieval);
            if (!BlacksiteRetrievalRules.CanSchedule(
                    contract,
                    CanCurrentLevelReceiveEscalation(debugForced),
                    debugForced || ContractsBootstrap.BlacksiteRetrievalEnabled.Value))
            {
                _rollFailed = true;
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Blacksite] Scheduling rejected for contract {contract}.");
                return;
            }

            bool force = ContractsBootstrap.BlacksiteRetrievalForce.Value;
            float minDelay = ContractsBootstrap.BlacksiteRetrievalMinDelaySeconds.Value;
            float maxDelay = Mathf.Max(minDelay, ContractsBootstrap.BlacksiteRetrievalMaxDelaySeconds.Value);
            float delay = debugForced
                ? DebugForcedDelay(minDelay, maxDelay)
                : force ? 0f : UnityEngine.Random.Range(minDelay, maxDelay);
            _triggerTime = Time.time + delay;
            _scheduled = true;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Blacksite Retrieval scheduled in {Mathf.Max(0f, _triggerTime - Time.time):0}s.");
        }

        private static bool HasBlacksiteFlightAssets()
            => ContractAssetLoader.BlacksiteShipPrefab != null
                && ContractAssetLoader.BlacksiteSoldierPrefab != null && ContractAssetLoader.BlacksiteSoldierEnemyType != null;

        private static bool HasBlacksiteEquipmentAssets()
            => BlacksiteEquipmentAssets.Load<RuntimeAnimatorController>("BlacksiteBatonRuntime") != null
                && BlacksiteEquipmentAssets.Load<Avatar>("BlacksiteBatonAvatar") != null
                && BlacksiteEquipmentAssets.DroppedBaton != null && ContractAssetLoader.BlacksiteCratePrefab != null;

        /// <summary>The landing search is a multi-frame job. <c>_scheduled</c> stays true
        /// while it runs so <c>UpdateBlacksiteRetrievalEscalation</c> keeps re-entering here.
        /// The frame the job resolves only settles the pose; the entrance lookups (step 4), the
        /// interior route (step 5), the ship spawn (step 6), the mission init (step 7) and the
        /// controller init with the deployment (step 8) then take one frame each (a frame with
        /// contract runtime headroom, deferred at most
        /// <see cref="ContractRuntimeFrameBudget.MaxDeferredFrames"/> frames), and <c>_scheduled</c>
        /// is cleared in the step-8 frame or by an abort. The ship therefore departs for the same
        /// landing site, a few frames later.</summary>
        private static void TryStartBlacksiteRetrieval()
        {
            MoonContractType contract = MoonContractState.GetCurrentContract();
            if (_landingBeginStep == 0)
            {
                using var timing = new MoonContractTimingScope("Blacksite.Start.Preflight");
                if (!BlacksiteRetrievalRules.IsContractEligible(contract))
                {
                    _scheduled = false;
                    _rollFailed = true;
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blacksite] Start rejected for ineligible contract {contract}.");
                    return;
                }

                if (!HasBlacksiteFlightAssets())
                {
                    _scheduled = false;
                    _rollFailed = true;
                    ContractsBootstrap.Log?.LogWarning("[MoonContracts.Blacksite] Missing ship or soldier prefab; escalation skipped.");
                    return;
                }

                if (!HasBlacksiteEquipmentAssets())
                {
                    _scheduled = false; _rollFailed = true;
                    ContractsBootstrap.Log?.LogError("[MoonContracts.Blacksite] Required retrieval equipment is unavailable; install the matching Contracted package.");
                    return;
                }
                _landingBeginStep = 1;
            }

            if (_landingBeginStep < 4)
            {
                using var timing = new MoonContractTimingScope("Blacksite.Start.LandingPlacement");
                if (!AdvanceLandingPlacementJob(out bool placed, out BlacksiteLandingPlan plan))
                    return;

                // The resolving frame only settles the pose; the entrances (step 4), the interior
                // route (step 5) and the ship spawn and mission start (step 6) each run on a later frame.
                using var resolved = BlacksiteHitchTracer.Scope(BlacksiteHitchScope.AircraftInbound);
                // No sealed plan is a pre-flight skip, never a post-flight abort; the job logged why.
                if (!placed)
                {
                    _scheduled = false;
                    _rollFailed = true;
                    return;
                }

                _pendingPlan = plan;
                _landingBeginStep = 4;
                return;
            }

            using var inbound = BlacksiteHitchTracer.Scope(BlacksiteHitchScope.AircraftInbound);
            if (_landingBeginStep == 4)
            {
                // Steps 4-6 each wait for a frame with headroom, before any state changes.
                if (!_landingBeginDeferral.TryRun(ContractRuntimeFrameBudget.Shared, Time.frameCount)) return;
                using var timing = new MoonContractTimingScope("Blacksite.Start.Entrances");
                _pendingOutsideMain = FindOutsideMainEntrancePosition();
                _pendingInsideMain = FindInsideMainEntrancePosition();
                _pendingInsideFireExit = FindInsideFireExitPosition(_pendingInsideMain, out int fireExitId);
                _pendingOutsideFireExit = FindOutsideFireExitPosition(_pendingOutsideMain, _pendingInsideFireExit, fireExitId);
                _landingBeginStep = 5;
                return;
            }

            if (_landingBeginStep == 5)
            {
                if (!_landingBeginDeferral.TryRun(ContractRuntimeFrameBudget.Shared, Time.frameCount)) return;
                using var timing = new MoonContractTimingScope("Blacksite.Start.InteriorRoute");
                _pendingInteriorClearRoute = FindInteriorClearRoute(_pendingInsideMain, _pendingInsideFireExit);
                _landingBeginStep = 6;
                return;
            }

            // Above the _scheduled clear, so a deferred spawn frame re-enters here next frame.
            if (!_landingBeginDeferral.TryRun(ContractRuntimeFrameBudget.Shared, Time.frameCount)) return;
            // The launch is three landing steps on consecutive frames with headroom - step 6
            // the ship spawn, step 7 the mission init, step 8 the controller init and the deployment.
            // _scheduled stays true until step 8, so the job re-enters.
            if (_landingBeginStep == 6)
            {
                using var spawnTiming = new MoonContractTimingScope("Blacksite.Start.Launch.Spawn");
                // The ship enters at the far end of the corridor the search proved over the pose
                // it is sent to, and every later flight is that corridor.
                Vector3 approachPosition = BlacksiteFlightCorridor.Entry(_pendingPlan.Origin, _pendingPlan.Rotation, _pendingPlan.Access.Altitude);
                GameObject ship = SpawnBlacksiteShip(approachPosition, _pendingPlan.Rotation);
                var spawnedController = ship != null ? ship.GetComponent<BlacksiteShipController>() : null;
                var spawnedMission = ship != null
                    ? ship.GetComponent<BlacksiteRetrievalMissionController>()
                    : null;
                if (spawnedController == null || spawnedMission == null)
                {
                    _scheduled = false;
                    RegisterSpawnedObject(ship);
                    AbortBlacksiteLanding("ship prefab lacks a required controller");
                    return;
                }

                _launchShip = spawnedController;
                _launchMission = spawnedMission;
                _landingBeginStep = 7;
                return;
            }

            BlacksiteShipController controller = _launchShip;
            BlacksiteRetrievalMissionController mission = _launchMission;
            if (controller == null || mission == null || !controller.IsSpawned)
            {
                _scheduled = false;
                AbortBlacksiteLanding("the launched ship despawned before it was initialized");
                return;
            }

            if (_landingBeginStep == 7)
            {
                _blacksiteMission = mission;
                using (new MoonContractTimingScope("Blacksite.Start.MissionInitialize"))
                {
                    if (!mission.InitializeServer(contract))
                    {
                        _scheduled = false;
                        AbortBlacksiteLanding("mission context initialization failed");
                        return;
                    }
                }
                _landingBeginStep = 8;
                return;
            }

            using var launchTiming = new MoonContractTimingScope("Blacksite.Start.Launch");
            _scheduled = false;
            _landingBeginStep = 0;
            _launchShip = null;
            _launchMission = null;
            _landingInProgress = true;
            _landingStartTime = Time.time;
            _active = false;
            _complete = false;
            _announcementShown = true;
            _blacksiteShip = controller;
            using (new MoonContractTimingScope("Blacksite.Start.ShipInitialize"))
                controller.InitializeServer(_pendingPlan.Origin, _pendingPlan.Rotation, 22f, _pendingPlan, _landingFootToDeck);
            // Stowed aboard in flight from the next frame on; the landed notification releases it.
            BlacksiteSoldiers.Clear();
            _soldierDeployment = new SoldierDeployment
            {
                OutsideMain = _pendingOutsideMain,
                InsideMain = _pendingInsideMain,
                InsideFireExit = _pendingInsideFireExit,
                OutsideFireExit = _pendingOutsideFireExit,
                InteriorClearRoute = _pendingInteriorClearRoute,
                SoldierCount = Mathf.Clamp(ContractsBootstrap.BlacksiteRetrievalSoldierCount.Value, 1, BlacksiteExtractionSequence.MaxSquadMembers),
                EnqueuedFrame = Time.frameCount,
            };
            SendStateToAll();
            // Blacksite arrival is presented by the contract strip, with contract-owned audio.
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Blacksite Retrieval aircraft inbound. Landing={_pendingPlan.Origin}, access=drop{_pendingPlan.Access.DropHeight:0.00}m ladder={_pendingPlan.Access.LadderSide} footToDeck={_landingFootToDeck:0.00}, outsideMain={_pendingOutsideMain}, insideMain={_pendingInsideMain}, insideFire={_pendingInsideFireExit}, outsideFire={_pendingOutsideFireExit}.");
        }

        internal static void NotifyBlacksiteShipLanded(BlacksiteShipController ship, Vector3 landingPosition, Quaternion landingRotation)
        {
            if (!IsServer() || !_landingInProgress || _active || _complete)
                return;
            using var landed = BlacksiteHitchTracer.Scope(BlacksiteHitchScope.ShipLanded);

            if (HorizontalDistance(landingPosition, _pendingPlan.Origin) > 24f)
            {
                landingPosition = _pendingPlan.Origin;
                landingRotation = _pendingPlan.Rotation;
            }

            // Touchdown publishes the sealed plan; it never re-judges the landing.
            ship.SealAccessServer(_pendingOutsideMain, Mathf.Clamp(ContractsBootstrap.BlacksiteRetrievalSoldierCount.Value, 1, BlacksiteExtractionSequence.MaxSquadMembers));
            _blacksiteMission?.MarkDeployingServer();
            // This frame only turns the stowed squad over to its release; an incomplete stow
            // is a failed deployment. The route and the releases run on later frames.
            SoldierDeployment deployment = _soldierDeployment;
            if (deployment == null || deployment.Stowed.Count != deployment.SoldierCount)
            {
                AbortBlacksiteLanding($"native soldier deployment failed: {deployment?.Stowed.Count ?? 0}/{deployment?.SoldierCount ?? 0} stowed at touchdown");
                return;
            }
            deployment.LandingPosition = landingPosition;
            deployment.LandingRotation = landingRotation;
            deployment.BeginRelease(Time.frameCount);
            _landingInProgress = false;
            _active = true;
            _complete = false;
            SendStateToAll();
            // Deployment is a contract-strip status update, without a vanilla notification cue.
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Blacksite Retrieval active at {landingPosition}.");
        }

        private static void AbortBlacksiteLanding(string reason)
        {
            ResetSoldierDeployment();
            ResetLandingPlacementJob();
            _landingInProgress = false;
            _active = false;
            _complete = false;
            _rollFailed = true;
            if (_blacksiteMission != null)
            {
                BlacksiteHardDriveObjectiveService.CleanupMissionServer(
                    _blacksiteMission,
                    "landing abort");
                _blacksiteMission.ResolveServer(BlacksiteRetrievalOutcome.Aborted);
            }
            SendStateToAll();
            DespawnSpawnedObjects();
            _blacksiteMission = null;
            ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Blacksite Retrieval aborted: {reason}.");
        }

        internal static void NotifyBlacksiteShipDeparted(BlacksiteShipController ship)
        {
            if (ship == null || ship != _blacksiteShip)
                return;

            if (_blacksiteMission != null && _blacksiteMission.Outcome == BlacksiteRetrievalOutcome.Pending)
            {
                using (new MoonContractTimingScope("Blacksite.Ship.Departure.ConfirmDeparture"))
                    _blacksiteMission.Objectives.ConfirmDepartureServer();
            }
            // This is where the squad leaves the world - the transport has actually completed its
            // departure, and the men it carried go with it. They are visible passengers for the whole
            // climb; despawning them on the first frame of it would break the witness's custody.
            // The witness himself is not here: ConfirmDepartureServer above turns his Loaded
            // record into Extracted and despawns him on the contract's own terminal.
            // Each sub-step is timed, so the departure frame's owner is named.
            using (new MoonContractTimingScope("Blacksite.Ship.Departure.DespawnPassengers"))
                DespawnBlacksitePassengers();
            using (new MoonContractTimingScope("Blacksite.Ship.Departure.DespawnShip"))
                TryDespawnObject(ship.gameObject);
            _blacksiteShip = null;
            _blacksiteMission = null;
            _active = false;
            _complete = true;
            using (new MoonContractTimingScope("Blacksite.Ship.Departure.SendState"))
                SendStateToAll();
            ContractsBootstrap.Log?.LogInfo("[MoonContracts.Blacksite] Blacksite Retrieval ship despawned after departure.");
        }

        /// <summary>
        /// Every member the transport carried home, retired with it. A member
        /// who was left on the moon is untouched: he is a survivor and stays contestable.
        /// </summary>
        private static void DespawnBlacksitePassengers()
        {
            for (int i = BlacksiteSoldiers.Count - 1; i >= 0; i--)
            {
                BlacksiteSoldierAI soldier = BlacksiteSoldiers[i];
                if (soldier == null || soldier.isEnemyDead || !soldier.HasBoardedShip) continue;
                _blacksiteShip?.ReleasePassengerServer(soldier.NetworkObjectId);
                TryDespawnObject(soldier.gameObject);
            }
        }

        /// <summary>
        /// The executor of the one departure authority. The ship decides
        /// (<see cref="BlacksiteShipController.DepartureVerdict"/>, from
        /// <see cref="BlacksiteExtractionSequence.Departure"/>); this lifts off and, on a Stranded
        /// verdict, leaves every living unboarded member behind as a survivor.
        /// </summary>
        private static void UpdateBlacksiteExtraction()
        {
            if (Time.time < _nextExtractionCheckTime)
                return;

            _nextExtractionCheckTime = Time.time + 0.5f;
            PruneBlacksiteSoldiers();
            if (_blacksiteShip == null || _blacksiteMission == null)
                return;
            // The passenger manifest is reconciled before anything else, and
            // on every tick the escalation runs, so a member that boards is riding the hull from
            // the next half second and a member that dies or is put back on the moon stops being
            // a passenger at the same cadence. It is idempotent: the seat is measured once.
            using (new MoonContractTimingScope("Blacksite.Extraction.SeatBoarded"))
                SeatBoardedSoldiers();
            BlacksiteDepartureVerdict verdict = _blacksiteShip.DepartureVerdict;
            if (verdict == BlacksiteDepartureVerdict.Hold)
                return; // not-a-wait: ends on every living member aboard or on every unboarded member stranded (no route, no session)
            // False while the doorway or ladder veto holds (a fold with no clock) and on
            // every tick after the lift-off, which is what makes this arm run once.
            using (new MoonContractTimingScope("Blacksite.Extraction.BeginDeparture"))
            {
                if (!_blacksiteShip.TryBeginDepartureServer(18f))
                    return; // not-a-wait: the lift-off veto holds only on terms that end on their own event, and on a member only until the progress ledger sees him miss
            }
            int living = 0, boarded = 0;
            foreach (var soldier in BlacksiteSoldiers)
            {
                if (soldier == null || soldier.isEnemyDead) continue;
                living++;
                if (soldier.HasBoardedShip) boarded++;
            }
            BlacksiteDiagnostics.Log("Extraction",
                $"ship departing; reason={BlacksiteExtractionSequence.Token(verdict)}, boarded={boarded}/{living}, aboard={_blacksiteShip.PassengerCount}"
                + $", survivors={(BlacksiteDiagnostics.Enabled ? BlacksiteShipController.UnboardedMemberList(BlacksiteSoldiers) : "none")}");
            // NOBODY is despawned here. The squad that boarded rides the hull
            // visibly for the whole eighteen-second climb and is despawned with the transport in
            // NotifyBlacksiteShipDeparted, which is what "completed departure" means. Despawning
            // them on the first frame would make their escort stop existing, and the custody chain
            // would resolve that as escortDead.
            //
            // The detach arm is the Stranded departure's: a transport leaving
            // without a man IS a transport loss for that man, whatever kept him off it.
            using var detachTiming = new MoonContractTimingScope("Blacksite.Extraction.Detach");
            for(int i=BlacksiteSoldiers.Count-1;i>=0;i--)
            {
                var soldier=BlacksiteSoldiers[i];
                if (soldier == null || soldier.isEnemyDead || soldier.HasBoardedShip) continue;
                _blacksiteShip.ReleasePassengerServer(soldier.NetworkObjectId);
                _blacksiteMission.Objectives.DropCarrier(soldier, BlacksiteReleaseCause.HolderLost, "transport departing without carrier");
                soldier.DetachFromTransportServer(_pendingOutsideMain);
            }
            ContractsBootstrap.Log?.LogInfo("[MoonContracts.Blacksite] Independent ship departing; cargo loss resolves at confirmed departure.");
        }

        /// <summary>
        /// Every boarded member is a passenger of the transport, and nobody
        /// else is. <c>HasBoardedShip</c> is <c>isEnemyDead || _boardedShip</c>, so the casualty
        /// term is tested first: a corpse is not cargo.
        /// </summary>
        private static void SeatBoardedSoldiers()
        {
            for (int i = 0; i < BlacksiteSoldiers.Count; i++)
            {
                BlacksiteSoldierAI soldier = BlacksiteSoldiers[i];
                if (soldier == null) continue;
                if (!soldier.isEnemyDead && soldier.HasBoardedShip)
                    _blacksiteShip.SeatPassengerServer(soldier.NetworkObjectId, soldier, soldier.transform.position);
                else
                    _blacksiteShip.ReleasePassengerServer(soldier.NetworkObjectId);
            }
        }

        internal static void CollectActiveBlacksiteSoldiers(List<BlacksiteSoldierAI> buffer)
        {
            if (buffer == null)
                return;

            buffer.Clear();
            PruneBlacksiteSoldiers();
            for (int i = 0; i < BlacksiteSoldiers.Count; i++)
            {
                BlacksiteSoldierAI soldier = BlacksiteSoldiers[i];
                if (soldier != null && !soldier.isEnemyDead && soldier.gameObject != null && soldier.gameObject.activeInHierarchy)
                    buffer.Add(soldier);
            }
        }

        private static void PruneBlacksiteSoldiers()
        {
            for (int i = BlacksiteSoldiers.Count - 1; i >= 0; i--)
            {
                if (BlacksiteSoldiers[i] == null)
                    BlacksiteSoldiers.RemoveAt(i);
            }
        }

        private static GameObject SpawnBlacksiteShip(Vector3 position, Quaternion rotation)
        {
            GameObject obj;
            using (new MoonContractTimingScope("Blacksite.Ship.Instantiate"))
                obj = UnityEngine.Object.Instantiate(ContractAssetLoader.BlacksiteShipPrefab, position, rotation);
            obj.name = "BlacksiteRetrieval_Ship";
            RegisterSpawnedObject(obj);
            using (new MoonContractTimingScope("Blacksite.Ship.NetworkSpawn"))
                SpawnNetworkObject(obj);
            return obj;
        }

        private sealed class SoldierDeployment : BlacksiteDeploySlice
        {
            // Set by the landed notification, which turns the stow into the release.
            internal Vector3 LandingPosition;
            internal Quaternion LandingRotation;
            internal Vector3 OutsideMain;
            internal Vector3 InsideMain;
            internal Vector3 InsideFireExit;
            internal Vector3 OutsideFireExit;
            internal Vector3[] InteriorClearRoute;
            internal HashSet<int> KnownSoldierIds;
            // The door slot the release's preparation frame resolved for PreparedMember.
            internal Vector3 PreparedOffset;
            internal Vector3 PreparedDesiredPosition;
            internal Vector3 PreparedPosition;
            // Stowed members by index, with the moveTowardsDestination the stow suspended.
            internal readonly List<(BlacksiteSoldierAI Soldier, bool MoveTowardsDestination)> Stowed =
                new List<(BlacksiteSoldierAI, bool)>();
            // The body PrepareDormantSoldier instantiated inactive for DormantMember on its
            // preparation frame; the stow places, activates and spawns it. ResetSoldierDeployment
            // destroys one no stow took (it was never spawned).
            internal GameObject DormantSoldier;
            internal int DormantMember = -1;

            protected override void ConfigureSquad() => _blacksiteMission.ConfigureSquadServer(
                LandingPosition, OutsideMain, InsideMain, InsideFireExit, OutsideFireExit, SoldierCount);
            protected override bool Stow(int member) => StowSoldier(RoundManager.Instance, this, member);
            protected override bool Release(int member) => ReleaseStowedSoldier(this, member);
            // The stow's one known-soldier scan, and every release's slot probe, own a frame.
            // So does every stow's body, instantiated inactive one frame ahead of it.
            protected override bool NeedsPreparation(int member, bool releasing) => true;
            protected override bool Prepare(int member, bool releasing) => PrepareSoldier(this, member, releasing);
            protected override void PublishInfiltrating() => _blacksiteMission.MarkInfiltratingServer();
        }

        private static SoldierDeployment _soldierDeployment;

        /// <summary>
        /// Is the squad still being handed out by the deploy slice? From the ship's
        /// spawn (the stow) to the last member released at the door the roster is incomplete, and no
        /// rule may read a casualty out of it. The drain's own state, NOT a count:
        /// <see cref="ResetSoldierDeployment"/> clears it on completion, on a member failing
        /// mid-slice and on an abort, so it can never stick pending.
        /// </summary>
        internal static bool BlacksiteSoldierDeploymentPending => _soldierDeployment != null;

        private static void ResetSoldierDeployment()
        {
            DiscardDormantSoldier(_soldierDeployment);
            _soldierDeployment = null;
        }

        /// <summary>
        /// Host, member <paramref name="member"/>'s preparation frame while stowing. The
        /// soldier prefab is instantiated inactive at its deck seat (the Congregation's dormant
        /// Seraphim helper) and its live-object-free runtime components are built, so the stow frame
        /// only places, activates and spawns it. Any failure leaves no body and the stow falls back
        /// to RoundManager.SpawnEnemyGameObject.
        /// </summary>
        private static void PrepareDormantSoldier(SoldierDeployment deployment, int member)
        {
            DiscardDormantSoldier(deployment);
            EnemyType type = ContractAssetLoader.BlacksiteSoldierEnemyType;
            BlacksiteShipController ship = _blacksiteShip;
            if (type == null || type.enemyPrefab == null || ship == null)
                return;

            try
            {
                deployment.DormantSoldier = SeraphimEnemyAI.InstantiateInactive(
                    type.enemyPrefab,
                    ship.transform.TransformPoint(DeckSlotLocal(member, hovering: false)),
                    Quaternion.Euler(0f, ship.transform.eulerAngles.y, 0f));
                deployment.DormantMember = member;
                BlacksiteSoldierAI ai = deployment.DormantSoldier.GetComponent<BlacksiteSoldierAI>();
                if (ai == null)
                    ai = deployment.DormantSoldier.GetComponentInChildren<BlacksiteSoldierAI>(true);
                if (ai != null)
                    ai.PrepareDormantServer();
            }
            catch (Exception e)
            {
                DiscardDormantSoldier(deployment);
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Soldier {member} could not be prepared ahead of its stow; it stows through RoundManager.SpawnEnemyGameObject: {e.Message}");
            }
        }

        /// <summary>The prepared body for <paramref name="member"/>, handed over once; any other is discarded.</summary>
        private static GameObject TakeDormantSoldier(SoldierDeployment deployment, int member)
        {
            if (deployment.DormantMember != member)
            {
                DiscardDormantSoldier(deployment);
                return null;
            }

            GameObject body = deployment.DormantSoldier;
            deployment.DormantSoldier = null;
            deployment.DormantMember = -1;
            return body;
        }

        private static void DiscardDormantSoldier(SoldierDeployment deployment)
        {
            if (deployment == null)
                return;
            if (deployment.DormantSoldier != null)
                UnityEngine.Object.Destroy(deployment.DormantSoldier);
            deployment.DormantSoldier = null;
            deployment.DormantMember = -1;
        }

        /// <summary>
        /// RoundManager.SpawnEnemyGameObject's own three statements for an enemy type -
        /// place, spawn with the scene, join SpawnedEnemies - on a body prepared a frame ahead.
        /// </summary>
        private static NetworkObjectReference SpawnDormantSoldier(RoundManager round, GameObject body, Vector3 position, float yaw)
        {
            body.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, yaw, 0f));
            body.SetActive(true);
            NetworkObject networkObject = body.GetComponentInChildren<NetworkObject>();
            networkObject.Spawn(destroyWithScene: true);
            round.SpawnedEnemies.Add(body.GetComponent<EnemyAI>());
            return networkObject;
        }

        /// <summary>One frame of the deployment under <see cref="BlacksiteDeploySlice"/>: one member
        /// is stowed per frame while the ship is inbound; once it is active, the squad's route, then
        /// one release per frame. Returns false when a member failed and the deployment must be
        /// aborted, or when the finished deployment is short of its squad.</summary>
        private static bool DrainSoldierDeployment()
        {
            SoldierDeployment deployment = _soldierDeployment;
            if (deployment == null)
                return true;

            if (RoundManager.Instance == null || _blacksiteMission == null)
            {
                ResetSoldierDeployment();
                return false;
            }

            switch (deployment.Drain(Time.frameCount, _active, ContractRuntimeFrameBudget.Shared))
            {
                case BlacksiteDeployResult.Failed:
                    ResetSoldierDeployment();
                    return false;
                case BlacksiteDeployResult.Complete:
                    bool complete = BlacksiteSoldiers.Count == deployment.SoldierCount;
                    ResetSoldierDeployment();
                    return complete;
                default:
                    return true;
            }
        }

        // Member i is spawned in the air on its ground-row deck slot, inside the closed hull in
        // every mode, and seated there, so the hull carries it on every peer. Its brain starts at the door.
        private static bool StowSoldier(RoundManager round, SoldierDeployment deployment, int i)
        {
            BlacksiteShipController ship = _blacksiteShip;
            if (ship == null || !ship.IsSpawned)
                return false;

            // One known-soldier scan per deployment, kept current with each new instance id.
            // The preparation frame takes it; this is the fallback.
            HashSet<int> soldiersBeforeSpawn = deployment.KnownSoldierIds ??= CaptureBlacksiteSoldierInstanceIds();
            Vector3 seat = ship.transform.TransformPoint(DeckSlotLocal(i, hovering: false));
            NetworkObjectReference spawnedReference;
            long spawnStart = System.Diagnostics.Stopwatch.GetTimestamp();
            GameObject dormant = TakeDormantSoldier(deployment, i);
            try
            {
                // Vanilla owns instantiation and NetworkObject.Spawn inside this one call;
                // a body prepared on the member's preparation frame is only placed and spawned.
                using var timing = new MoonContractTimingScope("StowSoldier.Instantiate");
                // The slow-pass line names the path taken (the step arrays hold only times).
                using var pathTiming = new MoonContractTimingScope(
                    dormant != null ? "StowSoldier.Spawn.Prepared" : "StowSoldier.Spawn.Fallback");
                spawnedReference = dormant != null
                    ? SpawnDormantSoldier(round, dormant, seat, ship.transform.eulerAngles.y)
                    : round.SpawnEnemyGameObject(
                        seat,
                        ship.transform.eulerAngles.y,
                        -1,
                        ContractAssetLoader.BlacksiteSoldierEnemyType);
            }
            catch (Exception e)
            {
                if (dormant != null && !dormant.activeSelf)
                    UnityEngine.Object.Destroy(dormant);
                CleanupNewBlacksiteSoldiers(round, soldiersBeforeSpawn, $"spawn {i} exception");
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] RoundManager soldier spawn {i} failed: {e.Message}");
                return false;
            }
            RecordRuntimeStep("StowSoldier.Spawn", spawnStart, subStep: true);
            using var stowTiming = new MoonContractTimingScope("StowSoldier.Stow");

            if (!spawnedReference.TryGet(out NetworkObject networkObject) || networkObject == null)
            {
                CleanupNewBlacksiteSoldiers(round, soldiersBeforeSpawn, $"spawn {i} returned no NetworkObject");
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] RoundManager soldier spawn {i} returned no NetworkObject.");
                return false;
            }

            GameObject obj = networkObject.gameObject;
            // The role is not known before the squad is configured; the spawn state renames it at the door.
            obj.name = $"BlacksiteRetrieval_Soldier_{i + 1}";
            RegisterSpawnedObject(obj);
            var ai = obj.GetComponent<BlacksiteSoldierAI>()
                ?? obj.GetComponentInChildren<BlacksiteSoldierAI>(true);
            if (ai == null)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Native soldier prefab '{obj.name}' has no BlacksiteSoldierAI.");
                return false;
            }

            int roundOwnershipCount = 0;
            for (int owner = 0; owner < round.SpawnedEnemies.Count; owner++)
                if (round.SpawnedEnemies[owner] == ai)
                    roundOwnershipCount++;
            if (roundOwnershipCount != 1)
            {
                ContractsBootstrap.Log?.LogError($"[MoonContracts.Blacksite] Soldier {i} has invalid RoundManager ownership count {roundOwnershipCount}; aborting deployment.");
                return false;
            }

            // Vanilla EnemyAI.Update enables the owner's agent every frame and its AI interval steers
            // toward `destination`: nothing may steer in flight, and the hold leaves the body to the seat.
            deployment.Stowed.Add((ai, ai.moveTowardsDestination));
            ai.moveTowardsDestination = false;
            ai.Navigator.SetPassengerHold(true);
            ship.SeatPassengerServer(ai.NetworkObjectId, ai, seat);
            soldiersBeforeSpawn.Add(ai.GetInstanceID());
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Stowed native soldier {i + 1}/{deployment.SoldierCount} aboard the inbound aircraft, seat={seat}.");
            return true;
        }

        // A member's heavy half, in its own frame before the member's. The stow takes the
        // deployment's one known-soldier scan; a release resolves its
        // door slot, so the release frame only unseats, places, binds and initialises. Members from i
        // on are seated aboard in both frames; only the released members' positions are older.
        private static bool PrepareSoldier(SoldierDeployment deployment, int i, bool releasing)
        {
            long prepareStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!releasing)
            {
                if (deployment.KnownSoldierIds == null)
                {
                    deployment.KnownSoldierIds = CaptureBlacksiteSoldierInstanceIds();
                    RecordRuntimeStep("DeployPrepare.Capture", prepareStart, subStep: true);
                }
                long dormantStart = System.Diagnostics.Stopwatch.GetTimestamp();
                PrepareDormantSoldier(deployment, i);
                RecordRuntimeStep("DeployPrepare.Dormant", dormantStart, subStep: true);
                return true;
            }

            BlacksiteSoldierAI ai = deployment.Stowed[i].Soldier;
            if (ai == null || ai.isEnemyDead || _blacksiteShip == null)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Stowed soldier {i} is gone or dead at the door; deployment aborted.");
                return false;
            }

            Vector3 offset = GetSoldierDeploymentOffset(deployment, i);
            Vector3 desiredPosition = deployment.LandingPosition + offset;
            bool resolved = TryResolveDeploymentPosition(desiredPosition, i, out var position);
            RecordRuntimeStep("DeployPrepare.Resolve", prepareStart, subStep: true);
            if (!resolved) return false;
            deployment.PreparedOffset = offset;
            deployment.PreparedDesiredPosition = desiredPosition;
            deployment.PreparedPosition = position;
            return true;
        }

        // Member i leaves its seat at the door, is placed and bound on its validated slot
        // (before the hold hands the body back, so the navigator has nothing to rebind), then initialised.
        private static bool ReleaseStowedSoldier(SoldierDeployment deployment, int i)
        {
            using var timing = new MoonContractTimingScope("ReleaseSoldier");
            Vector3 landingPosition = deployment.LandingPosition;
            (BlacksiteSoldierAI ai, bool moveTowardsDestination) = deployment.Stowed[i];
            if (ai == null || ai.isEnemyDead || _blacksiteShip == null)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Stowed soldier {i} is gone or dead at the door; deployment aborted.");
                return false;
            }

            _blacksiteShip.ReleasePassengerServer(ai.NetworkObjectId);
            ai.moveTowardsDestination = moveTowardsDestination;
            Vector3 offset, desiredPosition, position;
            // The slot this release's preparation frame resolved (BeginRelease cleared the
            // stow's PreparedMember); resolved here only if no preparation ran for this member.
            if (deployment.PreparedMember == i)
            {
                offset = deployment.PreparedOffset;
                desiredPosition = deployment.PreparedDesiredPosition;
                position = deployment.PreparedPosition;
            }
            else
            {
                offset = GetSoldierDeploymentOffset(deployment, i);
                desiredPosition = landingPosition + offset;
                if (!TryResolveDeploymentPosition(desiredPosition, i, out position)) return false;
            }
            Vector3 look = (deployment.OutsideMain - position).WithY(0f);
            if (look.sqrMagnitude < 0.01f)
                look = Vector3.forward;
            ai.transform.SetPositionAndRotation(position, Quaternion.LookRotation(look.normalized, Vector3.up));

            long bindStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var spawnAgent = ai.GetComponent<UnityEngine.AI.NavMeshAgent>() ?? ai.GetComponentInChildren<UnityEngine.AI.NavMeshAgent>(true);
            bool bound = BlacksiteShipNavigation.TryBindDeploymentAgent(spawnAgent, position, StartOfRound.Instance.collidersAndRoomMaskAndDefault);
            RecordRuntimeStep("ReleaseSoldier.Bind", bindStart, subStep: true);
            if (!bound)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Soldier {i} could not bind to its validated deck slot; refusing a ground-under-ship release.");
                return false;
            }
            ai.Navigator.SetPassengerHold(false);

            long initializeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            bool initialized = ai.InitializeServer(
                    _blacksiteMission,
                    landingPosition,
                    deployment.OutsideMain,
                    deployment.InsideMain,
                    deployment.OutsideFireExit,
                    i,
                    i,
                    offset,
                    deployment.InteriorClearRoute);
            RecordRuntimeStep("ReleaseSoldier.InitializeServer", initializeStart, subStep: true);
            if (!initialized)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Native soldier {i} rejected replicated mission initialization.");
                return false;
            }

            BlacksiteSoldiers.Add(ai);
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Released native {ai.TacticalRole} {i + 1}/{deployment.SoldierCount} member={ai.MemberIndex}, squad={ai.SquadId}, formation={ai.FormationSlot}, seed={ai.AnimationSeed}, health={ai.ReplicatedHealth}, position={position}, desired={desiredPosition}, ship={landingPosition}, outsideMain={deployment.OutsideMain}, insideMain={deployment.InsideMain}.");
            return true;
        }

        private static HashSet<int> CaptureBlacksiteSoldierInstanceIds()
        {
            using var timing = new MoonContractTimingScope("Blacksite.SoldierInstanceSweep");
            // This is the call LethalPerformance names in "BlacksiteSoldierAI search called with
            // inactive objects". LethalPerformance names the SEARCHED type, and these two methods are the
            // only FindObjectsOfType<BlacksiteSoldierAI> in the repo. Excluding inactive objects is
            // sound here: the only soldier that is ever deactivated is one CleanupNewBlacksiteSoldiers
            // below has already removed from BlacksiteSoldiers, SpawnedObjects and SpawnedEnemies and
            // handed to Destroy, so leaving it out of the "known before this deployment" set only
            // means a later cleanup may destroy it a second time, which is a no-op.
            BlacksiteSoldierAI[] soldiers = UnityEngine.Object.FindObjectsByType<BlacksiteSoldierAI>(
                FindObjectsInactive.Exclude,
                FindObjectsSortMode.None);
            var instanceIds = new HashSet<int>();
            for (int i = 0; i < soldiers.Length; i++)
            {
                if (soldiers[i] != null)
                    instanceIds.Add(soldiers[i].GetInstanceID());
            }
            return instanceIds;
        }

        private static void CleanupNewBlacksiteSoldiers(
            RoundManager round,
            HashSet<int> soldiersBeforeSpawn,
            string context)
        {
            // Same search, same reason as CaptureBlacksiteSoldierInstanceIds. Nothing
            // deactivates a soldier between SpawnEnemyGameObject and this cleanup except this method,
            // so a newly spawned soldier is always active when the sweep runs.
            BlacksiteSoldierAI[] soldiers = UnityEngine.Object.FindObjectsByType<BlacksiteSoldierAI>(
                FindObjectsInactive.Exclude,
                FindObjectsSortMode.None);
            int cleaned = 0;

            for (int i = 0; i < soldiers.Length; i++)
            {
                BlacksiteSoldierAI soldier = soldiers[i];
                if (soldier == null
                    || (soldiersBeforeSpawn != null
                        && soldiersBeforeSpawn.Contains(soldier.GetInstanceID())))
                {
                    continue;
                }

                GameObject obj = soldier.gameObject;
                NetworkObject networkObject = obj.GetComponent<NetworkObject>()
                    ?? obj.GetComponentInChildren<NetworkObject>(includeInactive: true);

                BlacksiteSoldiers.Remove(soldier);
                SpawnedObjects.Remove(obj);
                round?.SpawnedEnemies?.Remove(soldier);

                try
                {
                    if (networkObject != null && networkObject.IsSpawned && IsServer())
                        networkObject.Despawn(destroy: true);
                    else
                    {
                        obj.SetActive(false);
                        UnityEngine.Object.Destroy(obj);
                    }
                }
                catch (Exception exception)
                {
                    obj.SetActive(false);
                    UnityEngine.Object.Destroy(obj);
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blacksite] Fallback cleanup for incomplete soldier after {context}: {exception.Message}");
                }

                cleaned++;
            }

            if (cleaned > 0)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Blacksite] Cleaned {cleaned} incomplete soldier object(s) after {context}.");
            }
        }

        private static bool TryResolveDeploymentPosition(Vector3 desiredPosition, int index, out Vector3 position)
        {
            position = Vector3.zero;
            int mask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
            var occupied = BlacksiteSoldiers.Where(s => s != null && !s.isEnemyDead).Select(s => s.transform.position).ToArray();
            var ship = _blacksiteShip; if (ship == null) return false;
            if (BlacksiteShipNavigation.TryDeploymentSlot(ship.transform, ContractAssetLoader.BlacksiteSoldierPrefab.transform,
                desiredPosition, ship.ApproachPosition, occupied, mask, out position)) return true;
            ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] No collision-clear deployment slot with a route to the door for member {index}; deployment aborted.");
            return false;
        }

        private static Vector3 GetSoldierDeploymentOffset(SoldierDeployment deployment, int index)
        {
            return deployment.LandingRotation * DeckSlotLocal(index, _blacksiteShip != null && _blacksiteShip.IsHovering);
        }

        // The vanilla hull occupies the old ship's rear deployment ring. Deploy inside its cleared aisle
        // so every member reaches the exterior through the actual ship door. The ground row
        // is every mode's stow seat, behind the door plane.
        private static Vector3 DeckSlotLocal(int index, bool hovering)
            => new Vector3((index%2==0?-.65f:.65f),.1f,(hovering ? 10.6f : 5.3f)-(index/2)*1.15f);

        // Sliced physical landing search; also exercised directly by the extracted-moon checks.
        // The next begin step, one per frame until the search exists: 0 no job, 1 scene
        // sweeps (ladders, entrance, nodes), 2 entrance approach, 3 crew-ship datum and the search.
        // 4-6 follow the resolved job in TryStartBlacksiteRetrieval (entrances, interior
        // route, ship spawn); the job itself is gone by then.
        private static int _landingBeginStep;
        // Steps 4-8's wait for a frame with contract runtime headroom; reset with the step.
        private static readonly ContractFrameDeferral _landingBeginDeferral = new ContractFrameDeferral();
        // The hull step 6 spawned, initialized by steps 7 and 8; reset with the step.
        private static BlacksiteShipController _launchShip;
        private static BlacksiteRetrievalMissionController _launchMission;
        private static Vector3 _landingShip, _landingMain;
        // The job's one entrance approach, resolved once before the search exists and
        // handed to it, so no pose, node or phase re-derives the door. It lives exactly as long as the job.
        private static BlacksiteEntranceApproach _landingApproach;
        private static float _landingFootToDeck;
        // The job's landing search, behind the per-moon placement cache (a probe, then the full search).
        private static BlacksiteLandingPlacementJob _landingJob;
        private static float _landingSearchStarted, _landingSearchReportAt;
        // The job's scene sweep (step 1), read by the entrance approach (step 2) and the search (step 3).
        private static Vector3[] _landingNodes = Array.Empty<Vector3>();
        private static int _landingMask = ~0;
        // The host's one landing placement cache, created on first use and never reset with the round. A
        // store made while the ship bundle's hash is still pending is not kept: its Lookup answers Disabled
        // (bundle-hash-unavailable) without I/O, and a later job makes the store again.
        private static BlacksiteLandingPlacementCache _landingPlacementCache;
        private static BlacksiteLandingPlacementCache LandingPlacementCache()
        {
            if (_landingPlacementCache != null) return _landingPlacementCache;
            var header = new BlacksiteLandingCacheHeader(Plugin.Version, ContractAssetLoader.BlacksiteShipBundleSha256, BlacksiteLandingSearch.LandingPolicyVersion);
            var cache = new BlacksiteLandingPlacementCache(System.IO.Path.Combine(BepInEx.Paths.ConfigPath, Plugin.Guid + ".blacksite-landings.json"),
                header, message => ContractsBootstrap.Log?.LogWarning(message));
            if (!string.IsNullOrEmpty(header.ShipBundleHash)) _landingPlacementCache = cache;
            return cache;
        }
        private static void ResetLandingPlacementJob()
        {
            if (_landingJob != null && !_landingJob.Complete)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Landing search cancelled by round/escalation reset after {Time.realtimeSinceStartup - _landingSearchStarted:0.0}s: {_landingJob.Current.Progress}, {_landingJob.Current.Summary}.");
            _landingBeginStep = 0;
            _landingBeginDeferral.Reset();
            _launchShip = null;
            _launchMission = null;
            // A search ended mid deck proof (cancelled here, or by the bound, whose job completes
            // and resets on the same frame) must not leave its bake for the next search's first Deck step.
            BlacksiteShipNavigation.AbandonPendingProof();
            _landingJob = null;
            _landingNodes = Array.Empty<Vector3>();
            _landingApproach = null;
        }

        private static void BeginLandingPlacementStep()
        {
            using var begin = BlacksiteHitchTracer.Scope(BlacksiteHitchScope.BeginLandingJob);
            if (_landingBeginStep == 1)
            {
                using var timing = new MoonContractTimingScope("Blacksite.Landing.Setup");
                ResetLandingPlacementJob();
                BlacksiteWorldLadder.All.Clear();
                using (new MoonContractTimingScope("Blacksite.Landing.InteractTriggerSweep"))
                    foreach (var trigger in UnityEngine.Object.FindObjectsOfType<InteractTrigger>())
                        if (trigger.isLadder && trigger.bottomOfLadderPosition != null && trigger.topOfLadderPosition != null && trigger.ladderPlayerPositionNode != null)
                            BlacksiteWorldLadder.All.Add(new BlacksiteWorldLadder(trigger.bottomOfLadderPosition, trigger.topOfLadderPosition, trigger.ladderPlayerPositionNode, () => trigger == null || trigger.usingLadder));
                _landingSearchStarted = Time.realtimeSinceStartup;
                _landingSearchReportAt = _landingSearchStarted + 10f;
                _landingShip = StartOfRound.Instance?.elevatorTransform != null
                    ? StartOfRound.Instance.elevatorTransform.position
                    : Vector3.zero;
                _landingMain = FindOutsideMainEntrancePosition();
                using var nodesTiming = new MoonContractTimingScope("Blacksite.Landing.OutsideNodes");
                var landingNodes = RoundManager.Instance?.outsideAINodes;
                if (landingNodes == null || landingNodes.Length == 0)
                    landingNodes = GameObject.FindGameObjectsWithTag("OutsideAINode");
                _landingNodes = landingNodes.Where(n => n != null).Select(n => n.transform.position).ToArray();
                _landingMask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
                _landingBeginStep = 2;
                return;
            }
            if (_landingBeginStep == 2)
            {
                using var timing = new MoonContractTimingScope("Blacksite.Landing.Entrance");
                // Every candidate route ends at the same entrance approach, so it is
                // resolved here, once, and a door that has none refuses the whole job before any hull
                // or cable work.
                _landingApproach = BlacksiteLandingGeometry.ResolveEntranceApproach(_landingMain, _landingMask,
                    () => BlacksiteLandingGeometry.OutsideReach(_landingNodes, _landingMain, _landingMask));
                _landingBeginStep = 3;
                return;
            }
            using var createTiming = new MoonContractTimingScope("Blacksite.Landing.CreateSearch");
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Blacksite] Landing search begins: outsideMain={_landingMain}, entranceNav={_landingApproach.Nav}, entranceReachable={_landingApproach.Resolved} ({_landingApproach}), crewShip={_landingShip}, nodes={_landingNodes.Length}.");
            LogCrewShipDatum(_landingMask);
            _landingFootToDeck = BlacksiteLandingGearPolicy.ResolveFootToDeck(_datumDrops[0], _datumDrops[1], _datumDrops[2], out string footNote);
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Landing gear target: footToDeck={_landingFootToDeck:0.00} ({footNote}).");
            int members = Mathf.Clamp(ContractsBootstrap.BlacksiteRetrievalSoldierCount.Value, 1, BlacksiteExtractionSequence.MaxSquadMembers);
            // A moon's cached landing is keyed by its level, the squad size and the crew-ship datum.
            SelectableLevel level = StartOfRound.Instance != null ? StartOfRound.Instance.currentLevel : null;
            BlacksiteLandingCacheKey? cacheKey = level != null
                ? new BlacksiteLandingCacheKey(level.sceneName, level.levelID, members, _landingShip, _landingFootToDeck)
                : (BlacksiteLandingCacheKey?)null;
            _landingJob = new BlacksiteLandingPlacementJob(_landingApproach, _landingShip,
                _landingNodes, _landingMask,
                _landingFootToDeck, members, cacheKey, LandingPlacementCache(),
                ContractsBootstrap.BlacksiteLandingPlacementCacheEnabled.Value, line => ContractsBootstrap.Log?.LogInfo(line));
        }

        private static readonly RaycastHit[] DatumHits = new RaycastHit[16];
        private static readonly float[] _datumDrops = { float.NaN, float.NaN, float.NaN };
        /// <summary>Measures how far the crew ship's deck floats above the moon terrain (three
        /// rays, ship-local x -2, 0, +2) so the landing-gear target is measured, not guessed. NaN
        /// where a ray finds no moon ground.</summary>
        private static bool TryMeasureCrewShipDatum(int mask, out float a, out float b, out float c, out string deckName)
        {
            a = b = c = float.NaN; deckName = "none";
            Transform deck = StartOfRound.Instance != null ? StartOfRound.Instance.elevatorTransform : null;
            if (deck == null) return false;
            Transform hull = CrewHull(deck); deckName = deck.name;
            a = TerrainBelow(deck.position + deck.right * -2f, hull, mask);
            b = TerrainBelow(deck.position, hull, mask);
            c = TerrainBelow(deck.position + deck.right * 2f, hull, mask);
            return true;
        }
        // Exclude the crew ship's own floor and belly colliders: only moon terrain is the datum.
        private static Transform CrewHull(Transform deck)
        {
            Transform hull = deck;
            for (Transform node = deck; node != null; node = node.parent)
                if (node.name.StartsWith("HangarShip", StringComparison.Ordinal)) hull = node;
            return hull;
        }
        /// <summary>One-shot per landing search: the datum plus how far the crew hull hangs below
        /// its deck (renderer sweep), and the deck transform's name so a log proves which node
        /// the datum was taken from.</summary>
        private static void LogCrewShipDatum(int mask)
        {
            _datumDrops[0] = _datumDrops[1] = _datumDrops[2] = float.NaN;
            if (!TryMeasureCrewShipDatum(mask, out _datumDrops[0], out _datumDrops[1], out _datumDrops[2], out string deckName)) return;
            Transform deck = StartOfRound.Instance.elevatorTransform; Transform hull = CrewHull(deck);
            string drops = string.Empty;
            for (int i = 0; i < 3; i++) drops += (i > 0 ? ", " : string.Empty) + (float.IsNaN(_datumDrops[i]) ? "none" : _datumDrops[i].ToString("0.00"));
            float lowest = float.PositiveInfinity; string lowestName = "none";
            var renderers = hull.GetComponentsInChildren<Renderer>(true);
            if (renderers != null)
                foreach (var renderer in renderers)
                {
                    if (renderer == null) continue;
                    float bottom = renderer.bounds.min.y;
                    if (bottom < lowest) { lowest = bottom; lowestName = renderer.name; }
                }
            string hullText = float.IsPositiveInfinity(lowest) ? "none" : (lowest - deck.position.y).ToString("0.00") + " m";
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Blacksite] Crew ship datum: deckY={deck.position.y:0.00}, terrainBelowDeck=[{drops}] m, lowestHull={hullText} ({lowestName}), deck={deckName}.");
        }

        private static float TerrainBelow(Vector3 origin, Transform hull, int mask)
        {
            int count = Physics.RaycastNonAlloc(origin + Vector3.up * .5f, Vector3.down, DatumHits, 60f, mask, QueryTriggerInteraction.Ignore);
            float best = float.NaN;
            for (int i = 0; i < count; i++)
            {
                var hit = DatumHits[i];
                if (hit.collider == null || (hull != null && hit.collider.transform.IsChildOf(hull))) continue;
                float drop = origin.y - hit.point.y;
                if (drop < -.01f) continue;
                if (float.IsNaN(best) || drop < best) best = drop;
            }
            return best;
        }

        /// <summary>Returns false while the job still owes work. When it returns true the job is
        /// finished and reset; <paramref name="placed"/> says whether the search sealed a plan.</summary>
        private static bool AdvanceLandingPlacementJob(out bool placed, out BlacksiteLandingPlan plan)
        {
            placed = false; plan = default;
            if (_landingJob == null) { BeginLandingPlacementStep(); return false; }
            // The bound is wall time since the job began. Reaching it ends the search on this
            // frame without another slice, keeping only a plan the search could already seal.
            float searchSeconds = Time.realtimeSinceStartup - _landingSearchStarted;
            if (!_landingJob.Complete && searchSeconds >= ContractsBootstrap.BlacksiteLandingSearchMaxSeconds.Value)
                ConcludeLandingSearchAtBound(searchSeconds);
            else
                using (new MoonContractTimingScope("Blacksite.Landing.Advance"))
                    _landingJob.Advance(ContractsBootstrap.BlacksiteLandingSliceMilliseconds.Value,
                        ContractsBootstrap.BlacksiteLandingOutsideSliceMilliseconds.Value);
            // Read after the advance, which hands a refused probe's job to its full search.
            BlacksiteLandingSearch search = _landingJob.Current;
            if (!_landingJob.Complete)
            {
                if (Time.realtimeSinceStartup >= _landingSearchReportAt)
                {
                    using var timing = new MoonContractTimingScope("Blacksite.Landing.ProgressReport");
                    _landingSearchReportAt = Time.realtimeSinceStartup + 10f;
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Landing search progress after {Time.realtimeSinceStartup - _landingSearchStarted:0.0}s: {search.Progress}.");
                }
                return false;
            }
            using var reportTiming = new MoonContractTimingScope("Blacksite.Landing.Completion");
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Landing placement evaluated {search.Summary}.");
            placed = _landingJob.Found;
            if (placed)
            {
                plan = _landingJob.Plan;
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Landing accepted origin={plan.Origin} yaw={plan.Rotation.eulerAngles.y:0.0} {search.Detail} drop={plan.Access.DropHeight:0.00}m ladder={plan.Access.LadderSide}, walkingRoute={search.RouteMetres:0.0}m (both directions).");
            }
            else
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Blacksite] Could not find a valid ship landing point ({search.FailureReason ?? "no reason recorded"}); escalation skipped.");
            // One line per landing job, whatever the job decided. outcome= and
            // reason= come first; maxSliceMs= is the same number Summary prints and is what the
            // live gate reads its slice measurement from. drop= is the plan's deployment
            // foot and station= the pose the ship holds; both none when no plan was sealed.
            // cache= (hit, miss, stale, disabled) ends it.
            BlacksiteDiagnostics.Log("Landing", BlacksiteLandingSearch.FormatLandingLine(
                placed ? (plan.Hover ? "hover" : "ground") : "none", search.FailureReason,
                Time.realtimeSinceStartup - _landingSearchStarted, search.Slices,
                search.MaxSliceMilliseconds, search.Approaches,
                placed ? plan.Foot : (Vector3?)null, placed ? plan.Origin : (Vector3?)null, search.LipNavGap, _landingJob.CacheOutcome));
            ResetLandingPlacementJob();
            return true;
        }

        /// <summary>The one line a bound search prints; the job then completes the same frame
        /// and prints its usual evaluated / accepted or skipped and [UAT][Landing] lines.</summary>
        private static void ConcludeLandingSearchAtBound(float searchSeconds)
        {
            using var timing = new MoonContractTimingScope("Blacksite.Landing.Bound");
            int foot = _landingJob.ConcludeAtBound();
            BlacksiteLandingSearch search = _landingJob.Current;
            string outcome = search.Found
                ? $"using best candidate (hover foot {foot} in walking order, route {search.RouteMetres:0.0} m both ways, corridor obstructed)"
                : "no plan; escalation skipped";
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.Blacksite] Landing search hit the bound after {_landingJob.TotalSlices} frames / {searchSeconds * 1000f:0} ms; {outcome}.");
        }
    }
}
