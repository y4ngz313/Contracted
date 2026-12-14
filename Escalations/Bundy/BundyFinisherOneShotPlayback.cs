namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>#1702 S11 D1: how a finisher one-shot starts on this client.</summary>
internal enum BundyFinisherOneShotStart : byte
{
    Skip, // not due, skipped beyond its grace, or its take runs out before it would sound
    Head, // reached exactly on its server time: from the head of the take, now
    Seek, // late within the grace: entered at the take's position, SeekLeadSeconds from now
}

/// <summary>
/// #1702 S11 D1: where a finisher one-shot (the gore impact and removal, the kill cue) starts in
/// its take, from the <see cref="BundyFinisherClock.OneShot"/> verdict every peer, the AI owner
/// included, reaches for the same server time. Only a cue reached exactly on its time starts at its
/// head; a later one enters the take at the content the server's listeners have already heard, at
/// this client's pitch, so no peer hears an elapsed cue restart.
/// </summary>
internal static class BundyFinisherOneShotPlayback
{
    /// <summary>
    /// A late take starts this far ahead on the DSP clock, so every voice of it starts on the same
    /// sample (seek, then PlayScheduled, as CongregationEscalationState starts its server-clock
    /// loops), and is entered that much further in to stay in step. Short, because each of its
    /// milliseconds is transient the late listener does not hear.
    /// </summary>
    internal const double SeekLeadSeconds = 0.05;

    /// <summary>
    /// <paramref name="offset"/>: how late the verdict is (OneShot's offset). <paramref name="position"/>:
    /// seconds into the take at the moment it sounds, 0 for Head.
    /// </summary>
    internal static BundyFinisherOneShotStart Start(
        BundyFinisherCue cue,
        double offset,
        double pitch,
        double clipLength,
        out double position)
    {
        position = 0;
        if (cue != BundyFinisherCue.Play || double.IsNaN(offset) || !BundyFinisherClock.Finite(clipLength) || clipLength <= 0)
            return BundyFinisherOneShotStart.Skip;
        if (offset <= 0)
            return BundyFinisherOneShotStart.Head;

        double rate = BundyFinisherClock.Finite(pitch) && pitch > 0 ? pitch : 1;
        double entry = (offset + SeekLeadSeconds) * rate;
        if (!(entry < clipLength))
            return BundyFinisherOneShotStart.Skip;

        position = entry;
        return BundyFinisherOneShotStart.Seek;
    }
}

/// <summary>
/// #1702 S11 D1: a presented finisher's kill cue, decided once per generation by the same
/// <see cref="BundyFinisherClock.OneShot"/> verdict on every peer. A non-owner decides it per frame
/// from its timeline. The AI owner's follows its kill (OnFinisherImpact): issued on or after the
/// kill's server time it is decided at once, as a non-owner at that time decides it; issued inside
/// the AnimationEvent lead it waits for that time on the per-frame driver. A kill the owner never
/// issues (a suppressed impact) never plays the owner's cue. Generations are never reused, so
/// nothing carries into the next finisher or round.
/// </summary>
internal sealed class BundyFinisherKillCueGate
{
    private uint _decided;   // the generation whose cue this peer has played or passed
    private uint _ownerKill; // the generation whose kill the AI owner has issued
    private uint _goreScheduled; // the generation whose cut the gore soundtrack carries

    /// <summary>The gore soundtrack scheduled the cut of <paramref name="generation"/>: its kill cue never plays on top.</summary>
    internal void NoteGoreScheduled(uint generation) => _goreScheduled = generation;

    /// <summary>
    /// Per frame on every peer. NotYet: nothing to present on this call (before the kill's time,
    /// already decided for this generation, or an owner that has not issued this kill).
    /// </summary>
    internal BundyFinisherCue Tick(uint generation, bool isOwner, double serverNow, double killAt, out double offset)
    {
        offset = 0;
        if (generation == 0 || generation == _decided || (isOwner && generation != _ownerKill))
            return BundyFinisherCue.NotYet;

        BundyFinisherCue cue = BundyFinisherClock.OneShot(serverNow, killAt, BundyFinisherClock.OneShotGraceSeconds, out offset);
        if (cue != BundyFinisherCue.NotYet)
        {
            _decided = generation;
            if (cue == BundyFinisherCue.Play && generation == _goreScheduled)
                cue = BundyFinisherCue.Skip;
        }

        return cue;
    }

    /// <summary>The AI owner issued the kill of <paramref name="generation"/> at <paramref name="serverNow"/>.</summary>
    internal BundyFinisherCue OwnerKill(uint generation, double serverNow, double killAt, out double offset)
    {
        if (generation != 0)
            _ownerKill = generation;
        return Tick(generation, isOwner: true, serverNow, killAt, out offset);
    }
}
