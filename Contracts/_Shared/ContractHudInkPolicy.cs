using UnityEngine;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1523 W7-F, S1. Which ink the contract card draws in. Engine-free so the headless fixture runs it over Core's
    /// theme state: ContractUiTheme hands it the vanilla clock's colour, read only while a theme keeps its own ink.
    /// </summary>
    internal static class ContractHudInkPolicy
    {
        /// <summary>
        /// True while a non-Vanilla HUD theme draws. Core forces the effective colour preset to
        /// <see cref="HudColorPreset.Default"/> under every such theme, so no preset repaints its clock and the card
        /// keeps the ink that theme drew before W7-F.
        /// </summary>
        internal static bool KeepsThemeInk => UiThemeState.CurrentHudTheme != HudTheme.Vanilla;

        /// <summary>
        /// The card ink. Under the Vanilla HUD theme it is the effective preset's palette accent in every preset: the
        /// Vanilla preset (<see cref="HudColorPreset.Default"/>) resolves to the Vanilla table, whose accent is the
        /// stock HUD's own orange, and Green and Blue to their own tables. While a theme keeps its own ink it
        /// is <paramref name="clock"/>'s RGB at the accent's alpha, or the accent when there is no clock.
        /// </summary>
        internal static Color Resolve(Color? clock)
        {
            Color accent = UiTheme.Accent;
            if (!KeepsThemeInk || !clock.HasValue)
                return accent;

            Color ink = clock.Value;
            ink.a = accent.a;
            return ink;
        }
    }
}
