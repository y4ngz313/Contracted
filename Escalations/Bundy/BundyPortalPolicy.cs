using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>The stage of a portal sequence, as the host writes it into the replicated snapshot.</summary>
internal enum BundyPortalStage : byte
{
    None = 0,
    /// <summary>A ring opens in front of him and he walks into it.</summary>
    Exit = 1,
    /// <summary>He is hidden and inert while the host looks for the entrance spot.</summary>
    Transit = 2,
    /// <summary>A ring opens at the committed spot and he walks out of it.</summary>
    Entrance = 3,
}

/// <summary>Which ring of a sequence: the one he walks into, or the one he walks out of.</summary>
internal enum BundyPortalEnd : byte
{
    Exit = 0,
    Entrance = 1,
}

/// <summary>Why a portal relocation is asked for. None is no request.</summary>
internal enum BundyPortalReason : byte
{
    None = 0,
    BlockedPursuit = 1,
    StuckNodeWarp = 2,
    BoundaryFailsafe = 3,
    /// <summary>The AI-node NavMesh recovery, for a node farther than <see cref="BundyPortalPolicy.RecoveryPortalMinMeters"/>.</summary>
    NavMeshRecovery = 4,
    /// <summary>No sight and no sound of the victim for <see cref="BundyPortalPolicy.LostContactSeconds"/>.</summary>
    LostContact = 5,
}

/// <summary>
/// The states a portal sequence waits for and never interrupts. The caller sets the bit of every state that
/// holds; any set bit blocks a start, except the ones <see cref="BundyPortalPolicy.MayBeginSequence"/> waives for
/// the NavMesh recovery and the boundary failsafe.
/// </summary>
[Flags]
internal enum BundyPortalBlockers : uint
{
    None = 0,
    /// <summary>Any timed action: attack, paired finisher, pull start, stagger or knockdown, emote, door saw.</summary>
    ActionLocked = 1u << 0,
    DropJump = 1u << 1,
    Sprint = 1u << 2,
    SprintArrival = 1u << 3,
    StunHold = 1u << 4,
    Knockdown = 1u << 5,
    OffMeshLink = 1u << 6,
    EntranceTransition = 1u << 7,
    BlockedEntranceFallback = 1u << 8,
    DoorSawApproach = 1u << 9,
    WorkingSwitch = 1u << 10,
    ForcedCriticalWindow = 1u << 11,
    TurnClip = 1u << 12,
    Lunge = 1u << 13,
    ElevatorRide = 1u << 14,
    /// <summary>The target is sheltered in the closed ship: the siege owns that.</summary>
    TargetSheltered = 1u << 15,
    RigCaptured = 1u << 16,
    Dead = 1u << 17,
    /// <summary>The agent is not ready for movement.</summary>
    AgentNotReady = 1u << 18,
    /// <summary>A portal sequence is already running.</summary>
    SequenceActive = 1u << 19,
}

/// <summary>Where a relocation's pre-flight found an entrance, or Defer when it found none.</summary>
internal enum BundyPortalPlan : byte
{
    Defer = 0,
    NearVictim = 1,
    Landing = 2,
}

/// <summary>What the host does on a Transit tick.</summary>
internal enum BundyPortalTransitStep : byte
{
    /// <summary>Keep him hidden and keep looking for a spot near the victim.</summary>
    Search = 0,
    EnterNearVictim = 1,
    /// <summary>Come out at the caller's own landing.</summary>
    EnterAtLanding = 2,
    /// <summary>Come back out where he left.</summary>
    ReturnToExit = 3,
}

/// <summary>
/// The Stranger portal's timing, authority and relocation rules as pure decisions over stage, seconds and
/// booleans. The host owns every clock: stage seconds count from the snapshot's server-time stage start, and
/// the contact, cooldown and gap clocks are owner fields on <c>Time.time</c>, where negative infinity means
/// "never". No Unity and no Netcode types, so tests/BundyUnseenWarpRegression links this file directly.
/// </summary>
internal static class BundyPortalPolicy
{
    /// <summary>Seconds of ring and sound before he is revealed at an entrance.</summary>
    internal const float EntranceTelegraphSeconds = 2.0f;

    /// <summary>Seconds for a ring to grow to full size.</summary>
    internal const float OpenSeconds = 0.8f;

    /// <summary>Seconds to walk through a ring, either direction.</summary>
    internal const float StepSeconds = 1.2f;

    /// <summary>Metres walked through a ring.</summary>
    internal const float StepMeters = 1.8f;

    /// <summary>Seconds after he is through before the ring starts to close.</summary>
    internal const float CloseDelaySeconds = 0.3f;

    /// <summary>Seconds for a ring to collapse.</summary>
    internal const float CloseSeconds = 0.6f;

