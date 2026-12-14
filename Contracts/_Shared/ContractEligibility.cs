using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using Y4NGZCompany.Core;

namespace Y4NGZCompany.Contracts._Shared
{
    internal enum ContractEligibilityReason
    {
        Allowed,
        InvalidContract,
        Disabled,
        QuotaLocked,
        WeightZero,
        MoonDenied,
        MoonNotAllowed,
        ConstellationDenied,
        ConstellationNotAllowed,
        ConstellationDataUnavailable,
        InteriorDenied,
        InteriorNotAllowed,
        CapabilityUnavailable
    }

    internal readonly struct ContractEligibilityDecision
    {
        internal readonly bool Allowed;
        internal readonly ContractEligibilityReason Reason;
        internal readonly string Detail;

        internal ContractEligibilityDecision(bool allowed, ContractEligibilityReason reason, string detail = "")
        {
            Allowed = allowed;
            Reason = reason;
            Detail = detail ?? string.Empty;
        }
    }

    // Every contract's selection controls live in that contract's own plain
    // config section, next to its balance values.
    internal sealed class ContractSelectionProfile
    {
        internal readonly MoonContractType Contract;
        internal readonly ConfigEntry<bool> Enabled;
        internal readonly ConfigEntry<int> Weight;
        internal readonly ConfigEntry<int> UnlockAtCompletedQuota;
        internal readonly ConfigEntry<string> RewardEffectsOverride;
        internal readonly ConfigEntry<string> PenaltyEffectsOverride;
        internal readonly ConfigEntry<string> MoonAllowList;
        internal readonly ConfigEntry<string> MoonDenyList;
        internal readonly ConfigEntry<string> ConstellationAllowList;
        internal readonly ConfigEntry<string> ConstellationDenyList;
        internal readonly ConfigEntry<string> InteriorAllowList;
        internal readonly ConfigEntry<string> InteriorDenyList;

        internal ContractSelectionProfile(ConfigFile config, MoonContractType contract, int defaultWeight, bool warmEffectCaches = true)
        {
            Contract = contract;

            // "None" is the weighted vanilla-Salvage outcome. Eligibility returns before
            // consulting gates or route filters, so it gets only its weight, bound in the
            // shared Contracts section under a name that says what it actually does.
            if (contract == MoonContractType.None)
            {
                Weight = config.Bind(ContractedConfigSections.Contracts, "No Contract Weight", Math.Max(0, defaultWeight),
                    new ConfigDescription(
                        "Host only. Random-selection weight for landing with no directive (vanilla Salvage), " +
                        "weighed against every enabled contract's Selection Weight. Zero means a directive " +
                        "rolls whenever any contract is eligible.",
                        new AcceptableValueRange<int>(0, 100)));
                return;
            }

            string section = SectionFor(contract);
            Enabled = config.Bind(section, "Enabled", true,
                "Host only. Master switch: when false this contract never rolls, regardless of weights.");
            Weight = config.Bind(section, "Selection Weight", Math.Max(0, defaultWeight),
                new ConfigDescription(
                    "Host only. Random-selection weight against the other contracts and No Contract Weight. " +
                    "Zero disables random selection.",
                    new AcceptableValueRange<int>(0, 100)));
            UnlockAtCompletedQuota = config.Bind(section, "Unlock After Completed Quotas", 0,
                new ConfigDescription(
                    "Host only. Completed quota count required before this contract can roll. Zero means immediately available.",
                    new AcceptableValueRange<int>(0, 99)));
            RewardEffectsOverride = config.Bind(section, "Reward Effects Override", string.Empty,
                "Host only. Success rewards for this contract. Blank inherits Reward Effects By Risk from " +
                "Contracts; none disables rewards. Same format as the shared table, packages included: " +
                "T=60@effect,effect|40@effect;T=effect or an all-tier list without T=; a tier listed here replaces " +
                "that tier's packages. Kinds: quota_percent, quota_flat, credits, " +
                "next_landing_item:Name[:quantity], ship_upgrade:UpgradeId and xp:N (1-2000 XP for every player, " +
                "needs Y4NGZ Upgrades). At most 8 effects per package.");
            PenaltyEffectsOverride = config.Bind(section, "Penalty Effects Override", string.Empty,
                "Host only. Ordered, stacking failure penalties. Blank inherits Penalty Effects By Risk from " +
                "Contracts; none disables penalties. Same format as the shared table: T=effect, effect;T=effect " +
                "or an all-tier list without T=; a list with | or a weight@ prefix uses its first package and logs a " +
                "warning. Allowed kinds: quota_percent, quota_flat and credits; xp is refused. At most 8 effects per list.");
            if (warmEffectCaches)
            {
                MoonContractState.GetCachedContractEffectTable(
                    RewardEffectsOverride, Y4NGZCore.Modules.Quota.ContractEffectDirection.Reward);
                MoonContractState.GetCachedContractEffectTable(
                    PenaltyEffectsOverride, Y4NGZCore.Modules.Quota.ContractEffectDirection.Penalty);
            }
            MoonAllowList = config.Bind(section, "Moon Allow List", string.Empty,
                "Host only. Comma-separated moon names. Empty allows every otherwise eligible moon.");
            MoonDenyList = config.Bind(section, "Moon Deny List", string.Empty,
                "Host only. Comma-separated moon names that always reject this contract.");
            ConstellationAllowList = config.Bind(section, "Constellation Allow List", string.Empty,
                "Host only. Comma-separated constellation names. Empty allows every constellation.");
            ConstellationDenyList = config.Bind(section, "Constellation Deny List", string.Empty,
                "Host only. Comma-separated constellation names that always reject this contract.");
            // A14-F4: only Blackout Audit and Shadow Raid filter dungeon flows; omit the 22 dead
            // Interior Allow/Deny List keys on contracts that never force interiors.
            if (SupportsInteriorFilter(contract))
            {
                InteriorAllowList = config.Bind(section, "Interior Allow List", string.Empty,
                    "Host only. Comma-separated DungeonFlow names. Empty allows every otherwise eligible interior.");
                InteriorDenyList = config.Bind(section, "Interior Deny List", string.Empty,
                    "Host only. Comma-separated DungeonFlow names that always reject this contract.");
            }
        }

