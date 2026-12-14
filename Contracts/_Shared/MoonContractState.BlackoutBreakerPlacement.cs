using System;
using System.Collections.Generic;
using DunGen;
using Y4NGZCompany.Facility.Interior.Placement;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
using Y4NGZCompany.Facility.Interior;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private const string BlackoutFallbackBreakerNamePrefix = "BlackoutAuditFallbackBreakerBox";
        private const float BlackoutBreakerDefaultMountHeight = 1.15f;
        private const float BlackoutBreakerDefaultWallInset = 0.22f;
        private const float BlackoutBreakerMaxWallProbeDistance = 2.4f;
        private const float BlackoutBreakerMarkerMatchRadius = 2f;
        private const float BlackoutBreakerMaxPlanFloorGap = 1.25f;

        private static FixtureFootprint CreateBlackoutBreakerFootprint()
        {
            return new FixtureFootprint(
                Vector3.forward,
                Vector3.back,
                Vector3.up,
                new Vector3(1.2f, 1.35f, 0.55f),
                0.16f,
                0.05f,
                1.2f,
                1.1f);
        }

        private static BreakerBox SelectBlackoutFallbackMountTemplate(IReadOnlyList<BreakerBox> breakers)
        {
            if (breakers == null)
                return null;

            for (int i = 0; i < breakers.Count; i++)
            {
                BreakerBox breaker = breakers[i];
                if (breaker == null || breaker.gameObject == null)
                    continue;
                if (breaker.name != null && breaker.name.StartsWith(BlackoutFallbackBreakerNamePrefix, StringComparison.Ordinal))
                    continue;
                return breaker;
            }

            for (int i = 0; i < breakers.Count; i++)
            {
                BreakerBox breaker = breakers[i];
                if (breaker != null && breaker.gameObject != null)
                    return breaker;
            }

            return null;
        }

        private static bool BuildBlackoutBreakerRuntimeMountPose(
            GameObject prefab,
            BreakerBox templateBreaker,
            PlacementPose pose,
            out BlackoutBreakerRuntimeMountPose mountPose,
            out string rejectReason)
        {
            mountPose = default;
            rejectReason = string.Empty;
            if (prefab == null || pose.Tile == null)
            {
                rejectReason = "prefab/tile unavailable";
                return false;
            }

            Vector3 targetForward = SafeBlackoutHorizontalAxis(pose.Forward, pose.WallNormal);
            if (targetForward.sqrMagnitude < 1e-6f)
                targetForward = SafeBlackoutHorizontalAxis(pose.Rotation * Vector3.forward, Vector3.forward);

            Transform templateTransform = templateBreaker != null && templateBreaker.transform != null
                ? templateBreaker.transform
                : prefab.transform;
            Quaternion templateRotation = templateTransform != null ? templateTransform.rotation : Quaternion.identity;

            Vector3 templateForward;
            float wallInset;
            string source;
            if (FindBlackoutMountedWallNormal(templateBreaker, out templateForward, out wallInset))
            {
                source = $"vanilla:{templateBreaker.name}";
            }
            else
            {
                // The vanilla BreakerBox is authored mesh-Z-up: transform.forward
                // points at the ceiling and the box FACE is -transform.up. Verified
                // across live runs: aligning +up to the wall normal spawns
                // every box back-to-player, so the out-of-wall
                // axis is the negated up-axis.
                Vector3 horizontalOut = -(templateRotation * Vector3.up);
                horizontalOut.y = 0f;
                Vector3 horizontalForward = templateRotation * Vector3.forward;
                horizontalForward.y = 0f;
                templateForward = horizontalForward.sqrMagnitude >= horizontalOut.sqrMagnitude
                    ? SafeBlackoutHorizontalAxis(horizontalForward, targetForward)
                    : SafeBlackoutHorizontalAxis(horizontalOut, targetForward);
                wallInset = BlackoutBreakerDefaultWallInset;
                source = "fallback-template-axis";
            }

            // Yaw-only alignment: rotate the template's authored orientation about the
            // world up axis until its out-of-wall direction meets targetForward.
            // FromToRotation between two horizontal vectors picks an arbitrary
            // rotation axis when they are near-opposite, which can pitch or roll the
            // breaker; a yaw can only ever spin it in place.
            float yawDelta = Vector3.SignedAngle(templateForward, targetForward, Vector3.up);
            Quaternion rotation = Quaternion.AngleAxis(yawDelta, Vector3.up) * templateRotation;
            float mountHeight = ComputeBlackoutBreakerMountHeight(templateBreaker);
            float clampedWallInset = Mathf.Clamp(wallInset, 0.08f, 0.65f);
            float planWallInset = CreateBlackoutBreakerFootprint().BackPlaneOffset;

            // A floor probe that misses means the plan pose has nothing underneath it — it is
            // over a void or, on an irregular tile, past the mesh on the tile's AABB face. Taking
            // "the floor is exactly at my origin" as the answer would stack the mount height on
            // that fiction and put a breaker in the skybox. Treat the miss as a rejected candidate.
            if (!InteriorAnchorService.TryResolveFloorPosition(pose.Position + Vector3.up * 0.75f, out Vector3 floor))
            {
                rejectReason = "plan-pose-floor-resolve-miss";
                return false;
            }

            float planFloorGap = pose.Position.y - floor.y;
            if (planFloorGap < -0.6f || planFloorGap > BlackoutBreakerMaxPlanFloorGap)
            {
                // The plan pose is generated at floor level, so a large gap means the probe
                // resolved some other surface (a different storey, a catwalk below).
                rejectReason = $"plan-pose-floor-gap={planFloorGap:0.00}";
                return false;
            }

            Vector3 position = pose.Position + targetForward * (clampedWallInset - planWallInset);
            position.y = floor.y + mountHeight;

            mountPose = new BlackoutBreakerRuntimeMountPose(
                position,
                rotation,
                targetForward,
                mountHeight,
                clampedWallInset,
                source);

            if (!ValidateBlackoutBreakerMountPose(pose, mountPose, out rejectReason))
            {
                mountPose = default;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Re-validates the pose the breaker is actually mounted at. The placement service
        /// validates its plan pose, but the mount pose above then moves that point to the
        /// template's wall inset and mount height — so the validated pose and the spawned pose
        /// are not the same point, so the one that ships needs its own check.
        /// </summary>
        private static bool ValidateBlackoutBreakerMountPose(
            PlacementPose pose,
            BlackoutBreakerRuntimeMountPose mountPose,
            out string reason)
        {
            Vector3 position = mountPose.Position;
            Vector3 forward = mountPose.Forward;
            int mask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;

            if (pose.Tile != null)
            {
                Bounds bounds = pose.Tile.Bounds;
                if (position.x < bounds.min.x - 0.4f
                    || position.x > bounds.max.x + 0.4f
                    || position.z < bounds.min.z - 0.4f
                    || position.z > bounds.max.z + 0.4f)
                {
                    reason = "mount-outside-tile-bounds";
                    return false;
                }
            }

            if (!Physics.Raycast(
                    position,
                    Vector3.down,
                    out RaycastHit floorHit,
                    mountPose.MountHeight + 1.5f,
                    mask,
                    QueryTriggerInteraction.Ignore))
            {
                reason = "no-floor-under-mount";
                return false;
            }

            if (!Physics.Raycast(
                    position,
                    -forward,
                    out RaycastHit wallHit,
                    mountPose.WallInset + 0.75f,
                    mask,
                    QueryTriggerInteraction.Ignore))
            {
                reason = "no-wall-behind-mount";
                return false;
            }

            // One center ray accepts a thin partition edge or a pillar corner as "a
            // wall" and lets the box overhang void on both sides. Every corner of the
            // box face must find backing within the same distance for the surface to
            // actually carry the mount.
            Vector3 wallRight = Vector3.Cross(Vector3.up, forward).normalized;
            float wallProbeReach = mountPose.WallInset + 0.75f;
            foreach (Vector3 cornerOffset in new[]
                     {
                         wallRight * 0.3f + Vector3.up * 0.35f,
                         wallRight * 0.3f - Vector3.up * 0.35f,
                         -wallRight * 0.3f + Vector3.up * 0.35f,
                         -wallRight * 0.3f - Vector3.up * 0.35f
                     })
            {
                if (!Physics.Raycast(
                        position + cornerOffset,
                        -forward,
                        wallProbeReach,
                        mask,
                        QueryTriggerInteraction.Ignore))
                {
                    reason = $"wall-coverage-miss offset=({cornerOffset.x:0.##},{cornerOffset.y:0.##},{cornerOffset.z:0.##})";
                    return false;
                }
            }

            // The player stands in front of the box to flip switches. A mount on a
            // ledge over a pit has floor under the wall but nothing under the player.
            Vector3 standPoint = position + forward * 0.6f;
            if (!Physics.Raycast(
                    standPoint,
                    Vector3.down,
                    out RaycastHit standFloorHit,
                    mountPose.MountHeight + 1.5f,
                    mask,
                    QueryTriggerInteraction.Ignore))
            {
                reason = "no-floor-under-approach";
                return false;
            }

            if (!NavMesh.SamplePosition(standFloorHit.point, out NavMeshHit standNavHit, 1.0f, NavMesh.AllAreas))
            {
                reason = "approach-floor-off-navmesh";
                return false;
            }

            // Navmesh under the standing spot proves surface, not reachability — a
            // sealed shaft or the far side of a wall can carry its own island of
            // navmesh. Require an actual complete path from the main entrance.
            Vector3? entrance = GetMainEntranceReferencePosition();
            if (entrance.HasValue
                && NavMesh.SamplePosition(entrance.Value, out NavMeshHit entranceNavHit, 4f, NavMesh.AllAreas))
            {
                var approachPath = new NavMeshPath();
                if (!NavMesh.CalculatePath(entranceNavHit.position, standNavHit.position, NavMesh.AllAreas, approachPath)
                    || approachPath.status != NavMeshPathStatus.PathComplete)
                {
                    reason = "approach-unreachable-from-entrance";
                    return false;
                }
            }

            // Buried in geometry and unreachable approach are the same symptom: solid volume
            // where a player has to stand to flip the switches. Use an upright forward-aligned
            // orientation (not vanilla's Z-up breaker rotation) and include Railing (layer 28).
            Quaternion approachRotation = forward.sqrMagnitude > 1e-4f
                ? Quaternion.LookRotation(forward, Vector3.up)
                : Quaternion.identity;
            if (Physics.CheckBox(
                    position + forward * 0.6f,
                    new Vector3(0.45f, 0.5f, 0.4f),
                    approachRotation,
                    mask | (1 << 28),
                    QueryTriggerInteraction.Ignore))
            {
                reason = "mount-approach-blocked";
                return false;
            }

            if (!NavMesh.SamplePosition(floorHit.point, out NavMeshHit navHit, 2.5f, NavMesh.AllAreas))
            {
                reason = "mount-floor-off-navmesh";
                return false;
            }

            reason = $"ok wall={wallHit.distance:0.00} floor={floorHit.distance:0.00} nav={Vector3.Distance(navHit.position, floorHit.point):0.00}";
            return true;
        }

        private static bool FindBlackoutMountedWallNormal(BreakerBox breaker, out Vector3 wallNormal, out float wallDistance)
        {
            wallNormal = Vector3.zero;
            wallDistance = BlackoutBreakerDefaultWallInset;
            if (breaker == null || breaker.transform == null)
                return false;

            Vector3 origin = ResolveBlackoutBreakerWallProbeOrigin(breaker);
            List<Vector3> directions = BuildBlackoutBreakerWallProbeDirections(breaker.transform);
            int mask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
            float bestDistance = float.MaxValue;
            Vector3 bestNormal = Vector3.zero;

            for (int i = 0; i < directions.Count; i++)
            {
                Vector3 direction = directions[i];
                if (direction.sqrMagnitude < 1e-6f)
                    continue;

                RaycastHit[] hits = Physics.RaycastAll(
                    origin,
                    direction,
                    BlackoutBreakerMaxWallProbeDistance,
                    mask,
                    QueryTriggerInteraction.Ignore);
                if (hits == null || hits.Length == 0)
                    continue;

                Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
                for (int h = 0; h < hits.Length; h++)
                {
                    RaycastHit hit = hits[h];
                    if (hit.collider == null || hit.collider.transform == null)
                        continue;
                    if (hit.collider.transform == breaker.transform || hit.collider.transform.IsChildOf(breaker.transform))
                        continue;

                    Vector3 normal = hit.normal;
                    normal.y = 0f;
                    if (normal.sqrMagnitude < 0.05f)
                        continue;

                    normal.Normalize();
                    if (Vector3.Dot(normal, -direction) < 0.25f)
                        continue;

                    if (hit.distance < bestDistance)
                    {
                        bestDistance = hit.distance;
                        bestNormal = normal;
                    }

                    break;
                }
            }

            if (bestDistance == float.MaxValue)
                return false;

            wallNormal = bestNormal;
            wallDistance = bestDistance;
            return true;
        }

        private static float ComputeBlackoutBreakerMountHeight(BreakerBox templateBreaker)
        {
            if (templateBreaker != null
                && templateBreaker.transform != null
                && InteriorAnchorService.TryResolveFloorPosition(
                    templateBreaker.transform.position + Vector3.up * 0.75f,
                    out Vector3 floor))
            {
                float rootHeight = templateBreaker.transform.position.y - floor.y;
                if (rootHeight >= 0.45f && rootHeight <= 2.25f)
                    return rootHeight;

                if (TryGetBlackoutBreakerWorldBounds(templateBreaker.gameObject, out Bounds bounds))
                {
                    float centerHeight = bounds.center.y - floor.y;
                    if (centerHeight >= 0.65f && centerHeight <= 2.1f)
                        return centerHeight;
                }
            }

            return BlackoutBreakerDefaultMountHeight;
        }

        private static Vector3 ResolveBlackoutBreakerWallProbeOrigin(BreakerBox breaker)
        {
            if (breaker != null && breaker.gameObject != null && TryGetBlackoutBreakerWorldBounds(breaker.gameObject, out Bounds bounds))
            {
                Vector3 floor = InteriorAnchorService.ResolveFloorPosition(breaker.transform.position + Vector3.up * 0.75f);
                Vector3 origin = bounds.center;
                origin.y = Mathf.Clamp(origin.y, floor.y + 0.75f, floor.y + 1.65f);
                return origin;
            }

            return breaker != null && breaker.transform != null
                ? breaker.transform.position + Vector3.up * 0.95f
                : Vector3.zero;
        }

        private static bool TryGetBlackoutBreakerWorldBounds(GameObject root, out Bounds bounds)
        {
            bounds = default;
            if (root == null)
                return false;

            bool hasBounds = false;
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null)
                    continue;

                if (!hasBounds)
                {
                    bounds = renderer.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(renderer.bounds);
                }
            }

            if (hasBounds)
                return true;

            Collider[] colliders = root.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider collider = colliders[i];
                if (collider == null)
                    continue;

                if (!hasBounds)
                {
                    bounds = collider.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(collider.bounds);
                }
            }

            return hasBounds;
        }

        private static List<Vector3> BuildBlackoutBreakerWallProbeDirections(Transform transform)
        {
            var directions = new List<Vector3>(10);
            if (transform != null)
            {
                AddBlackoutBreakerWallProbeDirection(directions, transform.forward);
                AddBlackoutBreakerWallProbeDirection(directions, -transform.forward);
                AddBlackoutBreakerWallProbeDirection(directions, transform.right);
                AddBlackoutBreakerWallProbeDirection(directions, -transform.right);
                AddBlackoutBreakerWallProbeDirection(directions, transform.up);
                AddBlackoutBreakerWallProbeDirection(directions, -transform.up);
            }

            AddBlackoutBreakerWallProbeDirection(directions, Vector3.forward);
            AddBlackoutBreakerWallProbeDirection(directions, Vector3.back);
            AddBlackoutBreakerWallProbeDirection(directions, Vector3.right);
            AddBlackoutBreakerWallProbeDirection(directions, Vector3.left);
            return directions;
        }

        private static void AddBlackoutBreakerWallProbeDirection(List<Vector3> directions, Vector3 direction)
        {
            if (directions == null)
                return;

            direction.y = 0f;
            if (direction.sqrMagnitude < 1e-6f)
                return;

            direction.Normalize();
            for (int i = 0; i < directions.Count; i++)
            {
                if (Vector3.Dot(directions[i], direction) > 0.96f)
                    return;
            }

            directions.Add(direction);
        }

        private static Vector3 SafeBlackoutHorizontalAxis(Vector3 preferred, Vector3 fallback)
        {
            preferred.y = 0f;
            if (preferred.sqrMagnitude >= 1e-6f)
                return preferred.normalized;

            fallback.y = 0f;
            if (fallback.sqrMagnitude >= 1e-6f)
                return fallback.normalized;

            return Vector3.forward;
        }

        private static GameObject FindBlackoutFallbackBreakerPrefab(IReadOnlyList<BreakerBox> existingBreakers)
        {
            BreakerBox[] prefabCandidates = Resources.FindObjectsOfTypeAll<BreakerBox>();
            if (prefabCandidates != null)
            {
                foreach (BreakerBox candidate in prefabCandidates)
                {
                    if (candidate == null || candidate.gameObject == null)
                        continue;
                    if (candidate.gameObject.scene.IsValid())
                        continue;
                    if (candidate.breakerSwitches == null || candidate.breakerSwitches.Length == 0)
                        continue;

                    return candidate.gameObject;
                }
            }

            GameObject mapObjectPrefab = FindBlackoutBreakerSpawnPrefab();
            if (mapObjectPrefab != null)
                return mapObjectPrefab;

            if (existingBreakers != null)
            {
                foreach (BreakerBox breaker in existingBreakers)
                {
                    if (breaker != null && breaker.gameObject != null)
                        return breaker.gameObject;
                }
            }

            return null;
        }

        /// <summary>
        /// Claims any vanilla breaker spawn marker the vanilla pass left without a breaker.
        /// Authored marker poses are exact, so they beat every generated candidate.
        /// </summary>
        private static int TrySpawnBlackoutBreakersAtUnusedVanillaMarkers(List<BreakerBox> breakers, int targetCount)
        {
            if (breakers == null || breakers.Count >= targetCount)
                return 0;

            List<SpawnSyncedObject> markers = CollectBlackoutBreakerSyncedMarkers();
            if (markers.Count == 0)
                return 0;

            int spawned = 0;
            foreach (SpawnSyncedObject marker in markers)
            {
                if (breakers.Count >= targetCount)
                    break;
                if (marker == null || marker.transform == null || marker.spawnPrefab == null)
                    continue;

                Vector3 position = marker.transform.position;
                if (HasBlackoutBreakerNear(breakers, position, BlackoutBreakerMarkerMatchRadius))
                    continue;

                // Never claim vanilla markers inside excluded tiles (e.g. Rubber Rooms padded cells)
                // or volumes already reserved by another facility fixture.
                Tile markerTile = FindBlackoutTileForPosition(position);
                if (markerTile != null && InteriorPlacementService.IsTileExcludedFromPlacement(markerTile))
                    continue;
                if (FixtureReservationRegistry.TryGetConflict(
                        CreateBlackoutBreakerFootprint(), position, marker.transform.rotation, out _))
                    continue;

                BreakerBox breaker = InstantiateBlackoutBreaker(
                    marker.spawnPrefab,
                    position,
                    marker.transform.rotation,
                    breakers.Count);
                if (breaker == null)
                    continue;

                breakers.Add(breaker);
                spawned++;
                Tile tile = FindBlackoutTileForPosition(position);
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Blackout breaker claimed unused vanilla marker {spawned} pos=({position.x:0.00},{position.y:0.00},{position.z:0.00}) tile='{(tile != null ? tile.name : "<none>")}'.");
            }

            return spawned;
        }

        /// <summary>Builds and re-validates the mount pose, then claims its volume so a later
        /// fixture cannot be planned into the same wall and a second fallback breaker cannot stack
        /// on this one. The spawn is its own step; until it runs, the pending fallback
        /// placement holds the claim.</summary>
        private static bool TryReserveBlackoutFallbackMount(
            GameObject prefab,
            BreakerBox mountTemplate,
            PlacementPose pose,
            int index,
            out BlackoutBreakerRuntimeMountPose mountPose,
            out string rejectReason)
        {
            mountPose = default;
            rejectReason = string.Empty;
            if (prefab == null)
            {
                rejectReason = "no prefab";
                return false;
            }
            if (!BuildBlackoutBreakerRuntimeMountPose(prefab, mountTemplate, pose, out mountPose, out rejectReason))
                return false;

            if (!FixtureReservationRegistry.TryReserve(
                    BlackoutFallbackReservationKey(index),
                    "blackout-audit-fallback",
                    CreateBlackoutBreakerFootprint(),
                    mountPose.Position,
                    mountPose.Rotation,
                    out _,
                    out FixtureReservationConflict conflict))
            {
                rejectReason = $"reservation-conflict existing-label='{conflict.ExistingLabel}' existing-source='{conflict.ExistingSource}'";
                mountPose = default;
                return false;
            }

            return true;
        }

        private static BreakerBox InstantiateBlackoutBreaker(
            GameObject prefab,
            Vector3 position,
            Quaternion rotation,
            int index,
            Vector3? faceDirection = null)
        {
            if (prefab == null)
                return null;

            GameObject instance = null;
            try
            {
                Transform parent = GetBlackoutMapPropsParent();
                instance = UnityEngine.Object.Instantiate(prefab);
                if (instance == null)
                    return null;

                instance.name = $"{BlackoutFallbackBreakerNamePrefix}_{index + 1}";
                instance.transform.SetPositionAndRotation(position, rotation);
                BreakerBox breaker = instance.GetComponent<BreakerBox>() ?? instance.GetComponentInChildren<BreakerBox>(true);
                if (breaker == null)
                {
                    UnityEngine.Object.Destroy(instance);
                    return null;
                }

                // Closed-loop facing: rotation math has to guess which template axis
                // faces out of the wall, and both guesses so far shipped a wrong-facing
                // box. Measure the spawned instance's real face (the switch levers sit
                // on the face side of the box) and yaw-correct the difference before
                // the transform is captured for the network spawn below.
                if (faceDirection.HasValue)
                {
                    CorrectBlackoutBreakerFacing(instance.transform, breaker, faceDirection.Value);
                    position = instance.transform.position;
                    rotation = instance.transform.rotation;
                }

                breaker.roundManager = RoundManager.Instance;
                try
                {
                    if (breaker.breakerSwitches != null && breaker.breakerSwitches.Length > 0)
                        breaker.SetSwitchesOff();
                }
                catch (Exception e)
                {
                    WarnBlackoutBreakerSwitchFailed(breaker, "fallback spawn", e);
                }

                breaker.leversSwitchedOff = Mathf.Max(1, breaker.leversSwitchedOff);
                breaker.isPowerOn = false;
                if (breaker.breakerBoxHum != null && breaker.breakerBoxHum.isPlaying)
                    breaker.breakerBoxHum.Stop();

                var networkObject = instance.GetComponent<NetworkObject>() ?? instance.GetComponentInChildren<NetworkObject>(true);
                if (networkObject != null && RoundManager.Instance != null && RoundManager.Instance.IsServer && !networkObject.IsSpawned)
                {
                    networkObject.SynchronizeTransform = true;
                    networkObject.Spawn(destroyWithScene: true);
                }
                else if (networkObject == null)
                {
                    // Vanilla spawns breaker boxes through SpawnSyncedObject, which network-spawns
                    // each one, so the prefab is expected to carry a NetworkObject. Without it the
                    // box exists on the host only and every client sees an unreachable objective.
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts] Blackout breaker '{instance.name}' has no NetworkObject; it will be host-only and invisible to clients.");
                }

                instance.transform.SetPositionAndRotation(position, rotation);
                if (networkObject == null && parent != null)
                    instance.transform.SetParent(parent, true);

                return breaker;
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Blackout breaker spawn failed: {e.Message}");
                if (instance != null)
                    UnityEngine.Object.Destroy(instance);
                return null;
            }
        }

        // Only ever flips 180 degrees, decided by physics: the wall must be behind
        // the box and open space in front. A free yaw measured from the switch-lever offset
        // would be wrong: the levers sit in a column offset to the SIDE of the box, so the
        // lateral component dominates and boxes would yaw ~90 degrees out of their walls.
        private static void CorrectBlackoutBreakerFacing(Transform root, BreakerBox breaker, Vector3 targetForward)
        {
            targetForward.y = 0f;
            if (root == null || breaker == null || targetForward.sqrMagnitude < 1e-6f)
                return;
            targetForward.Normalize();

            if (!TryGetBlackoutBreakerWorldBounds(root.gameObject, out Bounds bounds))
                return;

            int mask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
            Vector3 center = bounds.center;
            bool backBlocked = BlackoutFacingRayHits(center, -targetForward, 0.9f, root, mask);
            bool frontBlocked = BlackoutFacingRayHits(center, targetForward, 0.9f, root, mask);

            if (backBlocked && !frontBlocked)
            {
                ContractsBootstrap.Log?.LogInfo("[MoonContracts] Blackout breaker facing verified: wall behind, clear ahead.");
                return;
            }

            if (frontBlocked && !backBlocked)
            {
                Vector3 pivot = new Vector3(center.x, root.position.y, center.z);
                root.RotateAround(pivot, Vector3.up, 180f);
                ContractsBootstrap.Log?.LogInfo("[MoonContracts] Blackout breaker facing flipped 180 deg: wall was ahead of the face, open space behind.");
                return;
            }

            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout breaker facing left as spawned (backBlocked={backBlocked}, frontBlocked={frontBlocked}).");
        }

        private static bool BlackoutFacingRayHits(Vector3 origin, Vector3 direction, float distance, Transform ignoreRoot, int mask)
        {
            RaycastHit[] hits = Physics.RaycastAll(origin, direction, distance, mask, QueryTriggerInteraction.Ignore);
            if (hits == null)
                return false;

            foreach (RaycastHit hit in hits)
            {
                if (hit.collider == null || hit.collider.transform == null)
                    continue;
                Transform hitTransform = hit.collider.transform;
                if (hitTransform == ignoreRoot || hitTransform.IsChildOf(ignoreRoot))
                    continue;
                return true;
            }

            return false;
        }

        private static Transform GetBlackoutMapPropsParent()
        {
            GameObject container = RoundManager.Instance?.mapPropsContainer;
            if (container == null)
                container = GameObject.FindGameObjectWithTag("MapPropsContainer");
            return container != null ? container.transform : null;
        }

        private static Tile FindBlackoutTileForPosition(Vector3 position)
        {
            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            if (dungeon?.AllTiles == null)
                return null;

            foreach (Tile tile in dungeon.AllTiles)
            {
                if (tile == null)
                    continue;

                Bounds bounds = tile.Bounds;
                if (position.x >= bounds.min.x - 0.4f
                    && position.x <= bounds.max.x + 0.4f
                    && position.z >= bounds.min.z - 0.4f
                    && position.z <= bounds.max.z + 0.4f)
                {
                    return tile;
                }
            }

            return null;
        }
    }
}
