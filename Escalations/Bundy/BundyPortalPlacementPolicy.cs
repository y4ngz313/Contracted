using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// The bearings a step uses: the target's front fan, sides and back, or all round a reference point for an exit
/// ring or a fall-back landing.
/// </summary>
internal enum BundyPortalBearingGroup : byte
{
    Front = 0,
    Side = 1,
    Behind = 2,
    Around = 3,
}

/// <summary>How a ring holds a spot, best first. None: it does not fit.</summary>
internal enum BundyPortalFit : byte
{
    None = 0,
    /// <summary>Free-standing, the widest ring width that fits, with full headroom.</summary>
    Clean = 1,
    /// <summary>Free-standing, the narrowest width, with up to the clip allowances buried in wall or ceiling.</summary>
    Clipped = 2,
    /// <summary>Flat on a wall; he is revealed in front of it.</summary>
    Wall = 3,
    /// <summary>The narrowest ring where he stands or lands, buried as far as it must be.</summary>
    Buried = 4,
}

/// <summary>The target states that hold a placement back. The caller sets the bit of every state that holds.</summary>
[Flags]
internal enum BundyPortalTargetHolds : byte
{
    None = 0,
    AtShip = 1 << 0,
    OnLadder = 1 << 1,
    InVehicle = 1 << 2,
    SpecialAnimation = 1 << 3,
    /// <summary>In the air or falling.</summary>
    Airborne = 1 << 4,
    InElevator = 1 << 5,
    /// <summary>Dead or no longer controlled.</summary>
    NotControlled = 1 << 6,
}

/// <summary>What a placement attempt does about its target.</summary>
internal enum BundyPortalTargetVerdict : byte
{
    Ready = 0,
    /// <summary>Wait <see cref="BundyPortalPolicy.PlacementRetrySeconds"/> and try again.</summary>
    Defer = 1,
    /// <summary>The caller reselects the target or ends the sequence.</summary>
    Reselect = 2,
}

/// <summary>One step of a placement search.</summary>
internal readonly struct BundyPortalStep
{
    internal readonly BundyPortalBearingGroup Group;
    internal readonly BundyPortalFit Fit;

    /// <summary>Degrees from the reference forward, clockwise seen from above (Unity's yaw).</summary>
    internal readonly float BearingDegrees;

    /// <summary>
    /// A floor step's distance from the reference point; a wall step's ray length; 0 for a buried ring.
    /// </summary>
    internal readonly float DistanceMeters;

    /// <summary>
    /// A floor step's spot index, shared by its clean and clipped steps so the spot's floor, distance and path checks
    /// run once; -1 for a wall or buried step.
    /// </summary>
    internal readonly int FloorSpot;

    internal BundyPortalStep(BundyPortalBearingGroup group, BundyPortalFit fit, float bearingDegrees, float distanceMeters, int floorSpot)
    {
        Group = group;
        Fit = fit;
        BearingDegrees = bearingDegrees;
        DistanceMeters = distanceMeters;
        FloorSpot = floorSpot;
    }
}

/// <summary>A free-standing ring's fit and the ring width it uses (0 when it does not fit).</summary>
internal readonly struct BundyPortalRingFit
{
    internal readonly BundyPortalFit Fit;
    internal readonly float WidthMeters;

    internal BundyPortalRingFit(BundyPortalFit fit, float widthMeters)
    {
        Fit = fit;
        WidthMeters = widthMeters;
    }
}

/// <summary>A box in his frame (right, up, forward from his floor point): its centre and half extents.</summary>
internal readonly struct BundyPortalBox
{
    internal readonly float CentreRight;
    internal readonly float CentreUp;
    internal readonly float CentreForward;
    internal readonly float HalfRight;
    internal readonly float HalfUp;
    internal readonly float HalfForward;

    internal BundyPortalBox(float centreRight, float centreUp, float centreForward, float halfRight, float halfUp, float halfForward)
    {
        CentreRight = centreRight;
        CentreUp = centreUp;
        CentreForward = centreForward;
        HalfRight = halfRight;
        HalfUp = halfUp;
        HalfForward = halfForward;
    }
}

