using System;
using UnityEngine;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Every tunable number the bottom-row ledger lays out with: the row placement, the cell
    /// solver and the per-band text builder all read them here, so the row resizes in one place.
    /// Nothing here is a color - hues come from <see cref="UiTheme"/> only.
    /// </summary>
    internal static class ReportLayout
    {
        // --- Row band -------------------------------------------------------------
        // The row grows DOWNWARD from the top of the measured vanilla bottom band into
        // the panel's lower margin. It must never grow upward: the vanilla animator owns
        // the player name/checkmark boxes directly above and we do not move them.
        internal const float RowHeightMin = 56f;
        internal const float RowHeightMax = 110f;
        internal const float RowWidthMin = 160f;
        internal const float RowWidthMax = 1200f;
        internal const float RowTopPadding = 2f;
        internal const float RowPanelBottomPadding = 4f;
        // The row is inset from the measured band plate on all four sides, so every cell
        // frame sits visibly inside the drawn art instead of on or just past its edges. The
        // insets are fractions of the plate (with a floor in units) so More Company's wider
        // panel keeps the proportion, and the row height is capped to the inset plate -
        // RowHeightMin is the fallback path's floor, not permission to overshoot the art.
        internal const float RowPlateInsetXFraction = 0.035f;
        internal const float RowPlateInsetXMin = 8f;
        internal const float RowPlateInsetYFraction = 0.12f;
        internal const float RowPlateInsetYMin = 4f;
        // There is deliberately no "widen the row when the panel is narrow" knob. The row
        // is exactly the panel's width; when the panel is narrower than the cells would
        // like, the cells shrink to fit, so the strip never hangs outside the report.

        // --- Vanilla stat grid ----------------------------------------------------
        // The row lines up with the grid vanilla draws: EndgameStats/Lines, a Simple Image of the
        // endgameStatsBoxes sheet over a 559x411.5 rect at (-1,-10). Pixels measured with PIL (alpha > 16) on
        // AssetRipperOutput/ExportedProject/Assets/Texture2D/endgameStatsBoxes.png, 964x864, columns left to right
        // and rows top-down as the PNG stores them. An edge past the last opaque pixel is exclusive. The
        // placement maps each one through the Image's rect (PerformanceReportCellLayout.SheetColumnToLocalX and
        // SheetRowToLocalY); the local units quoted are the vanilla rect's, in EndgameStats.
        internal const float GridSheetWidthPixels = 964f;
        // Opaque columns 88..854: the outer edges of the player rows' boxes, local x -229.47 and +215.29.
        internal const float GridLeftPixel = 88f;
        internal const float GridRightPixel = 855f;
        // Player row 4 is rows 504..606: the row never rises above its bottom edge, local y -93.35.
        internal const float GridSlotBottomPixel = 607f;
        // The COLLECTED/GRADE block under the player rows, rows 647..769: local y -112.40 to -170.98. The cells and
        // the footer line are centred in it, which keeps them on endgameStatsBG.png's bottom band (rows 633..787,
        // local y -105.73 to -179.55).
        internal const float GridBlockTopPixel = 647f;
        internal const float GridBlockBottomPixel = 770f;

        // --- Cell block -----------------------------------------------------------
        // The cells span the row, always. CellWidthPerRowHeight * CellWidthScale
        // is the cell's ASPECT - its width per unit of its own height - not its width:
        // PerformanceReportCellLayout divides the row's width between the cells and lets
        // that aspect cap the height instead. On the vanilla grid the block is shorter than
        // that aspect asks for, so the block sets the height.
        internal const float CellWidthPerRowHeight = 0.92f;
        internal const float CellWidthScale = 1.45f;
        // Five equal cells, one gap between each pair: the 15 sheet pixels between a vanilla player row's
        // two boxes (columns 341..355 of endgameStatsBoxes.png, between the boxes at 88..340 and 356..519), at the
        // sheet's 559/964 units per pixel.
        internal const float CellGap = 8.7f;
        internal const float CellGapMaxRowHeightFraction = 0.2f;
        // Gaps never take more than this share of the row's width: on a narrow panel the
        // width belongs to the cells, not to the air between them.
        internal const float CellGapMaxRowWidthFraction = 0.22f;
        internal const float CellVerticalMarginMin = 2f;
        internal const float CellVerticalMarginRowFraction = 0.04f;

        internal static float CellWidthForRowHeight(float rowHeight)
        {
            return Mathf.Max(1f, rowHeight) * CellWidthPerRowHeight * CellWidthScale;
        }

        /// <summary>
        /// The numbers above handed to the pure solver. CellWidthForRowHeight(1f) IS the
        /// aspect, so the ratio keeps exactly one definition.
        /// </summary>
        internal static readonly ReportCellLayoutTuning CellLayout = new ReportCellLayoutTuning(
            cellWidthPerCellHeight: CellWidthForRowHeight(1f),
            gap: CellGap,
            gapMaxRowHeightFraction: CellGapMaxRowHeightFraction,
            gapMaxRowWidthFraction: CellGapMaxRowWidthFraction,
            verticalMarginMin: CellVerticalMarginMin,
            verticalMarginRowFraction: CellVerticalMarginRowFraction);

        // --- Cell anatomy (normalized inside one cell) ----------------------------
        // Two bands, the heading above the value, at fixed sizes in the report's 3270 face
        // (3270-Regular SDF: ascent 72, descent -18 at point size 90, so a line is exactly its font size tall).
        // TMP drops a line that is taller than its rect, so each band is at least as tall as its type on the
        // vanilla grid's cell (39.58 units: the block's 58.58 less FooterReserve and the 2-unit margins): the
        // heading band is 11.87 units for 11-unit type, the value rect 23.75 for the 22.4-unit grade letter.
        // The value stands on PrimaryMinY: TMP's Baseline alignment puts the baseline at the centre of its rect, so
        // the value rect is mirrored below it, and the grade letter's cap line (0.6 em) stays under the heading.
        internal const float BandInsetX = 0.10f;
        internal const float HeadingMinY = 0.64f;
        internal const float HeadingMaxY = 0.94f;
        internal const float PrimaryMinY = 0.32f;
        internal const float PrimaryMaxY = 0.62f;

        // The type is one family: headings 11, every value 14, the grade letter 1.6 times a value, the
        // optional-objective footer 14. Nothing autosizes below a heading.
        internal const float HeadingFontSize = 11f;
        internal const float PrimaryFontSize = 14f;
        internal const float GradeToValueFontRatio = 1.6f;
        internal const float GradeFontSize = PrimaryFontSize * GradeToValueFontRatio;
        internal const float FooterFontSize = 14f;
        internal const float TextAutoSizeMin = HeadingFontSize;

        // --- Footer ---------------------------------------------------------------
        // The footer lines under the cells. The row keeps FooterReserve below itself whether or not a footer shows,
        // so the cells sit at one height; the line's rect is FooterReserve - FooterGap = 14 units, its font size. On
        // the vanilla grid the cells and the footer fill the 58.58-unit COLLECTED block (43.58 + 15) and leave the
        // gap at CellGap: CellGapMaxRowHeightFraction of a 43.58-unit row is 8.72.
        // One line per footer line, each a further FooterReserve down. The block has room for exactly the
        // cells and one line (a second would leave the cells under the ~41 units their type needs), so the later
        // lines hang below it, past the panel's bottom band, and never move or shrink the cells
        // (PerformanceReportCellLayout.PlaceRowInBlock); PerformanceReportCells.MaxFooterLines bounds the stack.
        internal const float FooterGap = 1f;
        internal const float FooterReserve = 15f;

        // The revised-quota cell keeps its up/down arrow beside the primary value, centred on its cap height.
        internal const float RevisedQuotaPrimaryMaxX = 0.74f;
        internal static readonly Vector2 RevisedQuotaArrowAnchorMin = new Vector2(0.78f, 0.30f);
        internal static readonly Vector2 RevisedQuotaArrowAnchorMax = new Vector2(0.94f, 0.56f);

        // --- Row surfaces ---------------------------------------------------------
        // The opaque scrub mask hides the vanilla CRT art behind the row, so the strip
        // has to draw the scanline wash itself or it reads as a hole in the panel.
        internal const float ScanlineOverlayAlpha = 0.16f;
        internal const float BackingOpacityMultiplier = 0.94f;

        // --- Notes column ---------------------------------------------------------
        // One fixed size in the Notes label's own fontSize units. Autosize is off: the
        // Notes compose to what fits at this size, and the type never shrinks to make room.
        // Measured on the report font (IBM 3270 SDF, sharedassets3.assets pathID 34515) through
        // TMP's layout: at 10 a character is 5.25 units, so the reclaimed 172.7-unit rect holds 32
        // a line and a 19-character label with a five-digit amount (31 characters) stays on one
        // line. A line is 10.45 units after a 10-unit first one at spacing -4.5, so the heading and
        // the three lines a slot writes at most take 45.35 units with the bottom
        // margin, inside the vanilla slot's 55.83 after the top reclaim. The bottom edge never
        // moves (ReclaimedNoteRect), so a label never reaches into another player's slot.
        internal const float NoteFontSize = 10f;
        internal const float NoteLineSpacing = -4.5f;
        internal const float NoteRectSideReclaim = 2f;
        internal const float NoteRectTopReclaim = 5f;
        // The bottom edge is never reclaimed, and the label keeps a margin inside it, so
        // the last wrapped line cannot land on the vanilla box's boundary rule.
        internal const float NoteBottomMargin = 4f;
        // Ceiling on how far the reclaim may move an edge away from the label's own
        // authored offsets. It bounds the delta, not the absolute offset: the label's
        // starting inset is whatever the game (or another HUD mod) authored, and clamping
        // the absolute value would drag a legitimately larger inset back to this number.
        internal const float NoteRectMaxReclaim = 8f;
        // The vanilla note rects overhang the drawn panel the way the BGBoxes rect does, and
        // a wrapped line may run to the rect, so every note label's right edge is pulled back
        // to this margin inside the drawn panel once the panel has been measured.
        internal const float NotePanelRightMargin = 6f;

        /// <summary>
        /// Whether the note clamp pulls a label spanning [<paramref name="minX"/>,
        /// <paramref name="maxX"/>] back to <paramref name="limitX"/>: it reaches more than half a
        /// unit past the limit and starts left of it. A label that starts past the limit cannot be
        /// pulled back without inverting its rect; it stays where the game put it.
        /// </summary>
        internal static bool NoteClampPullsBack(float minX, float maxX, float limitX)
        {
            return maxX - limitX > 0.5f && minX < limitX;
        }

        /// <summary>
        /// A Notes label's offsets after the reclaim, from the offsets the game gave
        /// it (offsetMin as the min corner, offsetMax as the max corner). Both sides widen by
        /// <see cref="NoteRectSideReclaim"/> and the top rises by <see cref="NoteRectTopReclaim"/>,
        /// each capped at <see cref="NoteRectMaxReclaim"/>. The bottom edge stays where it was, so
        /// the label never reaches into the slot below.
        /// </summary>
        internal static ReportRect ReclaimedNoteRect(ReportRect vanilla)
        {
            float side = Math.Min(NoteRectSideReclaim, NoteRectMaxReclaim);
            float top = Math.Min(NoteRectTopReclaim, NoteRectMaxReclaim);
            return new ReportRect(vanilla.MinX - side, vanilla.MinY, vanilla.MaxX + side, vanilla.MaxY + top);
        }

        // --- Row screen margin ----------------------------------------------------
        // The bottom row keeps this margin inside the camera viewport at both edges.
        internal const float RowScreenMargin = 24f;

        // --- Measured bounds ------------------------------------------------------
        // A measured rect wider or taller than this, in its root's units, is a broken
        // measure rather than a layout: 4096 units, or eight root sizes when that is more.
        internal static float MaxReasonableSpan(float rootWidth, float rootHeight)
        {
            return Mathf.Max(4096f, Mathf.Max(Mathf.Max(1f, rootWidth), Mathf.Max(1f, rootHeight)) * 8f);
        }

        // Every comparison with NaN is false, so a NaN width, height or span is never reasonable.
        internal static bool IsReasonableSpan(float width, float height, float maxSpan)
        {
            return width > 1f
                && height > 1f
                && width <= maxSpan
                && height <= maxSpan;
        }
    }

    /// <summary>An axis-aligned rect in one root's units, for the pure layout rules.</summary>
    internal readonly struct ReportRect
    {
        internal readonly float MinX;
        internal readonly float MinY;
        internal readonly float MaxX;
        internal readonly float MaxY;

        internal ReportRect(float minX, float minY, float maxX, float maxY)
        {
            MinX = minX;
            MinY = minY;
            MaxX = maxX;
            MaxY = maxY;
        }
    }
}
