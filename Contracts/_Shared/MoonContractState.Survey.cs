using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DunGen;
using HarmonyLib;
using Y4NGZCompany.Facility.Interior.Placement;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.Survey;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Modules.Net;
using Y4NGZCore.Moons;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static List<SurveyTarget> _surveyTargets;
        private static bool _surveyTargetsInitialized;
        // A drop ship has carried, or was asked to carry, the beacons this round.
        private static bool _surveyDropshipCarrying;
        private static bool _surveyDronesDelivered;
        // Set before the in-ship spawn, so it runs at most once a round even when it throws.
        private static bool _surveyShipFallbackSpent;
        // This round's beacons were left in the ship: set by the host's fallback and, on every other
        // peer, by its progression event. The tip shows when it turns true.
        private static bool _surveyBeaconsInShip;
        private static bool _surveyBeaconGrabbed;
        private static bool _surveySpareDelivered;
        private static bool _surveyBeaconsLostShortfall;
        private static float _surveyDeliveredAt;
        private static float _surveyShortfallSince = -1f;
        private static MethodInfo _surveyDropshipLandMethod;
        // The exterior main entrance outside beacons guide to; a destroyed one (scene change) reads null.
        private static Transform _surveyExteriorEntrance;
        private static float _surveyExteriorEntranceRetryAt;

        /// <summary>A failed exterior-entrance lookup waits this long before it scans the scene again.</summary>
        private const float SurveyExteriorEntranceRetrySeconds = 2f;
        private const float SurveyLostBeaconWarmupSeconds = 3f;
        private const float SurveyLostBeaconDebounceSeconds = 2f;
        private const byte SurveyFlagGrabbed = 1 << 0;
        private const byte SurveyFlagSpareDelivered = 1 << 1;
        private const byte SurveyFlagLostShortfall = 1 << 2;

        /// <summary>The most beacons one Survey round spawns.</summary>
        internal const int MaxSurveyDrones = 8;

        internal static int GetSurveyDroneCountForCurrentMoon()
        {
            return Mathf.Clamp(ContractsBootstrap.SurveyBalance.DroneCount(GetCurrentRiskTier()), 1, MaxSurveyDrones);
        }

        private static List<MoonContractObjective> GetSurveyObjectives()
        {
            EnsureSurveyTargets();

            // Beacons are interchangeable. Any beacon plants any open site, so the HUD
            // counts sites rather than naming beacons. The departure line is the shared
            // closing objective appended by GetObjectives, not a Survey row.
            int siteCount = _surveyTargets != null && _surveyTargets.Count > 0
                ? _surveyTargets.Count
                : GetSurveyDroneCountForCurrentMoon();
            int placedCount = _surveyTargets != null ? _surveyTargets.Count(target => target.Placed) : 0;
            bool grabbed = _surveyBeaconGrabbed || placedCount > 0;

            var objectives = new List<MoonContractObjective>();
            if (_surveyBeaconsLostShortfall && placedCount < siteCount)
            {
                objectives.Add(new MoonContractObjective(
                    "SURVEY BEACONS LOST",
                    0, 1, failed: true, kind: MoonContractObjectiveKind.Status, key: "survey.shortfall", lost: true));
            }

            // "Collect": the beacons are supplied equipment, so the verb follows the
            // contract-copy table rather than "Grab".
            objectives.Add(new MoonContractObjective(
                ContractActionText.SurveyDelivery(_surveyBeaconsInShip),
                grabbed ? 1 : 0, 1, key: "survey.collect", wakeOnTextChange: true));
            objectives.Add(new MoonContractObjective("Drop a beacon at each site", placedCount, siteCount, key: "survey.plant"));

            return objectives;
        }

        /// <summary>Every live landed Survey frame, host and clients; the caller gates on the live round.</summary>
        private static void UpdateSurvey()
        {
            EnsureSurveyTargets();
            if (NetworkRole.IsServerOrNotListening())
            {
                TickSurveyDelivery();
                TickSurveyLostBeaconWatchdog();
            }
            else if (_surveyBeaconsInShip)
            {
                SettleShipBeaconsOnClient();
            }
        }

        // Every reader may ask for sites. Only the host advances the search,
        // at most once per frame, after landing. Never deliver against a partial list.
        private const int SurveyTileScanTilesPerPass = 8;
        // Match the walking areas used by InteriorAnchorService.TryProvePlayerRoute.
        internal const int SurveyWalkMask = NavMesh.AllAreas & ~((1 << 2) | (1 << 13) | (1 << 25));
        private static int _surveyScanFrame = -1;
        private static float _surveyScanStartedAt = -1f;
        private static float _surveyRetryAt;
        private static int _surveyEmptyPasses;
        private static List<Tile> _surveyScanSource;
        private static int _surveyScanCursor;
        private static List<SurveyTarget> _surveyCandidates;
        private static bool _surveyRequireRoom;

        private static void ResetSurveyTargetScan()
        {
            _surveyScanFrame = -1;
            _surveyScanStartedAt = -1f;
            _surveyRetryAt = 0f;
            _surveyEmptyPasses = 0;
            _surveyScanSource = null;
            _surveyCandidates = null;
            _surveyScanCursor = 0;
        }

        private static void EnsureSurveyTargets()
        {
            if (_surveyTargetsInitialized || !NetworkRole.IsServerOrNotListening()
                || _surveyScanFrame == Time.frameCount || GetCurrentContract() != MoonContractType.Survey)
                return;
            var start = StartOfRound.Instance;
            if (start == null || !start.shipHasLanded || start.shipIsLeaving || start.inShipPhase)
                return;
            _surveyScanFrame = Time.frameCount;
            if (_surveyScanStartedAt < 0f)
                _surveyScanStartedAt = Time.time;
            int requested = GetSurveyDroneCountForCurrentMoon();
            if (SurveyGuidanceRule.ScanExpired(_surveyEmptyPasses, Time.time - _surveyScanStartedAt))
            {
                FinishSurveyScan(requested);
                return;
            }
            if (Time.time < _surveyRetryAt)
                return;
            var round = RoundManager.Instance;
            if (round == null || !round.dungeonCompletedGenerating) return;
            var dungeon = round.dungeonGenerator?.Generator?.CurrentDungeon;
            if (dungeon?.AllTiles == null || dungeon.AllTiles.Count == 0)
                return;

            if (_surveyScanSource == null)
            {
                _surveyScanCursor = 0;
                _surveyCandidates = new List<SurveyTarget>(requested);
                // Start with an accessible room. Prefer side rooms on the return
                // leg and try any eligible tile on the last pass of a sparse map.
                _surveyRequireRoom = _surveyEmptyPasses < SurveyGuidanceRule.MaxEmptyPasses - 1
                    && InteriorSurvey.HasAnyRoom(dungeon);
                _surveyScanSource = dungeon.AllTiles.Where(tile => tile != null)
                    .OrderBy(InteriorAnchorService.GetTileDepth)
                    .ThenByDescending(InteriorAnchorService.GetTileArea).ToList();
            }

            int end = Mathf.Min(_surveyScanSource.Count, _surveyScanCursor + SurveyTileScanTilesPerPass);
            while (_surveyScanCursor < end && _surveyCandidates.Count < requested)
            {
                var tile = _surveyScanSource[_surveyScanCursor++];
                if (InteriorPlacementService.IsTileExcludedFromPlacement(tile)
                    || InteriorAnchorService.GetTileArea(tile) < 24f
                    || (_surveyRequireRoom && !TileRoomClassifierRuntime.IsRoom(tile, strictShape: true)))
                    continue;

                if (!TrySurveyFloor(tile.Bounds, out var floor))
                    continue;
                float radius = Mathf.Clamp(Mathf.Min(tile.Bounds.size.x, tile.Bounds.size.z) * 0.44f,
                    SurveyGuidanceRule.MinRadius, SurveyGuidanceRule.MaxRadius);
                if (!SeparateSurveySite(_surveyCandidates, floor, radius))
                    continue;
                // Only one full player route proof per frame, including failed
                // probes. Reject enemy links and allow a validated lift landing.
                if (InteriorAnchorService.TryProvePlayerRoute(floor, out _))
                {
                    _surveyCandidates.Add(NewSurveyTarget(_surveyCandidates.Count, floor, radius));
                    if (_surveyCandidates.Count == 1 && requested > 1)
                    {
                        var main = dungeon.MainPathTiles == null ? new HashSet<Tile>() : new HashSet<Tile>(dungeon.MainPathTiles);
                        _surveyScanSource = _surveyScanSource.Skip(_surveyScanCursor)
                            .OrderBy(other => main.Contains(other))
                            .ThenByDescending(InteriorAnchorService.GetTileDepth).ToList();
                        _surveyScanCursor = 0;
                    }
                }
                break;
            }

            if (_surveyCandidates.Count >= requested || _surveyScanCursor >= _surveyScanSource.Count)
            {
                if (_surveyCandidates.Count > 0)
                    FinishSurveyScan(requested);
                else
                {
                    _surveyEmptyPasses++;
                    _surveyScanSource = null;
                    _surveyRetryAt = Time.time + 2f;
                }
            }
        }

        private static SurveyTarget NewSurveyTarget(int index, Vector3 position, float radius) =>
            new SurveyTarget
            {
                Label = $"survey site {index + 1}",
                Position = position,
                Radius = radius,
                BeaconId = ulong.MaxValue
            };

        private static bool SeparateSurveySite(List<SurveyTarget> chosen, Vector3 floor, float radius)
        {
            foreach (var other in chosen)
                if (!SurveyGuidanceRule.Separate(InteriorAnchorService.HorizontalDistance(other.Position, floor),
                    other.FloorY - floor.y, radius + other.Radius))
                    return false;
            return true;
        }

        private static bool TrySurveyFloor(Bounds bounds, out Vector3 floor)
        {
            floor = default;
            // Start on the NavMesh, then prove physical support just below
            // that point. A cast down from above a room can hit the roof.
            if (!NavMesh.SamplePosition(bounds.center, out var hit, Mathf.Clamp(bounds.extents.y + 1f, 2f, 8f), SurveyWalkMask)
                || !bounds.Contains(hit.position + Vector3.up * 0.25f)
                || !NavMesh.FindClosestEdge(hit.position, out var edge, SurveyWalkMask)
                || edge.distance < 0.35f
                || !Physics.Raycast(hit.position + Vector3.up * 0.45f, Vector3.down, out var support,
                    0.8f, ItemFloorMask | 1, QueryTriggerInteraction.Ignore)
                || Mathf.Abs(support.point.y - hit.position.y) > 0.25f)
                return false;
            floor = hit.position;
            return true;
        }

        private static void FinishSurveyScan(int requested)
        {
            if (_surveyCandidates == null || _surveyCandidates.Count == 0 || !SurveyBeaconItemRegistry.TryGet(out _))
            {
                DisableCurrentContractForRound(MoonContractType.Survey, "no usable survey room or beacon");
                return;
            }
            _surveyTargets = _surveyCandidates;
            _surveyTargetsInitialized = true;
            ResetSurveyTargetScan();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Survey selected {_surveyTargets.Count}/{requested} walkable sites.");
            SendSurveyStateSnapshot();
        }

        private static void TickSurveyDelivery()
        {
            if (_surveyDronesDelivered || _surveyShipFallbackSpent || !_surveyTargetsInitialized)
                return;

            ItemDropship dropship = ContractEffectRuntime.FindDropship();
            Terminal terminal = ContractEffectRuntime.FindTerminal();
            bool present = dropship != null;
            SurveyDeliveryStep step = SurveyDeliveryRule.Next(
                present,
                _surveyDropshipCarrying,
                present && dropship.deliveringOrder,
                present && dropship.deliveringVehicle,
                present && dropship.shipDoorsOpened,
                terminal != null && terminal.orderedItemsFromTerminal != null && terminal.orderedItemsFromTerminal.Count > 0,
                terminal != null && terminal.orderedVehicleFromTerminal != -1);

            switch (step)
            {
                case SurveyDeliveryStep.Wait:
                    return;
                case SurveyDeliveryStep.Ride:
                    if (!_surveyDropshipCarrying)
                    {
                        _surveyDropshipCarrying = true;
                        ContractsBootstrap.Log?.LogInfo("[MoonContracts] Survey beacons ride the drop ship delivery in flight.");
                    }
                    return;
                case SurveyDeliveryStep.RequestDropship:
                    RequestSurveyDropship(dropship);
                    return;
                case SurveyDeliveryStep.NoDropship:
                    SpawnSurveyBeaconsInShip("no drop ship on this moon");
                    return;
                case SurveyDeliveryStep.DropshipLeftWithoutBeacons:
                    SpawnSurveyBeaconsInShip("the drop ship left without them");
                    return;
                case SurveyDeliveryStep.DropshipOpenedWithoutBeacons:
                    SpawnSurveyBeaconsInShip("the drop ship opened without them");
                    return;
                case SurveyDeliveryStep.VehicleHoldsDropship:
                    SpawnSurveyBeaconsInShip("a vehicle order holds the drop ship");
                    return;
            }
        }

        private static void RequestSurveyDropship(ItemDropship dropship)
        {
            string fallbackReason = null;
            try
            {
                if (_surveyDropshipLandMethod == null)
                    _surveyDropshipLandMethod = AccessTools.Method(typeof(ItemDropship), "LandShipOnServer");

                if (_surveyDropshipLandMethod == null)
                {
                    WarnItemDropshipMemberMissing("LandShipOnServer", "the vanilla dropship cannot deliver the Survey beacons, so they spawn in the ship instead");
                    fallbackReason = "the drop ship landing method is missing";
                }
                else
                {
                    _surveyDropshipLandMethod.Invoke(dropship, null);
                    _surveyDropshipCarrying = true;
                    ContractsBootstrap.Log?.LogInfo("[MoonContracts] Survey dropship delivery requested.");
                }
            }
            catch (Exception e)
            {
                Exception cause = e.InnerException ?? e;
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Survey dropship request failed: {cause.GetType().Name}: {cause.Message}; the beacons spawn in the ship instead.");
                fallbackReason = "the drop ship request failed";
            }

            // Outside the try: a throw inside the spawn must not reach the catch and spawn the beacons a second time.
            if (fallbackReason != null)
                SpawnSurveyBeaconsInShip(fallbackReason);
        }

        /// <summary>
        /// Host-only, at most once a round. Spawns the beacons on the ship floor; once they exist,
        /// logs <paramref name="reason"/>, shows the tip and tells every client on the progression channel.
        /// </summary>
        private static void SpawnSurveyBeaconsInShip(string reason)
        {
            _surveyShipFallbackSpent = true;
            SpawnSurveyDronesAtPositions(null);
            if (!_surveyDronesDelivered)
                return;

            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Survey beacons spawned in the ship: {reason}.");
            // The host marks its own round directly, without waiting on its subscriber.
            NoteSurveyBeaconsInShip();
            ContractProgressionEvents.PublishSurveyBeaconsInShip();
            SendSurveyStateSnapshot();
        }

        /// <summary>Marks this round's beacons as left in the ship. The first mark of a round shows the tip on this peer.</summary>
        private static void NoteSurveyBeaconsInShip()
        {
            if (_surveyBeaconsInShip)
                return;

            _surveyBeaconsInShip = true;
            HUDManager.Instance?.DisplayTip("Survey beacons delivered", "The drop ship could not hand them over. They are in your ship.", true);
        }

        private static void NoteSurveyReplacementDelivered()
        {
            if (_surveySpareDelivered)
                return;

            _surveySpareDelivered = true;
            _surveyBeaconsInShip = true;
            HUDManager.Instance?.DisplayTip("Replacement beacons", "Lost survey beacons were replaced in your ship.", true);
        }

        private static void NoteSurveyBeaconsLostShortfall()
        {
            if (_surveyBeaconsLostShortfall)
                return;

            _surveyBeaconsLostShortfall = true;
            HUDManager.Instance?.DisplayTip("Survey beacons lost", "Not enough survey beacons remain to complete the contract.", true);
        }

        private static void TickSurveyLostBeaconWatchdog()
        {
            if (!_surveyDronesDelivered || !_surveyTargetsInitialized || _surveyTargets == null || _surveyBeaconsLostShortfall)
                return;
            if (Time.time - _surveyDeliveredAt < SurveyLostBeaconWarmupSeconds)
                return;

            int remainingSites = 0;
            for (int i = 0; i < _surveyTargets.Count; i++)
            {
                if (!_surveyTargets[i].Placed)
                    remainingSites++;
            }

            if (remainingSites == 0) return;
            int available = SurveyDroneItem.CountAvailableUnplacedBeacons();
            SurveyBeaconSupplyStatus status = SurveyDeliveryRule.EvaluateLostBeacons(
                delivered: _surveyDronesDelivered,
                remainingSites: remainingSites,
                availableUnplacedBeacons: available,
                spareAlreadyDelivered: _surveySpareDelivered);

            if (status == SurveyBeaconSupplyStatus.Sufficient)
            {
                _surveyShortfallSince = -1f;
                return;
            }

            if (_surveyShortfallSince < 0f)
            {
                _surveyShortfallSince = Time.time;
                return;
            }

            if (Time.time - _surveyShortfallSince < SurveyLostBeaconDebounceSeconds)
                return;

            _surveyShortfallSince = -1f;
            if (status == SurveyBeaconSupplyStatus.NeedsReplacement)
            {
                int missing = Mathf.Clamp(remainingSites - available, 1, MaxSurveyDrones);
                if (SpawnSurveyReplacementBeaconsInShip(missing))
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Survey] Detected lost survey beacon(s) (available={available}, remainingSites={remainingSites}); delivered {missing} replacement(s) in the ship.");
                    NoteSurveyReplacementDelivered();
                    SendSurveyStateSnapshot();
                }
                else
                {
                    NoteSurveyBeaconsLostShortfall();
                    SendSurveyStateSnapshot();
                }
            }
            else if (status == SurveyBeaconSupplyStatus.UnrecoverableShortfall)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Survey] Survey beacons lost again after one-time replacement (available={available}, remainingSites={remainingSites}); contract cannot be completed.");
                NoteSurveyBeaconsLostShortfall();
                SendSurveyStateSnapshot();
            }
        }

        private static bool SpawnSurveyReplacementBeaconsInShip(int count)
        {
            if (count <= 0 || !SurveyBeaconItemRegistry.TryGet(out Item surveyItem))
                return false;

            StartOfRound start = StartOfRound.Instance;
            Transform elevator = start != null ? start.elevatorTransform : null;
            Vector3 fallback = elevator != null ? elevator.position + elevator.forward * 1.5f : Vector3.zero;
            float centerOffset = (count - 1) * 0.5f;
            for (int i = 0; i < count; i++)
            {
                Vector3 position = fallback + new Vector3((i - centerOffset) * 0.8f, 0.4f, 0f);
                Quaternion rotation = elevator != null ? Quaternion.Euler(0f, elevator.eulerAngles.y, 0f) : Quaternion.identity;
                if (TryGetShipFloorSpot(start, surveyItem, i, count, out Vector3 floorSpot))
                    position = floorSpot;

                GameObject drone = UnityEngine.Object.Instantiate(surveyItem.spawnPrefab, position, rotation, elevator);
                PrepareSurveyDroneObject(drone, i, surveyItem);
                if (elevator != null && drone.TryGetComponent(out GrabbableObject grabbable))
                {
                    SetShipBeaconFlags(grabbable);
                    grabbable.startFallingPosition = elevator.InverseTransformPoint(position);
                    grabbable.targetFloorPosition = grabbable.startFallingPosition;
                    grabbable.fallTime = 1f;
                    grabbable.hasHitGround = true;
                    grabbable.reachedFloorTarget = true;
                }

                NetworkObject networkObject = drone.GetComponent<NetworkObject>();
                if (networkObject != null && !networkObject.IsSpawned)
                {
                    networkObject.Spawn();
                    if (elevator != null)
                        networkObject.TrySetParent(elevator, worldPositionStays: true);
                }
            }

            _surveyDeliveredAt = Time.time;
            return true;
        }

        private const int SurveyHeaderBytes = sizeof(int) * 2 + sizeof(byte) * 2;
        private const int SurveySiteBytes = sizeof(float) * 7 + sizeof(ulong);
        private const byte SurveyFlagInShip = 1 << 3;

        // At most 298 bytes. Host order is also the slot order for the crew
        // locate mask. A late copy binds by network ID, never by proximity.
        private static void SendSurveyStateSnapshot()
        {
            var network = NetworkManager.Singleton;
            var manager = network?.CustomMessagingManager;
            if (manager == null || !network.IsServer || network.ConnectedClientsList.Count < 2
                || !_surveyTargetsInitialized || GetCurrentContract() != MoonContractType.Survey)
                return;
            GetLguTrailerRound(out int seed, out int level);
            byte flags = 0;
            if (_surveyBeaconGrabbed) flags |= SurveyFlagGrabbed;
            if (_surveySpareDelivered) flags |= SurveyFlagSpareDelivered;
            if (_surveyBeaconsLostShortfall) flags |= SurveyFlagLostShortfall;
            if (_surveyBeaconsInShip) flags |= SurveyFlagInShip;
            using (var writer = new FastBufferWriter(SurveyHeaderBytes + _surveyTargets.Count * SurveySiteBytes, Allocator.Temp))
            {
                WriteSurveySnapshot(writer, seed, level, flags);
                manager.SendNamedMessageToAll(SurveyStateSnapshotMessage, writer, NetworkDelivery.ReliableSequenced);
            }
        }

        private static void WriteSurveySnapshot(FastBufferWriter writer, int seed, int level, byte flags)
        {
            writer.WriteValueSafe(seed);
            writer.WriteValueSafe(level);
            writer.WriteValueSafe((byte)_surveyTargets.Count);
            writer.WriteValueSafe(flags);
            foreach (var site in _surveyTargets)
            {
                writer.WriteValueSafe(site.Position);
                writer.WriteValueSafe(site.Radius);
                writer.WriteValueSafe(site.BeaconId);
                writer.WriteValueSafe(site.DropPosition);
            }
        }

        private static void OnSurveyStateSnapshot(ulong senderClientId, FastBufferReader reader)
        {
            if (senderClientId != NetworkManager.ServerClientId || NetworkManager.Singleton?.IsServer != false
                || GetCurrentContract() != MoonContractType.Survey)
                return;
            GetLguTrailerRound(out int currentSeed, out int currentLevel);
            var sites = ReadSurveySnapshot(reader, currentSeed, currentLevel, out byte flags);
            if (sites == null) return;
            _surveyTargets = sites;
            _surveyTargetsInitialized = true;
            if ((flags & SurveyFlagGrabbed) != 0) _surveyBeaconGrabbed = true;
            if ((flags & SurveyFlagSpareDelivered) != 0) NoteSurveyReplacementDelivered();
            if ((flags & SurveyFlagInShip) != 0) _surveyBeaconsInShip = true;
            if ((flags & SurveyFlagLostShortfall) != 0) NoteSurveyBeaconsLostShortfall();
        }

        // Parse into a temporary list and publish only after every site has
        // passed validation. A rejected message cannot erase an existing claim.
        private static List<SurveyTarget> ReadSurveySnapshot(FastBufferReader reader, int currentSeed, int currentLevel, out byte flags)
        {
            flags = 0;
            if (reader.Length - reader.Position < SurveyHeaderBytes)
                return null;
            reader.ReadValueSafe(out int seed);
            reader.ReadValueSafe(out int level);
            reader.ReadValueSafe(out byte count);
            reader.ReadValueSafe(out flags);
            if (seed != currentSeed || level != currentLevel || count < 1 || count > MaxSurveyDrones
                || reader.Length - reader.Position != count * SurveySiteBytes)
                return null;

            var sites = new List<SurveyTarget>(count);
            for (int i = 0; i < count; i++)
            {
                reader.ReadValueSafe(out Vector3 position);
                reader.ReadValueSafe(out float radius);
                reader.ReadValueSafe(out ulong id);
                reader.ReadValueSafe(out Vector3 drop);
                if (!SurveyGuidanceRule.ValidSite(position.x, position.y, position.z, radius)
                    || !SeparateSurveySite(sites, position, radius))
                    return null;
                var site = NewSurveyTarget(i, position, radius);
                if (id != ulong.MaxValue)
                {
                    if (!SurveyGuidanceRule.WithinSite(InteriorAnchorService.HorizontalDistance(position, drop),
                        drop.y - position.y, radius))
                        return null;
                    foreach (var previous in sites)
                        if (previous.BeaconId == id) return null;
                    site.BeaconId = id;
                    site.DropPosition = drop;
                }
                sites.Add(site);
            }
            return sites;
        }

        private static bool _surveyBeaconsInShipHandlerRegistered;

        /// <summary>
        /// Subscribes once per session to the progression funnel, before its transport runs, so a
        /// replayed in-ship event always finds a listener. Nothing to unsubscribe: the handler is static.
        /// </summary>
        private static void EnsureSurveyBeaconsInShipHandler()
        {
            if (_surveyBeaconsInShipHandlerRegistered)
                return;

            _surveyBeaconsInShipHandlerRegistered = true;
            ContractProgressionEvents.Published += OnSurveyBeaconsInShipPublished;
        }

        private static void OnSurveyBeaconsInShipPublished(ContractProgressionEvent progressionEvent)
        {
            if (progressionEvent == null || progressionEvent.Kind != ContractProgressionEventKind.SurveyBeaconsInShip)
                return;

            // Honoured only on the moon of the round it was minted for: the ledger replays an ended
            // round to a client joining in orbit, the fold-over the Blacksite departure guards. Unlike
            // that check it does not wait for shipHasLanded: the host can send this in its first landed
            // frames, a client's own landing can lag it, and a dropped copy is never delivered again.
            StartOfRound start = StartOfRound.Instance;
            if (start != null && !start.inShipPhase
                && ContractProgressionEvents.IsSurveyBeaconsInShipForCurrentRound(progressionEvent.EventId))
            {
                NoteSurveyBeaconsInShip();
            }
        }

        // A client looks under the elevator for its beacon copies every this many frames.
        private const int ShipBeaconSettleFrames = 10;

        /// <summary>
        /// Client-only, while this round's beacons are in the ship. Gives every beacon copy at rest
        /// under the elevator the flags the host gave its own; the copy's own fall puts it on the
        /// floor, so nothing here writes the fall or the floor. Found by item, so a late joiner's
        /// copies and copies that arrive after the event settle the same way.
        /// </summary>
        private static void SettleShipBeaconsOnClient()
        {
            if (Time.frameCount % ShipBeaconSettleFrames != 0)
                return;

            Transform elevator = StartOfRound.Instance != null ? StartOfRound.Instance.elevatorTransform : null;
            Item beaconItem = SurveyBeaconItemRegistry.ItemProperties;
            if (elevator == null || beaconItem == null)
                return;

            for (int i = 0; i < elevator.childCount; i++)
            {
                if (elevator.GetChild(i).TryGetComponent(out GrabbableObject prop)
                    && prop.itemProperties == beaconItem
                    && !prop.isHeld && prop.hasHitGround && prop.reachedFloorTarget)
                {
                    SetShipBeaconFlags(prop);
                }
            }
        }

        /// <summary>The state vanilla gives an item a player carried into the ship: in the ship room, no radar icon.</summary>
        private static void SetShipBeaconFlags(GrabbableObject prop)
        {
            prop.isInElevator = true;
            prop.isInShipRoom = true;
            if (prop.radarIcon != null)
                UnityEngine.Object.Destroy(prop.radarIcon.gameObject);
        }

        /// <summary>
        /// Host-side: this round's sites exist and the beacons ride a drop ship, not yet handed over
        /// or left in the ship. Only the host sets the carrying latch, so a client always reads false.
        /// </summary>
        internal static bool SurveyBeaconsAwaitDropshipDelivery()
        {
            return SurveyDeliveryRule.AwaitDropship(
                _surveyTargetsInitialized, _surveyDropshipCarrying, _surveyDronesDelivered, _surveyShipFallbackSpent);
        }

        internal static void TrySpawnSurveyDronesFromDropship(ItemDropship dropship)
        {
            if (dropship == null || !dropship.IsServer)
                return;
            if (GetCurrentContract() != MoonContractType.Survey || _surveyDronesDelivered)
                return;

            EnsureSurveyTargets();
            if (!_surveyTargetsInitialized)
            {
                // No sites yet: remember this drop ship opened, so the beacons go into the ship rather than a new drop ship.
                _surveyDropshipCarrying = true;
                return;
            }

            SpawnSurveyDronesAtPositions(dropship.itemSpawnPositions ?? Array.Empty<Transform>());
        }

        // GrabbableObject.FallToGround's floor mask.
        private const int ItemFloorMask = 268437760;
        private const float ShipBeaconSpacing = 0.6f;
        private const int ShipBeaconsPerRow = 4;

        /// <summary>
        /// Host-only. One beacon per survey site: at the drop ship's item positions, or on the ship
        /// floor when <paramref name="dropshipPositions"/> is null.
        /// </summary>
        private static void SpawnSurveyDronesAtPositions(IList<Transform> dropshipPositions)
        {
            if (_surveyDronesDelivered)
                return;

            if (!SurveyBeaconItemRegistry.TryGet(out Item surveyItem))
            {
                if (LogGate.Once("Contracted.Survey.NoBeaconDelivered"))
                {
                    string moon = StartOfRound.Instance?.currentLevel?.PlanetName ?? "unknown moon";
                    ContractsBootstrap.Log?.LogError(
                        $"[MoonContracts] No Survey Beacon was delivered on {moon}; the Survey Beacon item is not registered, " +
                        "so the Survey contract cannot progress this round; check the start-up log for the SurveyBeacon prefab error and reinstall Contracted.");
                }

                return;
            }

            StartOfRound start = StartOfRound.Instance;
            Transform elevator = start != null ? start.elevatorTransform : null;
            bool inShip = dropshipPositions == null;
            Transform parent = inShip ? elevator : (start != null ? start.propsContainer : null);
            Vector3 fallback = elevator != null
                ? elevator.position + elevator.forward * 1.5f
                : Vector3.zero;

            int droneCount = _surveyTargets != null && _surveyTargets.Count > 0
                ? _surveyTargets.Count
                : GetSurveyDroneCountForCurrentMoon();
            float centerOffset = (droneCount - 1) * 0.5f;
            for (int i = 0; i < droneCount; i++)
            {
                Vector3 position = fallback + new Vector3((i - centerOffset) * 0.8f, 0.4f, 0f);
                Quaternion rotation = Quaternion.identity;
                if (inShip)
                {
                    if (TryGetShipFloorSpot(start, surveyItem, i, droneCount, out Vector3 floorSpot))
                        position = floorSpot;
                    if (elevator != null)
                        rotation = Quaternion.Euler(0f, elevator.eulerAngles.y, 0f);
                }
                else if (dropshipPositions.Count > 0 && dropshipPositions[i % dropshipPositions.Count] != null)
                {
                    position = dropshipPositions[i % dropshipPositions.Count].position + new Vector3((i - centerOffset) * 0.18f, 0f, 0f);
                }

                GameObject drone = UnityEngine.Object.Instantiate(
                    surveyItem.spawnPrefab,
                    position,
                    rotation,
                    parent);
                PrepareSurveyDroneObject(drone, i, surveyItem);
                if (inShip && elevator != null && drone.TryGetComponent(out GrabbableObject grabbable))
                {
                    // Spawn replicates none of this; each client sets the flags on its own copy.
                    SetShipBeaconFlags(grabbable);
                    // At rest where it stands, in the elevator-local space GrabbableObject.Update writes back.
                    grabbable.startFallingPosition = elevator.InverseTransformPoint(position);
                    grabbable.targetFloorPosition = grabbable.startFallingPosition;
                    grabbable.fallTime = 1f;
                    grabbable.hasHitGround = true;
                    grabbable.reachedFloorTarget = true;
                }

                var networkObject = drone.GetComponent<NetworkObject>();
                if (networkObject != null && !networkObject.IsSpawned)
                {
                    networkObject.Spawn();
                    // Spawn drops the instantiate-time parent (AutoObjectParentSync). The elevator is
                    // HangarShip, a spawned scene NetworkObject, so NGO accepts it back and replicates
                    // the parent to every peer and to late joiners.
                    if (parent != null)
                        networkObject.TrySetParent(parent, worldPositionStays: true);
                }
            }

            _surveyDronesDelivered = true;
            _surveyDeliveredAt = Time.time;
            if (!inShip)
                ContractsBootstrap.Log?.LogInfo("[MoonContracts] Survey beacons delivered at the drop ship.");
        }

        /// <summary>
        /// Beacon <paramref name="index"/>'s spot on the ship floor: rows around the inner room's
        /// centre, dropped onto the floor. False when the room or the floor is not found.
        /// </summary>
        private static bool TryGetShipFloorSpot(StartOfRound start, Item item, int index, int count, out Vector3 position)
        {
            position = default;
            if (start == null || start.shipInnerRoomBounds == null || start.elevatorTransform == null)
                return false;

            Bounds room = start.shipInnerRoomBounds.bounds;
            Transform elevator = start.elevatorTransform;
            int columns = Mathf.Min(count, ShipBeaconsPerRow);
            int rows = (count - 1) / columns + 1;
            Vector3 origin = room.center
                + elevator.right * ((index % columns - (columns - 1) * 0.5f) * ShipBeaconSpacing)
                + elevator.forward * ((index / columns - (rows - 1) * 0.5f) * ShipBeaconSpacing);
            if (!room.Contains(origin)
                || !Physics.Raycast(origin, Vector3.down, out RaycastHit hit, room.size.y, ItemFloorMask, QueryTriggerInteraction.Ignore)
                || !room.Contains(hit.point + Vector3.up * 0.1f))
            {
                return false;
            }

            position = hit.point + Vector3.up * item.verticalOffset;
            return true;
        }

        private static void PrepareSurveyDroneObject(GameObject drone, int index, Item itemProperties)
        {
            if (drone == null)
                return;

            drone.name = $"LGU Survey Beacon {index + 1}";

            var grabbable = drone.GetComponent<GrabbableObject>();
            if (grabbable != null)
            {
                if (itemProperties != null)
                    grabbable.itemProperties = itemProperties;
                grabbable.grabbable = true;
                grabbable.grabbableToEnemies = false;
                grabbable.scrapValue = 0;
                // Vanilla SaveItemsInShip skips used-up items, so a save written while a beacon
                // exists never records it.
                grabbable.itemUsedUp = true;
            }
        }

        /// <summary>This peer has chosen its survey sites, so its dungeon exists.</summary>
        internal static bool SurveyTargetsReady => _surveyTargetsInitialized;

        internal static bool TryGetSurveyTarget(int index, out Vector3 position, out float radius, out float floorY, out string label, out bool placed)
        {
            EnsureSurveyTargets();

            if (_surveyTargets != null && index >= 0 && index < _surveyTargets.Count)
            {
                var target = _surveyTargets[index];
                position = target.Position;
                radius = target.Radius;
                floorY = target.FloorY;
                label = target.Label;
                placed = target.Placed;
                return true;
            }

            position = Vector3.zero;
            radius = 0f;
            floorY = 0f;
            label = string.Empty;
            placed = false;
            return false;
        }

        internal static void NoteSurveyBeaconGrabbed()
        {
            if (_surveyBeaconGrabbed)
                return;

            _surveyBeaconGrabbed = true;
            if (NetworkRole.IsServerOrNotListening())
                SendSurveyStateSnapshot();
        }

        internal static IReadOnlyList<SurveyTarget> SurveySites => _surveyTargets;

        internal static bool TryGetSurveyClaim(ulong beaconId, out int index, out Vector3 drop)
        {
            if (_surveyTargets != null && beaconId != ulong.MaxValue)
            {
                for (int i = 0; i < _surveyTargets.Count; i++)
                {
                    if (_surveyTargets[i].BeaconId != beaconId) continue;
                    index = i;
                    drop = _surveyTargets[i].DropPosition;
                    return true;
                }
            }
            index = -1;
            drop = default;
            return false;
        }

        // Use this exact gate for the ready cue, the start of arming and
        // the final host decision. A wall or a break in the floor splits a site.
        internal static bool TryFindSurveyTargetAt(Vector3 position, out int index)
        {
            index = -1;
            if (_surveyTargets == null || _surveyBeaconsLostShortfall)
                return false;
            for (int i = 0; i < _surveyTargets.Count; i++)
            {
                var site = _surveyTargets[i];
                if (site.Placed || !SurveyGuidanceRule.WithinSite(
                    InteriorAnchorService.HorizontalDistance(position, site.Position), position.y - site.FloorY, site.Radius))
                    continue;
                if (!NavMesh.SamplePosition(position, out var floor, 0.55f, SurveyWalkMask)
                    || NavMesh.Raycast(floor.position, site.Position, out _, SurveyWalkMask)
                    || Physics.Linecast(position + Vector3.up * 0.45f, site.Position + Vector3.up * 0.45f,
                        ItemFloorMask | 1, QueryTriggerInteraction.Ignore))
                    return false;
                index = i;
                return true;
            }
            return false;
        }

        /// <summary>
        /// The exterior main entrance (entrance id 0, the building side) an outside beacon guides to:
        /// its entrance point, else its own position. Nothing is looked up before this peer's dungeon
        /// has generated, so the shared entrance cache is never filled without the interior entrances.
        /// The found entrance is kept until it is destroyed (a scene change); a failed lookup scans
        /// again at most every two seconds, so a moon without one runs no scene search per frame.
        /// </summary>
        internal static bool TryGetSurveyExteriorEntrance(out Vector3 position)
        {
            RoundManager round = RoundManager.Instance;
            if (_surveyExteriorEntrance == null && Time.time >= _surveyExteriorEntranceRetryAt
                && round != null && round.dungeonCompletedGenerating)
            {
                _surveyExteriorEntranceRetryAt = Time.time + SurveyExteriorEntranceRetrySeconds;
                EntranceTeleport[] entrances = RoundEntranceCache.TryGet(out EntranceTeleport[] cached)
                    ? cached
                    : RoundEntranceCache.Rescan();
                for (int i = 0; i < entrances.Length; i++)
                {
                    EntranceTeleport entrance = entrances[i];
                    if (entrance != null && entrance.entranceId == 0 && entrance.isEntranceToBuilding)
                    {
                        _surveyExteriorEntrance = entrance.entrancePoint != null ? entrance.entrancePoint : entrance.transform;
                        break;
                    }
                }
            }

            bool found = _surveyExteriorEntrance != null;
            position = found ? _surveyExteriorEntrance.position : Vector3.zero;
            return found;
        }

        /// <summary>Whether <paramref name="position"/> lies inside the current dungeon's tiles.</summary>
        internal static bool IsInsideFacilityAt(Vector3 position)
        {
            PrepareLocateTileBounds();
            return IsInsideFacilityTiles(position);
        }

        internal static bool TryPlantSurveyBeacon(int armedSite, GrabbableObject beacon, float elapsed, ulong placedByClientId)
        {
            var start = StartOfRound.Instance;
            if (beacon == null || !beacon.IsSpawned || start == null || !start.shipHasLanded
                || start.shipIsLeaving || start.inShipPhase || GetCurrentContract() != MoonContractType.Survey)
                return false;
            ulong beaconId = beacon.NetworkObjectId;
            Vector3 position = beacon.transform.position;
            if (beaconId == ulong.MaxValue || TryGetSurveyClaim(beaconId, out _, out _)
                || !TryFindSurveyTargetAt(position, out int index)
                || !SurveyGuidanceRule.CanClaim(beacon.IsServer, !_surveyTargets[index].Placed, SurveyDroneItem.IsResting(beacon),
                    armedSite, index, elapsed))
                return false;

            SurveyTarget target = _surveyTargets[index];
            target.BeaconId = beaconId;
            target.DropPosition = position;
            _surveyTargets[index] = target;
            // Vanilla validates incoming grabs against this reservation alone.
            // Close the race with a pickup already in flight before publishing.
            // Actual hands, inventory slots and ownership remain unchanged.
            beacon.heldByPlayerOnServer = true;
            beacon.grabbable = false;
            SendSurveyStateSnapshot();
            int placedCount = _surveyTargets.Count(targetInfo => targetInfo.Placed);
            if (placedByClientId == ulong.MaxValue)
            {
                // Crew-wide payout: nobody is known to have placed this drone, so every id carries
                // the '.crew.' segment and a consumer counting personal placements can reject it.
                ContractProgressionEvents.PublishSurveyDronePlacedToAll(index, placedCount, target.Label);
            }
            else
            {
                ContractProgressionEvents.PublishSurveyDronePlaced(placedByClientId, index, placedCount, target.Label);
            }

            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Survey beacon {beaconId} deployed in {target.Label}.");
            return true;
        }
    }
}
