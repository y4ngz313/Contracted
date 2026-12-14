namespace Y4NGZCompany.Escalations.Bundy
{
    internal static class BundyAudioNoiseRules
    {
        internal const float LoudRangeMeters = 18f;
        internal const float DefaultRangeMeters = 8f;

        // Door cues raise no audible noise, so the door saw stays silent to other enemies.
        internal static float NoiseRange(BundyAudioCue cue, bool isVocal)
        {
            switch (cue)
            {
                case BundyAudioCue.DoorKick:
                case BundyAudioCue.DoorBreakaway:
                case BundyAudioCue.DoorLand:
                    return 0f;
                case BundyAudioCue.Throw:
                case BundyAudioCue.ChainsawBasicAttack:
                case BundyAudioCue.ChainsawFinisherDamage:
                case BundyAudioCue.ChainsawRev:
                case BundyAudioCue.ChainsawPullStart:
                case BundyAudioCue.ChainsawWallImpact:
                case BundyAudioCue.PlayerHit:
                    return LoudRangeMeters;
                default:
                    return isVocal ? LoudRangeMeters : DefaultRangeMeters;
            }
        }

        /// <summary>
        /// The noise range a peer raises for a cue the server sent it (0: none). A vocal cue's noise is
        /// the server's decision to voice the line, so it does not depend on whether this peer plays it:
        /// the vanilla-friendly mute and a missing voice clip only silence the playback. Any other cue
        /// raises its noise only where its clip played.
        /// </summary>
        internal static float ReceivedNoiseRange(BundyAudioCue cue, bool isVocal, bool playedHere) =>
            isVocal || playedHere ? NoiseRange(cue, isVocal) : 0f;
    }
}
