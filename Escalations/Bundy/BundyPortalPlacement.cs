using System;
using System.Collections.Generic;
using System.Text;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// One ring a portal sequence commits: the snapshot's floor point and yaw for that end, the ring width, how the
/// ring holds the spot, and whether he walks through it.
/// </summary>
internal readonly struct BundyPortalRing
{
    internal readonly Vector3 Position;
    internal readonly float YawDegrees;
    internal readonly float WidthMeters;
    internal readonly BundyPortalFit Fit;
    internal readonly bool Walks;

    internal BundyPortalRing(Vector3 position, float yawDegrees, float widthMeters, BundyPortalFit fit, bool walks)
    {
        Position = position;
        YawDegrees = yawDegrees;
        WidthMeters = widthMeters;
        Fit = fit;
        Walks = walks;
    }

    /// <summary>The ring stands flat on a wall.</summary>
    internal bool OnWall => Fit == BundyPortalFit.Wall;
}

/// <summary>Where an entrance search near the victim stands.</summary>
internal enum BundyPortalSearchStatus : byte
{
    Pending = 0,
    Found = 1,
    Exhausted = 2,
}

/// <summary>
/// Where a portal ring opens. One instance per search owner (a Stranger, or the director's first entrance). The
/// victim search walks <see cref="BundyPortalPlacementPolicy.SearchStep"/> a frame budget at a time from the
/// target's pose captured at its first step: free-standing rings on the NavMesh in the distance band, then flat
/// walls, each with a clear walk out, a path to the target and a ring the target can see.
/// <see cref="ResolveFallback"/> places an exit ring around him or a landing's ring in one call, ending with the
/// narrowest ring buried where he stands or lands. Main thread only: the static scratch is never re-entered.
/// </summary>
internal sealed class BundyPortalPlacement
{
    /// <summary>Milliseconds a Transit search may use per frame.</summary>
    internal const float PlacementFrameBudgetMs = 1.0f;

    // A free-standing ring's box thickness, half each side of its plane.
    private const float RingBoxDepthMeters = 0.3f;
    // Wall-finding rays start this high above the reference floor.
    private const float WallProbeHeightMeters = 1.5f;
    // The lower corner probes' height above the wall's floor; the upper ones are at the patch height.
    private const float WallCornerLowMeters = 0.3f;
    // Corner rays start this far back along the first ray's direction, and reach this far past the wall's plane.
    private const float WallCornerStandoffMeters = 0.5f;
    private const float WallCornerPastPlaneMeters = 0.5f;
    // The floor ray under a wall hit starts this far off the wall and reaches this far below the floor band.
    private const float WallFootOffWallMeters = 0.05f;
    private const float WallFootMarginMeters = 0.1f;
    // A wall ring's sight line starts this far in front of the ring's centre.
    private const float WallSightLeadMeters = 0.3f;
    // No ring point or reveal point within this of a building entrance.
    private const float EntranceClearMeters = 2.0f;
    // Half thickness of the thin boxes the free-height and free-width casts sweep.
    private const float CastSlabMeters = 0.05f;
    // A target with no ground this far below its feet is in the air.
    private const float AirborneProbeMeters = 0.5f;
    // The target's eyes when the player has no eye transform.
    private const float FallbackEyeHeightMeters = 1.6f;
    // A walk shorter than this is no walk: no direction and no sweep.
    private const float MinWalkMeters = 0.05f;
    // Repeat "none" and "held" lines are folded into a count for this long.
    private const float QuietLogSeconds = 10f;

    private const string LogPrefix = "[Bundy] [BundyPortal] placement ";

    private enum Reject : byte
    {
        None = 0,
        Snap,
        Band,
        Floor,
        Players,
        Excluded,
        Lane,
        Body,
        Path,
        Fit,
        Sight,
        WallNone,
        WallExcluded,
        WallTilt,
        WallNoFloor,
        WallFlat,
        WallNavMesh,
        WallReach,
        NoRound,
        Count,
    }

    private static readonly string[] RejectNames =
    {
        "none", "snap", "band", "floor", "players", "excluded", "lane", "body", "path", "fit", "sight",
        "wall-none", "wall-excluded", "wall-tilt", "wall-nofloor", "wall-flat", "wall-navmesh", "wall-reach", "no-round",
    };

    // The quiet-folded line kinds: every "none" reason, and "held".
    private enum QuietLine : byte
    {
        None = 0,
        Exhausted,
        TargetNotControlled,
        VictimGone,
        TargetOffNavMesh,
        NoRound,
        Held,
    }

    private static readonly string[] QuietLineNames =
    {
        "none", "exhausted", "target-not-controlled", "victim-gone", "target-off-navmesh", "no-round", "held",
    };

    // Bearing group (front, side, behind) by fit (clean, clipped, wall).
    private static readonly string[] CellNames =
    {
        "front-clean", "front-clipped", "front-wall",
        "side-clean", "side-clipped", "side-wall",
        "behind-clean", "behind-clipped", "behind-wall",
    };

    private enum SpotState : byte { Untested = 0, Rejected, Measured }

    // A floor spot's one measurement, shared by its clean and clipped steps.
    private struct SpotMeasure
    {
        internal SpotState State;
        internal Vector3 Point;
        internal float YawDegrees;
        internal BundyPortalRingFit Fit;
    }

    // One fall-back call's inputs.
    private readonly struct FallbackFrame
    {
        internal readonly BundyPortalEnd End;
        internal readonly Vector3 Point;
        internal readonly float YawDegrees;
        internal readonly Vector3 Forward;
        // The point snapped to the NavMesh, or the point itself when it does not snap.
        internal readonly Vector3 Origin;
        internal readonly bool Snapped;
        internal readonly NavMeshQueryFilter Filter;
        internal readonly int Mask;

        internal FallbackFrame(BundyPortalEnd end, Vector3 point, float yawDegrees, Vector3 origin, bool snapped, NavMeshQueryFilter filter, int mask)
        {
            End = end;
            Point = point;
            YawDegrees = yawDegrees;
            Forward = Quaternion.Euler(0f, yawDegrees, 0f) * Vector3.forward;
            Origin = origin;
            Snapped = snapped;
            Filter = filter;
            Mask = mask;
        }
    }

    private static readonly int SearchSpotCount =
        (BundyPortalPlacementPolicy.FrontBearingsDegrees.Length +
         BundyPortalPlacementPolicy.SideBearingsDegrees.Length +
         BundyPortalPlacementPolicy.BehindBearingsDegrees.Length) *
        BundyPortalPlacementPolicy.CandidateDistancesMeters.Length;

