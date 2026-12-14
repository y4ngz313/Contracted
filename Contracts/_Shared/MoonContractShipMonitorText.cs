namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The ship monitor's contract lines as rich text. Pure BCL, so TerminalCompatibilityRegression runs it.
    /// </summary>
    internal static class MoonContractShipMonitorText
    {
        /// <summary>The characters left for a REWARD value on the monitor's row after "REWARD: ".</summary>
        internal const int ShipMonitorWidth = 20;

        /// <summary>The characters one row of the monitor shows ("ORBITING: 41 Experimentation" fills a row).</summary>
        internal const int ShipMonitorRowCharacters = 29;

        /// <summary>
        /// The rows that fit between the monitor's margins at the paragraph spacing the monitor writes (computed
        /// from the #1955 S10-P2 shots for 0.75 of vanilla; an eighth row would run past the screen's bottom edge).
        /// The worst case uses all seven: six lines, OBJECTIVE wrapping once.
        /// </summary>
        internal const int ShipMonitorRowBudget = 7;

        private const string LabelColor = "#00D7E6";
        private const string ValueColor = "#00FF0D";
        private const string RewardColor = "#FFFFFF";

        /// <summary>The monitor's REWARD value: the summary shortened to <see cref="ShipMonitorWidth"/>.</summary>
        internal static string Reward(string rewardSummary) =>
            ContractEffectSummaryFit.Shorten(rewardSummary, ShipMonitorWidth, more: true);

        /// <summary>The Pest Control objective when the moon's risk needs more than one capture.</summary>
        internal static string TrapObjective(int required) => $"Trap and contain {required} specimens";

        /// <summary>
        /// ORBITING, CONTRACT, RISK and WEATHER; then, unless <paramref name="objective"/> is null (a moon that
        /// shows no contract), OBJECTIVE and last REWARD, left out when <see cref="Reward"/> is empty.
        /// </summary>
        internal static string Build(
            string orbiting, string contract, string risk, string weather, string objective, string rewardSummary)
        {
            // A8-F8: cap overly long moon names to one monitor row so REWARD is never pushed off the screen.
            string fittedOrbiting = FitSingleRow(orbiting, ShipMonitorRowCharacters - "ORBITING: ".Length);
            string text =
                Line("ORBITING", fittedOrbiting) + "\n" +
                Line("CONTRACT", contract) + "\n" +
                Line("RISK", risk) + "\n" +
                Line("WEATHER", weather);
            if (objective == null)
                return text;

            text += "\n" + Line("OBJECTIVE", objective);
            string reward = Reward(rewardSummary);
            return reward.Length > 0 ? text + "\n" + Line("REWARD", reward, RewardColor, RewardColor) : text;
        }

        private static string FitSingleRow(string value, int maxChars)
        {
            if (string.IsNullOrEmpty(value) || maxChars <= 3 || value.Length <= maxChars)
                return value ?? string.Empty;
            return value.Substring(0, maxChars - 3).TrimEnd() + "...";
        }

        private static string Line(string label, string value, string labelColor = LabelColor, string valueColor = ValueColor)
        {
            return $"<color={labelColor}>{label}:</color> <color={valueColor}>{EscapeRichText(value)}</color>";
        }

        private static string EscapeRichText(string value)
        {
            return (value ?? string.Empty)
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;");
        }
    }
}
