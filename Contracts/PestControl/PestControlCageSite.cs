using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// #1702 S16. Physical checks for one Pest Control cage site, run by the host placer. The
    /// per-cell clearance probe tests a 2 m column per 0.5 m cell and
    /// skips the sampled floor collider by reference, so a tile mesh that carries the floor AND a
    /// staircase let the stairs run straight through the cage; its mask also never saw a railing.
    /// This tests the finished cage volume instead, and owns the lever solver. Only the host runs
    /// it: the trap replicates the pose the host validated, and every peer builds its lever there.
    ///
    /// Self-contained on purpose: UnityEngine, UnityEngine.AI, System and <c>StartOfRound</c>
    /// only, and no logging (callers log), because tests/PestControlVolumeChecks compiles this
    /// exact file in a bare Unity project against a <c>StartOfRound</c> stub.
    /// </summary>
    internal static class PestControlCageSite
    {
        /// <summary>Vanilla's Railing layer. The facility mask omits it, so a rail was invisible to every probe.</summary>
        internal const int RailingLayer = 28;

        /// <summary>
        /// Height above the site floor where the tested cage volume starts. It is the only floor
        /// allowance the volume test makes; no floor collider is exempt. The procedural centre's
        /// height is the clearance grid's dominant floor plane, a vote bucket 0.25 m wide
        /// (<c>FloorPlaneToleranceMeters</c>, shared by the grid and the authored validation), so
        /// a flat floor can sit up to half a bucket, 0.125 m, above it; an authored centre takes
        /// the median floor hit and sits on the floor. 0.15 clears that 0.125 with 0.025 to spare
        /// and stays low enough that a single riser-height step inside the footprint still blocks.
        /// It deliberately does not cover the whole 0.25 band: a patch of floor that far proud of
        /// the plane is a step the platform would bury, which is what this test exists to refuse.
        /// </summary>
        internal const float VolumeFloorSkinMeters = 0.15f;

        /// <summary>Inset of the volume's four walls, so a wall the footprint only touches is not a blocker.</summary>
        internal const float VolumeEdgeSkinMeters = 0.02f;

        /// <summary>
        /// Preferred clearance between the cage edge and the lever, giving the operator room to
        /// stand back from the corral. On the 6 m footprint the probe usually picks this puts the
        /// lever 5.75 m from centre, which in a corridor is through the wall — so
        /// <see cref="TryResolveLeverPose"/> treats it as the first rung of a ladder and walks
        /// inward to <see cref="LeverMinimumOutsetMeters"/>.
        /// </summary>
        internal const float LeverOutsetMeters = 2.75f;

        /// <summary>
        /// Tightest the lever may sit to the cage edge: half the lever reservation (0.75 m) plus a
        /// little, so the interaction envelope still clears the corral it opens.
        /// </summary>
        internal const float LeverMinimumOutsetMeters = 0.85f;

        /// <summary>How far in front of the handle the operator is planted for the throw.</summary>
        internal const float LeverStandOffsetMeters = 0.85f;

        /// <summary>Radius of the operator column tested at the stand point.</summary>
        internal const float StandRadiusMeters = 0.5f;

        /// <summary>Height of the operator column: a player standing at the lever.</summary>
        internal const float StandHeightMeters = 1.8f;

        /// <summary>Gap left under the stand and lever-body capsules so the floor they stand on is not a blocker.</summary>
        internal const float StandFloorSkinMeters = 0.15f;

        /// <summary>A lever floor hit further than this from the cage floor is another level: a rail top, a landing, a pipe.</summary>
        internal const float LeverFloorToleranceMeters = 0.6f;

        private const float LeverBodyRadiusMeters = 0.25f;
        private const float LeverBodyTopMeters = 1.4f;
        private const float FloorRayStartMeters = 2.5f;
        private const float FloorRayLengthMeters = 6f;

        /// <summary>Height above the cage floor of the line that must reach the lever and the stand without a wall.</summary>
        private const float WallLineHeightMeters = 1.5f;
        private const float EntranceSampleRadiusMeters = 2f;
        private const float StandSampleRadiusMeters = 1f;
        private const float StandSampleMaxOffsetMeters = 0.75f;
        private const int SideCount = 4;

        /// <summary>
        /// Lever distances past the cage edge, preferred first. A single ring at the preferred
        /// outset is inside the wall in a corridor, so the ladder walks inward and keeps the first
        /// slot that lands on real floor, and a tight room still gets a reachable lever.
        /// </summary>
        private static readonly float[] LeverOutsetLadderMeters =
        {
            LeverOutsetMeters,
            Mathf.Lerp(LeverMinimumOutsetMeters, LeverOutsetMeters, 0.66f),
            Mathf.Lerp(LeverMinimumOutsetMeters, LeverOutsetMeters, 0.33f),
            LeverMinimumOutsetMeters
        };

        /// <summary>Slides along the cage edge tried at each outset.</summary>
        private static readonly float[] LeverSlideMeters = { 0f, 1.0f, -1.0f, 2.0f, -2.0f };

        // The four cage sides in tie order (+Z, -Z, +X, -X), and the yaw turn that makes each one
        // the cage's local +Z.
        private static readonly Vector3[] SideAxes = { Vector3.forward, Vector3.back, Vector3.right, Vector3.left };
        private static readonly float[] SideYawOffsets = { 0f, 180f, 90f, 270f };
        private static readonly string[] SideLabels = { "s0:", "s1:", "s2:", "s3:" };
        private static readonly int[] SideOrder = new int[SideCount];
        private static readonly float[] SideScores = new float[SideCount];

        private static readonly Collider[] VolumeHits = new Collider[16];
        private static readonly Collider[] CapsuleHits = new Collider[32];
        private static readonly RaycastHit[] WallHits = new RaycastHit[16];
        private static NavMeshPath _standPath;

        private enum SlotFailure
        {
            None,
            NoFloor,
            OffLevel,
            OutsideRoom,
            WallBetween,
            StandBlocked,
            LeverBlocked
        }

        /// <summary>
        /// Vanilla facility mask (<c>StartOfRound.collidersAndRoomMaskAndDefault</c>, else
        /// <see cref="Physics.DefaultRaycastLayers"/>) plus <see cref="RailingLayer"/>.
        /// </summary>
        internal static int FacilityMask
        {
            get
            {
                StartOfRound start = StartOfRound.Instance;
                int vanilla = start != null ? start.collidersAndRoomMaskAndDefault : Physics.DefaultRaycastLayers;
                return vanilla | (1 << RailingLayer);
            }
        }

        /// <summary>
        /// C1. True when the finished cage volume over the square holds no facility geometry. The
        /// box is the footprint inset by <see cref="VolumeEdgeSkinMeters"/>, from
        /// <see cref="VolumeFloorSkinMeters"/> above <paramref name="center"/> (the world floor
        /// centre of the square) up to <paramref name="topMeters"/>, turned by
        /// <paramref name="yaw"/>. Any hit is a blocker and comes back in
        /// <paramref name="blocker"/>; the skin is the only floor allowance.
        /// </summary>
        internal static bool IsCageVolumeClear(
            Vector3 center,
            float yaw,
            float footprintMeters,
            float topMeters,
            out Collider blocker)
        {
            blocker = null;
            float halfSide = Mathf.Max(0f, footprintMeters * 0.5f - VolumeEdgeSkinMeters);
            var halfExtents = new Vector3(halfSide, Mathf.Max(0f, (topMeters - VolumeFloorSkinMeters) * 0.5f), halfSide);
            Vector3 boxCenter = center + Vector3.up * ((VolumeFloorSkinMeters + topMeters) * 0.5f);
            int count = Physics.OverlapBoxNonAlloc(
                boxCenter,
                halfExtents,
                VolumeHits,
                Quaternion.Euler(0f, yaw, 0f),
                FacilityMask,
                QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                if (VolumeHits[i] == null)
                    continue;

                blocker = VolumeHits[i];
                return false;
            }

            return true;
        }

        /// <summary>
        /// C3, host only: the deterministic lever slot on the cage's local
        /// +Z side. Walks the outset ladder and the edge slides, and keeps the first slot with
        /// floor level with the cage, a clear operator column at the stand point and a clear lever
        /// body. Colliders under <paramref name="ignoreRoot"/> are skipped by every query.
        /// A slot is refused when a chest-height line from the cage centre to its lever or stand hits
        /// static geometry, or, with <paramref name="roomBounds"/>, when its lever or stand XZ lies
        /// outside them. With no passing slot it returns false and every output is default: there
        /// is no unvalidated fallback pose, so nothing can build a lever the solver refused.
        /// </summary>
        internal static bool TryResolveLeverPose(
            Vector3 center,
            float yaw,
            float footprintMeters,
            Transform ignoreRoot,
            out Vector3 leverPosition,
            out Quaternion leverRotation,
            out Vector3 standPoint,
            Bounds? roomBounds = null)
        {
            return ResolveLeverPose(
                center,
                yaw,
                footprintMeters,
                ignoreRoot,
                roomBounds,
                out leverPosition,
                out leverRotation,
                out standPoint,
                out _,
                out _);
        }

        /// <summary>
        /// C3, host only. The cage is square, so the host encodes the lever side in the cage yaw:
        /// sides are tried entrance-facing first, and the first whose lever slot resolves and
        /// whose operator stand has a complete NavMesh path from <paramref name="entrancePoint"/>
        /// wins. <paramref name="leverYaw"/> turns that side to local +Z, where
        /// <see cref="TryResolveLeverPose"/> resolves the pose the trap replicates.
        /// <paramref name="sideRank"/> is 0 for the entrance-facing side. <paramref name="failure"/>
        /// lists the reason of every side tried and rejected
        /// ("s0:stand-blocked('StairsMesh') s1:nav-partial"), on success too, and is empty when the
        /// first side passed. A slot whose lever or stand lies outside <paramref name="roomBounds"/>
        /// (XZ, when given) or behind a wall from the cage centre is refused ("outside-room",
        /// "wall-between('Wall')"). With no passing side it returns false, the lever pose and stand
        /// outputs are default and <paramref name="sideRank"/> is -1.
        /// </summary>
        internal static bool TrySelectLeverYaw(
            Vector3 center,
            float yaw,
            float footprintMeters,
            Vector3 entrancePoint,
            out float leverYaw,
            out Vector3 leverPosition,
            out Quaternion leverRotation,
            out Vector3 standPoint,
            out int sideRank,
            out string failure,
            Bounds? roomBounds = null)
        {
            Quaternion rotation = Quaternion.Euler(0f, yaw, 0f);
            Vector3 toEntrance = entrancePoint - center;
            toEntrance.y = 0f;
            bool hasDirection = toEntrance.sqrMagnitude >= 1e-4f;
            for (int side = 0; side < SideCount; side++)
            {
                SideScores[side] = hasDirection ? Vector3.Dot(rotation * SideAxes[side], toEntrance) : 0f;

                // Insertion on a strict comparison keeps +Z, -Z, +X, -X among equal scores.
                int slot = side;
                while (slot > 0 && SideScores[SideOrder[slot - 1]] < SideScores[side])
                {
                    SideOrder[slot] = SideOrder[slot - 1];
                    slot--;
                }

                SideOrder[slot] = side;
            }

            failure = string.Empty;
            bool entranceSampled = false;
            bool entranceOnNavMesh = false;
            NavMeshHit entranceHit = default;
            for (int rank = 0; rank < SideCount; rank++)
            {
                float candidateYaw = NormalizeYaw(yaw + SideYawOffsets[SideOrder[rank]]);
                string reason;
                if (!ResolveLeverPose(
                        center,
                        candidateYaw,
                        footprintMeters,
                        null,
                        roomBounds,
                        out Vector3 lever,
                        out Quaternion leverFacing,
                        out Vector3 stand,
                        out SlotFailure slotFailure,
                        out Collider slotBlocker))
                {
                    reason = DescribeSlotFailure(slotFailure, slotBlocker);
                }
                else
                {
                    if (!entranceSampled)
                    {
                        entranceSampled = true;
                        entranceOnNavMesh = NavMesh.SamplePosition(
                            entrancePoint,
                            out entranceHit,
                            EntranceSampleRadiusMeters,
                            NavMesh.AllAreas);
                    }

                    reason = entranceOnNavMesh ? CheckStandReachable(stand, entranceHit.position) : "nav-no-entrance";
                    if (reason == null)
                    {
                        leverYaw = candidateYaw;
                        leverPosition = lever;
                        leverRotation = leverFacing;
                        standPoint = stand;
                        sideRank = rank;
                        return true;
                    }
                }

                failure = failure.Length == 0
                    ? SideLabels[rank] + reason
                    : failure + " " + SideLabels[rank] + reason;
            }

            leverYaw = NormalizeYaw(yaw);
            sideRank = -1;
            leverPosition = default;
            leverRotation = default;
            standPoint = default;
            return false;
        }

        private static bool ResolveLeverPose(
            Vector3 center,
            float yaw,
            float footprintMeters,
            Transform ignoreRoot,
            Bounds? roomBounds,
            out Vector3 leverPosition,
            out Quaternion leverRotation,
            out Vector3 standPoint,
            out SlotFailure firstFailure,
            out Collider firstBlocker)
        {
            Quaternion rotation = Quaternion.Euler(0f, yaw, 0f);
            Vector3 outward = rotation * Vector3.forward;
            Vector3 tangent = rotation * Vector3.right;
            float halfSide = footprintMeters * 0.5f;
            int mask = FacilityMask;
            firstFailure = SlotFailure.None;
            firstBlocker = null;

            for (int o = 0; o < LeverOutsetLadderMeters.Length; o++)
            {
                for (int s = 0; s < LeverSlideMeters.Length; s++)
                {
                    Vector3 slot = center + outward * (halfSide + LeverOutsetLadderMeters[o]) + tangent * LeverSlideMeters[s];
                    SlotFailure slotFailure = TestLeverSlot(
                        slot,
                        center,
                        outward,
                        mask,
                        ignoreRoot,
                        roomBounds,
                        out Vector3 lever,
                        out Vector3 stand,
                        out Collider blocker);
                    if (slotFailure == SlotFailure.None)
                    {
                        leverPosition = lever;
                        // +Z is the OPERATOR side. The authored base models its back (Blender +Y,
                        // which the kit's -90 X import maps to local -Z) toward the corral, and the
                        // arm throws toward local +Z, so the lever has to face outward or the player
                        // ends up behind it and the handle swings away from them.
                        leverRotation = Quaternion.LookRotation(outward, Vector3.up);
                        standPoint = stand;
                        return true;
                    }

                    if (firstFailure == SlotFailure.None)
                    {
                        firstFailure = slotFailure;
                        firstBlocker = blocker;
                    }
                }
            }

            leverPosition = default;
            leverRotation = default;
            standPoint = default;
            return false;
        }

        private static SlotFailure TestLeverSlot(
            Vector3 slot,
            Vector3 center,
            Vector3 outward,
            int mask,
            Transform ignoreRoot,
            Bounds? roomBounds,
            out Vector3 lever,
            out Vector3 stand,
            out Collider blocker)
        {
            lever = slot;
            stand = slot;
            blocker = null;
            if (!TryNearestFloor(slot + Vector3.up * FloorRayStartMeters, mask, ignoreRoot, out RaycastHit floor))
                return SlotFailure.NoFloor;

            if (Mathf.Abs(floor.point.y - center.y) > LeverFloorToleranceMeters)
            {
                blocker = floor.collider;
                return SlotFailure.OffLevel;
            }

            lever = floor.point;
            stand = lever + outward * LeverStandOffsetMeters;
            if (roomBounds.HasValue && (!InsideRoomXZ(roomBounds.Value, lever) || !InsideRoomXZ(roomBounds.Value, stand)))
                return SlotFailure.OutsideRoom;

            // A chest-height line from the cage centre must reach both the lever and the operator
            // without crossing static geometry: a slot on the far side of a wall is another room's.
            Vector3 chest = new Vector3(center.x, center.y + WallLineHeightMeters, center.z);
            if (IsWallBetween(chest, lever + Vector3.up * WallLineHeightMeters, mask, ignoreRoot, out blocker)
                || IsWallBetween(chest, stand + Vector3.up * WallLineHeightMeters, mask, ignoreRoot, out blocker))
            {
                return SlotFailure.WallBetween;
            }

            if (IsCapsuleBlocked(
                    stand + Vector3.up * (StandFloorSkinMeters + StandRadiusMeters),
                    stand + Vector3.up * (StandHeightMeters - StandRadiusMeters),
                    StandRadiusMeters,
                    mask,
                    ignoreRoot,
                    out blocker))
            {
                return SlotFailure.StandBlocked;
            }

            if (IsCapsuleBlocked(
                    lever + Vector3.up * (StandFloorSkinMeters + LeverBodyRadiusMeters),
                    lever + Vector3.up * LeverBodyTopMeters,
                    LeverBodyRadiusMeters,
                    mask,
                    ignoreRoot,
                    out blocker))
            {
                return SlotFailure.LeverBlocked;
            }

            return SlotFailure.None;
        }

        private static bool InsideRoomXZ(Bounds room, Vector3 point)
        {
            return point.x >= room.min.x && point.x <= room.max.x
                && point.z >= room.min.z && point.z <= room.max.z;
        }

        /// <summary>
        /// True when the segment hits a collider that is not under <paramref name="ignoreRoot"/>;
        /// <paramref name="blocker"/> is the nearest such hit measured along <paramref name="from"/> to
        /// <paramref name="to"/>. The segment is cast both ways: with Unity's default
        /// <c>Physics.queriesHitBackfaces = false</c> a one-sided wall facing away from the origin is
        /// invisible to a cast from that side, but the reverse cast meets its front face. A buffer full
        /// of hits in either direction refuses the segment.
        /// </summary>
        private static bool IsWallBetween(Vector3 from, Vector3 to, int mask, Transform ignoreRoot, out Collider blocker)
        {
            blocker = null;
            Vector3 delta = to - from;
            float distance = delta.magnitude;
            if (distance <= 1e-4f)
                return false;

            Vector3 direction = delta / distance;
            float nearest = float.MaxValue;
            bool bufferFull = CollectNearestWallHit(from, direction, distance, false, mask, ignoreRoot, ref nearest, ref blocker);
            bufferFull |= CollectNearestWallHit(to, -direction, distance, true, mask, ignoreRoot, ref nearest, ref blocker);
            return blocker != null || bufferFull;
        }

        /// <summary>
        /// One directed cast of <see cref="IsWallBetween"/>. A reversed cast starts at the far end, so its
        /// hit distances are flipped back to run from the segment's start before they are compared.
        /// Returns true when the hit buffer filled.
        /// </summary>
        private static bool CollectNearestWallHit(
            Vector3 origin,
            Vector3 direction,
            float distance,
            bool reversed,
            int mask,
            Transform ignoreRoot,
            ref float nearest,
            ref Collider blocker)
        {
            int count = Physics.RaycastNonAlloc(origin, direction, WallHits, distance, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                Collider hit = WallHits[i].collider;
                if (hit == null || IsUnder(hit, ignoreRoot))
                    continue;

                float along = reversed ? distance - WallHits[i].distance : WallHits[i].distance;
                if (along >= nearest)
                    continue;

                nearest = along;
                blocker = hit;
            }

            return count >= WallHits.Length;
        }

        /// <summary>
        /// Nearest downward hit that is not under <paramref name="ignoreRoot"/>. A scalar cast keeps the answer
        /// deterministic: with no ignoreRoot it is exactly the scalar nearest hit, and with one it only
        /// re-casts past that root's colliders (bounded), never through a size-limited hit buffer.
        /// </summary>
        private static bool TryNearestFloor(Vector3 origin, int mask, Transform ignoreRoot, out RaycastHit floor)
        {
            const float SkipStepMeters = 0.01f;
            const int MaxSkips = 8;

            floor = default;
            Vector3 start = origin;
            float remaining = FloorRayLengthMeters;
            for (int skip = 0; skip <= MaxSkips; skip++)
            {
                if (remaining <= 0f
                    || !Physics.Raycast(start, Vector3.down, out RaycastHit hit, remaining, mask, QueryTriggerInteraction.Ignore))
                    return false;

                if (ignoreRoot == null || !IsUnder(hit.collider, ignoreRoot))
                {
                    floor = hit;
                    return true;
                }

                float advance = hit.distance + SkipStepMeters;
                start += Vector3.down * advance;
                remaining -= advance;
            }

            return false;
        }

        private static bool IsCapsuleBlocked(
            Vector3 bottom,
            Vector3 top,
            float radius,
            int mask,
            Transform ignoreRoot,
            out Collider blocker)
        {
            blocker = null;
            int count = Physics.OverlapCapsuleNonAlloc(bottom, top, radius, CapsuleHits, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                Collider hit = CapsuleHits[i];
                if (hit == null || IsUnder(hit, ignoreRoot))
                    continue;

                blocker = hit;
                return true;
            }

            // A buffer filled with skipped colliders may be hiding a real one; refuse the slot.
            return count >= CapsuleHits.Length;
        }

        /// <summary>Null when the stand is on the NavMesh and pathable from the entrance, else the reason.</summary>
        private static string CheckStandReachable(Vector3 stand, Vector3 entranceOnNavMesh)
        {
            if (!NavMesh.SamplePosition(stand, out NavMeshHit standHit, StandSampleRadiusMeters, NavMesh.AllAreas))
                return "nav-no-sample";

            Vector3 offset = standHit.position - stand;
            offset.y = 0f;
            if (offset.sqrMagnitude > StandSampleMaxOffsetMeters * StandSampleMaxOffsetMeters)
                return "nav-stand-offset";

            if (_standPath == null)
                _standPath = new NavMeshPath();
            if (!NavMesh.CalculatePath(entranceOnNavMesh, standHit.position, NavMesh.AllAreas, _standPath))
                return "nav-invalid";
            if (_standPath.status == NavMeshPathStatus.PathPartial)
                return "nav-partial";
            return _standPath.status == NavMeshPathStatus.PathComplete ? null : "nav-invalid";
        }

        private static string DescribeSlotFailure(SlotFailure failure, Collider blocker)
        {
            switch (failure)
            {
                case SlotFailure.NoFloor: return "no-floor";
                case SlotFailure.OffLevel: return "floor-off-level(" + NameOf(blocker) + ")";
                case SlotFailure.OutsideRoom: return "outside-room";
                case SlotFailure.WallBetween: return "wall-between(" + NameOf(blocker) + ")";
                case SlotFailure.StandBlocked: return "stand-blocked(" + NameOf(blocker) + ")";
                case SlotFailure.LeverBlocked: return "lever-blocked(" + NameOf(blocker) + ")";
                default: return "unresolved";
            }
        }

        private static string NameOf(Collider collider)
        {
            return collider != null ? "'" + collider.name + "'" : "<saturated>";
        }

        private static bool IsUnder(Collider collider, Transform root)
        {
            return root != null && collider.transform.IsChildOf(root);
        }

        private static float NormalizeYaw(float yaw)
        {
            float normalized = yaw % 360f;
            if (normalized < 0f)
                normalized += 360f;
            return normalized >= 360f ? normalized - 360f : normalized;
        }
    }
}
