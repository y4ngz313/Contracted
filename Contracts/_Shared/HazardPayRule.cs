using System;
using System.Globalization;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>Hazard pay: the quota cut a completed contract earns on a configured weather.</summary>
    internal static class HazardPayRule
    {
        private static readonly char[] EntrySeparators = { ',', ';' };

        /// <summary>
        /// Hazard pay is due for a completed contract while Contracted's quota math is on. Paying it once per
        /// outcome is the caller's latch.
        /// </summary>
        internal static bool Pays(bool hasContract, bool completed, bool quotaMathOn) => hasContract && completed && quotaMathOn;

        /// <summary>
        /// The percent <paramref name="config"/> (Weather=percent entries, split by commas or semicolons) gives
        /// <paramref name="weatherName"/>: the first entry whose name matches (<see cref="WeatherNameMatch.Matches"/>)
        /// and whose value is a whole number, clamped to 0-100. True only above 0;
        /// <paramref name="configuredName"/> is that entry's name.
        /// </summary>
        internal static bool TryGetPercent(string config, string weatherName, out int percent, out string configuredName)
        {
            percent = 0;
            configuredName = string.Empty;
            if (string.IsNullOrEmpty(config))
                return false;

            foreach (string entry in config.Split(EntrySeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = entry.IndexOf('=');
                if (separator <= 0 || separator >= entry.Length - 1)
                    continue;

                string key = entry.Substring(0, separator).Trim();
                string rawValue = entry.Substring(separator + 1).Trim();
                if (!WeatherNameMatch.Matches(weatherName, key))
                    continue;

                if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                    continue;

                percent = Math.Max(0, Math.Min(parsed, 100));
                configuredName = key;
                return percent > 0;
            }

            return false;
        }
    }
}
