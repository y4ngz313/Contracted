using System;
using System.Collections.Generic;
using System.Linq;
using DunGen;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
using Y4NGZCore.Diagnostics;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        internal static bool TryBuildBlackoutApprovedDungeonPool(RoundManager round, out IntWithRarity[] pool, out string reason)
            => TryBuildBlackoutApprovedDungeonPool(round, round?.currentLevel, StartOfRound.Instance?.currentLevel, out pool, out reason);

        /// <summary>The Blackout Audit pool from <paramref name="flowLevel"/>'s native flows, kept by
        /// <paramref name="eligibilityLevel"/>'s interior config.</summary>
        internal static bool TryBuildBlackoutApprovedDungeonPool(
            RoundManager round,
            SelectableLevel flowLevel,
            SelectableLevel eligibilityLevel,
            out IntWithRarity[] pool,
            out string reason)
        {
            pool = null;
            reason = "no RoundManager/current level";
            if (round == null || flowLevel == null || round.dungeonFlowTypes == null || round.dungeonFlowTypes.Length == 0)
                return false;

            IntWithRarity[] original = flowLevel.dungeonFlowTypes;
            List<ApprovedFlowCandidate> candidateInputs = null;
            var ambienceById = new Dictionary<int, LevelAmbienceLibrary>();
            if (original != null && original.Length > 0)
            {
                candidateInputs = new List<ApprovedFlowCandidate>(original.Length);
                foreach (var entry in original)
                {
                    if (entry == null)
                        continue;

                    candidateInputs.Add(new ApprovedFlowCandidate(entry.id, entry.rarity));
                    if (!ambienceById.ContainsKey(entry.id))
                        ambienceById[entry.id] = entry.overrideLevelAmbience;
                }
            }

            List<ApprovedFlowCandidate> preFiltered = ApprovedDungeonFlowPoolRule.BuildBlackoutPool(
                candidateInputs,
                round.dungeonFlowTypes.Length,
                IsDungeonFlowBlackoutCapable,
                isAllowedByContractConfig: null,
                out bool usedMoonNativePool,
                out _);

            if (preFiltered.Count == 0)
            {
                reason = "no blackout-approved dungeon flows were found";
                return false;
            }

            var entries = new List<IntWithRarity>(preFiltered.Count);
            for (int i = 0; i < preFiltered.Count; i++)
            {
                ApprovedFlowCandidate c = preFiltered[i];
                ambienceById.TryGetValue(c.Id, out LevelAmbienceLibrary ambience);
                entries.Add(new IntWithRarity(c.Id, c.Rarity, ambience));
            }

            string filterReason;
            entries = FilterDungeonFlowsForContract(round, eligibilityLevel, MoonContractType.BlackoutAudit, entries, out filterReason);
            if (entries.Count == 0)
            {
                reason = $"all blackout-approved dungeon flows were filtered by contract interior config: {filterReason}";
                return false;
            }

            pool = entries.ToArray();
            string source = usedMoonNativePool ? "moon-native approved flow(s)" : "global approved fallback flow(s)";
            reason = $"{source}: {string.Join(", ", entries.Select(entry => GetDungeonFlowName(round, entry.id)))}";
            if (!string.IsNullOrWhiteSpace(filterReason))
                reason += $"; {filterReason}";
            return true;
        }

        // Blackout is assignable when the moon can generate a Blackout-capable interior: a) with no interior list,
        // interior 0 is capable; b) when an entry has a rarity above 0, such an entry is capable; c) when none has, any
        // entry is capable. A negative rarity counts as 0. Rule c is reached only for a moon a "-Name" Special Moons
        // entry keeps in the roll.
        private static bool IsBlackoutAssignableForLevel(SelectableLevel level)
        {
            if (level == null)
                return false;

            IntWithRarity[] flows = level.dungeonFlowTypes;
            if (flows == null || flows.Length == 0)
            {
                if (IsDungeonFlowBlackoutCapable(0))
                    return true;
            }
            else
            {
                bool anyPositive = false;
                for (int i = 0; i < flows.Length && !anyPositive; i++)
                    anyPositive = flows[i] != null && flows[i].rarity > 0;

                for (int i = 0; i < flows.Length; i++)
                {
                    IntWithRarity flow = flows[i];
                    if (flow == null || (anyPositive && flow.rarity <= 0))
                        continue;
                    if (IsDungeonFlowBlackoutCapable(flow.id))
                        return true;
                }
            }

            ContractsBootstrap.Log?.LogDebug($"[MoonContracts] Blackout Audit unavailable on {level.PlanetName}: interior list holds no Blackout-capable interior.");
            return false;
        }

        // The scan's answer per interior, keyed by the flow object because the dungeon type
        // id indexes a list mods fill. Each clear has its own reason:
        // - ResetRunState drops it with the rest of the run's state.
        // - The Blackout landing clear in MoonContractPatches: every peer scans at landing, because the
        //   host's cache holds answers from its orbit roll and a client has none.
        // - The clears around tile injection (before a Shadow Raid apply, at the restore after floor
        //   generation and in its finalizers): an injected tile can add lights, so an answer from
        //   before or after the injection is stale.
        private static readonly Dictionary<DunGen.Graph.DungeonFlow, bool> BlackoutFlowScans =
            new Dictionary<DunGen.Graph.DungeonFlow, bool>();

        internal static void ClearBlackoutFlowScanCache() => BlackoutFlowScans.Clear();

        private static bool IsDungeonFlowBlackoutCapable(int dungeonTypeId)
        {
            var round = RoundManager.Instance;
            if (round?.dungeonFlowTypes == null || dungeonTypeId < 0 || dungeonTypeId >= round.dungeonFlowTypes.Length)
                return false;

            var mapType = round.dungeonFlowTypes[dungeonTypeId];
            var flow = mapType?.dungeonFlow;
            if (flow == null)
                return false;

            if (BlackoutFlowScans.TryGetValue(flow, out bool cached))
                return cached;

            var stats = new BlackoutFlowStats();
            ScanDungeonFlowForPoweredLights(flow, stats);

            bool capable = stats.PoweredLightPrefabs > 0
                && (stats.PoweredLightAnimators > 0 || stats.PoweredLights > 0);
            BlackoutFlowScans[flow] = capable;
            return capable;
        }

        private static void ScanDungeonFlowForPoweredLights(DunGen.Graph.DungeonFlow flow, BlackoutFlowStats stats)
        {
            if (flow == null)
                return;

            if (flow.Lines != null)
            {
                foreach (var line in flow.Lines)
                {
                    if (line?.DungeonArchetypes == null)
                        continue;

                    foreach (var archetype in line.DungeonArchetypes)
                        ScanArchetypeForPoweredLights(archetype, stats);
                }
            }

            if (flow.TileInjectionRules != null)
            {
                foreach (var rule in flow.TileInjectionRules)
                {
                    if (rule != null)
                        ScanTileSetForPoweredLights(rule.TileSet, stats);
                }
            }
        }

        private static void ScanArchetypeForPoweredLights(DungeonArchetype archetype, BlackoutFlowStats stats)
        {
            if (archetype == null)
                return;

            ScanTileSetsForPoweredLights(archetype.TileSets, stats);
            ScanTileSetsForPoweredLights(archetype.BranchStartTileSets, stats);
            ScanTileSetsForPoweredLights(archetype.BranchCapTileSets, stats);
        }

        private static void ScanTileSetsForPoweredLights(IEnumerable<TileSet> tileSets, BlackoutFlowStats stats)
        {
            if (tileSets == null)
                return;

            foreach (var tileSet in tileSets)
                ScanTileSetForPoweredLights(tileSet, stats);
        }

        private static void ScanTileSetForPoweredLights(TileSet tileSet, BlackoutFlowStats stats)
        {
            if (tileSet?.TileWeights?.Weights == null)
                return;

            foreach (var chance in tileSet.TileWeights.Weights)
            {
                GameObject prefab = chance?.Value;
                if (prefab == null || !stats.SeenPrefabs.Add(prefab))
                    continue;

                CountPrefabPoweredLights(prefab, stats);
            }
        }

        private static void CountPrefabPoweredLights(GameObject prefab, BlackoutFlowStats stats)
        {
            if (prefab == null)
                return;

            bool prefabHasPoweredLight = false;
            Transform[] children = prefab.GetComponentsInChildren<Transform>(true);
            foreach (var child in children)
            {
                if (child == null || !HasTag(child.gameObject, "PoweredLight"))
                    continue;

                prefabHasPoweredLight = true;
                if (child.GetComponentInChildren<Animator>(true) != null)
                    stats.PoweredLightAnimators++;

                var lights = child.GetComponentsInChildren<Light>(true);
                foreach (var light in lights)
                {
                    if (light != null && !HasTag(light.gameObject, "IndirectLightSource"))
                        stats.PoweredLights++;
                }
            }

            if (prefabHasPoweredLight)
                stats.PoweredLightPrefabs++;
        }

        private static bool HasTag(GameObject obj, string tag)
        {
            if (obj == null)
                return false;

            try
            {
                return obj.CompareTag(tag);
            }
            catch (Exception e)
            {
                if (LogGate.Once("Contracted.Blackout.tag." + tag, LogScope.Session))
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blackout] CompareTag('{tag}') threw {e.GetType().Name}: {e.Message}; the tag counts as absent, so interior flows can look like they have no powered lights and Blackout Audit may be unavailable; "
                        + "check that this Lethal Company version still defines the tag.");
                }

                return false;
            }
        }
    }
}
