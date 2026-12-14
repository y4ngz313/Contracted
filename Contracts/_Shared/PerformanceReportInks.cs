using UnityEngine;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The LGU_ report row's colour family. Under the stock look (<see cref="UsesStockInk"/>) the row draws the stock
    /// report's colour, <see cref="Stock"/>; every other colour preset reads its own palette table through the theme
    /// facade. The Hairline prefab report keeps the theme's white title and the table's accent notes. Engine-free
    /// apart from <see cref="Color"/>, so the headless fixture reads it over Core's theme state.
    /// </summary>
    internal static class PerformanceReportInks
    {
        // The stock report's colour, #FF3200: the PERFORMANCE REPORT title's colour in the game's scene.
        internal static readonly Color Stock = new Color(1f, 0.19607843f, 0f, 1f);

        // True under Color Theme Vanilla with the Vanilla or Immersive HUD theme, for every report under Hairline, and in a
        // game without Y4NGZUI.
        internal static bool UsesStockInk => UiTheme.CurrentPreset == HudColorPreset.Default;

        internal static Color Accent => UsesStockInk ? Stock : UiTheme.Accent;
        internal static Color Dim => UsesStockInk ? Stock : UiTheme.Dim;
        internal static Color Muted => UsesStockInk ? Stock : UiTheme.Muted;
        internal static Color Danger => UiTheme.Danger;
        internal static Color Panel => UiTheme.Panel;
        internal static Color White => UiTheme.White;

        /// <summary>The report title: the theme's white, or the stock colour under the stock look unless the Hairline prefab report draws it.</summary>
        internal static Color Title(bool prefab) => prefab || !UsesStockInk ? UiTheme.White : Stock;

        /// <summary>A player's Notes text: the table's accent on the Hairline prefab report, else the row's accent.</summary>
        internal static Color Note(bool prefab) => prefab ? UiTheme.Accent : Accent;

        /// <summary>
        /// The ledger reads left-to-right as quota math, so a cell's primary value is tinted by what it does to the
        /// quota rather than by which cell it sits in: the lead figure the math starts from in white, a benefit in the
        /// accent, a penalty in danger and anything else muted. Under the stock look the accent and muted inks are both the
        /// stock colour, so only the lead white and the penalty danger differ. See
        /// docs/ui-presentation/11-color-themes-and-performance.md#the-lgu_-report-row.
        /// </summary>
        internal static Color Value(ReportValence valence)
        {
            switch (valence)
            {
                case ReportValence.Lead:
                    return White;
                case ReportValence.Benefit:
                    return Accent;
                case ReportValence.Penalty:
                    return Danger;
                default:
                    return Muted;
            }
        }
    }
}