    // Static scratch, main thread only. The path is created on first use, never in an initializer: a Stranger
    // builds its placement in a MonoBehaviour field initializer, which can run off the main thread.
    private static readonly Collider[] s_overlaps = new Collider[32];
    private static readonly RaycastHit[] s_hits = new RaycastHit[32];
    private static readonly Vector3[] s_corners = new Vector3[64];
    private static NavMeshPath s_path;
    // Every fall-back floor spot index lies below its order's step count; the exit's order is the longer.
    private static readonly SpotMeasure[] s_fallbackSpots =
        new SpotMeasure[BundyPortalPlacementPolicy.FallbackStepCount(BundyPortalEnd.Exit)];
    private static readonly int[] s_fallbackRejects = new int[(int)Reject.Count];
    // When each player (by instance id) was last seen in a ship-teleporter beam, kept across searches and owners.
    private static readonly Dictionary<int, float> s_beamSeenAt = new Dictionary<int, float>();

    // The search.
    private PlayerControllerB _victim;
    private NavMeshQueryFilter _filter;
    private bool _active;
    private BundyPortalSearchStatus _status;
    private BundyPortalRing _found;
    private int _step;
    private bool _poseCaptured;
    private float _holdUntil = float.NegativeInfinity;
    // The target's pose at the pass's first step: feet, feet on the NavMesh, flat facing, eyes.
    private Vector3 _target;
    private Vector3 _targetNav;
    private Vector3 _forward;
    private Vector3 _eye;
    private EntranceTeleport[] _entrances;
    private readonly SpotMeasure[] _spots = new SpotMeasure[SearchSpotCount];
    // The pass's diagnostics.
    private readonly int[] _rejects = new int[(int)Reject.Count];
    private int _cellsTried;
    private double _cpuMilliseconds;
    private int _calls;
    // The last quiet-folded line written, and how many have been folded since.
    private QuietLine _quietLine;
    private int _quietVictimId;
    private float _quietLineAt = float.NegativeInfinity;
    private int _quietSuppressed;

    private static float NarrowestWidthMeters
    {
        get
        {
            ReadOnlySpan<float> widths = BundyPortalPlacementPolicy.RingWidthTiersMeters;
            return widths[widths.Length - 1];
        }
    }

    /// <summary>
    /// The exit order around him (end Exit, point = where he stands, yaw = his facing) or a landing's order (end
    /// Entrance, point = the landing, yaw = the direction he would walk out), in
    /// <see cref="BundyPortalPlacementPolicy.FallbackStep"/> order. <paramref name="agentTypeId"/> is the Stranger
    /// agent's NavMesh agent type for path and sample queries.
    /// </summary>
    internal static BundyPortalRing ResolveFallback(BundyPortalEnd end, Vector3 point, float yawDegrees, int agentTypeId)
    {
        int count = BundyPortalPlacementPolicy.FallbackStepCount(end);
        int last = count - 1;
        Array.Clear(s_fallbackRejects, 0, s_fallbackRejects.Length);
        StartOfRound round = StartOfRound.Instance;
        if (round == null)
        {
            s_fallbackRejects[(int)Reject.NoRound]++;
            BundyPortalRing buried = Buried(end, point, yawDegrees);
            LogFallback(end, last, count, BundyPortalPlacementPolicy.FallbackStep(end, last).BearingDegrees, buried);
            return buried;
        }

        NavMeshQueryFilter filter = QueryFilter(agentTypeId);
        bool snapped = NavMesh.SamplePosition(point, out NavMeshHit snap, BundyPortalPlacementPolicy.NavSampleRadiusMeters, filter);
        var frame = new FallbackFrame(end, point, yawDegrees, snapped ? snap.position : point, snapped, filter, round.collidersAndRoomMaskAndDefault);
        Array.Clear(s_fallbackSpots, 0, s_fallbackSpots.Length);
        for (int i = 0; i < last; i++)
        {
            BundyPortalStep step = BundyPortalPlacementPolicy.FallbackStep(end, i);
            BundyPortalRing ring;
            bool accepted = step.FloorSpot >= 0
                ? TryFallbackFloor(frame, step, out ring)
                : TryFallbackWall(frame, step, round, out ring);
            if (accepted)
            {
                LogFallback(end, i, count, step.BearingDegrees, ring);
                return ring;
            }
        }

        // The order's last step: the buried ring, which always holds.
        BundyPortalRing fallback = FallbackBuried(frame);
        LogFallback(end, last, count, BundyPortalPlacementPolicy.FallbackStep(end, last).BearingDegrees, fallback);
        return fallback;
    }

    /// <summary>
    /// The chain's last step: the narrowest ring at the point, buried in whatever geometry is there. He walks only
    /// when <see cref="BundyPortalPlacementPolicy.WalksThrough"/> allows it with no lane proven clear (none is
    /// tested here).
    /// </summary>
    internal static BundyPortalRing Buried(BundyPortalEnd end, Vector3 point, float yawDegrees)
    {
        ReadOnlySpan<float> widths = BundyPortalPlacementPolicy.RingWidthTiersMeters;
        return new BundyPortalRing(point, yawDegrees, widths[widths.Length - 1], BundyPortalFit.Buried,
            BundyPortalPlacementPolicy.WalksThrough(end, BundyPortalFit.Buried, laneClear: false));
    }

    /// <summary>
    /// Starts a search for an entrance in front of the victim, in <see cref="BundyPortalPlacementPolicy.SearchStep"/>
    /// order. Replaces any search in progress.
    /// </summary>
    internal void Begin(PlayerControllerB victim, int agentTypeId)
    {
        _victim = victim;
        _filter = QueryFilter(agentTypeId);
        _active = true;
        _status = BundyPortalSearchStatus.Pending;
        _found = default;
        _step = 0;
        _poseCaptured = false;
        _holdUntil = float.NegativeInfinity;
        Array.Clear(_rejects, 0, _rejects.Length);
        _cellsTried = 0;
        _cpuMilliseconds = 0d;
        _calls = 0;
        Array.Clear(_spots, 0, _spots.Length);
    }

