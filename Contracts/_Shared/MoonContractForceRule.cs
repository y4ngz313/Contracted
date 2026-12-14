using System;
using System.Collections.Generic;
using Y4NGZCompany.RoundSetup;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The host-only contract debug force's decisions, free of Unity so rows can run them: how forced
    /// values reach the rolled assignment table and the route locks, and which contracts cannot work.
    /// A forced value wins over weights, the config switches and the allow and deny lists.
    /// </summary>
    internal static class MoonContractForceRule
    {
        /// <summary>The level id of an empty slot in the level list.</summary>
        internal const int NoLevel = int.MinValue;

        /// <summary>
        /// Puts every set force over the table, as <see cref="SetPick"/> does for one level.
        /// <paramref name="levelIds"/>[i] is the level id at list index i, or <see cref="NoLevel"/>.
        /// </summary>
        internal static void Overlay(
            Dictionary<int, MoonContractType> assignments,
            Dictionary<int, MoonContractType> locks,
            Dictionary<int, RoundSetupForce<MoonContractType>> forced,
            int[] levelIds,
            bool inOrbit,
            int landedIndex)
        {
            foreach (KeyValuePair<int, RoundSetupForce<MoonContractType>> entry in forced)
            {
                if (entry.Value.IsSet)
                    SetPick(assignments, locks, levelIds, entry.Key, entry.Value.Value, inOrbit, landedIndex);
            }
        }

        /// <summary>
        /// Replaces the level's pick the way the roll writes one: the index key, the level id
        /// duplicate the roll gave this level, and in orbit its route lock. Once landed
        /// (<paramref name="inOrbit"/> false) a locked level and the landed level keep their entry,
        /// so the running round keeps its contract. False when nothing changed.
        /// </summary>
        internal static bool SetPick(
            Dictionary<int, MoonContractType> assignments,
            Dictionary<int, MoonContractType> locks,
            int[] levelIds,
            int index,
            MoonContractType contract,
            bool inOrbit,
            int landedIndex)
        {
            if (index < 0 || index >= levelIds.Length || levelIds[index] == NoLevel)
                return false;

            bool locked = locks.ContainsKey(index);
            if (!inOrbit && (locked || index == landedIndex))
                return false;

            assignments[index] = contract;
            int duplicate = DuplicateKey(levelIds, index);
            if (duplicate >= 0)
                assignments[duplicate] = contract;
            if (locked)
                locks[index] = contract;
            return true;
        }

        /// <summary>
        /// At the lobby's end, adds to <paramref name="restoreKeys"/> every index in
        /// <paramref name="endedOneShotIndices"/> it does not hold yet: the levels whose one-shot left
        /// the store this landing, used at the landing or dropped when the ship left. Their values hold
        /// the table entries and route locks until the next orbit re-rolls them, and a new lobby would
        /// lock them again. During the lobby they are left to that re-roll, so the running round keeps
        /// its contract.
        /// </summary>
        internal static void AddEndedOneShotKeys(List<int> restoreKeys, bool lobbyEnd, IReadOnlyList<int> endedOneShotIndices)
        {
            if (!lobbyEnd)
                return;

            for (int i = 0; i < endedOneShotIndices.Count; i++)
            {
                int index = endedOneShotIndices[i];
                if (index >= 0 && !restoreKeys.Contains(index))
                    restoreKeys.Add(index);
            }
        }

        /// <summary>
        /// The level id key the roll fills from this index, or -1. The roll writes it for the
        /// lowest index carrying that level id, unless a level stands at that index itself.
        /// </summary>
        internal static int DuplicateKey(int[] levelIds, int index)
        {
            int levelId = levelIds[index];
            if (levelId < 0 || levelId == index)
                return -1;
            if (levelId < levelIds.Length && levelIds[levelId] != NoLevel)
                return -1;
            for (int i = 0; i < index; i++)
            {
                if (levelIds[i] == levelId)
                    return -1;
            }

            return levelId;
        }

        /// <summary>
        /// A selectable contract by enum name, ignoring case and surrounding space. Numbers, retired
        /// ids and names outside <paramref name="selectable"/> are refused with the reason.
        /// </summary>
        internal static bool TryParseContract(
            string text,
            IReadOnlyList<MoonContractType> selectable,
            out MoonContractType contract,
            out string reason)
        {
            contract = MoonContractType.None;
            string name = text?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                reason = "No contract was named.";
                return false;
            }

            for (int i = 0; i < selectable.Count; i++)
            {
                if (string.Equals(selectable[i].ToString(), name, StringComparison.OrdinalIgnoreCase))
                {
                    contract = selectable[i];
                    reason = null;
                    return true;
                }
            }

            reason = char.IsDigit(name[0]) || name[0] == '-' || name[0] == '+'
                ? $"Contracts are forced by name, not by id ('{name}')."
                : $"No selectable contract is named '{name}'.";
            return false;
        }

        /// <summary>True for the contracts whose interior is forced from an approved pool.</summary>
        internal static bool NeedsInteriorPool(MoonContractType contract)
            => contract == MoonContractType.BlackoutAudit || contract == MoonContractType.ShadowRaid;

        /// <summary>
        /// Why <paramref name="contract"/> cannot work on the moon, or null. None always works.
        /// <paramref name="interiorPoolFailure"/> is the pool builder's reason, or null when it built
        /// one or the contract needs none.
        /// </summary>
        internal static string Refusal(
            MoonContractType contract,
            string displayName,
            string moonName,
            bool capabilityAvailable,
            bool noContractMoon,
            string interiorPoolFailure)
        {
            if (contract == MoonContractType.None)
                return null;
            if (!capabilityAvailable)
                return $"{displayName} needs Lategame Upgrades loaded with that contract type available.";
            if (noContractMoon)
                return $"The moon {moonName} never takes a contract.";
            if (NeedsInteriorPool(contract) && interiorPoolFailure != null)
                return $"{displayName} has no approved interior on {moonName}: {interiorPoolFailure}.";
            return null;
        }
    }
}
