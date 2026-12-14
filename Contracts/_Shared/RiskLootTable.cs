using System;
using System.Collections.Generic;
using Y4NGZCompany.Core;

namespace Y4NGZCompany.Contracts._Shared
{
    internal sealed class RiskLootTable
    {
        private readonly Action<string> _rejected;
        private readonly IReadOnlyList<WeightedLootEntry> _defaultEntries;
        private string _cachedRaw;
        private Dictionary<char, List<WeightedLootEntry>> _cached;

        internal RiskLootTable(string defaultTable, Action<string> rejected = null)
        {
            _rejected = rejected;
            Dictionary<char, List<WeightedLootEntry>> defaults = Parse(defaultTable);
            _defaultEntries = defaults.TryGetValue('C', out List<WeightedLootEntry> entries)
                ? entries
                : Array.Empty<WeightedLootEntry>();
        }

        internal IReadOnlyList<WeightedLootEntry> For(string configuredTable, string risk)
        {
            string raw = configuredTable ?? string.Empty;
            if (!string.Equals(raw, _cachedRaw, StringComparison.Ordinal))
            {
                _cached = Parse(raw);
                _cachedRaw = raw;
            }

            if (TryParseTier(risk, out char tier) && _cached.TryGetValue(tier, out List<WeightedLootEntry> entries))
                return entries;
            if (_cached.TryGetValue('C', out List<WeightedLootEntry> fallback))
                return fallback;
            return _defaultEntries;
        }

        private Dictionary<char, List<WeightedLootEntry>> Parse(string configuredTable)
        {
            var tiers = new Dictionary<char, List<WeightedLootEntry>>();
            if (string.IsNullOrWhiteSpace(configuredTable))
                return tiers;

            string[] assignments = configuredTable.Split(',');
            for (int i = 0; i < assignments.Length; i++)
            {
                string assignment = assignments[i].Trim();
                if (assignment.Length == 0)
                    continue;

                int separator = assignment.IndexOf('=');
                if (separator <= 0
                    || separator == assignment.Length - 1
                    || !TryParseTier(assignment.Substring(0, separator), out char tier))
                {
                    _rejected?.Invoke(assignment);
                    continue;
                }

                List<WeightedLootEntry> entries = WeightedLootPool.Parse(assignment.Substring(separator + 1), _rejected);
                if (entries.Count > 0)
                    tiers[tier] = entries;
            }

            return tiers;
        }

        private static bool TryParseTier(string risk, out char tier)
        {
            string value = risk?.Trim();
            tier = value != null && value.Length == 1 ? char.ToUpperInvariant(value[0]) : '\0';
            return tier == 'C' || tier == 'B' || tier == 'A' || tier == 'S';
        }
    }
}