    /// <summary>
    /// Runs the search for at most <paramref name="budgetMs"/>. Pending: call again (a target hold also answers
    /// Pending). Found: <paramref name="ring"/> is the entrance. Exhausted: no spot near the victim now.
    /// </summary>
    internal BundyPortalSearchStatus Advance(float budgetMs, out BundyPortalRing ring)
    {
        ring = default;
        if (!_active || _status == BundyPortalSearchStatus.Exhausted)
            return BundyPortalSearchStatus.Exhausted;
        if (_status == BundyPortalSearchStatus.Found)
        {
            ring = _found;
            return BundyPortalSearchStatus.Found;
        }

        if (_victim == null)
            return FinishExhausted(QuietLine.VictimGone);

        StartOfRound round = StartOfRound.Instance;
        if (round == null)
            return FinishExhausted(QuietLine.NoRound);

        if (Time.time < _holdUntil)
            return BundyPortalSearchStatus.Pending;

        long start = Stopwatch.GetTimestamp();
        _calls++;
        BundyPortalTargetHolds holds = TargetHolds(round, out float secondsSinceBeam);
        switch (BundyPortalPlacementPolicy.TargetVerdict(holds, secondsSinceBeam))
        {
            case BundyPortalTargetVerdict.Reselect:
                AddCpu(start);
                return FinishExhausted(QuietLine.TargetNotControlled);
            case BundyPortalTargetVerdict.Defer:
                _holdUntil = Time.time + BundyPortalPolicy.PlacementRetrySeconds;
                _step = 0;
                _poseCaptured = false;
                AddCpu(start);
                LogHeld(holds, secondsSinceBeam);
                return BundyPortalSearchStatus.Pending;
        }

        if (!_poseCaptured && !CapturePose())
        {
            AddCpu(start);
            return FinishExhausted(QuietLine.TargetOffNavMesh);
        }

        int total = BundyPortalPlacementPolicy.SearchStepCount;
        while (true)
        {
            BundyPortalStep step = BundyPortalPlacementPolicy.SearchStep(_step);
            _cellsTried |= 1 << CellIndex(step);
            bool accepted = step.FloorSpot >= 0
                ? EvaluateFloorStep(step, round, out ring)
                : EvaluateWallStep(step, round, out ring);
            if (accepted)
            {
                AddCpu(start);
                _status = BundyPortalSearchStatus.Found;
                _found = ring;
                LogFound(step, ring);
                return BundyPortalSearchStatus.Found;
            }

            _step++;
            if (_step >= total)
            {
                AddCpu(start);
                return FinishExhausted(QuietLine.Exhausted);
            }

            if (ElapsedMilliseconds(start) >= budgetMs)
            {
                AddCpu(start);
                return BundyPortalSearchStatus.Pending;
            }
        }
    }

    /// <summary>Drops the search in progress.</summary>
    internal void Cancel()
    {
        _active = false;
        _victim = null;
        _found = default;
        _entrances = null;
    }

    /// <summary>
    /// Server, every frame the Stranger's escalation runs: notes each player standing in a ship-teleporter beam, so a
    /// search that starts after the beam has ended still waits out <see cref="BundyPortalPlacementPolicy.TeleportBeamHoldSeconds"/>.
    /// </summary>
    internal static void NoteTeleporterBeams(PlayerControllerB[] players)
    {
        if (players == null)
            return;

        for (int i = 0; i < players.Length; i++)
        {
            PlayerControllerB player = players[i];
            if (player != null && player.shipTeleporterId > 0)
                s_beamSeenAt[player.GetInstanceID()] = Time.time;
        }
    }

    // ---- The victim search ----------------------------------------------------------------------------------

    private BundyPortalSearchStatus FinishExhausted(QuietLine reason)
    {
        _status = BundyPortalSearchStatus.Exhausted;
        LogNone(reason);
        return BundyPortalSearchStatus.Exhausted;
    }

    // The holds from the victim's vanilla state, and the seconds since the victim was last seen in a teleporter beam.
    private BundyPortalTargetHolds TargetHolds(StartOfRound round, out float secondsSinceBeam)
    {
        PlayerControllerB victim = _victim;
        secondsSinceBeam = float.PositiveInfinity;
        if (!victim.isPlayerControlled || victim.isPlayerDead)
            return BundyPortalTargetHolds.NotControlled;

        BundyPortalTargetHolds holds = BundyPortalTargetHolds.None;
        // isInElevator is the ship, not the mineshaft.
        if (victim.isInHangarShipRoom || victim.isInElevator)
            holds |= BundyPortalTargetHolds.AtShip;
        if (victim.isClimbingLadder)
            holds |= BundyPortalTargetHolds.OnLadder;
        if (victim.inVehicleAnimation ||
            (victim.physicsParent != null && victim.physicsParent.GetComponentInParent<VehicleController>() != null))
            holds |= BundyPortalTargetHolds.InVehicle;
        if (victim.inSpecialInteractAnimation)
            holds |= BundyPortalTargetHolds.SpecialAnimation;

        // The falling flags are owner-only (true only for the host's own player); the ground probe covers everyone.
        Vector3 feet = victim.transform.position;
        if (victim.isFallingFromJump || victim.isFallingNoJump ||
            !Physics.Raycast(feet, Vector3.down, AirborneProbeMeters, round.allPlayersCollideWithMask, QueryTriggerInteraction.Ignore))
            holds |= BundyPortalTargetHolds.Airborne;

        RoundManager manager = RoundManager.Instance;
        MineshaftElevatorController elevator = manager != null ? manager.currentMineshaftElevator : null;
        if (elevator != null && !elevator.elevatorFinishedMoving &&
            elevator.elevatorBounds != null && elevator.elevatorBounds.bounds.Contains(feet))
            holds |= BundyPortalTargetHolds.InElevator;

        int victimId = victim.GetInstanceID();
        if (victim.shipTeleporterId > 0)
            s_beamSeenAt[victimId] = Time.time;
        secondsSinceBeam = s_beamSeenAt.TryGetValue(victimId, out float seenAt) ? Time.time - seenAt : float.PositiveInfinity;
        return holds;
    }

    private bool CapturePose()
    {
        Transform body = _victim.transform;
        _target = body.position;
        Vector3 forward = Flat(body.forward);
        _forward = forward.sqrMagnitude > 0.0001f ? forward.normalized : Vector3.forward;
        _eye = _victim.playerEye != null ? _victim.playerEye.position : _target + Vector3.up * FallbackEyeHeightMeters;
        if (!NavMesh.SamplePosition(_target, out NavMeshHit hit, BundyPortalPlacementPolicy.NavSampleRadiusMeters, _filter))
            return false;

        _targetNav = hit.position;
        _entrances = Y4NGZCore.Moons.RoundEntranceCache.GetOrScan();
        Array.Clear(_spots, 0, _spots.Length);
        Array.Clear(_rejects, 0, _rejects.Length);
        _cellsTried = 0;
        _poseCaptured = true;
        return true;
    }

