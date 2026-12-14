using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.Contracts._Shared
{
    internal static class ContractUiTheme
    {
        internal const float HudSymbolThickness = 2f;
        private static Transform _frameClock;
        private static Image _clockFrame;
        private static float _nextFrameProbe;

        // The vanilla scene's TimeNumber is directly beneath Box (the sliced Image).
        // Never select the first matching sprite in ProfitQuota: it contains other boxes.
        internal static Image ClockFrame
        {
            get
            {
                var hud = HUDManager.Instance;
                var clock = hud != null && hud.clockNumber != null ? hud.clockNumber.transform : null;
                if (clock != _frameClock)
                {
                    _frameClock = clock;
                    _clockFrame = null;
                    _nextFrameProbe = 0f;
                }
                if (_clockFrame == null && clock != null && Time.unscaledTime >= _nextFrameProbe)
                {
                    _nextFrameProbe = Time.unscaledTime + 1f;
                    for (var parent = clock.parent; parent != null && parent != hud.HUDContainer; parent = parent.parent)
                    {
                        var candidate = parent.GetComponent<Image>();
                        if (candidate != null && candidate.sprite != null
                            && candidate.sprite.name == "DialogueBoxSimple" && candidate.type == Image.Type.Sliced)
                        {
                            _clockFrame = candidate;
                            break;
                        }
                    }
                }
                return _clockFrame;
            }
        }

        /// <summary>
        /// The card frame's ink. Under Vanilla it is <see cref="HudAccent"/>, so the frame, text and glints stay one
        /// orange. Another HUD theme keeps the clock frame's tint: Core forces the effective
        /// colour preset to Default under every such theme, so no preset repaints that frame.
        /// </summary>
        internal static Color HudFrame
        {
            get
            {
                if (UiThemeState.CurrentHudTheme == HudTheme.Vanilla)
                    return HudAccent;

                var frame = ClockFrame;
                if (frame != null)
                {
                    Color tint = frame.color;
                    tint.a = HudAccent.a;
                    return tint;
                }

                return HudAccent;
            }
        }

        internal static UiColorTheme CurrentTheme => UiTheme.CurrentTheme;

        /// <summary>
        /// The card's ink (<see cref="ContractHudInkPolicy"/>): under the Vanilla HUD theme the effective
        /// colour preset's palette accent, so the Vanilla preset draws the Vanilla table's accent, the stock HUD's own
        /// orange; Hairline keeps the clock ink. Read every frame: allocation-free, and the clock is
        /// read only while a theme keeps its own ink.
        /// </summary>
        internal static Color HudAccent
        {
            get
            {
                var hud = ContractHudInkPolicy.KeepsThemeInk ? HUDManager.Instance : null;
                var clock = hud != null ? hud.clockNumber : null;
                return ContractHudInkPolicy.Resolve(clock != null ? clock.color : (Color?)null);
            }
        }

        internal static string HudAccentHex => "#" + ColorUtility.ToHtmlStringRGBA(HudAccent);

        internal static Color AccentDim => UiTheme.Palette.Dim;

        internal static Color Border => UiTheme.Palette.Border;

        internal static Color White => UiTheme.Palette.White;

        internal static Color Muted => UiTheme.Palette.Muted;

        internal static Color Warning => UiTheme.Palette.Warning;

        internal static Color Danger => UiTheme.Palette.Danger;

        internal static string AccentHex => UiTheme.Palette.AccentHex;
        internal static string DimHex => UiTheme.Palette.DimHex;
        internal static string WhiteHex => UiTheme.Palette.WhiteHex;
        internal static string WarningHex => UiTheme.Palette.WarningHex;
        internal static string DangerHex => UiTheme.Palette.DangerHex;

        /// <summary>The palette white at the dim accent's opacity (<see cref="AccentDim"/>.a): the stack's sub rows.</summary>
        internal static string DimWhiteHex => "#" + ColorUtility.ToHtmlStringRGBA(UiPalette.WithAlpha(White, AccentDim.a));

        /// <summary>
        /// The Vanilla card styles' inks for the stack composer. Builds five hex strings, so the card caches
        /// it and rebuilds it on a preset change, never per frame.
        /// </summary>
        // B7-F9: brighter danger ink for dark HUD card rows so 3rd-line fault/status alerts stay readable.
        internal const string HudDangerHex = "#FF5A4EFF";

        internal static ContractHudStackInks StackInks()
            => new ContractHudStackInks(HudAccentHex, WhiteHex, DimHex, DimWhiteHex, HudDangerHex);

        /// <summary>
        /// The card's colour sources. Always the Vanilla look; a HUD theme takes the card
        /// over only through its package's ContractCard renderer (ContractHudThemeBinding).
        /// </summary>
        internal static ContractHudCardLook CardLook => ContractHudSkinPolicy.CardLook;

        /// <summary>The colour of a card role: the members above, unchanged.</summary>
        internal static Color Role(ContractHudColorRole role)
        {
            switch (role)
            {
                case ContractHudColorRole.HudFrame: return HudFrame;
                case ContractHudColorRole.AccentDim: return AccentDim;
                case ContractHudColorRole.Warning: return Warning;
                case ContractHudColorRole.Danger: return Danger;
                default: return HudAccent;
            }
        }

        /// <summary><see cref="Role"/> as a TextMeshPro colour literal: the existing hex members.</summary>
        internal static string RoleHex(ContractHudColorRole role)
        {
            switch (role)
            {
                case ContractHudColorRole.AccentDim: return DimHex;
                case ContractHudColorRole.Warning: return WarningHex;
                case ContractHudColorRole.Danger: return DangerHex;
                case ContractHudColorRole.HudFrame: return "#" + ColorUtility.ToHtmlStringRGBA(HudFrame);
                default: return HudAccentHex;
            }
        }
    }
}
