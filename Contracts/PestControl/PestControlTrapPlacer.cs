using System;
using System.Collections;
using System.Collections.Generic;
using DunGen;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCompany.Facility.Interior.Placement;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// Host-side probe that finds an OPEN patch of floor big enough to hold the Pest Control
    /// suspended corral trap. It scores every qualifying room tile in the facility for the
    /// largest open square, with a small bonus for distance from the nearest entrance (main
    /// or fire exit) and no minimum distance (#1702).
    ///
    /// It runs strictly after dungeon generation and the NavMesh bake (see
    /// docs/interior-placement/02-round-lifecycle-order-matters.md step 5) because the NavMesh gate is what
    /// guarantees monsters can walk onto the platform. It never hard-fails: if no tile
    /// can host the minimum footprint, the best sub-minimum square is
    /// returned flagged best-effort, so a later phase can decide whether to shrink the trap
    /// or fall back.
    ///
    /// Phase 1 constants live here; Phase 5 moves them to config.
    /// </summary>
    internal static partial class PestControlTrapPlacer
    {
        // --- placement constants (Phase 5: config) -------------------------------
        internal const float MinFootprintMeters = PestControlPlacementMath.MinFootprintMeters;
        internal const float MaxFootprintMeters = PestControlPlacementMath.MaxFootprintMeters;
        /// <summary>Aliases the shared grid's cell size; the probe's math must never drift from it.</summary>
        internal const float CellSizeMeters = TileClearanceGrid.CellSizeMeters;

        /// <summary>
        /// Derived, not chosen: the assembly decides what it needs (margin + winch rig + the
        /// shortest usable cage + the walk-under gap) and the probe rejects anything shorter.
        /// The old hand-picked 3.5 m let the probe win tiles the trap could not physically be
        /// built in. Raising it to ~4.33 m shrinks the eligible tile set, which is the honest
        /// trade -- a tile that cannot fit the rig was never a real candidate.
        /// </summary>
        internal const float MinCeilingMeters = PestControlTrapAssembler.RequiredCeilingMeters;
        internal const float MinTileAreaSquareMeters = 30f;

        /// <summary>Registry label the trap footprint is claimed under.</summary>
        internal const string ReservationLabel = "pest-control-trap";

        internal const string ReservationSource = "pest-control-probe";

        /// <summary>Reserved volume height — the corral's suspended rest position lives inside it.</summary>
        internal const float TrapVolumeHeightMeters = 3.5f;

        /// <summary>Burn-and-retry attempts when the winning square collides with an existing reservation.</summary>
        private const int MaxReservationRetries = 6;

        /// <summary>A cell whose floor sits further than this from the tile's dominant floor plane is not the same surface.</summary>
        private const float FloorPlaneToleranceMeters = 0.25f;

        /// <summary>Clutter box reaches from the floor to roughly head height — anything in there blocks the trap.</summary>
        private const float ClutterProbeHeightMeters = 2.0f;

        /// <summary>How far up the ceiling ray reaches. Anything beyond is treated as this height.</summary>
        private const float CeilingProbeMeters = 9.0f;

        // --- tile scoring ---------------------------------------------------------
        // The weights and the formula live in PestControlPlacementMath so the regression
        // project exercises the same code. The mirrored constants there are pinned here: a
        // mismatch divides by zero at compile time.

        /// <summary>Shared radius so the probe and Engine A agree on what "spread apart" means.</summary>
        private const float FixtureSeparationMeters = InteriorPlacementRequest.DefaultMinSeparationFromOtherFixturesMeters;

        private const int MirroredFixtureSeparationGuard =
            1 / (FixtureSeparationMeters == PestControlPlacementMath.FixtureSeparationMeters ? 1 : 0);

        private const int MirroredGridCellGuard =
            1 / (CellSizeMeters == PestControlPlacementMath.GridCellMeters ? 1 : 0);

        /// <summary>A ring row this blocked counts as a wall for the opposite-pair plug test.</summary>
        private const float PlugBlockedFraction = 0.8f;

        /// <summary>Candidate score lines carried into the log and the debug summary.</summary>
        private const int ScoreBoardDepth = 3;

        private const float NavSampleRadiusMeters = 0.5f;

        /// <summary>Caps total tiles scanned per probe; the frame budget depends on it staying small.</summary>
        private const int MaxTilesScanned = PestControlPlacementMath.MaxTilesScanned;

        private const double FrameBudgetMilliseconds = 3.0;

        private static readonly Collider[] OverlapBuffer = new Collider[16];

        /// <summary>
        /// Cell classification thresholds handed to the shared <see cref="TileClearanceGrid"/>.
        /// The values are this probe's own constants, so extraction changed nothing.
        /// </summary>
        private static readonly TileClearanceGridSettings GridSettings = new TileClearanceGridSettings
        {
            MinCeilingMeters = MinCeilingMeters,
            CeilingProbeMeters = CeilingProbeMeters,
            ClutterProbeHeightMeters = ClutterProbeHeightMeters,
            FloorPlaneToleranceMeters = FloorPlaneToleranceMeters,
            NavSampleRadiusMeters = NavSampleRadiusMeters,
            FrameBudgetMilliseconds = FrameBudgetMilliseconds,
        };

        internal static PestControlTrapPlacement LastResult { get; private set; }

        /// <summary>
        /// Budgeted variant for eventual contract use — time-sliced to ~3 ms/frame, matching
        /// InteriorPlacementService's spawn budget.
        /// </summary>
        internal static IEnumerator ResolveBudgeted(Action<PestControlTrapPlacement> onComplete, bool reserveOnSuccess = false)
        {
            IEnumerator probe = RunProbe(true, reserveOnSuccess, result => { LastResult = result; onComplete?.Invoke(result); });
            while (probe.MoveNext())
                yield return probe.Current;
        }

        /// <summary>Synchronous variant for the debug command; drains the same enumerator in one frame.</summary>
        internal static bool TryResolveImmediate(out PestControlTrapPlacement result, bool reserveOnSuccess = false)
        {
            PestControlTrapPlacement captured = null;
            IEnumerator probe = RunProbe(false, reserveOnSuccess, value => captured = value);
            while (probe.MoveNext())
            {
            }

            LastResult = captured;
            result = captured;
            if (result != null && result.HasResult)
                TryFinalizePlacementAccessories(result, out _);
            return result != null && result.HasResult;
        }

        /// <summary>
        /// Bottom-anchored square volume the trap occupies. Height covers the corral at its
        /// suspended rest position, which is why it matches the probe's ceiling guarantee.
        /// </summary>
        internal static FixtureFootprint CreateTrapFootprint(float sideMeters)
        {
            return CreateTrapFootprint(sideMeters, MinCeilingMeters);
        }

        internal static FixtureFootprint CreateTrapFootprint(float sideMeters, float heightMeters)
        {
            return new FixtureFootprint(
                Vector3.forward,
                Vector3.back,
                Vector3.up,
                new Vector3(sideMeters, Mathf.Max(MinCeilingMeters, heightMeters), sideMeters),
                0f,
                0f,
                0.5f,
                1.0f);
        }

        /// <summary>Claims the resolved footprint. Idempotent: re-claiming the same OBB reuses the entry.</summary>
        internal static bool TryReservePlacement(PestControlTrapPlacement placement)
        {
            if (placement == null || !placement.HasResult)
                return false;

            if (placement.IsReserved && placement.ReservationGroup.IsValid)
                return true;

            bool finalized = TryFinalizePlacementAccessories(placement, out string finalizeFailure);
            bool productionValid = finalized && placement.IsProductionValid;
            FixtureReservationGroup group = default;
            FixtureReservationConflict conflict = default;
            bool reserved = productionValid
                            && FixtureReservationRegistry.TryReserveGroup(
                                BuildReservationRequests(placement),
                                out group,
                                out conflict);
            if (!reserved)
            {
                placement.IsReserved = false;
                placement.ReservationGroup = default;

                string rejection;
                if (!productionValid)
                {
                    List<string> reasons = placement.GetProductionRejectionReasons();
                    if (!string.IsNullOrWhiteSpace(finalizeFailure) && !reasons.Contains(finalizeFailure))
                        reasons.Add(finalizeFailure);
                    rejection = reasons.Count > 0 ? string.Join("; ", reasons) : "production-validation-failed";
                }
                else
                {
                    rejection = conflict.ToDiagnosticString();
                }

                placement.ReservationStatus = "REJECTED " + rejection;
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.PestControl] Trap reservation rejected: {rejection}.");
                return false;
            }

            placement.ReservationGroup = group;
            placement.IsReserved = true;
            placement.ReservationStatus = $"held ({group.Count} volumes, {placement.FootprintMeters:0.00}m cage x " +
                                          $"{placement.CeilingClearanceMeters:0.00}m high)";
            return true;
        }

        internal static bool ReleaseReservation(PestControlTrapPlacement placement)
        {
            if (placement == null || !placement.IsReserved)
                return false;

            bool released = FixtureReservationRegistry.Release(placement.ReservationGroup);

            placement.IsReserved = false;
            placement.ReservationGroup = default;
            placement.ReservationStatus = released ? "released" : "not-reserved";
            return released;
        }

        /// <summary>
        /// The open-area probe. Production hands in <paramref name="rankedSites"/> to receive every
        /// qualifying scan, the winner first and the rest by score (#1702 S16), and logs its own
        /// single summary once a site is decided, so the probe writes no summary for that call.
        /// </summary>
        private static IEnumerator RunProbe(
            bool budgeted,
            bool reserveOnSuccess,
            Action<PestControlTrapPlacement> onComplete,
            List<TileScan> rankedSites = null)
        {
            var result = new PestControlTrapPlacement();
            var frame = Stopwatch.StartNew();

            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            if (dungeon?.AllTiles == null || dungeon.AllTiles.Count == 0)
            {
                ContractsBootstrap.Log?.LogWarning("[MoonContracts.PestControl] Placement probe ran with no generated dungeon.");
                onComplete?.Invoke(result);
                yield break;
            }

            List<Vector3> entrances = InteriorAnchorService.GetInteriorEntrancePositions();
            result.EntranceCount = entrances != null ? entrances.Count : 0;
            var candidates = new List<TileCandidate>(dungeon.AllTiles.Count);
            for (int i = 0; i < dungeon.AllTiles.Count; i++)
            {
                // Charged at the top of the body, not after a successful add: the filters below
                // cost NavMesh work of their own, so a dungeon whose tiles are mostly rejected
                // used to run the whole loop without ever reaching the yield.
                if (budgeted && frame.Elapsed.TotalMilliseconds >= FrameBudgetMilliseconds)
                {
                    frame.Restart();
                    yield return null;
                }

                Tile tile = dungeon.AllTiles[i];
                if (tile == null || InteriorPlacementService.IsTileExcludedFromPlacement(tile))
                    continue;

                // Cheapest filter first: the footprint test is arithmetic on bounds the tile
                // already carries, while the reachability verdict can cost a path query.
                Bounds bounds = tile.Bounds;
                if (Mathf.Min(bounds.size.x, bounds.size.z) < MinFootprintMeters)
                    continue;

                float area = InteriorAnchorService.GetTileArea(tile);
                if (area < MinTileAreaSquareMeters)
                    continue;

                // The lever stand is walked from a facility entrance, which a tile only the
                // mineshaft lift reaches can never pass.
                if (!InteriorAnchorService.IsTileReachableWithoutLift(tile, entrances))
                    continue;

                candidates.Add(new TileCandidate(
                    tile,
                    InteriorAnchorService.EstimateTileEntrancePathDistance(tile, entrances),
                    area,
                    TileRoomClassifierRuntime.IsRoom(tile, strictShape: true)));
            }

            // #686 / A6-F15: the trap belongs in a room first, but transit tiles are held in
            // reserve instead of discarded upfront so a tight interior whose rooms all fail
            // height/clutter checks still gets a bounded fallback pass over transit tiles.
            var roomCandidates = new List<TileCandidate>(candidates.Count);
            var transitCandidates = new List<TileCandidate>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].IsRoom)
                    roomCandidates.Add(candidates[i]);
                else
                    transitCandidates.Add(candidates[i]);
            }

            List<TileCandidate> primaryCandidates = roomCandidates.Count > 0 ? roomCandidates : transitCandidates;
            if (roomCandidates.Count == 0 && transitCandidates.Count > 0)
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.PestControl] No room tile in this interior; the trap probe will consider {transitCandidates.Count} transit tile(s).");

            result.TilesConsidered = primaryCandidates.Count;

            // Biggest rooms first, so the scan budget reaches far large rooms before near small
            // ones. Distance never decides whether a tile is scanned (#1702).
            var scanOrder = new List<PestControlScanCandidate>(primaryCandidates.Count);
            for (int i = 0; i < primaryCandidates.Count; i++)
            {
                TileCandidate candidate = primaryCandidates[i];
                scanOrder.Add(new PestControlScanCandidate(
                    candidate.Tile != null ? candidate.Tile.name : string.Empty,
                    candidate.AreaSquareMeters,
                    candidate.EntranceDistance,
                    i));
            }

            PestControlPlacementMath.OrderForScan(scanOrder);

            var allScans = new List<TileScan>(primaryCandidates.Count);
            var qualifying = new List<TileScan>(primaryCandidates.Count);
            TileScan biggest = null;

            // One pass, no entrance-distance ring: every scanned tile is scored and the best
            // qualifying total wins, near or far.
            for (int i = 0; i < scanOrder.Count; i++)
            {
                if (result.TilesScanned >= MaxTilesScanned)
                    break;

                TileCandidate candidate = primaryCandidates[scanOrder[i].Key];
                var scan = new TileScan();
                IEnumerator scanRoutine = ScanTile(candidate, budgeted, frame, scan);
                while (scanRoutine.MoveNext())
                    yield return scanRoutine.Current;

                allScans.Add(scan);
                result.TilesScanned++;
                result.CellsSampled += scan.CellsSampled;
                result.CellsClear += scan.CellsClear;
                result.Rejections.Accumulate(scan.Rejections);
                ScoreTile(scan);

                if (biggest == null || scan.SquareCells > biggest.SquareCells)
                    biggest = scan;

                if (PestControlPlacementMath.MeetsMinimum(scan.Fit.SquareSideMeters))
                    qualifying.Add(scan);
            }

            // A6-F15: if rooms existed but none qualified, fall back to a bounded pass over the
            // reserved transit tiles before giving up on the interior.
            if (qualifying.Count == 0 && roomCandidates.Count > 0 && transitCandidates.Count > 0)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.PestControl] None of {result.TilesScanned} scanned room tile(s) fit the trap; widening to up to 10 of {transitCandidates.Count} transit tile(s).");
                var transitOrder = new List<PestControlScanCandidate>(transitCandidates.Count);
                for (int i = 0; i < transitCandidates.Count; i++)
                {
                    TileCandidate candidate = transitCandidates[i];
                    transitOrder.Add(new PestControlScanCandidate(
                        candidate.Tile != null ? candidate.Tile.name : string.Empty,
                        candidate.AreaSquareMeters,
                        candidate.EntranceDistance,
                        i));
                }
                PestControlPlacementMath.OrderForScan(transitOrder);
                result.TilesConsidered += transitCandidates.Count;
                int transitCap = Mathf.Min(transitOrder.Count, 10);
                for (int i = 0; i < transitCap; i++)
                {
                    TileCandidate candidate = transitCandidates[transitOrder[i].Key];
                    var scan = new TileScan();
                    IEnumerator scanRoutine = ScanTile(candidate, budgeted, frame, scan);
                    while (scanRoutine.MoveNext())
                        yield return scanRoutine.Current;

                    allScans.Add(scan);
                    result.TilesScanned++;
                    result.CellsSampled += scan.CellsSampled;
                    result.CellsClear += scan.CellsClear;
                    result.Rejections.Accumulate(scan.Rejections);
                    ScoreTile(scan);

                    if (biggest == null || scan.SquareCells > biggest.SquareCells)
                        biggest = scan;

                    if (PestControlPlacementMath.MeetsMinimum(scan.Fit.SquareSideMeters))
                        qualifying.Add(scan);
                }
            }

            if (qualifying.Count > 0)
            {
                var fits = new List<PestControlTileFit>(qualifying.Count);
                for (int i = 0; i < qualifying.Count; i++)
                    fits.Add(qualifying[i].Fit);

                int winnerIndex = PestControlPlacementMath.SelectWinner(fits);
                if (winnerIndex >= 0)
                {
                    TileScan winner = qualifying[winnerIndex];
                    qualifying.Sort(CompareByScoreDescending);
                    BuildScoreBoard(result, qualifying);
                    if (rankedSites != null)
                    {
                        // The winner leads whatever the sort did with it, so candidate #1 is always
                        // the site SelectWinner chose; the rest keep the scoreboard's order.
                        rankedSites.Clear();
                        rankedSites.Add(winner);
                        for (int i = 0; i < qualifying.Count; i++)
                        {
                            if (!ReferenceEquals(qualifying[i], winner))
                                rankedSites.Add(qualifying[i]);
                        }
                    }

                    Apply(result, winner, meetsMinimum: true);
                    if (reserveOnSuccess)
                        TryReservePlacement(result);
                    if (rankedSites == null)
                        LogResult(result);
                    onComplete?.Invoke(result);
                    yield break;
                }
            }

            if (biggest != null && biggest.SquareCells > 0)
            {
                // Best-effort still goes through the score, so the reported scoreboard and the
                // applied tile can never disagree; `biggest` is only the fallback if scoring
                // somehow produced nothing usable.
                allScans.Sort(CompareByScoreDescending);
                BuildScoreBoard(result, allScans);

                TileScan chosen = biggest;
                for (int i = 0; i < allScans.Count; i++)
                {
                    if (allScans[i].SquareCells <= 0)
                        continue;

                    chosen = allScans[i];
                    break;
                }

                Apply(result, chosen, meetsMinimum: false);
                if (reserveOnSuccess)
                    TryReservePlacement(result);
            }

            if (rankedSites == null)
                LogResult(result);
            onComplete?.Invoke(result);
        }

        private static int CompareByScoreDescending(TileScan a, TileScan b)
        {
            int byScore = b.Score.Total.CompareTo(a.Score.Total);
            if (byScore != 0)
                return byScore;

            return string.CompareOrdinal(a.Tile != null ? a.Tile.name : string.Empty, b.Tile != null ? b.Tile.name : string.Empty);
        }

        private static void BuildScoreBoard(PestControlTrapPlacement result, List<TileScan> ranked)
        {
            result.ScoreBoard.Clear();
            int depth = Mathf.Min(ScoreBoardDepth, ranked.Count);
            for (int i = 0; i < depth; i++)
            {
                TileScan scan = ranked[i];
                if (scan.SquareCells <= 0)
                    continue;

                result.ScoreBoard.Add(scan.Score.Describe(scan.Tile != null ? scan.Tile.name : "<null>"));
            }
        }

        /// <summary>
        /// Turns a completed scan into a comparable score through <see cref="PestControlPlacementMath"/>,
        /// the one formula the tests share. Square size dominates, but openness around and
        /// within the tile is what stops the trap from being planned into a corridor.
        /// </summary>
        private static void ScoreTile(TileScan scan)
        {
            float nearestFixture = scan.SquareCells > 0
                ? FixtureReservationRegistry.GetNearestReservationCenterDistance(scan.SquareCenter)
                : float.PositiveInfinity;

            var fit = new PestControlTileFit(
                scan.Tile != null ? scan.Tile.name : string.Empty,
                scan.SquareCells * CellSizeMeters,
                scan.BorderClearFraction,
                scan.PlugsOppositeWalls,
                scan.MedianCeiling,
                scan.ClearFraction,
                scan.AspectRatio,
                scan.EntranceDistance,
                nearestFixture);

            scan.Fit = fit;
            scan.Score = new PestControlTileScore
            {
                SquareSideMeters = Mathf.Min(fit.SquareSideMeters, MaxFootprintMeters),
                BorderClearFraction = fit.BorderClearFraction,
                PlugsOppositeWalls = fit.PlugsOppositeWalls,
                MedianCeilingMeters = fit.MedianCeilingMeters,
                ClearFraction = fit.ClearFraction,
                AspectRatio = fit.AspectRatio,
                EntranceDistance = fit.EntranceDistanceMeters,
                Total = PestControlPlacementMath.Total(in fit)
            };
        }

        private static void Apply(PestControlTrapPlacement result, TileScan scan, bool meetsMinimum)
        {
            result.HasResult = true;
            result.Tile = scan.Tile;
            result.TileName = scan.Tile != null ? scan.Tile.name : "<null>";
            result.Center = scan.SquareCenter;
            result.Yaw = scan.Yaw;
            result.FootprintMeters = Mathf.Min(scan.SquareCells * CellSizeMeters, MaxFootprintMeters);
            result.EntrancePathDistance = scan.EntranceDistance;
            // Read now, before this rig's own claim exists, so the log shows how far the winner
            // sits from the fixtures that were already placed.
            result.NearestClaimMeters = scan.SquareCells > 0
                ? FixtureReservationRegistry.GetNearestReservationCenterDistance(scan.SquareCenter)
                : float.PositiveInfinity;
            result.MeetsMinimumFootprint = meetsMinimum;
            result.IsBestEffort = !meetsMinimum;
            result.Cells = scan.Cells;
            result.CeilingClearanceMeters = scan.MinCeiling;
            result.MedianCeilingMeters = scan.MedianCeiling;
            result.Score = scan.Score.Total;
        }

        private static string FormatNearestClaim(float meters)
        {
            return float.IsNaN(meters) || float.IsInfinity(meters) || meters < 0f
                ? "none"
                : meters.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "m";
        }

        /// <summary>
        /// Lays a CELL_SIZE grid over the tile in the tile's own local axes (so the grid and
        /// the final yaw are square to the room) via the shared <see cref="TileClearanceGrid"/>,
        /// then takes the largest inscribed square of clear cells. The cell classification
        /// (floor-plane vote, ceiling, clutter, NavMesh) lives in the grid; this probe keeps
        /// its scoring, inscribed-square DP, and reservation retry.
        /// </summary>
        private static IEnumerator ScanTile(TileCandidate candidate, bool budgeted, Stopwatch frame, TileScan scan)
        {
            Tile tile = candidate.Tile;
            Bounds bounds = tile.Bounds;

            scan.Tile = tile;
            scan.EntranceDistance = candidate.EntranceDistance;

            Vector3 size = bounds.size;
            float spanX = Mathf.Max(0.01f, Mathf.Min(size.x, size.z));
            float spanZ = Mathf.Max(0.01f, Mathf.Max(size.x, size.z));
            scan.AspectRatio = spanZ / spanX;

            var grid = new TileClearanceGrid();
            IEnumerator build = TileClearanceGrid.Build(tile, GridSettings, budgeted, frame, grid);
            while (build.MoveNext())
                yield return build.Current;

            scan.Yaw = grid.Yaw;
            if (grid.CellCount <= 0 || !grid.HasFloorPlane)
                yield break;

            Quaternion tileRotation = grid.TileRotation;
            Vector3 right = grid.Right;
            Vector3 forward = grid.Forward;
            Vector3 pivot = grid.Pivot;
            int cellsX = grid.CellsX;
            int cellsZ = grid.CellsZ;
            int cellCount = grid.CellCount;
            Vector3[] floorPoints = grid.FloorPoints;
            float[] ceilings = grid.Ceilings;
            float dominantFloorY = grid.DominantFloorY;
            scan.DominantFloorY = dominantFloorY;

            var rejections = new PestControlCellRejection[cellCount];
            for (int index = 0; index < cellCount; index++)
                rejections[index] = ToRejection(grid.States[index]);

            scan.CellsSampled = cellCount;

            // Largest inscribed square of clear cells (classic DP over the boolean grid), then a
            // registry check on the WINNING square only. Querying FixtureReservationRegistry per
            // cell would cost thousands of OBB/SAT tests per tile; burning the overlapped cells and
            // re-running the DP costs at most MaxReservationRetries queries plus one square's worth.
            var dp = new int[cellCount];
            int bestSide = 0;
            int bestEndI = 0;
            int bestEndJ = 0;
            bool reservationClear = false;
            for (int attempt = 0; attempt <= MaxReservationRetries; attempt++)
            {
                FindLargestSquare(rejections, dp, cellsX, cellsZ, out bestSide, out bestEndI, out bestEndJ);
                if (bestSide == 0)
                {
                    reservationClear = true;
                    break;
                }

                int attemptOriginI = bestEndI - bestSide + 1;
                int attemptOriginJ = bestEndJ - bestSide + 1;
                Vector3 attemptCenter = pivot
                                        + right * ((attemptOriginI + bestSide * 0.5f) * CellSizeMeters)
                                        + forward * ((attemptOriginJ + bestSide * 0.5f) * CellSizeMeters);
                attemptCenter = new Vector3(attemptCenter.x, dominantFloorY, attemptCenter.z);

                if (!BurnReservedCells(
                        rejections,
                        floorPoints,
                        cellsX,
                        tileRotation,
                        dominantFloorY,
                        bestSide,
                        attemptOriginI,
                        attemptOriginJ,
                        attemptCenter))
                {
                    reservationClear = true;
                    break;
                }
            }

            // Retry budget exhausted with a still-conflicting square: drop the tile rather than
            // hand back a footprint that overlaps someone else's claim.
            if (!reservationClear)
                bestSide = 0;

            scan.Cells = new List<PestControlCellSample>(cellCount);
            int inTileCells = 0;
            for (int index = 0; index < cellCount; index++)
            {
                if (rejections[index] != PestControlCellRejection.OutsideTile)
                    inTileCells++;

                if (rejections[index] == PestControlCellRejection.Clear)
                    scan.CellsClear++;
                else
                    scan.Rejections.Add(rejections[index]);
            }

            scan.ClearFraction = inTileCells > 0 ? scan.CellsClear / (float)inTileCells : 0f;
            scan.SquareCells = bestSide;
            if (bestSide > 0)
            {
                int originI = bestEndI - bestSide + 1;
                int originJ = bestEndJ - bestSide + 1;
                Vector3 center = pivot
                                 + right * ((originI + bestSide * 0.5f) * CellSizeMeters)
                                 + forward * ((originJ + bestSide * 0.5f) * CellSizeMeters);
                scan.SquareCenter = new Vector3(center.x, dominantFloorY, center.z);

                MeasureSquareCeiling(ceilings, grid.CeilingHits, rejections, cellsX, bestSide, originI, originJ, scan);
                MeasureSquareBorder(rejections, cellsX, cellsZ, bestSide, originI, originJ, scan);

                for (int j = originJ; j <= bestEndJ; j++)
                {
                    for (int i = originI; i <= bestEndI; i++)
                        dp[j * cellsX + i] = -1;
                }
            }

            for (int index = 0; index < cellCount; index++)
            {
                scan.Cells.Add(new PestControlCellSample
                {
                    Center = floorPoints[index],
                    Rejection = rejections[index],
                    InChosenSquare = dp[index] == -1,
                    CeilingHeight = ceilings[index]
                });
            }
        }

        private static void MeasureSquareCeiling(
            float[] ceilings,
            bool[] ceilingHits,
            PestControlCellRejection[] rejections,
            int cellsX,
            int side,
            int originI,
            int originJ,
            TileScan scan)
        {
            var samples = new List<float>(side * side);
            float min = float.MaxValue;
            for (int j = originJ; j < originJ + side; j++)
            {
                for (int i = originI; i < originI + side; i++)
                {
                    int index = j * cellsX + i;
                    if (rejections[index] != PestControlCellRejection.Clear)
                        continue;

                    float value = ceilings[index];
                    // Do not reward open/unroofed cells (missed >9m ray) with maximum ceiling score;
                    // cap their median contribution to MinCeilingMeters so real roofed rooms win.
                    bool hasRealCeiling = ceilingHits == null || (index < ceilingHits.Length && ceilingHits[index]);
                    samples.Add(hasRealCeiling ? value : MinCeilingMeters);
                    if (value < min)
                        min = value;
                }
            }

            if (samples.Count == 0)
            {
                scan.MinCeiling = MinCeilingMeters;
                scan.MedianCeiling = MinCeilingMeters;
                return;
            }

            samples.Sort();
            scan.MinCeiling = min;
            scan.MedianCeiling = samples[samples.Count / 2];
        }

        /// <summary>
        /// Measures the one-cell ring around the chosen square. A fully clear ring means the trap
        /// stands in open space; a ring blocked on an opposite pair of sides means the square
        /// spans the room wall-to-wall, which is the corridor-plug shape we now penalize.
        /// </summary>
        private static void MeasureSquareBorder(
            PestControlCellRejection[] rejections,
            int cellsX,
            int cellsZ,
            int side,
            int originI,
            int originJ,
            TileScan scan)
        {
            int total = 0;
            int clear = 0;
            var sideClear = new int[4];
            var sideTotal = new int[4];

            for (int step = 0; step < side; step++)
            {
                AccumulateBorderCell(rejections, cellsX, cellsZ, originI + step, originJ - 1, 0, sideClear, sideTotal, ref total, ref clear);
                AccumulateBorderCell(rejections, cellsX, cellsZ, originI + step, originJ + side, 1, sideClear, sideTotal, ref total, ref clear);
                AccumulateBorderCell(rejections, cellsX, cellsZ, originI - 1, originJ + step, 2, sideClear, sideTotal, ref total, ref clear);
                AccumulateBorderCell(rejections, cellsX, cellsZ, originI + side, originJ + step, 3, sideClear, sideTotal, ref total, ref clear);
            }

            scan.BorderClearFraction = total > 0 ? clear / (float)total : 0f;
            scan.PlugsOppositeWalls =
                IsSideBlocked(sideClear, sideTotal, 0) && IsSideBlocked(sideClear, sideTotal, 1)
                || IsSideBlocked(sideClear, sideTotal, 2) && IsSideBlocked(sideClear, sideTotal, 3);
        }

        private static void AccumulateBorderCell(
            PestControlCellRejection[] rejections,
            int cellsX,
            int cellsZ,
            int i,
            int j,
            int sideIndex,
            int[] sideClear,
            int[] sideTotal,
            ref int total,
            ref int clear)
        {
            total++;
            sideTotal[sideIndex]++;

            // Off-grid counts as blocked: the square already reaches the edge of the tile there.
            if (i < 0 || j < 0 || i >= cellsX || j >= cellsZ)
                return;

            if (rejections[j * cellsX + i] != PestControlCellRejection.Clear)
                return;

            clear++;
            sideClear[sideIndex]++;
        }

        private static bool IsSideBlocked(int[] sideClear, int[] sideTotal, int index)
        {
            if (sideTotal[index] <= 0)
                return true;

            float blocked = 1f - sideClear[index] / (float)sideTotal[index];
            return blocked >= PlugBlockedFraction;
        }

        private static void FindLargestSquare(
            PestControlCellRejection[] rejections,
            int[] dp,
            int cellsX,
            int cellsZ,
            out int bestSide,
            out int bestEndI,
            out int bestEndJ)
        {
            bestSide = 0;
            bestEndI = 0;
            bestEndJ = 0;

            for (int j = 0; j < cellsZ; j++)
            {
                for (int i = 0; i < cellsX; i++)
                {
                    int index = j * cellsX + i;
                    if (rejections[index] != PestControlCellRejection.Clear)
                    {
                        dp[index] = 0;
                        continue;
                    }

                    if (i == 0 || j == 0)
                    {
                        dp[index] = 1;
                    }
                    else
                    {
                        int left = dp[j * cellsX + (i - 1)];
                        int down = dp[(j - 1) * cellsX + i];
                        int diagonal = dp[(j - 1) * cellsX + (i - 1)];
                        dp[index] = Mathf.Min(Mathf.Min(left, down), diagonal) + 1;
                    }

                    if (dp[index] <= bestSide)
                        continue;

                    bestSide = dp[index];
                    bestEndI = i;
                    bestEndJ = j;
                }
            }
        }

        /// <summary>
        /// Returns true when the candidate square overlapped a live reservation and cells were
        /// burned, meaning the DP must run again.
        /// </summary>
        private static bool BurnReservedCells(
            PestControlCellRejection[] rejections,
            Vector3[] floorPoints,
            int cellsX,
            Quaternion tileRotation,
            float dominantFloorY,
            int side,
            int originI,
            int originJ,
            Vector3 squareCenter)
        {
            float footprint = Mathf.Min(side * CellSizeMeters, MaxFootprintMeters);
            if (!FixtureReservationRegistry.TryGetConflict(
                    CreateTrapFootprint(footprint),
                    squareCenter,
                    tileRotation,
                    out _))
                return false;

            FixtureFootprint cellFootprint = CreateTrapFootprint(CellSizeMeters);
            bool burnedAny = false;
            for (int j = originJ; j < originJ + side; j++)
            {
                for (int i = originI; i < originI + side; i++)
                {
                    int index = j * cellsX + i;
                    if (rejections[index] != PestControlCellRejection.Clear)
                        continue;

                    Vector3 cellFloor = new Vector3(floorPoints[index].x, dominantFloorY, floorPoints[index].z);
                    if (!FixtureReservationRegistry.TryGetConflict(cellFootprint, cellFloor, tileRotation, out _))
                        continue;

                    rejections[index] = PestControlCellRejection.Reserved;
                    burnedAny = true;
                }
            }

            if (burnedAny)
                return true;

            // The claim clips the square's padding but no single cell centre; burn the whole square
            // so the retry cannot keep proposing the same footprint.
            for (int j = originJ; j < originJ + side; j++)
            {
                for (int i = originI; i < originI + side; i++)
                {
                    int index = j * cellsX + i;
                    if (rejections[index] == PestControlCellRejection.Clear)
                        rejections[index] = PestControlCellRejection.Reserved;
                }
            }

            return true;
        }

        /// <summary>Maps a shared grid cell state onto this probe's tally/visualization enum.</summary>
        private static PestControlCellRejection ToRejection(TileClearanceCellState state)
        {
            switch (state)
            {
                case TileClearanceCellState.OutsideTile: return PestControlCellRejection.OutsideTile;
                case TileClearanceCellState.NoFloor: return PestControlCellRejection.NoFloor;
                case TileClearanceCellState.FloorPlane: return PestControlCellRejection.FloorPlane;
                case TileClearanceCellState.Ceiling: return PestControlCellRejection.Ceiling;
                case TileClearanceCellState.Clutter: return PestControlCellRejection.Clutter;
                case TileClearanceCellState.NavMesh: return PestControlCellRejection.NavMesh;
                default: return PestControlCellRejection.Clear;
            }
        }

        private static bool HasClutter(Vector3 floor, Quaternion tileRotation, Collider floorCollider, int mask)
        {
            Vector3 center = floor + Vector3.up * (ClutterProbeHeightMeters * 0.5f + 0.05f);
            var halfExtents = new Vector3(CellSizeMeters * 0.45f, ClutterProbeHeightMeters * 0.5f, CellSizeMeters * 0.45f);
            InteriorAnchorService.RecordPhysicsQuery();
            int hits = Physics.OverlapBoxNonAlloc(center, halfExtents, OverlapBuffer, tileRotation, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < hits; i++)
            {
                Collider hit = OverlapBuffer[i];
                if (hit == null || ReferenceEquals(hit, floorCollider))
                    continue;

                return true;
            }

            return false;
        }

        /// <summary>
        /// Writes the <c>PEST_PLACEMENT</c> summary and its scoreboard. The probe's own call (the
        /// diagnostic entry points) reports the pre-accessory verdict. Production calls it once,
        /// after the site is decided, with <paramref name="decision"/> (its candidate, volume and
        /// lever tokens), and the verdict is then the final production one.
        /// </summary>
        private static void LogResult(
            PestControlTrapPlacement result,
            string decision = null,
            bool requireReservation = false)
        {
            if (!result.HasResult)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.PestControl] PEST_PLACEMENT no-result tilesConsidered={result.TilesConsidered} " +
                    $"tilesScanned={result.TilesScanned} cells={result.CellsSampled} rejects[{result.Rejections}] " +
                    $"entrances={result.EntranceCount}" +
                    (decision != null ? " top=none " + decision : string.Empty));
                return;
            }

            PestControlTrapAssembler.DeriveCageMetrics(
                result.CeilingClearanceMeters,
                out float cageHeight,
                out float restBottom,
                out float postHeight);

            // "pre-accessory", not "production", on the probe's own line, because that runs inside
            // the probe — before TryFinalizePlacementAccessories has walked the lever outset ladder
            // or the lamp ring. The lever pose is still unresolved there, so that line reports
            // REJECTED [lever-floor-unavailable] on runs that go on to place and spawn perfectly.
            // The production line is written after finalization and carries the real verdict.
            string verdict = decision != null
                ? "production=" + result.BuildProductionValiditySummary(requireReservation)
                : "pre-accessory=" + result.BuildProductionValiditySummary();
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] PEST_PLACEMENT source='{result.PlacementSource}' " +
                $"{verdict} tile='{result.TileName}' score={result.Score:0.0} " +
                $"center=({result.Center.x:0.0},{result.Center.y:0.0},{result.Center.z:0.0}) " +
                $"footprint={result.FootprintMeters:0.00}m yaw={result.Yaw:0.0} " +
                $"ceiling=min{result.CeilingClearanceMeters:0.00}m/med{result.MedianCeilingMeters:0.00}m " +
                $"cage={cageHeight:0.00}m rest={restBottom:0.00}m posts={postHeight:0.00}m " +
                $"top={CageTopMeters(cageHeight, restBottom, postHeight):0.00}m " +
                $"entrancePath={result.EntrancePathDistance:0.0}m " +
                $"tilesConsidered={result.TilesConsidered} tilesScanned={result.TilesScanned} " +
                $"cells={result.CellsSampled} clear={result.CellsClear} rejects[{result.Rejections}] " +
                $"entrances={result.EntranceCount} nearestClaim={FormatNearestClaim(result.NearestClaimMeters)} " +
                $"{(result.MeetsMinimumFootprint ? "meets-minimum" : "BEST-EFFORT")}" +
                (decision != null ? " " + decision : string.Empty));

            if (result.ScoreBoard == null)
                return;

            for (int i = 0; i < result.ScoreBoard.Count; i++)
            {
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.PestControl] PEST_PLACEMENT_CAND #{i + 1} {result.ScoreBoard[i]}");
            }
        }

        private readonly struct TileCandidate
        {
            internal readonly Tile Tile;
            internal readonly float EntranceDistance;
            internal readonly float AreaSquareMeters;

            /// <summary>#686: identity verdict from <see cref="TileRoomClassifierRuntime"/>; transit tiles are dropped whenever any room exists.</summary>
            internal readonly bool IsRoom;

            internal TileCandidate(Tile tile, float entranceDistance, float areaSquareMeters, bool isRoom)
            {
                Tile = tile;
                EntranceDistance = entranceDistance;
                AreaSquareMeters = areaSquareMeters;
                IsRoom = isRoom;
            }
        }

        private sealed class TileScan
        {
            internal Tile Tile;
            internal float EntranceDistance;
            internal float Yaw;
            internal float DominantFloorY;
            internal int SquareCells;
            internal Vector3 SquareCenter;
            internal int CellsSampled;
            internal int CellsClear;
            internal float ClearFraction;
            internal float AspectRatio = 1f;
            internal float MinCeiling = MinCeilingMeters;
            internal float MedianCeiling = MinCeilingMeters;
            internal float BorderClearFraction;
            internal bool PlugsOppositeWalls;
            internal PestControlTileScore Score;
            internal PestControlTileFit Fit;
            internal PestControlRejectionTally Rejections;
            internal List<PestControlCellSample> Cells = new List<PestControlCellSample>();
        }
    }
}