    private bool EvaluateFloorStep(BundyPortalStep step, StartOfRound round, out BundyPortalRing ring)
    {
        ring = default;
        ref SpotMeasure spot = ref _spots[step.FloorSpot];
        if (spot.State == SpotState.Untested)
            MeasureVictimSpot(step, round, ref spot);
        if (spot.State != SpotState.Measured)
            return false;

        if (!FitsStep(step.Fit, spot.Fit, out float width))
            return CountReject(_rejects, Reject.Fit);

        float sightHeight = step.Fit == BundyPortalFit.Clean
            ? BundyPortalPlacementPolicy.RingHeightMeters * 0.5f
            : BundyPortalPlacementPolicy.ClippedClearHeightMeters * 0.5f;
        if (!Clear(spot.Point + Vector3.up * sightHeight, _eye, round.collidersRoomDefaultAndFoliage))
            return CountReject(_rejects, Reject.Sight);

        ring = new BundyPortalRing(spot.Point, spot.YawDegrees, width, step.Fit,
            BundyPortalPlacementPolicy.WalksThrough(BundyPortalEnd.Entrance, step.Fit, laneClear: true));
        return true;
    }

    // A floor spot's first evaluation, cheapest check first. A rejected spot counts its reason once.
    private void MeasureVictimSpot(BundyPortalStep step, StartOfRound round, ref SpotMeasure spot)
    {
        spot.State = SpotState.Rejected;
        Vector3 candidate = _target + Bearing(_forward, step.BearingDegrees) * step.DistanceMeters;
        if (!NavMesh.SamplePosition(candidate, out NavMeshHit hit, BundyPortalPlacementPolicy.NavSampleRadiusMeters, _filter))
        {
            CountReject(_rejects, Reject.Snap);
            return;
        }

        Vector3 point = hit.position;
        Reject reject = !BundyPortalPlacementPolicy.RingDistanceInBand(Planar(point, _target)) ? Reject.Band
            : !BundyPortalPlacementPolicy.FloorDeltaAccepted(point.y - _target.y) ? Reject.Floor
            : !BundyPortalPlacementPolicy.ClearOfOtherPlayers(NearestOtherPlayer(point, round)) ? Reject.Players
            // A NavMesh sample never returns a point on an off-mesh link, and the lane's NavMesh raycast stays on the surface.
            : InExcludedPlace(point, round) ? Reject.Excluded
            : Reject.None;
        if (reject != Reject.None)
        {
            CountReject(_rejects, reject);
            return;
        }

        // The ring faces the target: he walks toward them.
        Vector3 forward = Flat(_target - point).normalized;
        int mask = round.collidersAndRoomMaskAndDefault;
        reject = LaneCheck(point, forward, BundyPortalPolicy.StepMeters, _filter, mask, out Vector3 through);
        if (reject == Reject.None && !BodyClear(point, forward, mask))
            reject = Reject.Body;
        if (reject == Reject.None && !PathAccepted(through))
            reject = Reject.Path;
        if (reject != Reject.None)
        {
            CountReject(_rejects, reject);
            return;
        }

        spot.State = SpotState.Measured;
        spot.Point = point;
        spot.YawDegrees = YawOf(forward);
        spot.Fit = MeasureFreeStanding(point, forward, mask);
    }

    private bool EvaluateWallStep(BundyPortalStep step, StartOfRound round, out BundyPortalRing ring)
    {
        ring = default;
        int mask = round.collidersAndRoomMaskAndDefault;
        Vector3 direction = Bearing(_forward, step.BearingDegrees);
        Reject reject = FindWall(_target + Vector3.up * WallProbeHeightMeters, direction, step.DistanceMeters, round,
            out RaycastHit wall, out Vector3 normalFlat, out Vector3 foot);
        if (reject == Reject.None && !BundyPortalPlacementPolicy.RingDistanceInBand(Planar(foot, _target)))
            reject = Reject.Band;
        BundyPortalPose pose = default;
        if (reject == Reject.None)
            reject = PoseOnWall(BundyPortalEnd.Entrance, wall, direction, foot, mask, _filter, out pose);
        if (reject != Reject.None)
            return CountReject(_rejects, reject);

        var reveal = new Vector3(pose.X, pose.Y, pose.Z);
        reject = !BundyPortalPlacementPolicy.FloorDeltaAccepted(reveal.y - _target.y) ? Reject.Floor
            : !BundyPortalPlacementPolicy.ClearOfOtherPlayers(NearestOtherPlayer(reveal, round)) ? Reject.Players
            : InExcludedPlace(reveal, round) ? Reject.Excluded
            : Reject.None;
        Vector3 through = default;
        if (reject == Reject.None)
            reject = LaneCheck(reveal, normalFlat, BundyPortalPolicy.StepMeters, _filter, mask, out through);
        if (reject == Reject.None && !BodyClear(reveal, normalFlat, mask))
            reject = Reject.Body;
        if (reject == Reject.None && !PathAccepted(through))
            reject = Reject.Path;
        if (reject != Reject.None)
            return CountReject(_rejects, reject);

        BundyPortalPose disc = BundyPortalPlacementPolicy.Disc(BundyPortalEnd.Entrance, onWall: true, pose);
        var centre = new Vector3(disc.X, disc.Y + BundyPortalPlacementPolicy.RingHeightMeters * 0.5f, disc.Z);
        if (!BundyPortalPlacementPolicy.WallInView(Vector3.Angle(wall.normal, _eye - centre)) ||
            !Clear(centre + normalFlat * WallSightLeadMeters, _eye, round.collidersRoomDefaultAndFoliage))
            return CountReject(_rejects, Reject.Sight);

        ring = new BundyPortalRing(reveal, pose.YawDegrees, NarrowestWidthMeters, BundyPortalFit.Wall,
            BundyPortalPlacementPolicy.WalksThrough(BundyPortalEnd.Entrance, BundyPortalFit.Wall, laneClear: true));
        return true;
    }

    private float NearestOtherPlayer(Vector3 point, StartOfRound round)
    {
        float nearest = float.PositiveInfinity;
        PlayerControllerB[] players = round.allPlayerScripts;
        if (players == null)
            return nearest;

        for (int i = 0; i < players.Length; i++)
        {
            PlayerControllerB player = players[i];
            if (player == null || ReferenceEquals(player, _victim) || !player.isPlayerControlled || player.isPlayerDead)
                continue;

            nearest = Mathf.Min(nearest, Vector3.Distance(point, player.transform.position));
        }

        return nearest;
    }

