using TMPro;
using UnityEngine;
using Y4NGZCompany.Experience.Fonts;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #2226 D2 (revising #1523 W8-A): the face a contract card text draws. Both the Vanilla card styles
    /// (Framed, Minimal, Bracket) and a theme's base card (Themed presentation) use the distance-field 3270 font
    /// with a per-text material clone carrying the HUD clock's dark drop-shadow underlay
    /// (<c>VanillaFonts.CarryHudUnderlay</c>), so text remains crisp and legible over bright moon/interior backgrounds,
    /// and Hairline continues to adopt/restore the same underlaid clone (D6). Core's plain stock face is only a
    /// fallback when no distance-field 3270 clone is available.
    /// TMP-light: ContractHudPresentationRegression links it.
    /// </summary>
    internal static class ContractHudTextFace
    {
        /// <summary>
        /// Applies the distance-field <paramref name="sdf"/> font and its per-text <paramref name="underlaidClone"/>
        /// (carrying the clock's dark drop-shadow underlay) onto <paramref name="text"/> across both Vanilla stack
        /// styles and Themed cards. Falls back to <paramref name="stockFallback"/> only when the SDF clone is absent.
        /// </summary>
        internal static bool TryApplyUnderlaid(
            TMP_Text text,
            TMP_FontAsset sdf,
            Material underlaidClone,
            in VanillaHudFace stockFallback)
        {
            if (text == null)
                return false;

            if (sdf != null && underlaidClone != null)
            {
                text.font = sdf;
                text.fontSharedMaterial = underlaidClone;
                return true;
            }

            if (stockFallback.Font != null)
            {
                stockFallback.WriteTo(text);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Alert belt label face: shares the same dark drop-shadow underlaid SDF clone rule across Vanilla card
        /// styles and themed belts alike.
        /// </summary>
        internal static bool TryApplyBeltUnderlaid(
            TMP_Text label,
            TMP_FontAsset sdf,
            Material underlaidClone,
            in VanillaHudFace stockFallback)
            => TryApplyUnderlaid(label, sdf, underlaidClone, in stockFallback);
    }
}
