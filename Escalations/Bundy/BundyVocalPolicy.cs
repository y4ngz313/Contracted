using System;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// The Stranger's one voice channel: which cues are his voice, which line may start over the line
    /// playing, which line keeps the one queue slot, when interval chatter may run, how long a line
    /// holds the channel, how far apart lines are spaced and which lines go out over walkie-talkies.
    /// Pure (no Unity, no Netcode), so the headless fixture compiles it. The server gates every line
    /// with it before a clip is picked; every peer applies the same channel rule to what it plays.
    /// </summary>
    internal static class BundyVocalPolicy
    {
        /// <summary>
        /// A clip handed to the walkie-talkies cannot be stopped, so a line longer than this is not
        /// transmitted: an interrupted rant would go on playing through every walkie.
        /// </summary>
        internal const float MaxWalkieVocalDurationSeconds = 6f;

        // How long a cue may not repeat. Hurt outlasts its longest line (4.14 s), so a hurt line never
        // restarts over itself; attack lines are kept rare on purpose.
        internal const float VoiceDedupSeconds = 1.25f;
        internal const float HurtDedupSeconds = 5f;
        internal const float AttackVocalDedupSeconds = 11f;

        // How long a line holds the channel on a host that has neither the clip nor a table length.
        internal const float UnknownLineSeconds = 3f;

        internal static bool IsVocal(BundyAudioCue cue)
        {
            switch (cue)
            {
                case BundyAudioCue.Grunt:
                case BundyAudioCue.Dialogue:
                case BundyAudioCue.Hurt:
                case BundyAudioCue.Reaction:
                case BundyAudioCue.Search:
                case BundyAudioCue.Spot:
                case BundyAudioCue.FinisherVocal:
                case BundyAudioCue.AttackVocal:
                case BundyAudioCue.Rant:
                case BundyAudioCue.KnockdownScream:
                case BundyAudioCue.KnockdownRecover:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Higher outranks lower. Knockdown lines belong to the knockdown's own timeline, finishers
        /// narrate a kill, attack lines are commitment barks, hurt reacts to damage; chatter yields.
        /// </summary>
        internal static int Priority(BundyAudioCue cue)
        {
            switch (cue)
            {
                case BundyAudioCue.KnockdownScream:
                case BundyAudioCue.KnockdownRecover:
                    return 6;
                case BundyAudioCue.FinisherVocal:
                    return 5;
                case BundyAudioCue.AttackVocal:
                    return 4;
                case BundyAudioCue.Hurt:
                    return 3;
                case BundyAudioCue.Spot:
                    return 2;
                case BundyAudioCue.Reaction:
                    return 1;
                default:
                    return 0;
            }
        }

        /// <summary>The fight's own lines: the only ones that may cut off a rant.</summary>
        internal static bool IsCombatCritical(BundyAudioCue cue)
        {
            switch (cue)
            {
                case BundyAudioCue.AttackVocal:
                case BundyAudioCue.Hurt:
                case BundyAudioCue.KnockdownScream:
                case BundyAudioCue.KnockdownRecover:
                case BundyAudioCue.FinisherVocal:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>The interval chatter cues.</summary>
        internal static bool IsChatter(BundyAudioCue cue) => cue == BundyAudioCue.Search || cue == BundyAudioCue.Rant;

        /// <summary>
        /// Whether <paramref name="cue"/> may start while <paramref name="active"/> still holds the
        /// channel: only a higher priority interrupts, so an equal one never cuts a line off, and a
        /// rant yields only to a combat-critical line.
        /// </summary>
        internal static bool MayInterrupt(BundyAudioCue cue, BundyAudioCue active) =>
            active == BundyAudioCue.Rant ? IsCombatCritical(cue) : Priority(cue) > Priority(active);

        /// <summary>
        /// Whether a line due at <paramref name="scheduledAt"/> takes the one queue slot from the line
        /// queued for <paramref name="queuedAt"/> (positive infinity: the slot is empty). A higher
        /// priority always takes it, an equal one only when it is due no later, a lower one never.
        /// </summary>
        internal static bool QueueReplaces(BundyAudioCue cue, float scheduledAt, BundyAudioCue queued, float queuedAt)
        {
            if (float.IsPositiveInfinity(queuedAt))
                return true;

            int priority = Priority(cue);
            int queuedPriority = Priority(queued);
            return priority > queuedPriority || (priority == queuedPriority && scheduledAt <= queuedAt);
        }

        /// <summary>
        /// Interval chatter waits while he hunts his target and while he fights: a non-target
        /// interrupt, an attack, a finisher, a stagger or a knockdown.
        /// </summary>
        internal static bool ChatterAllowed(bool hunting, bool nonTargetInterrupt, bool inCombatAction, bool knockedDown) =>
            !hunting && !nonTargetInterrupt && !inCombatAction && !knockedDown;

        /// <summary>The earliest the next line may start: the gap counts from the end of the line on the channel.</summary>
        internal static float NextLineAt(float now, float lineEndsAt, float gapSeconds) => Math.Max(now, lineEndsAt) + gapSeconds;

        /// <summary>How long a vocal cue may not repeat. Knockdown lines take the voice window too.</summary>
        internal static float DedupSeconds(BundyAudioCue cue)
        {
            switch (cue)
            {
                case BundyAudioCue.Hurt:
                    return HurtDedupSeconds;
                case BundyAudioCue.AttackVocal:
                    return AttackVocalDedupSeconds;
                default:
                    return VoiceDedupSeconds;
            }
        }

        internal static bool TransmitsOverWalkie(float lineSeconds) => lineSeconds <= MaxWalkieVocalDurationSeconds;

        /// <summary>
        /// Upper bound on the per-line vocal variation scale accepted over the wire before
        /// multiplying by this peer's own client-local Voice Volume setting.
        /// </summary>
        internal const float MaxWireVocalScale = 2f;

        /// <summary>
        /// Server-side vocal volume payload: carries ONLY the per-line variation scale, never the
        /// host's client-local Voice Volume setting, so a quiet or muted host never scales remote peers.
        /// </summary>
        internal static float WireVocalVolumeScale(float variationScale) =>
            Clamp(variationScale, 0f, MaxWireVocalScale);

        /// <summary>
        /// Peer-local vocal playback volume: multiplies the server's per-line variation scale by
        /// this peer's own client-local Voice Volume config entry and clamps to [0, 1].
        /// </summary>
        internal static float ResolveLocalVocalVolume(float wireVariationScale, float localVoiceVolume) =>
            Clamp(Clamp(wireVariationScale, 0f, MaxWireVocalScale) * Clamp(localVoiceVolume, 0f, 1f), 0f, 1f);

        private static float Clamp(float value, float min, float max)
        {
            if (float.IsNaN(value) || value < min)
                return min;
            if (value > max)
                return max;
            return value;
        }

        /// <summary>
        /// How long the line in slot <paramref name="index"/> of <paramref name="cue"/> holds the channel
        /// at <paramref name="pitch"/> on a host that lacks its clip: the table length of the voice master.
        /// </summary>
        internal static float FallbackLineSeconds(BundyAudioCue cue, int index, float pitch)
        {
            float seconds = BundyVoiceTable.Seconds(cue, index);
            return (seconds > 0f ? seconds : UnknownLineSeconds) / Math.Max(0.5f, pitch);
        }
    }
}