    // Inside the ship, or within EntranceClearMeters of a building entrance (its door or its far point).
    private bool InExcludedPlace(Vector3 point, StartOfRound round)
    {
        if (round.shipBounds != null && round.shipBounds.bounds.Contains(point))
            return true;

        EntranceTeleport[] entrances = _entrances;
        if (entrances == null)
            return false;

        const float clearSquared = EntranceClearMeters * EntranceClearMeters;
        for (int i = 0; i < entrances.Length; i++)
        {
            EntranceTeleport entrance = entrances[i];
            if (entrance == null)
                continue;
            if ((entrance.transform.position - point).sqrMagnitude <= clearSquared)
                return true;
            if (entrance.entrancePoint != null && (entrance.entrancePoint.position - point).sqrMagnitude <= clearSquared)
                return true;
        }

        return false;
    }

    // A complete path from "through" to the target within the detour factor. A full corner buffer counts as refused.
    private bool PathAccepted(Vector3 through)
    {
        NavMeshPath path = s_path ??= new NavMeshPath();
        if (!NavMesh.CalculatePath(through, _targetNav, _filter, path) || path.status != NavMeshPathStatus.PathComplete)
            return false;

        int corners = path.GetCornersNonAlloc(s_corners);
        if (corners >= s_corners.Length)
            return false;

        float length = 0f;
        for (int i = 1; i < corners; i++)
            length += Vector3.Distance(s_corners[i - 1], s_corners[i]);
        return BundyPortalPlacementPolicy.PathAccepted(true, length, Vector3.Distance(through, _targetNav));
    }

    private void AddCpu(long start) => _cpuMilliseconds += ElapsedMilliseconds(start);

    // ---- The fall-back order --------------------------------------------------------------------------------

    private static bool TryFallbackFloor(in FallbackFrame frame, BundyPortalStep step, out BundyPortalRing ring)
    {
        ring = default;
        ref SpotMeasure spot = ref s_fallbackSpots[step.FloorSpot];
        if (spot.State == SpotState.Untested)
            MeasureFallbackSpot(frame, step, ref spot);
        if (spot.State != SpotState.Measured)
            return false;

        if (!FitsStep(step.Fit, spot.Fit, out float width))
            return CountReject(s_fallbackRejects, Reject.Fit);

        ring = new BundyPortalRing(spot.Point, spot.YawDegrees, width, step.Fit,
            BundyPortalPlacementPolicy.WalksThrough(frame.End, step.Fit, laneClear: true));
        return true;
    }

    // An exit spot: ExitLeadMeters from where he stands, with his walk to it clear. A landing spot: the landing,
    // with his walk out clear.
    private static void MeasureFallbackSpot(in FallbackFrame frame, BundyPortalStep step, ref SpotMeasure spot)
    {
        spot.State = SpotState.Rejected;
        Vector3 point;
        Vector3 forward;
        float yaw;
        Reject reject;
        if (frame.End == BundyPortalEnd.Exit)
        {
            Vector3 candidate = frame.Origin + Bearing(frame.Forward, step.BearingDegrees) * step.DistanceMeters;
            if (!NavMesh.SamplePosition(candidate, out NavMeshHit hit, BundyPortalPlacementPolicy.NavSampleRadiusMeters, frame.Filter))
            {
                CountReject(s_fallbackRejects, Reject.Snap);
                return;
            }

            point = hit.position;
            Vector3 walk = Flat(point - frame.Origin);
            float walkMeters = walk.magnitude;
            if (walkMeters < MinWalkMeters)
            {
                CountReject(s_fallbackRejects, Reject.Snap);
                return;
            }

            forward = walk / walkMeters;
            yaw = YawOf(forward);
            reject = NavMesh.Raycast(frame.Origin, point, out _, frame.Filter) ? Reject.Lane
                : !WalkClear(frame.Point, point, Quaternion.LookRotation(forward, Vector3.up), frame.Mask) ? Reject.Body
                : Reject.None;
        }
        else
        {
            if (!frame.Snapped)
            {
                CountReject(s_fallbackRejects, Reject.Snap);
                return;
            }

            point = frame.Origin;
            forward = frame.Forward;
            yaw = frame.YawDegrees;
            reject = LaneCheck(point, forward, BundyPortalPolicy.StepMeters, frame.Filter, frame.Mask, out _);
        }

        if (reject == Reject.None && !BodyClear(point, forward, frame.Mask))
            reject = Reject.Body;
        if (reject != Reject.None)
        {
            CountReject(s_fallbackRejects, reject);
            return;
        }

        spot.State = SpotState.Measured;
        spot.Point = point;
        spot.YawDegrees = yaw;
        spot.Fit = MeasureFreeStanding(point, forward, frame.Mask);
    }

    // A wall within ExitWallReachMeters of the reference point. An exit: he walks from the reference point to the
    // vanish point facing the wall. A landing: he walks out of the wall.
    private static bool TryFallbackWall(in FallbackFrame frame, BundyPortalStep step, StartOfRound round, out BundyPortalRing ring)
    {
        ring = default;
        Vector3 direction = Bearing(frame.Forward, step.BearingDegrees);
        Reject reject = FindWall(frame.Origin + Vector3.up * WallProbeHeightMeters, direction, step.DistanceMeters, round,
            out RaycastHit wall, out Vector3 normalFlat, out Vector3 foot);
        if (reject == Reject.None && !BundyPortalPlacementPolicy.WallWithinExitReach(Planar(foot, frame.Origin)))
            reject = Reject.WallReach;
        BundyPortalPose pose = default;
        if (reject == Reject.None)
            reject = PoseOnWall(frame.End, wall, direction, foot, frame.Mask, frame.Filter, out pose);
        if (reject != Reject.None)
            return CountReject(s_fallbackRejects, reject);

        var reveal = new Vector3(pose.X, pose.Y, pose.Z);
        if (frame.End == BundyPortalEnd.Exit)
        {
            if (NavMesh.Raycast(frame.Origin, reveal, out _, frame.Filter))
                reject = Reject.Lane;
            else if (!WalkClear(frame.Point, reveal, Quaternion.Euler(0f, pose.YawDegrees, 0f), frame.Mask) ||
                     !BodyClear(reveal, -normalFlat, frame.Mask))
                reject = Reject.Body;
        }
        else
        {
            reject = LaneCheck(reveal, normalFlat, BundyPortalPolicy.StepMeters, frame.Filter, frame.Mask, out _);
            if (reject == Reject.None && !BodyClear(reveal, normalFlat, frame.Mask))
                reject = Reject.Body;
        }

        if (reject != Reject.None)
            return CountReject(s_fallbackRejects, reject);

        ring = new BundyPortalRing(reveal, pose.YawDegrees, NarrowestWidthMeters, BundyPortalFit.Wall,
            BundyPortalPlacementPolicy.WalksThrough(frame.End, BundyPortalFit.Wall, laneClear: true));
        return true;
    }

