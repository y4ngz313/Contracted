using System.Collections.Generic;

using Y4NGZCore.Modules.Quota;
namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The host's rolled effect packages, one roll per level, keyed like <see cref="Assignments"/>. A roll is
    /// stamped with its contract, its tier and the list text it came from (its four offers, by reference); a read
    /// whose stamp no longer matches rolls again, from the same seed inputs. The level a round starts on is
    /// frozen at StartGame (<see cref="FreezeEffectRollForRound"/>), so a config or tier edit mid-round changes
    /// neither card nor pay; the freeze ends at the next orbit's clearLocks pass, after pay. The store is cleared
    /// with the lobby, a route lock keeps a level's roll through an orbit's pass, and a contract turned off for
    /// the round drops its roll. A client stores nothing: it shows the host's text.
    /// </summary>
    internal static partial class MoonContractState
    {
        private static readonly Dictionary<int, ContractEffectRoll> EffectRolls = new Dictionary<int, ContractEffectRoll>();
        private static readonly List<int> UnheldEffectRollKeys = new List<int>();
        private static int _landedEffectRollKey = -1;

        /// <summary>
        /// The level's roll: the stored one while its contract holds and the level is the landed one or its
        /// stamp matches, else a new roll, stored under a non-negative key. Null for a null level, a level without
        /// a contract and a remote-authority peer.
        /// </summary>
        private static ContractEffectRoll GetRolledEffects(SelectableLevel level)
        {
            if (level == null || IsAssignmentAuthorityRemote())
                return null;
            MoonContractType contract = GetContractForLevel(level);
            if (contract == MoonContractType.None)
                return null;

            int key = GetAssignmentKey(level);
            if (EffectRolls.TryGetValue(key, out ContractEffectRoll stored) && stored.Contract != contract)
                stored = null;
            if (stored != null && key == _landedEffectRollKey)
                return stored;

            char tier = GetRiskTier(level);
            ContractEffectOffer reward = GetContractEffectOffer(contract, tier, ContractEffectDirection.Reward);
            ContractEffectOffer rewardFallback = GetQuotaOverhaulFallbackOffer(tier, ContractEffectDirection.Reward);
            ContractEffectOffer penalty = GetContractEffectOffer(contract, tier, ContractEffectDirection.Penalty);
            ContractEffectOffer penaltyFallback = GetQuotaOverhaulFallbackOffer(tier, ContractEffectDirection.Penalty);
            if (stored != null && stored.IsFrom(tier, reward, rewardFallback, penalty, penaltyFallback))
                return stored;

            int cycleKey = _assignmentCycleKey != int.MinValue ? _assignmentCycleKey : BuildCycleKey(StartOfRound.Instance);
            GameNetworkManager network = GameNetworkManager.Instance;
            int seed = ContractEffectRoll.Seed(cycleKey, level.levelID, level.PlanetName, contract, tier,
                network != null ? network.currentSaveFileName : null);
            ContractEffectRoll roll = ContractEffectRoll.Roll(contract, tier, reward, rewardFallback, penalty, penaltyFallback, seed);
            if (key >= 0)
                EffectRolls[key] = roll;
            return roll;
        }

        /// <summary>Drops every roll that is neither route-locked nor the landed level's; rolls nothing.</summary>
        private static void DropUnheldEffectRolls()
        {
            UnheldEffectRollKeys.Clear();
            foreach (int key in EffectRolls.Keys)
            {
                if (key != _landedEffectRollKey && !LockedAssignments.ContainsKey(key))
                    UnheldEffectRollKeys.Add(key);
            }
            for (int i = 0; i < UnheldEffectRollKeys.Count; i++)
                EffectRolls.Remove(UnheldEffectRollKeys[i]);
        }

        /// <summary>Settles the level's roll (a stale one rolls again) and freezes it for the round. Host only.</summary>
        private static void FreezeEffectRollForRound(SelectableLevel level)
        {
            if (IsAssignmentAuthorityRemote())
                return;
            GetRolledEffects(level);
            _landedEffectRollKey = GetAssignmentKey(level);
        }
    }
}
