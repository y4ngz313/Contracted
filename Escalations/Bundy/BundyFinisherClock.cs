using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>#1702 S11 D1: the named points on one finisher's server-clock timeline.</summary>
internal enum BundyFinisherMilestone : byte
{
    Grab,
    Blood,
    Kill,
    Recover,
    CutEnd,
}

/// <summary>
/// Where a finisher stands at a server time. Ordered: a later phase never comes before an earlier
/// one, so a late joiner can compare phases instead of re-deriving each milestone.
/// </summary>
internal enum BundyFinisherPhase : byte
{
    Pending, // before Start
    Entry,   // the blade is going in, no blood yet
    Cutting, // blood onset reached, victim still alive
    Killed,  // kill time reached, the attacker clip is still playing
    Recover, // clip over, recover tail
    Ended,   // past recover: nothing left to present
}

/// <summary>Verdict of a timed cue against the server clock.</summary>
internal enum BundyFinisherCue : byte
{
    NotYet,
    Play,
    Skip,
}

/// <summary>#1702 S11 D1: how much of the finisher blood onset a client presents.</summary>
internal enum BundyFinisherBloodOnset : byte
{
    NotYet,
    Full,          // on time: the sustained wound and the onset's one-shot bursts
    SustainedOnly, // reached late but before the kill: the wound opens, its bursts are not replayed
    Skip,          // the kill has passed: nothing starts
}

internal static class BundyFinisherClock
{
    /// <summary>
    /// #1702 S11 D1: how late a finisher one-shot may still start (the gore impact and removal, the
    /// kill cue, the blood onset's bursts). Within it the cue plays offset by its lateness
    /// (<c>AudioSource.time</c> = offset), so a late begin or a mid-cut join hears it in step with
    /// the server; beyond it the cue is skipped, never replayed out of step. 0.35 s absorbs RPC and
    /// server-clock jitter plus a hitch frame, yet stays inside the gore takes' transients (both
    /// decay past 0.5 s), so a cue entered late still carries its hit. Beds are not one-shots:
    /// <see cref="TimedBed"/> enters one at its remaining interval and skips it only once that is over.
    /// </summary>
    internal const double OneShotGraceSeconds = 0.35;

    // A Play request evaluates at the supplied normalized time. Both actors sample the
    // replicated elapsed time directly, including on a late-arriving client's first frame.
    internal static float NormalizedSample(double now, double start, double duration)
    {
        if (!Finite(now) || !Finite(start) || !Finite(duration) || duration <= 0)
            return 0f;
        return (float)Math.Max(0, Math.Min(0.999999, (now - start) / duration));
    }

    /// <summary>
    /// A one-shot scheduled at <paramref name="at"/>. It plays once its time is reached, offset by
    /// how late this client is, and is skipped when it is more than <paramref name="grace"/> late:
    /// a late begin RPC or a mid-action join never replays an elapsed one-shot.
    /// </summary>
    internal static BundyFinisherCue OneShot(double serverNow, double at, double grace, out double offset)
    {
        offset = 0;
        if (!Finite(serverNow) || double.IsPositiveInfinity(at))
            return BundyFinisherCue.NotYet;
        if (double.IsNaN(at) || double.IsNegativeInfinity(at))
            return BundyFinisherCue.Skip;
        if (serverNow < at)
            return BundyFinisherCue.NotYet;

        double late = serverNow - at;
        if (late > Math.Max(0, Finite(grace) ? grace : 0))
            return BundyFinisherCue.Skip;

        offset = late;
        return BundyFinisherCue.Play;
    }

    /// <summary>
    /// A looped or timed bed that covers [<paramref name="bedStart"/>, <paramref name="bedEnd"/>).
    /// Entered late, it starts <paramref name="offset"/> seconds into its interval; past the end it
    /// is skipped.
    /// </summary>
    internal static BundyFinisherCue TimedBed(double serverNow, double bedStart, double bedEnd, out double offset)
    {
        offset = 0;
        if (!Finite(serverNow))
            return BundyFinisherCue.NotYet;
        if (!Finite(bedStart) || double.IsNaN(bedEnd) || bedEnd <= bedStart)
            return BundyFinisherCue.Skip;
        if (serverNow < bedStart)
            return BundyFinisherCue.NotYet;
        if (serverNow >= bedEnd)
            return BundyFinisherCue.Skip;

        offset = serverNow - bedStart;
        return BundyFinisherCue.Play;
    }

