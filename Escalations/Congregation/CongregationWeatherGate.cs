using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Core.Compatibility;

namespace Y4NGZCompany.Escalations.Congregation
{
    /// <summary>
    /// Host-side reader for the Congregation weather ban (#1702). The two weather fields are the
    /// ones WeatherRegistry and WeatherTweaks write (see <see cref="WeatherChangeAlerts"/>), so a
    /// change after landing is seen by the trigger-time re-check.
    /// </summary>
    internal static class CongregationWeatherGate
    {
        /// <summary>
        /// True when either weather field is in the banned list. <paramref name="weatherName"/> is the
        /// matching name, or the current level weather name when nothing is banned.
        /// </summary>
        internal static bool IsCurrentWeatherBanned(out string weatherName)
        {
            bool banned = TryFindBanned(out string bannedName, out string levelName);
            weatherName = banned ? bannedName : levelName;
            return banned;
        }

        /// <summary>The configured weight, or 0 when banned; <paramref name="bannedWeatherName"/> is null when not banned.</summary>
        internal static float CurrentWeight(float configuredWeight, out string bannedWeatherName)
        {
            ReadNames(out string levelName, out string timeOfDayName);
            string list = BannedList();
            bannedWeatherName = BannedName(list, levelName, timeOfDayName);
            return CongregationWeatherBan.EffectiveWeight(configuredWeight, list, levelName, timeOfDayName);
        }

        private static bool TryFindBanned(out string bannedName, out string levelName)
        {
            ReadNames(out levelName, out string timeOfDayName);
            bannedName = BannedName(BannedList(), levelName, timeOfDayName);
            return bannedName != null;
        }

        private static string BannedName(string list, string levelName, string timeOfDayName)
        {
            if (WeatherNameMatch.ListMatches(list, levelName))
                return levelName;
            return WeatherNameMatch.ListMatches(list, timeOfDayName) ? timeOfDayName : null;
        }

        private static string BannedList()
        {
            return ContractsBootstrap.CultEscalationBannedWeathers?.Value ?? CongregationWeatherBan.DefaultBannedWeathers;
        }

        private static void ReadNames(out string levelName, out string timeOfDayName)
        {
            StartOfRound start = StartOfRound.Instance;
            levelName = start != null && start.currentLevel != null ? NameOf(start.currentLevel.currentWeather) : null;
            TimeOfDay timeOfDay = TimeOfDay.Instance;
            timeOfDayName = timeOfDay != null ? NameOf(timeOfDay.currentLevelWeather) : null;
        }

        /// <summary>WeatherRegistry's name when it can give one, else the vanilla enum name.</summary>
        private static string NameOf(LevelWeatherType weather)
        {
            string registryName = WeatherChangeAlerts.TryGetRegistryName(weather);
            return !string.IsNullOrWhiteSpace(registryName) ? registryName : weather.ToString();
        }
    }
}
