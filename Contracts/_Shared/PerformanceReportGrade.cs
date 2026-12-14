namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>#1684: the contract outcome the grade reads. A byte, like the other report fields.</summary>
    internal enum PerformanceReportContractResult : byte
    {
        /// <summary>No contract was taken this round.</summary>
        None = 0,
        Success = 1,
        Failure = 2,
    }

    /// <summary>
    /// #1684: the performance report's GRADE letter. The host computes it once per round end
    /// (<c>MoonContractRoundEndState.ApplyEndOfRoundEffects</c>) and every client renders the
    /// letter the host sent, so no machine grades from its own per-machine inputs. Engine-free
    /// so tests/PerformanceReportRegression runs it.
    /// </summary>
    internal static class PerformanceReportGrade
    {
        /// <summary>
        /// The grade for one round: <c>S</c>, <c>A</c>, <c>B</c>, <c>C</c>, <c>D</c> or <c>F</c>.
        ///
        /// <para>A round where every player died is <c>F</c>. Otherwise the score starts at 0:</para>
        /// <list type="bullet">
        /// <item><description>Scrap: <paramref name="scrapCollected"/> / <paramref name="levelScrapTotal"/>,
        /// vanilla's own ratio (<c>HUDManager.FillEndGameStats</c>). At least 0.99 is +2, else at least
        /// 0.60 is +1, else at most 0.25 is -1. A level with no scrap total gives no scrap points.</description></item>
        /// <item><description>Casualties: nobody dead is +1; two or more dead, or half the crew or more
        /// (<c>deaths * 2 &gt;= max(1, crewCount)</c>), is -1.</description></item>
        /// <item><description>Contract: success +1, failure -1, no contract 0.</description></item>
        /// <item><description>Optional objectives: +1 when at least one was available and every
        /// available one was completed.</description></item>
        /// </list>
        /// <para>Letters: -2 or lower <c>F</c>, -1 <c>D</c>, 0 <c>C</c>, 1 <c>B</c>, 2 <c>A</c>, 3 or higher <c>S</c>.</para>
        /// </summary>
        internal static char Compute(
            int scrapCollected,
            float levelScrapTotal,
            int crewCount,
            int deaths,
            bool allDead,
            PerformanceReportContractResult contract,
            int sideObjectivesAvailable,
            int sideObjectivesCompleted)
        {
            if (allDead)
                return 'F';

            int score = 0;
            if (levelScrapTotal > 0f)
            {
                float ratio = scrapCollected / levelScrapTotal;
                if (ratio >= 0.99f)
                    score += 2;
                else if (ratio >= 0.60f)
                    score += 1;
                else if (ratio <= 0.25f)
                    score -= 1;
            }

            if (deaths <= 0)
                score += 1;
            else if (deaths >= 2 || deaths * 2 >= (crewCount < 1 ? 1 : crewCount))
                score -= 1;

            if (contract == PerformanceReportContractResult.Success)
                score += 1;
            else if (contract == PerformanceReportContractResult.Failure)
                score -= 1;

            if (sideObjectivesAvailable >= 1 && sideObjectivesCompleted >= sideObjectivesAvailable)
                score += 1;

            return ScoreToLetter(score);
        }

        /// <summary>True for a letter <see cref="Compute"/> can return; the wire reads anything else as no grade.</summary>
        internal static bool IsGrade(char letter)
        {
            switch (letter)
            {
                case 'S':
                case 'A':
                case 'B':
                case 'C':
                case 'D':
                case 'F':
                    return true;
                default:
                    return false;
            }
        }

        private static char ScoreToLetter(int score)
        {
            if (score <= -2)
                return 'F';
            switch (score)
            {
                case -1: return 'D';
                case 0: return 'C';
                case 1: return 'B';
                case 2: return 'A';
                default: return 'S';
            }
        }
    }
}
