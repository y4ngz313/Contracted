using System;

namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    /// <summary>
    /// #2226 D3: Unity-free pulse and high-visibility occluded halo parameters for the recurring
    /// 8 s objective pity hint window. Replaces the flat near-invisible 0.18 occluded alpha with a
    /// clear breathing pulse (~0.42..0.72 effective occluded alpha). Linked by
    /// <c>ContractHudPresentationRegression</c>.
    /// </summary>
    internal static class ObjectivePityPulsePolicy
    {
        internal const float LegacyOccludedAlpha = 0.18f;

        /// <summary>Peak near-band halo alpha during a pity window (vs Core's stock 0.45).</summary>
        internal const float PityNearAlpha = 0.78f;
        /// <summary>Peak far-band halo alpha during a pity window (vs Core's stock 0.18).</summary>
        internal const float PityFarAlpha = 0.36f;
        /// <summary>Through-wall retention factor during a pity window (vs Core's stock 0.40).</summary>
        internal const float PityHiddenAlphaFactor = 0.92f;

        /// <summary>Minimum wave multiplier at the trough of a breathing cycle.</summary>
        internal const float MinPulseWave = 0.58f;
        /// <summary>Maximum wave multiplier at the crest of a breathing cycle.</summary>
        internal const float MaxPulseWave = 1.0f;
        /// <summary>Breathing frequency in cycles per second (~10 pulses across an 8 s window).</summary>
        internal const float PulseFrequencyHz = 1.25f;

        /// <summary>
        /// Smooth cosine breathing wave in <c>[MinPulseWave, MaxPulseWave]</c>, starting at crest
        /// (<c>1.0</c>) when <paramref name="elapsedSeconds"/> is 0 so the window opens brightly.
        /// </summary>
        internal static float PulseWave(float elapsedSeconds)
        {
            if (float.IsNaN(elapsedSeconds) || float.IsInfinity(elapsedSeconds) || elapsedSeconds <= 0f)
                return MaxPulseWave;

            double angle = 2.0 * Math.PI * PulseFrequencyHz * elapsedSeconds;
            float unit = (float)(0.5 * (1.0 + Math.Cos(angle)));
            return MinPulseWave + (MaxPulseWave - MinPulseWave) * unit;
        }

        /// <summary>
        /// Effective occluded near-band alpha on screen at <paramref name="elapsedSeconds"/> into the
        /// pity window (assuming full pop-in envelope = 1). Always well above the old 0.18 level.
        /// </summary>
        internal static float EffectiveOccludedAlpha(float elapsedSeconds)
        {
            return PityNearAlpha * PityHiddenAlphaFactor * PulseWave(elapsedSeconds);
        }
    }
}
