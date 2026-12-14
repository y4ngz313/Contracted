using System;

namespace Y4NGZCompany.Contracts.WasteDisposal
{
    /// <summary>Pure rules shared by runtime code and the focused regression executable.</summary>
    internal static class WasteDisposalIncineratorRules
    {
        internal const float DefaultBurnSecondsPerScrapValue = 0.6f;
        /// <summary>Share of burned scrap value returned as the Fused Slag Ingot (#1702 / B2-F1).</summary>
        internal const float DefaultSlagIngotReturnRatio = 0.70f;

        internal static float CalculateBurnDurationSeconds(int committedScrapValue, float secondsPerValue)
        {
            if (float.IsNaN(secondsPerValue) || float.IsInfinity(secondsPerValue) || secondsPerValue <= 0f)
                secondsPerValue = DefaultBurnSecondsPerScrapValue;
            return (float)Math.Min(60d, Math.Max(0, committedScrapValue) * (double)secondsPerValue);
        }

        internal static int CalculateSlagIngotValue(int burnedScrapValue, float returnRatio = DefaultSlagIngotReturnRatio)
        {
            if (burnedScrapValue <= 0)
                return 0;
            if (float.IsNaN(returnRatio) || float.IsInfinity(returnRatio))
                returnRatio = DefaultSlagIngotReturnRatio;
            float clamped = Math.Max(0.1f, Math.Min(1.0f, returnRatio));
            decimal rounded = Math.Round(burnedScrapValue * (decimal)clamped, MidpointRounding.AwayFromZero);
            return (int)Math.Min(burnedScrapValue, Math.Max(1m, rounded));
        }
    }
}
