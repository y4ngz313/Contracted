using System.Globalization;
using BepInEx.Bootstrap;
using TMPro;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Without Y4NGZUI, the stock control tips move straight down until their column clears the
    /// card and the belt docked under it (<see cref="ContractHudLayoutBridge.GetStackedPromptTop"/>);
    /// nothing else about them changes (<see cref="VanillaControlTipOffset"/>). With Y4NGZUI installed its
    /// prompt overlay owns the tips and reads the same reservation, so nothing here moves.
    ///
    /// <para>Measured every frame from <see cref="Update"/>, after the Contract Card mode has published this
    /// frame's reservation. The clear line is in card units down from the top of <c>_adapterRoot</c>, where the
    /// card hangs by its top-right corner (anchors and pivot (1,1), <see cref="GetSettledPosition"/>). It and
    /// the tips' top edge at their stock positions are projected to screen through their own root canvas, and
    /// <see cref="VanillaControlTipOffset.ShiftForFootprint"/> converts the footprint to a shift in the tips'
    /// parent-local units. A failed measurement leaves the frame as it was; the card no longer holding room
    /// always hands the stock positions back.</para>
    /// </summary>
    internal partial class ContractHUDManager
    {
        private const string UiPluginGuid = "com.y4ngz.ui";

        // GetWorldCorners' reused output, so measuring the tips never allocates.
        private static readonly Vector3[] TipCorners = new Vector3[4];
        private static bool? _uiPluginPresent;

        private readonly VanillaControlTipOffset _controlTipOffset = new VanillaControlTipOffset();
        private float _loggedControlTipShift = float.NaN;

        private static bool UiPluginPresent
        {
            get
            {
                _uiPluginPresent ??= Chainloader.PluginInfos != null && Chainloader.PluginInfos.ContainsKey(UiPluginGuid);
                return _uiPluginPresent.Value;
            }
        }

        /// <summary>Hands the stock tips their game positions back. Null-safe, for Contracted's teardown.</summary>
        internal static void RestoreVanillaControlTips()
        {
            ContractHUDManager manager = Instance;
            if (manager != null)
            {
                manager._controlTipOffset.Restore();
                manager.LogControlTipOffsetRestored();
            }
        }

        private void OnDisable()
        {
            _controlTipOffset.Restore();
            LogControlTipOffsetRestored();
            // A deactivated host's coroutines stop without their tails, typing ones included.
            ClearTypewriterLoop();
        }

        private void TickControlTipOffset()
        {
            // A card whose root went with its scene is not on screen, whatever room was last published.
            bool cardShowing = _isShowing && _adapterRoot != null;
            if (!VanillaControlTipOffset.ShouldEngage(UiPluginPresent, Y4NGZCompanyHost.HasTornDown, cardShowing, ContractHudLayoutBridge.GetReservedPromptTop()))
            {
                if (_controlTipOffset.IsEngaged)
                    _controlTipOffset.Restore();
                LogControlTipOffsetRestored();
                return;
            }

            HUDManager hud = HUDManager.Instance;
            TextMeshProUGUI[] lines = hud != null ? hud.controlTipLines : null;
            if (lines == null || lines.Length == 0)
            {
                _controlTipOffset.Restore();
                LogControlTipOffsetRestored();
                return;
            }

            float stackedTop = ContractHudLayoutBridge.GetStackedPromptTop();
            if (!TryMeasureControlTipCardSpace(stackedTop, out float cardTopScreenY, out float screenPerCardUnit)
                || !TryMeasureControlTipColumn(lines, out float tipTopScreenY, out float screenPerLocal))
                return;

            float shift = VanillaControlTipOffset.ShiftForFootprint(stackedTop, cardTopScreenY, screenPerCardUnit, tipTopScreenY, screenPerLocal);
            if (float.IsNaN(_loggedControlTipShift) || Mathf.Abs(shift - _loggedControlTipShift) > 0.5f)
            {
                _loggedControlTipShift = shift;
                ContractsBootstrap.Log?.LogInfo(string.Format(CultureInfo.InvariantCulture,
                    "[MoonContracts.ControlTips] offset reservedTop={0:R} stackedTop={1:R} cardTopScreenY={2:R} screenPerCardUnit={3:R} tipTopScreenY={4:R} screenPerTipLocal={5:R} shift={6:R}",
                    ContractHudLayoutBridge.GetReservedPromptTop(), stackedTop, cardTopScreenY, screenPerCardUnit, tipTopScreenY, screenPerLocal, shift));
            }

            bool wasEngaged = _controlTipOffset.IsEngaged;
            _controlTipOffset.Apply(lines, shift);
            if (wasEngaged && !_controlTipOffset.IsEngaged)
                LogControlTipOffsetRestored();
        }

        private void LogControlTipOffsetRestored()
        {
            if (float.IsNaN(_loggedControlTipShift))
                return;

            ContractsBootstrap.Log?.LogInfo("[MoonContracts.ControlTips] offset restored");
            _loggedControlTipShift = float.NaN;
        }

        /// <summary>The card space's top screen Y and screen units per card unit down to <paramref name="clearTop"/>.</summary>
        private bool TryMeasureControlTipCardSpace(float clearTop, out float topScreenY, out float screenPerCardUnit)
        {
            topScreenY = 0f;
            screenPerCardUnit = 0f;
            if (!VanillaControlTipOffset.IsFinite(clearTop) || clearTop <= 0f
                || _adapterRoot == null || !TryRootCanvasCamera(_hostCanvas, out Camera camera))
                return false;

            Rect space = _adapterRoot.rect;
            Vector3 topWorld = _adapterRoot.TransformPoint(new Vector3(space.xMax, space.yMax, 0f));
            topScreenY = RectTransformUtility.WorldToScreenPoint(camera, topWorld).y;
            Vector3 world = _adapterRoot.TransformPoint(new Vector3(space.xMax, space.yMax - clearTop, 0f));
            float clearScreenY = RectTransformUtility.WorldToScreenPoint(camera, world).y;
            screenPerCardUnit = (topScreenY - clearScreenY) / clearTop;
            return VanillaControlTipOffset.IsFinite(topScreenY) && VanillaControlTipOffset.IsFinite(clearScreenY)
                && VanillaControlTipOffset.IsFinite(screenPerCardUnit);
        }

        /// <summary>
        /// The screen Y of the tip column's top edge at the stock positions, over every line (an empty one too, so
        /// the shift holds still as tips come and go), and the screen Y one local unit of the first line's parent
        /// spans, which turns a screen gap into a shift.
        /// </summary>
        private bool TryMeasureControlTipColumn(TextMeshProUGUI[] lines, out float topScreenY, out float screenPerLocal)
        {
            topScreenY = float.MinValue;
            screenPerLocal = 0f;

            // The lines share the vanilla HUD canvas; an inactive line resolves no canvas of its own.
            Canvas canvas = null;
            for (int i = 0; i < lines.Length && canvas == null; i++)
            {
                if (lines[i] != null)
                    canvas = lines[i].canvas;
            }
            if (!TryRootCanvasCamera(canvas, out Camera camera))
                return false;

            bool scaled = false;
            for (int i = 0; i < lines.Length; i++)
            {
                TextMeshProUGUI line = lines[i];
                if (line == null)
                    continue;

                RectTransform rect = line.rectTransform;
                Transform parent = rect.parent;
                if (parent == null)
                    return false;

                // Measure where the game put the line, not where this offset holds it, so the shift never
                // feeds back into its own measurement.
                float restoreY = _controlTipOffset.TryGetOriginal(i, rect, out Vector2 original)
                    ? original.y - rect.anchoredPosition.y
                    : 0f;
                Vector3 restore = parent.TransformVector(new Vector3(0f, restoreY, 0f));
                rect.GetWorldCorners(TipCorners);
                // Corners 1 and 2 are the top edge; the tilt lifts one of them higher.
                float top = Mathf.Max(
                    RectTransformUtility.WorldToScreenPoint(camera, TipCorners[1] + restore).y,
                    RectTransformUtility.WorldToScreenPoint(camera, TipCorners[2] + restore).y);
                topScreenY = Mathf.Max(topScreenY, top);

                if (!scaled)
                {
                    Vector3 local = rect.localPosition + new Vector3(0f, restoreY, 0f);
                    float baseY = RectTransformUtility.WorldToScreenPoint(camera, parent.TransformPoint(local)).y;
                    screenPerLocal = RectTransformUtility.WorldToScreenPoint(camera, parent.TransformPoint(local + Vector3.up)).y - baseY;
                    scaled = true;
                }
            }

            return scaled && VanillaControlTipOffset.IsFinite(topScreenY) && VanillaControlTipOffset.IsFinite(screenPerLocal);
        }

        /// <summary>
        /// The camera a root canvas projects through: none for ScreenSpaceOverlay, its world camera otherwise. False
        /// without a canvas, or for a camera canvas that has no camera.
        /// </summary>
        private static bool TryRootCanvasCamera(Canvas canvas, out Camera camera)
        {
            camera = null;
            if (canvas == null)
                return false;

            Canvas root = canvas.rootCanvas;
            if (root == null)
                return false;
            if (root.renderMode == RenderMode.ScreenSpaceOverlay)
                return true;

            camera = root.worldCamera;
            return camera != null;
        }
    }
}
