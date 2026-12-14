using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Pure-BCL DungeonFlow candidate pool builder and host-snapshot validator for forced-interior
    /// contracts (<see cref="MoonContractType.BlackoutAudit"/> and <see cref="MoonContractType.ShadowRaid"/>).
    ///
    /// <para><b>Why <c>(SourceCandidateCount, SourceCandidateSignature)</c> are stamped (#2069 / #2226):</b>
    /// At <c>StartOfRound.StartGame</c> prefix time, <c>RoundManager.Instance.currentLevel</c> still
    /// points at the previous moon, and <c>LethalLevelLoader</c> has not yet injected or re-weighted
    /// dynamic modded <c>ExtendedDungeonFlow</c> entries in the destination moon's <c>dungeonFlowTypes</c>
    /// (LLL mutates them inside <c>RoundManager.GenerateNewFloor</c>, either expanding e.g. 3 pre-LLL
    /// flows to 11 post-LLL flows or mutating flow IDs/rarities in place on repeat visits or weather
    /// rules). Validating both <c>SourceCandidateCount</c> and the FNV-1a 32-bit signature over
    /// <c>(count, flowId, rarity)</c> rejects stale snapshots so both peers deterministically filter
    /// the identical post-LLL candidate array.</para>
    /// </summary>
    internal readonly struct ApprovedFlowCandidate
    {
        internal readonly int Id;
        internal readonly int Rarity;

        internal ApprovedFlowCandidate(int id, int rarity)
        {
            Id = id;
            Rarity = rarity;
        }
    }

    internal readonly struct ApprovedFlowsSnapshotHeader
    {
        internal readonly bool HasFlows;
        internal readonly int LevelId;
        internal readonly MoonContractType Contract;
        internal readonly int SourceCandidateCount;
        internal readonly bool HasSourceCandidateSignature;
        internal readonly int SourceCandidateSignature;

        internal ApprovedFlowsSnapshotHeader(
            bool hasFlows,
            int levelId,
            MoonContractType contract,
            int sourceCandidateCount,
            bool hasSourceCandidateSignature = false,
            int sourceCandidateSignature = 0)
        {
            HasFlows = hasFlows;
            LevelId = levelId;
            Contract = contract;
            SourceCandidateCount = sourceCandidateCount;
            HasSourceCandidateSignature = hasSourceCandidateSignature;
            SourceCandidateSignature = sourceCandidateSignature;
        }
    }

    internal static class ApprovedDungeonFlowPoolRule
    {
        internal const uint FnvOffsetBasis = 2166136261u;
        internal const uint FnvPrime = 16777619u;

        internal static uint BeginSourceCandidateSignature(int count)
            => MixInt(FnvOffsetBasis, count);

        internal static uint AddCandidateToSignature(uint hash, int flowId, int rarity)
        {
            hash = MixInt(hash, flowId);
            hash = MixInt(hash, rarity);
            return hash;
        }

        internal static int ComputeSourceCandidateSignature(IReadOnlyList<ApprovedFlowCandidate> candidates)
        {
            int count = candidates != null ? candidates.Count : 0;
            uint hash = BeginSourceCandidateSignature(count);
            for (int i = 0; i < count; i++)
            {
                ApprovedFlowCandidate c = candidates[i];
                hash = AddCandidateToSignature(hash, c.Id, c.Rarity);
            }

            return unchecked((int)hash);
        }

        /// <summary>
        /// Validates whether a cached host-replicated <c>ApprovedFlows</c> snapshot matches the
        /// destination <paramref name="levelId"/>, <paramref name="contract"/>, and post-LLL
        /// <paramref name="currentCandidateCount"/> / <paramref name="currentCandidateSignature"/>
        /// in <c>RoundManager.GenerateNewFloor</c>.
        /// </summary>
        internal static bool MatchesHostSnapshot(
            in ApprovedFlowsSnapshotHeader snapshot,
            int levelId,
            MoonContractType contract,
            int currentCandidateCount,
            int currentCandidateSignature,
            out bool rejectedForCandidateMismatch)
        {
            rejectedForCandidateMismatch = false;
            if (!snapshot.HasFlows)
                return false;
            if (snapshot.LevelId != levelId || snapshot.Contract != contract)
                return false;
            if (snapshot.SourceCandidateCount < 0)
                return false;

            if (snapshot.SourceCandidateCount != currentCandidateCount)
            {
                rejectedForCandidateMismatch = true;
                return false;
            }

            if (!snapshot.HasSourceCandidateSignature)
                return false;

            if (snapshot.SourceCandidateSignature != currentCandidateSignature)
            {
                rejectedForCandidateMismatch = true;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Builds the deterministic <see cref="MoonContractType.BlackoutAudit"/> candidate pool from
        /// <paramref name="levelCandidates"/> (or global fallback when none of the moon's native
        /// candidates are Blackout-capable), filtered by <paramref name="isAllowedByContractConfig"/>.
        /// </summary>
        internal static List<ApprovedFlowCandidate> BuildBlackoutPool(
            IReadOnlyList<ApprovedFlowCandidate> levelCandidates,
            int globalFlowCount,
            Func<int, bool> isBlackoutCapable,
            Func<int, bool> isAllowedByContractConfig,
            out bool usedMoonNativePool,
            out int preConfigCount)
        {
            usedMoonNativePool = false;
            preConfigCount = 0;
            var entries = new List<ApprovedFlowCandidate>();
            if (globalFlowCount <= 0 || isBlackoutCapable == null)
                return entries;

            var usedIds = new HashSet<int>();
            if (levelCandidates == null || levelCandidates.Count == 0)
            {
                TryAddBlackoutEntry(entries, usedIds, 0, 300, isBlackoutCapable);
            }
            else
            {
                for (int i = 0; i < levelCandidates.Count; i++)
                {
                    ApprovedFlowCandidate entry = levelCandidates[i];
                    TryAddBlackoutEntry(entries, usedIds, entry.Id, Math.Max(1, entry.Rarity), isBlackoutCapable);
                }
            }

            usedMoonNativePool = entries.Count > 0;
            if (!usedMoonNativePool)
            {
                for (int i = 0; i < globalFlowCount; i++)
                    TryAddBlackoutEntry(entries, usedIds, i, 300, isBlackoutCapable);
            }

            preConfigCount = entries.Count;
            if (entries.Count == 0 || isAllowedByContractConfig == null)
                return entries;

            var kept = new List<ApprovedFlowCandidate>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                if (isAllowedByContractConfig(entries[i].Id))
                    kept.Add(entries[i]);
            }

            return kept;
        }

        /// <summary>
        /// Builds the deterministic <see cref="MoonContractType.ShadowRaid"/> candidate pool across
        /// <paramref name="globalFlowCount"/> registered flows, preserving native moon rarities from
        /// <paramref name="levelCandidates"/> when present (else 300), filtered by
        /// <paramref name="isAllowedByContractConfig"/>.
        /// </summary>
        internal static List<ApprovedFlowCandidate> BuildShadowRaidPool(
            IReadOnlyList<ApprovedFlowCandidate> levelCandidates,
            int globalFlowCount,
            Func<int, bool> matchesConfiguredAuthoredFlow,
            Func<int, bool> isAllowedByContractConfig,
            out int nativeCount,
            out int preConfigCount)
        {
            nativeCount = 0;
            preConfigCount = 0;
            var entries = new List<ApprovedFlowCandidate>();
            if (globalFlowCount <= 0 || matchesConfiguredAuthoredFlow == null)
                return entries;

            var nativeRarityById = new Dictionary<int, int>();
            if (levelCandidates != null)
            {
                for (int i = 0; i < levelCandidates.Count; i++)
                {
                    ApprovedFlowCandidate c = levelCandidates[i];
                    if (c.Id >= 0 && !nativeRarityById.ContainsKey(c.Id))
                        nativeRarityById[c.Id] = c.Rarity;
                }
            }

            var usedIds = new HashSet<int>();
            for (int i = 0; i < globalFlowCount; i++)
            {
                if (usedIds.Contains(i) || !matchesConfiguredAuthoredFlow(i))
                    continue;

                usedIds.Add(i);
                int rarity = nativeRarityById.TryGetValue(i, out int nativeRarity)
                    ? Math.Max(1, nativeRarity)
                    : 300;
                entries.Add(new ApprovedFlowCandidate(i, rarity));
            }

            preConfigCount = entries.Count;
            if (entries.Count > 0 && isAllowedByContractConfig != null)
            {
                var kept = new List<ApprovedFlowCandidate>(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    if (isAllowedByContractConfig(entries[i].Id))
                        kept.Add(entries[i]);
                }

                entries = kept;
            }

            for (int i = 0; i < entries.Count; i++)
            {
                if (nativeRarityById.ContainsKey(entries[i].Id))
                    nativeCount++;
            }

            return entries;
        }

        /// <summary>
        /// Evaluates vanilla <c>RoundManager.GetRandomWeightedIndex</c>'s seeded weighted draw over
        /// <paramref name="pool"/> so regression checks can prove host/client roll parity for any
        /// <paramref name="randomMapSeed"/>.
        /// </summary>
        internal static int RollWeightedFlowId(IReadOnlyList<ApprovedFlowCandidate> pool, int randomMapSeed)
        {
            if (pool == null || pool.Count == 0)
                return -1;

            long totalWeight = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                int w = Math.Max(0, pool[i].Rarity);
                totalWeight += w;
            }

            if (totalWeight <= 0)
                return pool[0].Id;

            var rng = new Random(randomMapSeed);
            double roll = rng.NextDouble() * totalWeight;
            long cumulative = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                int w = Math.Max(0, pool[i].Rarity);
                if (w <= 0)
                    continue;

                cumulative += w;
                if (roll < cumulative)
                    return pool[i].Id;
            }

            return pool[pool.Count - 1].Id;
        }

        private static void TryAddBlackoutEntry(
            List<ApprovedFlowCandidate> entries,
            HashSet<int> usedIds,
            int flowId,
            int rarity,
            Func<int, bool> isBlackoutCapable)
        {
            if (usedIds.Contains(flowId) || !isBlackoutCapable(flowId))
                return;

            usedIds.Add(flowId);
            entries.Add(new ApprovedFlowCandidate(flowId, Math.Max(1, rarity)));
        }

        private static uint MixInt(uint hash, int value)
        {
            unchecked
            {
                uint u = (uint)value;
                hash = (hash ^ (u & 0xFFu)) * FnvPrime;
                hash = (hash ^ ((u >> 8) & 0xFFu)) * FnvPrime;
                hash = (hash ^ ((u >> 16) & 0xFFu)) * FnvPrime;
                hash = (hash ^ ((u >> 24) & 0xFFu)) * FnvPrime;
                return hash;
            }
        }
    }
}
