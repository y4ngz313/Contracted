using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// #1396 D3: the rules that let Bundy's chainsaw finisher be filmed on a Y4NGZDebugTools dummy
/// player. Dummies exist only while DebugTools is loaded on a solo host, so the rules are
/// debug-only by construction and leave every real player on the unchanged path.
/// Pure on purpose: no Unity and no Netcode types, so tests/BundyDummyVictimRegression links this
/// file directly and drives every rule headlessly. The live field reads stay in
/// <c>BundyDummyVictims</c>, which that suite deliberately does not link.
/// </summary>
internal static class BundyDummyVictimPolicy
{
    /// <summary>
    /// A host-owned dummy slot. Mirrors Y4NGZDebugTools <c>DummyPlayers.IsHostDummy</c> and the
    /// BloodFX #1364 slot rule: a dummy is a controlled, living slot the server owns that is not
    /// the local player. The <c>StartOfRound.ClientPlayerList</c> term guarantees a real connected
    /// player is never a dummy even mid-ownership-change, because vanilla maps every connected
    /// client's id to its own slot, while a dummy borrows the server's id, which maps to the
    /// host's slot.
    /// </summary>
    internal static bool IsHostDummy(
        bool isServer,
        bool isOwner,
        bool isPlayerControlled,
        bool isPlayerDead,
        bool isLocalPlayer,
        bool clientListMapsActualIdToThisSlot)
    {
        return isServer &&
            isOwner &&
            isPlayerControlled &&
            !isPlayerDead &&
            !isLocalPlayer &&
            !clientListMapsActualIdToThisSlot;
    }

    /// <summary>
    /// The Stranger's candidate filter: when at least one candidate is a dummy, every non-dummy is
    /// removed in place and the dummies keep their order; with no dummy the list is untouched.
    /// One pass, one predicate call per candidate, no allocation.
    /// </summary>
    internal static void KeepOnlyDummiesWhenAny<T>(List<T> candidates, Predicate<T> isDummy)
    {
        int dummyCount = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            T candidate = candidates[i];
            if (isDummy(candidate))
                candidates[dummyCount++] = candidate;
        }

        // No write happens before the first dummy, so a list without one is still intact here.
        if (dummyCount == 0)
            return;

        candidates.RemoveRange(dummyCount, candidates.Count - dummyCount);
    }

    /// <summary>
    /// The Stranger director picks a new primary when the current one is gone, and also when a
    /// living real player is hunted while a living dummy exists: a dummy spawned after Bundy would
    /// otherwise never be hunted. A living dummy target is kept.
    /// </summary>
    internal static bool ShouldReselectStrangerTarget(
        bool currentTargetLiving,
        bool currentTargetIsDummy,
        bool anyLivingDummy)
    {
        return !currentTargetLiving || (!currentTargetIsDummy && anyLivingDummy);
    }

    /// <summary>
    /// A dummy victim opens the paired chainsaw finisher on Bundy's first valid attack opportunity:
    /// no basic hit first, no roll and no two-hit gate. Only the forced-critical (chainsaw) variant
    /// does this, and only while its finisher clips are ready; otherwise the basic attack runs.
    /// <paramref name="previousDummyWindowUnused"/> is the liveness rule: when the last dummy
    /// window on this slot ended without a kill (front slot never reached), the next opportunity is
    /// a basic attack, and the finisher is tried again after that basic attack starts. A dummy
    /// Bundy cannot line up with therefore alternates finisher attempts and basic hits instead of
    /// looping six-second windows that never deal damage.
    /// </summary>
    internal static bool ShouldStartDummyFinisher(
        bool usesForcedCriticalGate,
        bool finishersReady,
        bool victimIsHostDummy,
        bool previousDummyWindowUnused)
    {
        return usesForcedCriticalGate && finishersReady && victimIsHostDummy && !previousDummyWindowUnused;
    }

    /// <summary>
    /// The forced-critical window is keyed only by slot index. A window opened for a dummy is kept
    /// only while that slot is still a living host dummy: if DebugTools removes the dummy and a
    /// joining player takes the slot, the window must not carry the finisher onto a real player.
    /// A window opened for a real player is unaffected.
    /// </summary>
    internal static bool ShouldKeepDummyFinisherWindow(bool windowOpenedForDummy, bool slotIsLivingHostDummy)
    {
        return !windowOpenedForDummy || slotIsLivingHostDummy;
    }

    /// <summary>
    /// Whether a landed basic hit opens the six-second forced-critical window: the gate is in use,
    /// a finisher can play, the victim was already hurt, and the hit leaves them alive, counting
    /// vanilla's crit save (a sub-50 hit on a player who is not yet critically injured). Applies to
    /// real players and dummies alike. With no finisher ready the hit stays plain: vanilla's crit
    /// save applies once and the next hit kills.
    /// </summary>
    internal static bool ShouldForceCritical(
        bool usesForcedCriticalGate,
        bool finishersReady,
        int preHitHealth,
        int damage,
        bool criticallyInjured)
    {
        bool wouldSurvive = preHitHealth > damage || (damage < 50 && !criticallyInjured);
        return usesForcedCriticalGate && finishersReady && preHitHealth < 100 && wouldSurvive;
    }
}
