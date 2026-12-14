using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>The portal snapshot's Flags byte as the host writes it; its bit layout is the wire contract every peer reads.</summary>
[Flags]
internal enum BundyPortalFlags : byte
{
    None = 0,
    /// <summary>The sequence ended early: the ring closes now, with no walk.</summary>
    Aborted = 1 << 0,
    /// <summary>He is outside once through the entrance.</summary>
    OutsideAfterEntrance = 1 << 1,
    /// <summary>He does not walk into the exit ring.</summary>
    ExitNoWalk = 1 << 2,
    /// <summary>He does not walk out of the entrance ring.</summary>
    EntranceNoWalk = 1 << 3,
    /// <summary>The exit ring stands flat on a wall.</summary>
    ExitOnWall = 1 << 4,
    /// <summary>The entrance ring stands flat on a wall.</summary>
    EntranceOnWall = 1 << 5,
}

/// <summary>
/// The portal snapshot's rules that need no Unity and no Netcode types, so tests/BundyUnseenWarpRegression links
/// this file directly.
/// </summary>
internal static class BundyPortalSnapshotRules
{
    /// <summary>
    /// A peer that does not drive his transform snaps him to the entrance the first time it applies a generation's
    /// Entrance stage (a stage change or a late join), so remote smoothing never slides him across the map.
    /// </summary>
    internal static bool SnapsToEntrance(bool drivesTransform, uint appliedGeneration, BundyPortalStage appliedStage,
        uint generation, BundyPortalStage stage) =>
        !drivesTransform && stage == BundyPortalStage.Entrance &&
        (generation != appliedGeneration || appliedStage != BundyPortalStage.Entrance);
}
