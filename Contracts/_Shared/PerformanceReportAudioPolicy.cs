using System;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>A sound the performance report sequence plays; the host resolves the vanilla clip.</summary>
    internal enum PerformanceReportCue
    {
        /// <summary>A cell pops on.</summary>
        Reveal,
        /// <summary>A counting value lands on its final figure.</summary>
        Settle,
        /// <summary>The GRADE letter lands after its flicker.</summary>
        Grade,
        /// <summary>CONTRACT reveals FAILURE, or the GRADE letter lands on F; it replaces that cell's Reveal or Grade cue.</summary>
        Failure,
    }

    /// <summary>The vanilla HUDManager clip a report cue plays; the Unity host reads the field.</summary>
    internal enum PerformanceReportClip
    {
        /// <summary><c>HUDManager.dialogueBleeps[3]</c>, ComputerBeep4: one of the ship computer's dialogue bleeps.</summary>
        ComputerBeep4,
        /// <summary><c>HUDManager.tipsSFX[1]</c>, TipsHUD2: the second HUD tip chime.</summary>
        TipsHUD2,
        /// <summary><c>HUDManager.levelIncreaseSFX</c>, LevelUp: the XP window's rank-up sting.</summary>
        LevelUp,
        /// <summary><c>HUDManager.levelDecreaseSFX</c>, LevelDown: the XP window's rank-down sting.</summary>
        LevelDown,
    }

    /// <summary>
    /// The report's sound routing and mix, engine-free so the regression suites read the same table the game plays.
    /// Every cue is a vanilla HUDManager clip played once on <c>HUDManager.UIAudio</c>, with no mixer group, at the
    /// scale vanilla plays those clips, 1: DisplayTip plays a <c>tipsSFX</c> clip on <c>UIAudio</c> through
    /// RoundManager.PlayRandomClip (at most 1), SetPlayerLevelSmoothly plays <c>levelIncreaseSFX</c> and
    /// <c>levelDecreaseSFX</c> on <c>UIAudio</c> with no scale, and ReadOutDialogue plays a <c>dialogueBleeps</c>
    /// clip with no scale on <c>dialogueBoxSFX</c>, which the report plays on <c>UIAudio</c> at the same scale.
    /// <c>[Contract HUD Audio] Volume</c> (clamped to 1) is the only attenuation, and <c>Enabled = false</c>
    /// silences the report.
    ///
    /// <para><see cref="Gain"/> stays vanilla's scale 1, and Unity clamps both a PlayOneShot scale and
    /// <c>AudioSource.volume</c> to 0..1, so the only way above vanilla's level is a louder clip. <c>[Contract HUD
    /// Audio] Report Cue Boost</c> plays a cached pre-amplified copy of each vanilla clip (<see cref="ApplyBoost"/>,
    /// <c>PerformanceReportCueBoostCache</c>) through the same <c>UIAudio.PlayOneShot</c>. Read offline from
    /// vanilla's HUDManager (level3, sharedassets3.assets), all four clips are DecompressOnLoad, preloaded, 2 ch,
    /// 48 kHz, with peaks 0.072 (ComputerBeep4) to 0.243 (TipsHUD2), so a boost of 1 to 4 is a clean gain: the
    /// loudest would need about 4.1 to reach full scale.</para>
    /// </summary>
    internal static class PerformanceReportAudioPolicy
    {
        internal static PerformanceReportClip Clip(PerformanceReportCue cue) => cue switch
        {
            PerformanceReportCue.Settle => PerformanceReportClip.TipsHUD2,
            PerformanceReportCue.Grade => PerformanceReportClip.LevelUp,
            PerformanceReportCue.Failure => PerformanceReportClip.LevelDown,
            _ => PerformanceReportClip.ComputerBeep4,
        };

        // Vanilla's PlayOneShot volume scale for every one of the report's clips: none given, so 1.
        private const float VanillaClipScale = 1f;

        // [Contract HUD Audio] Report Cue Boost's default and range; 1 plays the vanilla clip itself.
        internal const float DefaultReportCueBoost = 2f;
        internal const float MinReportCueBoost = 1f;
        internal const float MaxReportCueBoost = 4f;
        // A boosted copy whose peak would pass full scale is scaled to this peak instead; never clipped.
        internal const float BoostPeakCeiling = 0.98f;

        internal static float Gain(PerformanceReportCue cue) => VanillaClipScale;

        /// <summary>
        /// The one-shot volume for <paramref name="gain"/>: zero while the report's HUD audio is off, else the gain
        /// times the HUD audio volume clamped to 0..1 (a NaN volume is silence).
        /// </summary>
        internal static float EffectiveVolume(float gain, bool enabled, float master)
        {
            if (!enabled || !(master > 0f))
                return 0f;

            return gain * (master > 1f ? 1f : master);
        }

        /// <summary>The configured boost clamped to its range; NaN plays vanilla's level.</summary>
        internal static float ClampReportCueBoost(float boost)
        {
            if (!(boost > MinReportCueBoost))
                return MinReportCueBoost;

            return boost > MaxReportCueBoost ? MaxReportCueBoost : boost;
        }

        /// <summary>
        /// Multiplies <paramref name="samples"/> by <paramref name="boost"/> in place and returns the gain it
        /// applied. When any sample would pass full scale the whole buffer is scaled so its peak is
        /// <see cref="BoostPeakCeiling"/> instead, which keeps the waveform's shape and never hard-clips; that gain
        /// never drops below 1, so a boost never makes a clip quieter. A NaN boost, a boost of 1 or less, or a
        /// silent buffer is left as it is (gain 1).
        /// </summary>
        internal static float ApplyBoost(float[] samples, float boost)
        {
            if (samples == null || !(boost > 1f))
                return 1f;

            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float magnitude = Math.Abs(samples[i]);
                if (magnitude > peak)
                    peak = magnitude;
            }

            if (!(peak > 0f))
                return 1f;

            float gain = peak * boost > 1f ? Math.Max(1f, BoostPeakCeiling / peak) : boost;
            if (gain == 1f)
                return 1f;

            for (int i = 0; i < samples.Length; i++)
                samples[i] *= gain;
            return gain;
        }
    }
}
