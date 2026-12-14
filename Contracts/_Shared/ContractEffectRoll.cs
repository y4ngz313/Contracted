using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// One level's rolled packages (host only): the reward, penalty and QuotaOverhaul packages a contract shows
    /// and pays there, with the contract, tier and offers they were rolled from.
    /// </summary>
    internal sealed class ContractEffectRoll
    {
        // Keeps the QuotaOverhaul reward pick independent of the reward pick of the same seed.
        private const int RewardFallbackSalt = 0x2545F491;

        private readonly ContractEffectOffer _rewardOffer;
        private readonly ContractEffectOffer _rewardFallbackOffer;
        private readonly ContractEffectOffer _penaltyOffer;
        private readonly ContractEffectOffer _penaltyFallbackOffer;
        private readonly ContractEffectPlan _reward;
        private readonly ContractEffectPlan _rewardFallback;
        private readonly ContractEffectPlan _penalty;
        private readonly ContractEffectPlan _penaltyFallback;
        private ContractEffectPlan _yieldedReward;
        private ContractEffectPlan _yieldedPenalty;
        private int _yieldedRewardDropped;
        private int _yieldedPenaltyDropped;

        private ContractEffectRoll(MoonContractType contract, char tier, ContractEffectOffer reward,
            ContractEffectOffer rewardFallback, ContractEffectOffer penalty, ContractEffectOffer penaltyFallback, int seed)
        {
            Contract = contract;
            Tier = tier;
            _rewardOffer = reward;
            _rewardFallbackOffer = rewardFallback;
            _penaltyOffer = penalty;
            _penaltyFallbackOffer = penaltyFallback;
            _reward = reward.Pick(seed);
            _rewardFallback = rewardFallback?.Pick(seed ^ RewardFallbackSalt);
            _penalty = penalty.Plan(0);
            _penaltyFallback = penaltyFallback?.Plan(0);
        }

        internal MoonContractType Contract { get; }

        internal char Tier { get; }

        /// <summary>
        /// The seed of one assignment: the same cycle, save, moon, contract and tier give the same seed, so a reload
        /// rolls the same packages.
        /// </summary>
        internal static int Seed(int cycleKey, int levelId, string planetName, MoonContractType contract, char tier, string saveName)
        {
            unchecked
            {
                int seed = cycleKey;
                seed = (seed * 397) ^ levelId;
                seed = (seed * 397) ^ Hash(planetName);
                seed = (seed * 397) ^ (int)contract;
                seed = (seed * 397) ^ tier;
                seed = (seed * 397) ^ Hash(saveName);
                return seed;
            }
        }

        /// <summary>
        /// Picks the reward and QuotaOverhaul reward packages from <paramref name="seed"/>; a penalty offer holds one
        /// package, which is taken as it is. A null QuotaOverhaul offer leaves that package null.
        /// </summary>
        internal static ContractEffectRoll Roll(MoonContractType contract, char tier, ContractEffectOffer reward,
            ContractEffectOffer rewardFallback, ContractEffectOffer penalty, ContractEffectOffer penaltyFallback, int seed)
        {
            return new ContractEffectRoll(contract, tier, reward, rewardFallback, penalty, penaltyFallback, seed);
        }

        /// <summary>
        /// True when this roll came from <paramref name="tier"/> and these four offers (by reference: the parse cache
        /// holds one table per list text). The caller compares the contract.
        /// </summary>
        internal bool IsFrom(char tier, ContractEffectOffer reward, ContractEffectOffer rewardFallback,
            ContractEffectOffer penalty, ContractEffectOffer penaltyFallback)
        {
            return Tier == tier
                && ReferenceEquals(_rewardOffer, reward)
                && ReferenceEquals(_rewardFallbackOffer, rewardFallback)
                && ReferenceEquals(_penaltyOffer, penalty)
                && ReferenceEquals(_penaltyFallbackOffer, penaltyFallback);
        }

        /// <summary>
        /// The rolled package of <paramref name="direction"/>. While QuotaOverhaul owns the quota
        /// (<paramref name="quotaOverhaulOwnsQuota"/>), its quota effects are swapped for the rolled QuotaOverhaul
        /// package (<see cref="ContractEffectConfig.SwapQuotaEffects"/>), computed once per direction and kept with
        /// the count of effects the swap dropped (<paramref name="dropped"/>).
        /// </summary>
        internal ContractEffectPlan Plan(ContractEffectDirection direction, bool quotaOverhaulOwnsQuota, out int dropped)
        {
            bool reward = direction == ContractEffectDirection.Reward;
            if (!quotaOverhaulOwnsQuota)
            {
                dropped = 0;
                return reward ? _reward : _penalty;
            }

            if (reward)
            {
                _yieldedReward ??= ContractEffectConfig.SwapQuotaEffects(_reward, _rewardFallback, out _yieldedRewardDropped);
                dropped = _yieldedRewardDropped;
                return _yieldedReward;
            }

            _yieldedPenalty ??= ContractEffectConfig.SwapQuotaEffects(_penalty, _penaltyFallback, out _yieldedPenaltyDropped);
            dropped = _yieldedPenaltyDropped;
            return _yieldedPenalty;
        }

        // FNV-1a over the UTF-16 code units; null hashes to 0.
        private static int Hash(string value)
        {
            if (value == null)
                return 0;

            unchecked
            {
                uint hash = 2166136261;
                for (int i = 0; i < value.Length; i++)
                {
                    hash ^= value[i];
                    hash *= 16777619;
                }
                return (int)hash;
            }
        }
    }
}
