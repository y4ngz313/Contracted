using System;
using System.Collections.Generic;
using System.Linq;
using DunGen;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
using Y4NGZCompany.Facility.Interior;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static readonly List<BlackoutBreakerSpawnCurveOverride> BlackoutBreakerSpawnCurveOverrides =
            new List<BlackoutBreakerSpawnCurveOverride>();
        private static IndoorMapHazard[] _blackoutOriginalIndoorMapHazards;
        private static SelectableLevel _blackoutOriginalIndoorMapHazardsLevel;

        private static int _blackoutOriginalIncreasedMapHazardSpawnRateIndex = int.MinValue;
        private static int _blackoutBreakerMapObjectMarkerCount = -1;
        private static int _blackoutBreakerSyncedSourceCount = -1;

        internal static int GetBlackoutBreakerCountForCurrentMoon()
        {
            return Mathf.Clamp(ContractsBootstrap.BlackoutBalance.ForRisk(GetCurrentRiskTier()).BreakerCount.Value, 1, 3);
        }

        internal static bool TryPrepareBlackoutVanillaBreakerSpawns(RoundManager round, out string reason)
        {
            RestoreBlackoutVanillaBreakerSpawnCurves(round);
            reason = "not a Blackout Audit round";
            if (round?.currentLevel == null)
            {
                reason = "round/current level unavailable";
                return false;
            }

            if (GetCurrentContract() != MoonContractType.BlackoutAudit)
                return false;

            int targetCount = GetBlackoutBreakerCountForCurrentMoon();
            RecordBlackoutBreakerSpawnSourceCounts();

            IndoorMapHazard[] hazards = round.currentLevel.indoorMapHazards ?? Array.Empty<IndoorMapHazard>();

            int hazardIndex = -1;
            IndoorMapHazard breakerHazard = null;
            for (int i = 0; i < hazards.Length; i++)
            {
                IndoorMapHazard hazard = hazards[i];
                if (!IsBreakerBoxHazard(hazard))
                    continue;

                hazardIndex = i;
                breakerHazard = hazard;
                break;
            }

            if (breakerHazard == null)
            {
                if (!TryCreateBlackoutBreakerHazardFromSpawnMarkers(round, out breakerHazard, out reason))
                    return false;

                _blackoutOriginalIndoorMapHazards = round.currentLevel.indoorMapHazards;
                _blackoutOriginalIndoorMapHazardsLevel = round.currentLevel;
                hazards = hazards.Concat(new[] { breakerHazard }).ToArray();
                round.currentLevel.indoorMapHazards = hazards;
                hazardIndex = hazards.Length - 1;
            }

            BlackoutBreakerSpawnCurveOverrides.Add(new BlackoutBreakerSpawnCurveOverride
            {
                Hazard = breakerHazard,
                OriginalCurve = breakerHazard.numberToSpawn
            });
            breakerHazard.numberToSpawn = AnimationCurve.Constant(0f, 1f, targetCount);

            if (round.increasedMapHazardSpawnRateIndex == hazardIndex)
            {
                _blackoutOriginalIncreasedMapHazardSpawnRateIndex = round.increasedMapHazardSpawnRateIndex;
                round.increasedMapHazardSpawnRateIndex = -1;
            }

            reason = $"forcing vanilla breaker hazard count to {targetCount}";
            return true;
        }

        private static void RecordBlackoutBreakerSpawnSourceCounts()
        {
            _blackoutBreakerMapObjectMarkerCount = CountBlackoutBreakerMapObjectMarkers();
            _blackoutBreakerSyncedSourceCount = CountBlackoutBreakerSyncedSources();
        }

        private static int CountBlackoutBreakerMapObjectMarkers()
        {
            RandomMapObject[] markers = UnityEngine.Object.FindObjectsOfType<RandomMapObject>();
            if (markers == null || markers.Length == 0)
                return 0;

            int count = 0;
            foreach (RandomMapObject marker in markers)
            {
                if (marker?.spawnablePrefabs == null)
                    continue;

                if (marker.spawnablePrefabs.Any(IsBreakerBoxPrefab))
                    count++;
            }

            return count;
        }

        private static int CountBlackoutBreakerSyncedSources()
        {
            return CollectBlackoutBreakerSyncedMarkers().Count;
        }

        private static List<SpawnSyncedObject> CollectBlackoutBreakerSyncedMarkers()
        {
            var markers = new List<SpawnSyncedObject>();
            SpawnSyncedObject[] sources = UnityEngine.Object.FindObjectsOfType<SpawnSyncedObject>();
            if (sources == null)
                return markers;

            foreach (SpawnSyncedObject source in sources)
            {
                if (source != null && IsBreakerBoxPrefab(source.spawnPrefab))
                    markers.Add(source);
            }

            return markers;
        }

        /// <summary>
        /// Per-marker detail for the capability audit: vanilla spawns one breaker per synced
        /// marker, so a marker with no live breaker beside it is a mount the mod can claim.
        /// Logging the pairing is what proves (or disproves) that 1:1 relationship on flows we
        /// have never captured.
        /// </summary>
        private static string DescribeBlackoutBreakerSyncedMarkers(IReadOnlyList<BreakerBox> liveBreakers)
        {
            List<SpawnSyncedObject> markers = CollectBlackoutBreakerSyncedMarkers();
            if (markers.Count == 0)
                return "<none>";

            var parts = new List<string>(markers.Count);
            for (int i = 0; i < markers.Count; i++)
            {
                Transform marker = markers[i]?.transform;
                if (marker == null)
                    continue;

                Vector3 position = marker.position;
                bool claimed = liveBreakers != null
                    && HasBlackoutBreakerNear(liveBreakers, position, BlackoutBreakerMarkerMatchRadius);
                Tile tile = FindBlackoutTileForPosition(position);
                parts.Add($"[{i}] pos=({position.x:0.0},{position.y:0.0},{position.z:0.0}) tile='{(tile != null ? tile.name : "<none>")}' live={claimed}");
            }

            return parts.Count > 0 ? string.Join(" ", parts) : "<none>";
        }

        private static bool HasBlackoutBreakerNear(IReadOnlyList<BreakerBox> breakers, Vector3 position, float radius)
        {
            if (breakers == null)
                return false;

            float radiusSqr = radius * radius;
            for (int i = 0; i < breakers.Count; i++)
            {
                BreakerBox breaker = breakers[i];
                if (breaker == null || breaker.transform == null)
                    continue;
                if ((breaker.transform.position - position).sqrMagnitude <= radiusSqr)
                    return true;
            }

            return false;
        }

        private static void LogBlackoutBreakerCapabilityAudit(
            int targetCount,
            int vanillaCount,
            int actualCount,
            int effectiveCount,
            int fallbackSpawned,
            IReadOnlyList<BreakerBox> breakers)
        {
            // Three Info lines nobody reads during play, each of which pays for
            // itself in work: a RandomMapObject scan, a SpawnSyncedObject scan, a
            // FindBlackoutTileForPosition tile walk and a TryResolveFloorPosition raycast per
            // breaker and per marker — on the landed frame, on every machine. The whole audit
            // costs nothing unless the diagnostics switch asked for it.
            if (ContractsBootstrap.PerformanceTimingLogging?.Value != true)
                return;

            int markerCount = _blackoutBreakerMapObjectMarkerCount >= 0
                ? _blackoutBreakerMapObjectMarkerCount
                : CountBlackoutBreakerMapObjectMarkers();
            int syncedSourceCount = _blackoutBreakerSyncedSourceCount >= 0
                ? _blackoutBreakerSyncedSourceCount
                : CountBlackoutBreakerSyncedSources();
            string flowName = GetCurrentBlackoutDungeonFlowName();

            ContractsBootstrap.Log?.LogDebug(
                $"[MoonContracts] Blackout breaker capability audit: {GetCurrentContractDebugContext()}, flow='{flowName}', target={targetCount}, mapObjectMarkers={markerCount}, syncedSources={syncedSourceCount}, vanillaBreakers={vanillaCount}, fallbackSpawned={fallbackSpawned}, actualBreakers={actualCount}, effectiveZones={effectiveCount}, supportsTwo={effectiveCount >= 2}, supportsThree={effectiveCount >= 3}.");
            ContractsBootstrap.Log?.LogDebug(
                $"[MoonContracts] Blackout breaker synced markers: {DescribeBlackoutBreakerSyncedMarkers(breakers)}.");
            ContractsBootstrap.Log?.LogDebug(
                $"[MoonContracts] Blackout breaker boxes: {DescribeBlackoutBreakers(breakers)}.");
        }

        private static string DescribeBlackoutBreakers(IReadOnlyList<BreakerBox> breakers)
        {
            if (breakers == null || breakers.Count == 0)
                return "<none>";

            var parts = new List<string>(breakers.Count);
            for (int i = 0; i < breakers.Count; i++)
            {
                BreakerBox breaker = breakers[i];
                if (breaker == null || breaker.transform == null)
                    continue;

                Vector3 position = breaker.transform.position;
                Tile tile = FindBlackoutTileForPosition(position);
                bool spawnedByBlackout = breaker.name != null
                    && breaker.name.StartsWith(BlackoutFallbackBreakerNamePrefix, StringComparison.Ordinal);
                string floor = InteriorAnchorService.TryResolveFloorPosition(position + Vector3.up * 0.75f, out Vector3 floorPoint)
                    ? $"{position.y - floorPoint.y:0.00}"
                    : "<no-floor>";
                parts.Add($"[{i}] name='{breaker.name}' pos=({position.x:0.0},{position.y:0.0},{position.z:0.0}) tile='{(tile != null ? tile.name : "<none>")}' aboveFloor={floor} modSpawned={spawnedByBlackout}");
            }

            return parts.Count > 0 ? string.Join(" ", parts) : "<none>";
        }

        private static string GetCurrentBlackoutDungeonFlowName()
        {
            RoundManager round = RoundManager.Instance;
            if (round != null && round.currentDungeonType >= 0)
                return GetDungeonFlowName(round, round.currentDungeonType);

            try
            {
                return round?.dungeonGenerator?.Generator?.DungeonFlow?.name ?? "<unknown>";
            }
            catch
            {
                return "<unknown>";
            }
        }

        internal static void RestoreBlackoutVanillaBreakerSpawnCurves(RoundManager round = null)
        {
            for (int i = 0; i < BlackoutBreakerSpawnCurveOverrides.Count; i++)
            {
                BlackoutBreakerSpawnCurveOverride restore = BlackoutBreakerSpawnCurveOverrides[i];
                if (restore?.Hazard == null)
                    continue;

                restore.Hazard.numberToSpawn = restore.OriginalCurve;
            }

            BlackoutBreakerSpawnCurveOverrides.Clear();
            if (_blackoutOriginalIndoorMapHazardsLevel != null
                && round?.currentLevel == _blackoutOriginalIndoorMapHazardsLevel)
            {
                round.currentLevel.indoorMapHazards = _blackoutOriginalIndoorMapHazards;
            }

            _blackoutOriginalIndoorMapHazards = null;
            _blackoutOriginalIndoorMapHazardsLevel = null;
            // NEW-27f: destroy any temporary fallback IndoorMapHazardType ScriptableObject so rounds do not leak it.
            if (_blackoutTemporaryHazardType != null)
            {
                UnityEngine.Object.Destroy(_blackoutTemporaryHazardType);
                _blackoutTemporaryHazardType = null;
            }
            if (round != null && _blackoutOriginalIncreasedMapHazardSpawnRateIndex != int.MinValue)
            {
                round.increasedMapHazardSpawnRateIndex = _blackoutOriginalIncreasedMapHazardSpawnRateIndex;
                _blackoutOriginalIncreasedMapHazardSpawnRateIndex = int.MinValue;
            }
        }

        private static IndoorMapHazardType _blackoutTemporaryHazardType;

        private static bool TryCreateBlackoutBreakerHazardFromSpawnMarkers(
            RoundManager round,
            out IndoorMapHazard hazard,
            out string reason)
        {
            hazard = null;
            reason = "no breaker-capable vanilla map-object markers found";
            GameObject prefab = FindBlackoutBreakerSpawnPrefab();
            if (prefab == null)
                return false;

            if (_blackoutTemporaryHazardType != null)
                UnityEngine.Object.Destroy(_blackoutTemporaryHazardType);
            var hazardType = ScriptableObject.CreateInstance<IndoorMapHazardType>();
            _blackoutTemporaryHazardType = hazardType;
            hazardType.name = "BlackoutAuditTemporaryBreakerHazard";
            hazardType.prefabToSpawn = prefab;
            if (!TryCopyBlackoutBreakerHazardTemplate(hazardType)
                && !TryCopyBlackoutBreakerSpawnableMapObjectTemplate(round?.currentLevel, prefab, hazardType))
            {
                ApplyDefaultBlackoutBreakerHazardFlags(hazardType);
            }

            hazard = new IndoorMapHazard
            {
                hazardType = hazardType,
                numberToSpawn = AnimationCurve.Constant(0f, 1f, 0f)
            };
            reason = $"temporary vanilla breaker hazard from spawn marker prefab '{prefab.name}'";
            return true;
        }

        private static GameObject FindBlackoutBreakerSpawnPrefab()
        {
            RandomMapObject[] markers = UnityEngine.Object.FindObjectsOfType<RandomMapObject>();
            if (markers != null)
            {
                foreach (RandomMapObject marker in markers)
                {
                    if (marker?.spawnablePrefabs == null)
                        continue;

                    foreach (GameObject prefab in marker.spawnablePrefabs)
                    {
                        if (IsBreakerBoxPrefab(prefab))
                            return prefab;
                    }
                }
            }

            SelectableLevel level = RoundManager.Instance?.currentLevel;
            if (level?.spawnableMapObjects != null)
            {
                foreach (SpawnableMapObject mapObject in level.spawnableMapObjects)
                {
                    if (IsBreakerBoxPrefab(mapObject?.prefabToSpawn))
                        return mapObject.prefabToSpawn;
                }
            }

            return null;
        }

        private static bool TryCopyBlackoutBreakerHazardTemplate(IndoorMapHazardType destination)
        {
            IndoorMapHazardType[] templates = Resources.FindObjectsOfTypeAll<IndoorMapHazardType>();
            if (templates == null)
                return false;

            foreach (IndoorMapHazardType template in templates)
            {
                if (template == null || !IsBreakerBoxPrefab(template.prefabToSpawn))
                    continue;

                CopyBlackoutBreakerHazardFlags(destination, template);
                return true;
            }

            return false;
        }

        private static bool TryCopyBlackoutBreakerSpawnableMapObjectTemplate(
            SelectableLevel level,
            GameObject prefab,
            IndoorMapHazardType destination)
        {
            if (level?.spawnableMapObjects == null)
                return false;

            foreach (SpawnableMapObject template in level.spawnableMapObjects)
            {
                if (template == null || template.prefabToSpawn != prefab)
                    continue;

                destination.spawnFacingAwayFromWall = template.spawnFacingAwayFromWall;
                destination.spawnFacingWall = template.spawnFacingWall;
                destination.spawnWithBackToWall = template.spawnWithBackToWall;
                destination.spawnWithBackFlushAgainstWall = template.spawnWithBackFlushAgainstWall;
                destination.requireDistanceBetweenSpawns = template.requireDistanceBetweenSpawns;
                destination.disallowSpawningNearEntrances = template.disallowSpawningNearEntrances;
                return true;
            }

            return false;
        }

        private static void CopyBlackoutBreakerHazardFlags(IndoorMapHazardType destination, IndoorMapHazardType source)
        {
            destination.spawnFacingAwayFromWall = source.spawnFacingAwayFromWall;
            destination.spawnFacingWall = source.spawnFacingWall;
            destination.spawnWithBackToWall = source.spawnWithBackToWall;
            destination.spawnWithBackFlushAgainstWall = source.spawnWithBackFlushAgainstWall;
            destination.requireDistanceBetweenSpawns = source.requireDistanceBetweenSpawns;
            destination.disallowSpawningNearEntrances = source.disallowSpawningNearEntrances;
            destination.allowInMineshaft = source.allowInMineshaft;
        }

        private static void ApplyDefaultBlackoutBreakerHazardFlags(IndoorMapHazardType hazardType)
        {
            hazardType.spawnFacingAwayFromWall = true;
            hazardType.spawnFacingWall = false;
            hazardType.spawnWithBackToWall = true;
            hazardType.spawnWithBackFlushAgainstWall = true;
            hazardType.requireDistanceBetweenSpawns = true;
            hazardType.disallowSpawningNearEntrances = true;
            hazardType.allowInMineshaft = true;
        }

        private static bool IsBreakerBoxHazard(IndoorMapHazard hazard)
        {
            GameObject prefab = hazard?.hazardType?.prefabToSpawn;
            return IsBreakerBoxPrefab(prefab);
        }

        private static bool IsBreakerBoxPrefab(GameObject prefab)
        {
            return prefab != null
                && (prefab.GetComponent<BreakerBox>() != null
                    || prefab.GetComponentInChildren<BreakerBox>(true) != null);
        }
    }
}
