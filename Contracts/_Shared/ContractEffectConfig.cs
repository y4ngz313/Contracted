using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    internal sealed class ContractEffectTable
    {
        private readonly Dictionary<char, ContractEffectOffer> _tiers = new Dictionary<char, ContractEffectOffer>();
        private ContractEffectOffer _allTiers;
        private bool? _holdsRewardXp;

        // A missing offer is absent; an offer whose package is empty is an explicit "none" and stops resolution.
        internal bool ContainsTier(char tier) => _tiers.ContainsKey(tier);

        internal void Set(char tier, ContractEffectOffer offer)
        {
            if (tier == '\0')
                _allTiers = offer;
            else
                _tiers[tier] = offer;
            _holdsRewardXp = null;
        }

        internal ContractEffectOffer Get(char tier) =>
            _tiers.TryGetValue(char.ToUpperInvariant(tier), out ContractEffectOffer offer) ? offer : _allTiers;

        /// <summary>True when a package of any tier holds an xp effect; worked out at the first read after the last <see cref="Set"/>.</summary>
        internal bool HoldsRewardXp => _holdsRewardXp ??= FindRewardXp();

        /// <summary>
        /// A copy holding every offer with each package as <paramref name="filter"/> returns it
        /// (<see cref="ContractEffectOffer.Filter"/>); an offer left without packages is absent.
        /// </summary>
        internal ContractEffectTable Filter(Func<ContractEffectPlan, ContractEffectPlan> filter)
        {
            var copy = new ContractEffectTable();
            foreach (KeyValuePair<char, ContractEffectOffer> tier in _tiers)
            {
                ContractEffectOffer offer = tier.Value.Filter(filter);
                if (offer != null)
                    copy._tiers[tier.Key] = offer;
            }
            copy._allTiers = _allTiers?.Filter(filter);
            return copy;
        }

        private bool FindRewardXp()
        {
            if (HoldsXp(_allTiers))
                return true;
            foreach (ContractEffectOffer offer in _tiers.Values)
            {
                if (HoldsXp(offer))
                    return true;
            }
            return false;
        }

        private static bool HoldsXp(ContractEffectOffer offer)
        {
            for (int i = 0; offer != null && i < offer.Count; i++)
            {
                if (ContractEffectConfig.HoldsXp(offer.Plan(i)))
                    return true;
            }
            return false;
        }
    }

    internal static class ContractEffectConfig
    {
        internal const string DefaultRewardEffectsByTier = "D=quota_percent:15;C=quota_percent:15;B=quota_percent:20;A=quota_percent:25;S=quota_percent:30";
        internal const string DefaultPenaltyEffectsByTier = DefaultRewardEffectsByTier;
        internal const string DefaultQuotaOverhaulRewardEffectsByTier = "D=credits:60;C=credits:60;B=credits:80;A=credits:100;S=credits:120";
        internal const string DefaultQuotaOverhaulPenaltyEffectsByTier = DefaultQuotaOverhaulRewardEffectsByTier;
        internal const int MaxEffectsPerList = 8;
        internal const int MaxItemQuantity = 12;
        internal const double FallbackQuotaPercent = 25d;

        /// <summary>
        /// The largest credits or quota_flat amount: the round-end receipts travel as int
        /// hundredths, which saturate above $21,474,836. A larger configured amount is clamped here
        /// with one warning.
        /// </summary>
        internal const int MaxCreditAmount = 1000000;

        /// <summary>The largest xp amount; a larger configured amount is clamped here with one warning.</summary>
        internal const int MaxRewardXp = 2000;

        private static readonly ContractEffectOffer FallbackReward = ContractEffectOffer.Single(new ContractEffectPlan(
            ContractEffectDirection.Reward, new ContractEffect(ContractEffectKind.QuotaPercent, FallbackQuotaPercent)));
        private static readonly ContractEffectOffer FallbackPenalty = ContractEffectOffer.Single(new ContractEffectPlan(
            ContractEffectDirection.Penalty, new ContractEffect(ContractEffectKind.QuotaPercent, FallbackQuotaPercent)));

        internal static ContractEffectTable Parse(string text, ContractEffectDirection direction, ICollection<string> warnings)
        {
            var table = new ContractEffectTable();
            if (string.IsNullOrWhiteSpace(text))
                return table;

            List<string> penaltyPackageTiers = null;
            foreach (string rawSegment in text.Split(';'))
            {
                string segment = rawSegment.Trim();
                int equals = segment.IndexOf('=');
                char tier = '\0';
                string list = segment;
                if (equals >= 0)
                {
                    string key = segment.Substring(0, equals).Trim();
                    if (key.Length != 1 || "DCBAS".IndexOf(char.ToUpperInvariant(key[0])) < 0)
                    {
                        warnings?.Add($"Invalid effect segment '{segment}'; expected a D, C, B, A or S tier.");
                        continue;
                    }
                    tier = char.ToUpperInvariant(key[0]);
                    list = segment.Substring(equals + 1).Trim();
                }

                ContractEffectOffer offer = ParseOffer(list, direction, tier, warnings, ref penaltyPackageTiers);
                if (offer == null)
                    continue;
                if (tier != '\0' && table.ContainsTier(tier))
                    warnings?.Add($"Duplicate effect tier '{tier}' in '{segment}'; the later list wins.");
                table.Set(tier, offer);
            }
            if (penaltyPackageTiers != null)
                warnings?.Add("Penalty lists take one package per tier; only the first package is used for " +
                    $"{string.Join(", ", penaltyPackageTiers)}.");
            return table;
        }

        /// <summary>
        /// A QuotaOverhaul key: <see cref="Parse"/>, then every quota effect is skipped with a warning, because
        /// QuotaOverhaul owns the quota. A package left empty by the skip is dropped and a tier left without
        /// packages is absent, so it falls to the all-tier list; an explicit none stays none.
        /// </summary>
        internal static ContractEffectTable ParseQuotaOverhaulFallback(
            string text, ContractEffectDirection direction, ICollection<string> warnings)
        {
            return Parse(text, direction, warnings).Filter(plan =>
            {
                ContractEffectPlan kept = WithoutQuotaEffects(plan);
                if (ReferenceEquals(kept, plan))
                    return plan;
                foreach (ContractEffect effect in plan.Effects)
                {
                    if (ContractEffectKinds.IsQuotaEffect(effect.Kind))
                        warnings?.Add($"Quota effect '{ContractEffectKinds.ToId(effect.Kind)}:" +
                            $"{effect.Amount.ToString(CultureInfo.InvariantCulture)}' is not paid while QuotaOverhaul owns the quota; entry skipped.");
                }
                return kept.IsEmpty ? null : kept;
            });
        }

        /// <summary>
        /// <paramref name="table"/> without every package that holds an xp effect (one mixing xp with other kinds goes
        /// whole): an offer left without packages is absent, so its tier falls back, and an offer without xp is the same
        /// instance. One warning when any package went; null stays null.
        /// </summary>
        internal static ContractEffectTable WithoutRewardXp(ContractEffectTable table, ICollection<string> warnings)
        {
            if (table == null)
                return null;

            int dropped = 0;
            ContractEffectTable filtered = table.Filter(plan =>
            {
                if (!HoldsXp(plan))
                    return plan;
                dropped++;
                return null;
            });
            if (dropped > 0)
                warnings?.Add($"{dropped} package(s) holding xp are not rolled: Y4NGZUpgrades cannot pay reward XP in this " +
                    "lobby (not installed, too old, progression off or Contract Work off).");
            return filtered;
        }

        internal static bool HoldsXp(ContractEffectPlan plan)
        {
            foreach (ContractEffect effect in plan.Effects)
            {
                if (effect.Kind == ContractEffectKind.Xp)
                    return true;
            }
            return false;
        }

        internal static ContractEffectOffer Resolve(ContractEffectDirection direction, char tier,
            ContractEffectTable contractOverride, ContractEffectTable shared)
        {
            return contractOverride?.Get(tier) ?? shared?.Get(tier)
                ?? (direction == ContractEffectDirection.Penalty ? FallbackPenalty : FallbackReward);
        }

        internal static ContractEffectPlan WithoutQuotaEffects(ContractEffectPlan plan)
        {
            List<ContractEffect> kept = null;
            for (int i = 0; i < plan.Effects.Count; i++)
            {
                if (ContractEffectKinds.IsQuotaEffect(plan.Effects[i].Kind))
                {
                    if (kept == null)
                    {
                        kept = new List<ContractEffect>(plan.Effects.Count - 1);
                        for (int previous = 0; previous < i; previous++)
                            kept.Add(plan.Effects[previous]);
                    }
                }
                else if (kept != null)
                {
                    kept.Add(plan.Effects[i]);
                }
            }
            return kept == null ? plan : new ContractEffectPlan(plan.Direction, kept);
        }

        /// <summary>
        /// The list paid while QuotaOverhaul owns the quota. A list holding any quota effect loses every
        /// quota effect, and <paramref name="fallback"/>'s effects go in once, where the first quota effect
        /// stood; the other effects keep their order. An explicit none and a list without a quota effect
        /// come back unchanged (the same instance); a null fallback inserts nothing. A result over
        /// <see cref="MaxEffectsPerList"/> keeps the first ones and counts the rest in <paramref name="dropped"/>.
        /// </summary>
        internal static ContractEffectPlan SwapQuotaEffects(ContractEffectPlan resolved, ContractEffectPlan fallback, out int dropped)
        {
            dropped = 0;
            IReadOnlyList<ContractEffect> effects = resolved.Effects;
            int first = 0;
            while (first < effects.Count && !ContractEffectKinds.IsQuotaEffect(effects[first].Kind))
                first++;
            if (first == effects.Count)
                return resolved;

            var swapped = new List<ContractEffect>(effects.Count + (fallback?.Effects.Count ?? 0));
            for (int i = 0; i < effects.Count; i++)
            {
                if (i == first && fallback != null)
                    swapped.AddRange(fallback.Effects);
                if (!ContractEffectKinds.IsQuotaEffect(effects[i].Kind))
                    swapped.Add(effects[i]);
            }
            if (swapped.Count > MaxEffectsPerList)
            {
                dropped = swapped.Count - MaxEffectsPerList;
                swapped.RemoveRange(MaxEffectsPerList, dropped);
            }
            return new ContractEffectPlan(resolved.Direction, swapped);
        }

        /// <summary>
        /// One tier's list. A list without '|' and without a weight prefix is one package, read by
        /// <see cref="ParseList"/> as a whole. A reward list splits on '|' into at most
        /// <see cref="ContractEffectOffer.MaxPackages"/> packages, each with an optional "weight@" prefix; a
        /// penalty list keeps its first package and records its tier in <paramref name="penaltyPackageTiers"/>
        /// for the key's one warning.
        /// </summary>
        private static ContractEffectOffer ParseOffer(string list, ContractEffectDirection direction, char tier,
            ICollection<string> warnings, ref List<string> penaltyPackageTiers)
        {
            if (list.IndexOf('|') < 0 && WeightSeparator(list) < 0)
                return SingleOrNull(ParseList(list, direction, warnings));

            if (direction == ContractEffectDirection.Penalty)
            {
                (penaltyPackageTiers ??= new List<string>()).Add(tier == '\0' ? "the all-tier list" : tier.ToString());
                int bar = list.IndexOf('|');
                string first = bar < 0 ? list : list.Substring(0, bar);
                first = first.Substring(WeightSeparator(first) + 1).Trim();
                return SingleOrNull(ParseList(first, direction, warnings));
            }

            string tierLabel = tier == '\0' ? "The all-tier list" : "Tier " + tier;
            string[] parts = list.Split('|');
            if (parts.Length > ContractEffectOffer.MaxPackages)
                warnings?.Add($"{tierLabel} lists {parts.Length} packages; packages after the " +
                    $"{ContractEffectOffer.MaxPackages}th are dropped.");

            int count = Math.Min(parts.Length, ContractEffectOffer.MaxPackages);
            var plans = new List<ContractEffectPlan>(count);
            var weights = new List<int>(count);
            bool weighted = false;
            bool unweighted = false;
            for (int i = 0; i < count; i++)
            {
                string part = parts[i].Trim();
                string package = part;
                int weight = ContractEffectOffer.DefaultWeight;
                int at = WeightSeparator(part);
                if (at >= 0)
                {
                    string weightText = part.Substring(0, at).Trim();
                    if (!int.TryParse(weightText, NumberStyles.None, CultureInfo.InvariantCulture, out weight)
                        || weight < 1 || weight > ContractEffectOffer.MaxWeight)
                    {
                        warnings?.Add($"Package '{part}' has an invalid weight '{weightText}' (expected a whole number " +
                            $"from 1 to {ContractEffectOffer.MaxWeight}); package dropped.");
                        continue;
                    }
                    package = part.Substring(at + 1).Trim();
                }
                if (package.Length == 0)
                {
                    warnings?.Add($"Empty package in '{list}'; package dropped.");
                    continue;
                }

                ContractEffectPlan plan = ParseList(package, direction, warnings);
                if (plan == null)
                    continue;
                plans.Add(plan);
                weights.Add(weight);
                if (at >= 0)
                    weighted = true;
                else
                    unweighted = true;
            }

            if (weighted && unweighted)
                warnings?.Add($"{tierLabel} mixes weighted and unweighted packages; each unweighted package weighs " +
                    $"{ContractEffectOffer.DefaultWeight}.");
            return plans.Count == 0 ? null : new ContractEffectOffer(plans, weights);
        }

        // The '@' ending a package's weight prefix: one before the package's first ':', or anywhere in a
        // package without ':'; -1 when the package has no weight prefix.
        private static int WeightSeparator(string package)
        {
            int at = package.IndexOf('@');
            if (at < 0)
                return -1;
            int colon = package.IndexOf(':');
            return colon < 0 || at < colon ? at : -1;
        }

        private static ContractEffectOffer SingleOrNull(ContractEffectPlan plan) =>
            plan == null ? null : ContractEffectOffer.Single(plan);

        private static ContractEffectPlan ParseList(string text, ContractEffectDirection direction, ICollection<string> warnings)
        {
            if (string.Equals(text, "none", StringComparison.OrdinalIgnoreCase))
                return ContractEffectPlan.Empty(direction);

            string[] entries = text.Split(',');
            if (entries.Length > MaxEffectsPerList)
                warnings?.Add($"Effect list '{text}' exceeds {MaxEffectsPerList} entries; extras were dropped.");
            int count = Math.Min(entries.Length, MaxEffectsPerList);
            var effects = new List<ContractEffect>(count);
            for (int i = 0; i < count; i++)
            {
                string entry = entries[i].Trim();
                if (!TryParseEffect(entry, direction, warnings, out ContractEffect effect))
                    warnings?.Add($"Invalid {direction.ToString().ToLowerInvariant()} effect '{entry}'; entry skipped.");
                else
                    effects.Add(effect);
            }
            // An entirely malformed list is skipped, not treated as an explicit "none".
            return effects.Count == 0 ? null : new ContractEffectPlan(direction, effects);
        }

        private static bool TryParseEffect(string entry, ContractEffectDirection direction, ICollection<string> warnings,
            out ContractEffect effect)
        {
            effect = default;
            string[] parts = entry.Split(':');
            if (parts.Length < 2 || !ContractEffectKinds.TryParse(parts[0], out ContractEffectKind kind))
                return false;
            if (direction == ContractEffectDirection.Penalty && !ContractEffectKinds.PenaltyAccepts(kind))
                return false;

            string value = parts[1].Trim();
            switch (kind)
            {
                case ContractEffectKind.QuotaPercent:
                    if (parts.Length != 2
                        || !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double percent)
                        || double.IsNaN(percent) || percent <= 0d || percent > 100d)
                        return false;
                    effect = new ContractEffect(kind, percent);
                    return true;
                case ContractEffectKind.QuotaFlat:
                case ContractEffectKind.Credits:
                case ContractEffectKind.Xp:
                    long max = kind == ContractEffectKind.Xp ? MaxRewardXp : MaxCreditAmount;
                    if (parts.Length != 2
                        || !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long amount)
                        || amount < 1)
                        return false;
                    if (amount > max)
                    {
                        warnings?.Add($"Effect '{entry}' exceeds the {max.ToString(CultureInfo.InvariantCulture)} " +
                            $"limit; {max.ToString(CultureInfo.InvariantCulture)} is used.");
                        amount = max;
                    }
                    effect = new ContractEffect(kind, amount);
                    return true;
                case ContractEffectKind.NextLandingItem:
                    if (parts.Length > 3 || value.Length == 0)
                        return false;
                    int quantity = 1;
                    if (parts.Length == 3 && (!TryPositiveInt(parts[2].Trim(), out quantity) || quantity > MaxItemQuantity))
                        return false;
                    effect = new ContractEffect(kind, quantity, value, value);
                    return true;
                case ContractEffectKind.ShipUpgrade:
                    // Ship Systems owns enum membership; keep this parser independent of that optional assembly.
                    if (parts.Length != 2 || !IsIdentifier(value))
                        return false;
                    effect = new ContractEffect(kind, 1d, value, SplitCapitals(value));
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryPositiveInt(string text, out int value) =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= 1;

        private static bool IsIdentifier(string text)
        {
            if (text.Length == 0 || (!char.IsLetter(text[0]) && text[0] != '_'))
                return false;
            for (int i = 1; i < text.Length; i++)
            {
                if (!char.IsLetterOrDigit(text[i]) && text[i] != '_')
                    return false;
            }
            return true;
        }

        private static string SplitCapitals(string text)
        {
            var label = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (i > 0 && char.IsUpper(text[i])
                    && (!char.IsUpper(text[i - 1]) || (i + 1 < text.Length && char.IsLower(text[i + 1]))))
                    label.Append(' ');
                label.Append(text[i]);
            }
            return label.ToString();
        }
    }
}
