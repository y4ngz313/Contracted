namespace Y4NGZCompany.Escalations.Bundy;

internal enum BundyFinisherKillVerdict : byte
{
    Reject,
    // The first kill of a generation: visuals and the owner's KillPlayer.
    First,
    // The server's retry of an already-applied kill: only the owner re-kills, and only a living victim.
    Repeat,
}

/// <summary>
/// #1702 S11 D3: a receiver's acceptance of finisher packets. The snapshot, the begin/release/kill/
/// blood RPCs and spawn reconciliation all carry a server-issued generation (monotonic per Bundy,
/// never reused, 0 = never). Anything older than the newest applied generation is stale; a begin
/// for an applied generation is a no-op; a generation released before its kill rejects that kill.
/// The presentation's own end at recover is not a release: the server's kill still lands after it.
/// </summary>
internal sealed class BundyFinisherGenerationGate
{
    internal uint Newest { get; private set; }
    internal bool Begun { get; private set; }
    internal bool Killed { get; private set; }
    internal bool Bled { get; private set; }
    internal bool Released { get; private set; }
    internal bool Ended { get; private set; }

    internal bool TryBegin(uint generation)
    {
        // A generation this receiver already knows - begun, or first seen through its kill or
        // release - never starts a presentation: the victim is past the point a lock could help.
        if (generation == 0 || generation <= Newest)
            return false;

        Adopt(generation);
        Begun = true;
        return true;
    }

    internal bool TryRelease(uint generation)
    {
        if (generation == 0 || generation < Newest)
            return false;

        if (generation > Newest)
            Adopt(generation);
        else if (Released)
            return false;

        Released = true;
        return true;
    }

    /// <summary>
    /// The presentation of <paramref name="generation"/> reached its timeline end (recover) on this
    /// client, or a begin first applied past recover started nothing. Not a release, so not an
    /// interruption: a kill that reaches this client later still kills a living victim once, and
    /// the server's release still applies once. Only a blood onset is refused from here.
    /// </summary>
    internal bool EndPresentation(uint generation)
    {
        if (generation == 0 || generation != Newest || Ended || Released)
            return false;

        Ended = true;
        return true;
    }

    internal BundyFinisherKillVerdict TryKill(uint generation)
    {
        if (generation == 0 || generation < Newest)
            return BundyFinisherKillVerdict.Reject;

        if (generation > Newest)
            Adopt(generation);
        else if (Killed)
            return BundyFinisherKillVerdict.Repeat;
        else if (Released)
            return BundyFinisherKillVerdict.Reject;

        Killed = true;
        return BundyFinisherKillVerdict.First;
    }

    internal bool TryBlood(uint generation)
    {
        if (generation == 0 || generation != Newest || !Begun || Bled || Killed || Released || Ended)
            return false;

        Bled = true;
        return true;
    }

    /// <summary>
    /// The kill's 'no blood yet' fallback for <paramref name="generation"/>, claimed once: only for
    /// the kill this receiver just accepted, when no onset was claimed or spent for it, and never
    /// once its presentation has ended at recover (a snapshot first applied past recover included)
    /// - the wound's time is over there, though the kill itself still lands. A client that never
    /// saw the begin still bleeds with the kill.
    /// </summary>
    internal bool TryKillBlood(uint generation)
    {
        if (generation == 0 || generation != Newest || !Killed || Bled || Released || Ended)
            return false;

        Bled = true;
        return true;
    }

    /// <summary>
    /// #1702 S11 D4: the finisher variant a kill of <paramref name="generation"/> carries: the
    /// variant its snapshot holds while that snapshot is still this generation's, else the
    /// action's own (an ungated finisher). Captured once with the kill, so the server's retry
    /// after the action has completed (its fields cleared to -1) asks for the same gib.
    /// </summary>
    internal static int KillBodyIndex(uint generation, uint snapshotGeneration, int snapshotBodyIndex, int actionBodyIndex)
    {
        int bodyIndex = generation != 0 && generation == snapshotGeneration ? snapshotBodyIndex : actionBodyIndex;
        return bodyIndex <= 0 ? 0 : bodyIndex >= 2 ? 2 : bodyIndex;
    }

    /// <summary>
    /// Whether the player the impact or the grab resolved, <paramref name="resolvedIndex"/>, is the
    /// one the finisher was started against, <paramref name="finisherVictimIndex"/> (player indices,
    /// -1 for none). Any other player in reach is a bystander: never grabbed, never killed.
    /// </summary>
    internal static bool IsFinisherOwnVictim(int resolvedIndex, int finisherVictimIndex)
    {
        return resolvedIndex >= 0 && resolvedIndex == finisherVictimIndex;
    }

    /// <summary>
    /// Whether the finisher's lethal impact kills. <paramref name="victimAnimationActive"/> is
    /// deliberately not part of the decision: a victim whose paired animation did not start on this
    /// peer still dies, a plain lethal hit through the same kill RPC and its confirm retry. Callers
    /// pass it for the log line. Only an interruption (the generation released before its kill) or
    /// a miss (nobody in reach, or a resolved player who is not the finisher's own victim) spares
    /// the victim.
    /// </summary>
    internal static bool ShouldLandFinisherKill(int resolvedVictimIndex, int finisherVictimIndex, bool releasedBeforeKill, bool victimAnimationActive)
    {
        return IsFinisherOwnVictim(resolvedVictimIndex, finisherVictimIndex) && !releasedBeforeKill;
    }

    private void Adopt(uint generation)
    {
        Newest = generation;
        Begun = false;
        Killed = false;
        Bled = false;
        Released = false;
        Ended = false;
    }
}
