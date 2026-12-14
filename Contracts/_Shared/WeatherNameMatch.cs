namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Unity-free weather name matching shared by hazard pay and the Congregation weather ban.
    /// Names ignore case, spaces, '-' and '_'.
    /// </summary>
    internal static class WeatherNameMatch
    {
        private static readonly char[] ListSeparators = { ',', ';' };

        internal static bool Matches(string actualName, string configuredName)
        {
            string actual = Normalize(actualName);
            string configured = Normalize(configuredName);
            if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(configured))
                return false;

            return actual == configured
                || actual.Contains(configured)
                || configured.Contains(actual)
                || actual == "eclipsed" && configured == "eclipse";
        }

        internal static bool ListMatches(string configuredList, string actualName)
        {
            if (string.IsNullOrWhiteSpace(configuredList) || string.IsNullOrWhiteSpace(actualName))
                return false;

            string[] entries = configuredList.Split(ListSeparators, System.StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < entries.Length; i++)
            {
                if (Matches(actualName, entries[i].Trim()))
                    return true;
            }

            return false;
        }

        internal static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            return value.Trim()
                .ToLowerInvariant()
                .Replace(" ", string.Empty)
                .Replace("-", string.Empty)
                .Replace("_", string.Empty);
        }
    }
}