        internal static bool SupportsInteriorFilter(MoonContractType contract)
            => contract == MoonContractType.BlackoutAudit || contract == MoonContractType.ShadowRaid;

        internal static string SectionFor(MoonContractType contract)
        {
            switch (contract)
            {
                case MoonContractType.Whistleblower: return ContractedConfigSections.Whistleblower;
                case MoonContractType.BlackoutAudit: return ContractedConfigSections.BlackoutAudit;
                case MoonContractType.ShadowRaid: return ContractedConfigSections.ShadowRaid;
                case MoonContractType.ContainmentBreach: return ContractedConfigSections.ContainmentBreach;
                case MoonContractType.Survey: return ContractedConfigSections.Survey;
                case MoonContractType.Payload: return ContractedConfigSections.Payload;
                case MoonContractType.PestControl: return ContractedConfigSections.PestControl;
                case MoonContractType.WasteDisposal: return ContractedConfigSections.WasteDisposal;
                // LGU-backed directives.
                case MoonContractType.LguDataRetrieval: return ContractedConfigSections.DataRetrieval;
                case MoonContractType.LguExtermination: return ContractedConfigSections.Extermination;
                case MoonContractType.LguExtraction: return ContractedConfigSections.Extraction;
                case MoonContractType.LguExorcism: return ContractedConfigSections.Exorcism;
                case MoonContractType.LguDefusal: return ContractedConfigSections.Defusal;
                default: return ContractedConfigSections.Contracts;
            }
        }

        internal bool IsEnabled => Enabled == null || Enabled.Value;

        internal IReadOnlyList<string> MoonAllows => Split(MoonAllowList?.Value);
        internal IReadOnlyList<string> MoonDenies => Split(MoonDenyList?.Value);
        internal IReadOnlyList<string> ConstellationAllows => Split(ConstellationAllowList?.Value);
        internal IReadOnlyList<string> ConstellationDenies => Split(ConstellationDenyList?.Value);
        internal IReadOnlyList<string> InteriorAllows => Split(InteriorAllowList?.Value);
        internal IReadOnlyList<string> InteriorDenies => Split(InteriorDenyList?.Value);

        internal static IReadOnlyList<string> Split(string value)
        {
            return (value ?? string.Empty)
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim())
                .Where(item => item.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    internal sealed class ContractSelectionConfig
    {
        internal static readonly MoonContractType[] SelectableContracts =
        {
            MoonContractType.None,
            MoonContractType.Whistleblower,
            MoonContractType.BlackoutAudit,
            MoonContractType.ShadowRaid,
            MoonContractType.ContainmentBreach,
            MoonContractType.Survey,
            MoonContractType.Payload,
            MoonContractType.PestControl,
            MoonContractType.WasteDisposal,
            // LGU-backed directives. They bind the same selection profile as every other
            // contract; LGU's presence and per-type availability are a runtime capability gate
            // applied at eligibility time, not a reason to skip binding the config.
            MoonContractType.LguDataRetrieval,
            MoonContractType.LguExtermination,
            MoonContractType.LguExtraction,
            MoonContractType.LguExorcism,
            MoonContractType.LguDefusal
        };

        private readonly Dictionary<MoonContractType, ContractSelectionProfile> _profiles =
            new Dictionary<MoonContractType, ContractSelectionProfile>();

        internal ContractSelectionConfig(ConfigFile config, bool warmEffectCaches = true)
        {
            for (int i = 0; i < SelectableContracts.Length; i++)
            {
                MoonContractType contract = SelectableContracts[i];
                int defaultWeight = contract == MoonContractType.None ? 2 : 1;
                _profiles[contract] = new ContractSelectionProfile(config, contract, defaultWeight, warmEffectCaches);
            }
        }

        internal ContractSelectionProfile Get(MoonContractType contract)
        {
            return _profiles.TryGetValue(contract, out ContractSelectionProfile profile) ? profile : null;
        }

        internal Dictionary<MoonContractType, int> BuildBaseWeights()
        {
            return _profiles.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.IsEnabled ? Math.Max(0, pair.Value.Weight.Value) : 0);
        }

    }