    /// <summary>
    /// How long the blade is inside the body (#323 gore audio): from the clip's start to its kill,
    /// the same duration and normalized kill time the timeline kills at.
    /// </summary>
    internal static double CutWindowSeconds(double catalogDuration, double killNormalizedTime)
    {
        double duration = Finite(catalogDuration) && catalogDuration > 0.1
            ? catalogDuration
            : BundyFinisherTimeline.CutFallbackSeconds;
        double normalized = Finite(killNormalizedTime) && killNormalizedTime > 0
            ? Clamp01(killNormalizedTime)
            : BundyFinisherTimeline.CutFallbackNormalized;
        return Math.Clamp(duration * normalized, BundyFinisherTimeline.CutMinSeconds, BundyFinisherTimeline.CutMaxSeconds);
    }

    /// <summary>
    /// #1702 S11 D1: the finisher blood onset on a client at <paramref name="serverNow"/>. On time,
    /// or within <paramref name="grace"/>, the full onset plays; a client that reaches it later but
    /// before the kill opens only the sustained wound and skips the onset's one-shot bursts; from the
    /// kill on nothing starts.
    /// </summary>
    internal static BundyFinisherBloodOnset BloodOnset(double serverNow, double bloodAt, double killAt, double grace)
    {
        if (!Finite(serverNow) || double.IsPositiveInfinity(bloodAt))
            return BundyFinisherBloodOnset.NotYet;
        if (double.IsNaN(bloodAt) || double.IsNegativeInfinity(bloodAt))
            return BundyFinisherBloodOnset.Skip;
        if (serverNow < bloodAt)
            return BundyFinisherBloodOnset.NotYet;
        if (double.IsNaN(killAt) || serverNow >= killAt)
            return BundyFinisherBloodOnset.Skip;

        return OneShot(serverNow, bloodAt, grace, out _) == BundyFinisherCue.Play
            ? BundyFinisherBloodOnset.Full
            : BundyFinisherBloodOnset.SustainedOnly;
    }

    internal static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    internal static double Clamp01(double value) => Math.Max(0, Math.Min(1, value));
}

/// <summary>
/// #1746 D3 / #1863 D1: the normalized clip time each chainsaw finisher variant kills at, by body
/// index. #1863 moved each kill 6 frames (0.2 s at 30 fps) earlier than #1746's (one frame before
/// the blade exits), so it now lands 7 frames before the blade exits: chosen by Lawson so the gib
/// lands while the blade is still in the body. The one source of a chainsaw finisher's kill time.
/// An out-of-range body index clamps as <see cref="BundyFinisherGibKind.Preferred"/> does.
/// </summary>
internal static class BundyFinisherKillTime
{
    private static readonly double[] NormalizedByBodyIndex =
    {
        65.0 / 150, // clip NeckSlash, 150 frames @30 fps, kill frame 65 (was 71), 7 frames before the blade exits at frame 72 (#1863 D1)
        53.0 / 100, // clip SawMiddle, 100 frames @30 fps, kill frame 53 (was 59), 7 frames before the blade exits at frame 60 (#1863 D1)
        98.0 / 140, // clip StabLift, 140 frames @30 fps, kill frame 98 (was 104), 7 frames before the blade exits at frame 105 (#1863 D1)
    };

    internal static double Normalized(int bodyIndex) =>
        NormalizedByBodyIndex[bodyIndex <= 0 ? 0 : bodyIndex >= 2 ? 2 : bodyIndex];
}

