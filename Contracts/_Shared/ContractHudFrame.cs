using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts._Shared
{
    // A borrowed sprite/material, never a cloned vanilla hierarchy or a modified asset.
    // Match the source's projected texel size so card scale cannot turn its frame hairline-thin.
    internal sealed class ContractHudFrame : Image
    {
        private Image _source;
        private bool _loggedSource;
        private Color _normalTint;
        // The rounded-ring fallback's stroke in rect units, rescaled from px at 1080.
        private float _strokeUnits = 6f;
        private bool _styleHidden;

        /// <summary>
        /// #1684. The card style draws no frame: every mesh path emits nothing, so neither the frame nor its glow
        /// shows. `enabled` stays with the theme ledgers.
        /// </summary>
        internal bool StyleHidden
        {
            get => _styleHidden;
            set
            {
                if (_styleHidden == value) return;
                _styleHidden = value;
                SetVerticesDirty();
            }
        }

        internal static ContractHudFrame Create(Transform parent, string name)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var frame = go.AddComponent<ContractHudFrame>();
            var rect = frame.rectTransform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            frame.raycastTarget = false;
            frame.type = Type.Sliced;
            frame.fillCenter = false;
            frame._normalTint = RestingTint;
            frame.color = frame._normalTint;
            frame.RefreshSource();
            return frame;
        }

        // The card's frame role (ContractUiTheme.HudFrame): under Vanilla the card ink, the clock frame lending only its
        // sprite and geometry; under Hairline still ClockFrame.color, as before #1523 W7-F.
        private static Color RestingTint => ContractUiTheme.Role(ContractUiTheme.CardLook.FrameRole);

        private void LateUpdate() => RefreshSource();

        /// <summary>
        /// #1196 cue A, the card-edge glow on completion or failure. Blends the resting tint toward a
        /// theme colour by <paramref name="amount"/>, keeping the resting opacity. Zero hands the colour
        /// back to the resting tint, which <see cref="RefreshSource"/> then follows again; while the
        /// glow holds a different colour, RefreshSource leaves it alone like any manager-owned tint.
        /// </summary>
        internal void SetGlow(Color toward, float amount)
        {
            Color target = _normalTint;
            if (amount > 0f)
            {
                target = Color.Lerp(_normalTint, toward, amount);
                target.a = _normalTint.a;
            }
            if (color != target) color = target;
        }

        private void RefreshSource()
        {
            var tint = RestingTint;
            // Preserve manager-owned warning pulses/result colors.
            if (color == _normalTint && color != tint) color = tint;
            _normalTint = tint;
            var source = ContractUiTheme.ClockFrame;
            if (_source != source)
            {
                _source = source;
                _loggedSource = false;
            }
            float targetUnits = ScreenUnits(rectTransform, canvas);
            if (_source == null)
            {
                if (sprite != null) sprite = null;
                if (material != defaultMaterial) material = null;
                if (targetUnits <= .001f) return;
                // Only used when a mod removes the native clock frame. At 1080p use 4.5px.
                float width = ContractHudSkinPolicy.ClockFallbackStrokePx * Screen.height / 1080f / Mathf.Max(.001f, targetUnits);
                if (Mathf.Abs(width - _strokeUnits) > .01f)
                {
                    _strokeUnits = width;
                    SetVerticesDirty();
                }
                return;
            }

            if (sprite != _source.sprite) sprite = _source.sprite;
            if (material != _source.material) material = _source.material;
            float sourceUnits = ScreenUnits(_source.rectTransform, _source.canvas);
            if (sourceUnits <= .001f || targetUnits <= .001f || pixelsPerUnit <= 0f) return;
            float multiplier = _source.pixelsPerUnitMultiplier * _source.pixelsPerUnit
                / pixelsPerUnit * targetUnits / sourceUnits;
            if (Mathf.Abs(pixelsPerUnitMultiplier - multiplier) > .001f)
                pixelsPerUnitMultiplier = Mathf.Max(.01f, multiplier);
            if (!_loggedSource)
            {
                _loggedSource = true;
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Frame] {name}: source={_source.transform.parent.name}/{_source.name}, "
                    + $"sprite={sprite.name}, tint={_source.color}, material={material.name}, "
                    + $"sourcePPU={_source.pixelsPerUnitMultiplier:F3}, targetPPU={pixelsPerUnitMultiplier:F3}, "
                    + $"sourcePixelsPerUnit={sourceUnits:F3}, targetPixelsPerUnit={targetUnits:F3}");
            }
        }

        private static float ScreenUnits(RectTransform rect, Canvas owner)
        {
            if (owner == null) return 0f;
            var camera = owner.renderMode == RenderMode.ScreenSpaceOverlay ? null : owner.worldCamera;
            var origin = rect.TransformPoint(rect.rect.center);
            var start = RectTransformUtility.WorldToScreenPoint(camera, origin);
            // The clock is tilted: match the heavier edge, while retaining our flat rectangle.
            float horizontal = Vector2.Distance(start, RectTransformUtility.WorldToScreenPoint(camera,
                origin + rect.TransformVector(Vector3.right * 10f))) / 10f;
            float vertical = Vector2.Distance(start, RectTransformUtility.WorldToScreenPoint(camera,
                origin + rect.TransformVector(Vector3.up * 10f))) / 10f;
            return Mathf.Max(horizontal, vertical);
        }

        public override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            if (_styleHidden) return;
            if (sprite != null) { base.OnPopulateMesh(vh); return; }
            Rect outer = rectTransform.rect;
            // Transparent rounded ring fallback. No filled panel if the clock is unavailable.
            float width = Mathf.Min(_strokeUnits, Mathf.Min(outer.width, outer.height) * .25f);
            AddRing(vh, outer, width, width * ContractHudSkinPolicy.ClockFallbackRadiusFactor);
        }

        // A ring whose outer edge is the rect. A radius under the stroke leaves the inner corner square.
        private void AddRing(VertexHelper vh, Rect outer, float width, float radius)
        {
            float innerInset = Mathf.Max(radius, width);
            float innerRadius = Mathf.Max(0f, radius - width);
            const int steps = 6;
            for (int corner = 0; corner < 4; corner++)
            {
                bool right = corner == 0 || corner == 3;
                bool top = corner < 2;
                var center = new Vector2(right ? outer.xMax - radius : outer.xMin + radius,
                    top ? outer.yMax - radius : outer.yMin + radius);
                var innerCenter = new Vector2(right ? outer.xMax - innerInset : outer.xMin + innerInset,
                    top ? outer.yMax - innerInset : outer.yMin + innerInset);
                for (int step = 0; step <= steps; step++)
                {
                    float angle = (corner * 90f + step * 90f / steps) * Mathf.Deg2Rad;
                    var direction = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                    vh.AddVert(center + direction * radius, color, Vector2.zero);
                    vh.AddVert(innerCenter + direction * innerRadius, color, Vector2.zero);
                }
            }
            int count = vh.currentVertCount;
            for (int i = 0; i < count; i += 2)
            {
                int next = (i + 2) % count;
                vh.AddTriangle(i, next, i + 1);
                vh.AddTriangle(next, (next + 1) % count, i + 1);
            }
        }
    }
}
