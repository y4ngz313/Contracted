using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    internal readonly struct ChevronCameraFrame
    {
        internal readonly Vector3 Position;
        internal readonly Vector3 Right;
        internal readonly Vector3 Up;
        internal readonly Vector3 Forward;
        internal readonly float VerticalFovDegrees;
        internal readonly float Aspect;
        internal readonly float CanvasWidth;
        internal readonly float CanvasHeight;
        internal readonly float EdgeMargin;

        internal ChevronCameraFrame(
            Vector3 position,
            Vector3 right,
            Vector3 up,
            Vector3 forward,
            float verticalFovDegrees,
            float aspect,
            float canvasWidth,
            float canvasHeight,
            float edgeMargin)
        {
            Position = position;
            Right = right;
            Up = up;
            Forward = forward;
            VerticalFovDegrees = verticalFovDegrees;
            Aspect = aspect;
            CanvasWidth = canvasWidth;
            CanvasHeight = canvasHeight;
            EdgeMargin = edgeMargin;
        }
    }

    internal readonly struct ChevronPlacement
    {
        /// <summary>Canvas-local position relative to screen centre (0, 0).</summary>
        internal readonly Vector2 AnchoredPosition;
        /// <summary>CCW rotation in degrees from +X (0 = right, 90 = up, -90 = down, 180/-180 = left).</summary>
        internal readonly float AngleDegrees;
        /// <summary>True when clamped to the inset screen-edge border; false when pinned over an on-screen wall-occluded target.</summary>
        internal readonly bool IsEdgeClamped;

        internal ChevronPlacement(Vector2 anchoredPosition, float angleDegrees, bool isEdgeClamped)
        {
            AnchoredPosition = anchoredPosition;
            AngleDegrees = angleDegrees;
            IsEdgeClamped = isEdgeClamped;
        }
    }

    /// <summary>
    /// #2226 D3: pure 360-degree camera-to-HUD projection for the recurring 8 s pity pulse window's
    /// off-screen / wall-occluded directional scan-pin chevron. Linked directly by
    /// <c>ContractHudPresentationRegression</c>.
    /// </summary>
    internal static class ObjectiveHintChevronMath
    {
        internal const float DefaultEdgeMargin = 68f;
        private const float Deg2Rad = (float)(Math.PI / 180.0);
        private const float Rad2Deg = (float)(180.0 / Math.PI);
        private const float FrontEpsilon = 0.05f;
        private const float DirectionEpsilon = 1e-4f;

        /// <summary>
        /// Selects the index of the target in <paramref name="targets"/> nearest <paramref name="origin"/>,
        /// or -1 when <paramref name="targets"/> is null/empty or holds no finite point.
        /// </summary>
        internal static int SelectNearestTargetIndex(Vector3 origin, IReadOnlyList<Vector3> targets)
        {
            if (targets == null || targets.Count == 0 || !IsFinite(origin))
                return -1;

            int bestIndex = -1;
            float bestSqr = float.PositiveInfinity;
            for (int i = 0; i < targets.Count; i++)
            {
                Vector3 candidate = targets[i];
                if (!IsFinite(candidate))
                    continue;

                Vector3 d = candidate - origin;
                float sqr = d.x * d.x + d.y * d.y + d.z * d.z;
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                    bestIndex = i;
                }
            }

            return bestIndex;
        }

        /// <summary>
        /// Computes the HUD scan-pin chevron placement for <paramref name="targetWorldPos"/>.
        /// Returns <c>false</c> when the target is inside the safe camera viewport AND has unobstructed
        /// line-of-sight (<paramref name="obstructedByWall"/> is false), so no indicator overlays a
        /// directly visible prop. Returns <c>true</c> whenever the target is outside the camera frustum
        /// (including behind the camera) OR occluded behind walls.
        /// </summary>
        internal static bool TryCompute(
            in ChevronCameraFrame camera,
            Vector3 targetWorldPos,
            bool obstructedByWall,
            out ChevronPlacement placement)
        {
            placement = default;
            if (!IsFinite(targetWorldPos) || !IsFinite(camera.Position)
                || camera.CanvasWidth <= 0f || camera.CanvasHeight <= 0f)
            {
                return false;
            }

            float fov = Clamp(camera.VerticalFovDegrees, 15f, 160f);
            float aspect = camera.Aspect > 0.05f ? camera.Aspect : (camera.CanvasWidth / camera.CanvasHeight);
            float tanHalfV = (float)Math.Tan(fov * 0.5f * Deg2Rad);
            if (tanHalfV <= 1e-4f)
                return false;

            float halfCanvasW = camera.CanvasWidth * 0.5f;
            float halfCanvasH = camera.CanvasHeight * 0.5f;
            float margin = Clamp(camera.EdgeMargin, 8f, Math.Min(halfCanvasW, halfCanvasH) - 16f);
            float halfSafeW = Math.Max(16f, halfCanvasW - margin);
            float halfSafeH = Math.Max(16f, halfCanvasH - margin);

            Vector3 delta = targetWorldPos - camera.Position;
            float localX = Vector3.Dot(delta, camera.Right);
            float localY = Vector3.Dot(delta, camera.Up);
            float localZ = Vector3.Dot(delta, camera.Forward);

            // Focal length in canvas pixels: since aspect = width / height, horizontal and vertical
            // focal lengths are identical, making (localX, localY) continuous across localZ = 0!
            float focalY = halfCanvasH / tanHalfV;
            float focalX = halfCanvasW / (tanHalfV * aspect);

            if (localZ > FrontEpsilon)
            {
                float screenX = (localX / localZ) * focalX;
                float screenY = (localY / localZ) * focalY;
                if (Math.Abs(screenX) <= halfSafeW && Math.Abs(screenY) <= halfSafeH)
                {
                    if (!obstructedByWall)
                        return false;

                    // Inside camera frustum behind a wall: pin over the occluded target spot pointing down.
                    placement = new ChevronPlacement(new Vector2(screenX, screenY), -90f, isEdgeClamped: false);
                    return true;
                }
            }

            // Outside safe viewport or behind camera (localZ <= FrontEpsilon): project radially from
            // screen centre along (localX * focalX, localY * focalY) onto the inset screen-edge box.
            float dirX = localX * focalX;
            float dirY = localY * focalY;
            if (Math.Abs(dirX) < DirectionEpsilon && Math.Abs(dirY) < DirectionEpsilon)
            {
                // Target is directly behind the centre of the player's head: guide via bottom edge.
                dirX = 0f;
                dirY = -1f;
            }

            float scaleX = Math.Abs(dirX) > DirectionEpsilon ? halfSafeW / Math.Abs(dirX) : float.PositiveInfinity;
            float scaleY = Math.Abs(dirY) > DirectionEpsilon ? halfSafeH / Math.Abs(dirY) : float.PositiveInfinity;
            float scale = Math.Min(scaleX, scaleY);

            float edgeX = Clamp(dirX * scale, -halfSafeW, halfSafeW);
            float edgeY = Clamp(dirY * scale, -halfSafeH, halfSafeH);
            float angle = (float)Math.Atan2(dirY, dirX) * Rad2Deg;

            placement = new ChevronPlacement(new Vector2(edgeX, edgeY), angle, isEdgeClamped: true);
            return true;
        }

        private static bool IsFinite(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsInfinity(v.x)
                && !float.IsNaN(v.y) && !float.IsInfinity(v.y)
                && !float.IsNaN(v.z) && !float.IsInfinity(v.z);
        }

        private static float Clamp(float value, float min, float max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