/// <summary>A floor point and a yaw in degrees (Unity's: 0 faces +Z, 90 faces +X).</summary>
internal readonly struct BundyPortalPose
{
    internal readonly float X;
    internal readonly float Y;
    internal readonly float Z;
    internal readonly float YawDegrees;

    internal BundyPortalPose(float x, float y, float z, float yawDegrees)
    {
        X = x;
        Y = y;
        Z = z;
        YawDegrees = yawDegrees;
    }
}

/// <summary>
/// Where a Stranger portal ring may open, as pure numbers: the candidate table and the nine-cell search order,
/// the fit classifier, the body box, the wall rule and its geometry, the exit and landing order, and the accept
/// and target-deferral rules. The Unity side measures (NavMesh samples, paths, physics queries) and asks these
/// rules. No Unity and no Netcode types, so tests/BundyUnseenWarpRegression links this file directly.
/// </summary>
internal static class BundyPortalPlacementPolicy
{
    /// <summary>The snapped ring point lies at least this far from the target.</summary>
    internal const float RingDistanceMinMeters = 6f;

    /// <summary>The snapped ring point lies at most this far from the target.</summary>
    internal const float RingDistanceMaxMeters = 8f;

    /// <summary>A ring point lies at least this far from any other living player.</summary>
    internal const float MinOtherPlayerDistanceMeters = 3f;

    /// <summary>A floor candidate snaps to the NavMesh within this radius.</summary>
    internal const float NavSampleRadiusMeters = 1.5f;

    /// <summary>Largest height difference between a ring point and the target's floor.</summary>
    internal const float MaxFloorDeltaMeters = 1.5f;

    /// <summary>The walking path from "through" to the target is at most this many times the straight line.</summary>
    internal const float MaxPathDetourFactor = 2.5f;

    /// <summary>Ring height.</summary>
    internal const float RingHeightMeters = 3.8f;

    /// <summary>Free height a clean ring needs above its floor point.</summary>
    internal const float HeadroomMeters = 3.9f;

    /// <summary>His body's room to his left: the door saw's body room.</summary>
    internal const float BodyBoxLeftMeters = 1.0f;

    /// <summary>His body's room to his right.</summary>
    internal const float BodyBoxRightMeters = 0.7f;

    /// <summary>The body box starts this far above his floor.</summary>
    internal const float BodyBoxFloorClearMeters = 0.25f;

    /// <summary>The body box ends this far above his floor.</summary>
    internal const float BodyBoxTopMeters = 3.05f;

    /// <summary>Body box depth, half ahead of and half behind his centre.</summary>
    internal const float BodyBoxDepthMeters = 0.6f;

    /// <summary>How much of a clipped ring's top may sit in the ceiling.</summary>
    internal const float ClipMaxTopMeters = 0.7f;

    /// <summary>How much of each side of a clipped ring may sit in a wall.</summary>
    internal const float ClipMaxSideMeters = 0.3f;

    /// <summary>Width of a clipped ring's core that must stay clear: 2.4 - 2 x <see cref="ClipMaxSideMeters"/>.</summary>
    internal const float ClippedClearWidthMeters = 1.8f;

    /// <summary>Height of a clipped ring's core that must stay clear: <see cref="RingHeightMeters"/> - <see cref="ClipMaxTopMeters"/>.</summary>
    internal const float ClippedClearHeightMeters = 3.1f;

    /// <summary>Length of each wall-finding ray from the target: <see cref="RingDistanceMaxMeters"/> plus a margin.</summary>
    internal const float WallProbeMaxMeters = 8.2f;

    /// <summary>A wall's normal lies within this many degrees of horizontal, because the ring is always drawn upright.</summary>
    internal const float WallMaxTiltDegrees = 2f;

    /// <summary>A corner probe hits within this distance of the first hit's plane.</summary>
    internal const float WallFlatToleranceMeters = 0.08f;

    /// <summary>A corner probe's normal lies within this many degrees of the first hit's.</summary>
    internal const float WallFlatNormalDegrees = 10f;