    // An exit's buried ring is Buried itself: he does not walk. A landing's walks out only when its lane is clear, the
    // same lane test as every other entrance.
    private static BundyPortalRing FallbackBuried(in FallbackFrame frame)
    {
        if (frame.End == BundyPortalEnd.Exit)
            return Buried(BundyPortalEnd.Exit, frame.Point, frame.YawDegrees);

        bool laneClear = LaneCheck(frame.Point, frame.Forward, BundyPortalPolicy.StepMeters, frame.Filter, frame.Mask, out _) == Reject.None;
        return new BundyPortalRing(frame.Point, frame.YawDegrees, NarrowestWidthMeters, BundyPortalFit.Buried,
            BundyPortalPlacementPolicy.WalksThrough(BundyPortalEnd.Entrance, BundyPortalFit.Buried, laneClear));
    }

    // ---- Shared geometry ------------------------------------------------------------------------------------

    private static NavMeshQueryFilter QueryFilter(int agentTypeId) =>
        new NavMeshQueryFilter { agentTypeID = agentTypeId, areaMask = NavMesh.AllAreas };

    // A clean step takes a clean fit at its width; a clipped step any fit at the narrowest width.
    private static bool FitsStep(BundyPortalFit stepFit, BundyPortalRingFit fit, out float width)
    {
        if (stepFit == BundyPortalFit.Clean)
        {
            width = fit.WidthMeters;
            return fit.Fit == BundyPortalFit.Clean;
        }

        width = NarrowestWidthMeters;
        return fit.Fit == BundyPortalFit.Clean || fit.Fit == BundyPortalFit.Clipped;
    }

    // The walk from the floor point along forward: Lane when the NavMesh is obstructed, Body when his body box swept
    // horizontally along it hits something kept, else None. through is where the walk ends on the NavMesh surface.
    private static Reject LaneCheck(Vector3 floor, Vector3 forward, float meters, NavMeshQueryFilter filter, int mask, out Vector3 through)
    {
        if (NavMesh.Raycast(floor, floor + forward * meters, out NavMeshHit hit, filter))
        {
            through = floor;
            return Reject.Lane;
        }

        through = hit.position;
        return SweepClear(floor, Quaternion.LookRotation(forward, Vector3.up), forward, meters, mask)
            ? Reject.None
            : Reject.Body;
    }

    // His body box at the floor point, facing forward, overlaps nothing that is kept.
    private static bool BodyClear(Vector3 floor, Vector3 forward, int mask)
    {
        Quaternion facing = Quaternion.LookRotation(forward, Vector3.up);
        BodyBoxAt(floor, facing, out Vector3 centre, out Vector3 halfExtents);
        int count = Physics.OverlapBoxNonAlloc(centre, halfExtents, s_overlaps, facing, mask, QueryTriggerInteraction.Ignore);
        return !AnyKeptOverlap(count);
    }

    // His body box at the floor point, oriented by facing, swept along direction. What it overlaps where it starts
    // counts too.
    private static bool SweepClear(Vector3 floor, Quaternion facing, Vector3 direction, float meters, int mask)
    {
        BodyBoxAt(floor, facing, out Vector3 centre, out Vector3 halfExtents);
        int count = Physics.BoxCastNonAlloc(centre, halfExtents, direction, s_hits, facing, meters, mask, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < count; i++)
        {
            if (!IgnoredCollider(s_hits[i].collider))
                return false;
        }

        return true;
    }

    // The exit walk as Portal.cs moves him: a straight line from where he stands to the ring, facing the ring's yaw.
    private static bool WalkClear(Vector3 from, Vector3 to, Quaternion facing, int mask)
    {
        Vector3 walk = to - from;
        float meters = walk.magnitude;
        return meters < MinWalkMeters || SweepClear(from, facing, walk / meters, meters, mask);
    }

    private static void BodyBoxAt(Vector3 floor, Quaternion facing, out Vector3 centre, out Vector3 halfExtents)
    {
        BundyPortalBox box = BundyPortalPlacementPolicy.BodyBox;
        centre = floor + facing * new Vector3(box.CentreRight, box.CentreUp, box.CentreForward);
        halfExtents = new Vector3(box.HalfRight, box.HalfUp, box.HalfForward);
    }

    // A free-standing ring across forward: the clipped core must be clear; then the free height above the core and,
    // with full headroom, the free width either side of the centre.
    private static BundyPortalRingFit MeasureFreeStanding(Vector3 floor, Vector3 forward, int mask)
    {
        const float floorClear = BundyPortalPlacementPolicy.BodyBoxFloorClearMeters;
        const float coreWidth = BundyPortalPlacementPolicy.ClippedClearWidthMeters;
        const float coreHeight = BundyPortalPlacementPolicy.ClippedClearHeightMeters;
        const float headroom = BundyPortalPlacementPolicy.HeadroomMeters;
        const float ringHeight = BundyPortalPlacementPolicy.RingHeightMeters;
        const float halfDepth = RingBoxDepthMeters * 0.5f;
        Quaternion facing = Quaternion.LookRotation(forward, Vector3.up);

        int count = Physics.OverlapBoxNonAlloc(
            floor + Vector3.up * ((floorClear + coreHeight) * 0.5f),
            new Vector3(coreWidth * 0.5f, (coreHeight - floorClear) * 0.5f, halfDepth),
            s_overlaps, facing, mask, QueryTriggerInteraction.Ignore);
        if (AnyKeptOverlap(count))
            return BundyPortalPlacementPolicy.ClassifyFreeStanding(0f, 0f);

        // The slab's top face starts at the core's top, inside the box just proven clear.
        count = Physics.BoxCastNonAlloc(
            floor + Vector3.up * (coreHeight - CastSlabMeters),
            new Vector3(coreWidth * 0.5f, CastSlabMeters, halfDepth),
            Vector3.up, s_hits, facing, headroom - coreHeight, mask, QueryTriggerInteraction.Ignore);
        int nearest = NearestKeptHit(count);
        float height = nearest < 0 ? headroom : coreHeight + s_hits[nearest].distance;

        float width = coreWidth;
        if (height >= headroom)
        {
            // The start slab lies inside the core and the headroom proven clear, so no start overlap hides a hit.
            Vector3 centre = floor + Vector3.up * ((floorClear + ringHeight) * 0.5f);
            var halfExtents = new Vector3(CastSlabMeters, (ringHeight - floorClear) * 0.5f, halfDepth);
            float reach = BundyPortalPlacementPolicy.RingWidthTiersMeters[0] * 0.5f - CastSlabMeters;
            Vector3 right = facing * Vector3.right;
            width = 2f * Mathf.Min(
                SideFree(centre, halfExtents, right, facing, reach, mask),
                SideFree(centre, halfExtents, -right, facing, reach, mask));
        }

        return BundyPortalPlacementPolicy.ClassifyFreeStanding(height, width);
    }

