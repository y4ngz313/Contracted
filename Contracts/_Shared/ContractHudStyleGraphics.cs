using UnityEngine;
using UnityEngine.UI;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>#1684. The Vanilla card styles' own chrome nodes: plain quads, no sprite or material.</summary>
    internal static class ContractHudStyleGraphics
    {
        /// <summary>A style graphic on a new child of <paramref name="parent"/>; never a raycast target.</summary>
        internal static T Create<T>(Transform parent, string name) where T : MaskableGraphic
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var graphic = go.AddComponent<T>();
            graphic.raycastTarget = false;
            return graphic;
        }

        internal static void Quad(VertexHelper vh, float xMin, float yMin, float xMax, float yMax, Color c)
        {
            int i = vh.currentVertCount;
            vh.AddVert(new Vector3(xMin, yMin), c, Vector2.zero);
            vh.AddVert(new Vector3(xMin, yMax), c, Vector2.zero);
            vh.AddVert(new Vector3(xMax, yMax), c, Vector2.zero);
            vh.AddVert(new Vector3(xMax, yMin), c, Vector2.zero);
            vh.AddTriangle(i, i + 1, i + 2);
            vh.AddTriangle(i, i + 2, i + 3);
        }
    }

    /// <summary>
    /// #1684. Minimal's rule: a horizontal bar <see cref="Thickness"/> tall at the rect's vertical centre, from its left
    /// edge to <see cref="Fill"/> of its width.
    /// </summary>
    internal sealed class ContractHudRuleGraphic : MaskableGraphic
    {
        private float _fill;
        private float _thickness = 2f;

        /// <summary>The drawn fraction of the width, 0..1; NaN draws nothing.</summary>
        internal float Fill
        {
            get => _fill;
            set
            {
                float fill = value > 0f ? (value < 1f ? value : 1f) : 0f;
                if (fill == _fill) return;
                _fill = fill;
                SetVerticesDirty();
            }
        }

        internal float Thickness
        {
            get => _thickness;
            set
            {
                if (value == _thickness) return;
                _thickness = value;
                SetVerticesDirty();
            }
        }

        public override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            Rect r = rectTransform.rect;
            float right = r.xMin + _fill * r.width;
            if (!(right > r.xMin) || !(_thickness > 0f)) return;
            float y = r.center.y, half = _thickness * .5f;
            ContractHudStyleGraphics.Quad(vh, r.xMin, y - half, right, y + half, color);
        }
    }

    /// <summary>
    /// #1684. One Bracket segment at the rect's right edge: a vertical bar <see cref="LineThickness"/> wide spanning
    /// <see cref="Centre"/> - <see cref="HalfSpan"/> to <see cref="Centre"/> + <see cref="HalfSpan"/>, both measured in
    /// units down from the rect's top edge. With <see cref="EndTicks"/>, a tick <see cref="EndTickLength"/> wide
    /// overall (bar included) points left at each end.
    /// Nothing draws while <see cref="HalfSpan"/> is not positive.
    /// </summary>
    internal sealed class ContractHudBracketGraphic : MaskableGraphic
    {
        private float _lineThickness = 2f;
        private float _centre;
        private float _halfSpan;
        private bool _endTicks;
        private float _endTickLength = 8f;

        internal float LineThickness
        {
            get => _lineThickness;
            set { if (value == _lineThickness) return; _lineThickness = value; SetVerticesDirty(); }
        }

        internal float Centre
        {
            get => _centre;
            set { if (value == _centre) return; _centre = value; SetVerticesDirty(); }
        }

        internal float HalfSpan
        {
            get => _halfSpan;
            set { if (value == _halfSpan) return; _halfSpan = value; SetVerticesDirty(); }
        }

        internal bool EndTicks
        {
            get => _endTicks;
            set { if (value == _endTicks) return; _endTicks = value; SetVerticesDirty(); }
        }

        internal float EndTickLength
        {
            get => _endTickLength;
            set { if (value == _endTickLength) return; _endTickLength = value; SetVerticesDirty(); }
        }

        public override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            if (!(_halfSpan > 0f) || !(_lineThickness > 0f)) return;
            Rect r = rectTransform.rect;
            float right = r.xMax, barLeft = right - _lineThickness;
            float top = r.yMax - (_centre - _halfSpan), bottom = r.yMax - (_centre + _halfSpan);
            ContractHudStyleGraphics.Quad(vh, barLeft, bottom, right, top, color);
            // Ticks sit left of the bar inside the span, so a translucent tint never overlaps itself.
            float tickLeft = right - _endTickLength;
            if (!_endTicks || !(tickLeft < barLeft)) return;
            float tick = Mathf.Min(_lineThickness, top - bottom);
            ContractHudStyleGraphics.Quad(vh, tickLeft, top - tick, barLeft, top, color);
            ContractHudStyleGraphics.Quad(vh, tickLeft, bottom, barLeft, bottom + tick, color);
        }
    }
}