    /// <summary>Seconds of exit ring before he walks in.</summary>
    internal const float ExitOpenSeconds = 1.0f;

    /// <summary>Seconds he stays hidden at least.</summary>
    internal const float TransitMinSeconds = 1.5f;

    /// <summary>Seconds of Transit spent looking for a spot near the victim before the caller's landing is used.</summary>
    internal const float TransitPlacementSeconds = 12f;

    /// <summary>Seconds of Transit after which he comes back out where he left.</summary>
    internal const float TransitHardCapSeconds = 20f;

    /// <summary>Seconds after the reveal at which his walk-out line starts.</summary>
    internal const float ArrivalVoiceDelaySeconds = 0.2f;

    /// <summary>Seconds after the walk-out line during which the Hunt "spotted you" line is not queued.</summary>
    internal const float ArrivalVoiceQuietSeconds = 6f;

    /// <summary>Seconds with no sight and no sound of the victim before a lost-contact relocation is due.</summary>
    internal const float LostContactSeconds = 45f;

    /// <summary>Seconds from one lost-contact relocation's "through" before the next can be due.</summary>
    internal const float LostContactCooldownSeconds = 90f;

    /// <summary>Seconds from the end of one sequence to the start of the next, for every reason but the NavMesh recovery.</summary>
    internal const float MinGapSeconds = 20f;

    /// <summary>Seconds of placement retries before the first entrance falls back to the fire-exit spawn with no ring.</summary>
    internal const float FirstEntranceWindowSeconds = 15f;

    /// <summary>Seconds between placement attempts.</summary>
    internal const float PlacementRetrySeconds = 0.5f;

    /// <summary>An AI-node NavMesh recovery that lands farther than this becomes a portal pair; nearer stays a plain snap.</summary>
    internal const float RecoveryPortalMinMeters = 5f;

    /// <summary>Entrance seconds at which he is through and the sequence ends.</summary>
    internal const float EntranceThroughSeconds = EntranceTelegraphSeconds + StepSeconds;

    /// <summary>Exit seconds at which he is hidden inside the ring and Transit begins.</summary>
    internal const float ExitThroughSeconds = ExitOpenSeconds + StepSeconds;

    /// <summary>Entrance seconds at which the walk-out line starts.</summary>
    internal const float ArrivalLineSeconds = EntranceTelegraphSeconds + ArrivalVoiceDelaySeconds;

    // The NavMesh recovery's trigger is an agent off the NavMesh, so the first two never hold it back. The rest
    // cannot end while he stands frozen off the NavMesh (the sprint and the entrance fallback end only in the AI
    // interval past its readiness test, an elevator ride only ticks on the NavMesh) or players can keep them up for
    // the rest of the round (a target in the closed ship). The plain recovery ignores them all.
    private const BundyPortalBlockers RecoveryWaivedBlockers =
        BundyPortalBlockers.AgentNotReady | BundyPortalBlockers.OffMeshLink | BundyPortalBlockers.Sprint |
        BundyPortalBlockers.BlockedEntranceFallback | BundyPortalBlockers.ElevatorRide | BundyPortalBlockers.TargetSheltered;

    // The boundary failsafe is due while the entrance fallback walks him toward a door he cannot reach, and the
    // failsafe ends that fallback itself.
    private const BundyPortalBlockers FailsafeWaivedBlockers = BundyPortalBlockers.BlockedEntranceFallback;

    /// <summary>
    /// The host uses portals for this Stranger's life when it shows the realistic look and has a valid portal bundle.
    /// <paramref name="vanillaFriendlyEffective"/> is already true when the realistic body is not installed.
    /// </summary>
    internal static bool HostUsesPortals(bool vanillaFriendlyEffective, bool portalAssetsReady) =>
        !vanillaFriendlyEffective && portalAssetsReady;

    /// <summary>A sequence runs in every stage but None: his AI tick is suspended and nothing else may start.</summary>
    internal static bool SequenceActive(BundyPortalStage stage) => stage != BundyPortalStage.None;

    /// <summary>
    /// He is through: out of an entrance ring, which ends the sequence, or hidden inside an exit ring, which begins
    /// Transit. The same timing holds when he does not walk.
    /// </summary>
    internal static bool Through(BundyPortalEnd end, float secondsInStage) => secondsInStage >= ThroughSeconds(end);

    /// <summary>
    /// His renderers are off: from the moment he is through an exit ring, through Transit, until the entrance reveal.
    /// The same timing holds when he does not walk. Colliders follow: <see cref="CollidersOn"/>.
    /// </summary>
    internal static bool BodyHidden(BundyPortalStage stage, float secondsInStage)
    {
        switch (stage)
        {
            case BundyPortalStage.Exit:
                return secondsInStage >= ExitThroughSeconds;
            case BundyPortalStage.Transit:
                return true;
            case BundyPortalStage.Entrance:
                return secondsInStage < EntranceTelegraphSeconds;
            default:
                return false;
        }
    }

