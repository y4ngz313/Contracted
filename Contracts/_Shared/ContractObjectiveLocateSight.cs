using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #2226 D3: local sight, scan, and interaction check for contract objective locate latching and
    /// HUD scan-pin wall-occlusion queries. Reuses static buffers and caches the camera's frustum planes
    /// once per frame so multi-target polls (Blackout breakers, Shadow Raid containers, Survey rooms)
    /// allocate nothing.
    /// </summary>
    internal static class ContractObjectiveLocateSight
    {
        private const float NearFaceInset = 0.25f;
        private const float MinimumRaySqrLength = 0.01f;
        private static readonly Vector3 FallbackTargetSize = new Vector3(1.3f, 1.5f, 1.3f);

        private static readonly Plane[] FrustumPlanes = new Plane[6];
        private static int _cachedFrustumFrame = -1;
        private static Camera _cachedFrustumCamera;

        private static readonly List<Renderer> RendererScratch = new List<Renderer>(32);
        private static readonly List<Collider> ColliderScratch = new List<Collider>(16);
        private static readonly RaycastHit[] RaycastScratch = new RaycastHit[16];

        internal static bool CheckComponent(Component target, float maxSightRangeMeters = ContractObjectiveLocateRules.DefaultSightRangeMeters)
        {
            if (target == null || !target.gameObject.activeInHierarchy)
                return false;

            PlayerControllerB player = ResolveLocalPlayer();
            bool alive = player != null && player.isPlayerControlled && !player.isPlayerDead;
            Transform root = target.transform;
            bool direct = alive && (IsHoveringOrInteracting(player, root) || IsScannedOnHud(root));
            if (direct)
            {
                return ContractObjectiveLocateRules.QualifiesLocate(
                    directScanOrInteraction: true,
                    playerAliveAndControlled: true,
                    playerInsideFactory: player.isInsideFactory,
                    hasGameplayCamera: player.gameplayCamera != null,
                    sqrDistanceToTarget: 0f,
                    maxSightRangeMeters: maxSightRangeMeters,
                    insideCameraFrustum: true,
                    unobstructedLineOfSight: true);
            }

            Camera camera = alive ? player.gameplayCamera : null;
            if (!alive || !player.isInsideFactory || camera == null)
            {
                return ContractObjectiveLocateRules.QualifiesLocate(
                    directScanOrInteraction: false,
                    playerAliveAndControlled: alive,
                    playerInsideFactory: alive && player.isInsideFactory,
                    hasGameplayCamera: camera != null,
                    sqrDistanceToTarget: float.PositiveInfinity,
                    maxSightRangeMeters: maxSightRangeMeters,
                    insideCameraFrustum: false,
                    unobstructedLineOfSight: false);
            }

            Bounds bounds = ResolveTargetBounds(target);
            Vector3 eye = camera.transform.position;
            float sqrDistance = bounds.SqrDistance(eye);
            if (sqrDistance > maxSightRangeMeters * maxSightRangeMeters)
                return false;

            EnsureFrustumPlanes(camera);
            bool inFrustum = GeometryUtility.TestPlanesAABB(FrustumPlanes, bounds);
            bool clearLos = inFrustum && HasClearLineToBounds(eye, bounds, root, player.transform, ResolveRoomAndColliderMask());
            return ContractObjectiveLocateRules.QualifiesLocate(
                directScanOrInteraction: false,
                playerAliveAndControlled: true,
                playerInsideFactory: true,
                hasGameplayCamera: true,
                sqrDistanceToTarget: sqrDistance,
                maxSightRangeMeters: maxSightRangeMeters,
                insideCameraFrustum: inFrustum,
                unobstructedLineOfSight: clearLos);
        }

        /// <summary>
        /// Survey room floor target (no mesh prop until a beacon is planted): requires the local player
        /// to be inside the facility with gameplay camera frustum + unobstructed LOS to the raised room
        /// site volume within <paramref name="maxSightRangeMeters"/>.
        /// </summary>
        internal static bool CheckSurveySite(
            Vector3 floorPosition,
            float siteRadius,
            float floorY,
            float maxSightRangeMeters = ContractObjectiveLocateRules.DefaultSightRangeMeters)
        {
            PlayerControllerB player = ResolveLocalPlayer();
            bool alive = player != null && player.isPlayerControlled && !player.isPlayerDead;
            Camera camera = alive ? player.gameplayCamera : null;
            if (!alive || !player.isInsideFactory || camera == null)
                return false;

            Vector3 probeCenter = new Vector3(floorPosition.x, floorY + 0.9f, floorPosition.z);
            float boxHorizontal = Mathf.Clamp(siteRadius * 0.35f, 1.4f, 3.2f);
            var siteBounds = new Bounds(probeCenter, new Vector3(boxHorizontal, 1.6f, boxHorizontal));

            Vector3 eye = camera.transform.position;
            float sqrDistance = siteBounds.SqrDistance(eye);
            if (sqrDistance > maxSightRangeMeters * maxSightRangeMeters)
                return false;

            EnsureFrustumPlanes(camera);
            bool inFrustum = GeometryUtility.TestPlanesAABB(FrustumPlanes, siteBounds);
            int mask = ResolveRoomAndColliderMask();
            Transform playerRoot = player.transform;
            bool clearLos = inFrustum && (
                HasClearLine(eye, probeCenter, null, playerRoot, mask)
                || HasClearLine(eye, probeCenter + Vector3.up * 0.45f, null, playerRoot, mask));

            return ContractObjectiveLocateRules.QualifiesLocate(
                directScanOrInteraction: false,
                playerAliveAndControlled: true,
                playerInsideFactory: true,
                hasGameplayCamera: true,
                sqrDistanceToTarget: sqrDistance,
                maxSightRangeMeters: maxSightRangeMeters,
                insideCameraFrustum: inFrustum,
                unobstructedLineOfSight: clearLos);
        }

        /// <summary>
        /// True when a wall/room/door collider blocks the line from <paramref name="camera"/> to
        /// <paramref name="targetWorldPos"/> (ignoring colliders under <paramref name="targetRoot"/>
        /// and the local player's own hierarchy). Used by the pity window's HUD scan-pin chevron.
        /// </summary>
        internal static bool IsObstructedFromCamera(Camera camera, Vector3 targetWorldPos, Transform targetRoot)
        {
            if (camera == null)
                return true;

            PlayerControllerB player = ResolveLocalPlayer();
            Transform playerRoot = player != null ? player.transform : null;
            Vector3 eye = camera.transform.position;
            return !HasClearLine(eye, targetWorldPos, targetRoot, playerRoot, ResolveRoomAndColliderMask());
        }

        internal static Vector3 ResolveHintWorldPosition(Component target)
        {
            if (target == null)
                return Vector3.zero;

            Bounds bounds = ResolveTargetBounds(target);
            return bounds.center;
        }

        private static PlayerControllerB ResolveLocalPlayer()
        {
            GameNetworkManager net = GameNetworkManager.Instance;
            if (net != null && net.localPlayerController != null)
                return net.localPlayerController;

            StartOfRound start = StartOfRound.Instance;
            return start != null ? start.localPlayerController : null;
        }

        private static int ResolveRoomAndColliderMask()
        {
            StartOfRound start = StartOfRound.Instance;
            return ContractObjectiveLocateRules.ResolveLinecastMask(
                start != null ? start.collidersAndRoomMaskAndDefault : 0,
                start != null ? start.collidersAndRoomMask : 0,
                Physics.DefaultRaycastLayers);
        }

        private static void EnsureFrustumPlanes(Camera camera)
        {
            int frame = Time.frameCount;
            if (_cachedFrustumFrame == frame && ReferenceEquals(_cachedFrustumCamera, camera))
                return;

            GeometryUtility.CalculateFrustumPlanes(camera, FrustumPlanes);
            _cachedFrustumFrame = frame;
            _cachedFrustumCamera = camera;
        }

        private static bool IsHoveringOrInteracting(PlayerControllerB player, Transform targetRoot)
        {
            if (player == null || targetRoot == null)
                return false;

            InteractTrigger hover = player.hoveringOverTrigger;
            if (hover != null && hover.transform.IsChildOf(targetRoot))
                return true;

            InteractTrigger active = player.currentTriggerInAnimationWith;
            return active != null && active.transform.IsChildOf(targetRoot);
        }

        /// <summary>
        /// True while a scan element shows a node under <paramref name="targetRoot"/>: vanilla assigns a node to
        /// one only on a scan press (or a pin), for a node in range with a clear line. Its on-screen list holds
        /// every node in the scan tube and range on each pass, pressed or not, so it is not read here.
        /// </summary>
        private static bool IsScannedOnHud(Transform targetRoot)
        {
            HUDManager hud = HUDManager.Instance;
            if (targetRoot == null || hud == null || hud.scanNodes == null)
                return false;

            foreach (ScanNodeProperties node in hud.scanNodes.Values)
            {
                if (node != null && node.transform.IsChildOf(targetRoot))
                    return true;
            }

            return false;
        }

        private static Bounds ResolveTargetBounds(Component target)
        {
            Transform root = target.transform;
            bool hasBounds = false;
            Bounds combined = default;

            RendererScratch.Clear();
            root.GetComponentsInChildren(false, RendererScratch);
            for (int i = 0; i < RendererScratch.Count; i++)
            {
                Renderer r = RendererScratch[i];
                if (r == null || !r.enabled
                    || r is ParticleSystemRenderer || r is LineRenderer || r is TrailRenderer)
                    continue;
                if (r.GetComponentInParent<ScanNodeProperties>() != null)
                    continue;

                Bounds b = r.bounds;
                if (b.extents.sqrMagnitude < 1e-5f)
                    continue;

                if (!hasBounds)
                {
                    combined = b;
                    hasBounds = true;
                }
                else
                {
                    combined.Encapsulate(b);
                }
            }
            RendererScratch.Clear();

            if (!hasBounds)
            {
                ColliderScratch.Clear();
                root.GetComponentsInChildren(false, ColliderScratch);
                for (int i = 0; i < ColliderScratch.Count; i++)
                {
                    Collider c = ColliderScratch[i];
                    if (c == null || !c.enabled)
                        continue;
                    if (c.GetComponentInParent<ScanNodeProperties>() != null)
                        continue;

                    Bounds b = c.bounds;
                    if (b.extents.sqrMagnitude < 1e-5f)
                        continue;

                    if (!hasBounds)
                    {
                        combined = b;
                        hasBounds = true;
                    }
                    else
                    {
                        combined.Encapsulate(b);
                    }
                }
                ColliderScratch.Clear();
            }

            if (!hasBounds)
                return new Bounds(root.position + Vector3.up * 0.75f, FallbackTargetSize);

            // Floor-thin rigs (like a flat trap platform) need vertical headroom so rays don't graze the floor collider.
            if (combined.size.y < 0.7f)
                combined.Encapsulate(combined.center + Vector3.up * 0.85f);

            return combined;
        }

        private static bool HasClearLineToBounds(Vector3 eye, in Bounds bounds, Transform targetRoot, Transform playerRoot, int mask)
        {
            if (bounds.Contains(eye))
                return true;

            if (HasClearLine(eye, bounds.center, targetRoot, playerRoot, mask))
                return true;

            Vector3 nearFace = Vector3.Lerp(bounds.ClosestPoint(eye), bounds.center, NearFaceInset);
            if (HasClearLine(eye, nearFace, targetRoot, playerRoot, mask))
                return true;

            Vector3 upper = bounds.center + Vector3.up * Mathf.Min(0.55f, bounds.extents.y * 0.65f);
            return HasClearLine(eye, upper, targetRoot, playerRoot, mask);
        }

        private static bool HasClearLine(Vector3 eye, Vector3 point, Transform targetRoot, Transform playerRoot, int mask)
        {
            Vector3 delta = point - eye;
            float sqrLen = delta.sqrMagnitude;
            if (sqrLen < MinimumRaySqrLength)
                return true;

            if (!Physics.Linecast(eye, point, out RaycastHit hit, mask, QueryTriggerInteraction.Ignore))
                return true;

            Transform hitTransform = hit.collider != null ? hit.collider.transform : null;
            if (hitTransform == null)
                return false;

            if (targetRoot != null && hitTransform.IsChildOf(targetRoot))
                return true;

            if (playerRoot == null || !hitTransform.IsChildOf(playerRoot))
                return false;

            // Step past any Default-layer collider belonging to the local player/held item while still
            // blocking on closed Default-layer doors, walls, floors, and props.
            float distance = Mathf.Sqrt(sqrLen);
            int count = Physics.RaycastNonAlloc(eye, delta / distance, RaycastScratch, distance, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                Collider c = RaycastScratch[i].collider;
                if (c == null)
                    continue;

                Transform t = c.transform;
                if (playerRoot != null && t.IsChildOf(playerRoot))
                    continue;
                if (targetRoot != null && t.IsChildOf(targetRoot))
                    continue;

                return false;
            }

            return count < RaycastScratch.Length;
        }
    }
}
