using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.ShipSystems.Rendering.Outlines;

namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    /// <summary>
    /// #2226 D3: procedural HUD directional scan-pin chevron displayed during an open 8 s objective
    /// pity pulse window whenever the nearest unlocated indoor target is outside the camera frustum or
    /// occluded behind walls. Builds its <see cref="MaskableGraphic"/> vertex mesh only when switching
    /// between edge-clamped and occluded-pin modes, and drives per-frame rotation, pulse scale, bob, and
    /// alpha via <see cref="RectTransform"/> and <see cref="CanvasRenderer.SetAlpha"/> so the HUD canvas
    /// never rebuilds UI geometry per frame.
    /// </summary>
    internal static class ObjectiveHintChevronHud
    {
        private const string ObjectName = "Y4NGZ_ObjectiveHintScanPinChevron";

        private static ObjectiveHintChevronGraphic _graphic;
        private static RectTransform _rect;
        private static RectTransform _parentRect;

        internal static void Tick(
            Camera gameplayCamera,
            List<Vector3> worldPositions,
            List<Component> worldTargets,
            float now,
            float windowOpenedAt,
            float windowHoldUntil)
        {
            if (gameplayCamera == null || worldPositions == null || worldPositions.Count == 0 || now > windowHoldUntil)
            {
                HideImmediate();
                return;
            }

            HUDManager hud = HUDManager.Instance;
            GameObject container = hud != null ? hud.HUDContainer : null;
            if (container == null || !container.activeInHierarchy)
            {
                HideImmediate();
                return;
            }

            Vector3 eye = gameplayCamera.transform.position;
            int index = ObjectiveHintChevronMath.SelectNearestTargetIndex(eye, worldPositions);
            if (index < 0)
            {
                HideImmediate();
                return;
            }

            EnsureGraphic(container.transform as RectTransform);
            if (_graphic == null || _rect == null || _parentRect == null)
                return;

            Rect rect = _parentRect.rect;
            float canvasW = rect.width > 64f ? rect.width : 860f;
            float canvasH = rect.height > 64f ? rect.height : 480f;
            float margin = Mathf.Clamp(Mathf.Min(canvasW, canvasH) * 0.085f, 34f, ObjectiveHintChevronMath.DefaultEdgeMargin);

            Transform camTransform = gameplayCamera.transform;
            var frame = new ChevronCameraFrame(
                camTransform.position,
                camTransform.right,
                camTransform.up,
                camTransform.forward,
                gameplayCamera.fieldOfView,
                gameplayCamera.aspect > 0.05f ? gameplayCamera.aspect : (canvasW / canvasH),
                canvasW,
                canvasH,
                margin);

            Vector3 targetPos = worldPositions[index];
            Component targetComp = worldTargets != null && index < worldTargets.Count ? worldTargets[index] : null;
            Transform targetRoot = targetComp != null ? targetComp.transform : null;
            bool obstructed = ContractObjectiveLocateSight.IsObstructedFromCamera(gameplayCamera, targetPos, targetRoot);

            if (!ObjectiveHintChevronMath.TryCompute(in frame, targetPos, obstructed, out ChevronPlacement placement))
            {
                HideImmediate();
                return;
            }

            float elapsed = Mathf.Max(0f, now - windowOpenedAt);
            float envelope = OutlineHaloStyle.Opacity(now, windowOpenedAt, windowHoldUntil);
            float wave = ObjectivePityPulsePolicy.PulseWave(elapsed);
            float pulse01 = Mathf.InverseLerp(
                ObjectivePityPulsePolicy.MinPulseWave,
                ObjectivePityPulsePolicy.MaxPulseWave,
                wave);
            float alpha = Mathf.Clamp01(envelope * Mathf.Lerp(0.68f, 0.96f, pulse01));
            if (alpha <= 0.01f)
            {
                HideImmediate();
                return;
            }

            _graphic.SetShapeMode(placement.IsEdgeClamped);
            if (!_graphic.gameObject.activeSelf)
                _graphic.gameObject.SetActive(true);

            Vector2 bobOffset;
            float rotationZ;
            if (placement.IsEdgeClamped)
            {
                float rad = placement.AngleDegrees * Mathf.Deg2Rad;
                bobOffset = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad)) * (2.5f * pulse01);
                rotationZ = placement.AngleDegrees;
            }
            else
            {
                bobOffset = new Vector2(0f, 2.2f * pulse01);
                rotationZ = 0f;
            }

            float pulseScale = Mathf.Lerp(0.95f, 1.06f, pulse01);
            _rect.anchoredPosition = placement.AnchoredPosition + bobOffset;
            _rect.localEulerAngles = new Vector3(0f, 0f, rotationZ);
            _rect.localScale = new Vector3(pulseScale, pulseScale, 1f);
            _graphic.ApplyCanvasAlpha(alpha);
        }

        internal static void HideImmediate()
        {
            if (_graphic != null && _graphic.gameObject.activeSelf)
                _graphic.gameObject.SetActive(false);
        }

        internal static void DestroyImmediate()
        {
            ObjectiveHintChevronGraphic graphic = _graphic;
            _graphic = null;
            _rect = null;
            _parentRect = null;
            if (graphic == null)
                return;

            GameObject go = graphic.gameObject;
            if (go != null)
            {
                go.SetActive(false);
                Object.Destroy(go);
            }
        }

        private static void EnsureGraphic(RectTransform containerRect)
        {
            if (containerRect == null)
                return;

            if (_graphic != null && ReferenceEquals(_parentRect, containerRect))
                return;

            DestroyImmediate();
            var go = new GameObject(ObjectName, typeof(RectTransform));
            go.SetActive(false);
            _rect = go.GetComponent<RectTransform>();
            _rect.SetParent(containerRect, worldPositionStays: false);
            _rect.anchorMin = new Vector2(0.5f, 0.5f);
            _rect.anchorMax = new Vector2(0.5f, 0.5f);
            _rect.pivot = new Vector2(0.5f, 0.5f);
            _rect.sizeDelta = new Vector2(40f, 40f);
            _rect.localScale = Vector3.one;

            _graphic = go.AddComponent<ObjectiveHintChevronGraphic>();
            _graphic.raycastTarget = false;
            _graphic.maskable = false;
            _parentRect = containerRect;
        }

        private sealed class ObjectiveHintChevronGraphic : MaskableGraphic
        {
            private static readonly Color ScanBlue = ResolveScanBlue();

            private bool _initialized;
            private bool _edgeClamped = true;
            private float _currentAlpha = 1f;

            public override void OnEnable()
            {
                base.OnEnable();
                canvasRenderer.SetAlpha(_currentAlpha);
            }

            internal void SetShapeMode(bool edgeClamped)
            {
                if (_initialized && _edgeClamped == edgeClamped)
                    return;

                _initialized = true;
                _edgeClamped = edgeClamped;
                SetVerticesDirty();
            }

            internal void ApplyCanvasAlpha(float alpha)
            {
                _currentAlpha = alpha;
                canvasRenderer.SetAlpha(alpha);
            }

            public override void OnPopulateMesh(VertexHelper vh)
            {
                vh.Clear();

                Color primary = ScanBlue;
                primary.a = 1f;

                Color secondary = ScanBlue;
                secondary.a = 0.72f;

                // Rotation-invariant dark outline backing so rotating RectTransform looks crisp on every screen edge.
                Color backing = new Color(0f, 0.03f, 0.08f, 0.75f);

                if (_edgeClamped)
                {
                    DrawEdgeIndicator(vh, backing, backing, extraThickness: 1.8f);
                    DrawEdgeIndicator(vh, primary, secondary, extraThickness: 0f);
                }
                else
                {
                    DrawOccludedPin(vh, backing, backing, extraThickness: 1.8f);
                    DrawOccludedPin(vh, primary, secondary, extraThickness: 0f);
                }
            }

            private static void DrawEdgeIndicator(
                VertexHelper vh,
                Color primary,
                Color secondary,
                float extraThickness)
            {
                Vector2 fwd = Vector2.right;
                Vector2 perp = Vector2.up;

                // Outer directional chevron '>' along +X (rotated by RectTransform.localEulerAngles.z)
                Vector2 tip = fwd * 9.5f;
                Vector2 leftArm = fwd * 1.0f + perp * 7.5f;
                Vector2 rightArm = fwd * 1.0f - perp * 7.5f;
                AddStroke(vh, leftArm, tip, 2.2f + extraThickness, primary);
                AddStroke(vh, rightArm, tip, 2.2f + extraThickness, primary);

                // Inner trailing chevron '>'
                Vector2 innerTip = fwd * 2.2f;
                Vector2 innerLeft = -fwd * 4.5f + perp * 5.5f;
                Vector2 innerRight = -fwd * 4.5f - perp * 5.5f;
                AddStroke(vh, innerLeft, innerTip, 1.8f + extraThickness, secondary);
                AddStroke(vh, innerRight, innerTip, 1.8f + extraThickness, secondary);

                // Scan-node diamond anchor behind the chevron pair
                DrawDiamond(vh, -fwd * 9.0f, 3.2f, 1.6f + extraThickness * 0.75f, secondary);
            }

            private static void DrawOccludedPin(
                VertexHelper vh,
                Color primary,
                Color secondary,
                float extraThickness)
            {
                // Scan-pin hollow diamond above a downward chevron pointing at the occluded room target
                DrawDiamond(vh, new Vector2(0f, 5.5f), 5.8f, 1.9f + extraThickness * 0.75f, primary);
                Vector2 tip = new Vector2(0f, -6.5f);
                Vector2 left = new Vector2(-5.5f, -1.0f);
                Vector2 right = new Vector2(5.5f, -1.0f);
                AddStroke(vh, left, tip, 2.0f + extraThickness, secondary);
                AddStroke(vh, right, tip, 2.0f + extraThickness, secondary);
            }

            private static void DrawDiamond(VertexHelper vh, Vector2 center, float radius, float thickness, Color color)
            {
                Vector2 top = center + new Vector2(0f, radius);
                Vector2 right = center + new Vector2(radius, 0f);
                Vector2 bottom = center + new Vector2(0f, -radius);
                Vector2 left = center + new Vector2(-radius, 0f);
                AddStroke(vh, top, right, thickness, color);
                AddStroke(vh, right, bottom, thickness, color);
                AddStroke(vh, bottom, left, thickness, color);
                AddStroke(vh, left, top, thickness, color);
            }

            private static void AddStroke(VertexHelper vh, Vector2 a, Vector2 b, float thickness, Color color)
            {
                Vector2 delta = b - a;
                if (delta.sqrMagnitude < 1e-4f)
                    return;

                Vector2 dir = delta.normalized;
                Vector2 normal = new Vector2(-dir.y, dir.x) * (thickness * 0.5f);
                Vector2 cap = dir * (thickness * 0.35f);
                Vector2 p0 = a - cap;
                Vector2 p1 = b + cap;

                int idx = vh.currentVertCount;
                vh.AddVert(p0 - normal, color, Vector2.zero);
                vh.AddVert(p0 + normal, color, Vector2.zero);
                vh.AddVert(p1 + normal, color, Vector2.zero);
                vh.AddVert(p1 - normal, color, Vector2.zero);
                vh.AddTriangle(idx, idx + 1, idx + 2);
                vh.AddTriangle(idx, idx + 2, idx + 3);
            }

            private static Color ResolveScanBlue()
            {
                IReadOnlyList<byte> rgb = OutlineHaloStyle.ChannelColor(ObjectiveOutlineOwners.HintChannel);
                if (rgb != null && rgb.Count >= 3)
                    return new Color32(rgb[0], rgb[1], rgb[2], 255);
                return new Color32(0, 178, 255, 255);
            }
        }
    }
}