    /// <summary>His colliders are on exactly while his body is shown.</summary>
    internal static bool CollidersOn(BundyPortalStage stage, float secondsInStage) => !BodyHidden(stage, secondsInStage);

    /// <summary>
    /// Ring size from 0 to 1, seconds from that ring's ignition. It grows over <see cref="OpenSeconds"/>, stays full
    /// until <see cref="CloseDelaySeconds"/> after he is through, collapses over <see cref="CloseSeconds"/>, and is 0
    /// (gone) from then on. Clients keep evaluating it after the stage has moved on.
    /// </summary>
    internal static float RingScale(BundyPortalEnd end, float secondsSinceIgnition)
    {
        float closeStart = ThroughSeconds(end) + CloseDelaySeconds;
        if (secondsSinceIgnition <= 0f || secondsSinceIgnition >= closeStart + CloseSeconds)
            return 0f;

        float open = Math.Min(secondsSinceIgnition / OpenSeconds, 1f);
        float close = secondsSinceIgnition <= closeStart ? 1f : 1f - (secondsSinceIgnition - closeStart) / CloseSeconds;
        return Math.Min(open, close);
    }

    /// <summary>
    /// Metres walked along the ring's axis, from 0 when the walk starts to <see cref="StepMeters"/> when he is through.
    /// </summary>
    internal static float WalkMeters(BundyPortalEnd end, float secondsInStage)
    {
        float walked = (secondsInStage - (ThroughSeconds(end) - StepSeconds)) / StepSeconds;
        return StepMeters * Math.Max(0f, Math.Min(walked, 1f));
    }

    /// <summary>
    /// Whether the saw runs. <paramref name="sawWasRunning"/> is the saw's own state. During an exit it keeps that state
    /// until he is hidden; from then, through Transit and the entrance, and while the arrival's pull start is owed,
    /// it is off.
    /// </summary>
    internal static bool SawRunning(BundyPortalStage stage, float secondsInStage, bool sawWasRunning, bool pullStartOwed)
    {
        switch (stage)
        {
            case BundyPortalStage.None:
                return sawWasRunning && !pullStartOwed;
            case BundyPortalStage.Exit:
                return sawWasRunning && secondsInStage < ExitThroughSeconds;
            default:
                return false;
        }
    }

    /// <summary>
    /// The arrival's pull start is owed from the entrance reveal until one begins. Feed back the previous answer as
    /// <paramref name="owedBefore"/>; <paramref name="pullStartBegan"/> is true on the tick a pull start began.
    /// </summary>
    internal static bool PullStartOwed(BundyPortalStage stage, float secondsInStage, bool owedBefore, bool pullStartBegan)
    {
        if (pullStartBegan)
            return false;

        return owedBefore || (stage == BundyPortalStage.Entrance && secondsInStage >= EntranceTelegraphSeconds);
    }

    /// <summary>No attack, finisher approach or sprint during a sequence or while the arrival's pull start is owed.</summary>
    internal static bool AttackAllowed(BundyPortalStage stage, bool pullStartOwed) =>
        stage == BundyPortalStage.None && !pullStartOwed;

    /// <summary>The walk-out line is due from <see cref="ArrivalLineSeconds"/> of the entrance; the caller plays it once.</summary>
    internal static bool ArrivalLineDue(BundyPortalStage stage, float secondsInStage) =>
        stage == BundyPortalStage.Entrance && secondsInStage >= ArrivalLineSeconds;

    /// <summary>The Hunt "spotted you" line is not queued during a sequence or within the quiet time after the walk-out line.</summary>
    internal static bool HuntLineHeld(BundyPortalStage stage, float now, float arrivalLineAt) =>
        stage != BundyPortalStage.None || now - arrivalLineAt < ArrivalVoiceQuietSeconds;

    /// <summary>
    /// A sequence starts only from free pursuit movement and, for every reason but the NavMesh recovery,
    /// <see cref="MinGapSeconds"/> after the last one ended. The recovery ignores the gap and the blockers that
    /// cannot end while he is off the NavMesh (agent not ready, off-mesh link, sprint, entrance fallback, elevator
    /// ride) or that players can hold (target sheltered); the boundary failsafe ignores the entrance fallback it
    /// replaces. Every other blocker holds them.
    /// </summary>
    internal static bool MayBeginSequence(BundyPortalReason reason, BundyPortalBlockers blockers, float now, float lastSequenceEndedAt)
    {
        if (reason == BundyPortalReason.None)
            return false;

        if (reason == BundyPortalReason.NavMeshRecovery)
            return (blockers & ~RecoveryWaivedBlockers) == BundyPortalBlockers.None;

        BundyPortalBlockers waived = reason == BundyPortalReason.BoundaryFailsafe ? FailsafeWaivedBlockers : BundyPortalBlockers.None;
        return (blockers & ~waived) == BundyPortalBlockers.None && now - lastSequenceEndedAt >= MinGapSeconds;
    }