    /// <summary>Width of the flat wall the corner probes prove.</summary>
    internal const float WallPatchWidthMeters = 1.8f;

    /// <summary>Height of the flat wall the corner probes prove, measured from the floor.</summary>
    internal const float WallPatchHeightMeters = 3.1f;

    /// <summary>From the wall to where he is revealed, along the wall's flattened normal.</summary>
    internal const float WallRevealOffsetMeters = 0.9f;

    /// <summary>Between the wall and the disc.</summary>
    internal const float WallRingOffsetMeters = 0.1f;

    /// <summary>Largest angle between the wall's normal and the line from the ring's centre to the target's eyes.</summary>
    internal const float WallMaxViewAngleDegrees = 70f;

    /// <summary>
    /// An exit or a fall-back landing may use a wall this near: <see cref="ExitLeadMeters"/> + <see cref="WallRevealOffsetMeters"/>.
    /// </summary>
    internal const float ExitWallReachMeters = 2.7f;

    /// <summary>From where he stands to the exit ring.</summary>
    internal const float ExitLeadMeters = 1.8f;

    /// <summary>The nearest NavMesh point lies within this distance of a wall reveal point sideways.</summary>
    internal const float WallRevealNavSideMeters = 0.05f;

    /// <summary>The nearest NavMesh point lies within this distance of a wall reveal point in height.</summary>
    internal const float WallRevealNavHeightMeters = 0.3f;

    /// <summary>Seconds after a ship-teleporter beam on the target during which placement waits.</summary>
    internal const float TeleportBeamHoldSeconds = 2f;

    private static readonly float[] Distances = { 7f, 8f, 6f };
    private static readonly float[] FrontBearings = { 0f, 15f, -15f, 30f, -30f };
    private static readonly float[] SideBearings = { 60f, -60f, 90f, -90f };
    private static readonly float[] BehindBearings = { 135f, -135f, 180f };
    private static readonly float[] RingWidths = { 3.8f, 3.0f, 2.4f };
    // An exit ring: straight ahead of him, then at 45-degree steps around him, nearest the front first.
    private static readonly float[] AroundBearings = { 0f, 45f, -45f, 90f, -90f, 135f, -135f, 180f };

    // A wall disc stands this far from the floor point he is revealed at or vanishes from.
    private const float WallDiscFromPoseMeters = WallRevealOffsetMeters - WallRingOffsetMeters;
    private const double DegreesToRadians = Math.PI / 180.0;

    /// <summary>Candidate distances from the target, in search order.</summary>
    internal static ReadOnlySpan<float> CandidateDistancesMeters => Distances;

    /// <summary>The front fan's bearings, in search order.</summary>
    internal static ReadOnlySpan<float> FrontBearingsDegrees => FrontBearings;

    /// <summary>The side bearings, in search order.</summary>
    internal static ReadOnlySpan<float> SideBearingsDegrees => SideBearings;

    /// <summary>The bearings behind the target, in search order.</summary>
    internal static ReadOnlySpan<float> BehindBearingsDegrees => BehindBearings;

    /// <summary>Clean ring widths, widest first; the last is the clipped and buried ring's width.</summary>
    internal static ReadOnlySpan<float> RingWidthTiersMeters => RingWidths;

    /// <summary>
    /// The victim search: 36 floor candidates in two passes and 12 wall rays. The bearing group is the outer loop and
    /// the fit the inner: front clean, clipped, wall; side clean, clipped, wall; behind clean, clipped, wall. Inside a
    /// floor cell the candidates run bearing first, then distance.
    /// </summary>
    internal static int SearchStepCount =>
        (2 * Distances.Length + 1) * (FrontBearings.Length + SideBearings.Length + BehindBearings.Length);

