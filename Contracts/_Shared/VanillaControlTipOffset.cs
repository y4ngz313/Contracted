using System;
using TMPro;
using UnityEngine;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1614 D6. Moves the stock control tips (<c>HUDManager.controlTipLines</c>) straight down below the
    /// contract card on a Contracted install without Y4NGZUI, and hands them back.
    ///
    /// <para>Only each line's <c>anchoredPosition.y</c> changes. Its x, font, size, rotation, scale, colour,
    /// alpha, enabled and active state, text, parent, anchors, pivot and size stay the game's; x is carried
    /// over from the live value on every write. Every target derives from the position captured when the
    /// offset engaged, so a repeated or changed shift never accumulates, and <see cref="Restore"/> writes the
    /// captured position back.</para>
    ///
    /// <para>State and arithmetic only, so the headless presentation fixture links it. The measurement
    /// against the card is ContractHUDManager.ControlTipOffset.cs. Client-local presentation; nothing
    /// replicates.</para>
    /// </summary>
    internal sealed class VanillaControlTipOffset
    {
        // A smaller difference moves no glyph, so a settled column dirties no canvas.
        private const float WriteEpsilon = 0.01f;
        // Screen units per local unit at or below this cannot be turned into a shift.
        private const float MinScreenPerLocal = 1e-4f;

        private TextMeshProUGUI[] _lines;
        private RectTransform[] _rects = Array.Empty<RectTransform>();
        private Vector2[] _originals = Array.Empty<Vector2>();
        private int _count;
        private bool _engaged;

        /// <summary>True while the stock lines are held at a shift.</summary>
        internal bool IsEngaged => _engaged;

        /// <summary>
        /// Moves the tips only on an install without Y4NGZUI (its overlay owns them otherwise), while the card
        /// shows and holds prompt-stack room, and never once Contracted's host has torn down: the persistent
        /// HUD manager keeps updating then, and must not undo the teardown's restore.
        /// </summary>
        internal static bool ShouldEngage(bool uiPresent, bool hostTornDown, bool cardShowing, float reservedTop)
            => !uiPresent && !hostTornDown && cardShowing && reservedTop > 0f;

        /// <summary>
        /// The local shift that moves the tip column's top edge below the card footprint. stackedTop is the
        /// published reservation in card units (1080-tall reference) down from the top of the card's space;
        /// cardSpaceTopScreenY and screenPerCardUnit place that space on screen; tipTopScreenY and screenPerTipLocal
        /// are the stock column's top edge and the screen span of one parent-local unit.
        /// </summary>
        internal static float ShiftForFootprint(float stackedTop, float cardSpaceTopScreenY, float screenPerCardUnit, float tipTopScreenY, float screenPerTipLocal)
        {
            if (!IsFinite(stackedTop) || stackedTop <= 0f || !IsFinite(screenPerCardUnit)
                || screenPerCardUnit <= MinScreenPerLocal || !IsFinite(cardSpaceTopScreenY))
                return 0f;
            return LocalShift(tipTopScreenY, cardSpaceTopScreenY - stackedTop * screenPerCardUnit, screenPerTipLocal);
        }

        /// <summary>
        /// How far down, in the tips' parent-local units, the column's top must move to sit at the clear line.
        /// Screen Y is Unity screen space, up from the bottom. Zero when the column already clears the line, an
        /// input is not finite, or the local-to-screen scale is degenerate.
        /// </summary>
        internal static float LocalShift(float tipTopScreenY, float clearLineScreenY, float screenPerLocal)
        {
            if (!IsFinite(tipTopScreenY) || !IsFinite(clearLineScreenY) || !IsFinite(screenPerLocal)
                || screenPerLocal <= MinScreenPerLocal || tipTopScreenY <= clearLineScreenY)
                return 0f;
            return (tipTopScreenY - clearLineScreenY) / screenPerLocal;
        }

        internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        /// <summary>
        /// The position <paramref name="rect"/> had when the offset engaged, while this offset holds that very
        /// rect at <paramref name="index"/>; false for a line it does not hold.
        /// </summary>
        internal bool TryGetOriginal(int index, RectTransform rect, out Vector2 original)
        {
            if (_engaged && index >= 0 && index < _count && rect != null && ReferenceEquals(_rects[index], rect))
            {
                original = _originals[index];
                return true;
            }

            original = default;
            return false;
        }

        /// <summary>
        /// Holds every live line <paramref name="shift"/> local units below its captured position; a shift of
        /// zero or less hands them back. A new array, or a line whose rect changed, is recaptured after the
        /// lines held so far are restored.
        /// </summary>
        internal void Apply(TextMeshProUGUI[] lines, float shift)
        {
            if (lines == null || !(shift > 0f))
            {
                Restore();
                return;
            }

            if (!_engaged || !ReferenceEquals(lines, _lines) || HeldLinesChanged(lines))
                Capture(lines);

            for (int i = 0; i < _count; i++)
            {
                RectTransform rect = _rects[i];
                if (rect == null)
                    continue;

                Vector2 current = rect.anchoredPosition;
                float target = _originals[i].y - shift;
                if (Mathf.Abs(current.y - target) > WriteEpsilon)
                    rect.anchoredPosition = new Vector2(current.x, target);
            }
        }

        /// <summary>Writes each captured position back to its live line and lets the lines go. Idempotent.</summary>
        internal void Restore()
        {
            for (int i = 0; i < _count; i++)
            {
                RectTransform rect = _rects[i];
                _rects[i] = null;
                // Unity's null: a line the HUD destroyed has nothing to hand back.
                if (rect == null)
                    continue;

                Vector2 current = rect.anchoredPosition;
                if (current.y != _originals[i].y)
                    rect.anchoredPosition = new Vector2(current.x, _originals[i].y);
            }

            _count = 0;
            _lines = null;
            _engaged = false;
        }

        private bool HeldLinesChanged(TextMeshProUGUI[] lines)
        {
            if (lines.Length != _count)
                return true;
            for (int i = 0; i < _count; i++)
            {
                if (!ReferenceEquals(RectOf(lines[i]), _rects[i]))
                    return true;
            }
            return false;
        }

        private void Capture(TextMeshProUGUI[] lines)
        {
            Restore();
            int count = lines.Length;
            if (_rects.Length < count)
            {
                _rects = new RectTransform[count];
                _originals = new Vector2[count];
            }

            for (int i = 0; i < count; i++)
            {
                RectTransform rect = RectOf(lines[i]);
                _rects[i] = rect;
                _originals[i] = rect != null ? rect.anchoredPosition : default;
            }

            _count = count;
            _lines = lines;
            _engaged = true;
        }

        private static RectTransform RectOf(TextMeshProUGUI line) => line != null ? line.rectTransform : null;
    }
}