/// <summary>
/// #1702 S11 D1: one finisher's milestones as offsets from one server-clock start. Every client
/// derives the same offsets from its own copy of the paired-action catalog, so only the start and
/// the variant travel; RPC arrival time never moves a milestone.
/// </summary>
internal readonly struct BundyFinisherTimeline
{
    // The pre-S11 ConfigurePairedFinisherTiming tunables, unchanged.
    internal const double FallbackDurationSeconds = 10.0;
    internal const double FallbackRecoverSeconds = 14.0;
    internal const double KillLeadSeconds = 0.25;
    internal const double RecoverTailSeconds = 0.18;
    internal const double GrabFallbackSeconds = 1.5;
    // An AnimationEvent may land a milestone this early, never earlier.
    internal const double EventLeadSeconds = 0.05;
    // The #323 gore-audio cut window.
    internal const double CutFallbackSeconds = 3.2;
    internal const double CutFallbackNormalized = 0.78;
    internal const double CutMinSeconds = 0.6;
    internal const double CutMaxSeconds = 8.0;

    internal readonly double Start;
    internal readonly double Duration;
    internal readonly double KillDelay;
    internal readonly double RecoverDelay;
    internal readonly double BloodDelay;
    internal readonly double GrabDelay;
    internal readonly double CutDelay;

    private BundyFinisherTimeline(
        double start,
        double duration,
        double killDelay,
        double recoverDelay,
        double bloodDelay,
        double grabDelay,
        double cutDelay)
    {
        Start = start;
        Duration = duration;
        KillDelay = killDelay;
        RecoverDelay = recoverDelay;
        BloodDelay = bloodDelay;
        GrabDelay = grabDelay;
        CutDelay = cutDelay;
    }

    internal bool IsValid =>
        BundyFinisherClock.Finite(Start) && BundyFinisherClock.Finite(Duration) && Duration > 0;

    /// <summary>
    /// A chainsaw finisher, from its catalog duration and its variant's kill time
    /// (<see cref="BundyFinisherKillTime"/>). The server and every client pass the body index of
    /// the same finisher, so all of them resolve one kill and one cut end.
    /// </summary>
    internal static BundyFinisherTimeline FromCatalog(double start, double catalogDuration, int bodyIndex) =>
        FromKillTime(start, catalogDuration, BundyFinisherKillTime.Normalized(bodyIndex));

    /// <summary>
    /// A paired finisher from its clip duration and the normalized clip time it kills at. The gore
    /// cut window (the blade inside the body) ends at that same kill.
    /// </summary>
    internal static BundyFinisherTimeline FromKillTime(double start, double catalogDuration, double killNormalizedTime)
    {
        double duration = BundyFinisherClock.Finite(catalogDuration) && catalogDuration > 0.1
            ? catalogDuration
            : FallbackDurationSeconds;
        double normalizedImpact = BundyFinisherClock.Finite(killNormalizedTime) && killNormalizedTime > 0
            ? BundyFinisherClock.Clamp01(killNormalizedTime)
            : BundyFinisherClock.Clamp01((duration - KillLeadSeconds) / Math.Max(0.01, duration));
        double killDelay = Math.Max(0.25, duration * normalizedImpact);
        double recoverDelay = Math.Max(killDelay + 0.05, duration + RecoverTailSeconds);
        double bloodDelay = Math.Clamp(duration * 0.38, 0.45, Math.Max(0.45, killDelay - 0.35));
        return new BundyFinisherTimeline(
            start,
            duration,
            killDelay,
            recoverDelay,
            bloodDelay,
            GrabFallbackSeconds,
            BundyFinisherClock.CutWindowSeconds(catalogDuration, killNormalizedTime));
    }

    /// <summary>
    /// A finisher with no catalog choreography: the run-in phases and the unpaired finisher. No
    /// blood onset; <see cref="double.PositiveInfinity"/> marks a milestone that never comes.
    /// </summary>
    internal static BundyFinisherTimeline Unpaired(double start, double killDelay, double recoverDelay, double grabDelay)
    {
        return new BundyFinisherTimeline(
            start,
            recoverDelay,
            killDelay,
            recoverDelay,
            double.PositiveInfinity,
            grabDelay,
            CutFallbackSeconds);
    }

    internal double DelayOf(BundyFinisherMilestone milestone)
    {
        switch (milestone)
        {
            case BundyFinisherMilestone.Grab: return GrabDelay;
            case BundyFinisherMilestone.Blood: return BloodDelay;
            case BundyFinisherMilestone.Kill: return KillDelay;
            case BundyFinisherMilestone.Recover: return RecoverDelay;
            case BundyFinisherMilestone.CutEnd: return CutDelay;
            default: return double.PositiveInfinity;
        }
    }

    internal double At(BundyFinisherMilestone milestone) => Start + DelayOf(milestone);

    internal bool IsDue(double serverNow, BundyFinisherMilestone milestone)
    {
        double at = At(milestone);
        return IsValid && BundyFinisherClock.Finite(serverNow) && !double.IsNaN(at) && serverNow >= at;
    }

    /// <summary>
    /// An AnimationEvent may request a milestone but not make it happen before its timeline time:
    /// it acts from <see cref="EventLeadSeconds"/> ahead, and is deferred before that.
    /// </summary>
    internal bool ShouldDeferEvent(double serverNow, BundyFinisherMilestone milestone, out double remaining)
    {
        remaining = 0;
        double at = At(milestone);
        if (!IsValid || !BundyFinisherClock.Finite(serverNow) || double.IsNaN(at) || serverNow + EventLeadSeconds >= at)
            return false;

        remaining = at - serverNow;
        return true;
    }

    internal BundyFinisherPhase PhaseAt(double serverNow)
    {
        if (!IsValid || !BundyFinisherClock.Finite(serverNow) || serverNow < Start)
            return BundyFinisherPhase.Pending;
        if (IsDue(serverNow, BundyFinisherMilestone.Recover))
            return BundyFinisherPhase.Ended;
        if (serverNow >= Start + Duration)
            return BundyFinisherPhase.Recover;
        if (IsDue(serverNow, BundyFinisherMilestone.Kill))
            return BundyFinisherPhase.Killed;
        if (IsDue(serverNow, BundyFinisherMilestone.Blood))
            return BundyFinisherPhase.Cutting;
        return BundyFinisherPhase.Entry;
    }

    internal float NormalizedAt(double serverNow) => BundyFinisherClock.NormalizedSample(serverNow, Start, Duration);

    /// <summary>
    /// #1702 S11 D3: from recover on nothing of this finisher is left to present. A snapshot or
    /// begin first applied then starts nothing, and a running presentation ends on recover's own
    /// frame: the normal end, not an interruption, with no grace for a release still in flight.
    /// </summary>
    internal bool IsPresentationOver(double serverNow) => IsDue(serverNow, BundyFinisherMilestone.Recover);

    /// <summary>
    /// #1702 S11 D3: whether a peer's per-frame driver ends its running presentation at
    /// <paramref name="serverNow"/>. A peer whose own action runs this finisher (the server, or a
    /// non-server owner) leaves that end to the action's completion at recover, which also sends
    /// the release and the Released snapshot; every other client ends it here.
    /// </summary>
    internal bool EndsPresentationLocally(double serverNow, bool runsAction) =>
        !runsAction && IsPresentationOver(serverNow);
}