    /// <summary>The victim search's step at <paramref name="index"/>, 0 to <see cref="SearchStepCount"/> - 1.</summary>
    internal static BundyPortalStep SearchStep(int index)
    {
        int spotBase = 0;
        for (var group = BundyPortalBearingGroup.Front; group <= BundyPortalBearingGroup.Behind; group++)
        {
            float[] bearings = GroupBearings(group);
            int floorSteps = bearings.Length * Distances.Length;
            if (index < 2 * floorSteps)
            {
                int spot = index % floorSteps;
                return new BundyPortalStep(
                    group,
                    index < floorSteps ? BundyPortalFit.Clean : BundyPortalFit.Clipped,
                    bearings[spot / Distances.Length],
                    Distances[spot % Distances.Length],
                    spotBase + spot);
            }

            index -= 2 * floorSteps;
            if (index < bearings.Length)
                return new BundyPortalStep(group, BundyPortalFit.Wall, bearings[index], WallProbeMaxMeters, -1);

            index -= bearings.Length;
            spotBase += floorSteps;
        }

        throw new ArgumentOutOfRangeException(nameof(index));
    }

    /// <summary>
    /// The exit ring's order, or a fall-back landing's. No line of sight and no distance band. An exit: a clean ring
    /// <see cref="ExitLeadMeters"/> ahead of him and at 45-degree steps around him, a clipped ring at the same eight
    /// spots, a wall within <see cref="ExitWallReachMeters"/> in the same eight directions, then the buried ring where
    /// he stands. A landing: a clean ring at the landing, a clipped ring there, a wall within
    /// <see cref="ExitWallReachMeters"/> in the eight directions, then the buried ring where he lands.
    /// </summary>
    internal static int FallbackStepCount(BundyPortalEnd end) => 2 * FallbackFloorSpots(end) + AroundBearings.Length + 1;

    /// <summary>The fall-back order's step at <paramref name="index"/>, 0 to <see cref="FallbackStepCount"/> - 1.</summary>
    internal static BundyPortalStep FallbackStep(BundyPortalEnd end, int index)
    {
        int floorSpots = FallbackFloorSpots(end);
        if (index < 2 * floorSpots)
        {
            int spot = index % floorSpots;
            return end == BundyPortalEnd.Exit
                ? new BundyPortalStep(BundyPortalBearingGroup.Around, FloorFit(index, floorSpots), AroundBearings[spot], ExitLeadMeters, spot)
                : new BundyPortalStep(BundyPortalBearingGroup.Around, FloorFit(index, floorSpots), 0f, 0f, spot);
        }

        index -= 2 * floorSpots;
        if (index < AroundBearings.Length)
            return new BundyPortalStep(BundyPortalBearingGroup.Around, BundyPortalFit.Wall, AroundBearings[index], ExitWallReachMeters, -1);

        if (index == AroundBearings.Length)
            return new BundyPortalStep(BundyPortalBearingGroup.Around, BundyPortalFit.Buried, 0f, 0f, -1);

        throw new ArgumentOutOfRangeException(nameof(index));
    }

    /// <summary>
    /// Whether he walks through the ring. A buried ring at an exit opens on him and he does not walk; at a landing he
    /// walks out only when the lane is clear. Every other fit already required a clear lane.
    /// </summary>
    internal static bool WalksThrough(BundyPortalEnd end, BundyPortalFit fit, bool laneClear) =>
        fit != BundyPortalFit.Buried || (end == BundyPortalEnd.Entrance && laneClear);

    /// <summary>
    /// A free-standing ring from the free height above the floor point and the free width centred on it. Clean: full
    /// headroom and the widest ring width that fits. Clipped: the core clear, at the narrowest width. Else none.
    /// </summary>
    internal static BundyPortalRingFit ClassifyFreeStanding(float freeHeightMeters, float freeWidthMeters)
    {
        if (freeHeightMeters >= HeadroomMeters)
        {
            foreach (float width in RingWidths)
            {
                if (freeWidthMeters >= width)
                    return new BundyPortalRingFit(BundyPortalFit.Clean, width);
            }
        }

        if (freeHeightMeters >= ClippedClearHeightMeters && freeWidthMeters >= ClippedClearWidthMeters)
            return new BundyPortalRingFit(BundyPortalFit.Clipped, RingWidths[RingWidths.Length - 1]);

        return new BundyPortalRingFit(BundyPortalFit.None, 0f);
    }

