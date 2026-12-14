using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// Blocked-tick step for a live, visible target: <see cref="Search"/> and <see cref="Roam"/> both run the
/// pursuit node search, <see cref="Warp"/> means the warp tier is due, <see cref="Hold"/> parks him in place.
/// </summary>
internal enum BlockedLiveTargetStep { Search, Roam, Hold, Warp }

/// <summary>
/// The rules that bound a Blocked pursuit (no NavMesh path to the target) and that tell a deliberate
/// pursuit park from a leaked action hold: a same-side target with no path must not park him for a minute
/// with nothing escalating, and the movement watchdog must not call that deliberate park a BUG SIGNAL after
/// every finisher.
/// Pure on purpose: no Unity and no Netcode types, so tests/BundyUnseenWarpRegression links this file
/// directly, next to <see cref="BundyUnseenWarpPolicy"/> which gates the warp tier's fairness.
/// </summary>
internal static class BundyBlockedPursuitPolicy
{
    /// <summary>
    /// Blocked this long, the pursuit-search roam arm opens in PING too (HUNT and TRACK already had it).
    /// </summary>
    internal const float RoamAfterSeconds = 10f;

    /// <summary>
    /// Blocked this long with the target on his side of the boundary, he warps, unseen, to a spot with
    /// a complete path to the destination. Matches the boundary-entry failsafe's 30 s.
    /// </summary>
    internal const float WarpAfterSeconds = 30f;

    /// <summary>
    /// The agent is parked on purpose by the pursuit layer: a fresh hold or Blocked resolution stopped
    /// it, and nothing an action owns (updatePosition, rotation, the agent/transform sync) is held. Any
    /// of those, or a stale or non-hold resolution, is not a pursuit park and keeps the watchdog's
    /// recovery and its BUG SIGNAL classification.
    /// </summary>
    internal static bool IsDeliberatePursuitPark(
        bool pursuitHoldResolution,
        float secondsSinceResolution,
        float freshWindowSeconds,
        bool isStopped,
        bool updatePosition,
        bool rotationLocked,
        bool desynced)
    {
        return isStopped &&
            updatePosition &&
            !rotationLocked &&
            !desynced &&
            pursuitHoldResolution &&
            secondsSinceResolution <= freshWindowSeconds;
    }

    /// <summary>
    /// How long the pursuit has been blocked for escalation purposes. An action re-anchors the clock:
    /// coming out of one, the tiers need fresh blocked seconds, the same rule the boundary-entry failsafe applies.
    /// </summary>
    internal static float BlockedSeconds(float now, float blockedSince, float lastActionExitAt)
    {
        return now - Math.Max(blockedSince, lastActionExitAt);
    }

    /// <summary>
    /// The escalation's roam arm. SEARCH keeps its own roam watchdog, and a cross-boundary target
    /// belongs to the boundary-entry failsafe, which the roam would otherwise pre-empt.
    /// </summary>
    internal static bool RoamArmOpen(float blockedSeconds, bool searchState, bool targetSameSide)
    {
        return targetSameSide && !searchState && blockedSeconds >= RoamAfterSeconds;
    }

    /// <summary>
    /// The warp tier. Cross-boundary belongs to the boundary-entry failsafe; a target sheltered in the
    /// closed ship belongs to the siege.
    /// </summary>
    internal static bool WarpDue(float blockedSeconds, bool targetSameSide, bool targetSheltered)
    {
        return targetSameSide && !targetSheltered && blockedSeconds >= WarpAfterSeconds;
    }

    /// <summary>
    /// Blocked-tick step for a live, visible target. Before <see cref="RoamAfterSeconds"/> the pursuit node
    /// search, from it the same search is the roam. Warp means the warp tier is due (the caller still defers
    /// it while a player sees him or the landing, and he roams meanwhile). A declined search is a hold in
    /// place, never a taunt, a walk to cover or a turn to face the target.
    /// </summary>
    internal static BlockedLiveTargetStep LiveTargetStep(
        float blockedSeconds,
        bool searchState,
        bool targetSameSide,
        bool targetSheltered,
        bool searchDeclined)
    {
        if (searchDeclined)
        {
            return BlockedLiveTargetStep.Hold;
        }

        if (WarpDue(blockedSeconds, targetSameSide, targetSheltered))
        {
            return BlockedLiveTargetStep.Warp;
        }

        return RoamArmOpen(blockedSeconds, searchState, targetSameSide)
            ? BlockedLiveTargetStep.Roam
            : BlockedLiveTargetStep.Search;
    }
}
