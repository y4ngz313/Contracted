namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// #1702 D1: the fairness rule for Bundy's two long-range teleports, the #317 boundary-entry
/// failsafe and the stuck-recovery AI-node warp. A teleport a player watches reads as a glitch; one
/// nobody sees reads as the Stranger outflanking them. So a long-range warp fires only when no living
/// player observes where he stands now or where he will land; when either is observed the caller
/// keeps its normal recovery and tests again on its next attempt.
/// Pure on purpose: no Unity and no Netcode types, so tests/BundyUnseenWarpRegression links this
/// file directly. The observer test itself (vanilla eye-cone line of sight per living player) stays
/// in <c>BundyAIBase.IsPositionObservedByAnyLivingPlayer</c>, which samples a ground point at the
/// heights below.
/// </summary>
internal static class BundyUnseenWarpPolicy
{
    /// <summary>
    /// Low sample above a ground point, in metres. The ground point itself is a poor target: the
    /// eye-to-point line can graze the floor it stands on and report "unseen" while his legs are in
    /// plain view.
    /// </summary>
    internal const float ObserverLowSampleHeight = 0.5f;

    /// <summary>
    /// High sample above a ground point, in metres: the height vanilla's Coil-Head tests when it asks
    /// whether a player is looking at it, so a body seen over a railing or crate still counts.
    /// </summary>
    internal const float ObserverHighSampleHeight = 1.6f;

    /// <summary>
    /// A long-range warp may fire only when neither the origin (where he stands) nor the landing
    /// (where he will arrive) is observed by any living player.
    /// </summary>
    internal static bool MayWarp(bool originObserved, bool landingObserved)
    {
        return !originObserved && !landingObserved;
    }
}
