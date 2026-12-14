using System;
using System.Collections.Generic;
using System.Linq;
using DunGen;
using Y4NGZCompany.Facility.Interior.Placement;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Interior;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static bool TryGetWhistleblowerSpawnPlacement(out Vector3 position, out Quaternion rotation)
        {
            // The scan runs once per round and is pumped every frame from
            // EnsureWhistleblowerTarget; once it resolves, the answer is latched so the
            // pump and the throttled spawn decision read the same placement and neither
            // pays for it twice.
            if (_whistleblowerPlacementResolved)
            {
                position = _whistleblowerPlacementPosition;
                rotation = _whistleblowerPlacementRotation;
                return true;
            }

            position = Vector3.zero;
            rotation = Quaternion.identity;

            // The scan is metered by a per-frame millisecond budget, keeps only the best
            // candidates through a single insertion pass instead of sorting the full node set,
            // and reuses one tile snapshot for every node.
            if (!AdvanceWhistleblowerCandidateScan(out List<WhistleblowerSpawnCandidate> allCandidates, out List<Vector3> entrancePoints))
                return false;

            if (allCandidates.Count == 0)
            {
                _nextWitnessPlacementAt = Time.time + 5f;
                return false;
            }

            WhistleblowerBalanceConfig.RiskConfig risk = ContractsBootstrap.WhistleblowerBalance.ForRisk(GetCurrentRiskTier());
            float minPath = Mathf.Max(0f, risk.MinSpawnPathDistance.Value);
            float minHorizontal = Mathf.Max(0f, risk.MinSpawnHorizontalDistance.Value);
            float minDepth = Mathf.Clamp01(risk.MinSpawnTileDepth.Value);
            float topScorePercent = Mathf.Clamp(risk.TopSpawnScorePercent.Value, 0.1f, 1f);

            var distanceFiltered = allCandidates
                .Where(candidate => candidate.PathDistance >= minPath && candidate.StraightDistance >= minHorizontal)
                .ToList();
            if (distanceFiltered.Count == 0)
                distanceFiltered = allCandidates
                    .Where(candidate => candidate.PathDistance >= minPath * 0.75f || candidate.StraightDistance >= minHorizontal * 0.75f || candidate.TileDepth >= minDepth)
                    .ToList();
            if (distanceFiltered.Count == 0)
                distanceFiltered = allCandidates;

            float bestScore = distanceFiltered[0].Score;
            float deepFloor = Mathf.Max(minPath, bestScore * topScorePercent);
            var candidates = distanceFiltered
                .Where(candidate =>
                    candidate.Score >= deepFloor
                    && (candidate.PathDistance >= minPath || candidate.StraightDistance >= minHorizontal || candidate.TileDepth >= minDepth))
                .OrderByDescending(candidate => candidate.Score)
                .ToList();

            if (candidates.Count == 0)
                candidates = distanceFiltered.Take(Math.Min(8, distanceFiltered.Count)).ToList();

            // The scan validated this exact point. Re-sampling here can cross floors.
            var candidate = candidates[0];
            position = candidate.Position;
            Vector3 away = position - InteriorAnchorService.GetNearestEntrancePoint(entrancePoints, position);
            away.y = 0f;
            rotation = away.sqrMagnitude > 0.01f
                ? Quaternion.LookRotation(away.normalized, Vector3.up)
                : Quaternion.identity;
            _whistleblowerPlacementPosition = position;
            _whistleblowerPlacementRotation = rotation;
            _whistleblowerPlacementResolved = true;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Whistleblower deep spawn selected path={candidate.PathDistance:0.0}, horizontal={candidate.StraightDistance:0.0}, tileDepth={candidate.TileDepth:0.00}, score={candidate.Score:0.0}, candidates={candidates.Count}/{allCandidates.Count}.");
            return true;
        }

        private static float _nextWitnessPlacementAt;

        private static bool TryWitnessPath(Vector3 point, out float distance)
        {
            distance = float.PositiveInfinity;
            foreach (var entrance in _whistleblowerScanEntrances)
            {
                float length = InteriorAnchorService.MainEntranceDistance(entrance, point, out bool complete);
                if (complete && length < distance)
                    distance = length;
            }
            return !float.IsInfinity(distance);
        }

        private readonly struct WhistleblowerSpawnCandidate
        {
            internal WhistleblowerSpawnCandidate(
                GameObject node,
                Vector3 position,
                float pathDistance,
                float straightDistance,
                float tileDepth,
                float roomBonus)
            {
                Node = node;
                Position = position;
                PathDistance = pathDistance;
                StraightDistance = straightDistance;
                TileDepth = tileDepth;
                Score = roomBonus + pathDistance + straightDistance * 0.65f + tileDepth * 180f;
            }

            internal GameObject Node { get; }
            internal Vector3 Position { get; }
            internal float PathDistance { get; }
            internal float StraightDistance { get; }
            internal float TileDepth { get; }
            internal float Score { get; }
        }

        // Only the highest-scoring candidates can ever win: every downstream branch either
        // filters then takes the best by score, or falls back to the top eight. Keeping the
        // best 96 by insertion replaces three full sorts over the whole node set (interiors
        // routinely generate several hundred AI nodes) with one bounded pass.
        private const int WhistleblowerCandidateRetainCount = 96;
        private const float WhistleblowerScanBudgetMilliseconds = 1.5f;
        private static GameObject[] _whistleblowerScanNodes;
        private static List<WhistleblowerSpawnCandidate> _whistleblowerScanBest;
        private static List<Vector3> _whistleblowerScanEntrances;
        private static Tile[] _whistleblowerScanTiles;
        private static int _whistleblowerScanCursor;
        private static int _whistleblowerScanLastFrame = -1;
        private static bool _whistleblowerPlacementResolved;
        private static Vector3 _whistleblowerPlacementPosition;
        private static Quaternion _whistleblowerPlacementRotation = Quaternion.identity;

        private static void ResetWhistleblowerPlacementScan()
        {
            _whistleblowerScanNodes = null;
            _whistleblowerScanBest = null;
            _whistleblowerScanEntrances = null;
            _whistleblowerScanTiles = null;
            _whistleblowerScanCursor = 0;
            _whistleblowerScanLastFrame = -1;
            _nextWitnessPlacementAt = 0f;
            _whistleblowerPlacementResolved = false;
            _whistleblowerPlacementPosition = Vector3.zero;
            _whistleblowerPlacementRotation = Quaternion.identity;
        }

        /// <summary>Advances the candidate scan by one budgeted slice. Returns true only on
        /// the pass that completes it.</summary>
        private static bool AdvanceWhistleblowerCandidateScan(
            out List<WhistleblowerSpawnCandidate> candidates,
            out List<Vector3> entrancePoints)
        {
            candidates = null;
            entrancePoints = _whistleblowerScanEntrances;

            // A1->A15: multiple callers (UpdateWhistleblowerContract, GetWhistleblowerObjectives)
            // invoke EnsureWhistleblowerTarget in the same frame. Cap the scan to one 1.5 ms slice
            // per frame so one frame never spends 3-4.5 ms pumping the same node array.
            if (Time.time < _nextWitnessPlacementAt) return false;
            int frame = Time.frameCount;
            if (_whistleblowerScanLastFrame == frame)
                return false;
            _whistleblowerScanLastFrame = frame;

            if (_whistleblowerScanNodes == null)
            {
                var round = RoundManager.Instance;
                GameObject[] nodes = round?.insideAINodes;
                if (nodes == null || nodes.Length == 0 || nodes.All(node => node == null))
                    nodes = GameObject.FindGameObjectsWithTag("AINode");
                if (nodes == null || nodes.Length == 0)
                    return false;

                _whistleblowerScanNodes = nodes;
                _whistleblowerScanBest = new List<WhistleblowerSpawnCandidate>(WhistleblowerCandidateRetainCount + 1);
                _whistleblowerScanEntrances = InteriorAnchorService.GetInteriorEntrancePositions();
                _whistleblowerScanTiles = SnapshotBlackoutDungeonTiles();
                _whistleblowerScanCursor = 0;
                entrancePoints = _whistleblowerScanEntrances;
            }

            long budgetTicks = (long)(WhistleblowerScanBudgetMilliseconds
                * (System.Diagnostics.Stopwatch.Frequency / 1000.0));
            long sliceStart = System.Diagnostics.Stopwatch.GetTimestamp();

            while (_whistleblowerScanCursor < _whistleblowerScanNodes.Length)
            {
                GameObject node = _whistleblowerScanNodes[_whistleblowerScanCursor++];
                if (node != null)
                {
                    Vector3 nodePosition = node.transform.position;
                    bool sampled = NavMesh.SamplePosition(InteriorAnchorService.ResolveFloorPosition(nodePosition),
                        out NavMeshHit hit, 1.5f, NavMesh.AllAreas);
                    Tile nodeTile = sampled ? FindNearestTile(hit.position, _whistleblowerScanTiles) : null;
                    // A node inside a padded cell or a sealed/unreachable tile never becomes the
                    // witness spawn (A1-F2: prove entrance reachability via tile gate).
                    if (sampled && !InteriorPlacementService.IsTileExcludedFromPlacement(nodeTile)
                        && (nodeTile == null || InteriorAnchorService.IsTileReachableFromEntrance(nodeTile, _whistleblowerScanEntrances))
                        && TryWitnessPath(hit.position, out float pathDistance))
                    {
                        // Strongly favour real rooms over hallways/junctions so the Whistleblower
                        // hides inside actual rooms rather than open corridor intersections.
                        float roomBonus = nodeTile != null && TileRoomClassifierRuntime.IsRoom(nodeTile, strictShape: true)
                            ? 140f
                            : 0f;
                        InsertWhistleblowerCandidate(new WhistleblowerSpawnCandidate(
                            node,
                            hit.position,
                            pathDistance,
                            InteriorAnchorService.EstimateNearestHorizontalDistance(_whistleblowerScanEntrances, hit.position),
                            nodeTile != null ? InteriorAnchorService.GetTileDepth(nodeTile) : 0f,
                            roomBonus));
                    }
                }

                // At least one node per pass, then stop as soon as the budget is spent.
                if (System.Diagnostics.Stopwatch.GetTimestamp() - sliceStart >= budgetTicks)
                    break;
            }

            if (_whistleblowerScanCursor < _whistleblowerScanNodes.Length)
                return false;

            candidates = _whistleblowerScanBest;
            entrancePoints = _whistleblowerScanEntrances;
            _whistleblowerScanNodes = null;
            _whistleblowerScanBest = null;
            _whistleblowerScanTiles = null;
            _whistleblowerScanCursor = 0;
            return true;
        }

        /// <summary>Descending-score insertion into the retained best-N list.</summary>
        private static void InsertWhistleblowerCandidate(WhistleblowerSpawnCandidate candidate)
        {
            List<WhistleblowerSpawnCandidate> best = _whistleblowerScanBest;
            if (best.Count >= WhistleblowerCandidateRetainCount
                && candidate.Score <= best[best.Count - 1].Score)
            {
                return;
            }

            int index = best.Count;
            while (index > 0 && best[index - 1].Score < candidate.Score)
                index--;

            best.Insert(index, candidate);
            if (best.Count > WhistleblowerCandidateRetainCount)
                best.RemoveAt(best.Count - 1);
        }

        private static Tile[] SnapshotBlackoutDungeonTiles()
        {
            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            if (dungeon?.AllTiles == null)
                return Array.Empty<Tile>();

            var tiles = new List<Tile>(dungeon.AllTiles.Count);
            foreach (Tile tile in dungeon.AllTiles)
            {
                if (tile != null)
                    tiles.Add(tile);
            }

            return tiles.ToArray();
        }

        private static Tile FindNearestTile(Vector3 position, Tile[] tiles)
        {
            if (tiles == null || tiles.Length == 0)
                return null;

            Tile bestTile = null;
            float bestDistance = float.MaxValue;
            foreach (Tile tile in tiles)
            {
                if (tile == null)
                    continue;

                Vector3 closest = tile.Bounds.ClosestPoint(position);
                float distance = Vector3.SqrMagnitude(closest - position);
                if (distance >= bestDistance)
                    continue;

                bestDistance = distance;
                bestTile = tile;
            }

            return bestTile;
        }
    }
}