    private static float SideFree(Vector3 centre, Vector3 halfExtents, Vector3 direction, Quaternion facing, float reach, int mask)
    {
        int count = Physics.BoxCastNonAlloc(centre, halfExtents, direction, s_hits, facing, reach, mask, QueryTriggerInteraction.Ignore);
        int nearest = NearestKeptHit(count);
        return CastSlabMeters + (nearest < 0 ? reach : s_hits[nearest].distance);
    }

    // The wall along direction from origin: a kept hit that is a wall, upright, with a floor under it. foot is the
    // hit point at that floor's height.
    private static Reject FindWall(
        Vector3 origin,
        Vector3 direction,
        float meters,
        StartOfRound round,
        out RaycastHit wall,
        out Vector3 normalFlat,
        out Vector3 foot)
    {
        wall = default;
        normalFlat = default;
        foot = default;
        int mask = round.collidersAndRoomMaskAndDefault;
        int nearest = NearestKeptHit(Physics.RaycastNonAlloc(origin, direction, s_hits, meters, mask, QueryTriggerInteraction.Ignore));
        if (nearest < 0)
            return Reject.WallNone;

        wall = s_hits[nearest];
        if (NotAWall(wall.collider, round))
            return Reject.WallExcluded;

        Vector3 normal = wall.normal;
        if (!BundyPortalPlacementPolicy.WallUpright(Mathf.Asin(Mathf.Abs(normal.y)) * Mathf.Rad2Deg))
            return Reject.WallTilt;

        normalFlat = Flat(normal).normalized;
        nearest = NearestKeptHit(Physics.RaycastNonAlloc(
            wall.point + normalFlat * WallFootOffWallMeters,
            Vector3.down,
            s_hits,
            WallProbeHeightMeters + BundyPortalPlacementPolicy.MaxFloorDeltaMeters + WallFootMarginMeters,
            mask,
            QueryTriggerInteraction.Ignore));
        if (nearest < 0)
            return Reject.WallNoFloor;

        foot = new Vector3(wall.point.x, s_hits[nearest].point.y, wall.point.z);
        return Reject.None;
    }

    // The wall is flat over the patch (four corner probes on the first hit's plane), and the reveal point in front
    // of it lies on the NavMesh. pose is the committed snapshot pose.
    private static Reject PoseOnWall(
        BundyPortalEnd end,
        in RaycastHit wall,
        Vector3 direction,
        Vector3 foot,
        int mask,
        NavMeshQueryFilter filter,
        out BundyPortalPose pose)
    {
        pose = default;
        Vector3 normal = wall.normal;
        Vector3 up = (Vector3.up - normal * Vector3.Dot(Vector3.up, normal)).normalized;
        Vector3 along = Vector3.Cross(normal, up).normalized;
        for (int corner = 0; corner < 4; corner++)
        {
            float side = (corner & 1) == 0 ? -1f : 1f;
            float height = corner < 2 ? WallCornerLowMeters : BundyPortalPlacementPolicy.WallPatchHeightMeters;
            Vector3 onPlane = wall.point +
                along * (side * BundyPortalPlacementPolicy.WallPatchWidthMeters * 0.5f) +
                up * ((foot.y + height - wall.point.y) / up.y);
            int nearest = NearestKeptHit(Physics.RaycastNonAlloc(
                onPlane - direction * WallCornerStandoffMeters,
                direction,
                s_hits,
                WallCornerStandoffMeters + WallCornerPastPlaneMeters,
                mask,
                QueryTriggerInteraction.Ignore));
            if (nearest < 0)
                return Reject.WallFlat;

            RaycastHit cornerHit = s_hits[nearest];
            if (!BundyPortalPlacementPolicy.WallCornerFlat(
                    Vector3.Dot(cornerHit.point - wall.point, normal),
                    Vector3.Angle(cornerHit.normal, normal)))
                return Reject.WallFlat;
        }

        BundyPortalPose reveal = BundyPortalPlacementPolicy.WallRing(end, foot.x, foot.y, foot.z, normal.x, normal.z);
        if (!NavMesh.SamplePosition(new Vector3(reveal.X, reveal.Y, reveal.Z), out NavMeshHit navHit,
                BundyPortalPlacementPolicy.NavSampleRadiusMeters, filter) ||
            !BundyPortalPlacementPolicy.WallRevealOnNavMesh(reveal, navHit.position.x, navHit.position.y, navHit.position.z, out pose))
            return Reject.WallNavMesh;

        return Reject.None;
    }

    // From the sight point toward the eyes, nothing kept is in the way.
    private static bool Clear(Vector3 from, Vector3 to, int mask)
    {
        Vector3 delta = to - from;
        float distance = delta.magnitude;
        if (distance <= 0f)
            return true;

        int count = Physics.RaycastNonAlloc(from, delta / distance, s_hits, distance, mask, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < count; i++)
        {
            if (!IgnoredCollider(s_hits[i].collider))
                return false;
        }

        return true;
    }

    // The nearest of s_hits[0..count) whose collider is kept, or -1. NonAlloc results are unordered.
    private static int NearestKeptHit(int count)
    {
        int nearest = -1;
        float nearestDistance = float.PositiveInfinity;
        for (int i = 0; i < count; i++)
        {
            float distance = s_hits[i].distance;
            if (distance < nearestDistance && !IgnoredCollider(s_hits[i].collider))
            {
                nearest = i;
                nearestDistance = distance;
            }
        }

        return nearest;
    }

