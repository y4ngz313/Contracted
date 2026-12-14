using System.Collections.Generic;
using BepInEx.Configuration;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.PestControl;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Modules.Quota;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        // A config key is always read in one direction and with one parser, so its definition and text name the parsed
        // table; WithoutRewardXp names the copy of it without the packages holding xp.
        private static readonly Dictionary<(ConfigDefinition Key, string Text, bool WithoutRewardXp), ContractEffectTable> EffectTables =
            new Dictionary<(ConfigDefinition Key, string Text, bool WithoutRewardXp), ContractEffectTable>();
        private static readonly ContractEffectPlan EmptyRewardPlan = ContractEffectPlan.Empty(ContractEffectDirection.Reward);
        private static readonly ContractEffectPlan EmptyPenaltyPlan = ContractEffectPlan.Empty(ContractEffectDirection.Penalty);
        private static readonly ContractEffectOffer EmptyRewardOffer = ContractEffectOffer.Single(EmptyRewardPlan);
        private static readonly ContractEffectOffer EmptyPenaltyOffer = ContractEffectOffer.Single(EmptyPenaltyPlan);

        /// <summary>
        /// The parsed table of <paramref name="entry"/>, parsed once per value; a parse warning logs once.
        /// <paramref name="quotaOverhaulFallback"/> parses a QuotaOverhaul key, whose quota effects are skipped.
        /// <paramref name="withoutRewardXp"/> reads the parsed table without its packages holding xp
        /// (<see cref="ContractEffectConfig.WithoutRewardXp"/>), built once, its warning logged once.
        /// </summary>
        internal static ContractEffectTable GetCachedContractEffectTable(ConfigEntry<string> entry,
            ContractEffectDirection direction, bool quotaOverhaulFallback = false, bool withoutRewardXp = false)
        {
            if (entry == null)
                return null;
            var key = (entry.Definition, entry.Value ?? string.Empty, withoutRewardXp);
            if (EffectTables.TryGetValue(key, out ContractEffectTable table))
                return table;

            var warnings = new List<string>();
            if (withoutRewardXp)
                table = ContractEffectConfig.WithoutRewardXp(
                    GetCachedContractEffectTable(entry, direction, quotaOverhaulFallback), warnings);
            else
                table = quotaOverhaulFallback
                    ? ContractEffectConfig.ParseQuotaOverhaulFallback(key.Item2, direction, warnings)
                    : ContractEffectConfig.Parse(key.Item2, direction, warnings);
            EffectTables.Add(key, table);
            foreach (string warning in warnings)
                ContractsBootstrap.Log?.LogWarning(
                    $"[{entry.Definition.Section}] {entry.Definition.Key}: {warning}");
            return table;
        }

        /// <summary>The packages a contract offers at <paramref name="tier"/>: its override's tier, else the shared tier.</summary>
        internal static ContractEffectOffer GetContractEffectOffer(
            MoonContractType contract, char tier, ContractEffectDirection direction)
        {
            if (contract == MoonContractType.None)
                return direction == ContractEffectDirection.Reward ? EmptyRewardOffer : EmptyPenaltyOffer;

            ContractSelectionProfile profile = ContractsBootstrap.ContractSelection?.Get(contract);
            ConfigEntry<string> contractOverride = direction == ContractEffectDirection.Reward
                ? profile?.RewardEffectsOverride : profile?.PenaltyEffectsOverride;
            ConfigEntry<string> shared = direction == ContractEffectDirection.Reward
                ? ContractsBootstrap.ContractRewardEffectsByTier : ContractsBootstrap.ContractPenaltyEffectsByTier;
            return ContractEffectConfig.Resolve(direction, tier,
                GetOfferTable(contractOverride, direction, quotaOverhaulFallback: false),
                GetOfferTable(shared, direction, quotaOverhaulFallback: false));
        }

        /// <summary>The tier's QuotaOverhaul packages, whose quota effects are skipped; null when the key lists none.</summary>
        private static ContractEffectOffer GetQuotaOverhaulFallbackOffer(char tier, ContractEffectDirection direction)
        {
            ConfigEntry<string> entry = direction == ContractEffectDirection.Reward
                ? ContractsBootstrap.QuotaOverhaulRewardEffectsByTier : ContractsBootstrap.QuotaOverhaulPenaltyEffectsByTier;
            return GetOfferTable(entry, direction, quotaOverhaulFallback: true)?.Get(tier);
        }

        /// <summary>
        /// The table an offer reads: the parsed one, or in the reward direction, when it holds xp and Y4NGZUpgrades
        /// cannot pay reward XP (<see cref="ContractEffectRuntime.RewardXp"/>), the copy without those packages. A table
        /// without xp never asks.
        /// </summary>
        private static ContractEffectTable GetOfferTable(
            ConfigEntry<string> entry, ContractEffectDirection direction, bool quotaOverhaulFallback)
        {
            ContractEffectTable table = GetCachedContractEffectTable(entry, direction, quotaOverhaulFallback);
            return direction != ContractEffectDirection.Reward || table == null || !table.HoldsRewardXp
                || ContractEffectRuntime.RewardXp.CanPay()
                ? table
                : GetCachedContractEffectTable(entry, direction, quotaOverhaulFallback, withoutRewardXp: true);
        }

        internal static ContractEffectPlan GetContractEffectPlanForCurrentMoon(
            ContractEffectDirection direction, bool quotaOverhaulOwnsQuota)
        {
            return GetContractEffectPlanForLevel(StartOfRound.Instance?.currentLevel, direction, quotaOverhaulOwnsQuota);
        }

        /// <summary>
        /// The package a contract pays on this level, read by the ship monitor, the MOONS page and the host's settlement
        /// alike: the level's rolled package (<see cref="GetRolledEffects"/>). While QuotaOverhaul owns the quota
        /// (<paramref name="quotaOverhaulOwnsQuota"/>), its quota effects are swapped for the rolled QuotaOverhaul
        /// package (<see cref="ContractEffectRoll.Plan"/>). A level without a roll (none, no contract, or a client)
        /// reads the empty plan.
        /// </summary>
        internal static ContractEffectPlan GetContractEffectPlanForLevel(
            SelectableLevel level, ContractEffectDirection direction, bool quotaOverhaulOwnsQuota)
        {
            ContractEffectRoll roll = GetRolledEffects(level);
            if (roll == null)
                return direction == ContractEffectDirection.Reward ? EmptyRewardPlan : EmptyPenaltyPlan;

            ContractEffectPlan plan = roll.Plan(direction, quotaOverhaulOwnsQuota, out int dropped);
            if (dropped > 0 && LogGate.Once($"Contracted.Effects.quotaOverhaulDropped.{roll.Contract}.{roll.Tier}.{direction}", LogScope.Session))
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Effects] QuotaOverhaul fallback for {MoonContractCatalog.Get(roll.Contract).DisplayName} " +
                    $"tier {roll.Tier}: {dropped} effect(s) beyond {ContractEffectConfig.MaxEffectsPerList} dropped.");
            return plan;
        }

        internal static string GetContractEffectSummaryForLevel(
            SelectableLevel level, ContractEffectDirection direction)
        {
            string summary;
            if (AssignmentEffectSummaries.TryGetRemoteSummary(
                IsAssignmentAuthorityRemote(), GetAssignmentKey(level), direction, out string hostSummary))
            {
                summary = hostSummary;
            }
            else
            {
                QuotaOwnership ownership = QuotaOverhaulRules.Ownership;
                ContractEffectPlan plan = GetContractEffectPlanForLevel(level, direction, ownership.Yielded);
                if (!ownership.MathOn)
                    plan = ContractEffectConfig.WithoutQuotaEffects(plan);
                int hazardPayPercent = direction == ContractEffectDirection.Reward
                    && HazardPayRule.Pays(GetContractForLevel(level) != MoonContractType.None, completed: true, ownership.MathOn)
                    && QuotaOverhaulRules.TryGetHazardPayPercent(level, out int percent, out _) ? percent : 0;
                summary = ContractEffectSummaryText.Build(plan, hazardPayPercent);
            }

            // A moon that shows no contract, and a challenge file, show no reward or penalty.
            return MoonContractNoContractRule.EffectSummary(
                PresentsNoContract(level), StartOfRound.Instance?.isChallengeFile == true, summary);
        }

        internal static string GetContractEffectSummaryForLevel(int levelIndex, ContractEffectDirection direction)
        {
            var start = StartOfRound.Instance;
            if (start == null || start.levels == null || levelIndex < 0 || levelIndex >= start.levels.Length)
                return string.Empty;
            return GetContractEffectSummaryForLevel(start.levels[levelIndex], direction);
        }

        internal static string GetContractEffectSummaryForLevelId(int levelId, ContractEffectDirection direction)
        {
            return GetContractEffectSummaryForLevel(FindLevelById(levelId), direction);
        }

        /// <summary>
        /// The host's count for this moon's risk tier, written once onto the trap at spawn.
        /// Peers read the trap's replicated value; this local read only stands in until it lands.
        /// </summary>
        internal static int GetPestControlCapturesRequiredForCurrentMoon()
        {
            return PestControlCaptureProgress.ClampRequired(
                ContractsBootstrap.PestControlBalance.CaptureCount(GetCurrentRiskTier()));
        }
    }
}