/// <summary>
/// #323 / #1702 S11 D1: the finisher gore soundtrack on the finisher's server-clock timeline: the
/// impact at the start (the blade going in), the bed from just under it to the cut end, and the
/// removal led by the chosen take's measured peak so the yank lands on the pull-out. Every client
/// derives the same points from the same start; only the chosen takes differ.
/// </summary>
internal readonly struct BundyFinisherGoreSchedule
{
    // The bed enters under the impact's transient rather than after it: the takes both decay past
    // 0.5s and a bed that waited for silence would leave an audible hole where the blade is already
    // buried.
    internal const double BedLeadSeconds = 0.18;
    // Floor on how early the removal may fire, so a short or clamped window cannot stack the
    // pull-out on top of the entry stab.
    internal const double RemoveEarliestSeconds = 0.35;

    internal readonly double ImpactAt;
    internal readonly double BedStart;
    internal readonly double CutEnd;
    internal readonly double RemoveAt;

    private BundyFinisherGoreSchedule(double impactAt, double bedStart, double cutEnd, double removeAt)
    {
        ImpactAt = impactAt;
        BedStart = bedStart;
        CutEnd = cutEnd;
        RemoveAt = removeAt;
    }

    /// <param name="removeLeadSeconds">The chosen removal take's measured peak, from its start.</param>
    internal static BundyFinisherGoreSchedule From(in BundyFinisherTimeline timeline, double removeLeadSeconds)
    {
        double impactAt = timeline.Start;
        double cutEnd = timeline.At(BundyFinisherMilestone.CutEnd);
        double lead = BundyFinisherClock.Finite(removeLeadSeconds) ? Math.Max(0, removeLeadSeconds) : 0;
        return new BundyFinisherGoreSchedule(
            impactAt,
            impactAt + BedLeadSeconds,
            cutEnd,
            Math.Max(impactAt + RemoveEarliestSeconds, cutEnd - lead));
    }

    /// <summary>The bed's whole interval, which its take is fitted to whenever it is entered.</summary>
    internal double BedWindowSeconds => CutEnd - BedStart;
}