    private static bool AnyKeptOverlap(int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!IgnoredCollider(s_overlaps[i]))
                return true;
        }

        return false;
    }

    // The navigation blocker test's exclusions: players, enemies and items never block a ring.
    private static bool IgnoredCollider(Collider collider) =>
        collider == null ||
        collider.isTrigger ||
        collider.GetComponentInParent<PlayerControllerB>() != null ||
        collider.GetComponentInParent<EnemyAI>() != null ||
        collider.GetComponentInParent<GrabbableObject>() != null;

    // Doors (and anything on a door prefab), big doors and turrets, building entrances, vehicles and the ship.
    private static bool NotAWall(Collider collider, StartOfRound round)
    {
        if (collider.GetComponentInParent<DoorLock>() != null ||
            collider.GetComponentInParent<TerminalAccessibleObject>() != null ||
            collider.GetComponentInParent<EntranceTeleport>() != null ||
            collider.GetComponentInParent<VehicleController>() != null)
            return true;

        NetworkObject networkObject = collider.GetComponentInParent<NetworkObject>();
        if (networkObject != null && networkObject.GetComponentInChildren<DoorLock>(true) != null)
            return true;

        return round.elevatorTransform != null && collider.transform.IsChildOf(round.elevatorTransform);
    }

    private static bool CountReject(int[] rejects, Reject reject)
    {
        rejects[(int)reject]++;
        return false;
    }

    private static int CellIndex(BundyPortalStep step) =>
        (int)step.Group * 3 + (step.Fit == BundyPortalFit.Clean ? 0 : step.Fit == BundyPortalFit.Clipped ? 1 : 2);

    private static Vector3 Bearing(Vector3 forward, float degrees) => Quaternion.Euler(0f, degrees, 0f) * forward;

    private static Vector3 Flat(Vector3 vector)
    {
        vector.y = 0f;
        return vector;
    }

    private static float Planar(Vector3 a, Vector3 b)
    {
        float dx = a.x - b.x;
        float dz = a.z - b.z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    private static float YawOf(Vector3 direction) => Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;

    private static double ElapsedMilliseconds(long start) =>
        (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

    private static int VictimId(PlayerControllerB victim) => ReferenceEquals(victim, null) ? 0 : victim.GetInstanceID();

    // ---- Log lines ------------------------------------------------------------------------------------------

    private string VictimName => ReferenceEquals(_victim, null) ? "none" : _victim.playerUsername;

    private void LogFound(BundyPortalStep step, BundyPortalRing ring)
    {
        if (!BundyLogGate.Allows(BundyLogCategory.Core, 0))
            return;

        BundyPlugin.Log?.LogInfo(
            $"{LogPrefix}found victim={VictimName} group={step.Group} fit={ring.Fit} width={ring.WidthMeters:F1} " +
            $"bearing={step.BearingDegrees:F0} dist={Planar(ring.Position, _target):F1} pos={FormatPoint(ring.Position)} " +
            $"yaw={ring.YawDegrees:F0} cells={CellsText(_cellsTried)} steps={_step + 1}/{BundyPortalPlacementPolicy.SearchStepCount} " +
            $"cpu={_cpuMilliseconds:F2}ms calls={_calls} rejects={RejectsText(_rejects)}");
    }

    private void LogNone(QuietLine reason)
    {
        if (!BundyLogGate.Allows(BundyLogCategory.Core, 0) || Quieted(reason))
            return;

        BundyPlugin.Log?.LogInfo(
            $"{LogPrefix}none victim={VictimName} reason={QuietLineNames[(int)reason]} cells={CellsText(_cellsTried)} " +
            $"steps={_step}/{BundyPortalPlacementPolicy.SearchStepCount} cpu={_cpuMilliseconds:F2}ms calls={_calls} " +
            $"rejects={RejectsText(_rejects)} suppressed={TakeSuppressed()}");
    }

    private void LogHeld(BundyPortalTargetHolds holds, float secondsSinceBeam)
    {
        if (!BundyLogGate.Allows(BundyLogCategory.Core, 0) || Quieted(QuietLine.Held))
            return;

        string beam = float.IsInfinity(secondsSinceBeam) ? "none" : secondsSinceBeam.ToString("F1");
        BundyPlugin.Log?.LogInfo(
            $"{LogPrefix}held victim={VictimName} holds={holds} beam={beam} " +
            $"retry={BundyPortalPolicy.PlacementRetrySeconds:F1}s suppressed={TakeSuppressed()}");
    }

    private static void LogFallback(BundyPortalEnd end, int step, int count, float bearingDegrees, BundyPortalRing ring)
    {
        if (!BundyLogGate.Allows(BundyLogCategory.Core, 0))
            return;

        BundyPlugin.Log?.LogInfo(
            $"{LogPrefix}fallback end={end} step={step}/{count} fit={ring.Fit} bearing={bearingDegrees:F0} " +
            $"width={ring.WidthMeters:F1} walk={ring.Walks} pos={FormatPoint(ring.Position)} yaw={ring.YawDegrees:F0} " +
            $"rejects={RejectsText(s_fallbackRejects)}");
    }

    // The same line kind for the same victim within QuietLogSeconds of the last one written is folded into a count.
    private bool Quieted(QuietLine line)
    {
        int victimId = VictimId(_victim);
        float now = Time.time;
        if (line == _quietLine && victimId == _quietVictimId && now < _quietLineAt + QuietLogSeconds)
        {
            _quietSuppressed++;
            return true;
        }

        _quietLine = line;
        _quietVictimId = victimId;
        _quietLineAt = now;
        return false;
    }

    private int TakeSuppressed()
    {
        int suppressed = _quietSuppressed;
        _quietSuppressed = 0;
        return suppressed;
    }

    private static string FormatPoint(Vector3 point) => $"{point.x:F2},{point.y:F2},{point.z:F2}";

    private static string CellsText(int cells)
    {
        var text = new StringBuilder();
        for (int i = 0; i < CellNames.Length; i++)
        {
            if ((cells & (1 << i)) == 0)
                continue;
            if (text.Length > 0)
                text.Append(',');
            text.Append(CellNames[i]);
        }

        return text.Length > 0 ? text.ToString() : "none";
    }

    private static string RejectsText(int[] rejects)
    {
        var text = new StringBuilder();
        for (int i = 1; i < rejects.Length; i++)
        {
            if (rejects[i] == 0)
                continue;
            if (text.Length > 0)
                text.Append(',');
            text.Append(RejectNames[i]).Append(':').Append(rejects[i]);
        }

        return text.Length > 0 ? text.ToString() : "none";
    }
}
