using System;
using System.Collections.Generic;
using System.Text;
using BepInEx.Logging;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Reports an allow or deny list entry that matches no known moon, constellation or interior:
    /// a Warning with the closest name when the entry looks like a typo, an Info otherwise (the
    /// moon or interior's mod may simply not be installed). Once per session per entry. Depends on
    /// nothing but BepInEx logging and <see cref="LogGate"/> so a test can link this file.
    /// </summary>
    internal static class ContractConfigWarnings
    {
        internal static void ReportUnmatched(
            ManualLogSource log,
            string contract,
            string listKey,
            string kindLabel,
            string entry,
            IReadOnlyCollection<string> knownNames)
        {
            if (log == null
                || !LogGate.Once("Contracted.Config.unmatched." + contract + "." + listKey + "." + entry, LogScope.Session))
            {
                return;
            }

            string closest = ClosestName(entry, knownNames);
            if (closest != null)
            {
                log.LogWarning(
                    $"[MoonContracts.Config] {contract} '{listKey}' entry '{entry}' matches no {kindLabel}; did you mean '{closest}'? "
                    + "The entry never matches, so the contract is not offered where you meant; fix the spelling in the Contracted config.");
                return;
            }

            log.LogInfo(
                $"[MoonContracts.Config] {contract} '{listKey}' entry '{entry}' matches no installed {kindLabel}; ignored "
                + $"(expected when that {kindLabel}'s mod is not installed).");
        }

        /// <summary>The known name whose normalized form equals the entry's or sits within two edits of it (one edit per three characters for a short entry), or null.</summary>
        internal static string ClosestName(string entry, IReadOnlyCollection<string> knownNames)
        {
            if (knownNames == null)
                return null;

            string normalizedEntry = Normalize(entry);
            if (normalizedEntry.Length == 0)
                return null;

            int allowed = Math.Min(2, normalizedEntry.Length / 3);
            string best = null;
            int bestDistance = int.MaxValue;
            foreach (string known in knownNames)
            {
                string normalizedKnown = Normalize(known);
                int distance = EditDistance(normalizedEntry, normalizedKnown, allowed);
                string unnumbered = normalizedKnown.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
                if (unnumbered.Length > 0 && unnumbered.Length != normalizedKnown.Length)
                    distance = Math.Min(distance, EditDistance(normalizedEntry, unnumbered, allowed));
                if (distance <= allowed && distance < bestDistance)
                {
                    best = known;
                    bestDistance = distance;
                }
            }

            return best;
        }

        private static string Normalize(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            var builder = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsLetterOrDigit(value[i]))
                    builder.Append(char.ToLowerInvariant(value[i]));
            }

            return builder.ToString();
        }

        /// <summary>Levenshtein distance, or <paramref name="limit"/> + 1 as soon as it must exceed the limit.</summary>
        private static int EditDistance(string a, string b, int limit)
        {
            if (Math.Abs(a.Length - b.Length) > limit)
                return limit + 1;

            int[] previous = new int[b.Length + 1];
            int[] current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++)
                previous[j] = j;

            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                int rowMinimum = current[0];
                for (int j = 1; j <= b.Length; j++)
                {
                    int substitution = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                    current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), substitution);
                    if (current[j] < rowMinimum)
                        rowMinimum = current[j];
                }

                if (rowMinimum > limit)
                    return limit + 1;

                int[] swap = previous;
                previous = current;
                current = swap;
            }

            return previous[b.Length];
        }
    }
}