    /// <summary>
    /// His body box in his frame facing the walk direction: <see cref="BodyBoxLeftMeters"/> to his left,
    /// <see cref="BodyBoxRightMeters"/> to his right, from <see cref="BodyBoxFloorClearMeters"/> to
    /// <see cref="BodyBoxTopMeters"/> above his floor, <see cref="BodyBoxDepthMeters"/> deep around his centre.
    /// </summary>
    internal static BundyPortalBox BodyBox => new BundyPortalBox(
        (BodyBoxRightMeters - BodyBoxLeftMeters) * 0.5f,
        (BodyBoxFloorClearMeters + BodyBoxTopMeters) * 0.5f,
        0f,
        (BodyBoxLeftMeters + BodyBoxRightMeters) * 0.5f,
        (BodyBoxTopMeters - BodyBoxFloorClearMeters) * 0.5f,
        BodyBoxDepthMeters * 0.5f);

    /// <summary>A ring point, or a wall ring's foot, lies from <see cref="RingDistanceMinMeters"/> to <see cref="RingDistanceMaxMeters"/> from the target.</summary>
    internal static bool RingDistanceInBand(float distanceToTargetMeters) =>
        distanceToTargetMeters >= RingDistanceMinMeters && distanceToTargetMeters <= RingDistanceMaxMeters;

    /// <summary>A ring point, or a wall reveal point, lies within <see cref="MaxFloorDeltaMeters"/> above or below the target's floor.</summary>
    internal static bool FloorDeltaAccepted(float heightAboveTargetFloorMeters) =>
        Math.Abs(heightAboveTargetFloorMeters) <= MaxFloorDeltaMeters;

    /// <summary>The nearest other living player is at least <see cref="MinOtherPlayerDistanceMeters"/> away.</summary>
    internal static bool ClearOfOtherPlayers(float nearestOtherPlayerMeters) =>
        nearestOtherPlayerMeters >= MinOtherPlayerDistanceMeters;

    /// <summary>The path from "through" to the target is complete and at most <see cref="MaxPathDetourFactor"/> times the straight line.</summary>
    internal static bool PathAccepted(bool pathComplete, float pathMeters, float straightMeters) =>
        pathComplete && pathMeters <= MaxPathDetourFactor * straightMeters;

    /// <summary>The wall's normal lies within <see cref="WallMaxTiltDegrees"/> of horizontal.</summary>
    internal static bool WallUpright(float normalTiltDegrees) => Math.Abs(normalTiltDegrees) <= WallMaxTiltDegrees;

    /// <summary>A corner probe hit within <see cref="WallFlatToleranceMeters"/> of the plane, its normal within <see cref="WallFlatNormalDegrees"/>.</summary>
    internal static bool WallCornerFlat(float offPlaneMeters, float normalOffDegrees) =>
        Math.Abs(offPlaneMeters) <= WallFlatToleranceMeters && Math.Abs(normalOffDegrees) <= WallFlatNormalDegrees;

    /// <summary>The disc is not seen edge-on: its normal is within <see cref="WallMaxViewAngleDegrees"/> of the line to the target's eyes.</summary>
    internal static bool WallInView(float viewAngleDegrees) => viewAngleDegrees <= WallMaxViewAngleDegrees;

    /// <summary>An exit or a fall-back landing may use a wall no farther than <see cref="ExitWallReachMeters"/>.</summary>
    internal static bool WallWithinExitReach(float wallDistanceMeters) => wallDistanceMeters <= ExitWallReachMeters;

