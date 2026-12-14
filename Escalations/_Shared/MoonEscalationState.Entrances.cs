using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Moons;
namespace Y4NGZCompany.Escalations._Shared
{
    internal static partial class MoonEscalationState
    {
        private static Vector3 FindOutsideMainEntrancePosition()
        {
            EntranceTeleport best = FindEntrance(entrance => entrance.entranceId == 0 && entrance.isEntranceToBuilding)
                ?? FindEntrance(entrance => entrance.entranceId == 0);
            if (best != null)
                return best.entrancePoint != null ? best.entrancePoint.position : best.transform.position;

            try
            {
                return RoundManager.FindMainEntrancePosition();
            }
            catch (Exception e)
            {
                if (LogGate.Once("Contracted.Blacksite.mainEntranceLookupFailed"))
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blacksite] Vanilla main-entrance lookup failed: {e.Message}; " +
                        "the ship's position stands in for the outside main entrance this round; check the moon's EntranceTeleport objects.");
                }
                return StartOfRound.Instance?.elevatorTransform != null ? StartOfRound.Instance.elevatorTransform.position : Vector3.zero;
            }
        }

        // Also the Payload placer's main door (PayloadCartPlacer), which names the main-entrance room from it.
        internal static Vector3 FindInsideMainEntrancePosition()
        {
            Vector3 outsideMain = FindOutsideMainEntrancePosition();
            EntranceTeleport best = FindEntrance(entrance => entrance.entranceId == 0 && !entrance.isEntranceToBuilding)
                ?? FindEntrance(entrance => entrance.entranceId == 0);
            if (best != null)
            {
                Vector3 position = best.entrancePoint != null ? best.entrancePoint.position : best.transform.position;
                if (IsLikelyInteriorPosition(position, outsideMain))
                    return position;
            }

            GameObject[] nodes = RoundManager.Instance?.insideAINodes;
            if (nodes != null && nodes.Length > 0)
            {
                GameObject nearest = nodes
                    .Where(node => node != null)
                    .OrderBy(node => HorizontalDistance(node.transform.position, outsideMain))
                    .FirstOrDefault();
                if (nearest != null)
                {
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Main interior entrance teleport unavailable; using nearest inside AI node {nearest.transform.position}.");
                    return nearest.transform.position;
                }
            }

            ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Main interior entrance could not be resolved; falling back to outside main {outsideMain}.");
            return outsideMain;
        }

        private static Vector3 FindInsideFireExitPosition(Vector3 fallback, out int matchedEntranceId)
        {
            EntranceTeleport best = FindEntrance(entrance => entrance.entranceId != 0 && !entrance.isEntranceToBuilding, fallback, farthest: true);
            if (best != null)
            {
                matchedEntranceId = best.entranceId;
                return best.entrancePoint != null ? best.entrancePoint.position : best.transform.position;
            }

            matchedEntranceId = -1;
            GameObject[] nodes = RoundManager.Instance?.insideAINodes;
            if (nodes != null && nodes.Length > 0)
            {
                GameObject farthest = nodes
                    .Where(node => node != null)
                    .OrderByDescending(node => HorizontalDistance(node.transform.position, fallback))
                    .FirstOrDefault();
                if (farthest != null)
                    return farthest.transform.position;
            }

            return fallback;
        }

        private static bool IsLikelyInteriorPosition(Vector3 position, Vector3 outsideReference)
        {
            if (position.y < -40f)
                return true;
            if (outsideReference.y < -40f)
                return position.y < outsideReference.y + 8f;
            return position.y < outsideReference.y - 25f;
        }

        private static Vector3[] FindInteriorClearRoute(Vector3 insideMain, Vector3 insideFireExit)
        {
            var route = new List<Vector3>();
            GameObject[] nodes = RoundManager.Instance?.insideAINodes;
            if (nodes != null && nodes.Length > 0)
            {
                Vector3 mainToFire = (insideFireExit - insideMain).WithY(0f);
                float routeLength = Mathf.Max(1f, mainToFire.magnitude);
                Vector3 routeDirection = routeLength > 0.01f ? mainToFire.normalized : Vector3.forward;

                var candidates = nodes
                    .Where(node => node != null)
                    .Select(node => node.transform.position)
                    .Where(pos => HorizontalDistance(pos, insideMain) > 16f)
                    .Select(pos =>
                    {
                        Vector3 fromMain = (pos - insideMain).WithY(0f);
                        float projected = Vector3.Dot(fromMain, routeDirection);
                        float progress = Mathf.Clamp01(projected / routeLength);
                        float fireDistance = HorizontalDistance(pos, insideFireExit);
                        return new { Position = pos, Progress = progress, FireDistance = fireDistance };
                    })
                    .Where(candidate => candidate.Progress > 0.18f && candidate.Progress < 0.95f)
                    .OrderBy(candidate => candidate.Progress)
                    .ToList();

                foreach (float targetProgress in new[] { 0.28f, 0.52f, 0.76f })
                {
                    var selected = candidates
                        .Where(candidate => route.All(existing => HorizontalDistance(existing, candidate.Position) > 12f))
                        .OrderBy(candidate => Mathf.Abs(candidate.Progress - targetProgress))
                        .ThenBy(candidate => candidate.FireDistance)
                        .FirstOrDefault();
                    if (selected != null)
                        route.Add(ResolveNavMeshPosition(selected.Position, 10f));
                }
            }

            if (route.Count == 0 || HorizontalDistance(route[route.Count - 1], insideFireExit) > 5f)
                route.Add(ResolveNavMeshPosition(insideFireExit, 10f));

            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Interior clear route has {route.Count} point(s): {string.Join(" -> ", route.Select(p => p.ToString()))}.");
            return route.ToArray();
        }

        private static Vector3 FindOutsideFireExitPosition(Vector3 fallback, Vector3 interiorFireExit, int matchedEntranceId = -1)
        {
            // A9-F6: pair the outside fire exit by entranceId (or linked exitScript) rather than
            // cross-space Euclidean distance between the interior and exterior worlds.
            EntranceTeleport best = null;
            if (matchedEntranceId > 0)
            {
                best = FindEntrance(entrance => entrance.entranceId == matchedEntranceId && entrance.isEntranceToBuilding);
            }

            if (best == null)
            {
                best = FindEntrance(entrance => entrance.entranceId != 0 && entrance.isEntranceToBuilding, fallback, farthest: false);
            }

            if (best != null)
                return best.entrancePoint != null ? best.entrancePoint.position : best.transform.position;
            return fallback;
        }

        /// <summary>The scene's entrances from <see cref="RoundEntranceCache"/>. The Blacksite trigger
        /// frame resolves four entrance positions from one scan; a scan, when the cache needs one, is
        /// timed as Blacksite.EntranceSweep.</summary>
        private static EntranceTeleport[] GetEntrances()
        {
            if (RoundEntranceCache.TryGet(out EntranceTeleport[] entrances))
                return entrances;

            using (new MoonContractTimingScope("Blacksite.EntranceSweep"))
                return RoundEntranceCache.Rescan();
        }

        private static EntranceTeleport FindEntrance(Func<EntranceTeleport, bool> predicate)
        {
            return GetEntrances()
                .Where(entrance => entrance != null)
                .Where(predicate)
                .OrderBy(entrance => entrance.entranceId)
                .FirstOrDefault();
        }

        private static EntranceTeleport FindEntrance(Func<EntranceTeleport, bool> predicate, Vector3 reference, bool farthest)
        {
            var ordered = GetEntrances()
                .Where(entrance => entrance != null)
                .Where(predicate);

            return farthest
                ? ordered.OrderByDescending(entrance => HorizontalDistance(GetEntrancePosition(entrance), reference)).FirstOrDefault()
                : ordered.OrderBy(entrance => HorizontalDistance(GetEntrancePosition(entrance), reference)).FirstOrDefault();
        }

        private static Vector3 GetEntrancePosition(EntranceTeleport entrance)
        {
            if (entrance == null)
                return Vector3.zero;
            return entrance.entrancePoint != null ? entrance.entrancePoint.position : entrance.transform.position;
        }
    }
}
