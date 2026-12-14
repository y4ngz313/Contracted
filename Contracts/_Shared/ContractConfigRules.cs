using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Y4NGZCompany.Contracts._Shared
{
    public static class ContractConfigRules
    {
        internal const string DefaultContractWeights =
            "None=2,Whistleblower=1,BlackoutAudit=1,ShadowRaid=1,ContainmentBreach=1,Survey=1,Payload=1,PestControl=1,WasteDisposal=1," +
            // The LGU-backed directives roll at the same base weight; the LGU capability
            // gate, not the weight, is what keeps them out of the pool without that mod.
            "LguDataRetrieval=1,LguExtermination=1,LguExtraction=1,LguExorcism=1,LguDefusal=1";

        internal static Dictionary<MoonContractType, int> ParseContractWeights(string value)
        {
            var result = new Dictionary<MoonContractType, int>();
            foreach (string entry in SplitEntries(value, ','))
            {
                string key;
                string rawValue;
                if (!TrySplitPair(entry, out key, out rawValue))
                    continue;
                MoonContractType contract;
                if (!TryParseContract(key, out contract))
                    continue;
                int weight;
                if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out weight))
                    continue;

                result[contract] = Math.Max(0, weight);
            }

            return result;
        }

        internal static Dictionary<string, Dictionary<MoonContractType, int>> ParseScopedContractWeights(string value)
        {
            var result = new Dictionary<string, Dictionary<MoonContractType, int>>(StringComparer.OrdinalIgnoreCase);
            foreach (string scopeEntry in SplitEntries(value, ';'))
            {
                int separator = scopeEntry.IndexOf(':');
                if (separator <= 0 || separator >= scopeEntry.Length - 1)
                    continue;

                string scope = NormalizeLookupKey(scopeEntry.Substring(0, separator));
                if (string.IsNullOrWhiteSpace(scope))
                    continue;

                var weights = ParseContractWeights(scopeEntry.Substring(separator + 1));
                if (weights.Count == 0)
                    continue;

                result[scope] = weights;
            }

            return result;
        }

        internal static Dictionary<char, int> ParseTierIntMap(string value)
        {
            var result = new Dictionary<char, int>();
            foreach (string entry in SplitEntries(value, ','))
            {
                string key;
                string rawValue;
                if (!TrySplitPair(entry, out key, out rawValue))
                    continue;
                char tier;
                if (!TryParseTier(key, out tier))
                    continue;
                int parsed;
                if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    continue;

                result[tier] = parsed;
            }

            return result;
        }

        internal static Dictionary<char, float> ParseTierFloatMap(string value)
        {
            var result = new Dictionary<char, float>();
            foreach (string entry in SplitEntries(value, ','))
            {
                string key;
                string rawValue;
                if (!TrySplitPair(entry, out key, out rawValue))
                    continue;
                char tier;
                if (!TryParseTier(key, out tier))
                    continue;
                float parsed;
                if (!float.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                    continue;

                result[tier] = parsed;
            }

            return result;
        }

        internal static bool NameMatches(string actualName, string configuredName)
        {
            if (string.IsNullOrWhiteSpace(actualName) || string.IsNullOrWhiteSpace(configuredName))
                return false;

            string actual = actualName.Trim();
            string configured = configuredName.Trim();
            if (actual.Equals(configured, StringComparison.OrdinalIgnoreCase))
                return true;
            if (actual.IndexOf(configured, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (configured.IndexOf(actual, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            string normalizedActual = NormalizeLookupKey(actual);
            string normalizedConfigured = NormalizeLookupKey(configured);
            if (string.IsNullOrWhiteSpace(normalizedActual) || string.IsNullOrWhiteSpace(normalizedConfigured))
                return false;

            return normalizedActual == normalizedConfigured
                   || normalizedActual.Contains(normalizedConfigured)
                   || normalizedConfigured.Contains(normalizedActual);
        }

        internal static char ResolveRiskTier(string risk)
        {
            if (string.IsNullOrWhiteSpace(risk))
                return '\0';

            string normalized = risk.Trim().ToUpperInvariant()
                .Replace("RISK", string.Empty)
                .Replace("LEVEL", string.Empty)
                .Replace(":", string.Empty)
                .Trim();

            for (int i = 0; i < normalized.Length; i++)
            {
                char c = NormalizeTier(normalized[i]);
                if (c != '\0')
                    return c;
            }

            return '\0';
        }

        internal static bool TryParseContract(string value, out MoonContractType contract)
        {
            contract = MoonContractType.None;
            string normalized = NormalizeLookupKey(value);
            if (string.IsNullOrWhiteSpace(normalized))
                return false;

            switch (normalized)
            {
                case "none":
                case "salvage":
                    contract = MoonContractType.None;
                    return true;
                case "whistleblower":
                    contract = MoonContractType.Whistleblower;
                    return true;
                case "blackoutaudit":
                case "blackout":
                    contract = MoonContractType.BlackoutAudit;
                    return true;
                case "shadowraid":
                case "blacksite":
                    contract = MoonContractType.ShadowRaid;
                    return true;
                case "containmentbreach":
                case "containment":
                    contract = MoonContractType.ContainmentBreach;
                    return true;
                case "survey":
                    contract = MoonContractType.Survey;
                    return true;
                case "wastedisposal":
                case "incinerator":
                case "scrapincineration":
                    contract = MoonContractType.WasteDisposal;
                    return true;
                case "pestcontrol":
                case "pest":
                    contract = MoonContractType.PestControl;
                    return true;
                // The LGU-backed directives. Each accepts its enum name, its display
                // name, its short name and the bare noun a player is most likely to type.
                // "defuse" and "dead drop" name no contract: they deliberately do not
                // resolve to LGU's Defusal, so a stale weight for the removed native Defuse
                // case is skipped instead of moving onto a different contract.
                case "lgudataretrieval":
                case "dataretrieval":
                case "lgudata":
                case "data":
                    contract = MoonContractType.LguDataRetrieval;
                    return true;
                case "lguextermination":
                case "extermination":
                case "lguexterm":
                case "exterm":
                case "exterminator":
                    contract = MoonContractType.LguExtermination;
                    return true;
                case "lguextraction":
                case "extraction":
                case "lguextract":
                case "extract":
                    contract = MoonContractType.LguExtraction;
                    return true;
                case "lguexorcism":
                case "exorcism":
                    contract = MoonContractType.LguExorcism;
                    return true;
                case "lgudefusal":
                case "defusal":
                case "defusalcontract":
                case "bombdefusal":
                    contract = MoonContractType.LguDefusal;
                    return true;
                default:
                    return Enum.TryParse(value, true, out contract);
            }
        }

        internal static string NormalizeLookupKey(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var builder = new StringBuilder(value.Length);
            foreach (char c in value.Trim().ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c))
                    builder.Append(c);
            }

            return builder.ToString();
        }

        private static IEnumerable<string> SplitEntries(string value, char separator)
        {
            if (string.IsNullOrWhiteSpace(value))
                yield break;

            string[] entries = value.Split(new[] { separator }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < entries.Length; i++)
            {
                string entry = entries[i].Trim();
                if (!string.IsNullOrWhiteSpace(entry))
                    yield return entry;
            }
        }

        private static bool TrySplitPair(string entry, out string key, out string value)
        {
            key = string.Empty;
            value = string.Empty;
            if (string.IsNullOrWhiteSpace(entry))
                return false;

            int separator = entry.IndexOf('=');
            if (separator <= 0 || separator >= entry.Length - 1)
                return false;

            key = entry.Substring(0, separator).Trim();
            value = entry.Substring(separator + 1).Trim();
            return !string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value);
        }

        private static bool TryParseTier(string value, out char tier)
        {
            tier = '\0';
            if (string.IsNullOrWhiteSpace(value))
                return false;

            for (int i = 0; i < value.Length; i++)
            {
                tier = NormalizeTier(value[i]);
                if (tier != '\0')
                    return true;
            }

            return false;
        }

        private static char NormalizeTier(char tier)
        {
            switch (char.ToUpperInvariant(tier))
            {
                case 'S':
                    return 'S';
                case 'A':
                    return 'A';
                case 'B':
                    return 'B';
                case 'C':
                    return 'C';
                case 'D':
                    return 'D';
                default:
                    return '\0';
            }
        }
    }
}
