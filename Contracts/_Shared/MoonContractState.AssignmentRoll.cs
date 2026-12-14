using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Moons;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static Dictionary<string, List<string>> _constellationMoonMap;
        private static DateTime _constellationMoonMapWriteTimeUtc = DateTime.MinValue;
        /// <summary>The text of each allow/deny list entry last checked against the known moon, interior and constellation names.</summary>
        private static readonly Dictionary<ConfigEntry<string>, string> ValidatedContractLists = new Dictionary<ConfigEntry<string>, string>();

        /// <summary>
        /// Host, per real re-roll: warns about allow/deny entries that match no known moon, interior or
        /// constellation. Each configured list text is checked once; a list whose known-name source is
        /// empty or unavailable (no constellation mod, no level data yet) is skipped and asked again later.
        /// </summary>
        private static void ValidateContractLists(StartOfRound start, ContractRollInputs inputs)
        {
            ContractSelectionConfig selection = ContractsBootstrap.ContractSelection;
            if (selection == null)
                return;

            List<string> moons = null;
            List<string> interiors = null;
            List<string> constellations = null;
            for (int c = 0; c < ContractSelectionConfig.SelectableContracts.Length; c++)
            {
                MoonContractType contract = ContractSelectionConfig.SelectableContracts[c];
                ContractSelectionProfile profile = selection.Get(contract);
                if (profile == null || contract == MoonContractType.None)
                    continue;

                ValidateContractList(contract, profile.MoonAllowList, "moon", start, inputs, ref moons);
                ValidateContractList(contract, profile.MoonDenyList, "moon", start, inputs, ref moons);
                ValidateContractList(contract, profile.InteriorAllowList, "interior", start, inputs, ref interiors);
                ValidateContractList(contract, profile.InteriorDenyList, "interior", start, inputs, ref interiors);
                ValidateContractList(contract, profile.ConstellationAllowList, "constellation", start, inputs, ref constellations);
                ValidateContractList(contract, profile.ConstellationDenyList, "constellation", start, inputs, ref constellations);
            }
        }

        private static void ValidateContractList(
            MoonContractType contract,
            ConfigEntry<string> entry,
            string kind,
            StartOfRound start,
            ContractRollInputs inputs,
            ref List<string> knownNames)
        {
            string text = entry?.Value;
            if (string.IsNullOrWhiteSpace(text))
                return;
            if (ValidatedContractLists.TryGetValue(entry, out string checkedText) && string.Equals(checkedText, text, StringComparison.Ordinal))
                return;

            if (knownNames == null)
                knownNames = BuildKnownListNames(kind, start, inputs);
            if (knownNames.Count == 0)
                return;

            ValidatedContractLists[entry] = text;
            List<string> unmatched = ContractEligibilityService.UnmatchedEntries(ContractSelectionProfile.Split(text), knownNames);
            IReadOnlyCollection<string> suggestions = unmatched.Count > 0 && kind == "interior" ? StripFlowIds(knownNames) : knownNames;
            for (int i = 0; i < unmatched.Count; i++)
                ContractConfigWarnings.ReportUnmatched(ContractsBootstrap.Log, contract.ToString(), entry.Definition.Key, kind, unmatched[i], suggestions);
        }

        /// <summary>The interior names a player would type: each matcher string ("name#id") without its "#id" suffix.</summary>
        private static List<string> StripFlowIds(List<string> flowNames)
        {
            var names = new List<string>(flowNames.Count);
            for (int i = 0; i < flowNames.Count; i++)
            {
                int hash = flowNames[i].LastIndexOf('#');
                if (hash > 0)
                    names.Add(flowNames[i].Substring(0, hash));
            }

            return names;
        }

        private static List<string> BuildKnownListNames(string kind, StartOfRound start, ContractRollInputs inputs)
        {
            var names = new List<string>();
            if (kind == "moon")
            {
                SelectableLevel[] levels = start?.levels;
                for (int i = 0; levels != null && i < levels.Length; i++)
                {
                    if (levels[i] != null && !string.IsNullOrWhiteSpace(levels[i].PlanetName))
                        names.Add(levels[i].PlanetName);
                }
            }
            else if (kind == "interior")
            {
                RoundManager round = RoundManager.Instance;
                IndoorMapType[] flows = round?.dungeonFlowTypes;
                for (int i = 0; flows != null && i < flows.Length; i++)
                    names.Add(GetDungeonFlowName(round, i));
            }
            else
            {
                names.AddRange(inputs.ConstellationMoonMap.Keys);
            }

            return names;
        }

        private static MoonContractType PickContractForLevel(SelectableLevel level, int cycleKey, ContractRollInputs inputs, out string noneReason)
        {
            noneReason = null;
            if (!CanReceiveContract(level))
                return MoonContractType.None;

            int seed = cycleKey ^ (level.levelID * 73856093) ^ StableHash(level.PlanetName);
            var random = new System.Random(seed);
            var weightedPool = BuildWeightedContractPool(level, inputs);
            if (weightedPool.Count == 0)
            {
                noneReason = "no eligible contract";
                return MoonContractType.None;
            }

            int totalWeight = weightedPool.Sum(entry => entry.Value);
            if (totalWeight <= 0)
            {
                noneReason = "zero weight";
                return MoonContractType.None;
            }

            int roll = random.Next(0, totalWeight);
            int cursor = 0;
            for (int i = 0; i < weightedPool.Count; i++)
            {
                cursor += weightedPool[i].Value;
                if (roll < cursor)
                    return weightedPool[i].Key;
            }

            return weightedPool[weightedPool.Count - 1].Key;
        }

        private static bool IsContractAssignableForLevel(SelectableLevel level, MoonContractType contract, ContractRollInputs inputs)
        {
            if (contract == MoonContractType.None)
                return true;
            if (!CanReceiveContract(level))
                return false;
            ContractEligibilityDecision eligibility = EvaluateContractEligibility(level, contract, inputs, includeWeight: false);
            if (!eligibility.Allowed)
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts.Eligibility] {contract} rejected on '{level?.PlanetName}': {eligibility.Reason} ({eligibility.Detail}).");
                return false;
            }
            if (contract == MoonContractType.BlackoutAudit)
                return IsBlackoutAssignableForLevel(level);
            return true;
        }

        private static List<KeyValuePair<MoonContractType, int>> BuildWeightedContractPool(SelectableLevel level, ContractRollInputs inputs)
        {
            Dictionary<MoonContractType, int> weights = BuildConfiguredContractWeights(level, inputs);
            var weightedPool = new List<KeyValuePair<MoonContractType, int>>();
            foreach (var pair in weights)
            {
                if (pair.Value <= 0)
                    continue;
                if (!IsContractAssignableForLevel(level, pair.Key, inputs))
                    continue;

                weightedPool.Add(new KeyValuePair<MoonContractType, int>(pair.Key, pair.Value));
            }

            return weightedPool;
        }

        private static Dictionary<MoonContractType, int> BuildConfiguredContractWeights(SelectableLevel level, ContractRollInputs inputs)
        {
            Dictionary<MoonContractType, int> weights = ContractsBootstrap.ContractSelection != null
                ? ContractsBootstrap.ContractSelection.BuildBaseWeights()
                : ContractConfigRules.ParseContractWeights(ContractConfigRules.DefaultContractWeights);

            ApplyConstellationWeightOverrides(level, weights, inputs);
            ApplyMoonWeightOverrides(level, weights, inputs);
            return weights;
        }

        private static void ApplyMoonWeightOverrides(SelectableLevel level, Dictionary<MoonContractType, int> weights, ContractRollInputs inputs)
        {
            if (level == null || weights == null)
                return;

            foreach (var pair in inputs.MoonWeights)
            {
                if (!ContractConfigRules.NameMatches(level.PlanetName, pair.Key))
                    continue;

                ApplyWeightOverrides(weights, pair.Value);
            }
        }

        private static void ApplyConstellationWeightOverrides(SelectableLevel level, Dictionary<MoonContractType, int> weights, ContractRollInputs inputs)
        {
            if (level == null || weights == null)
                return;

            Dictionary<string, Dictionary<MoonContractType, int>> overrides = inputs.ConstellationWeights;
            if (overrides.Count == 0)
                return;

            IReadOnlyList<string> constellations = GetConstellationKeysForLevel(level, inputs);
            for (int i = 0; i < constellations.Count; i++)
            {
                string constellation = constellations[i];
                foreach (var pair in overrides)
                {
                    if (!ContractConfigRules.NameMatches(constellation, pair.Key))
                        continue;

                    ApplyWeightOverrides(weights, pair.Value);
                }
            }
        }

        private static void ApplyWeightOverrides(
            Dictionary<MoonContractType, int> weights,
            Dictionary<MoonContractType, int> overrides)
        {
            if (weights == null || overrides == null)
                return;

            foreach (var pair in overrides)
                weights[pair.Key] = Mathf.Max(0, pair.Value);
        }

        // The special-moon rule is not applied here: the assignment roll applies it first
        // (CanReceiveContract, host only) and the assignment carries that decision to every peer.
        // The interior filter calls this on every peer inside GenerateNewFloor for the contract the
        // host already assigned, so a desk sighting or Special Moons list only one machine has
        // cannot drop the approved pool or split the peers' flows.
        private static ContractEligibilityDecision EvaluateContractEligibility(
            SelectableLevel level,
            MoonContractType contract,
            ContractRollInputs inputs,
            string interiorName = null,
            bool includeWeight = true)
        {
            if (level == null || contract == MoonContractType.None)
                return new ContractEligibilityDecision(true, ContractEligibilityReason.Allowed);

            ContractSelectionProfile profile = ContractsBootstrap.ContractSelection?.Get(contract);
            IReadOnlyList<string> constellations = GetConstellationKeysForLevel(level, inputs);
            int completedQuotas = TimeOfDay.Instance != null ? Math.Max(0, TimeOfDay.Instance.timesFulfilledQuota) : 0;
#if Y4NGZCOMPANY_CUSTOMPASS_PUBLIC
            if (!Y4NGZCore.Modules.Quota.QuotaUnlockGates.IsFeatureUnlocked(
                    Y4NGZCore.Modules.Quota.QuotaUnlockCategories.Assignment,
                    contract.ToString(),
                    completedQuotas))
                return new ContractEligibilityDecision(false, ContractEligibilityReason.QuotaLocked, "quota progression milestone has not unlocked this contract");
#endif
            return ContractEligibilityService.Evaluate(
                profile,
                completedQuotas,
                level.PlanetName,
                constellations,
                inputs.ConstellationFileExists,
                interiorName,
                capabilityAvailable: MoonContractLguBridge.IsContractCapabilityAvailable(contract),
                includeWeight: includeWeight);
        }

        private static IReadOnlyList<string> GetConstellationKeysForLevel(SelectableLevel level, ContractRollInputs inputs)
        {
            if (level == null)
                return Array.Empty<string>();

            Dictionary<string, List<string>> map = inputs.ConstellationMoonMap;
            if (map.Count == 0)
                return Array.Empty<string>();

            var result = new List<string>();
            foreach (var pair in map)
            {
                List<string> moons = pair.Value;
                if (moons == null || moons.Count == 0)
                    continue;

                if (moons.Any(moon => ContractConfigRules.NameMatches(level.PlanetName, moon)))
                    result.Add(pair.Key);
            }

            return result;
        }

        private static Dictionary<string, List<string>> LoadConstellationMoonMap(out bool fileExists)
        {
            string path = ConstellationConfigFile.FilePath;
            if (!ConstellationConfigFile.NeedsRead(_constellationMoonMap != null, _constellationMoonMapWriteTimeUtc, out DateTime writeTime, out fileExists))
                return _constellationMoonMap;

            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (ConstellationListing listing in ConstellationConfigFile.ReadListings(ContractConfigRules.NormalizeLookupKey))
                    result[listing.Key] = listing.Moons;
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts] Failed to read the LethalConstellations config {path}: {e.GetType().Name}: {e.Message}; constellation names in the contract allow/deny lists and weights are not matched until the file changes; "
                    + "check that the file is readable and not truncated.");
            }

            _constellationMoonMap = result;
            _constellationMoonMapWriteTimeUtc = writeTime;
            return _constellationMoonMap;
        }

        /// <summary>
        /// One roll's LethalConstellations map and file answer and its two parsed scoped weight
        /// strings. Each is read on first need and then kept. The roll creates one per roll; the lazy
        /// pick, ClearForcedContracts and FilterDungeonFlowsForContract create one per call.
        /// </summary>
        private sealed class ContractRollInputs
        {
            private Dictionary<string, List<string>> _constellationMap;
            private bool _constellationFileExists;
            private Dictionary<string, Dictionary<MoonContractType, int>> _moonWeights;
            private Dictionary<string, Dictionary<MoonContractType, int>> _constellationWeights;

            internal Dictionary<string, List<string>> ConstellationMoonMap
                => _constellationMap ??= LoadConstellationMoonMap(out _constellationFileExists);

            internal bool ConstellationFileExists
            {
                get
                {
                    _ = ConstellationMoonMap;
                    return _constellationFileExists;
                }
            }

            internal Dictionary<string, Dictionary<MoonContractType, int>> MoonWeights
                => _moonWeights ??= ContractConfigRules.ParseScopedContractWeights(ContractsBootstrap.ContractMoonWeights?.Value);

            internal Dictionary<string, Dictionary<MoonContractType, int>> ConstellationWeights
                => _constellationWeights ??= ContractConfigRules.ParseScopedContractWeights(ContractsBootstrap.ContractConstellationWeights?.Value);
        }

        // Host assignment roll only (PickContractForLevel, IsContractAssignableForLevel): the full
        // rule reads this machine's Special Moons list.
        private static bool CanReceiveContract(SelectableLevel level)
        {
            return level != null && !IsNoContractLevelLocally(level);
        }

        private static int BuildCycleKey(StartOfRound start)
        {
            if (start == null)
                return 0;

            int quota = TimeOfDay.Instance != null ? TimeOfDay.Instance.timesFulfilledQuota : 0;
            int daysLeft = TimeOfDay.Instance != null ? TimeOfDay.Instance.daysUntilDeadline : 0;

            // Deliberately excludes live profitQuota: a player joining in orbit during quota 1
            // adjusts profitQuota without advancing the day or quota cycle, and must not re-roll
            // unlocked contracts in orbit.
            unchecked
            {
                int seed = 1729;
                seed = (seed * 397) ^ quota;
                seed = (seed * 397) ^ daysLeft;
                return seed;
            }
        }

        private static int BuildAssignmentSeed(StartOfRound start, int cycleKey)
        {
            unchecked
            {
                int seed = cycleKey;
                seed = (seed * 397) ^ (start != null ? start.randomMapSeed : 0);

                string saveName = GameNetworkManager.Instance != null
                    ? GameNetworkManager.Instance.currentSaveFileName
                    : null;
                seed = (seed * 397) ^ StableHash(saveName);

                return seed;
            }
        }

        private static int StableHash(string value)
        {
            unchecked
            {
                int hash = 23;
                if (value == null)
                    return hash;

                for (int i = 0; i < value.Length; i++)
                    hash = hash * 31 + value[i];

                return hash;
            }
        }
    }
}
