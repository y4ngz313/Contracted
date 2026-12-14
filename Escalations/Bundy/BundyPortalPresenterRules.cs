using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// The portal presenter's timing as pure numbers: which ring an applied snapshot asks a peer to show, each ring's
/// level (the disc's opening, the particle rates, the light and the loop) with an abort, the step and close moments,
/// and the loop hand-over between rings of one Stranger. Seconds count from the ring's ignition in server time. No
/// Unity and no Netcode types, so tests/BundyUnseenWarpRegression links this file directly.
/// </summary>
internal static class BundyPortalPresenterRules
{
    /// <summary>The abort time of a ring that was not aborted: it closes on its own clock.</summary>
    internal const float NotAborted = float.PositiveInfinity;

    /// <summary>
    /// The ring an applied snapshot asks this peer to show, lit at the stage start: the exit ring in Exit, the entrance
    /// ring in Entrance. Transit and None ask for none: a peer that saw the stage before keeps its ring to its own end,
    /// and a late joiner never sees a ring that is only closing.
    /// </summary>
    internal static bool ShowsRing(BundyPortalStage stage, out BundyPortalEnd end)
    {
        end = stage == BundyPortalStage.Entrance ? BundyPortalEnd.Entrance : BundyPortalEnd.Exit;
        return stage == BundyPortalStage.Exit || stage == BundyPortalStage.Entrance;
    }

    /// <summary>The ring starts to close <see cref="BundyPortalPolicy.CloseDelaySeconds"/> after he is through, or at the abort if that is earlier.</summary>
    internal static float CloseStartSeconds(BundyPortalEnd end, float abortSeconds) =>
        Math.Min(ThroughSeconds(end) + BundyPortalPolicy.CloseDelaySeconds, abortSeconds);

    /// <summary>The ring is gone <see cref="BundyPortalPolicy.CloseSeconds"/> after it starts to close.</summary>
    internal static float GoneSeconds(BundyPortalEnd end, float abortSeconds) =>
        CloseStartSeconds(end, abortSeconds) + BundyPortalPolicy.CloseSeconds;

    /// <summary>
    /// The ring's level from 0 to 1: <see cref="BundyPortalPolicy.RingScale"/>, cut short by an abort, after which it
    /// collapses over <see cref="BundyPortalPolicy.CloseSeconds"/> from whatever size it had.
    /// </summary>
    internal static float Level(BundyPortalEnd end, float seconds, float abortSeconds)
    {
        float level = BundyPortalPolicy.RingScale(end, seconds);
        if (seconds <= abortSeconds)
            return level;

        float collapse = Math.Max(0f, 1f - (seconds - abortSeconds) / BundyPortalPolicy.CloseSeconds);
        return Math.Min(level, BundyPortalPolicy.RingScale(end, abortSeconds) * collapse);
    }

    /// <summary>The step sound and the flame burst: the entrance reveal, or the moment he is hidden in the exit ring.</summary>
    internal static float StepSeconds(BundyPortalEnd end) =>
        end == BundyPortalEnd.Entrance ? BundyPortalPolicy.EntranceTelegraphSeconds : BundyPortalPolicy.ExitThroughSeconds;

    /// <summary>An aborted ring closes with no reveal or vanish: the step plays only before the ring starts to close.</summary>
    internal static bool StepPlays(BundyPortalEnd end, float abortSeconds) =>
        StepSeconds(end) < CloseStartSeconds(end, abortSeconds);

    /// <summary>
    /// A ring's loop level gives way to the newer rings of the same Stranger (<paramref name="newerLevels"/> is the sum
    /// of their levels), so two loops never play at full level together.
    /// </summary>
    internal static float LoopLevel(float ownLevel, float newerLevels) =>
        Math.Min(ownLevel, Math.Max(0f, 1f - newerLevels));

    private static float ThroughSeconds(BundyPortalEnd end) =>
        end == BundyPortalEnd.Entrance ? BundyPortalPolicy.EntranceThroughSeconds : BundyPortalPolicy.ExitThroughSeconds;
}
