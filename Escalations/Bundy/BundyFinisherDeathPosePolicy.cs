namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>#1746 SP7 (Q1a): what a new corpse does with the finisher victim's kill-time pose.</summary>
internal enum BundyFinisherDeathPoseResult : byte
{
    Apply,       // this player's, fresh, unused and near the corpse: the corpse starts in it
    NoStash,     // nothing captured on this peer (no live Interactions presentation at the kill)
    OtherPlayer, // the captured pose is another player's
    Stale,       // captured more than MaxAgeSeconds ago, or at a time the clock cannot place
    TooFar,      // a captured part lies beyond MaxPartDistance of the corpse's player root
    Consumed,    // an earlier corpse of this player already started in it
}

/// <summary>
/// #1746 SP7 (Q1a): the finisher kill stops the victim's Interactions presentation before
/// KillPlayer, and that stop restores the session-entry standing pose. Vanilla's corpse copies the
/// live pose on its first Start (DeadBodyInfo.cs:172-177), so the body snapped upright at the kill.
/// The kill now captures the clip pose before the stop (BundyFinisherDeathPose), and
/// this decides whether a new corpse starts in it.
/// </summary>
internal static class BundyFinisherDeathPosePolicy
{
    /// <summary>
    /// Below the server's 1.5 s unconfirmed-kill retry (BundyAIBase.Animation.cs:1685-1708), so a
    /// retry after the presentation's release never reuses the kill-time pose. A non-owner's corpse
    /// arrives one KillPlayer round trip after its capture.
    /// </summary>
    internal const double MaxAgeSeconds = 1.25;

    /// <summary>
    /// StabLift's lifted pelvis is about 3.1 m from the victim's pinned root at the kill
    /// (PAIR-FK-FINDINGS section 3). A part farther than this from the corpse's player root means
    /// the root moved after the capture, and the vanilla copy is the safer pose.
    /// </summary>
    internal const float MaxPartDistance = 4.0f;

    /// <summary>
    /// <paramref name="maxPartDistance"/>: the largest distance of a captured part from the corpse's
    /// player root. A pose exactly <see cref="MaxAgeSeconds"/> old, or exactly
    /// <see cref="MaxPartDistance"/> away, still applies; a negative age is Stale.
    /// </summary>
    internal static BundyFinisherDeathPoseResult Decide(
        bool hasStash,
        int stashPlayer,
        double stashTime,
        bool consumed,
        int corpsePlayer,
        double now,
        float maxPartDistance)
    {
        if (!hasStash)
            return BundyFinisherDeathPoseResult.NoStash;
        if (stashPlayer != corpsePlayer)
            return BundyFinisherDeathPoseResult.OtherPlayer;
        if (consumed)
            return BundyFinisherDeathPoseResult.Consumed;

        double age = now - stashTime;
        if (!(age >= 0 && age <= MaxAgeSeconds))
            return BundyFinisherDeathPoseResult.Stale;
        if (!(maxPartDistance <= MaxPartDistance))
            return BundyFinisherDeathPoseResult.TooFar;

        return BundyFinisherDeathPoseResult.Apply;
    }
}