    /// <summary>
    /// A wall ring's snapshot pose from its foot (the floor point under the wall hit) and the wall's normal. The
    /// point is <see cref="WallRevealOffsetMeters"/> out along the flattened normal, at the foot's height. An entrance
    /// faces along the normal (he walks out into the room); an exit faces the wall (he walks into it). The caller has
    /// already refused a normal that is not upright.
    /// </summary>
    internal static BundyPortalPose WallRing(BundyPortalEnd end, float footX, float footY, float footZ, float normalX, float normalZ)
    {
        float length = (float)Math.Sqrt(normalX * normalX + normalZ * normalZ);
        float outX = normalX / length;
        float outZ = normalZ / length;
        float yaw = end == BundyPortalEnd.Entrance ? YawOf(outX, outZ) : YawOf(-outX, -outZ);
        return new BundyPortalPose(footX + outX * WallRevealOffsetMeters, footY, footZ + outZ * WallRevealOffsetMeters, yaw);
    }

    /// <summary>
    /// The disc's floor point and facing from a snapshot pose. A free-standing disc stands at the pose. A wall disc
    /// stands <see cref="WallRingOffsetMeters"/> off the wall, so 0.8 m from the pose: behind it, against the yaw, at an
    /// entrance; ahead of it, along the yaw, at an exit. An entrance disc faces along the yaw, an exit disc against it.
    /// The disc is always upright.
    /// </summary>
    internal static BundyPortalPose Disc(BundyPortalEnd end, bool onWall, BundyPortalPose pose)
    {
        float along = !onWall ? 0f : end == BundyPortalEnd.Entrance ? -WallDiscFromPoseMeters : WallDiscFromPoseMeters;
        double yaw = pose.YawDegrees * DegreesToRadians;
        return new BundyPortalPose(
            pose.X + along * (float)Math.Sin(yaw),
            pose.Y,
            pose.Z + along * (float)Math.Cos(yaw),
            end == BundyPortalEnd.Entrance ? pose.YawDegrees : pose.YawDegrees + 180f);
    }

    /// <summary>
    /// A wall reveal point is kept only when the nearest NavMesh point lies within <see cref="WallRevealNavSideMeters"/>
    /// of it sideways and <see cref="WallRevealNavHeightMeters"/> in height. Only the height is taken from the
    /// NavMesh: the point is never moved sideways. Refused, <paramref name="committed"/> is the reveal unchanged.
    /// </summary>
    internal static bool WallRevealOnNavMesh(BundyPortalPose reveal, float navX, float navY, float navZ, out BundyPortalPose committed)
    {
        float dx = navX - reveal.X;
        float dz = navZ - reveal.Z;
        bool accepted = dx * dx + dz * dz <= WallRevealNavSideMeters * WallRevealNavSideMeters &&
            Math.Abs(navY - reveal.Y) <= WallRevealNavHeightMeters;
        committed = accepted ? new BundyPortalPose(reveal.X, navY, reveal.Z, reveal.YawDegrees) : reveal;
        return accepted;
    }

    /// <summary>
    /// Whether a placement may run for this target now. A target that is dead or no longer controlled is reselected;
    /// any other hold, or a ship-teleporter beam within <see cref="TeleportBeamHoldSeconds"/>, defers the attempt.
    /// </summary>
    internal static BundyPortalTargetVerdict TargetVerdict(BundyPortalTargetHolds holds, float secondsSinceTeleportBeam)
    {
        if ((holds & BundyPortalTargetHolds.NotControlled) != 0)
            return BundyPortalTargetVerdict.Reselect;

        return holds != BundyPortalTargetHolds.None || secondsSinceTeleportBeam < TeleportBeamHoldSeconds
            ? BundyPortalTargetVerdict.Defer
            : BundyPortalTargetVerdict.Ready;
    }

    private static float[] GroupBearings(BundyPortalBearingGroup group) =>
        group == BundyPortalBearingGroup.Front ? FrontBearings
        : group == BundyPortalBearingGroup.Side ? SideBearings
        : BehindBearings;

    private static int FallbackFloorSpots(BundyPortalEnd end) => end == BundyPortalEnd.Exit ? AroundBearings.Length : 1;

    private static BundyPortalFit FloorFit(int index, int floorSpots) =>
        index < floorSpots ? BundyPortalFit.Clean : BundyPortalFit.Clipped;

    private static float YawOf(float x, float z) => (float)(Math.Atan2(x, z) / DegreesToRadians);
}