    internal static class ContractEligibilityService
    {
        internal static ContractEligibilityDecision Evaluate(
            ContractSelectionProfile profile,
            int completedQuotas,
            string moonName,
            IReadOnlyList<string> constellations,
            bool constellationDataAvailable,
            string interiorName = null,
            bool capabilityAvailable = true,
            bool includeWeight = true)
        {
            if (profile == null)
                return Deny(ContractEligibilityReason.InvalidContract, "No selection profile exists.");
            if (profile.Contract == MoonContractType.None)
                return Allow();
            if (!profile.IsEnabled)
                return Deny(ContractEligibilityReason.Disabled, "disabled in config");
            if (completedQuotas < Math.Max(0, profile.UnlockAtCompletedQuota.Value))
                return Deny(ContractEligibilityReason.QuotaLocked, $"requires quota {profile.UnlockAtCompletedQuota.Value}");
            if (includeWeight && profile.Weight.Value <= 0)
                return Deny(ContractEligibilityReason.WeightZero, "ordinary selection weight is zero");
            if (MatchesAny(moonName, profile.MoonDenies))
                return Deny(ContractEligibilityReason.MoonDenied, moonName);
            if (profile.MoonAllows.Count > 0 && !MatchesAny(moonName, profile.MoonAllows))
                return Deny(ContractEligibilityReason.MoonNotAllowed, moonName);

            if (profile.ConstellationAllows.Count > 0 && !constellationDataAvailable)
                return Deny(ContractEligibilityReason.ConstellationDataUnavailable, "an allow list is configured but membership data is unavailable");
            if (MatchesAny(constellations, profile.ConstellationDenies))
                return Deny(ContractEligibilityReason.ConstellationDenied, string.Join(",", constellations ?? Array.Empty<string>()));
            if (profile.ConstellationAllows.Count > 0 && !MatchesAny(constellations, profile.ConstellationAllows))
                return Deny(ContractEligibilityReason.ConstellationNotAllowed, string.Join(",", constellations ?? Array.Empty<string>()));

            if (!string.IsNullOrWhiteSpace(interiorName))
            {
                if (MatchesAny(interiorName, profile.InteriorDenies))
                    return Deny(ContractEligibilityReason.InteriorDenied, interiorName);
                if (profile.InteriorAllows.Count > 0 && !MatchesAny(interiorName, profile.InteriorAllows))
                    return Deny(ContractEligibilityReason.InteriorNotAllowed, interiorName);
            }

            if (!capabilityAvailable)
                return Deny(ContractEligibilityReason.CapabilityUnavailable, "required runtime capability is unavailable");
            return Allow();
        }

        /// <summary>
        /// The entries of a configured list that <see cref="Evaluate"/>'s matcher pairs with none of
        /// <paramref name="knownNames"/>: they can never allow or deny anything.
        /// </summary>
        internal static List<string> UnmatchedEntries(IReadOnlyList<string> configured, IReadOnlyCollection<string> knownNames)
        {
            var unmatched = new List<string>();
            if (configured == null || knownNames == null)
                return unmatched;

            for (int i = 0; i < configured.Count; i++)
            {
                bool matched = false;
                foreach (string known in knownNames)
                {
                    if (ContractConfigRules.NameMatches(known, configured[i]))
                    {
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                    unmatched.Add(configured[i]);
            }

            return unmatched;
        }

        private static bool MatchesAny(string actual, IReadOnlyList<string> configured)
        {
            if (string.IsNullOrWhiteSpace(actual) || configured == null)
                return false;
            for (int i = 0; i < configured.Count; i++)
                if (ContractConfigRules.NameMatches(actual, configured[i])) return true;
            return false;
        }

        private static bool MatchesAny(IReadOnlyList<string> actual, IReadOnlyList<string> configured)
        {
            if (actual == null || configured == null)
                return false;
            for (int i = 0; i < actual.Count; i++)
                if (MatchesAny(actual[i], configured)) return true;
            return false;
        }

        private static ContractEligibilityDecision Allow() =>
            new ContractEligibilityDecision(true, ContractEligibilityReason.Allowed);

        private static ContractEligibilityDecision Deny(ContractEligibilityReason reason, string detail) =>
            new ContractEligibilityDecision(false, reason, detail);
    }
}
