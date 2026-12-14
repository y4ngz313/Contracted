using System.Collections;
using System.Collections.Generic;
using DunGen;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Escalations._Shared;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Y4NGZCompany.Contracts.ShadowRaid
{
    /// <summary>One procedurally placed Blacksite container: pose, size, and its live claim.</summary>
    internal sealed class BreachContainerPlacement
    {
        internal Tile Tile;
        internal string TileName = "<none>";

        /// <summary>Drill-face origin on the floor — the container prefab's pivot convention.</summary>
        internal Vector3 Position;

        /// <summary>Yaw-only rotation; local +Z is the drill face.</summary>
        internal Quaternion Rotation = Quaternion.identity;

        internal string SizeName = "medium";
        internal float Score;
        internal float EntrancePathDistance;

        /// <summary>
        /// The route width, in metres, the winning fit was actually judged at — the requested
        /// body width, or the narrower one the tile itself carries. Logged so a degraded tile
        /// is visible in the placement line rather than silent.
        /// </summary>
        internal float RouteClearanceMeters;
        internal FixtureReservationGroup ReservationGroup;
        internal bool IsReserved;
    }

    /// <summary>
    /// Host-side procedural fallback for the Blacksite (Shadow Raid) shipping container: a
    /// budgeted direct search over the shared <see cref="TileClearanceGrid"/> clear-cell masks.
    /// Authored poses always win; this runs only when no authored pose resolved for the
    /// generated interior. Per candidate tile the pure <see cref="BreachContainerFitMath"/>
    /// fits a scored oriented rectangle (container body plus the drill-operator strip off the
    /// +Z face), the best-scoring candidate across all scanned tiles wins, and body + strip
    /// are claimed as one group in the <see cref="FixtureReservationRegistry"/> with the same
    /// burn-and-retry pattern the Pest Control probe uses.
    ///
    /// Deliberately NOT an Engine A (<see cref="InteriorPlacementService"/>) request: floor
    /// candidates there carry no wall normal and the breach-prop role would dead-end in
    /// wall-contact validation. The mask search is the intended design.
    /// </summary>
    internal static class BreachContainerPlacer
    {
        /// <summary>Matches the Pest Control probe's scan envelope.</summary>
        private const int MaxTilesScanned = 24;

        /// <summary>
        /// Wall-clock cap for one resolution call. The scan runs on the live gameplay path from
        /// the contract's 1.5 s spawn ticks, so a big interior spreads its candidate collect
        /// and grid builds across several ticks (via the resumable state below) instead
        /// of draining dozens of reachability paths and 64x64 grids in a single frame.
        /// </summary>
        private const double MaxScanMillisecondsPerCall = 8.0;

        /// <summary>Burn-and-retry attempts when a winning rectangle collides with an existing reservation.</summary>
        private const int MaxReservationRetries = 6;

        /// <summary>Headroom above <c>BreachContainerController.BaseHeight</c> a cell's ceiling must clear.</summary>
        private const float CeilingHeadroomMeters = 0.12f;

        /// <summary>Reserved height over the drill strip — drill, operator, and swing space.</summary>
        private const float DrillStripHeightMeters = 2.0f;

        internal const string ReservationLabel = "blacksite-container";
        internal const string ReservationSource = "shadow-raid-procedural";

        /// <summary>
        /// Engine A's fixture-separation rule at selection time: a fit whose body center sits
        /// inside the shared separation radius of an existing registry claim is demoted per
        /// meter of shortfall. A penalty rather than a veto — the fit math and the
        /// burn-and-retry loop stay untouched, and a cramped interior still places its
        /// containers as far from the fixtures as its geometry allows. At the 25 m radius a
        /// fit on top of a fixture loses 7.5, several times the doorway/border/size terms.
        /// </summary>
        private const float FixtureCrowdingPenaltyPerMeter = 0.3f;

        private static readonly string[] ProceduralSizeNamesPreferredFirst = { "medium", "small" };

        // --- resumable search state -----------------------------------------------
        // One procedural search spans several of the contract's placement passes, in three
        // phases each resumed from its own cursor: the candidate collect (one tile judged per unit,
        // _nextCollectIndex; _scans stays null until it ends), the grid scan (one grid per unit,
        // _nextCandidateIndex; a built grid whose fit missed the budget waits in _activeGrid) and the
        // finalize (one container per pass, once _scanSettled). The collect and the scan share the
        // per-call budget, so a pass may run both; the finalize starts on the pass after the scan ends.
        private static Dungeon _scanDungeon;

        /// <summary>
        /// The search's own copy of the dungeon's tile list, taken when it starts, so a tile
        /// list that changes between collect passes can neither skip nor repeat a tile. Cleared with
        /// the cursor, which drops the tile references.
        /// </summary>
        private static readonly List<Tile> ScanTiles = new List<Tile>();
        private static List<Vector3> _scanEntrances;
        private static int _nextCollectIndex;
        private static List<TileCandidate> _scanCandidates;

        /// <summary>Length of the room-tile prefix of <see cref="_scanCandidates"/>; the list is sorted rooms first.</summary>
        private static int _roomCandidateCount;

        /// <summary>
        /// This round's verdict that no room tile of this interior can hold a container,
        /// so the scan runs its transit tiles as well. It deliberately outlives the per-attempt
        /// scan state: the contract retries the search every 30 s, and without the memory every
        /// retry would spend its whole tile cap re-scanning the same fitless rooms.
        /// Cleared by a round reset or a regenerated dungeon, both of which reach
        /// <see cref="ResetScanState"/>.
        /// </summary>
        private static bool _widenedToTransit;

        private static List<TileScan> _scans;
        private static int _nextCandidateIndex;
        private static int _tilesExamined;
        private static IEnumerator _activeBuild;

        /// <summary>The grid being built or, once <see cref="_activeBuild"/> is null, built and waiting for its fit.</summary>
        private static TileClearanceGrid _activeGrid;
        private static Stopwatch _scanFrame;

        /// <summary>The scan is over; each later pass finalizes one container.</summary>
        private static bool _scanSettled;

        /// <summary>
        /// The containers this search has finalized (reserved) so far, in decision order.
        /// Handed to the caller when the finalize ends; a search dropped before that releases them.
        /// </summary>
        private static readonly List<BreachContainerPlacement> FinalizedPlacements = new List<BreachContainerPlacement>();

        // The search's work, reported once in its summary line (LastSearchCounts).
        private static int _searchPasses;
        private static int _reachabilityChecks;
        private static int _gridSteps;
        private static int _fits;
        private static int _deferredFits;
        private static int _finalizeAttempts;

        /// <summary>The last finished search's work counts, for the contract's summary line.</summary>
        internal static string LastSearchCounts { get; private set; } = string.Empty;

        /// <summary>True from the end of the scan until the finalize hands its placements over; each such pass finalizes one container.</summary>
        internal static bool IsFinalizing => _scanSettled;

        /// <summary>How far into the candidate list this pass may scan: the room prefix, or all of it once widened.</summary>
        private static int ActiveCandidateLimit =>
            _widenedToTransit || _roomCandidateCount <= 0 ? _scanCandidates.Count : _roomCandidateCount;

        /// <summary>Drops any partially completed scan and this round's widening verdict; a later search starts fresh.</summary>
        private static readonly List<Vector3> RejectedFronts = new List<Vector3>(ShadowRaidRules.PlacementLimit);

        internal static void RejectFront(Vector3 position) => RejectedFronts.Add(position);

        internal static void ResetScanState()
        {
            RejectedFronts.Clear();
            ClearScanCursor();
            _widenedToTransit = false;
        }

        /// <summary>
        /// Drops the consumed scan but keeps the round-scoped widening verdict, so the next
        /// attempt re-scans against the then-current reservations without forgetting that the
        /// rooms already failed.
        /// </summary>
        private static void ClearScanCursor()
        {
            // A search dropped mid-finalize never hands these over, so nothing will spawn
            // them and their claims go with it. Reservation ids are never reused, so after a
            // registry reset this releases nothing.
            for (int i = 0; i < FinalizedPlacements.Count; i++)
                ReleaseReservation(FinalizedPlacements[i]);
            FinalizedPlacements.Clear();
            _scanDungeon = null;
            ScanTiles.Clear();
            _scanEntrances = null;
            _nextCollectIndex = 0;
            _scanCandidates = null;
            _roomCandidateCount = 0;
            _scans = null;
            _nextCandidateIndex = 0;
            _tilesExamined = 0;
            _activeBuild = null;
            _activeGrid = null;
            _scanFrame = null;
            _scanSettled = false;
            _searchPasses = 0;
            _reachabilityChecks = 0;
            _gridSteps = 0;
            _fits = 0;
            _deferredFits = 0;
            _finalizeAttempts = 0;
        }

        /// <summary>
        /// Budgeted resolution for the Shadow Raid spawn site, resumable across the contract's
        /// placement passes (PestControlTrapPlacer.ResolveBudgeted's time-slicing, expressed as
        /// retained state because the caller is a plain host-side method rather than a
        /// coroutine). While the search is in flight the method returns false with
        /// <paramref name="scanComplete"/> false: the collect and the grid scan advance under
        /// <see cref="MaxScanMillisecondsPerCall"/>, then each later call finalizes one
        /// container (<see cref="IsFinalizing"/>). Once the finalize ends it appends up to
        /// <paramref name="count"/> reserved placements to <paramref name="placements"/>.
        /// </summary>
        internal static bool TryResolveBudgeted(int count, List<BreachContainerPlacement> placements, out bool scanComplete)
        {
            scanComplete = true;
            if (placements == null || count <= 0)
            {
                LastSearchCounts = "none (no container requested)";
                return false;
            }

            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            if (dungeon?.AllTiles == null || dungeon.AllTiles.Count == 0)
            {
                ContractsBootstrap.Log?.LogWarning("[MoonContracts.ShadowRaid] Procedural container search ran with no generated dungeon.");
                // A search in flight belonged to a dungeon that is gone. Its unhanded
                // placements give their claims back, and (as for a regenerated dungeon) its rooms
                // have not failed in whatever generates next. Unconditional: a destroyed Dungeon
                // compares equal to null, which would skip the release.
                ResetScanState();
                LastSearchCounts = "none (no generated dungeon)";
                return false;
            }

            BreachContainerController.ResolveContainerDimensions("medium", out float width, out float height, out float mediumLength);
            BreachContainerController.ResolveContainerDimensions("small", out _, out _, out float smallLength);
            int widthCells = Mathf.CeilToInt(width / TileClearanceGrid.CellSizeMeters);
            var lengthCells = new[]
            {
                Mathf.CeilToInt(mediumLength / TileClearanceGrid.CellSizeMeters),
                Mathf.CeilToInt(smallLength / TileClearanceGrid.CellSizeMeters),
            };

            float stripMeters = Mathf.Max(ShadowRaidRules.MaximumDropDepth + 1.15f, 3f);
            int stripCells = Mathf.CeilToInt(stripMeters / TileClearanceGrid.CellSizeMeters);

            // The route a walking body has to keep past the placement, in cells. One
            // agent diameter - the 0.45 m radius BlacksiteNavigator.ConfigureAgent writes, which
            // is also what the interior navmesh is baked at - rounded up to whole cells. It is
            // the fit search's legality gate, not a score: a nominally fitting container could
            // otherwise sit across the hallway its own operator has to walk.
            int routeClearanceCells = Mathf.CeilToInt(
                Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteArrivalPolicy.AgentRadius * 2f
                / TileClearanceGrid.CellSizeMeters);

            var gridSettings = new TileClearanceGridSettings
            {
                MinCeilingMeters = height + CeilingHeadroomMeters,
            };

            if (_scanCandidates == null || !ReferenceEquals(_scanDungeon, dungeon))
                BeginSearch(dungeon);
            _searchPasses++;

            if (!_scanSettled)
            {
                long callStart = Stopwatch.GetTimestamp();
                if (!ContinueCollect(callStart)
                    || !ContinueScan(gridSettings, widthCells, lengthCells, stripCells, routeClearanceCells, callStart))
                {
                    scanComplete = false;
                    return false;
                }

                if (_scans.Count == 0)
                {
                    ContractsBootstrap.Log?.LogWarning("[MoonContracts.ShadowRaid] Procedural container search found no candidate tiles to scan.");
                    EndSearch();
                    return false;
                }

                // The scan's last slice and the first container's burn, re-fit and reserve
                // are two passes, so no pass stacks a scan fit on a finalize.
                _scanSettled = true;
                scanComplete = false;
                return false;
            }

            // One container per call: the same scans in the same order, the same label index,
            // and each claim published as its container is finalized.
            BreachContainerPlacement placement;
            using (new MoonContractTimingScope("ShadowRaid.Place.Finalize"))
            {
                placement = PlaceOneContainer(
                    _scans,
                    FinalizedPlacements.Count,
                    widthCells,
                    lengthCells,
                    stripCells,
                    routeClearanceCells,
                    width,
                    height,
                    mediumLength,
                    smallLength,
                    stripMeters);
            }

            if (placement != null)
            {
                FinalizedPlacements.Add(placement);
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.ShadowRaid] BLACKSITE_PLACEMENT procedural container {FinalizedPlacements.Count}/{count} " +
                    $"tile='{placement.TileName}' size={placement.SizeName} score={placement.Score:0.0} " +
                    $"pos=({placement.Position.x:0.0},{placement.Position.y:0.0},{placement.Position.z:0.0}) " +
                    $"yaw={placement.Rotation.eulerAngles.y:0.0} entrancePath={placement.EntrancePathDistance:0.0}m " +
                    $"routeClearance={placement.RouteClearanceMeters:0.0}m " +
                    $"(requested {routeClearanceCells * TileClearanceGrid.CellSizeMeters:0.0}m)");
                if (FinalizedPlacements.Count < count)
                {
                    scanComplete = false;
                    return false;
                }
            }

            int placed = FinalizedPlacements.Count;
            if (placed < count)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.ShadowRaid] Procedural container search placed {placed}/{count} container(s) " +
                    $"across {_scans.Count} scanned tile(s) (widened={_widenedToTransit}, " +
                    $"routeClearance={routeClearanceCells * TileClearanceGrid.CellSizeMeters:0.0}m).");
            }

            // The search is consumed either way: a later search (after the contract's backoff)
            // must start fresh against the then-current reservations. The widening verdict is
            // not part of that: it belongs to the round.
            placements.AddRange(FinalizedPlacements);
            FinalizedPlacements.Clear();
            EndSearch();
            return placed > 0;
        }

        internal static void ReleaseReservation(BreachContainerPlacement placement)
        {
            if (placement == null || !placement.IsReserved)
                return;

            FixtureReservationRegistry.Release(placement.ReservationGroup);
            placement.IsReserved = false;
            placement.ReservationGroup = default;
        }

        /// <summary>
        /// Starts a fresh search over <paramref name="dungeon"/>: the collect cursor at its first
        /// tile and nothing scanned yet.
        /// </summary>
        private static void BeginSearch(Dungeon dungeon)
        {
            // A regenerated dungeon is a different interior, so its rooms have not failed yet; an
            // ordinary new attempt (cursor already cleared, _scanDungeon null) keeps this round's
            // widening verdict.
            if (_scanDungeon != null && !ReferenceEquals(_scanDungeon, dungeon))
                _widenedToTransit = false;

            ClearScanCursor();
            _scanDungeon = dungeon;
            ScanTiles.AddRange(dungeon.AllTiles);
            _scanCandidates = new List<TileCandidate>(dungeon.AllTiles.Count);
            _scanFrame = Stopwatch.StartNew();
        }

        /// <summary>Formats the finished search's counts for the summary line, then drops the consumed scan.</summary>
        private static void EndSearch()
        {
            LastSearchCounts =
                $"passes={_searchPasses} tiles={ScanTiles.Count} candidates={_scanCandidates?.Count ?? 0} " +
                $"reachability={_reachabilityChecks} scanned={_tilesExamined} gridSteps={_gridSteps} fits={_fits} " +
                $"deferredFits={_deferredFits} reserveAttempts={_finalizeAttempts}";
            ClearScanCursor();
        }

        private static bool CallBudgetSpent(long callStart)
        {
            return (Stopwatch.GetTimestamp() - callStart) * 1000.0 / Stopwatch.Frequency >= MaxScanMillisecondsPerCall;
        }

        /// <summary>
        /// The candidate collect, one tile per unit (<see cref="CollectCandidate"/>, whose
        /// reachability verdict can cost cold NavMesh paths), until the call's budget is spent.
        /// True once every tile is judged. The tiles are judged in the dungeon's own order and the
        /// list is sorted once, here, before the scan starts.
        /// </summary>
        private static bool ContinueCollect(long callStart)
        {
            if (_scans != null)
                return true;

            using var timing = new MoonContractTimingScope("ShadowRaid.Place.Collect");
            // One entrance set for the whole collect (the anchor service hands out a copy).
            if (_scanEntrances == null)
                _scanEntrances = InteriorAnchorService.GetInteriorEntrancePositions();
            float strictMinArea = InteriorPlacementService.MinAreaForRole(InteriorPlacementRole.BreachRoomProp, true);
            float relaxedMinArea = InteriorPlacementService.MinAreaForRole(InteriorPlacementRole.BreachRoomProp, false);
            while (_nextCollectIndex < ScanTiles.Count)
            {
                CollectCandidate(ScanTiles[_nextCollectIndex++], _scanEntrances, strictMinArea, relaxedMinArea);
                if (CallBudgetSpent(callStart))
                    return false;
            }

            _scanCandidates.Sort(CompareCandidates);

            // Rooms sort first, so the room candidates are a prefix of the list. The scan runs
            // that prefix alone (the tile cap is spent on rooms) and releases the rest
            // only once the prefix has proven it cannot hold a container.
            _roomCandidateCount = 0;
            while (_roomCandidateCount < _scanCandidates.Count && _scanCandidates[_roomCandidateCount].IsRoom)
                _roomCandidateCount++;

            if (_roomCandidateCount == 0 && _scanCandidates.Count > 0)
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.ShadowRaid] No room tile in this interior; the procedural container search will consider {_scanCandidates.Count} transit tile(s).");

            _scans = new List<TileScan>(Mathf.Min(_scanCandidates.Count, MaxTilesScanned));
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.ShadowRaid] Procedural container scan started over {ActiveCandidateLimit} of " +
                $"{_scanCandidates.Count} candidate tile(s) ({_roomCandidateCount} room); widened={_widenedToTransit}; " +
                $"collected {ScanTiles.Count} tile(s) over {_searchPasses} pass(es) with {_reachabilityChecks} reachability check(s).");
            return true;
        }

        /// <summary>
        /// Advances the grid scan under the per-call millisecond budget, retaining partial state -
        /// including a half-built clearance grid, or a built one still waiting for its fit -
        /// between calls. Returns true once every candidate has been examined or the tile cap is
        /// reached; the finished scans sit in <see cref="_scans"/>.
        /// </summary>
        private static bool ContinueScan(
            TileClearanceGridSettings gridSettings,
            int widthCells,
            int[] lengthCells,
            int stripCells,
            int routeClearanceCells,
            long callStart)
        {
            // The grid build yields against _scanFrame roughly every FrameBudgetMilliseconds of
            // physics; restarting it here keeps stale elapsed time from a previous call out of
            // this call's slices.
            _scanFrame.Restart();
            while (true)
            {
                if (_activeGrid == null)
                {
                    // A4-F3: if the room pass exhausted MaxTilesScanned without finding a single
                    // fit, widen to transit tiles before giving up and grant a bounded transit budget
                    // so narrow-room interiors can still place a container in a transit tile.
                    int scanCap = _widenedToTransit ? MaxTilesScanned + 10 : MaxTilesScanned;
                    if (_tilesExamined >= scanCap)
                    {
                        if (!_widenedToTransit && TryWidenToTransitTiles())
                        {
                            if (_nextCandidateIndex < _roomCandidateCount)
                                _nextCandidateIndex = _roomCandidateCount;
                        }
                        else
                        {
                            return true;
                        }
                    }
                    if (_nextCandidateIndex >= ActiveCandidateLimit && !TryWidenToTransitTiles())
                        return true;

                    Tile tile = _scanCandidates[_nextCandidateIndex].Tile;
                    // Every examined tile counts toward the cap — a grid that dies on CellCount
                    // or the floor-plane vote still burned its share of raycasts.
                    _tilesExamined++;
                    _activeGrid = new TileClearanceGrid();
                    _activeBuild = TileClearanceGrid.Build(tile, gridSettings, true, _scanFrame, _activeGrid);
                }

                while (_activeBuild != null)
                {
                    if (CallBudgetSpent(callStart))
                        return false;

                    bool building;
                    _gridSteps++;
                    using (new MoonContractTimingScope("ShadowRaid.Place.Grid"))
                        building = _activeBuild.MoveNext();
                    if (!building)
                        _activeBuild = null;
                }

                // The fit is charged before it runs. A grid that finished on a spent call
                // keeps its built state and is fitted first thing on the next call; the fit reads
                // only the finished grid, so the result is the same either way.
                if (_activeGrid.CellCount > 0 && _activeGrid.HasFloorPlane && CallBudgetSpent(callStart))
                {
                    _deferredFits++;
                    return false;
                }

                FinishScannedGrid(_scanCandidates[_nextCandidateIndex], _activeGrid, widthCells, lengthCells, stripCells, routeClearanceCells);
                _nextCandidateIndex++;
                _activeGrid = null;
                // Charged after it runs too, so a call whose grids all completed cheaply cannot
                // stack several fit searches in one frame.
                if (CallBudgetSpent(callStart))
                    return false;
            }
        }

        /// <summary>Post-build classification of one completed grid into a <see cref="TileScan"/>.</summary>
        private static void FinishScannedGrid(
            TileCandidate candidate,
            TileClearanceGrid grid,
            int widthCells,
            int[] lengthCells,
            int stripCells,
            int routeClearanceCells)
        {
            if (!PlacementGridScan.TryBuildClearMask(grid, out bool[] clear))
                return;

            var scan = new TileScan
            {
                Grid = grid,
                EntranceDistance = candidate.EntranceDistance,
                Clear = clear,
                Doorways = PlacementGridScan.ProjectDoorways<BreachContainerDoorwayCell>(candidate.Tile, grid),
                IsRoom = candidate.IsRoom,
            };

            _fits++;
            using (new MoonContractTimingScope("ShadowRaid.Place.Fit"))
            {
                scan.BestFit = BreachContainerFitMath.FindBestFit(
                    scan.Clear,
                    grid.CellsX,
                    grid.CellsZ,
                    widthCells,
                    lengthCells,
                    stripCells,
                    TileClearanceGrid.CellSizeMeters,
                    scan.Doorways,
                    routeClearanceCells);
            }
            _scans.Add(scan);
        }

        /// <summary>
        /// The room pass is over and nothing fits in any of its tiles, so the same scan
        /// continues into this interior's transit tiles under the same tile cap and the same
        /// per-call budget - a cave interior whose only "room" is a Y tunnel then
        /// places its container in a tunnel instead of placing nothing at all. False when the
        /// set is already widened, when there is no transit tile to add, or when a room fit
        /// still exists.
        /// </summary>
        private static bool TryWidenToTransitTiles()
        {
            if (_widenedToTransit || _roomCandidateCount <= 0 || _roomCandidateCount >= _scanCandidates.Count)
                return false;

            for (int i = 0; i < _scans.Count; i++)
            {
                if (_scans[i].BestFit.HasFit)
                    return false;
            }

            _widenedToTransit = true;
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.ShadowRaid] No container fits any of this interior's {_roomCandidateCount} room tile(s); " +
                $"widening the procedural search to {_scanCandidates.Count - _roomCandidateCount} transit tile(s) for the rest of the round.");
            return true;
        }

        /// <summary>
        /// Judges one tile of this interior for the scan: entrance and excluded tiles are
        /// left out, and so are tiles under the room-prop area floor or unreachable from an
        /// entrance. The collect (<see cref="ContinueCollect"/>) sorts the list rooms first and
        /// the scan spends its cap on that prefix, reaching past it only through
        /// <see cref="TryWidenToTransitTiles"/>.
        /// </summary>
        private static void CollectCandidate(Tile tile, List<Vector3> entrances, float strictMinArea, float relaxedMinArea)
        {
            if (tile == null || InteriorPlacementService.IsTileExcludedFromPlacement(tile))
                return;
            if (PlacementValidator.IsEntranceTile(tile, entrances))
                return;
            // Area and identity first, reachability second: both are cheap reads off the
            // tile, while the reachability verdict can cost a NavMesh path query on a cold
            // cache. Most tiles fail the cheap tests, so pay them first.
            float area = InteriorAnchorService.GetTileArea(tile);
            if (area < relaxedMinArea)
                return;

            // A real room (by tile identity, with the bounds rule as fallback) is the
            // strict candidate; a corridor, junction, stair, or catwalk is only scanned when
            // the interior has no room, or when no room can hold a container, and it
            // never outranks a room that fits.
            TileRoomVerdict verdict = TileRoomClassifierRuntime.Classify(tile, strictShape: true);
            bool isRoom = verdict.IsRoom;
            bool strictQualified = isRoom && area >= strictMinArea;

            _reachabilityChecks++;
            float entranceDistance;
            using (new MoonContractTimingScope("ShadowRaid.Place.Collect.Reachability"))
            {
                if (!InteriorAnchorService.IsTileReachableFromEntrance(tile, entrances))
                    return;
                entranceDistance = InteriorAnchorService.EstimateTileEntrancePathDistance(tile, entrances);
            }

            _scanCandidates.Add(new TileCandidate(tile, area, entranceDistance, strictQualified, isRoom));
        }

        private static BreachContainerPlacement PlaceOneContainer(
            List<TileScan> scans,
            int placementIndex,
            int widthCells,
            int[] lengthCells,
            int stripCells,
            int routeClearanceCells,
            float width,
            float height,
            float mediumLength,
            float smallLength,
            float stripMeters)
        {
            for (int attempt = 0; attempt <= MaxReservationRetries; attempt++)
            {
                _finalizeAttempts++;
                // Room-first preference, explicit because a widened scan
                // can hold transit tiles too: a transit fit is taken only when no scanned room
                // tile has one left.
                TileScan bestScan = SelectBestScan(scans, roomsOnly: true) ?? SelectBestScan(scans, roomsOnly: false);
                if (bestScan == null)
                    return null;

                BreachContainerFitCandidate fit = bestScan.BestFit;
                TileClearanceGrid grid = bestScan.Grid;
                string sizeName = ProceduralSizeNamesPreferredFirst[fit.SizeIndex];
                float lengthMeters = fit.SizeIndex == 0 ? mediumLength : smallLength;
                float floorY = grid.DominantFloorY;

                Vector3 forward = (grid.Right * fit.ForwardI + grid.Forward * fit.ForwardJ).normalized;
                Vector3 facePoint = grid.GridPoint(fit.FaceCenterI, fit.FaceCenterJ);
                Vector3 origin = new Vector3(facePoint.x, floorY, facePoint.z);
                Vector3 bodyCenterPoint = grid.GridPoint(fit.BodyCenterI, fit.BodyCenterJ);
                Vector3 bodyCenter = new Vector3(bodyCenterPoint.x, floorY, bodyCenterPoint.z);
                Vector3 stripCenter = origin + forward * (stripMeters * 0.5f);
                Quaternion rotation = Quaternion.LookRotation(forward, Vector3.up);

                var requests = new[]
                {
                    new FixtureReservationRequest(
                        $"{ReservationLabel}-{placementIndex}",
                        ReservationSource,
                        CreateVolumeFootprint(width, height, lengthMeters),
                        bodyCenter,
                        rotation),
                    new FixtureReservationRequest(
                        $"{ReservationLabel}-{placementIndex}-drill",
                        ReservationSource,
                        CreateVolumeFootprint(width, DrillStripHeightMeters, stripMeters),
                        stripCenter,
                        rotation),
                };

                // Burn the winning rectangle either way: on success the next container must not
                // re-propose it, and on conflict the retry must move somewhere new.
                PlacementGridMath.BurnRect(bestScan.Clear, grid.CellsX, fit.RectOriginI, fit.RectOriginJ, fit.RectWidth, fit.RectHeight);
                using (new MoonContractTimingScope("ShadowRaid.Place.Fit"))
                {
                    bestScan.BestFit = BreachContainerFitMath.FindBestFit(
                        bestScan.Clear,
                        grid.CellsX,
                        grid.CellsZ,
                        widthCells,
                        lengthCells,
                        stripCells,
                        TileClearanceGrid.CellSizeMeters,
                        bestScan.Doorways,
                        routeClearanceCells);
                }

                // The grid has already advanced past this rectangle. On a failed carved
                // approach, spend the next bounded retry on a different front.
                bool rejected = false;
                foreach (var previous in RejectedFronts)
                    if ((previous - origin).sqrMagnitude < 0.25f) { rejected = true; break; }
                if (rejected) continue;

                if (!FixtureReservationRegistry.TryReserveGroup(
                        requests,
                        out FixtureReservationGroup group,
                        out FixtureReservationConflict conflict))
                {
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts.ShadowRaid] Procedural container candidate in '{grid.Tile?.name}' " +
                        $"lost to an existing claim ({conflict.ToDiagnosticString()}); retrying elsewhere.");
                    continue;
                }

                return new BreachContainerPlacement
                {
                    Tile = grid.Tile,
                    TileName = grid.Tile != null ? grid.Tile.name : "<null>",
                    Position = origin,
                    Rotation = rotation,
                    SizeName = sizeName,
                    Score = fit.Score,
                    EntrancePathDistance = bestScan.EntranceDistance,
                    RouteClearanceMeters = fit.RouteClearanceCells * TileClearanceGrid.CellSizeMeters,
                    ReservationGroup = group,
                    IsReserved = true,
                };
            }

            return null;
        }

        /// <summary>
        /// Highest-scoring scan that still has a fit, after the fixture-crowding demotion;
        /// <paramref name="roomsOnly"/> restricts the choice to room tiles.
        /// </summary>
        private static TileScan SelectBestScan(List<TileScan> scans, bool roomsOnly)
        {
            TileScan bestScan = null;
            float bestEffectiveScore = 0f;
            for (int i = 0; i < scans.Count; i++)
            {
                TileScan scan = scans[i];
                if (!scan.BestFit.HasFit || (roomsOnly && !scan.IsRoom))
                    continue;
                float effectiveScore = scan.BestFit.Score - FixtureCrowdingPenalty(scan);
                if (bestScan == null || effectiveScore > bestEffectiveScore)
                {
                    bestScan = scan;
                    bestEffectiveScore = effectiveScore;
                }
            }

            return bestScan;
        }

        /// <summary>
        /// Shortfall-proportional demotion for a fit crowding an existing fixture claim; 0 when
        /// the fit's body center clears the shared separation radius (or nothing is reserved).
        /// </summary>
        private static float FixtureCrowdingPenalty(TileScan scan)
        {
            BreachContainerFitCandidate fit = scan.BestFit;
            TileClearanceGrid grid = scan.Grid;
            Vector3 bodyPoint = grid.GridPoint(fit.BodyCenterI, fit.BodyCenterJ);
            var bodyCenter = new Vector3(bodyPoint.x, grid.DominantFloorY, bodyPoint.z);
            float nearestFixture = FixtureReservationRegistry.GetNearestReservationCenterDistance(bodyCenter);
            if (nearestFixture < 0f || nearestFixture >= InteriorPlacementRequest.DefaultMinSeparationFromOtherFixturesMeters)
                return 0f;
            return FixtureCrowdingPenaltyPerMeter
                   * (InteriorPlacementRequest.DefaultMinSeparationFromOtherFixturesMeters - nearestFixture);
        }

        /// <summary>Bottom-anchored volume for the reservation registry; local +Z is the drill face.</summary>
        private static FixtureFootprint CreateVolumeFootprint(float widthMeters, float heightMeters, float depthMeters)
        {
            return new FixtureFootprint(
                Vector3.forward,
                Vector3.back,
                Vector3.up,
                new Vector3(widthMeters, heightMeters, depthMeters),
                0f,
                0f,
                0.5f,
                1.0f);
        }

        private static int CompareCandidates(TileCandidate a, TileCandidate b)
        {
            if (a.IsRoom != b.IsRoom)
                return a.IsRoom ? -1 : 1;
            if (a.StrictQualified != b.StrictQualified)
                return a.StrictQualified ? -1 : 1;

            // Shadow Raid shipping containers need generous open room space: scan larger rooms
            // before smaller ones so the 24-tile scan cap is spent on spacious tiles first.
            int byArea = b.Area.CompareTo(a.Area);
            if (byArea != 0)
                return byArea;

            int byDistance = a.EntranceDistance.CompareTo(b.EntranceDistance);
            if (byDistance != 0)
                return byDistance;

            return string.CompareOrdinal(a.Tile != null ? a.Tile.name : string.Empty, b.Tile != null ? b.Tile.name : string.Empty);
        }

        private readonly struct TileCandidate
        {
            internal readonly Tile Tile;
            internal readonly float Area;
            internal readonly float EntranceDistance;
            internal readonly bool StrictQualified;

            /// <summary>Identity verdict from <see cref="TileRoomClassifierRuntime"/>; rooms sort first and transit tiles stay at the tail of the list, which the scan enters only when the room prefix produced no fit.</summary>
            internal readonly bool IsRoom;

            internal TileCandidate(Tile tile, float area, float entranceDistance, bool strictQualified, bool isRoom)
            {
                Tile = tile;
                Area = area;
                EntranceDistance = entranceDistance;
                StrictQualified = strictQualified;
                IsRoom = isRoom;
            }
        }

        private sealed class TileScan
        {
            internal TileClearanceGrid Grid;
            internal float EntranceDistance;

            /// <summary>Room tiles win the pick outright; transit scans exist only in a widened scan.</summary>
            internal bool IsRoom;

            internal bool[] Clear;
            internal List<BreachContainerDoorwayCell> Doorways;
            internal BreachContainerFitCandidate BestFit;
        }
    }
}