    /// <summary>
    /// Every reason but the NavMesh recovery runs a pre-flight placement near the victim before it starts. The
    /// recovery skips it: a broken agent cannot wait, and its node is always a usable landing.
    /// </summary>
    internal static bool RunsPreflight(BundyPortalReason reason) => reason != BundyPortalReason.NavMeshRecovery;

    /// <summary>
    /// Where the pre-flight found an entrance: near the victim first, else the caller's landing, else none and the
    /// request is deferred. A lost-contact request has no landing, so it waits.
    /// </summary>
    internal static BundyPortalPlan PlanRelocation(bool victimSpotFound, bool hasLanding)
    {
        if (victimSpotFound)
            return BundyPortalPlan.NearVictim;

        return hasLanding ? BundyPortalPlan.Landing : BundyPortalPlan.Defer;
    }

    /// <summary>
    /// The lost-contact relocation is due when he has had no sight and no sound of the victim for
    /// <see cref="LostContactSeconds"/>, counted from the later of the last sense contact and the anchor (victim
    /// assigned, came through a portal, knockdown wiped his knowledge); <see cref="LostContactCooldownSeconds"/> have
    /// passed since the last lost-contact "through"; and he is not in Hunt.
    /// </summary>
    internal static bool LostContactDue(
        float now,
        float lastSenseContactAt,
        float contactAnchorAt,
        float lastLostContactThroughAt,
        bool hunting)
    {
        return !hunting &&
            now - Math.Max(lastSenseContactAt, contactAnchorAt) >= LostContactSeconds &&
            now - lastLostContactThroughAt >= LostContactCooldownSeconds;
    }

    /// <summary>
    /// Only a lost-contact relocation's "through" starts the lost-contact cooldown; no other reason, victim change or
    /// knockdown touches it.
    /// </summary>
    internal static bool StartsLostContactCooldown(BundyPortalReason reason) => reason == BundyPortalReason.LostContact;

    /// <summary>
    /// One Transit tick. Nothing commits before <see cref="TransitMinSeconds"/>. With no living victim he returns to
    /// the exit. A spot near the victim is taken as soon as one is found. After <see cref="TransitPlacementSeconds"/>
    /// without one he uses the caller's landing, or returns to the exit when there is none. From
    /// <see cref="TransitHardCapSeconds"/> he always returns to the exit. The clock counts from the Transit start; a
    /// victim change restarts the search, not the clock.
    /// </summary>
    internal static BundyPortalTransitStep TransitStep(float secondsInTransit, bool livingVictim, bool victimSpotFound, bool hasLanding)
    {
        if (secondsInTransit >= TransitHardCapSeconds)
            return BundyPortalTransitStep.ReturnToExit;

        if (secondsInTransit < TransitMinSeconds)
            return BundyPortalTransitStep.Search;

        if (!livingVictim)
            return BundyPortalTransitStep.ReturnToExit;

        if (victimSpotFound)
            return BundyPortalTransitStep.EnterNearVictim;

        if (secondsInTransit >= TransitPlacementSeconds)
            return hasLanding ? BundyPortalTransitStep.EnterAtLanding : BundyPortalTransitStep.ReturnToExit;

        return BundyPortalTransitStep.Search;
    }

    /// <summary>
    /// With portals on, an AI-node NavMesh recovery whose node lies farther than <see cref="RecoveryPortalMinMeters"/>
    /// becomes a portal pair; a nearer node, or any node with portals off, stays a plain snap.
    /// </summary>
    internal static bool RecoveryRequestsPortal(bool portalsOn, float nodeDistanceMeters) =>
        portalsOn && nodeDistanceMeters > RecoveryPortalMinMeters;

    /// <summary>
    /// While a NavMesh-recovery relocation is pending or running, a recovery call returns false at once, with no
    /// search and no second request. <paramref name="runningReason"/> is None when no sequence runs.
    /// </summary>
    internal static bool RecoveryWaitsForPortal(BundyPortalReason pendingReason, BundyPortalReason runningReason) =>
        pendingReason == BundyPortalReason.NavMeshRecovery || runningReason == BundyPortalReason.NavMeshRecovery;

    private static float ThroughSeconds(BundyPortalEnd end) =>
        end == BundyPortalEnd.Entrance ? EntranceThroughSeconds : ExitThroughSeconds;
}
