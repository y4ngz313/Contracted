using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Escalations.Congregation
{
    /// <summary>
    /// Which weathers block The Congregation (#1702). Unity-free so the headless suite can link it.
    /// The ban is tested against both of vanilla's weather fields because WeatherRegistry can change
    /// one of them after landing.
    /// </summary>
    internal static class CongregationWeatherBan
    {
        internal const string DefaultBannedWeathers = "Flooded";

        internal static bool IsBanned(string bannedList, string levelWeatherName, string timeOfDayWeatherName)
        {
            return WeatherNameMatch.ListMatches(bannedList, levelWeatherName)
                || WeatherNameMatch.ListMatches(bannedList, timeOfDayWeatherName);
        }

        internal static float EffectiveWeight(float configuredWeight, string bannedList, string levelWeatherName, string timeOfDayWeatherName)
        {
            if (IsBanned(bannedList, levelWeatherName, timeOfDayWeatherName))
                return 0f;

            if (configuredWeight < 0f)
                return 0f;

            return configuredWeight > 1f ? 1f : configuredWeight;
        }
    }
}
