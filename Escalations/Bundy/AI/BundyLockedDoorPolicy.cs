namespace Y4NGZCompany.Escalations.Bundy.AI;

/// <summary>#1746: the answer <see cref="BundyLockedDoorPolicy.Decide"/> gives for one locked door.</summary>
internal enum BundyLockedDoorVerdict
{
    /// <summary>The door gates Bundy's route: unlock it, then open it through the normal enemy open path.</summary>
    Unlock,
    /// <summary>This peer is not the host. Clients only receive vanilla's unlock ClientRpc.</summary>
    NotHost,
    /// <summary>The door has no doorTrigger, so vanilla's UnlockDoor would leave it half-unlocked.</summary>
    NoTrigger,
    /// <summary>Bundy has no goal the route question can be asked about.</summary>
    NoGoal,
    /// <summary>The goal has a complete path without this door.</summary>
    GoalReachable,
    /// <summary>There is no partial route, or its frontier does not end within the gate radius of this door.</summary>
    NotTheGate,
    /// <summary>Another usable locked door stands nearer the same frontier; that one is the gate.</summary>
    NotNearestDoor,
    /// <summary>The route from this door's far side neither reaches the goal nor ends nearer it than the frontier.</summary>
    FarSideNoRoute,
}

/// <summary>
/// #1746 (decision D2): Bundy unlocks vanilla locked doors the way Blacksite soldiers do. A locked
/// door is unlocked only by the host, only when Bundy's goal has no complete path, the partial
/// route's frontier ends within <see cref="GateFrontierMetres"/> of that door (the Blacksite gate
/// rule), no other usable locked door stands nearer that frontier (Blacksite's
/// <c>TryGetOperableDoor</c> takes the nearest), and the route from the door's far side is better
/// than the route he has (Blacksite's door leg, <c>BlacksiteReachability.SameWorld</c> through
/// <c>BlacksiteRouteVerdict.Better</c>): it reaches the goal, or it is partial and ends strictly
/// nearer the goal than the frontier does. The partial case lets him take a chain of locked doors one
/// at a time, because the next locked door still carves the far side's route. So Bundy never unlocks
/// a locked side door he merely walks past, a side door at a junction ahead of the real gate, or a
/// closet door whose far side gets him no nearer. A door without a doorTrigger is never unlocked:
/// vanilla <c>DoorLock.UnlockDoor</c> un-carves its obstacle before it touches doorTrigger
/// (Blacksite's <c>CanUnlockDoor</c> rule).
/// Pure on purpose: no Unity and no Netcode types, so tests/BundyLockedDoorPolicyRegression links
/// this file directly. The route probe that measures the inputs lives in <c>BundyDoorOpener</c>;
/// a route with no path at all reaches here as an unmeasured (NaN) distance.
/// </summary>
internal static class BundyLockedDoorPolicy
{
    /// <summary>
    /// How close the partial route's frontier must end to a locked door for that door to be the
    /// route's gate, in metres. Blacksite's <c>BlacksiteReachability.DoorFrontierMetres</c>: a locked
    /// door carves the NavMesh, so the route ends at the carve boundary beside the leaf.
    /// </summary>
    internal const float GateFrontierMetres = 2.5f;

    /// <summary>
    /// Whether one locked door may be unlocked. Evaluated in this order, the first failing rule
    /// answering: not the host, no doorTrigger, no goal, goal reachable without the door, frontier
    /// not within <see cref="GateFrontierMetres"/> of the door (NaN, infinite and negative distances
    /// included), another locked door nearer the frontier, the far side's route not better than the
    /// frontier (<see cref="FarSideIsBetter"/>); otherwise unlock.
    /// </summary>
    internal static BundyLockedDoorVerdict Decide(
        bool isServer,
        bool hasDoorTrigger,
        bool hasGoal,
        bool goalPathComplete,
        float frontierToDoorMetres,
        bool isNearestDoorToFrontier,
        bool farSideRouteComplete,
        float farSideEndToGoalMetres,
        float frontierToGoalMetres)
    {
        if (!isServer)
            return BundyLockedDoorVerdict.NotHost;
        if (!hasDoorTrigger)
            return BundyLockedDoorVerdict.NoTrigger;
        if (!hasGoal)
            return BundyLockedDoorVerdict.NoGoal;
        if (goalPathComplete)
            return BundyLockedDoorVerdict.GoalReachable;

        // One range test: NaN fails both comparisons, and so does either infinity on one side, so an
        // unmeasured frontier is never a gate.
        if (!(frontierToDoorMetres >= 0f && frontierToDoorMetres <= GateFrontierMetres))
            return BundyLockedDoorVerdict.NotTheGate;
        if (!isNearestDoorToFrontier)
            return BundyLockedDoorVerdict.NotNearestDoor;
        if (!FarSideIsBetter(farSideRouteComplete, farSideEndToGoalMetres, frontierToGoalMetres))
            return BundyLockedDoorVerdict.FarSideNoRoute;

        return BundyLockedDoorVerdict.Unlock;
    }

    /// <summary>
    /// Blacksite's <c>BlacksiteRouteVerdict.Better(through, best)</c> for a door leg weighed against
    /// a partial route: Reachable beats PartialFrontier whatever the distances, and between two
    /// partial routes the one whose end is strictly nearer the goal wins, with no margin
    /// (<c>candidate.EndToGoal &lt; best.EndToGoal</c>). A far side with no route at all (Blacksite's
    /// Unsupported, not Planned) reaches here unmeasured. Any NaN, infinite or negative distance refuses.
    /// </summary>
    internal static bool FarSideIsBetter(bool farSideRouteComplete, float farSideEndToGoalMetres, float frontierToGoalMetres)
    {
        if (farSideRouteComplete)
            return true;

        return IsMeasuredMetres(farSideEndToGoalMetres) &&
            IsMeasuredMetres(frontierToGoalMetres) &&
            farSideEndToGoalMetres < frontierToGoalMetres;
    }

    // Finite and not negative; NaN fails both comparisons.
    private static bool IsMeasuredMetres(float metres)
    {
        return metres >= 0f && metres < float.PositiveInfinity;
    }
}
