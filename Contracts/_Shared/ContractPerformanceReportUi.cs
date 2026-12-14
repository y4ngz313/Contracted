using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Experience.Fonts;
using Y4NGZCompany.Experience.UITheme;
using Y4NGZCore.Diagnostics;
namespace Y4NGZCompany.Contracts._Shared
{

    /// <summary>What one step of the round-end report apply achieved.</summary>
    internal enum PerformanceReportApplyResult
    {
        /// <summary>Nothing is half-built; try again next frame (counts against the retry budget).</summary>
        NotReady,
        /// <summary>Part of the report is built, hidden; run the next stage next frame.</summary>
        InProgress,
        /// <summary>The report is on screen, or there was nothing to apply.</summary>
        Applied,
    }

    internal static partial class ContractPerformanceReportUi
    {
        private const string RowName = PerformanceReportCustomSubtree.RowName;
        // Every mod-owned object under the row is re-colored by name in
        // ApplyActiveReportTheme, so a new object needs its name known there or it keeps the
        // hue it was born with when the player switches theme mid-report.
        private const string CellFrameNamePrefix = "LGU_QuotaReportCellFrame_";
        private const string CellTextNamePrefix = "LGU_QuotaReportCellText_";
        private const string HeadingTextName = "Heading";
        private const string PrimaryTextName = "Primary";
        // The optional-objective line under the row; re-colored with the headings.
        private const string FooterTextName = "LGU_QuotaReportFooter";
        // The row's own scanline wash and the distressed cell frame. Both are Images
        // under the row, so both have to be named here for ApplyActiveReportTheme to find.
        private const string ScanlineOverlayName = "LGU_QuotaReportScanlineOverlay";
        // The row's background is one of two objects. Preferred is a clone of the
        // vanilla panel graphic itself - the strip is then literally the panel, continued,
        // and follows the source's live color so the vanilla animator's fade and any theme
        // retint of the panel carry over. The opaque scrub is the fallback when no panel
        // graphic could be identified. Only the scrub is re-colored by the theme pass; the
        // clone mirrors its source instead.
        private const string VanillaBottomScrubName = "LGU_QuotaReportVanillaBottomScrub";
        private const string VanillaPanelCloneName = "LGU_QuotaReportVanillaPanelClone";
        private const string CellFrameSliceName = "Frame";
        // Named here for the same reason as everything above - the revised
        // quota's direction arrow is re-colored by name in ApplyActiveReportTheme.
        private const string DirectionArrowUpName = "FinalQuotaDirectionArrowUp";
        private const string DirectionArrowDownName = "FinalQuotaDirectionArrowDown";
        private const string FinalQuotaArrowUpIcon = "FinalQuotaArrowUp";
        private const string FinalQuotaArrowDownIcon = "FinalQuotaArrowDown";
        private const float ReportClosedAnimatorNormalizedTime = 0.99f;
        private const float PostXpDaysLeftBufferSeconds = 1.5f;
        // How long the HUD chrome stays held once the XP window hands the screen back.
        private const float XpWindowCloseChromeHoldSeconds = 0.75f;
        private const float DaysLeftPopupHudChromeHoldSeconds = 4f;
        private const string VanillaEndgameStatsStateName = "EndgameStats";
        private const string VanillaEndgameStatsChallengeStateName = "EndgameStatsChallenge";
        private const string VanillaEndgameStatsDisplayTriggerName = "displayStats";
        private const string VanillaEndgameStatsDisplayChallengeTriggerName = "displayStatsChallenge";
        internal const string VanillaEndgameStatsPenaltyTriggerName = "displayPenalty";
        // The vanilla fines panel state; days left waits for it to finish playing.
        private const string VanillaEndgameFinesStateName = "FinesUI";

        // Every hue of the row is a PerformanceReportInks lookup: the stock report colour under the stock look
        // (Color Theme Vanilla, a game without Y4NGZUI, and every report under Hairline), the palette's slots under
        // Green, Blue, Signal and Mint. The stock report text around the row stays stock.
        private static Color NeutralColor => PerformanceReportInks.Accent;
        private static Color ActiveColor => Color.Lerp(PerformanceReportInks.Accent, PerformanceReportInks.White, 0.22f);
        private static Color PanelColor
        {
            get
            {
                Color color = PerformanceReportInks.Panel;
                color.a = 0f;
                return color;
            }
        }
        private static Color VanillaBottomRowScrubColor
        {
            get
            {
                Color color = PerformanceReportInks.Panel;
                color.a = 1f;
                return color;
            }
        }
        private static Color VanillaBottomRowRuleColor => UiPalette.WithAlpha(PerformanceReportInks.Dim, 0.38f);

        // The row's structural ink: the cell headings, the footer and the scanline wash.
        // None is a value, so none carries a valence.
        private static Color CellChromeColor => PerformanceReportInks.Dim;

        // An arrow pointing up is the quota rising, which is the row's Penalty sign; down is
        // Benefit. Derived from the glyph's own direction so the theme pass can re-resolve it
        // from the object's name alone, with no per-image box lookup.
        private static Color DirectionArrowColor(bool pointsUp) =>
            PerformanceReportInks.Value(pointsUp ? ReportValence.Penalty : ReportValence.Benefit);

        private static readonly List<GameObject> HiddenVanillaBottomRowObjects = new List<GameObject>();
        // The stock rows past the fourth a report sequence hid (StockPlayerRows); shown again by ShowHiddenStockRows.
        private static readonly List<GameObject> HiddenStockRowObjects = new List<GameObject>();
        // The arrow sprites are white, embedded in the DLL and loaded on first use; the image tints them.
        private static Sprite _finalQuotaIncreaseArrowSprite;
        private static Sprite _finalQuotaDecreaseArrowSprite;
        // The one owner of the report-to-XP hand-off: report open, hold, the XP window and
        // the queued XP call. ShouldHoldXpPresentation and IsRoundEndPresentationActive read it.
        internal static readonly ReportXpHandoff XpHandoff = new ReportXpHandoff(
            message => ContractsBootstrap.Log?.LogInfo(message),
            message => ContractsBootstrap.Log?.LogWarning(message));
        // The report's hold on the endgame stats animator's speed; every release goes through ReleaseEndgameStatsSpeed.
        internal static readonly EndgameStatsSpeedHold EndgameStatsSpeed = new EndgameStatsSpeedHold();
        // The report's and XP box's hold on the active HUD theme's round-end renderers.
        // Subscribed at plugin start and released at Contracted's teardown (Plugin).
        internal static readonly ContractRoundEndThemeBinding RoundEndTheme = new ContractRoundEndThemeBinding(
            message => ContractsBootstrap.Log?.LogWarning(message),
            OnReportPresentationChanged);
        // The newest close's RunXpHandoff; an older run sees a different number and stops.
        private static int _xpHandoffRun;
        // Each Notes label's text as the report found it, "Notes:" heading included:
        // vanilla's, or another mod's (Coroner) that wrote first. Dropped in Restore.
        private static string[] _foreignPlayerNotes;
        private static HUDManager _foreignPlayerNotesHud;
        // The applied report's PlayerNotes, kept so Upgrades' late Notes write composes
        // a slot from the same Company block the report did. Dropped in Restore.
        private static IReadOnlyList<string> _companyNoteBlocks;
        // The themed report's publication buffers, by stock slot: each owned label's text and its composed lines.
        private static string[] RoundEndNotes = new string[HudPrefabContract.RoundEndPath.RowCount];
        private static IReadOnlyList<HudRoundEndNoteLine>[] RoundEndNoteLines =
            new IReadOnlyList<HudRoundEndNoteLine>[HudPrefabContract.RoundEndPath.RowCount];
        // Each stock slot's Notes as ApplyNoteRow last composed them, by slot, with their XP. Dropped in Restore.
        private static readonly List<ContractComposedNotes> ComposedNotes = new List<ContractComposedNotes>();
        private static float _delayDaysLeftUntilRealtime;
        private static float _suppressRoundEndHudChromeUntilRealtime;
        // Set by HandBackXpWindow whenever it released a slowed report speed hold, written back or not: while it is set,
        // a queued days-left popup keeps the HUD chrome hidden through the report's own gates (HoldChromeWhileDaysLeftQueued).
        private static bool _holdChromeForQueuedDaysLeft;
        private static Coroutine _tooltipRestoreCoroutine;
        private static bool _tooltipRestoreRunning;
        // How long the keep-alive tolerates a missing HUDManager before it decides
        // the round-end presentation is never coming back and hands the HUD over.
        private const float HudMissingKeepAliveGiveUpSeconds = 2f;
        // What the report hides of the gameplay HUD, and the gate over it, Y4NGZUI's During Landing, Takeoff
        // And Report read through ContractReportHudSetting.HidesHud (the claim lists live there).
        private static readonly ContractReportHudHold ReportHudHold = new ContractReportHudHold();
        private static bool _themeSubscribed;

        // The lookups below are polled from per-frame gates for the whole round-end presentation
        // (the XP hand-off's level-box check and the days-left wait), so each is resolved once and
        // held by reference. Unity's == reports a destroyed object as null, so a scene change
        // re-resolves on its own; a miss is retried on an interval rather than every frame,
        // which is what bounds the cost when the object genuinely does not exist yet.
        private const float RoundEndLookupRetrySeconds = 0.5f;
        private static bool _keepAliveStopFailureLogged;
        private static RectTransform _cachedLevelUpBox;
        private static float _levelUpBoxLookupRetryAtRealtime;
        private static readonly List<RectTransform> CachedUpgradeTokenStrips = new List<RectTransform>();
        private static float _upgradeTokenStripLookupRetryAtRealtime;

        private static RectTransform _activeReportRow;
        private static TMP_Text _activeReportTitle;
        // The vanilla panel graphic the row measured itself against and clones for its
        // own fill. Resolved per apply, dropped in Restore.
        private static Graphic _vanillaPanelGraphic;
        private static ReportBackingOpacity _reportBackingOpacity;
        // Where the vanilla panel art's lower band plate (the COLLECTED/GRADE band) is
        // drawn, in report-root units, for the report being shown. Null when the panel art
        // could not be measured; the row then falls back to rect-based placement.
        private static VanillaBandPlacement? _vanillaPanelBand;
        // The drawn panel's bounds in report-root units, kept so the note labels can be
        // clamped inside the art after the row has been placed.
        private static LocalRectBounds? _vanillaPanelBounds;
        // The measured art the band came from, kept for the outline-sheet trim below.
        private static PerformanceReportSurfaceSprites.VanillaPanelArt? _vanillaPanelArt;
        private static float _vanillaPanelSpriteHeight;

        // The vanilla outline sheet (`EndgameStats/Lines`) bakes the COLLECTED box and
        // the GRADE label into the same image as the player boxes, and the panel plate under
        // them is translucent, so nothing drawn on top can hide them. Instead the sheet is
        // swapped for a copy cut off at the band's top edge and its rect shrunk by the same
        // amount, which leaves the player boxes exactly where vanilla draws them and the
        // band bare for the row. Restored on every Restore.
        private static Image _trimmedOutlineSheet;
        private static Sprite _trimmedOutlineSheetOriginalSprite;
        private static Sprite _trimmedOutlineSheetSprite;
        // Objects the suppressor has had to re-hide this report, each logged once.
        private static readonly HashSet<GameObject> ReassertedVanillaBottomRowObjects = new HashSet<GameObject>();
        private static Vector2 _trimmedOutlineSheetOriginalSizeDelta;
        private static Vector2 _trimmedOutlineSheetOriginalAnchoredPosition;
        private static bool OutlineSheetTrimmed => _trimmedOutlineSheet != null;

        private struct VanillaBandPlacement
        {
            internal float MinX;
            internal float MaxX;
            /// <summary>Top edge of the band plate.</summary>
            internal float TopY;
            /// <summary>Lowest edge at which the band still spans its full width (above the slant).</summary>
            internal float FullBottomY;
            /// <summary>Lowest drawn edge of the band, slant included.</summary>
            internal float ArtBottomY;
            internal float Width => MaxX - MinX;
            internal float CenterX => (MinX + MaxX) * 0.5f;
        }

        // The vanilla stat grid the row fits, in report-root units (TryGetVanillaGridPlacement).
        private struct VanillaGridPlacement
        {
            /// <summary>The grid's outer left and right edges.</summary>
            internal float MinX;
            internal float MaxX;
            /// <summary>Bottom edge of the fourth player row's box.</summary>
            internal float SlotBottomY;
            /// <summary>Top and bottom edges of the COLLECTED box the row replaces.</summary>
            internal float BlockTopY;
            internal float BlockBottomY;
        }
        // One EndgameStats hierarchy dump per report, at Debug. It is what lets the
        // vanilla art lookups be corrected from a single run instead of guessed at.
        private static bool _hierarchyDumped;
        // A primary value is colored by what it does to the quota, which the label's
        // own name cannot say. The live row keeps the value->box link so a theme change can
        // re-derive the valence hue instead of flattening every label to one color.
        private static readonly Dictionary<TMP_Text, ContractPerformanceReportBox> ActiveReportPrimaryValues =
            new Dictionary<TMP_Text, ContractPerformanceReportBox>();
        private static readonly Vector3[] XpPopupWorldCorners = new Vector3[4];

        internal static bool IsRoundEndPresentationActive =>
            XpHandoff.OwnsScreen
            || Time.realtimeSinceStartup < _suppressRoundEndHudChromeUntilRealtime;

        // The stages of one report's assembly, in the order the round-end retry runs
        // them one per frame. Only the Notes label text changes on screen before ShowStage.
        private const int CellsStage = 1;
        private const int NotesStage = 2;
        private const int ShowStage = 3;

        /// <summary>
        /// A report part-way through its assembly. The round-end retry builds the report
        /// across frames under a row hidden by a CanvasGroup; the Notes labels have their
        /// own frame before the reveal frame. References are held directly between
        /// frames: the row is never found again by name, because Destroy is deferred and the name
        /// can still resolve to a dying row.
        /// </summary>
        private sealed class StagedReportAssembly
        {
            internal HUDManager Hud;
            internal ContractPerformanceReportData Report;
            internal int NextStage;
            internal TextMeshProUGUI TitleText;
            internal RectTransform CanvasRoot;
            internal RectTransform ReportRoot;
            internal RectTransform Row;
            internal CanvasGroup RowHider;
            internal TextMeshProUGUI TextTemplate;
            internal IReadOnlyList<ContractPerformanceReportBox> Boxes;
            internal bool PlacedFromVanillaBottomRow;
            internal List<AnimatedAmount> Animated;
            // The row's footer lines (one text each), built hidden with the cells; empty when the
            // report has none.
            internal TextMeshProUGUI[] FooterTexts;
            // The row children the cell stage built. The final stage adds the row fill and moves
            // these back behind it, so the fill sits under the cells.
            internal Transform[] CellObjects;
            // Set once a stage starts changing what is on screen (the Notes labels, from the Notes stage).
            internal bool Showing;
        }

        private static readonly PerformanceReportWindow<StagedReportAssembly> ReportWindow =
            new PerformanceReportWindow<StagedReportAssembly>(PerformanceReportSpriteWarmup.Shared);
        private static readonly PerformanceReportAssemblyTiming AssemblyTiming = new PerformanceReportAssemblyTiming();

        /// <summary>
        /// Why the last stage returned NotReady, in words a player can report. The round-end retry names
        /// it when it gives up on the report.
        /// </summary>
        internal static string NotReadyCause { get; private set; }

        private const string HierarchyChangedCause = "the end-of-round screen changed while the report was being built";

        private static PerformanceReportApplyResult NotReady(string cause)
        {
            NotReadyCause = cause;
            return PerformanceReportApplyResult.NotReady;
        }

        /// <summary>
        /// Builds the whole report in one call. The debug preview's entry; the round end steps
        /// through <see cref="TryApplyStage"/> one frame at a time instead.
        /// </summary>
        internal static bool TryApply(HUDManager hud, ContractPerformanceReportData report)
        {
            try
            {
                PerformanceReportApplyResult result;
                do
                    result = TryApplyStage(hud, report, 0.0);
                while (result == PerformanceReportApplyResult.InProgress);
                return result == PerformanceReportApplyResult.Applied;
            }
            finally
            {
                // Only a stage that threw leaves a part-built report behind.
                DiscardStagedAssembly("synchronous apply ended");
                CloseReportWindow();
            }
        }

        /// <summary>
        /// Runs the next stage of <paramref name="report"/>'s assembly. NotReady means
        /// nothing is half-built (the hierarchy is not measurable yet, or a later stage found it
        /// gone and the assembly was discarded) and <see cref="NotReadyCause"/> says why; InProgress
        /// means call again next frame; Applied means the report is on screen.
        /// <paramref name="dataMilliseconds"/> is the caller's own cost of building the report data
        /// this frame, charged to the data stage.
        /// </summary>
        internal static PerformanceReportApplyResult TryApplyStage(
            HUDManager hud,
            ContractPerformanceReportData report,
            double dataMilliseconds)
        {
            EnsureThemeSubscription();
            if (hud == null || hud.statsUIElements == null || report == null)
            {
                DiscardStagedAssembly("report HUD or data missing");
                return NotReady("the end-of-round screen has no stats panel");
            }

            if (ReportWindow.Assembly != null && !IsStagedAssemblyFor(hud, report))
                DiscardStagedAssembly("a different report asked to apply");

            StagedReportAssembly assembly = ReportWindow.Assembly;
            if (ReportWindow.Open())
                AssemblyTiming.Reset();

            AssemblyTiming.BeginFrame();
            AssemblyTiming.Add(PerformanceReportStage.Data, dataMilliseconds);
            PerformanceReportApplyResult result;
            if (RoundEndTheme.HasPrefabView)
            {
                if (assembly != null)
                    DiscardStagedAssembly("the report now has a prefab view");
                result = ApplyPrefabReport(hud, report);
            }
            else
                result = ApplyLegacyReportStage(hud, report, logMissing: false, settled: false);

            if (result == PerformanceReportApplyResult.Applied)
            {
                // Timing is always collected; the Info tier prints only with Performance
                // Timing Logging on, the over-50 ms Warning always prints.
                PerformanceReportLogLevel level = AssemblyTiming.Level(ContractsBootstrap.PerformanceTimingLogging?.Value == true);
                if (level != PerformanceReportLogLevel.None)
                {
                    string line = AssemblyTiming.Describe(PerformanceReportSpriteWarmup.Shared.ReportReadbacks);
                    if (level == PerformanceReportLogLevel.Warning)
                        ContractsBootstrap.Log?.LogWarning(line);
                    else
                        ContractsBootstrap.Log?.LogInfo(line);
                }
            }

            if (result == PerformanceReportApplyResult.Applied)
                CloseReportWindow();
            return result;
        }

        private static PerformanceReportApplyResult ApplyLegacyReportStage(
            HUDManager hud, ContractPerformanceReportData report, bool logMissing, bool settled)
        {
            StagedReportAssembly assembly = ReportWindow.Assembly;
            if (assembly == null)
                return BeginStagedReport(hud, report, logMissing, settled ? RoundEndTheme.PublishedBoxes : null);
            if (assembly.NextStage == CellsStage)
                return BuildStagedReportCells(assembly);
            if (assembly.NextStage == NotesStage)
                return BuildStagedReportNotes(assembly);
            return ShowStagedReport(assembly, settled);
        }

        private static void OnReportPresentationChanged(bool hasPrefabView)
        {
            // A preview has its own saved labels, ledger and animation. Closing hands them back
            // together rather than migrating a second presentation lifecycle.
            PerformanceReportPreview.CloseIfOpen("round-end presentation mode changed");
            HUDManager hud = HUDManager.Instance;
            ContractPerformanceReportData report = PublishedReportOn(hud);
            // An initial assembly has not published yet: its existing retry follows the new mode.
            if (report == null || hud.statsUIElements == null)
                return;

            if (hasPrefabView)
            {
                RemoveLegacyReportRow();
                // A theme change, if one follows, retints only the title, so the notes are re-inked here too.
                ApplyActiveReportTheme();
                TintReportNotes(hud, prefab: true);
                if (_activeReportTitle != null)
                    PublishRoundEndReport(hud, report, RoundEndTheme.PublishedBoxes, _activeReportTitle);
                RoundEndTheme.RefreshReport();
                return;
            }

            // The report's original coroutine still owns all holds, sounds and XP/penalty timing.
            // Reuse its build stages, but reveal final values without starting another sequence.
            ReportWindow.Open();
            try
            {
                PerformanceReportApplyResult result;
                do
                    result = ApplyLegacyReportStage(hud, report, logMissing: true, settled: true);
                while (result == PerformanceReportApplyResult.InProgress);
            }
            finally
            {
                DiscardStagedAssembly("presentation switch ended");
                CloseReportWindow();
            }
        }

        // Re-inks the Notes labels the report wrote, without recomposing their text.
        private static void TintReportNotes(HUDManager hud, bool prefab)
        {
            TextMeshProUGUI[] noteTexts = hud.statsUIElements.playerNotesText;
            if (noteTexts == null)
                return;

            Color ink = PerformanceReportInks.Note(prefab);
            for (int i = 0; i < noteTexts.Length; i++)
            {
                if (noteTexts[i] != null && NoteLabelStates.ContainsKey(noteTexts[i]))
                    noteTexts[i].color = ink;
            }
        }

        private static void RemoveLegacyReportRow()
        {
            if (_activeReportRow != null)
            {
                _activeReportRow.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(_activeReportRow.gameObject);
                _activeReportRow = null;
            }
            ClearPrimaryValueRegistry();
            RestoreVanillaBottomRowBlock();
            RestoreReportBackingOpacity();
        }

        // A prefab view needs the report's data, not an invisible legacy footer to measure.
        // The original coroutine still owns the report hold, queued XP replay and deferred penalty.
        // It plays the legacy row's sequence on the prefab's tiles, as reveal beats.
        private static PerformanceReportApplyResult ApplyPrefabReport(
            HUDManager hud, ContractPerformanceReportData report)
        {
            long lap = PerformanceReportAssemblyTiming.Now();
            TextMeshProUGUI titleText = FindTitleText(hud);
            RectTransform reportRoot = FindReportContentRoot(hud, titleText);
            if (titleText == null || reportRoot == null)
            {
                AssemblyTiming.Lap(PerformanceReportStage.Resolve, lap);
                return NotReady("the report's title or panel was not found on the end-of-round screen");
            }

            RemoveLegacyReportRow();

            List<ContractPerformanceReportBox> boxes = BuildBottomRowBoxes(hud, report);
            ApplyPlayerNotes(hud, report, prefab: true);
            ClampPlayerNotesToPanel(hud, reportRoot);
            titleText.text = string.IsNullOrWhiteSpace(report.Title) ? "PERFORMANCE REPORT" : report.Title;
            titleText.color = PerformanceReportInks.Title(prefab: true);
            titleText.fontSize = Mathf.Min(titleText.fontSize, 22f);
            titleText.enableWordWrapping = false;
            titleText.overflowMode = TextOverflowModes.Ellipsis;
            TextMeshProUGUI[] noteTexts = hud.statsUIElements.playerNotesText;
            if (noteTexts != null)
                for (int playerIndex = 0; playerIndex < noteTexts.Length; playerIndex++)
                    ApplyNoteRow(hud, playerIndex, report.IsPreview ? GetPreviewXpNoteCandidates(report, playerIndex) : null);
            _activeReportTitle = titleText;
            PublishRoundEndReport(hud, report, boxes, titleText);

            // The sequence's reveal begins in StartCoroutine's first step, this frame, so the
            // settled values just published hide before they can show.
            var cells = new PerformanceReportPrefabCells(RoundEndTheme, boxes);
            if (report.IsPreview)
                StartPreviewSequence(hud, cells, boxes.Count);
            else
                hud.StartCoroutine(AnimateQuotaNumbers(hud, cells, boxes.Count, preview: false));

            if (!report.IsPreview)
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Performance report applied: cells={boxes.Count}, title='{titleText.text}'.");
            RoundEndTheme.RefreshReport();
            AssemblyTiming.Lap(PerformanceReportStage.Show, lap);
            return PerformanceReportApplyResult.Applied;
        }

        private static void PublishRoundEndReport(
            HUDManager hud, ContractPerformanceReportData report,
            IReadOnlyList<ContractPerformanceReportBox> boxes, TMP_Text titleText)
        {
            RoundEndTheme.CopyReportNotes(hud.statsUIElements.playerNotesText, NoteLabelStates, ComposedNotes,
                ref RoundEndNotes, ref RoundEndNoteLines);
            RoundEndTheme.PublishReport(report, titleText.text, RoundEndNotes, RoundEndNoteLines, boxes);
        }

        /// <summary>The report Contracted published on <paramref name="hud"/>'s endgame panel, or null.</summary>
        internal static ContractPerformanceReportData PublishedReportOn(HUDManager hud) =>
            RoundEndTheme.ReportFor(hud != null && hud.endgameStatsAnimator != null ? hud.endgameStatsAnimator.transform : null);

        /// <summary>True while <paramref name="report"/> is part-way through its assembly on <paramref name="hud"/>.</summary>
        internal static bool IsStagedAssemblyFor(HUDManager hud, ContractPerformanceReportData report)
        {
            StagedReportAssembly assembly = ReportWindow.Assembly;
            return assembly != null
                && ReferenceEquals(assembly.Hud, hud)
                && ReferenceEquals(assembly.Report, report);
        }

        /// <summary>
        /// Drops <paramref name="hud"/>'s part-built report, row included. Only the
        /// assembly that HUD's retry owns; a newer one on another HUD is left alone.
        /// </summary>
        internal static void DiscardStagedAssemblyFor(HUDManager hud, string reason)
        {
            StagedReportAssembly assembly = ReportWindow.Assembly;
            if (assembly != null && ReferenceEquals(assembly.Hud, hud))
                DiscardStagedAssembly(reason);
        }

        /// <summary>The report's apply attempts are over, applied or not.</summary>
        internal static void CloseReportWindow()
        {
            ReportWindow.Close();
        }

        /// <summary>
        /// Lifecycle teardown (disconnect, a new round) for a report no retry will
        /// close. The retry closes its report from its finally, which a HUD destroyed mid-report
        /// never reaches; the window it left open would otherwise hold off every later sprite
        /// prewarm. Destroys the part-built row and closes the window. Does nothing when no report
        /// is open; the caller decides whether a live retry still owns it.
        /// </summary>
        internal static void AbandonStagedReport(string reason)
        {
            if (!ReportWindow.IsActive)
                return;

            StagedReportAssembly assembly = ReportWindow.Abandon();
            if (assembly != null)
                DestroyStagedAssembly(assembly, reason);
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.ReportDiag] Abandoned a performance report its retry never closed ({reason}); " +
                (assembly != null ? $"part-built before stage {assembly.NextStage}." : "nothing was part-built."));
        }

        private static void DiscardStagedAssembly(string reason)
        {
            StagedReportAssembly assembly = ReportWindow.Release();
            if (assembly == null)
                return;

            DestroyStagedAssembly(assembly, reason);
        }

        private static void DestroyStagedAssembly(StagedReportAssembly assembly, string reason)
        {
            // A report that got as far as the final stage may have changed what is on screen;
            // the vanilla report comes back whole rather than half-dressed.
            if (assembly.Showing && assembly.Hud != null)
                Restore(assembly.Hud);
            // Before the final stage the hidden row is all an assembly has built; the cells
            // registered for the theme pass go with it.
            if (assembly.Row != null)
                UnityEngine.Object.Destroy(assembly.Row.gameObject);
            ClearPrimaryValueRegistry();
            ContractsBootstrap.Log?.LogDebug(
                $"[MoonContracts.ReportDiag] Discarded a part-built performance report before stage {assembly.NextStage} ({reason}).");
        }

        private static bool IsStagedAssemblyIntact(StagedReportAssembly assembly)
        {
            return assembly.Hud != null
                && assembly.Hud.statsUIElements != null
                && assembly.TitleText != null
                && assembly.CanvasRoot != null
                && assembly.ReportRoot != null
                && assembly.Row != null
                && assembly.RowHider != null
                && assembly.TextTemplate != null;
        }

        /// <summary>
        /// First stage: resolve the hierarchy, build the data, create the hidden row, measure
        /// the panel and source the vanilla art. Nothing visible changes here.
        /// </summary>
        private static PerformanceReportApplyResult BeginStagedReport(
            HUDManager hud,
            ContractPerformanceReportData report,
            bool logMissing,
            IReadOnlyList<ContractPerformanceReportBox> retainedBoxes = null)
        {
            long lap = PerformanceReportAssemblyTiming.Now();
            var titleText = FindTitleText(hud);
            var canvasRoot = FindCanvasRoot(hud, titleText);
            var reportRoot = FindReportContentRoot(hud, titleText);
            if (titleText == null || canvasRoot == null || reportRoot == null)
            {
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] TryApply blocked: " +
                    $"titleFound={titleText != null}, canvasFound={canvasRoot != null}, " +
                    $"reportRootFound={reportRoot != null}, " +
                    $"endOfRunStats={DescribeText(hud.EndOfRunStatsText)}, " +
                    $"quota={DescribeText(hud.statsUIElements?.quotaNumerator)}, " +
                    $"animator={DescribeTransform(hud.endgameStatsAnimator != null ? hud.endgameStatsAnimator.transform : null)}.");
                if (logMissing)
                    ContractsBootstrap.Log?.LogWarning(
                        "[MoonContracts] Performance report title or panel not found on the end-of-round screen; the report is not " +
                        "redrawn after the HUD theme change; check for another mod that changes the end-of-round screen.");
                else
                    ContractsBootstrap.Log?.LogDebug("[MoonContracts] Performance report title/root not ready; retrying.");
                AssemblyTiming.Lap(PerformanceReportStage.Resolve, lap);
                return NotReady("the report's title or panel was not found on the end-of-round screen");
            }

            // The previous report's row is going away; until the final stage hands the theme pass
            // the new one, a theme change has no row to recolor.
            _activeReportRow = null;
            _activeReportTitle = null;
            DestroyChild(canvasRoot, RowName);
            var legacyRoot = FindReportRoot(hud, titleText);
            if (legacyRoot != null && legacyRoot != canvasRoot && legacyRoot != reportRoot)
            {
                DestroyChild(legacyRoot, RowName);
            }
            // The row is always built fresh (see StagedReportAssembly), so an old one under the
            // content root goes too rather than being reused.
            if (reportRoot != canvasRoot)
                DestroyChild(reportRoot, RowName);
            lap = AssemblyTiming.Lap(PerformanceReportStage.Resolve, lap);

            IReadOnlyList<ContractPerformanceReportBox> boxes = retainedBoxes ?? BuildBottomRowBoxes(hud, report);
            lap = AssemblyTiming.Lap(PerformanceReportStage.Data, lap);

            RectTransform row = CreateHiddenReportRow(reportRoot, out CanvasGroup rowHider);
            bool placementStarted = false;
            try
            {
                TextMeshProUGUI textTemplate = FindBoxTextTemplate(hud, titleText);
                if (textTemplate == null)
                {
                    ContractsBootstrap.Log?.LogDebug(
                        "[MoonContracts.ReportDiag] TryApply blocked: " +
                        $"textTemplateFound=False, title={DescribeText(titleText)}, row={DescribeTransform(row)}.");
                    UnityEngine.Object.Destroy(row.gameObject);
                    if (logMissing)
                        ContractsBootstrap.Log?.LogWarning(
                            "[MoonContracts] Performance report text style not found on the end-of-round screen; the report's bottom " +
                            "row is not redrawn after the HUD theme change; check for another mod that changes the end-of-round screen.");
                    else
                        ContractsBootstrap.Log?.LogDebug("[MoonContracts] Performance report text template not ready; retrying.");
                    AssemblyTiming.Lap(PerformanceReportStage.Resolve, lap);
                    return NotReady("the report's text style was not found on the end-of-round screen");
                }

                lap = AssemblyTiming.Lap(PerformanceReportStage.Resolve, lap);

                placementStarted = true;
                bool placedFromVanillaBottomRow = TryPlaceReportRowInVanillaBottomRow(
                    row, hud, reportRoot, boxes, FooterLineCount(report));
                if (!placedFromVanillaBottomRow)
                {
                    UnityEngine.Object.Destroy(row.gameObject);
                    RestoreVanillaBottomRowBlock();
                    ContractsBootstrap.Log?.LogDebug(
                        "[MoonContracts.ReportDiag] Performance report bottom-row placement not ready; " +
                        "leaving custom quota cells hidden until vanilla bottom-row rects can be measured.");
                    AssemblyTiming.Lap(PerformanceReportStage.Sprites, lap);
                    return NotReady("the report's bottom row could not be measured on the end-of-round screen");
                }

                // Sourced before any cell is built, because the cell frames ask for the
                // vanilla box sprite while they are being created, and before the hide
                // pass, which swaps the outline sheet for its trimmed copy - carving the box
                // frame from the trimmed sheet lands on the wrong rows.
                PerformanceReportSurfaceSprites.PrimeFromVanilla(FindVanillaBottomRowCleanupRoot(hud, reportRoot));
                AssemblyTiming.Lap(PerformanceReportStage.Sprites, lap);

                ReportWindow.Hold(new StagedReportAssembly
                {
                    Hud = hud,
                    Report = report,
                    NextStage = CellsStage,
                    TitleText = titleText,
                    CanvasRoot = canvasRoot,
                    ReportRoot = reportRoot,
                    Row = row,
                    RowHider = rowHider,
                    TextTemplate = textTemplate,
                    Boxes = boxes,
                    PlacedFromVanillaBottomRow = placedFromVanillaBottomRow,
                    Animated = new List<AnimatedAmount>(),
                });
                return PerformanceReportApplyResult.InProgress;
            }
            catch
            {
                // Nothing holds the hidden row until the assembly does, so a throw before then
                // takes it down here; the caller's own cancel path still handles the throw.
                UnityEngine.Object.Destroy(row.gameObject);
                if (placementStarted)
                    RestoreVanillaBottomRowBlock();
                throw;
            }
        }

        /// <summary>Second stage: the cells, built hidden under the hidden row.</summary>
        private static PerformanceReportApplyResult BuildStagedReportCells(StagedReportAssembly assembly)
        {
            if (!IsStagedAssemblyIntact(assembly))
            {
                DiscardStagedAssembly("report hierarchy changed before the cells were built");
                return NotReady(HierarchyChangedCause);
            }

            long lap = PerformanceReportAssemblyTiming.Now();
            RectTransform row = assembly.Row;
            IReadOnlyList<ContractPerformanceReportBox> boxes = assembly.Boxes;
            ClearPrimaryValueRegistry();
            var visuals = new Dictionary<ContractPerformanceReportBox, ReportCellVisual>();
            for (int i = 0; i < boxes.Count; i++)
                visuals[boxes[i]] = CreateCompactCategoryFrame(row, boxes[i], i, boxes);
            for (int i = 0; i < boxes.Count; i++)
                CreateCompactCategoryText(row, assembly.TextTemplate, boxes[i], i, boxes, visuals, assembly.Animated);
            foreach (ReportCellVisual visual in visuals.Values)
                SetCellVisible(visual, false);
            assembly.FooterTexts = CreateReportFooter(row, assembly.TextTemplate, assembly.Report.FooterLines);

            var cellObjects = new Transform[row.childCount];
            for (int i = 0; i < cellObjects.Length; i++)
                cellObjects[i] = row.GetChild(i);
            assembly.CellObjects = cellObjects;
            assembly.NextStage = NotesStage;
            AssemblyTiming.Lap(PerformanceReportStage.Cells, lap);
            return PerformanceReportApplyResult.InProgress;
        }

        /// <summary>
        /// Third stage: the Notes labels take their contract text and are clamped inside the drawn
        /// panel, hidden under the hidden row. Nothing but the Notes text changes on screen; the
        /// title, the vanilla bottom row and the row itself wait for the reveal stage on the next
        /// frame.
        /// </summary>
        private static PerformanceReportApplyResult BuildStagedReportNotes(StagedReportAssembly assembly)
        {
            if (!IsStagedAssemblyIntact(assembly))
            {
                DiscardStagedAssembly("report hierarchy changed before the Notes were written");
                return NotReady(HierarchyChangedCause);
            }

            long lap = PerformanceReportAssemblyTiming.Now();
            HUDManager hud = assembly.Hud;
            RectTransform reportRoot = assembly.ReportRoot;
            // The note labels are rewritten from here on: a discard must put them back.
            assembly.Showing = true;
            ApplyPlayerNotes(hud, assembly.Report, prefab: false);
            ClampPlayerNotesToPanel(hud, reportRoot);
            AssemblyTiming.Lap(PerformanceReportStage.Show, lap);
            assembly.NextStage = ShowStage;
            return PerformanceReportApplyResult.InProgress;
        }

        /// <summary>
        /// Final stage: every remaining on-screen change together - title, the Notes rows, the
        /// vanilla bottom-row hide, the row fill - then the theme, the row shown and the
        /// animation started. The Notes rows are fitted to the labels the previous stage
        /// clamped, so they are written here, after it.
        /// </summary>
        private static PerformanceReportApplyResult ShowStagedReport(StagedReportAssembly assembly, bool settled)
        {
            if (!IsStagedAssemblyIntact(assembly))
            {
                DiscardStagedAssembly("report hierarchy changed before the report was shown");
                return NotReady(HierarchyChangedCause);
            }

            long lap = PerformanceReportAssemblyTiming.Now();
            HUDManager hud = assembly.Hud;
            ContractPerformanceReportData report = assembly.Report;
            TextMeshProUGUI titleText = assembly.TitleText;
            RectTransform canvasRoot = assembly.CanvasRoot;
            RectTransform reportRoot = assembly.ReportRoot;
            RectTransform row = assembly.Row;
            TextMeshProUGUI textTemplate = assembly.TextTemplate;
            IReadOnlyList<ContractPerformanceReportBox> boxes = assembly.Boxes;
            bool placedFromVanillaBottomRow = assembly.PlacedFromVanillaBottomRow;

            assembly.Showing = true;
            string titleBefore = titleText.text;
            titleText.text = string.IsNullOrWhiteSpace(report.Title) ? "PERFORMANCE REPORT" : report.Title;
            // ApplyActiveReportTheme re-derives this title on a theme change.
            titleText.color = PerformanceReportInks.Title(prefab: false);
            titleText.fontSize = Mathf.Min(titleText.fontSize, 22f);
            titleText.enableWordWrapping = false;
            titleText.overflowMode = TextOverflowModes.Ellipsis;

            ApplyReportBackingOpacity(_vanillaPanelGraphic);
            lap = AssemblyTiming.Lap(PerformanceReportStage.Show, lap);
            // Every slot's Notes again, fitted to the labels as the clamp left them.
            TextMeshProUGUI[] noteTexts = hud.statsUIElements != null ? hud.statsUIElements.playerNotesText : null;
            if (noteTexts != null)
                for (int playerIndex = 0; playerIndex < noteTexts.Length; playerIndex++)
                    ApplyNoteRow(hud, playerIndex, report.IsPreview ? GetPreviewXpNoteCandidates(report, playerIndex) : null);
            PublishRoundEndReport(hud, report, boxes, titleText);
            lap = AssemblyTiming.Lap(PerformanceReportStage.Panel, lap);
            // Dumped before the hide pass so the record shows vanilla's own state.
            DumpEndgameStatsHierarchyOnce(hud, reportRoot);
            HideVanillaBottomRowBlock(hud, reportRoot);
            EnsureVanillaBottomRowSuppressor(row);
            CreateVanillaBottomRowScrubMask(row, _vanillaPanelGraphic, FooterLineCount(report));
            for (int i = 0; i < assembly.CellObjects.Length; i++)
            {
                if (assembly.CellObjects[i] != null)
                    assembly.CellObjects[i].SetAsLastSibling();
            }
            lap = AssemblyTiming.Lap(PerformanceReportStage.Show, lap);

            _activeReportRow = row;
            _activeReportTitle = titleText;
            ApplyActiveReportTheme();
            lap = AssemblyTiming.Lap(PerformanceReportStage.Theme, lap);
            ReportWindow.Release();
            assembly.RowHider.alpha = 1f;
            // The row fades with vanilla's report body (EndgameStats.anim keys Text's CanvasGroup alpha 1 to
            // 0 over 8.5833-8.6833 s). On the stock hierarchy the report root is Text itself, so the row inherits the
            // fade; under any other root the hider stays and copies that group's alpha.
            CanvasGroup body = FindVanillaReportBodyGroup(hud);
            if (body != null && !row.IsChildOf(body.transform))
                row.gameObject.AddComponent<ReportRowFadeFollower>().Bind(body, assembly.RowHider);
            else
                UnityEngine.Object.Destroy(assembly.RowHider);
            row.gameObject.SetActive(boxes.Count > 0);
            if (settled)
                ShowSettledAmounts(assembly.Animated, assembly.FooterTexts);
            else if (report.IsPreview)
                StartPreviewSequence(hud, new LegacyReportCells(assembly.Animated, assembly.FooterTexts), boxes.Count);
            else if (boxes.Count > 0)
                hud.StartCoroutine(AnimateQuotaNumbers(
                    hud, new LegacyReportCells(assembly.Animated, assembly.FooterTexts), boxes.Count, preview: false));
            else
                CancelPerformanceReportDelay(hud, "report applied with no boxes");

            // The one Info line the report emits per round. Every other
            // [ReportDiag] line - this one included - is Debug: they run to several hundred
            // characters each and there are a dozen of them per round end, which is a
            // diagnostic dump rather than a log the player's console should carry by default.
            // A preview is not a round's report; it logs its own ReportDiag line and
            // must not add a marker the playtest-log round splitter counts.
            if (!settled && !report.IsPreview)
            {
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Performance report applied: cells={boxes.Count}, title='{titleText.text}'.");
            }

            ContractsBootstrap.Log?.LogDebug(
                "[MoonContracts.ReportDiag] TryApply success: " +
                $"titleBefore='{titleBefore}', titleAfter='{titleText.text}', titlePath='{DescribeTransform(titleText.transform)}', " +
                $"canvas='{DescribeTransform(canvasRoot)}', reportRoot='{DescribeTransform(reportRoot)}', row='{DescribeTransform(row)}', placedFromVanillaBottomRow={placedFromVanillaBottomRow}, layout=bottomRowCells, " +
                $"rowActive={row.gameObject.activeSelf}, rowAnchors=({row.anchorMin.x:0.###},{row.anchorMin.y:0.###})-({row.anchorMax.x:0.###},{row.anchorMax.y:0.###}), " +
                $"rowPos=({row.anchoredPosition.x:0.0},{row.anchoredPosition.y:0.0}), rowSize=({row.rect.width:0.0},{row.rect.height:0.0}), " +
                $"boxes={boxes.Count}, children={row.childCount}, textTemplate='{DescribeTransform(textTemplate.transform)}'.");
            lap = AssemblyTiming.Lap(PerformanceReportStage.Show, lap);

            // Y4NGZUI re-runs its own report restyle from this one success - the same
            // retry that got here. Its FillEndGameStats postfix fires on the frame the panel
            // appears, which is routinely before this hierarchy is measurable, so the vanilla
            // player grid it recolours could stay un-themed for the whole report. Null when
            // Y4NGZUI is absent; a handler must not call back into this method.
            Action<HUDManager> restyle = Y4NGZCore.Modules.Hud.UiPresentationSeams.PerformanceReportRestyle;
            if (restyle != null)
            {
                try { restyle(hud); }
                catch (Exception e)
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts] Performance report restyle failed: {e.Message}");
                }
            }
            // The staged report is on screen; a theme drawing the report re-measures it.
            RoundEndTheme.RefreshReport();
            AssemblyTiming.Lap(PerformanceReportStage.Theme, lap);
            return PerformanceReportApplyResult.Applied;
        }

        internal static void Restore(HUDManager hud)
        {
            ReleaseEndgameStatsSpeed("restore");
            DiscardStagedAssembly("restore");
            // A retry torn down with its HUD never reaches its own close.
            CloseReportWindow();
            var titleText = FindTitleText(hud);
            if (titleText != null && IsContractTitle(titleText.text))
            {
                titleText.text = "PERFORMANCE REPORT";
                titleText.color = NeutralColor;
            }

            var canvasRoot = FindCanvasRoot(hud, titleText);
            var reportContentRoot = FindReportContentRoot(hud, titleText);
            RestoreVanillaBottomRowBlock();
            RestoreNoteLabelStates();
            ShowHiddenStockRows();
            RestoreReportBackingOpacity();
            ClearForeignPlayerNotes();
            _companyNoteBlocks = null;
            ClearRoundEndNotes();
            RoundEndTheme.ClearReportOverride();
            ContractsBootstrap.Log?.LogDebug(
                "[MoonContracts.ReportDiag] Restore requested: " +
                $"title={DescribeText(titleText)}, canvas='{DescribeTransform(canvasRoot)}', " +
                $"reportRoot='{DescribeTransform(reportContentRoot)}', " +
                $"canvasRowPresent={canvasRoot != null && canvasRoot.Find(RowName) != null}, " +
                $"reportRowPresent={reportContentRoot != null && reportContentRoot.Find(RowName) != null}.");
            if (canvasRoot != null)
            {
                DestroyChild(canvasRoot, RowName);
            }

            if (reportContentRoot != null)
            {
                DestroyChild(reportContentRoot, RowName);
            }

            var reportRoot = FindReportRoot(hud, titleText);
            if (reportRoot != null && reportRoot != canvasRoot && reportRoot != reportContentRoot)
            {
                DestroyChild(reportRoot, RowName);
            }
            _activeReportRow = null;
            _vanillaPanelBounds = null;
            _activeReportTitle = null;
            _vanillaPanelGraphic = null;
            _vanillaPanelBand = null;
            _vanillaPanelArt = null;
            _reportGlyphFont = null;
            _hierarchyDumped = false;
            ClearPrimaryValueRegistry();
            ResetRoundEndLookupCaches();
            // The vanilla report is back; a theme drawing it re-measures and restyles it.
            RoundEndTheme.RefreshReport();
        }


        private static void EnsureThemeSubscription()
        {
            if (_themeSubscribed)
                return;
            _themeSubscribed = true;
            UiTheme.ThemeChanged += OnThemeChanged;
        }

        private static void OnThemeChanged(HudColorPreset preset)
        {
            // The neutral copies a colored preset needs are warmed again at the next
            // quiet moment.
            PerformanceReportSpriteWarmup.Shared.MarkDirty();
            ApplyActiveReportTheme();
            // That repaint recoloured the staged report's footer in Contracted's palette; a
            // HUD theme drawing the report re-adopts it. No theme attached (Vanilla): nothing runs.
            if (_activeReportRow != null)
                RoundEndTheme.RefreshReport();
        }

        // A report being assembled, a preview animating, or the round-end
        // presentation holding the screen. The sprite prewarm never runs through any of them.
        private static bool IsReportPresentationActive =>
            ReportWindow.IsActive || _previewSequenceHost != null || XpHandoff.OwnsScreen;

        /// <summary>
        /// A quiet moment (the doors have opened, or the ship is back in orbit). Warms
        /// the report's sprite readbacks one per frame on <see cref="Plugin.CoroutineHost"/> so the
        /// round end only hits the caches. Nothing runs on the calling frame.
        /// </summary>
        internal static void StartSpritePrewarm(string reason)
        {
            MonoBehaviour host = Plugin.CoroutineHost;
            if (host == null)
                return;

            EnsureThemeSubscription();
            if (!PerformanceReportSpriteWarmup.Shared.TryBeginPrewarm(IsReportPresentationActive))
                return;

            host.StartCoroutine(RunSpritePrewarm(reason));
        }

        private const string PrewarmReportTookScreenReason = "a report took the screen";

        private static IEnumerator RunSpritePrewarm(string reason)
        {
            PerformanceReportSpriteWarmup warmup = PerformanceReportSpriteWarmup.Shared;
            bool completed = false;
            string stopReason = null;
            bool threw = false;
            try
            {
                yield return null;
                if (!warmup.ShouldContinuePrewarm(IsReportPresentationActive))
                {
                    stopReason = PrewarmReportTookScreenReason;
                    yield break;
                }

                var steps = new List<Action>();
                try
                {
                    if (!TryQueueSpritePrewarm(HUDManager.Instance, steps))
                        stopReason = "report hierarchy not found";
                }
                catch (Exception ex)
                {
                    stopReason = $"{ex.GetType().Name}: {ex.Message}";
                    threw = true;
                }

                if (stopReason != null)
                    yield break;

                // The hierarchy search above and the first readback stay on different frames.
                yield return null;
                while (true)
                {
                    if (!warmup.ShouldContinuePrewarm(IsReportPresentationActive))
                    {
                        stopReason = PrewarmReportTookScreenReason;
                        yield break;
                    }

                    bool done = false;
                    try
                    {
                        done = warmup.RunFrame(steps);
                    }
                    catch (Exception ex)
                    {
                        stopReason = $"{ex.GetType().Name}: {ex.Message}";
                        threw = true;
                    }

                    if (stopReason != null)
                        yield break;
                    if (done)
                        break;
                    yield return null;
                }

                completed = true;
            }
            finally
            {
                warmup.EndPrewarm(completed);
                // A run that stopped for a reason other than "a report took the screen" is an
                // anomaly and always prints; a normal run prints by cost (see ResolveLevel).
                PerformanceReportLogLevel level = PerformanceReportAssemblyTiming.ResolveLevel(
                    warmup.PrewarmMilliseconds, ContractsBootstrap.PerformanceTimingLogging?.Value == true);
                bool anomalousStop = stopReason != null && stopReason != PrewarmReportTookScreenReason;
                if (level != PerformanceReportLogLevel.None || anomalousStop)
                {
                    string line = warmup.DescribePrewarm(reason, stopReason);
                    if (level == PerformanceReportLogLevel.Warning
                        || (threw && LogGate.Once("Contracted.Report.prewarmThrew")))
                        ContractsBootstrap.Log?.LogWarning(line);
                    else
                        ContractsBootstrap.Log?.LogInfo(line);
                }
            }
        }

        /// <summary>
        /// Resolves the report hierarchy the way the first assembly stage does, so the art
        /// warmed is the art a report finds under the same root.
        /// </summary>
        private static bool TryQueueSpritePrewarm(HUDManager hud, List<Action> steps)
        {
            if (hud == null || hud.statsUIElements == null || hud.endgameStatsAnimator == null)
                return false;

            TextMeshProUGUI titleText = FindTitleText(hud);
            RectTransform canvasRoot = FindCanvasRoot(hud, titleText);
            RectTransform reportRoot = FindReportContentRoot(hud, titleText);
            if (titleText == null || canvasRoot == null || reportRoot == null)
                return false;

            PerformanceReportSurfaceSprites.QueuePrewarmSteps(
                hud.endgameStatsAnimator.transform,
                FindVanillaBottomRowCleanupRoot(hud, reportRoot),
                steps);
            return true;
        }

        private static void ApplyActiveReportTheme()
        {
            if (_activeReportTitle != null)
                _activeReportTitle.color = PerformanceReportInks.Title(prefab: _activeReportRow == null);
            if (_activeReportRow == null)
                return;

            Image[] images = _activeReportRow.GetComponentsInChildren<Image>(true);
            for (int i = 0; i < images.Length; i++)
            {
                Image image = images[i];
                if (image == null)
                    continue;

                string name = image.name ?? string.Empty;
                Color color;
                // The panel clone mirrors the vanilla graphic's own color every frame,
                // and that graphic is what the theme retints; recoloring the clone here would
                // fight the mirror.
                if (name == VanillaPanelCloneName)
                    continue;
                else if (name == VanillaBottomScrubName)
                    color = VanillaBottomRowScrubColor;
                else if (name == "TopRule" || name == "BottomRule")
                    color = VanillaBottomRowRuleColor;
                // The row's own CRT wash. It stands in for vanilla art the scrub mask
                // covers, so it tracks the theme's chrome hue rather than the active accent -
                // and it must be tested before the generic "Scanline" sweep match below.
                else if (name == ScanlineOverlayName)
                    color = CellChromeColor;
                else if (name == DirectionArrowUpName)
                    color = DirectionArrowColor(true);
                else if (name == DirectionArrowDownName)
                    color = DirectionArrowColor(false);
                else if (name.IndexOf("Accent", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("Scanline", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("Tick", StringComparison.OrdinalIgnoreCase) >= 0)
                    color = ActiveColor;
                else if (name == "Top" || name == "Bottom" || name == "Left" || name == "Right"
                    || name == CellFrameSliceName)
                    color = NeutralColor;
                else if (name.StartsWith(CellFrameNamePrefix, StringComparison.Ordinal))
                    color = PanelColor;
                else
                    continue;

                color.a = image.color.a;
                image.color = color;
            }

            TMP_Text[] texts = _activeReportRow.GetComponentsInChildren<TMP_Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                TMP_Text text = texts[i];
                if (text == null)
                    continue;

                string name = text.name ?? string.Empty;
                Color color;
                if (name == HeadingTextName || name == FooterTextName)
                    color = CellChromeColor;
                else if (ActiveReportPrimaryValues.TryGetValue(text, out ContractPerformanceReportBox box))
                    color = GetValenceColor(box);
                else
                    color = NeutralColor;

                color.a = text.color.a;
                text.color = color;
            }
        }

        private static void RegisterPrimaryValue(TMP_Text text, ContractPerformanceReportBox box)
        {
            if (text == null || box == null)
                return;

            ActiveReportPrimaryValues[text] = box;
            Color color = GetValenceColor(box);
            color.a = text.color.a;
            text.color = color;
        }

        private static void ClearPrimaryValueRegistry()
        {
            ActiveReportPrimaryValues.Clear();
        }

        private static Color GetValenceColor(ContractPerformanceReportBox box) =>
            PerformanceReportInks.Value(ResolveValence(box));

        /// <summary>
        /// Reads the box's own numbers as an effect on the quota: raising it is a penalty,
        /// lowering it is a benefit. Only the revised quota carries both ends of that move; the
        /// grade, whose letter is not a number, needs its own reading. An impact cell
        /// states its fact in words and sets its valence where it is built, so one left at
        /// <see cref="ReportValence.Auto"/> is neutral.
        /// </summary>
        private static ReportValence ResolveValence(ContractPerformanceReportBox box)
        {
            if (box == null)
                return ReportValence.Neutral;
            if (box.Valence != ReportValence.Auto)
                return box.Valence;

            switch (box.Kind)
            {
                case ReportPerformanceBoxKind.Collected:
                    return ReportValence.Lead;
                case ReportPerformanceBoxKind.Grade:
                    return ResolveGradeValence(box.ValueOverride);
                case ReportPerformanceBoxKind.RevisedQuota:
                    if (!box.HasStartAmount || box.Amount == box.StartAmount)
                        return ReportValence.Neutral;
                    return box.Amount > box.StartAmount ? ReportValence.Penalty : ReportValence.Benefit;
                default:
                    return ReportValence.Neutral;
            }
        }

        private static ReportValence ResolveGradeValence(string grade)
        {
            if (string.IsNullOrWhiteSpace(grade))
                return ReportValence.Neutral;

            switch (char.ToUpperInvariant(grade.Trim()[0]))
            {
                case 'S':
                case 'A':
                case 'B':
                    return ReportValence.Benefit;
                case 'D':
                case 'F':
                    return ReportValence.Penalty;
                default:
                    return ReportValence.Neutral;
            }
        }

        private static List<ContractPerformanceReportBox> BuildBottomRowBoxes(HUDManager hud, ContractPerformanceReportData report)
        {
            return BuildBottomRowBoxes(CreateCollectedBox(hud), report, CreateGradeBox(hud, report));
        }

        private static ContractPerformanceReportBox CreateCollectedBox(HUDManager hud)
        {
            string numeratorText = NormalizeCollectedText(hud?.statsUIElements?.quotaNumerator?.text);
            string denominatorText = NormalizeCollectedText(hud?.statsUIElements?.quotaDenominator?.text);
            bool parsedNumerator = int.TryParse(numeratorText, out int numerator);

            return new ContractPerformanceReportBox
            {
                Heading = PerformanceReportCells.ScrapHeading,
                Amount = Mathf.Max(0, numerator),
                Animate = parsedNumerator && numerator > 0,
                Kind = ReportPerformanceBoxKind.Collected,
                SecondaryValue = denominatorText,
                ValueOverride = parsedNumerator ? null : GetCollectedValue(hud),
            };
        }

        private static string GetCollectedValue(HUDManager hud)
        {
            string numerator = NormalizeCollectedText(hud?.statsUIElements?.quotaNumerator?.text);
            string denominator = NormalizeCollectedText(hud?.statsUIElements?.quotaDenominator?.text);

            if (string.IsNullOrWhiteSpace(numerator) && string.IsNullOrWhiteSpace(denominator))
                return "-----";

            if (string.IsNullOrWhiteSpace(denominator))
                return numerator;

            if (string.IsNullOrWhiteSpace(numerator))
                return denominator;

            return $"{numerator}/{denominator}";
        }

        private static string NormalizeCollectedText(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            string result = value
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace(":", string.Empty)
                .Trim();
            result = RemoveIgnoreCase(result, "COLLECTED").Trim();
            return string.IsNullOrWhiteSpace(result) ? string.Empty : result;
        }

        private static string RemoveIgnoreCase(string value, string token)
        {
            if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(token))
                return value ?? string.Empty;

            int index = value.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            while (index >= 0)
            {
                value = value.Remove(index, token.Length);
                index = value.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            }

            return value;
        }

        private static ContractPerformanceReportBox CreateGradeBox(HUDManager hud, ContractPerformanceReportData report)
        {
            string grade = !string.IsNullOrWhiteSpace(report?.GradeOverride)
                ? report.GradeOverride
                : NormalizeGradeText(hud?.statsUIElements?.gradeLetter?.text);
            return new ContractPerformanceReportBox
            {
                Heading = PerformanceReportCells.GradeHeading,
                Animate = true,
                Kind = ReportPerformanceBoxKind.Grade,
                ValueOverride = string.IsNullOrWhiteSpace(grade) ? "-----" : grade,
            };
        }

        private static string NormalizeGradeText(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            string result = value
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace(":", string.Empty)
                .Trim();
            result = RemoveIgnoreCase(result, "GRADE").Trim();
            return result;
        }

        /// <summary>
        /// Snapshots the notes column before we write to it, so a slot another mod has already
        /// filled — Coroner's cause of death — survives into the composed note, and a slot the
        /// report has nothing to add to gets the game's own text back. Taken once per report
        /// because the apply pass retries until the report row is placeable, and by the second
        /// attempt the slot holds our own text rather than theirs.
        /// </summary>
        internal static void CaptureForeignPlayerNotes(HUDManager hud)
        {
            var noteTexts = hud?.statsUIElements?.playerNotesText;
            if (noteTexts == null || noteTexts.Length == 0)
            {
                ClearForeignPlayerNotes();
                return;
            }

            _foreignPlayerNotesHud = hud;
            _foreignPlayerNotes = new string[noteTexts.Length];
            for (int i = 0; i < noteTexts.Length; i++)
                _foreignPlayerNotes[i] = noteTexts[i] != null ? noteTexts[i].text : null;
        }

        internal static void ClearForeignPlayerNotes()
        {
            _foreignPlayerNotes = null;
            _foreignPlayerNotesHud = null;
        }

        // The slot's text as captured, its "Notes:" heading included; null when nothing was
        // captured for this hud and slot.
        private static string GetCapturedPlayerNote(HUDManager hud, int index)
        {
            if (_foreignPlayerNotes == null
                || _foreignPlayerNotesHud != hud
                || index < 0
                || index >= _foreignPlayerNotes.Length)
            {
                return null;
            }

            return _foreignPlayerNotes[index];
        }

        // What another mod left in the slot, its "Notes:" heading stripped.
        private static string GetForeignPlayerNote(HUDManager hud, int index)
        {
            string captured = GetCapturedPlayerNote(hud, index);
            return captured != null ? PerformanceReportNoteSlots.StripHudHeader(captured) : null;
        }

        /// <summary>
        /// Upgrades' entry, through <see cref="PerformanceReportXpPresenter"/>, once it has
        /// recorded a slot's ledger - which can land after the report was applied. The
        /// slot's Notes are written again, now with its XP lines; writing a slot again lands the
        /// same text.
        /// </summary>
        internal static bool TryApplyXpNotes(HUDManager hud, int playerIndex)
        {
            ContractPerformanceReportData report = PublishedReportOn(hud);
            if (report == null && ReportWindow.Assembly == null)
                return false;

            if (!ApplyNoteRow(hud, playerIndex, null))
                return false;

            if (report != null && _activeReportTitle != null)
                PublishRoundEndReport(hud, report, RoundEndTheme.PublishedBoxes, _activeReportTitle);
            return true;
        }

        /// <summary>
        /// Writes one slot's Notes from <see cref="PerformanceReportXpLedger.ComposeNotes"/>,
        /// the same way for a slot with a ledger and one without, local or remote, on every client.
        /// When the composer has nothing to add, the slot gets back the game's captured
        /// text and rich-text setting; the report's font, size, spacing, margin, colour and rect stay
        /// until Restore. A slot nothing was captured for keeps its text and its plain-text setting.
        /// Every write starts from the capture, so writing a slot again lands the same text.
        /// False for a label this report has not taken over (<see cref="ApplyPlayerNotes"/>).
        /// </summary>
        /// <param name="previewCandidates">
        /// The debug preview's stand-in for this round's Company XP note candidates.
        /// Null reads the round stats, which is every real report.
        /// </param>
        private static bool ApplyNoteRow(
            HUDManager hud,
            int playerIndex,
            IEnumerable<PerformanceReportNoteEntry> previewCandidates)
        {
            TextMeshProUGUI[] slots = hud != null && hud.statsUIElements != null ? hud.statsUIElements.playerNotesText : null;
            if (slots == null || playerIndex < 0 || playerIndex >= slots.Length || slots[playerIndex] == null
                || !NoteLabelStates.TryGetValue(slots[playerIndex], out NoteLabelState original))
                return false;

            TextMeshProUGUI text = slots[playerIndex];
            // The composed Notes are plain text, measured and drawn with rich text off.
            text.richText = false;
            // fontSize and the rect share the label's local units, and the label already carries
            // its fixed size, so it measures each candidate exactly as it will draw it.
            float wrapWidth = Mathf.Max(1f, text.rectTransform.rect.width - text.margin.x - text.margin.z);
            // TMP's GetPreferredValues already adds the label's top and bottom margins to the
            // height it measures, so the whole rect is the budget.
            float available = text.rectTransform.rect.height;
            ContractComposedNotes composed = ComposedNotesFor(playerIndex);
            var candidates = new List<PerformanceReportNoteEntry>(
                previewCandidates ?? MoonContractRoundStats.BuildXpNoteCandidates(playerIndex));
            string block = _companyNoteBlocks != null && playerIndex < _companyNoteBlocks.Count ? _companyNoteBlocks[playerIndex] : null;
            string foreign = GetForeignPlayerNote(hud, playerIndex);
            IReadOnlyList<string> lines = PerformanceReportXpLedger.ComposeNotes(
                playerIndex, candidates, block, foreign,
                block => text.GetPreferredValues(block, wrapWidth, float.PositiveInfinity).y,
                available,
                composed.Lines);
            PerformanceReportXpLedger.ComposeThemeNotes(playerIndex, candidates, block, foreign,
                previewCandidates == null ? HudRoundEndVanillaSource.OriginalNotes(hud, playerIndex) : null, composed.Lines);
            if (lines.Count > 0)
            {
                text.text = string.Join("\n", lines);
                composed.Text = text.text;
                return true;
            }

            composed.Text = null;
            string vanilla = GetCapturedPlayerNote(hud, playerIndex);
            if (vanilla != null)
            {
                text.richText = original.RichText;
                text.text = vanilla;
            }
            if (composed.Lines.Count != 0)
                composed.Text = text.text;
            return true;
        }

        // The slot's composition record, the list growing to reach it.
        private static ContractComposedNotes ComposedNotesFor(int playerIndex)
        {
            while (ComposedNotes.Count <= playerIndex)
                ComposedNotes.Add(new ContractComposedNotes());
            return ComposedNotes[playerIndex];
        }

        // Forgets every slot's composed Notes and the publication buffers' entries.
        private static void ClearRoundEndNotes()
        {
            for (int i = 0; i < ComposedNotes.Count; i++)
                ComposedNotes[i].Clear();
            Array.Clear(RoundEndNotes, 0, RoundEndNotes.Length);
            Array.Clear(RoundEndNoteLines, 0, RoundEndNoteLines.Length);
        }

        /// <summary>
        /// Takes over the Notes label of every slot that shows a player - the slots the report
        /// has a note entry for; vanilla keeps the rest - and writes its Notes
        /// (<see cref="ApplyNoteRow"/>). A label stays inside its own slot
        /// (<see cref="ReclaimNoteRectPadding"/>). The reveal stage writes them again once the
        /// clamp has placed the labels.
        /// </summary>
        private static void ApplyPlayerNotes(HUDManager hud, ContractPerformanceReportData report, bool prefab)
        {
            IReadOnlyList<string> notes = report != null ? report.PlayerNotes : null;
            TextMeshProUGUI[] noteTexts = hud != null && hud.statsUIElements != null ? hud.statsUIElements.playerNotesText : null;
            if (notes == null || notes.Count == 0 || noteTexts == null || noteTexts.Length == 0)
                return;

            _companyNoteBlocks = notes;

            for (int i = 0; i < noteTexts.Length; i++)
            {
                TextMeshProUGUI text = noteTexts[i];
                if (text == null || i >= notes.Count || notes[i] == null)
                    continue;

                // Everything below writes to a label the vanilla animator also uses for the
                // non-contract report, so the first touch snapshots what it is about to
                // overwrite and Restore() puts it back.
                CaptureNoteLabelState(text);
                // One fixed size, never autosized. The Notes are composed to what
                // fits at it; the survival fact wraps and is never cut, so nothing ellipsizes.
                text.enableWordWrapping = true;
                text.overflowMode = TextOverflowModes.Overflow;
                text.alignment = TextAlignmentOptions.TopLeft;
                text.enableAutoSizing = false;
                text.fontSize = ReportLayout.NoteFontSize;
                text.lineSpacing = ReportLayout.NoteLineSpacing;
                // TMP margin is (left, top, right, bottom). Only the bottom is spent,
                // so the last line cannot sit on the vanilla box's boundary rule.
                text.margin = new Vector4(0f, 0f, 0f, ReportLayout.NoteBottomMargin);
                text.color = PerformanceReportInks.Note(prefab);
                // Everything touched here is a property of the TMP we write to - the vanilla
                // animator's transforms are left alone.
                ReclaimNoteRectPadding(text);
                ApplyNoteRow(hud, i, report.IsPreview ? GetPreviewXpNoteCandidates(report, i) : null);
            }
        }

        /// <summary>
        /// Gives the note label back the inset it holds inside its own parent. The reclaim is
        /// always measured from the label's snapshotted original offsets rather than from
        /// wherever it currently sits, so the retried apply pass and every later round land on
        /// the same rect instead of walking it a little further out each time - and a label
        /// another HUD mod already inset past the reclaim keeps its own inset. Only the leaf
        /// label moves; the boxes the endgame animator drives do not.
        ///
        /// The label keeps its bottom margin, so the last wrapped line never sits on the
        /// vanilla box's boundary rule. The bottom edge stays where the game put it
        /// (<see cref="ReportLayout.ReclaimedNoteRect"/>, every side bounded by
        /// <see cref="ReportLayout.NoteRectMaxReclaim"/>), so a label never reaches into another
        /// player's slot. <see cref="RestoreNoteLabelStates"/> puts the snapshotted offsets back.
        /// </summary>
        private static void ReclaimNoteRectPadding(TextMeshProUGUI note)
        {
            if (note == null || !NoteLabelStates.TryGetValue(note, out NoteLabelState original))
                return;

            RectTransform noteRect = note.rectTransform;
            if (noteRect == null || !original.HasRect)
                return;
            if (!(noteRect.parent is RectTransform parent) || parent == noteRect)
                return;

            ReportRect reclaimed = ReportLayout.ReclaimedNoteRect(new ReportRect(
                original.OffsetMin.x, original.OffsetMin.y, original.OffsetMax.x, original.OffsetMax.y));
            noteRect.offsetMin = new Vector2(reclaimed.MinX, reclaimed.MinY);
            noteRect.offsetMax = new Vector2(reclaimed.MaxX, reclaimed.MaxY);
        }

        /// <summary>
        /// Pulls every note label this report wrote back inside the drawn panel. The
        /// labels' authored rects overhang the art like the BGBoxes rect does, and TMP wraps
        /// at the rect, so a long line runs past the panel's right edge. Only the right edge
        /// moves, only for labels whose snapshot exists (the ones this report rewrote), only
        /// once the panel has been measured, and always from the label's current rect - which
        /// <see cref="ReclaimNoteRectPadding"/> has just rebuilt from the snapshot, so the
        /// retried apply pass lands on the same edge every time. Restore puts the snapshot back.
        /// </summary>
        private static void ClampPlayerNotesToPanel(HUDManager hud, RectTransform coordinateRoot)
        {
            float? limitX = GetNoteClampLimitX();
            if (coordinateRoot == null || !limitX.HasValue)
                return;

            var noteTexts = hud?.statsUIElements?.playerNotesText;
            if (noteTexts == null)
                return;

            float limit = limitX.Value;
            var clamped = new List<string>();
            for (int i = 0; i < noteTexts.Length; i++)
            {
                TextMeshProUGUI text = noteTexts[i];
                if (text == null || !NoteLabelStates.ContainsKey(text))
                    continue;

                RectTransform rect = text.rectTransform;
                if (rect == null
                    || !(rect.parent is RectTransform parent)
                    || !TryGetLocalRectBounds(rect, coordinateRoot, out LocalRectBounds bounds)
                    || !bounds.HasAny)
                {
                    continue;
                }

                if (!ReportLayout.NoteClampPullsBack(bounds.MinX, bounds.MaxX, limit))
                    continue;

                float overshoot = bounds.MaxX - limit;

                // The bounds are in the report root's units; the offset is in the label's
                // parent's. The two differ only by the scale between them.
                float rootScale = Mathf.Abs(coordinateRoot.lossyScale.x);
                float parentScale = Mathf.Abs(parent.lossyScale.x);
                float localOvershoot = parentScale > 0.0001f && rootScale > 0.0001f
                    ? overshoot * rootScale / parentScale
                    : overshoot;
                rect.offsetMax = new Vector2(rect.offsetMax.x - localOvershoot, rect.offsetMax.y);
                clamped.Add($"slot {i} by {overshoot:0.0}u");
            }

            if (clamped.Count > 0)
            {
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] Note labels clamped inside the drawn panel: " +
                    $"limitX={limit:0.0}, {string.Join(", ", clamped.ToArray())}.");
            }
        }

        /// <summary>
        /// The right edge <see cref="ClampPlayerNotesToPanel"/> pulls the note labels back to:
        /// <see cref="ReportLayout.NotePanelRightMargin"/> inside the drawn panel. Null until the
        /// drawn panel has been measured; the clamp does not run then.
        /// </summary>
        private static float? GetNoteClampLimitX()
        {
            if (!_vanillaPanelBounds.HasValue || !_vanillaPanelBounds.Value.HasAny)
                return null;

            return _vanillaPanelBounds.Value.MaxX - ReportLayout.NotePanelRightMargin;
        }


        /// <summary>
        /// A fresh row, hidden until the final assembly stage shows it. Hidden by a
        /// CanvasGroup rather than built inactive: a TextMeshProUGUI added under an inactive
        /// parent is not awoken until the parent shows, and its Awake then skips the TMP
        /// defaults (kerning, extra padding) it applies today.
        /// </summary>
        private static RectTransform CreateHiddenReportRow(RectTransform reportRoot, out CanvasGroup hider)
        {
            var obj = new GameObject(RowName);
            obj.transform.SetParent(reportRoot, false);
            var rect = obj.AddComponent<RectTransform>();
            // Centre-anchored at no size until TryPlaceReportRowInVanillaBottomRow sizes it; the hider keeps it unseen.
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = Vector2.zero;

            hider = obj.AddComponent<CanvasGroup>();
            hider.alpha = 0f;
            hider.blocksRaycasts = false;
            hider.interactable = false;
            return rect;
        }

        private static bool TryPlaceReportRowInVanillaBottomRow(
            RectTransform row,
            HUDManager hud,
            RectTransform coordinateRoot,
            IReadOnlyList<ContractPerformanceReportBox> boxes,
            int footerLines)
        {
            if (row == null || hud?.statsUIElements == null || coordinateRoot == null)
                return false;

            if (!TryGetVanillaBottomRowBounds(hud, coordinateRoot, out var collectedBounds, out var gradeBounds, out var lowerBounds))
                return false;

            if (!IsReasonableBounds(lowerBounds, coordinateRoot))
            {
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts.ReportDiag] Rejected quota report lower bounds as unreasonable: " +
                    $"lower={FormatBounds(lowerBounds)}, coordinate='{DescribeTransform(coordinateRoot)}'.");
                return false;
            }

            if (!lowerBounds.HasAny)
                return false;

            // The clamp is what the camera shows, not the Canvas rect: a row fitted to
            // the Canvas rect puts cell 0 on its edge and the camera clips it. The viewport keeps
            // RowScreenMargin clear on both sides.
            if (!TryGetViewportX(coordinateRoot, out Canvas canvas, out float viewportMinX, out float viewportMaxX))
                return false;

            bool hasFullPanelBounds = FindFullReportPanelBounds(
                hud, coordinateRoot, lowerBounds, out var panelBounds, out string panelSource);
            int itemCount = boxes != null ? boxes.Count : 0;

            // The row block is the cells with the footer line under them. Preferred is the vanilla stat
            // grid itself (TryGetVanillaGridPlacement): the block spans the grid's outer columns and takes the
            // COLLECTED box's rows, so the five cells line up with the player boxes above. Without the sheet the row
            // falls back to the band plate of the panel art, inset on all four sides, and without the art to
            // the measured vanilla text band, growing downward into the panel's lower margin - never upward
            // into the player boxes the vanilla animator owns. The bottom-row hiding heuristics
            // (IsLikelyVanillaBottomRowGraphic) measure against lowerBounds, not against this row.
            float blockTop;
            float blockBottom;
            float minX;
            float maxX;
            string blockSource;
            bool blockCentered = true;
            // The text band's row grows downward; a known panel bottom stops it, the footer included.
            float floorY = float.NegativeInfinity;
            if (TryGetVanillaGridPlacement(hud, coordinateRoot, out VanillaGridPlacement grid))
            {
                minX = grid.MinX;
                maxX = grid.MaxX;
                // The block never rises above the fourth player row and stays on the band plate when it is measured.
                blockTop = Mathf.Min(grid.BlockTopY, grid.SlotBottomY);
                blockBottom = grid.BlockBottomY;
                if (_vanillaPanelBand.HasValue)
                {
                    blockTop = Mathf.Min(blockTop, _vanillaPanelBand.Value.TopY);
                    blockBottom = Mathf.Max(blockBottom, _vanillaPanelBand.Value.FullBottomY);
                }
                blockSource = $"vanilla grid x={grid.MinX:0.0}..{grid.MaxX:0.0} slotBottom={grid.SlotBottomY:0.0}";
            }
            else if (_vanillaPanelBand.HasValue)
            {
                VanillaBandPlacement band = _vanillaPanelBand.Value;
                float insetX = Mathf.Max(ReportLayout.RowPlateInsetXMin, band.Width * ReportLayout.RowPlateInsetXFraction);
                float insetY = Mathf.Max(
                    ReportLayout.RowPlateInsetYMin,
                    (band.TopY - band.FullBottomY) * ReportLayout.RowPlateInsetYFraction);
                blockTop = band.TopY - insetY;
                blockBottom = band.FullBottomY + insetY;
                minX = band.MinX + insetX;
                maxX = band.MaxX - insetX;
                blockSource = "band plate";
            }
            else
            {
                blockTop = lowerBounds.MaxY + ReportLayout.RowTopPadding;
                blockBottom = hasFullPanelBounds
                    ? Mathf.Min(lowerBounds.MinY, panelBounds.MinY + ReportLayout.RowPanelBottomPadding)
                    : lowerBounds.MinY;
                minX = hasFullPanelBounds ? panelBounds.MinX : lowerBounds.MinX;
                maxX = hasFullPanelBounds ? panelBounds.MaxX : lowerBounds.MaxX;
                blockSource = "text band";
                blockCentered = false;
                if (hasFullPanelBounds)
                    floorY = panelBounds.MinY;
            }

            // The measured grid or panel is the preferred width, but it is not allowed to outrun the viewport.
            if (!PerformanceReportCellLayout.TryFitRowToViewport(
                    minX,
                    maxX,
                    viewportMinX + ReportLayout.RowScreenMargin,
                    viewportMaxX - ReportLayout.RowScreenMargin,
                    ReportLayout.RowWidthMin,
                    ReportLayout.RowWidthMax,
                    out ReportRowPlacement horizontalPlacement))
            {
                return false;
            }

            float width = horizontalPlacement.Width;
            float heightForWidth = itemCount > 0
                ? PerformanceReportCellLayout.RowHeightForWidth(ReportLayout.CellLayout, width, itemCount)
                : ReportLayout.RowHeightMax;
            ReportRowVerticalPlacement vertical = PerformanceReportCellLayout.PlaceRowInBlock(
                blockTop,
                blockBottom,
                heightForWidth,
                ReportLayout.FooterReserve,
                ReportLayout.RowHeightMin,
                ReportLayout.RowHeightMax,
                blockCentered,
                floorY,
                footerLines);
            float height = vertical.Height;
            float centerY = vertical.CenterY;
            float centerX = horizontalPlacement.CenterX;
            float anchoredX = PerformanceReportCellLayout.AnchoredPositionForLocalCenter(
                centerX, coordinateRoot.rect.width, coordinateRoot.pivot.x);
            float anchoredY = PerformanceReportCellLayout.AnchoredPositionForLocalCenter(
                centerY, coordinateRoot.rect.height, coordinateRoot.pivot.y);

            row.anchorMin = new Vector2(0.5f, 0.5f);
            row.anchorMax = new Vector2(0.5f, 0.5f);
            row.pivot = new Vector2(0.5f, 0.5f);
            row.anchoredPosition = new Vector2(anchoredX, anchoredY);
            row.sizeDelta = new Vector2(width, height);

            ContractsBootstrap.Log?.LogDebug(
                "[MoonContracts.ReportDiag] Placed quota report in vanilla bottom row: " +
                $"collected={FormatBounds(collectedBounds)}, grade={FormatBounds(gradeBounds)}, lower={FormatBounds(lowerBounds)}, " +
                $"fullPanel={(hasFullPanelBounds ? FormatBounds(panelBounds) : "<none>")} from {panelSource}, " +
                $"block={blockSource} y={blockBottom:0.0}..{blockTop:0.0}, " +
                $"viewport=({viewportMinX:0.0}..{viewportMaxX:0.0}), " +
                $"heightForWidth={heightForWidth:0.0}, footerLines={footerLines} to y={vertical.FooterBottom:0.0}, " +
                $"center=({centerX:0.0},{centerY:0.0}), size=({width:0.0},{height:0.0}), items={itemCount}, parentSize=({coordinateRoot.rect.width:0.0},{coordinateRoot.rect.height:0.0}), " +
                $"canvas='{DescribeTransform(canvas)}'.");
            return true;
        }

        /// <summary>
        /// The vanilla stat grid in <paramref name="coordinateRoot"/> units, read off the Image that draws the
        /// endgameStatsBoxes sheet (EndgameStats/Lines): the grid's outer columns, the fourth player row's bottom edge
        /// and the COLLECTED box rows under it (<see cref="ReportLayout.GridLeftPixel"/> and the rows beside it), each
        /// a measured sheet pixel mapped through the Image's rect. A Simple Image stretches its sprite over its rect,
        /// so a pixel lands at the same fraction of it, and the trimmed copy TrimVanillaOutlineSheet swaps in keeps
        /// the sheet's width, its top rows and its scale. False when no Simple Image draws a sheet of the vanilla
        /// width; the row then keeps the band-plate or text-band placement.
        /// </summary>
        private static bool TryGetVanillaGridPlacement(HUDManager hud, RectTransform coordinateRoot, out VanillaGridPlacement grid)
        {
            grid = default;
            Image sheet = PerformanceReportSurfaceSprites.FindVanillaOutlineSheetImage(
                FindVanillaBottomRowCleanupRoot(hud, coordinateRoot));
            // The trimmed copy is shorter than the COLLECTED rows, which still map at the sheet's scale below its edge.
            if (sheet == null
                || sheet.sprite == null
                || sheet.type != Image.Type.Simple
                || !Mathf.Approximately(sheet.sprite.rect.width, ReportLayout.GridSheetWidthPixels)
                || sheet.sprite.rect.height < 1f)
            {
                return false;
            }

            RectTransform rect = sheet.rectTransform;
            Rect spriteRect = sheet.sprite.rect;
            Rect local = rect.rect;
            if (sheet.preserveAspect)
                local = FitSpriteRect(local, spriteRect.size, rect.pivot);
            if (local.width < 1f || local.height < 1f)
                return false;

            float left = PerformanceReportCellLayout.SheetColumnToLocalX(
                ReportLayout.GridLeftPixel, spriteRect.width, local.xMin, local.width);
            float right = PerformanceReportCellLayout.SheetColumnToLocalX(
                ReportLayout.GridRightPixel, spriteRect.width, local.xMin, local.width);
            float slotBottom = PerformanceReportCellLayout.SheetRowToLocalY(
                ReportLayout.GridSlotBottomPixel, spriteRect.height, local.yMax, local.height);
            float blockTop = PerformanceReportCellLayout.SheetRowToLocalY(
                ReportLayout.GridBlockTopPixel, spriteRect.height, local.yMax, local.height);
            float blockBottom = PerformanceReportCellLayout.SheetRowToLocalY(
                ReportLayout.GridBlockBottomPixel, spriteRect.height, local.yMax, local.height);
            LocalRectBounds upper = TransformLocalRect(rect, coordinateRoot, left, blockTop, right, slotBottom);
            LocalRectBounds block = TransformLocalRect(rect, coordinateRoot, left, blockBottom, right, blockTop);
            if (!IsReasonableBounds(block, coordinateRoot))
                return false;

            grid = new VanillaGridPlacement
            {
                MinX = block.MinX,
                MaxX = block.MaxX,
                SlotBottomY = upper.MaxY,
                BlockTopY = block.MaxY,
                BlockBottomY = block.MinY,
            };
            return true;
        }

        /// <summary>
        /// The root canvas's screen rect, mapped into <paramref name="coordinateRoot"/>
        /// local units through the camera that renders it.
        /// </summary>
        private static bool TryGetViewportX(RectTransform coordinateRoot, out Canvas canvas, out float minX, out float maxX)
        {
            minX = float.PositiveInfinity;
            maxX = float.NegativeInfinity;
            canvas = FindCanvas(coordinateRoot);
            if (canvas == null)
                return false;

            canvas = canvas.rootCanvas;
            Camera camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
            Rect screenRect = CanvasScreenRect(canvas);
            for (int i = 0; i < 4; i++)
            {
                var corner = new Vector2(i < 2 ? screenRect.xMin : screenRect.xMax, (i & 1) == 0 ? screenRect.yMin : screenRect.yMax);
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(coordinateRoot, corner, camera, out Vector2 local))
                    return false;
                minX = Mathf.Min(minX, local.x);
                maxX = Mathf.Max(maxX, local.x);
            }

            return maxX > minX;
        }

        private static Rect CanvasScreenRect(Canvas canvas)
        {
            Rect screenRect = canvas.pixelRect;
            return screenRect.width > 0f && screenRect.height > 0f
                ? screenRect
                : new Rect(0f, 0f, Screen.width, Screen.height);
        }


        /// <summary>
        /// The bounds the row sizes itself to. Preferred source is the vanilla panel
        /// graphic itself - the thing the player actually sees - found by
        /// <see cref="FindVanillaPanelGraphic"/>. The BGBoxes/Lines container rects are the
        /// fallback; they measure about 1.4x the drawn panel in both axes,
        /// which is the overhang the panel graphic avoids.
        /// </summary>
        private static bool FindFullReportPanelBounds(
            HUDManager hud,
            RectTransform coordinateRoot,
            LocalRectBounds lowerBounds,
            out LocalRectBounds panelBounds,
            out string source)
        {
            panelBounds = new LocalRectBounds();
            source = "<none>";
            if (coordinateRoot == null)
                return false;

            RectTransform cleanupRoot = FindVanillaBottomRowCleanupRoot(hud, coordinateRoot);
            Graphic panel = FindVanillaPanelGraphic(cleanupRoot, coordinateRoot, lowerBounds);
            _vanillaPanelGraphic = null;
            _vanillaPanelBand = null;
            _vanillaPanelBounds = null;
            _vanillaPanelArt = null;
            if (panel != null)
            {
                // The drawn art, not the rect: endgameStatsBG carries transparent padding
                // inside its rect (about 11% of the width and 14% of the height on the
                // vanilla asset), so the rect overhangs what the player sees on every side.
                if (TryGetDrawnPanelBounds(panel, coordinateRoot, out LocalRectBounds drawnBounds, out VanillaBandPlacement? band, out string artSource)
                    && IsReasonableBounds(drawnBounds, coordinateRoot))
                {
                    _vanillaPanelGraphic = panel;
                    _vanillaPanelBand = band;
                    _vanillaPanelBounds = drawnBounds;
                    panelBounds = drawnBounds;
                    source = $"drawn art of '{GetTransformPath(panel.transform)}' [{artSource}]";
                    return true;
                }

                if (TryGetLocalRectBounds(panel.rectTransform, coordinateRoot, out LocalRectBounds graphicBounds)
                    && IsReasonableBounds(graphicBounds, coordinateRoot))
                {
                    _vanillaPanelGraphic = panel;
                    _vanillaPanelBounds = graphicBounds;
                    panelBounds = graphicBounds;
                    source = $"panel graphic rect '{GetTransformPath(panel.transform)}' ({panel.GetType().Name})";
                    return true;
                }
            }

            TryEncapsulateRect(FindChildRectByName(cleanupRoot, "BGBoxes"), coordinateRoot, ref panelBounds);
            TryEncapsulateRect(FindChildRectByName(cleanupRoot, "Lines"), coordinateRoot, ref panelBounds);
            source = "BGBoxes/Lines";
            return panelBounds.HasAny && IsReasonableBounds(panelBounds, coordinateRoot);
        }

        /// <summary>
        /// The bounds of what the panel Image actually draws, mapped through its rect.
        /// A Simple Image stretches its sprite's whole rect over its RectTransform (fitted
        /// when preserveAspect is set), so a drawn edge measured in sprite pixels lands at the
        /// same fraction of the rect - and follows the rect when More Company widens it. The
        /// band placement is the lower plate of the art (behind COLLECTED/GRADE) when the art
        /// has one, which is where the row goes.
        /// </summary>
        private static bool TryGetDrawnPanelBounds(
            Graphic panel,
            RectTransform coordinateRoot,
            out LocalRectBounds drawnBounds,
            out VanillaBandPlacement? band,
            out string artSource)
        {
            drawnBounds = new LocalRectBounds();
            band = null;
            artSource = "<none>";
            if (!(panel is Image image)
                || image.sprite == null
                || image.type != Image.Type.Simple
                || coordinateRoot == null
                || !PerformanceReportSurfaceSprites.TryGetPanelArt(image.sprite, out PerformanceReportSurfaceSprites.VanillaPanelArt art))
            {
                return false;
            }

            Rect spriteRect = image.sprite.rect;
            if (spriteRect.width < 1f || spriteRect.height < 1f)
                return false;

            RectTransform rect = image.rectTransform;
            Rect local = rect.rect;
            if (image.preserveAspect)
                local = FitSpriteRect(local, spriteRect.size, rect.pivot);

            _vanillaPanelArt = art;
            _vanillaPanelSpriteHeight = spriteRect.height;
            float scaleX = local.width / spriteRect.width;
            float scaleY = local.height / spriteRect.height;
            float left = local.xMin + art.PlateLeft * scaleX;
            float right = local.xMin + art.PlateRight * scaleX;
            drawnBounds = TransformLocalRect(rect, coordinateRoot,
                left, local.yMin + art.ArtBottom * scaleY,
                right, local.yMin + art.ArtTop * scaleY);
            if (art.HasBand)
            {
                LocalRectBounds bandBounds = TransformLocalRect(rect, coordinateRoot,
                    left, local.yMin + art.BandArtBottom * scaleY,
                    right, local.yMin + art.BandTop * scaleY);
                LocalRectBounds fullBounds = TransformLocalRect(rect, coordinateRoot,
                    left, local.yMin + art.BandFullBottom * scaleY,
                    right, local.yMin + art.BandTop * scaleY);
                band = new VanillaBandPlacement
                {
                    MinX = bandBounds.MinX,
                    MaxX = bandBounds.MaxX,
                    TopY = bandBounds.MaxY,
                    FullBottomY = fullBounds.MinY,
                    ArtBottomY = bandBounds.MinY,
                };
            }

            artSource = art.ToString();
            return drawnBounds.HasAny;
        }

        // Image.PreserveSpriteAspectRatio, reproduced: the sprite is fitted inside the rect
        // and the slack is distributed by the pivot.
        private static Rect FitSpriteRect(Rect rect, Vector2 spriteSize, Vector2 pivot)
        {
            if (spriteSize.x <= 0f || spriteSize.y <= 0f || rect.width <= 0f || rect.height <= 0f)
                return rect;

            float spriteRatio = spriteSize.x / spriteSize.y;
            float rectRatio = rect.width / rect.height;
            if (spriteRatio > rectRatio)
            {
                float oldHeight = rect.height;
                rect.height = rect.width * (1f / spriteRatio);
                rect.y += (oldHeight - rect.height) * pivot.y;
            }
            else
            {
                float oldWidth = rect.width;
                rect.width = rect.height * spriteRatio;
                rect.x += (oldWidth - rect.width) * pivot.x;
            }

            return rect;
        }

        private static LocalRectBounds TransformLocalRect(
            RectTransform rect,
            RectTransform coordinateRoot,
            float minX,
            float minY,
            float maxX,
            float maxY)
        {
            var bounds = new LocalRectBounds();
            bounds.Encapsulate(coordinateRoot.InverseTransformPoint(rect.TransformPoint(new Vector3(minX, minY, 0f))));
            bounds.Encapsulate(coordinateRoot.InverseTransformPoint(rect.TransformPoint(new Vector3(maxX, minY, 0f))));
            bounds.Encapsulate(coordinateRoot.InverseTransformPoint(rect.TransformPoint(new Vector3(minX, maxY, 0f))));
            bounds.Encapsulate(coordinateRoot.InverseTransformPoint(rect.TransformPoint(new Vector3(maxX, maxY, 0f))));
            return bounds;
        }

        // What qualifies as "the panel". A drawn (active, enabled, non-transparent)
        // non-text graphic under EndgameStats that spans the vanilla bottom boxes
        // horizontally and is at least this many bottom-box heights tall - which rules out
        // the title bar and the box outlines - and, among those, the smallest one, which
        // rules out any full-screen backdrop that also happens to contain the boxes.
        private const float PanelMinimumHeightInLowerBoxHeights = 2f;

        private static Graphic FindVanillaPanelGraphic(
            RectTransform cleanupRoot,
            RectTransform coordinateRoot,
            LocalRectBounds lowerBounds)
        {
            if (cleanupRoot == null || coordinateRoot == null || !lowerBounds.HasAny)
                return null;

            Graphic best = null;
            float bestArea = float.MaxValue;
            Graphic[] graphics = cleanupRoot.GetComponentsInChildren<Graphic>(false);

            // The vanilla panel art is the sprite named endgameStatsBG (see
            // docs/ui-presentation/11-color-themes-and-performance.md). When an Image draws it, that is the panel
            // and no geometry needs guessing. The geometric pass below is for a build or a
            // HUD mod that renamed it.
            // An enabled Image wins; a HUD theme drawing the report
            // disables the panel Image, and the art it still holds is the panel the row measures.
            Image disabledPanel = null;
            for (int i = 0; i < graphics.Length; i++)
            {
                if (graphics[i] is Image image
                    && image.sprite != null
                    && image.sprite.name.IndexOf("endgameStatsBG", StringComparison.OrdinalIgnoreCase) >= 0
                    && !IsCustomReportTransform(image.transform))
                {
                    if (image.enabled)
                        return image;
                    if (disabledPanel == null)
                        disabledPanel = image;
                }
            }

            if (disabledPanel != null)
                return disabledPanel;

            for (int i = 0; i < graphics.Length; i++)
            {
                Graphic graphic = graphics[i];
                // Alpha is deliberately not a criterion: the first apply attempt lands one
                // frame after FillEndGameStats, while the endgame animator may still have
                // the panel at the start of its fade-in.
                if (graphic == null
                    || !graphic.enabled
                    || graphic is TMP_Text
                    || IsTextMeshProSubMeshGraphic(graphic)
                    || IsCustomReportTransform(graphic.transform))
                {
                    continue;
                }

                if (!(graphic.transform is RectTransform rect)
                    || !TryGetLocalRectBounds(rect, coordinateRoot, out LocalRectBounds bounds)
                    || !bounds.HasAny)
                {
                    continue;
                }

                if (bounds.MinX > lowerBounds.MinX + 1f || bounds.MaxX < lowerBounds.MaxX - 1f)
                    continue;
                if (bounds.Height < lowerBounds.Height * PanelMinimumHeightInLowerBoxHeights)
                    continue;

                float area = bounds.Width * bounds.Height;
                if (area < bestArea)
                {
                    bestArea = area;
                    best = graphic;
                }
            }

            return best;
        }

        /// <summary>
        /// One Debug dump of everything under EndgameStats - path, activity, bounds in
        /// the report root's units, and for a graphic its type, color, sprite (with 9-slice
        /// border) and texture. This is the record the vanilla art lookups and the panel
        /// heuristic above are corrected against; nothing else in the repo describes the
        /// hierarchy. Once per report, so a 90-attempt retry loop cannot flood the log.
        /// </summary>
        private static void DumpEndgameStatsHierarchyOnce(HUDManager hud, RectTransform coordinateRoot)
        {
            if (_hierarchyDumped || coordinateRoot == null)
                return;

            _hierarchyDumped = true;
            RectTransform root = FindVanillaBottomRowCleanupRoot(hud, coordinateRoot);
            if (root == null)
                return;

            const int MaxEntries = 400;
            var builder = new StringBuilder();
            builder.Append("[MoonContracts.ReportDiag] EndgameStats hierarchy (#747), bounds in '")
                .Append(GetTransformPath(coordinateRoot))
                .Append("' units:");
            RectTransform[] rects = root.GetComponentsInChildren<RectTransform>(true);
            int written = 0;
            for (int i = 0; i < rects.Length && written < MaxEntries; i++)
            {
                RectTransform rect = rects[i];
                if (rect == null || IsCustomReportTransform(rect))
                    continue;

                written++;
                builder.Append('\n').Append(GetTransformPath(rect));
                builder.Append(" active=").Append(rect.gameObject.activeInHierarchy ? "Y" : "N");
                if (TryGetLocalRectBounds(rect, coordinateRoot, out LocalRectBounds bounds))
                    builder.Append(" bounds=").Append(FormatBounds(bounds));
                builder.Append(" size=(").Append(rect.rect.width.ToString("0.#")).Append(',')
                    .Append(rect.rect.height.ToString("0.#")).Append(')');
                builder.Append(" scale=").Append(rect.localScale.x.ToString("0.##"));

                Graphic graphic = rect.GetComponent<Graphic>();
                if (graphic == null)
                    continue;

                builder.Append(" graphic=").Append(graphic.GetType().Name);
                builder.Append(graphic.enabled ? "" : "(disabled)");
                builder.Append(" color=#").Append(ColorUtility.ToHtmlStringRGBA(graphic.color));
                if (graphic is Image image)
                {
                    builder.Append(" type=").Append(image.type);
                    if (image.sprite != null)
                    {
                        builder.Append(" sprite='").Append(image.sprite.name).Append('\'');
                        builder.Append(" spriteRect=(").Append(image.sprite.rect.width.ToString("0"))
                            .Append('x').Append(image.sprite.rect.height.ToString("0")).Append(')');
                        builder.Append(" border=").Append(image.sprite.border);
                        if (image.sprite.texture != null)
                            builder.Append(" tex='").Append(image.sprite.texture.name).Append('\'');
                    }
                }
                else if (graphic is RawImage raw)
                {
                    builder.Append(" tex='").Append(raw.texture != null ? raw.texture.name : "<null>").Append('\'');
                    builder.Append(" uv=").Append(raw.uvRect);
                }

                if (graphic.material != null)
                    builder.Append(" mat='").Append(graphic.material.name).Append('\'');
            }

            if (written >= MaxEntries)
                builder.Append("\n... (truncated)");
            ContractsBootstrap.Log?.LogDebug(builder.ToString());
        }

        private static RectTransform FindChildRectByName(RectTransform root, string name)
        {
            if (root == null || string.IsNullOrWhiteSpace(name))
                return null;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (child is RectTransform rect
                    && string.Equals(child.name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return rect;
                }
            }

            return null;
        }

        private static bool TryGetVanillaBottomRowBounds(
            HUDManager hud,
            RectTransform canvasRoot,
            out LocalRectBounds collectedBounds,
            out LocalRectBounds gradeBounds,
            out LocalRectBounds lowerBounds)
        {
            collectedBounds = new LocalRectBounds();
            gradeBounds = new LocalRectBounds();
            lowerBounds = new LocalRectBounds();

            if (hud?.statsUIElements == null || canvasRoot == null)
                return false;

            TryEncapsulateRect(FindUsefulParentRect(hud.statsUIElements.quotaNumerator, canvasRoot), canvasRoot, ref collectedBounds);
            TryEncapsulateRect(FindUsefulParentRect(hud.statsUIElements.quotaDenominator, canvasRoot), canvasRoot, ref collectedBounds);
            TryEncapsulateRect(FindUsefulParentRect(hud.statsUIElements.gradeLetter, canvasRoot), canvasRoot, ref gradeBounds);

            lowerBounds.Encapsulate(collectedBounds);
            lowerBounds.Encapsulate(gradeBounds);
            return lowerBounds.HasAny;
        }

        private static void HideVanillaBottomRowBlock(HUDManager hud, RectTransform reportRoot)
        {
            RestoreVanillaBottomRowBlock();
            if (hud?.statsUIElements == null || reportRoot == null)
                return;

            var hiddenDescriptions = new List<string>();
            var textCandidateDescriptions = new List<string>();
            TryGetVanillaBottomRowBounds(hud, reportRoot, out _, out _, out var lowerBounds);
            RectTransform cleanupRoot = FindVanillaBottomRowCleanupRoot(hud, reportRoot);

            HideVanillaBottomRowLabelsByText(cleanupRoot, reportRoot, lowerBounds, hiddenDescriptions, textCandidateDescriptions);
            HideVanillaBottomRowGraphicsByBounds(cleanupRoot, reportRoot, lowerBounds, hiddenDescriptions);
            HideVanillaBottomRowElement(hud.statsUIElements.quotaNumerator, reportRoot, hud.statsUIElements.gradeLetter, hiddenDescriptions);
            HideVanillaBottomRowElement(hud.statsUIElements.quotaDenominator, reportRoot, hud.statsUIElements.gradeLetter, hiddenDescriptions);
            HideVanillaBottomRowElement(hud.statsUIElements.gradeLetter, reportRoot, hud.statsUIElements.quotaNumerator, hiddenDescriptions);
            TrimVanillaOutlineSheet(cleanupRoot, reportRoot, hiddenDescriptions);

            ContractsBootstrap.Log?.LogDebug(
                "[MoonContracts.ReportDiag] Hidden vanilla bottom-row objects: " +
                $"count={hiddenDescriptions.Count}, lower={FormatBounds(lowerBounds)}, cleanupRoot='{DescribeTransform(cleanupRoot)}', " +
                $"textCandidates={(textCandidateDescriptions.Count > 0 ? string.Join("; ", textCandidateDescriptions.Take(8).ToArray()) : "<none>")}, " +
                $"objects={(hiddenDescriptions.Count > 0 ? string.Join("; ", hiddenDescriptions.Take(12).ToArray()) : "<none>")}" +
                (hiddenDescriptions.Count > 12 ? "; ..." : string.Empty));
        }

        private static RectTransform FindVanillaBottomRowCleanupRoot(HUDManager hud, RectTransform reportRoot)
        {
            if (hud?.endgameStatsAnimator != null
                && hud.endgameStatsAnimator.transform is RectTransform animatorRoot
                && reportRoot != null
                && reportRoot.IsChildOf(animatorRoot))
            {
                return animatorRoot;
            }

            for (Transform current = reportRoot != null ? reportRoot.parent : null; current != null; current = current.parent)
            {
                if (current is RectTransform rect
                    && current.name.IndexOf("EndgameStats", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return rect;
                }
            }

            return reportRoot;
        }

        private static void HideVanillaBottomRowLabelsByText(
            RectTransform cleanupRoot,
            RectTransform coordinateRoot,
            LocalRectBounds lowerBounds,
            List<string> hiddenDescriptions,
            List<string> textCandidateDescriptions)
        {
            if (cleanupRoot == null || coordinateRoot == null)
                return;

            TextMeshProUGUI[] texts = cleanupRoot.GetComponentsInChildren<TextMeshProUGUI>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                TextMeshProUGUI text = texts[i];
                if (text == null || IsCustomReportTransform(text.transform) || !IsVanillaBottomRowLabel(text.text))
                    continue;

                bool overlaps = true;
                LocalRectBounds textBounds = default;
                if (lowerBounds.HasAny
                    && TryGetLocalRectBounds(text.rectTransform, coordinateRoot, out textBounds))
                {
                    overlaps = textBounds.Overlaps(lowerBounds, 18f);
                }

                textCandidateDescriptions?.Add(
                    $"'{SanitizeLogText(text.text)}' overlap={overlaps} bounds={FormatBounds(textBounds)} path={DescribeTransform(text.transform)}");
                if (!overlaps)
                    continue;

                TryHideVanillaBottomRowObject(text.gameObject, hiddenDescriptions, $"text '{SanitizeLogText(text.text)}'");
            }
        }

        private static bool IsVanillaBottomRowLabel(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string value = text.Trim();
            return value.IndexOf("COLLECTED", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("GRADE", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void HideVanillaBottomRowGraphicsByBounds(
            RectTransform cleanupRoot,
            RectTransform coordinateRoot,
            LocalRectBounds lowerBounds,
            List<string> hiddenDescriptions)
        {
            if (cleanupRoot == null || coordinateRoot == null || !lowerBounds.HasAny)
                return;

            Graphic[] graphics = cleanupRoot.GetComponentsInChildren<Graphic>(true);
            for (int i = 0; i < graphics.Length; i++)
            {
                Graphic graphic = graphics[i];
                if (graphic == null
                    || graphic is TMP_Text
                    || IsTextMeshProSubMeshGraphic(graphic)
                    || IsCustomReportTransform(graphic.transform))
                {
                    continue;
                }

                if (!(graphic.transform is RectTransform rect)
                    || !TryGetLocalRectBounds(rect, coordinateRoot, out var graphicBounds)
                    || !graphicBounds.Overlaps(lowerBounds, 4f)
                    || !IsLikelyVanillaBottomRowGraphic(graphicBounds, lowerBounds))
                {
                    continue;
                }

                TryHideVanillaBottomRowObject(graphic.gameObject, hiddenDescriptions, $"graphic {graphic.GetType().Name}");
            }
        }

        private static bool IsTextMeshProSubMeshGraphic(Graphic graphic)
        {
            return graphic != null
                && graphic.GetType().Name.IndexOf("TMP_SubMeshUI", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsLikelyVanillaBottomRowGraphic(LocalRectBounds graphicBounds, LocalRectBounds lowerBounds)
        {
            if (!graphicBounds.HasAny || !lowerBounds.HasAny)
                return false;

            float width = graphicBounds.Width;
            float height = graphicBounds.Height;
            if (width <= 0.5f || height <= 0.5f)
                return false;

            float maxDecorativeWidth = Mathf.Max(lowerBounds.Width * 1.75f, lowerBounds.Height * 4f);
            if (width > maxDecorativeWidth)
                return false;

            if (height > lowerBounds.Height * 1.65f)
                return false;

            return true;
        }

        private static void HideVanillaBottomRowElement(
            TextMeshProUGUI text,
            RectTransform reportRoot,
            TextMeshProUGUI protectedSibling,
            List<string> hiddenDescriptions)
        {
            if (text == null || reportRoot == null)
                return;

            for (Transform current = text.transform; current != null && current != reportRoot; current = current.parent)
            {
                if (!(current is RectTransform rect))
                    continue;

                if (!IsSafeBottomRowHideTarget(rect, reportRoot, protectedSibling))
                    continue;

                TryHideVanillaBottomRowObject(rect.gameObject, hiddenDescriptions, $"field '{SanitizeLogText(text.text)}'");
            }
        }

        private static bool IsSafeBottomRowHideTarget(
            RectTransform target,
            RectTransform reportRoot,
            TextMeshProUGUI protectedSibling)
        {
            if (target == null || reportRoot == null)
                return false;

            if (target == reportRoot
                || target.GetComponent<Canvas>() != null
                || string.Equals(target.name, RowName, StringComparison.Ordinal))
                return false;

            if (protectedSibling != null && protectedSibling.transform.IsChildOf(target))
                return false;

            return target.IsChildOf(reportRoot);
        }

        private static bool TryHideVanillaBottomRowObject(
            GameObject obj,
            List<string> hiddenDescriptions,
            string reason)
        {
            if (obj == null || HiddenVanillaBottomRowObjects.Contains(obj))
                return false;

            HiddenVanillaBottomRowObjects.Add(obj);
            hiddenDescriptions?.Add($"{reason}: {DescribeTransform(obj.transform)}");
            obj.SetActive(false);
            return true;
        }

        private static void RestoreVanillaBottomRowBlock()
        {
            for (int i = HiddenVanillaBottomRowObjects.Count - 1; i >= 0; i--)
            {
                var obj = HiddenVanillaBottomRowObjects[i];
                if (obj != null)
                    obj.SetActive(true);
            }

            HiddenVanillaBottomRowObjects.Clear();
            ReassertedVanillaBottomRowObjects.Clear();
            RestoreVanillaOutlineSheet();
        }

        /// <summary>
        /// Vanilla's endgame animator activates the grade letter - and can activate the quota
        /// texts and other band graphics - late in its own timeline, which would undo a one-shot
        /// SetActive(false) and draw a second grade over the GRADE cell. One component on the
        /// row re-asserts every
        /// hidden object, and the trimmed outline sheet, in LateUpdate - after the animator has
        /// written for the frame - for as long as the row exists. It dies with the row, and
        /// Restore has already re-activated and forgotten the objects before that.
        /// </summary>
        private static void EnsureVanillaBottomRowSuppressor(RectTransform row)
        {
            if (row == null || row.GetComponent<VanillaBottomRowSuppressor>() != null)
                return;

            row.gameObject.AddComponent<VanillaBottomRowSuppressor>();
        }

        private static void ReassertVanillaBottomRowHidden()
        {
            for (int i = 0; i < HiddenVanillaBottomRowObjects.Count; i++)
            {
                GameObject obj = HiddenVanillaBottomRowObjects[i];
                if (obj == null || !obj.activeSelf)
                    continue;

                obj.SetActive(false);
                if (ReassertedVanillaBottomRowObjects.Add(obj))
                {
                    ContractsBootstrap.Log?.LogDebug(
                        "[MoonContracts.ReportDiag] Re-hid a vanilla bottom-row object the animator " +
                        $"re-activated: {DescribeTransform(obj.transform)}.");
                }
            }

            if (_trimmedOutlineSheet != null
                && _trimmedOutlineSheetSprite != null
                && _trimmedOutlineSheet.sprite != _trimmedOutlineSheetSprite)
            {
                _trimmedOutlineSheet.sprite = _trimmedOutlineSheetSprite;
            }
        }

        private sealed class VanillaBottomRowSuppressor : MonoBehaviour
        {
            private void LateUpdate()
            {
                ReassertVanillaBottomRowHidden();
            }
        }

        // The sheet and the panel must share their vertical edges to share pixel rows; a HUD
        // mod that moves one up or down without the other makes the cut land in the wrong
        // place. Widths are free: More Company stretches the panel and not the sheet.
        private const float OutlineSheetRectToleranceUnits = 2f;

        /// <summary>
        /// Swaps the vanilla outline sheet for a copy cut off at the measured band's
        /// top edge and shrinks its rect from the bottom by the same amount, so the player
        /// boxes stay put and the baked COLLECTED box and GRADE label are gone. Needs the
        /// measured panel art; a sheet whose rect does not match the panel's is left alone
        /// (the band clone then covers what it can).
        /// </summary>
        private static void TrimVanillaOutlineSheet(
            RectTransform cleanupRoot,
            RectTransform coordinateRoot,
            List<string> hiddenDescriptions)
        {
            RestoreVanillaOutlineSheet();
            if (cleanupRoot == null
                || coordinateRoot == null
                || !_vanillaPanelArt.HasValue
                || !_vanillaPanelArt.Value.HasBand
                || _vanillaPanelGraphic == null
                || _vanillaPanelSpriteHeight <= 0f)
            {
                return;
            }

            Image sheet = PerformanceReportSurfaceSprites.FindVanillaOutlineSheetImage(cleanupRoot);
            string skipReason = DescribeOutlineSheetTrimBlocker(sheet, coordinateRoot, out RectTransform sheetRect);
            if (skipReason != null)
            {
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] Vanilla outline sheet left untrimmed: " +
                    $"sheet={(sheet != null ? DescribeTransform(sheet.transform) : "<none>")}, " +
                    $"type={(sheet != null ? sheet.type.ToString() : "-")}, reason={skipReason}.");
                return;
            }

            float cutRows = _vanillaPanelArt.Value.BandTop;
            Sprite trimmed = PerformanceReportSurfaceSprites.GetOutlineSheetAboveBand(sheet.sprite, cutRows);
            if (trimmed == null)
                return;

            float cutUnits = sheetRect.rect.height * (cutRows / _vanillaPanelSpriteHeight);
            _trimmedOutlineSheet = sheet;
            _trimmedOutlineSheetOriginalSprite = sheet.sprite;
            _trimmedOutlineSheetOriginalSizeDelta = sheetRect.sizeDelta;
            _trimmedOutlineSheetOriginalAnchoredPosition = sheetRect.anchoredPosition;

            // Shrinking from the bottom: the height drops by the cut and the pivot moves up
            // by the pivot's share of it, which keeps the top edge exactly where it was for
            // any anchor setup.
            sheet.sprite = trimmed;
            _trimmedOutlineSheetSprite = trimmed;
            sheetRect.sizeDelta = new Vector2(sheetRect.sizeDelta.x, sheetRect.sizeDelta.y - cutUnits);
            sheetRect.anchoredPosition = new Vector2(
                sheetRect.anchoredPosition.x,
                sheetRect.anchoredPosition.y + (1f - sheetRect.pivot.y) * cutUnits);
            hiddenDescriptions?.Add(
                $"outline sheet trimmed {cutRows:0}px/{cutUnits:0.0}u: {DescribeTransform(sheet.transform)}");
        }

        /// <summary>
        /// Why the outline sheet cannot be trimmed, or null when it can. The cut is
        /// vertical - it removes rows from the bottom of the sheet's own sprite and shrinks the
        /// sheet's own rect by the same fraction - so it depends on the sheet sharing the panel
        /// sprite's height and the panel's vertical edges, never on the sheet's width. More
        /// Company scales `BGBoxes` 2.5x on X and leaves `Lines` at scale 1, so a four-edge
        /// equality check would bail and leave the baked GRADE label showing through
        /// the row; the sheet only has to sit horizontally inside the panel.
        /// </summary>
        private static string DescribeOutlineSheetTrimBlocker(Image sheet, RectTransform coordinateRoot, out RectTransform sheetRect)
        {
            sheetRect = null;
            if (sheet == null)
                return "no vanilla outline sheet under the cleanup root";
            if (sheet.type != Image.Type.Simple)
                return $"sheet image type {sheet.type} is not Simple";

            sheetRect = sheet.transform as RectTransform;
            if (sheetRect == null)
                return "sheet has no RectTransform";
            if (!Mathf.Approximately(sheet.sprite.rect.height, _vanillaPanelSpriteHeight))
                return $"sheet sprite height {sheet.sprite.rect.height:0} differs from panel sprite height {_vanillaPanelSpriteHeight:0}";
            if (!TryGetLocalRectBounds(sheetRect, coordinateRoot, out LocalRectBounds sheetBounds))
                return "sheet bounds could not be measured";
            if (!TryGetLocalRectBounds(_vanillaPanelGraphic.rectTransform, coordinateRoot, out LocalRectBounds panelBounds))
                return "panel bounds could not be measured";

            float tolerance = OutlineSheetRectToleranceUnits;
            string boundsText = $"sheet={FormatBounds(sheetBounds)}, panel={FormatBounds(panelBounds)}";
            if (Mathf.Abs(sheetBounds.MinY - panelBounds.MinY) > tolerance
                || Mathf.Abs(sheetBounds.MaxY - panelBounds.MaxY) > tolerance)
            {
                return "sheet vertical edges do not match the panel's (" + boundsText + ")";
            }

            if (sheetBounds.MinX < panelBounds.MinX - tolerance
                || sheetBounds.MaxX > panelBounds.MaxX + tolerance)
            {
                return "sheet extends horizontally past the panel (" + boundsText + ")";
            }

            return null;
        }

        private static void RestoreVanillaOutlineSheet()
        {
            if (_trimmedOutlineSheet != null)
            {
                _trimmedOutlineSheet.sprite = _trimmedOutlineSheetOriginalSprite;
                if (_trimmedOutlineSheet.transform is RectTransform rect)
                {
                    rect.sizeDelta = _trimmedOutlineSheetOriginalSizeDelta;
                    rect.anchoredPosition = _trimmedOutlineSheetOriginalAnchoredPosition;
                }
            }

            _trimmedOutlineSheet = null;
            _trimmedOutlineSheetOriginalSprite = null;
            _trimmedOutlineSheetSprite = null;
        }

        private static ReportCellVisual CreateCompactCategoryFrame(
            RectTransform row,
            ContractPerformanceReportBox box,
            int index,
            IReadOnlyList<ContractPerformanceReportBox> boxes)
        {
            GetCompactCategoryAnchors(row, index, boxes, out Vector2 anchorMin, out Vector2 anchorMax);

            var obj = new GameObject(CellFrameNamePrefix + SanitizeObjectNameFragment(box.Heading));
            obj.transform.SetParent(row, false);

            var rect = obj.AddComponent<RectTransform>();
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            var image = obj.AddComponent<Image>();
            image.color = PanelColor;
            image.raycastTarget = false;

            List<Image> borders = CreateCellFrameBorders(rect);
            Image sweep = CreateActiveScanlineSweep(rect);
            GameObject directionArrow = box.IsFinalQuota
                ? CreateFinalQuotaDirectionArrow(rect, box)
                : null;
            return new ReportCellVisual(rect, image, borders, sweep, directionArrow);
        }

        /// <summary>
        /// The vanilla player boxes are outlined with a grungy, broken rule, and clean 2px lines
        /// would make the strip read as a different program's
        /// UI. Preferred source is vanilla's own 9-sliced box sprite; where that cannot be
        /// found the four rules carry a seeded grain tile instead, which wears the same way
        /// without depending on an asset we cannot verify from outside the game.
        ///
        /// Either shape returns a list of Images, because every later pass - the reveal fade,
        /// the active highlight, the confirm flash - drives the whole border through that one
        /// list and must not care which shape it got.
        /// </summary>
        private static List<Image> CreateCellFrameBorders(RectTransform rect)
        {
            Sprite vanillaFrame = PerformanceReportSurfaceSprites.VanillaBoxFrameSprite;
            if (vanillaFrame != null)
            {
                var frame = CreateBorderLine(
                    rect,
                    CellFrameSliceName,
                    Vector2.zero,
                    Vector2.one,
                    Vector2.zero,
                    Vector2.zero,
                    NeutralColor,
                    vanillaFrame,
                    Image.Type.Sliced);
                // The cell already has its own fill behind this; the sprite contributes the
                // outline only, so its centre is dropped rather than doubling the panel.
                frame.fillCenter = false;
                // The 9-slice border is in sheet pixels, and Image draws it at canvas
                // scale unless told otherwise - about 1.7x heavier than the sheet as vanilla
                // stretches it. Draw it at the sheet's own pixels-per-unit instead.
                frame.pixelsPerUnitMultiplier = PerformanceReportSurfaceSprites.VanillaBoxFramePixelsPerUnitMultiplier(rect);
                return new List<Image> { frame };
            }

            // The fallback rules are as thick as vanilla's, measured from the sheet
            // (about 6 px at about 1.72 px per unit), not a fixed 2 units.
            float rule = PerformanceReportSurfaceSprites.VanillaRuleThicknessUnits();
            Sprite horizontalGrain = PerformanceReportSurfaceSprites.GetDistressSprite(true);
            Sprite verticalGrain = PerformanceReportSurfaceSprites.GetDistressSprite(false);
            return new List<Image>
            {
                CreateBorderLine(rect, "Top", new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0f, -rule), new Vector2(0f, 0f), NeutralColor, horizontalGrain),
                CreateBorderLine(rect, "Bottom", new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, 0f), new Vector2(0f, rule), NeutralColor, horizontalGrain),
                CreateBorderLine(rect, "Left", new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0f), new Vector2(rule, 0f), NeutralColor, verticalGrain),
                CreateBorderLine(rect, "Right", new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(-rule, 0f), new Vector2(0f, 0f), NeutralColor, verticalGrain),
            };
        }

        private static GameObject CreateFinalQuotaDirectionArrow(RectTransform parent, ContractPerformanceReportBox box)
        {
            if (parent == null || box == null || !box.HasStartAmount || box.Amount == box.StartAmount)
                return null;

            bool pointsUp = box.Amount > box.StartAmount;
            var obj = new GameObject(pointsUp ? DirectionArrowUpName : DirectionArrowDownName);
            obj.transform.SetParent(parent, false);
            var rect = obj.AddComponent<RectTransform>();
            rect.anchorMin = ReportLayout.RevisedQuotaArrowAnchorMin;
            rect.anchorMax = ReportLayout.RevisedQuotaArrowAnchorMax;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            var image = obj.AddComponent<Image>();
            image.raycastTarget = false;
            image.preserveAspect = true;
            // The arrow states the sign of the quota move, so it takes the
            // sign convention's hue like every other value in the row.
            image.color = DirectionArrowColor(pointsUp);
            image.sprite = pointsUp
                ? LoadFinalQuotaArrowSprite(ref _finalQuotaIncreaseArrowSprite, FinalQuotaArrowUpIcon)
                : LoadFinalQuotaArrowSprite(ref _finalQuotaDecreaseArrowSprite, FinalQuotaArrowDownIcon);

            obj.SetActive(false);
            return obj;
        }

        private static Sprite LoadFinalQuotaArrowSprite(ref Sprite cached, string icon)
        {
            if (cached == null)
                cached = EmbeddedSprites.Load("PerformanceReportIcons." + icon + ".png", icon, FilterMode.Bilinear);
            return cached;
        }

        private static void SetFinalQuotaDirectionArrowActive(
            ReportCellVisual visual,
            ContractPerformanceReportBox box,
            bool active)
        {
            if (visual?.DirectionArrow == null)
                return;

            bool visible = active
                && box != null
                && box.IsFinalQuota
                && box.HasStartAmount
                && box.Amount != box.StartAmount;

            visual.DirectionArrow.SetActive(visible);
        }

        private static void CreateVanillaBottomRowScrubMask(RectTransform row, Graphic vanillaPanel, int footerLines)
        {
            if (row == null)
                return;

            // With the outline sheet trimmed there is nothing under the row but the
            // vanilla band plate itself, which is the one fill that cannot fail to match it.
            // The plate is translucent, so even a 1:1 clone drawn over it doubles its alpha
            // and reads as a darker strip; the row draws no fill at all.
            if (OutlineSheetTrimmed)
                return;

            // Otherwise the band plate is cloned 1:1 over the sheet to cover what it can:
            // same pixels, same material, same live color.
            if (TryCreateVanillaPanelClone(row, vanillaPanel))
                return;

            var obj = new GameObject(VanillaBottomScrubName);
            obj.transform.SetParent(row, false);

            var rect = obj.AddComponent<RectTransform>();
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            // Down past the row's bottom over the footer strip, which shares the scrub (every line).
            rect.offsetMin = new Vector2(-4f, -2f - PerformanceReportCellLayout.FooterReserveFor(ReportLayout.FooterReserve, footerLines));
            rect.offsetMax = new Vector2(4f, 2f);

            var image = obj.AddComponent<Image>();
            image.color = VanillaBottomRowScrubColor;
            image.raycastTarget = false;

            CreateScanlineOverlay(rect);
            CreateBottomRowScrubRule(rect, "TopRule", new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0f, -0.75f), new Vector2(0f, 0.75f));
            CreateBottomRowScrubRule(rect, "BottomRule", new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, -0.75f), new Vector2(0f, 0.75f));
        }

        /// <summary>
        /// Clones the vanilla panel graphic as the row's fill. The clone copies what
        /// the source draws with (sprite or texture, image type, material) and then tracks the
        /// source's color every frame through <see cref="VanillaPanelCloneFollower"/>, so the
        /// endgame animator's fade-in and any theme retint of the panel reach the strip too.
        /// If Y4NGZUI has hung a theme mesh effect on the source, the same effect is mirrored
        /// onto the clone, or a colored preset would retint the panel and leave the strip red.
        /// The native graphic's color/material remain animator-owned; the same small mesh
        /// opacity adjustment used on its backing is applied independently to the clone.
        /// </summary>
        private static bool TryCreateVanillaPanelClone(RectTransform row, Graphic source)
        {
            // Only the band plate is cloned, and only 1:1. The previous pass stretched the
            // whole padded endgameStatsBG sprite into the row, which squeezed its baked
            // scanlines and its transparent padding into a washed band; without the measured
            // band there is nothing honest to clone, so the opaque scrub takes over.
            if (row == null
                || !(source is Image sourceImage)
                || sourceImage.sprite == null
                || !_vanillaPanelBand.HasValue)
            {
                return false;
            }

            Sprite bandSprite = PerformanceReportSurfaceSprites.GetPanelBandSprite(sourceImage.sprite);
            if (bandSprite == null)
                return false;

            var obj = new GameObject(VanillaPanelCloneName);
            obj.transform.SetParent(row, false);

            // Sized to the whole band plate - slant included - and positioned from the row's
            // own placement, so it covers the vanilla COLLECTED box and labels on the Lines
            // sheet even when the cells made the row shorter than the plate. The row is
            // centre-anchored and centre-pivoted, so its anchoredPosition is its centre in
            // the same units the band was measured in.
            VanillaBandPlacement band = _vanillaPanelBand.Value;
            float rowTopY = row.anchoredPosition.y + row.sizeDelta.y * 0.5f;
            var rect = obj.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 1f);
            rect.anchorMax = new Vector2(0.5f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(band.CenterX - row.anchoredPosition.x, band.TopY - rowTopY);
            rect.sizeDelta = new Vector2(band.Width, band.TopY - band.ArtBottomY);

            var image = obj.AddComponent<Image>();
            image.sprite = bandSprite;
            image.type = Image.Type.Simple;
            image.preserveAspect = false;
            image.material = source.material;
            image.color = source.color;
            image.raycastTarget = false;
            PerformanceReportThemeMeshEffect.TryMirror(source, image);
            if (_reportBackingOpacity != null && _reportBackingOpacity.enabled)
                obj.AddComponent<ReportBackingOpacity>();
            obj.AddComponent<VanillaPanelCloneFollower>().Bind(source, image);
            return true;
        }

        /// <summary>
        /// Keeps a panel clone's color equal to its source's. One component per report, one
        /// color copy per frame, and it removes its own object if the source goes away. It
        /// also draws only while its source does, so a HUD theme that hides the panel
        /// hides the clone with it.
        /// </summary>
        private sealed class VanillaPanelCloneFollower : MonoBehaviour
        {
            private Graphic _source;
            private Graphic _target;

            internal void Bind(Graphic source, Graphic target)
            {
                _source = source;
                _target = target;
            }

            private void LateUpdate()
            {
                if (_target == null)
                    return;

                if (_source == null)
                {
                    Destroy(gameObject);
                    return;
                }

                if (_target.color != _source.color)
                    _target.color = _source.color;
                if (_target.enabled != _source.enabled)
                    _target.enabled = _source.enabled;
            }
        }

        // The CanvasGroup EndgameStats.anim fades the report body with: the one on vanilla's Text, the
        // parent of the quota figures. Null when the quota label or the group is missing.
        private static CanvasGroup FindVanillaReportBodyGroup(HUDManager hud)
        {
            TextMeshProUGUI quota = hud != null && hud.statsUIElements != null ? hud.statsUIElements.quotaNumerator : null;
            return quota != null ? quota.GetComponentInParent<CanvasGroup>() : null;
        }

        /// <summary>
        /// A row placed outside vanilla's report body copies the body's alpha onto its own CanvasGroup each
        /// frame, so it still fades out with the panel. Stops copying once either group is gone.
        /// </summary>
        private sealed class ReportRowFadeFollower : MonoBehaviour
        {
            private CanvasGroup _source;
            private CanvasGroup _target;

            internal void Bind(CanvasGroup source, CanvasGroup target)
            {
                _source = source;
                _target = target;
            }

            private void LateUpdate()
            {
                if (_source != null && _target != null && _target.alpha != _source.alpha)
                    _target.alpha = _source.alpha;
            }
        }

        private static void ApplyReportBackingOpacity(Graphic backing)
        {
            // Only known background art. A HUD replacement selected by the placement
            // heuristic might combine text/outlines in one graphic, so leave it untouched.
            if (!(backing is Image image) || image.sprite == null
                || image.sprite.name.IndexOf("endgameStatsBG", StringComparison.OrdinalIgnoreCase) < 0)
            {
                RestoreReportBackingOpacity();
                return;
            }
            var effect = backing.GetComponent<ReportBackingOpacity>();
            if (_reportBackingOpacity != effect) RestoreReportBackingOpacity();
            _reportBackingOpacity = effect ?? backing.gameObject.AddComponent<ReportBackingOpacity>();
            _reportBackingOpacity.enabled = true;
            backing.SetVerticesDirty();
        }

        private static void RestoreReportBackingOpacity()
        {
            if (_reportBackingOpacity != null) _reportBackingOpacity.enabled = false;
            _reportBackingOpacity = null;
        }

        // Rebuilt from the graphic's original vertices on each Canvas pass, so neither
        // retries nor the animator's fade multiply opacity repeatedly. Disabling the effect
        // restores the native mesh; RGB, sprite scanlines, frames and text are untouched.
        private sealed class ReportBackingOpacity : BaseMeshEffect
        {
            public override void ModifyMesh(VertexHelper vertices)
            {
                if (!IsActive() || vertices == null) return;
                UIVertex vertex = default;
                for (int i = 0; i < vertices.currentVertCount; i++)
                {
                    vertices.PopulateUIVertex(ref vertex, i);
                    Color color = vertex.color;
                    color.a *= ReportLayout.BackingOpacityMultiplier;
                    vertex.color = color;
                    vertices.SetUIVertex(vertex, i);
                }
            }
        }

        private static void CreateBottomRowScrubRule(
            RectTransform parent,
            string name,
            Vector2 anchorMin,
            Vector2 anchorMax,
            Vector2 offsetMin,
            Vector2 offsetMax)
        {
            CreateBorderLine(parent, name, anchorMin, anchorMax, offsetMin, offsetMax, VanillaBottomRowRuleColor);
        }

        /// <summary>
        /// The CRT wash the scrub mask covered up, put back over the mask and under the
        /// cells. It is a child of the mask so it is guaranteed to sit above the opaque fill
        /// and below every cell without depending on sibling ordering elsewhere in the row.
        /// The tile is cached process-wide, so this costs one Image and no per-frame work.
        /// </summary>
        private static void CreateScanlineOverlay(RectTransform parent)
        {
            Sprite tile = PerformanceReportSurfaceSprites.GetScanlineSprite();
            if (tile == null)
                return;

            Image overlay = CreateBorderLine(
                parent,
                ScanlineOverlayName,
                Vector2.zero,
                Vector2.one,
                Vector2.zero,
                Vector2.zero,
                CellChromeColor,
                tile);
            overlay.color = UiPalette.WithAlpha(CellChromeColor, ReportLayout.ScanlineOverlayAlpha);
        }

        private static Image CreateActiveScanlineSweep(RectTransform parent)
        {
            var sweep = CreateBorderLine(
                parent,
                "ActiveScanlineSweep",
                new Vector2(0.08f, 0f),
                new Vector2(0.92f, 0f),
                new Vector2(0f, -0.35f),
                new Vector2(0f, 0.35f),
                NeutralColor,
                PerformanceReportSurfaceSprites.GetDistressSprite(horizontal: true));
            sweep.color = new Color(NeutralColor.r, NeutralColor.g, NeutralColor.b, 0.30f);
            sweep.gameObject.SetActive(false);
            return sweep;
        }

        private static Image CreateBorderLine(
            RectTransform parent,
            string name,
            Vector2 anchorMin,
            Vector2 anchorMax,
            Vector2 offsetMin,
            Vector2 offsetMax,
            Color color,
            Sprite sprite = null,
            Image.Type spriteType = Image.Type.Tiled)
        {
            var obj = new GameObject(name);
            obj.transform.SetParent(parent, false);

            var rect = obj.AddComponent<RectTransform>();
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.offsetMin = offsetMin;
            rect.offsetMax = offsetMax;

            var image = obj.AddComponent<Image>();
            image.color = color;
            image.raycastTarget = false;
            if (sprite != null)
            {
                image.sprite = sprite;
                image.type = spriteType;
            }

            return image;
        }

        private static void CreateCompactCategoryText(
            RectTransform row,
            TextMeshProUGUI template,
            ContractPerformanceReportBox box,
            int index,
            IReadOnlyList<ContractPerformanceReportBox> boxes,
            Dictionary<ContractPerformanceReportBox, ReportCellVisual> visuals,
            List<AnimatedAmount> animated)
        {
            GetCompactCategoryAnchors(row, index, boxes, out Vector2 anchorMin, out Vector2 anchorMax);

            var obj = new GameObject(CellTextNamePrefix + SanitizeObjectNameFragment(box.Heading));
            obj.transform.SetParent(row, false);
            var rect = obj.AddComponent<RectTransform>();
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            ReportCellVisual visual = null;
            visuals?.TryGetValue(box, out visual);
            if (visual != null)
                visual.TextRoot = obj;

            // Two bands in every cell - the heading above, the value below on one shared baseline - at
            // fixed sizes, so all five cells read as one row of vanilla type: heading 11, value 14, the grade
            // letter 1.6 times the value. Only a value may shrink, to fit a long word in its cell.
            bool isGrade = box.Kind == ReportPerformanceBoxKind.Grade;
            float primaryMaxX = box.Kind == ReportPerformanceBoxKind.RevisedQuota
                ? ReportLayout.RevisedQuotaPrimaryMaxX
                : 1f - ReportLayout.BandInsetX;

            var headingText = CreateText(
                rect,
                template,
                HeadingTextName,
                box.Heading,
                ReportLayout.BandInsetX,
                ReportLayout.HeadingMinY,
                1f - ReportLayout.BandInsetX,
                ReportLayout.HeadingMaxY,
                ReportLayout.HeadingFontSize,
                TextAlignmentOptions.Center,
                autoSize: false);
            headingText.color = CellChromeColor;

            // TMP's Baseline alignment puts the baseline at the centre of the text rect, so the rect is mirrored
            // below PrimaryMinY and every value, the grade letter included, stands on the same line.
            var primaryText = CreateText(
                rect,
                template,
                PrimaryTextName,
                FormatInitialAmount(box),
                ReportLayout.BandInsetX,
                2f * ReportLayout.PrimaryMinY - ReportLayout.PrimaryMaxY,
                primaryMaxX,
                ReportLayout.PrimaryMaxY,
                isGrade ? ReportLayout.GradeFontSize : ReportLayout.PrimaryFontSize,
                TextAlignmentOptions.Baseline,
                autoSize: true);
            RegisterPrimaryValue(primaryText, box);

            animated?.Add(new AnimatedAmount(primaryText, box, visual));
        }

        /// <summary>
        /// The footer lines (<see cref="ContractPerformanceReportData.FooterLines"/>), each centred under the
        /// cells across the row's width, one text a line, stacked a FooterReserve apart from the row down
        /// (<see cref="PerformanceReportCellLayout.FooterLineOffsets"/>; the first is the footer's base rect), and
        /// built hidden: the sequence shows them together on the vanilla scrap line's beat. Empty, and nothing built,
        /// when the report has no footer line; a blank line keeps its place and draws nothing.
        /// </summary>
        private static TextMeshProUGUI[] CreateReportFooter(RectTransform row, TextMeshProUGUI template, string[] footerLines)
        {
            if (row == null || template == null || footerLines == null || footerLines.Length == 0)
                return Array.Empty<TextMeshProUGUI>();

            var footers = new List<TextMeshProUGUI>(footerLines.Length);
            for (int line = 0; line < footerLines.Length; line++)
            {
                if (string.IsNullOrWhiteSpace(footerLines[line]))
                    continue;

                TextMeshProUGUI footer = CreateText(
                    row,
                    template,
                    FooterTextName,
                    footerLines[line],
                    0f,
                    0f,
                    1f,
                    0f,
                    ReportLayout.FooterFontSize,
                    TextAlignmentOptions.Center,
                    autoSize: true);
                PerformanceReportCellLayout.FooterLineOffsets(
                    line, ReportLayout.FooterReserve, ReportLayout.FooterGap, out float bottom, out float top);
                RectTransform rect = footer.rectTransform;
                rect.pivot = new Vector2(0.5f, 1f);
                rect.offsetMin = new Vector2(0f, bottom);
                rect.offsetMax = new Vector2(0f, top);
                footer.color = CellChromeColor;
                footer.gameObject.SetActive(false);
                footers.Add(footer);
            }

            return footers.ToArray();
        }

        private static int FooterLineCount(ContractPerformanceReportData report)
        {
            return report != null && report.FooterLines != null ? report.FooterLines.Length : 0;
        }

        private static string SanitizeObjectNameFragment(string value)
        {
            return string.IsNullOrEmpty(value) ? "Cell" : value.Replace(" ", string.Empty);
        }

        /// <summary>
        /// Where cell <paramref name="index"/> goes inside the row. The geometry itself is
        /// <see cref="PerformanceReportCellLayout"/>, a pure function of the row rect and the
        /// cell count: equal cells that always span the row.
        /// </summary>
        private static void GetCompactCategoryAnchors(
            RectTransform row,
            int index,
            IReadOnlyList<ContractPerformanceReportBox> boxes,
            out Vector2 anchorMin,
            out Vector2 anchorMax)
        {
            ReportCellRect cell = PerformanceReportCellLayout.Solve(
                ReportLayout.CellLayout,
                row != null ? row.rect.width : 1f,
                row != null ? row.rect.height : 1f,
                boxes != null ? boxes.Count : 0,
                index);

            anchorMin = new Vector2(cell.MinX, cell.MinY);
            anchorMax = new Vector2(cell.MaxX, cell.MaxY);
        }

        private static TextMeshProUGUI CreateText(
            RectTransform parent,
            TextMeshProUGUI template,
            string name,
            string value,
            float minX,
            float minY,
            float maxX,
            float maxY,
            float fontSize,
            TextAlignmentOptions alignment,
            bool autoSize = true)
        {
            var obj = new GameObject(name);
            obj.transform.SetParent(parent, false);
            var rect = obj.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(minX, minY);
            rect.anchorMax = new Vector2(maxX, maxY);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            var text = obj.AddComponent<TextMeshProUGUI>();
            text.text = value ?? string.Empty;
            ApplyReportFont(text, template);
            text.fontStyle = FontStyles.Normal;
            text.fontSize = fontSize;
            text.enableAutoSizing = autoSize;
            text.fontSizeMin = ReportLayout.TextAutoSizeMin;
            text.fontSizeMax = fontSize;
            text.alignment = alignment;
            text.enableWordWrapping = false;
            text.overflowMode = TextOverflowModes.Ellipsis;
            text.raycastTarget = false;
            text.color = NeutralColor;
            text.characterSpacing = template.characterSpacing;
            return text;
        }

        /// <summary>
        /// The row draws in the game's distance-field 3270 face (<see cref="VanillaFonts.TryGetHud3270Sdf"/>),
        /// the face vanilla's report labels use, with the font's own material unless the template already draws that
        /// face; the template's font and material when the face cannot be found.
        /// </summary>
        private static void ApplyReportFont(TextMeshProUGUI text, TextMeshProUGUI template)
        {
            if (VanillaFonts.TryGetHud3270Sdf(out TMP_FontAsset sdf) && sdf != null && template.font != sdf)
            {
                text.font = sdf;
                return;
            }

            text.font = template.font;
            if (template.fontSharedMaterial != null)
                text.fontSharedMaterial = template.fontSharedMaterial;
        }

        internal static void BeginPerformanceReportDelay(HUDManager hud, string reason, string pendingDescription)
        {
            bool alreadyOpen = XpHandoff.ReportOpen;
            XpHandoff.OpenReport(Time.realtimeSinceStartup);
            SuppressControlTipLinesForReport(hud, true);

            string message =
                "[MoonContracts.ReportDiag] Opened the performance report XP/token hold: " +
                $"reason='{reason ?? "unspecified"}', alreadyOpen={alreadyOpen}, " +
                $"pending={pendingDescription ?? "<none>"}, {XpHandoff.FormatForLog()}.";
            // Debug either way: the report's single Info summary is
            // emitted by TryApply, and this line's own reason detail is diagnostic.
            ContractsBootstrap.Log?.LogDebug(message);
        }

        internal static void CancelPerformanceReportDelay(HUDManager hud, string reason)
        {
            if (ReferenceEquals(hud, HUDManager.Instance))
                RoundEndTheme.ClearReportOverride();
            bool wasOpen = XpHandoff.ReportOpen;
            XpHandoff.CloseReport(Time.realtimeSinceStartup);
            // Nothing pauses or seeks the endgame clip, so the re-show leaves it where it is and the
            // level box makes its own entrance.
            StartXpHandoff(hud);
            RestoreControlTipLinesAfterReportClose(hud);
            if (wasOpen)
            {
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] Cancelled performance report XP/token delay: " +
                    $"reason='{reason ?? "unspecified"}', {XpHandoff.FormatForLog()}.");
            }
        }

        /// <summary>
        /// The report's sequence (<see cref="RunReportSequence"/>) over <paramref name="cells"/>, the
        /// legacy row's or a themed prefab's, on this report's clock, with its sounds and XP hand-off.
        /// </summary>
        /// <param name="preview">
        /// The debug preview plays the same sequence but owns no round-end state. It
        /// never opens the XP hand-off and never hides the control tips.
        /// </param>
        private static IEnumerator AnimateQuotaNumbers(HUDManager hud, IPerformanceReportCells cells, int visibleBoxCount, bool preview)
        {
            float speed = ClampReportSpeed(ContractsBootstrap.ReportSpeed?.Value ?? DefaultReportSpeed);
            if (EndgameStatsSpeed.Hold(hud != null ? hud.endgameStatsAnimator : null, speed, out float foundSpeed))
            {
                ContractsBootstrap.Log?.LogDebug(
                    $"[MoonContracts] Endgame stats animator held at speed {speed:0.00}, found {foundSpeed:0.00}.");
            }

            return RunReportSequence(
                new ReportSequenceHost(hud, cells, visibleBoxCount, preview, speed), cells, preview,
                new StockPlayerRows(hud.statsUIElements));
        }

        private static void ShowSettledAmounts(List<AnimatedAmount> amounts, TextMeshProUGUI[] footers)
        {
            for (int i = 0; i < amounts.Count; i++)
            {
                AnimatedAmount item = amounts[i];
                SetCellVisible(item.Visual, true);
                ApplyCellAlpha(item.Visual, 1f);
                SetCellActive(item.Visual, false);
                if (item.Text != null)
                    item.Text.text = FormatFinalAmount(item.Box);
                if (item.Box != null)
                    SetFinalQuotaDirectionArrowActive(item.Visual, item.Box,
                        item.Box.IsFinalQuota && item.Box.HasStartAmount && item.Box.Amount != item.Box.StartAmount);
            }

            ShowFooterTexts(footers);
        }

        // Every footer line at once, the one unit the footer beat shows.
        private static void ShowFooterTexts(TextMeshProUGUI[] footers)
        {
            if (footers == null)
                return;

            for (int i = 0; i < footers.Length; i++)
            {
                if (footers[i] != null)
                    footers[i].gameObject.SetActive(true);
            }
        }

        private static int CountAnimatedReportValueCells(IPerformanceReportCells cells)
        {
            int count = 0;
            for (int i = 0; i < cells.Count; i++)
            {
                if (ShouldAnimateNumeric(cells.Box(i)))
                    count++;
            }

            return count;
        }

        // The endgame animator's stats triggers and the current report's epoch (EndgameStatsTriggerEpoch).
        private static readonly EndgameStatsTriggerEpoch EndgameStatsEpoch = new EndgameStatsTriggerEpoch();

        /// <summary>
        /// <see cref="MoonContractPenaltyAnimationPatch"/>'s postfix, for each trigger actually set on
        /// <c>HUDManager.Instance.endgameStatsAnimator</c>: vanilla's displayStats or displayStatsChallenge
        /// (StartOfRound.cs:3229/3233), or the preview's (<see cref="OpenPreviewPanel"/>), starts the clip a report
        /// whose epoch has begun may follow.
        /// </summary>
        internal static void NoteEndgameStatsTrigger(string name)
        {
            if (string.Equals(name, VanillaEndgameStatsDisplayTriggerName, StringComparison.Ordinal)
                || string.Equals(name, VanillaEndgameStatsDisplayChallengeTriggerName, StringComparison.Ordinal))
            {
                EndgameStatsEpoch.NoteTrigger(Time.frameCount);
            }
        }

        /// <summary>
        /// A report's epoch begins - the round's stats were filled (the FillEndGameStats postfix, before
        /// the report is queued) or the preview is about to open the panel. Its clock ignores the endgame animator
        /// until a stats trigger set after this reaches it. The stock rows an earlier report's sequence hid show again.
        /// </summary>
        internal static void BeginEndgameStatsEpoch()
        {
            EndgameStatsEpoch.BeginEpoch();
            ShowHiddenStockRows();
        }

        // Every stock row object a report sequence hid that still exists, shown again. A stopped sequence
        // (StopCoroutine) never runs its finally, so every fill and Restore run this too.
        private static void ShowHiddenStockRows()
        {
            for (int i = 0; i < HiddenStockRowObjects.Count; i++)
            {
                if (HiddenStockRowObjects[i] != null)
                    HiddenStockRowObjects[i].SetActive(true);
            }

            HiddenStockRowObjects.Clear();
        }

        /// <summary>
        /// This frame's reading of the endgame animator for the running report's clock. Before the report's
        /// trigger has reached the animator its state is an earlier round's finished clip (or the preview's close
        /// seek), and the epoch drops it.
        /// </summary>
        private static EndgameStatsReading ReadEndgameStatsForReport(HUDManager hud)
        {
            bool readable = TryGetEndgameStatsClipSeconds(hud, out float seconds);
            return EndgameStatsEpoch.Read(
                Time.frameCount, hud != null && hud.endgameStatsAnimator != null, readable, seconds);
        }

        /// <summary>
        /// How far the endgame animator is into its stats clip, in the clip's own seconds at any animator speed
        /// (<see cref="TryStockClipSeconds"/>), past the clip's end included; false while the animator is missing,
        /// inactive, in a transition, in another state or at speed 0. Whose clip it is, this round's or an earlier one's,
        /// it does not say.
        /// </summary>
        private static bool TryGetEndgameStatsClipSeconds(HUDManager hud, out float seconds)
        {
            seconds = 0f;
            Animator animator = hud != null ? hud.endgameStatsAnimator : null;
            if (animator == null || !animator.isActiveAndEnabled || animator.IsInTransition(0))
                return false;

            AnimatorStateInfo state = animator.GetCurrentAnimatorStateInfo(0);
            if (!IsEndgameStatsState(state))
                return false;

            return TryStockClipSeconds(state.normalizedTime, state.length, animator.speed, out seconds);
        }

        internal static bool ShouldDelayDaysLeftPopup()
        {
            return XpHandoff.OwnsScreen
                || Time.realtimeSinceStartup < _delayDaysLeftUntilRealtime;
        }

        // Vanilla's order is report, XP, fines, days left, so days left also waits out
        // the XP meter and, only when this round's hand-off deferred and then fired the fines
        // panel, that panel while it is still playing. A round without a report keeps vanilla's
        // own timing: days left is never held for a fines panel the hand-off did not move.
        internal static bool ShouldDelayDaysLeftPopup(HUDManager hud)
        {
            return ShouldDelayDaysLeftPopup()
                || IsXpMeterAnimating(hud)
                || (XpHandoff.FiredDeferredPenalty && IsFinesPanelPlaying(hud))
                || (hud != null && hud.displayingNewQuota);
        }

        /// <summary>
        /// Resolved by Y4NGZUpgrades (ProgressionXpBarUi) via reflection - static, one
        /// HUDManager parameter: its XP/token coroutine parks on this before playing any audio
        /// or meter movement. True exactly from the report opening to the frame the XP hand-off
        /// replays the queued call. Only that hand-off, a release for a level box that
        /// cannot show, or a round reset drops it; no timer does.
        /// </summary>
        internal static bool ShouldHoldXpPresentation(HUDManager hud)
        {
            return XpHandoff.HoldsPresentation;
        }

        /// <summary>
        /// Starts the one hand-off run for the report that just closed, on the plugin's
        /// own host so a HUD torn down mid-way cannot take it along. A newer close replaces an
        /// older run; nothing starts while the report is open or once the hold has dropped.
        /// </summary>
        private static void StartXpHandoff(HUDManager hud)
        {
            if (XpHandoff.ReportOpen || !XpHandoff.HoldsPresentation)
                return;

            MonoBehaviour host = Plugin.CoroutineHost;
            if (host == null)
                host = hud;
            if (host == null)
            {
                if (XpHandoff.ReleaseWithoutWindow("no coroutine host for the level box re-show", Time.realtimeSinceStartup))
                    HandBackXpWindow(hud);
                return;
            }

            int run = ++_xpHandoffRun;
            host.StartCoroutine(RunXpHandoff(hud, run));
        }

        private enum XpHandoffPhase
        {
            ReShow,
            Hold,
            Window,
        }

        /// <summary>
        /// Re-show the level box once, hold until it is on screen and hand off in that
        /// frame, then keep the window until the stats clip has played out. Every exit is a
        /// fact about the box or the animator; a reset ends it by dropping the hold.
        /// </summary>
        private static IEnumerator RunXpHandoff(HUDManager hud, int run)
        {
            XpHandoffPhase phase = XpHandoffPhase.ReShow;
            while (StepXpHandoff(hud, run, ref phase))
                yield return null;
        }

        /// <summary>
        /// One frame of <see cref="RunXpHandoff"/>; false once the run is over. An
        /// exception from the Unity reads ends the run through the hold's own exits, so the
        /// hold Y4NGZUpgrades reads never outlives its driver.
        /// </summary>
        private static bool StepXpHandoff(HUDManager hud, int run, ref XpHandoffPhase phase)
        {
            try
            {
                if (phase == XpHandoffPhase.ReShow)
                {
                    if (!ReShowLevelUpBox(hud, out string cannotShowReason))
                    {
                        if (XpHandoff.ReleaseWithoutWindow(cannotShowReason, Time.realtimeSinceStartup))
                            HandBackXpWindow(hud);
                        return false;
                    }

                    phase = XpHandoffPhase.Hold;
                }

                if (phase == XpHandoffPhase.Hold)
                {
                    if (run == _xpHandoffRun && XpHandoff.HoldsPresentation && !XpHandoff.ReportOpen)
                    {
                        float now = Time.realtimeSinceStartup;
                        if (hud == null)
                        {
                            if (XpHandoff.ReleaseWithoutWindow("hud destroyed", now))
                                HandBackXpWindow(hud);
                            return false;
                        }

                        HoldRoundEndHudChrome(hud, 0.25f);
                        if (!XpHandoff.Tick(IsXpPopupVisible(hud), now))
                        {
                            if (!IsEndgameStatsClipPlaying(hud, out string clipEndedReason))
                            {
                                if (XpHandoff.ReleaseWithoutWindow("level box never became visible; " + clipEndedReason, now))
                                    HandBackXpWindow(hud);
                                return false;
                            }

                            return true;
                        }

                        _delayDaysLeftUntilRealtime = Mathf.Max(
                            _delayDaysLeftUntilRealtime,
                            now + PostXpDaysLeftBufferSeconds);
                    }

                    // The hand-off frame (or a hold that ended some other way) moves on to the
                    // window in this same frame.
                    phase = XpHandoffPhase.Window;
                }

                if (run != _xpHandoffRun || !XpHandoff.OwnsScreen || XpHandoff.HoldsPresentation)
                    return false;

                string windowEndedReason = null;
                if (hud == null)
                    windowEndedReason = "hud destroyed";
                else if (!IsEndgameStatsClipPlaying(hud, out string windowClipEndedReason))
                    windowEndedReason = windowClipEndedReason;

                if (windowEndedReason != null)
                {
                    if (XpHandoff.FinishWindow(windowEndedReason, Time.realtimeSinceStartup))
                        HandBackXpWindow(hud);
                    return false;
                }

                HoldRoundEndHudChrome(hud, 0.25f);
                return true;
            }
            catch (Exception ex)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.ReportDiag] XP handoff driver threw {ex.GetType().Name}: {ex.Message}; releasing the XP window.");
                float now = Time.realtimeSinceStartup;
                bool released = false;
                if (XpHandoff.HoldsPresentation && !XpHandoff.ReportOpen)
                    released = XpHandoff.ReleaseWithoutWindow("handoff driver threw " + ex.GetType().Name, now);
                else if (XpHandoff.OwnsScreen && !XpHandoff.HoldsPresentation)
                    released = XpHandoff.FinishWindow("handoff driver threw " + ex.GetType().Name, now);
                if (released)
                    HandBackXpWindow(hud);
                return false;
            }
        }

        /// <summary>
        /// The one thing Contracted does to the vanilla level box after the report: hand
        /// back the level HUD the report suppressed, make sure the LevelUp hierarchy is active,
        /// and let the endgame clip carry the box in. False, naming the fact, when the clip can
        /// no longer show it - the single place that rule lives. The vanilla fines panel is
        /// deferred under the report (<see cref="ReportXpHandoff.TryDeferPenalty"/>), so the
        /// clip is normally still in its stats state here.
        /// </summary>
        private static bool ReShowLevelUpBox(HUDManager hud, out string cannotShowReason)
        {
            if (hud == null)
            {
                cannotShowReason = "hud destroyed before the level box re-show";
                return false;
            }

            RestoreXpHudElementsBeforeReplay(hud);
            SetLevelUpHierarchyActive(hud);
            return AttachToEndgameStatsClip(hud, out cannotShowReason);
        }

        /// <summary>
        /// What the screen gets back once the XP window is over: the days-left buffer
        /// that covers the frame the fines panel takes to start, a short chrome tail, the
        /// control tips and the endgame stats animator's speed. Every caller has already fired any
        /// deferred fines panel, whose trigger the animator takes on its next update, at the
        /// speed given back here.
        /// </summary>
        private static void HandBackXpWindow(HUDManager hud)
        {
            _holdChromeForQueuedDaysLeft = ReleaseEndgameStatsSpeed("XP window handed back");
            _delayDaysLeftUntilRealtime = Mathf.Max(
                _delayDaysLeftUntilRealtime,
                Time.realtimeSinceStartup + PostXpDaysLeftBufferSeconds);
            HoldRoundEndHudChrome(hud, XpWindowCloseChromeHoldSeconds);
            RestoreControlTipLinesAfterReportClose(hud);
            // The XP box hands over; a theme drawing it comes to rest.
            RoundEndTheme.EndXp();
        }

        /// <summary>
        /// Gives the endgame stats animator back the speed the report found on it; true when a hold
        /// was released. A hold whose speed another writer changed since, or whose animator is gone,
        /// is dropped with nothing written.
        /// </summary>
        internal static bool ReleaseEndgameStatsSpeed(string reason)
        {
            if (!EndgameStatsSpeed.Release(out bool gaveBack))
                return false;

            ContractsBootstrap.Log?.LogDebug(
                $"[MoonContracts] Endgame stats animator released ({reason}): " +
                (gaveBack ? "speed given back." : "left as found (another writer or animator gone)."));
            return true;
        }

        // The level box can still appear, or is still on screen, only while the endgame
        // animator plays its stats clip. EndgameStats holds its last frame once the clip ends,
        // with the box faded out by the clip itself.
        private static bool IsEndgameStatsClipPlaying(HUDManager hud, out string endedReason)
        {
            Animator animator = hud != null ? hud.endgameStatsAnimator : null;
            if (animator == null || !animator.isActiveAndEnabled)
            {
                endedReason = "endgame animator missing or inactive";
                return false;
            }

            AnimatorStateInfo state = animator.GetCurrentAnimatorStateInfo(0);
            if (!IsEndgameStatsState(state))
            {
                endedReason = $"endgame animator left the stats state: stateHash={state.fullPathHash}, normalized={state.normalizedTime:0.00}";
                return false;
            }

            if (state.normalizedTime >= 1f)
            {
                endedReason = $"endgame stats clip finished: stateHash={state.fullPathHash}, normalized={state.normalizedTime:0.00}";
                return false;
            }

            endedReason = null;
            return true;
        }

        // The fines panel is the endgame animator's FinesUI state, which plays once.
        private static bool IsFinesPanelPlaying(HUDManager hud)
        {
            Animator animator = hud != null ? hud.endgameStatsAnimator : null;
            if (animator == null || !animator.isActiveAndEnabled)
                return false;

            AnimatorStateInfo state = animator.GetCurrentAnimatorStateInfo(0);
            return state.shortNameHash == Animator.StringToHash(VanillaEndgameFinesStateName)
                && state.normalizedTime < 1f;
        }

        /// <summary>
        /// Drops every held reference from the round-end lookups. Called wherever the
        /// presentation ends, so the next round never reads a level-up box that belonged to
        /// the last one - a destroyed object would resolve to null on its own, but one that
        /// merely got re-used would not.
        /// </summary>
        private static void ResetRoundEndLookupCaches()
        {
            _cachedLevelUpBox = null;
            CachedUpgradeTokenStrips.Clear();
            _levelUpBoxLookupRetryAtRealtime = 0f;
            _upgradeTokenStripLookupRetryAtRealtime = 0f;
        }

        /// <summary>
        /// The round-end HUD chrome hold around the replayed days-left popup. <paramref name="holdChrome"/>
        /// comes from <see cref="DaysLeftPopupReplayGate.Step"/>: true only when no takeover or reward screen
        /// was seen and nothing held the popup after the report cleared (no monitor lease, no wait for
        /// ship-ready). After such a hold the HUD is normally back on, so hiding it again would blink; a
        /// battery warning that ends inside the report keeps the hold.
        /// </summary>
        internal static void HoldDaysLeftPopupSequence(HUDManager hud, bool holdChrome)
        {
            if (holdChrome)
                HoldRoundEndHudChrome(hud, DaysLeftPopupHudChromeHoldSeconds);

            RestoreControlTipLinesAfterReportClose(hud);
        }

        /// <summary>
        /// One frame of a days-left popup queued after a slowed report. While the report's own gates
        /// still delay it (the XP window, its post-window buffer, or a fines panel the hand-off
        /// deferred and fired), the HUD chrome stays hidden, so it does not come back between the XP
        /// window and the popup. Nothing after a report at the stock speed.
        /// </summary>
        internal static void HoldChromeWhileDaysLeftQueued(HUDManager hud)
        {
            if (_holdChromeForQueuedDaysLeft
                && (ShouldDelayDaysLeftPopup() || (XpHandoff.FiredDeferredPenalty && IsFinesPanelPlaying(hud))))
            {
                HoldRoundEndHudChrome(hud, 0.25f);
            }
        }

        /// <summary>The queued days-left popup replayed or was dropped; its chrome hold ends.</summary>
        internal static void EndChromeHoldForQueuedDaysLeft() => _holdChromeForQueuedDaysLeft = false;

        /// <summary>
        /// Attaches the level box to the endgame clip already playing; the report never pauses or seeks the clip, so
        /// the clip carries the box in at its own entrance. False, naming the animator fact, when the clip is not in
        /// its stats state or has already played out.
        /// </summary>
        private static bool AttachToEndgameStatsClip(HUDManager hud, out string cannotAttachReason)
        {
            Animator animator = hud.endgameStatsAnimator;
            if (animator == null || !animator.isActiveAndEnabled)
            {
                cannotAttachReason = "endgame animator missing or inactive at report close";
                return false;
            }

            AnimatorStateInfo currentState = animator.GetCurrentAnimatorStateInfo(0);
            if (!IsEndgameStatsState(currentState) || currentState.normalizedTime >= 1f)
            {
                cannotAttachReason =
                    "endgame animator not playing the stats clip at report close: " +
                    $"stateHash={currentState.fullPathHash}, normalized={currentState.normalizedTime:0.00}";
                return false;
            }

            ContractsBootstrap.Log?.LogDebug(
                "[MoonContracts.ReportDiag] XP handoff re-showed the level box on the running endgame clip: " +
                $"stateHash={currentState.fullPathHash}, stateLength={currentState.length:0.00}s, " +
                $"attachedAt={Mathf.Clamp01(currentState.normalizedTime):0.00}.");
            cannotAttachReason = null;
            return true;
        }

        private static bool IsXpMeterAnimating(HUDManager hud)
        {
            return (hud?.LevellingAudio != null && hud.LevellingAudio.isPlaying)
                || IsUpgradeTokenStripVisible();
        }

        private static bool IsXpPopupVisible(HUDManager hud)
        {
            RectTransform levelUpBox = FindVisibleVanillaLevelUpBox(hud);
            if (levelUpBox == null || levelUpBox.gameObject == null || !levelUpBox.gameObject.activeInHierarchy)
                return false;

            Canvas canvas = levelUpBox.GetComponentInParent<Canvas>();
            if (canvas == null || !canvas.isActiveAndEnabled || !IsXpCanvasGroupPathVisible(levelUpBox))
                return false;

            Graphic[] graphics = levelUpBox.GetComponentsInChildren<Graphic>(false);
            bool hasVisibleGraphic = false;
            for (int i = 0; i < graphics.Length; i++)
            {
                Graphic graphic = graphics[i];
                if (graphic != null
                    && graphic.enabled
                    && graphic.gameObject.activeInHierarchy
                    && graphic.color.a > 0.03f)
                {
                    hasVisibleGraphic = true;
                    break;
                }
            }

            return hasVisibleGraphic && IsXpRectOnScreen(levelUpBox, canvas);
        }

        private static bool IsXpCanvasGroupPathVisible(Transform transform)
        {
            float effectiveAlpha = 1f;
            for (Transform current = transform; current != null; current = current.parent)
            {
                CanvasGroup[] groups = current.GetComponents<CanvasGroup>();
                bool ignoreParents = false;
                for (int i = 0; i < groups.Length; i++)
                {
                    CanvasGroup group = groups[i];
                    if (group == null || !group.isActiveAndEnabled)
                        continue;

                    effectiveAlpha *= group.alpha;
                    if (effectiveAlpha <= 0.03f)
                        return false;
                    ignoreParents |= group.ignoreParentGroups;
                }

                if (ignoreParents)
                    break;
            }

            return true;
        }

        private static bool IsXpRectOnScreen(RectTransform rect, Canvas canvas)
        {
            Rect screenRect = CanvasScreenRect(canvas);
            if (screenRect.width <= 0f || screenRect.height <= 0f)
                return true;

            Camera camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay
                ? null
                : canvas.worldCamera;
            rect.GetWorldCorners(XpPopupWorldCorners);

            float minX = float.PositiveInfinity;
            float minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity;
            float maxY = float.NegativeInfinity;
            for (int i = 0; i < XpPopupWorldCorners.Length; i++)
            {
                Vector2 point = RectTransformUtility.WorldToScreenPoint(camera, XpPopupWorldCorners[i]);
                minX = Mathf.Min(minX, point.x);
                minY = Mathf.Min(minY, point.y);
                maxX = Mathf.Max(maxX, point.x);
                maxY = Mathf.Max(maxY, point.y);
            }

            return maxX >= screenRect.xMin
                && minX <= screenRect.xMax
                && maxY >= screenRect.yMin
                && minY <= screenRect.yMax;
        }

        private static RectTransform FindVisibleVanillaLevelUpBox(HUDManager hud)
        {
            // IsXpPopupVisible calls this every frame of the XP window, and a GameObject.Find
            // backed by a walk of every loaded GameObject would be too costly per frame.
            // The box is a fixed part of the endgame canvas, so one resolve holds for the
            // life of the scene.
            if (_cachedLevelUpBox != null)
                return _cachedLevelUpBox;

            float now = Time.realtimeSinceStartup;
            if (now < _levelUpBoxLookupRetryAtRealtime)
                return null;

            _levelUpBoxLookupRetryAtRealtime = now + RoundEndLookupRetrySeconds;

            GameObject levelUpBox = GameObject.Find("/Systems/UI/Canvas/EndgameStats/LevelUp/LevelUpBox");
            if (levelUpBox != null && levelUpBox.TryGetComponent(out RectTransform directRect))
            {
                _cachedLevelUpBox = directRect;
                return directRect;
            }

            GameObject[] all = Resources.FindObjectsOfTypeAll<GameObject>();
            for (int i = 0; i < all.Length; i++)
            {
                GameObject obj = all[i];
                if (obj == null || obj.name != "LevelUpBox")
                    continue;

                if (obj.TryGetComponent(out RectTransform rect))
                {
                    _cachedLevelUpBox = rect;
                    return rect;
                }
            }

            return null;
        }

        private static RectTransform FindVanillaLevelUpBox(HUDManager hud)
        {
            RectTransform levelUpBox = FindVisibleVanillaLevelUpBox(hud);
            if (levelUpBox != null)
                return levelUpBox;

            RectTransform fieldRoot = FindCommonRankPanelRoot(hud);
            if (fieldRoot != null)
                return fieldRoot;

            return null;
        }

        private static RectTransform FindCommonRankPanelRoot(HUDManager hud)
        {
            if (hud == null || hud.playerLevelMeter == null)
                return null;

            RectTransform meter = hud.playerLevelMeter.rectTransform;
            for (Transform current = meter; current != null; current = current.parent)
            {
                if (!(current is RectTransform rect))
                    continue;

                if (ContainsTransform(rect, hud.playerLevelMeter)
                    && ContainsTransform(rect, hud.playerLevelText)
                    && ContainsTransform(rect, hud.playerLevelXPCounter))
                {
                    return rect;
                }
            }

            return null;
        }

        private static bool ContainsTransform(Transform root, Component child)
        {
            if (root == null || child == null)
                return false;

            Transform childTransform = child.transform;
            return childTransform == root || childTransform.IsChildOf(root);
        }

        private static bool IsUpgradeTokenStripVisible()
        {
            // A15-F4: skip scanning entirely when Y4NGZUpgrades is absent, trust already-cached
            // live strip references (inactive != missing), and scan only the HUD hierarchy instead
            // of global Resources.FindObjectsOfTypeAll<RectTransform>().
            if (!BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("com.y4ngz.upgrades"))
                return false;

            for (int i = CachedUpgradeTokenStrips.Count - 1; i >= 0; i--)
            {
                RectTransform cached = CachedUpgradeTokenStrips[i];
                if (cached == null || cached.gameObject == null)
                {
                    CachedUpgradeTokenStrips.RemoveAt(i);
                    continue;
                }

                if (cached.gameObject.activeInHierarchy)
                    return true;
            }

            if (CachedUpgradeTokenStrips.Count > 0)
                return false;

            float now = Time.realtimeSinceStartup;
            if (now < _upgradeTokenStripLookupRetryAtRealtime)
                return false;

            _upgradeTokenStripLookupRetryAtRealtime = now + RoundEndLookupRetrySeconds;
            Transform hudRoot = HUDManager.Instance?.HUDContainer?.transform
                ?? HUDManager.Instance?.endgameStatsAnimator?.transform;
            if (hudRoot == null)
                return false;

            bool visible = false;
            RectTransform[] rects = hudRoot.GetComponentsInChildren<RectTransform>(includeInactive: true);
            for (int i = 0; i < rects.Length; i++)
            {
                RectTransform rect = rects[i];
                if (rect == null || rect.gameObject == null || !IsUpgradeTokenStripName(rect.name))
                    continue;

                CachedUpgradeTokenStrips.Add(rect);
                visible |= rect.gameObject.activeInHierarchy;
            }

            return visible;
        }

        private static bool IsUpgradeTokenStripName(string name)
        {
            return string.Equals(name, "Y4NGZ_TokensGrantedExtension", StringComparison.Ordinal)
                || string.Equals(name, "Y4NGZ_MarksGrantedStrip", StringComparison.Ordinal)
                || string.Equals(name, "Y4NGZ_MarksGrantedExtension", StringComparison.Ordinal);
        }

        private static void SuppressControlTipLinesForReport(HUDManager hud, bool suppress)
        {
            if (!suppress)
            {
                RestoreSuppressedControlTipLines();
                return;
            }

            EnsureRoundEndHudChromeSuppressed(hud);
        }

        internal static void HoldRoundEndHudChrome(HUDManager hud, float seconds)
        {
            _suppressRoundEndHudChromeUntilRealtime = Mathf.Max(
                _suppressRoundEndHudChromeUntilRealtime,
                Time.realtimeSinceStartup + Mathf.Max(0f, seconds));
            EnsureRoundEndHudChromeSuppressed(hud);
        }

        private static bool ShouldSuppressRoundEndHudChrome()
        {
            return XpHandoff.OwnsScreen
                || Time.realtimeSinceStartup < _suppressRoundEndHudChromeUntilRealtime;
        }

        private static void EnsureRoundEndHudChromeSuppressed(HUDManager hud)
        {
            SuppressRoundEndHudChromeObjects(hud);

            // The handle alone is not proof of life. A keep-alive destroyed mid-flight (a scene
            // transition on the HUDManager fallback host) leaves _tooltipRestoreCoroutine non-null,
            // and this would early-return forever with the chrome never coming back. The running
            // flag is cleared by the coroutine's own finally, including when it is
            // disposed by a StopCoroutine or a destroyed host.
            if (_tooltipRestoreRunning)
                return;

            _tooltipRestoreCoroutine = null;
            StartRoundEndHudChromeKeepAlive(hud);
        }

        /// <summary>
        /// Runs the keep-alive on the plugin's own DontDestroyOnLoad host so the
        /// scene transition that ends the round cannot kill it. HUDManager is only
        /// a fallback for the (impossible in practice) case of the host being gone.
        /// </summary>
        private static void StartRoundEndHudChromeKeepAlive(HUDManager hud)
        {
            MonoBehaviour host = Plugin.CoroutineHost;
            if (host == null)
                host = hud;
            if (host == null)
                return;

            _tooltipRestoreRunning = true;
            _tooltipRestoreCoroutine = host.StartCoroutine(MaintainSuppressedRoundEndHudChrome());
        }

        private static IEnumerator MaintainSuppressedRoundEndHudChrome()
        {
            try
            {
                // HUDManager is re-read every frame rather than captured: the
                // coroutine now outlives any single instance of it.
                float hudMissingSince = -1f;
                while (ShouldSuppressRoundEndHudChrome())
                {
                    HUDManager hud = HUDManager.Instance;
                    if (hud == null)
                    {
                        if (hudMissingSince < 0f)
                            hudMissingSince = Time.realtimeSinceStartup;
                        else if (Time.realtimeSinceStartup - hudMissingSince > HudMissingKeepAliveGiveUpSeconds)
                        {
                            ContractsBootstrap.Log?.LogWarning(
                                "[MoonContracts.ReportDiag] Round-end HUD keep-alive gave up: no HUDManager for " +
                                $"{HudMissingKeepAliveGiveUpSeconds:0.#}s; force-restoring suppressed chrome.");
                            // Drop our own handle before the force-restore: it
                            // stops the keep-alive, and that would be this very
                            // coroutine stopping itself mid-iteration.
                            _tooltipRestoreCoroutine = null;
                            ForceRestoreRoundEndHudSuppression("keep-alive lost HUDManager");
                            yield break;
                        }

                        yield return null;
                        continue;
                    }

                    hudMissingSince = -1f;
                    SuppressRoundEndHudChromeObjects(hud);
                    yield return null;
                }

                yield return new WaitForSecondsRealtime(0.15f);
                if (!ShouldSuppressRoundEndHudChrome())
                    RestoreSuppressedControlTipLines();
            }
            finally
            {
                _tooltipRestoreCoroutine = null;
                _tooltipRestoreRunning = false;
            }
        }

        /// <summary>
        /// Unwind everything the round-end presentation holds, whatever state it
        /// believes it is in. Reached when an outcome is discarded unrendered or a
        /// new round starts: those are exactly the paths where no sequence
        /// is left alive to release its own claims, and a pinned
        /// <see cref="IsRoundEndPresentationActive"/> would hide the gameplay HUD
        /// for the rest of the session.
        /// </summary>
        internal static void ForceRestoreRoundEndHudSuppression(string reason)
        {
            // The report's speed and the days-left chrome hold go back even when nothing else is held.
            ReleaseEndgameStatsSpeed(reason);
            _holdChromeForQueuedDaysLeft = false;
            int canvasGroups = ReportHudHold.GroupCount;
            int tooltips = ReportHudHold.ObjectCount;
            bool hadFlags = XpHandoff.OwnsScreen
                || Time.realtimeSinceStartup < _suppressRoundEndHudChromeUntilRealtime;

            // A fade-in the report started outlives its claims, so it alone is reason enough.
            if (canvasGroups == 0 && tooltips == 0 && !hadFlags && !ReportHudHold.HasFadesIn
                && _tooltipRestoreCoroutine == null && !_tooltipRestoreRunning)
                return;

            bool reportOpen = XpHandoff.ReportOpen;
            bool xpHold = XpHandoff.HoldsPresentation;
            bool xpWindow = XpHandoff.OwnsScreen;

            // Clear the gates first: the keep-alive loops on them, so it must be
            // able to see the release before it is asked to stop.
            XpHandoff.Reset(reason);
            _suppressRoundEndHudChromeUntilRealtime = 0f;

            if (_tooltipRestoreCoroutine != null)
            {
                MonoBehaviour host = Plugin.CoroutineHost;
                try
                {
                    host?.StopCoroutine(_tooltipRestoreCoroutine);
                }
                catch (Exception ex)
                {
                    // Swallowed on purpose - this is the failsafe, and a host
                    // that cannot stop its own coroutine must not stop the HUD being handed
                    // back. Named once at Debug so it is at least provable from a log.
                    if (!_keepAliveStopFailureLogged)
                    {
                        _keepAliveStopFailureLogged = true;
                        ContractsBootstrap.Log?.LogDebug(
                            "[MoonContracts.ReportDiag] Round-end keep-alive stop threw " +
                            $"{ex.GetType().Name}; continuing the force-restore.");
                    }
                }

                _tooltipRestoreCoroutine = null;
            }

            _tooltipRestoreRunning = false;

            // Instant on purpose. A round reset must leave no report holder and no fade of
            // the report's running, out or in, so the HUD is back this frame.
            int fadesLanded = ReportHudHold.ForceRestore();
            ResetRoundEndLookupCaches();

            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.ReportDiag] Force-restored round-end HUD suppression ({reason}): " +
                $"canvasGroups={canvasGroups}, tooltipObjects={tooltips}, fadesLanded={fadesLanded}, " +
                $"reportOpen={reportOpen}, xpHold={xpHold}, xpWindow={xpWindow}, " +
                $"registryRemaining: groups={HudSuppressionRegistry.SuppressedGroupCount}, " +
                $"objects={HudSuppressionRegistry.SuppressedObjectCount}.");
        }

        internal static void ResetSessionState(string reason)
        {
            ForceRestoreRoundEndHudSuppression(reason);
            _delayDaysLeftUntilRealtime = 0f;
            _suppressRoundEndHudChromeUntilRealtime = 0f;
            _holdChromeForQueuedDaysLeft = false;
            _foreignPlayerNotes = null;
            _foreignPlayerNotesHud = null;
            _companyNoteBlocks = null;
            ClearRoundEndNotes();
            HiddenVanillaBottomRowObjects.Clear();
            HiddenStockRowObjects.Clear();
            ReassertedVanillaBottomRowObjects.Clear();
            _activeReportRow = null;
            _activeReportTitle = null;
            _vanillaPanelGraphic = null;
            _trimmedOutlineSheet = null;
            _trimmedOutlineSheetOriginalSprite = null;
            _trimmedOutlineSheetSprite = null;
            ResetRoundEndLookupCaches();
        }

        private static void SuppressRoundEndHudChromeObjects(HUDManager hud)
        {
            // The player may keep the HUD on screen for the report. Off, nothing is
            // claimed, and a key turned off mid-report hands back what the report already holds.
            if (!ReportHudHold.SetEnabled(
                    ContractReportHudSetting.HidesHud,
                    HudTransitionFade.Seconds))
                return;

            TextMeshProUGUI[] lines = hud != null ? hud.controlTipLines : null;
            if (lines != null)
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i] == null || lines[i].gameObject == null)
                        continue;

                    TrySuppressControlTipObject(lines[i].gameObject);
                }
            }

            if (hud == null)
                return;

            SuppressHudElement(hud.Inventory);
            SuppressHudElement(hud.Chat);
            if (ShouldSuppressPlayerInfoDuringRoundEndHudChrome())
                SuppressHudElement(hud.PlayerInfo);
            SuppressHudElement(hud.Tooltips);
            SuppressHudElement(hud.InstabilityCounter);
            SuppressHudElement(hud.Clock);
            SuppressHudElement(hud.Compass);
            SuppressCanvasGroup(hud.selfRedCanvasGroup);
            SuppressCanvasGroup(hud.holdInteractionCanvasGroup);

            if (hud.buildModeControlTip != null)
                TrySuppressControlTipObject(hud.buildModeControlTip.gameObject);

            if (hud.itemOnlySlotIconFrame != null)
                TrySuppressControlTipObject(hud.itemOnlySlotIconFrame.gameObject);

            if (hud.itemSlotIconFrames != null)
            {
                for (int i = 0; i < hud.itemSlotIconFrames.Length; i++)
                {
                    if (hud.itemSlotIconFrames[i] != null)
                        TrySuppressControlTipObject(hud.itemSlotIconFrames[i].gameObject);
                }
            }

            if (hud.itemSlotIcons != null)
            {
                for (int i = 0; i < hud.itemSlotIcons.Length; i++)
                {
                    if (hud.itemSlotIcons[i] != null)
                        TrySuppressControlTipObject(hud.itemSlotIcons[i].gameObject);
                }
            }
        }

        private static void SuppressHudElement(HUDElement element)
        {
            if (element == null || element.canvasGroup == null)
                return;

            SuppressCanvasGroup(element.canvasGroup, element);
        }

        // Hidden while the report is open and outside the XP window; never inside it,
        // where the re-shown level box needs the level HUD the report had suppressed.
        private static bool ShouldSuppressPlayerInfoDuringRoundEndHudChrome()
        {
            return XpHandoff.ReportOpen
                || (!XpHandoff.OwnsScreen && Time.realtimeSinceStartup < _suppressRoundEndHudChromeUntilRealtime);
        }

        private static void RestoreXpHudElementsBeforeReplay(HUDManager hud)
        {
            if (hud == null)
                return;

            RestoreSuppressedHudElement(hud.PlayerInfo);
            RestoreSuppressedCanvasGroup(hud.playerLevelMeter != null ? hud.playerLevelMeter.GetComponentInParent<CanvasGroup>(true) : null);
            RestoreSuppressedCanvasGroup(hud.playerLevelText != null ? hud.playerLevelText.GetComponentInParent<CanvasGroup>(true) : null);
            RestoreSuppressedCanvasGroup(hud.playerLevelXPCounter != null ? hud.playerLevelXPCounter.GetComponentInParent<CanvasGroup>(true) : null);

            RectTransform levelUpBox = FindVanillaLevelUpBox(hud);
            if (levelUpBox != null && levelUpBox.gameObject != null)
                levelUpBox.gameObject.SetActive(true);
        }

        private static void SetLevelUpHierarchyActive(HUDManager hud)
        {
            RectTransform levelUpBox = FindVanillaLevelUpBox(hud);
            if (levelUpBox == null)
                return;

            Transform current = levelUpBox;
            for (int depth = 0; current != null && depth < 3; depth++, current = current.parent)
            {
                if (current.gameObject != null && !current.gameObject.activeSelf)
                    current.gameObject.SetActive(true);

                if (string.Equals(current.gameObject.name, "LevelUp", StringComparison.Ordinal))
                    break;
            }
        }

        private static void RestoreSuppressedHudElement(HUDElement element)
        {
            if (element == null || element.canvasGroup == null)
                return;

            RestoreSuppressedCanvasGroup(element.canvasGroup);
        }

        private static void SuppressCanvasGroup(CanvasGroup canvasGroup, HUDElement element = null)
        {
            // Fades out with the shared HUD transition; the hold keeps its write-on-change.
            ReportHudHold.ClaimGroup(canvasGroup, element, HudTransitionFade.Seconds);
        }

        // The XP replay's release fades in too. The only report claim it hands back is the
        // PlayerInfo element's group (the level box's parent groups are not among the report's claims,
        // so releasing them does nothing), and the XP entrance writes the endgame clip, the meter fill
        // and the level texts, never that group's alpha; HUDManager's lerp follows the fade's target.
        private static void RestoreSuppressedCanvasGroup(CanvasGroup canvasGroup)
        {
            ReportHudHold.ReleaseGroup(canvasGroup, HudTransitionFade.Seconds);
        }

        private static void TrySuppressControlTipObject(GameObject obj)
        {
            ReportHudHold.ClaimObject(obj);
        }

        private static void RestoreControlTipLinesAfterReportClose(HUDManager hud)
        {
            if (hud == null)
            {
                RestoreSuppressedControlTipLines();
                return;
            }

            if (_tooltipRestoreRunning)
                return;

            _tooltipRestoreCoroutine = null;
            StartRoundEndHudChromeKeepAlive(hud);
        }

        private static void RestoreSuppressedControlTipLines()
        {
            ReportHudHold.ReleaseAll(HudTransitionFade.Seconds);
        }

        private static void SetCellActive(ReportCellVisual visual, bool active)
        {
            if (visual == null)
                return;

            ApplyBorderColor(visual, active ? ActiveColor : NeutralColor);
            if (visual.Fill != null)
                visual.Fill.color = active
                    ? new Color(ActiveColor.r, ActiveColor.g, ActiveColor.b, 0.04f)
                    : PanelColor;
            if (visual.Sweep != null)
                visual.Sweep.gameObject.SetActive(false);
        }

        private static void SetCellVisible(ReportCellVisual visual, bool visible)
        {
            if (visual == null)
                return;

            if (visual.Rect != null)
                visual.Rect.gameObject.SetActive(visible);
            if (visual.TextRoot != null)
                visual.TextRoot.SetActive(visible);
            if (visual.DirectionArrow != null)
                visual.DirectionArrow.SetActive(false);
            if (visible)
                ApplyCellAlpha(visual, 0f);
        }

        private static void ApplyCellAlpha(ReportCellVisual visual, float alpha)
        {
            if (visual == null)
                return;

            alpha = Mathf.Clamp01(alpha);
            if (visual.Fill != null)
            {
                visual.Fill.color = new Color(PanelColor.r, PanelColor.g, PanelColor.b, PanelColor.a * alpha);
            }

            if (visual.Borders != null)
            {
                for (int i = 0; i < visual.Borders.Count; i++)
                {
                    Image border = visual.Borders[i];
                    if (border == null)
                        continue;

                    Color color = border.color;
                    color.a = NeutralColor.a * alpha;
                    border.color = color;
                }
            }

            if (visual.TextRoot != null)
            {
                var texts = visual.TextRoot.GetComponentsInChildren<TextMeshProUGUI>(true);
                for (int i = 0; i < texts.Length; i++)
                {
                    if (texts[i] == null)
                        continue;

                    Color color = texts[i].color;
                    color.a = NeutralColor.a * alpha;
                    texts[i].color = color;
                }
            }
        }

        private static void SetActiveScanlineProgress(ReportCellVisual visual, float progress, int direction = 1)
        {
            if (visual?.Sweep == null)
                return;

            visual.Sweep.gameObject.SetActive(direction != 0);
            if (visual.Sweep.rectTransform != null)
            {
                float y = PerformanceReportMotion.SweepPosition(progress, direction);
                visual.Sweep.rectTransform.anchorMin = new Vector2(0.08f, y);
                visual.Sweep.rectTransform.anchorMax = new Vector2(0.92f, y);
                visual.Sweep.rectTransform.offsetMin = new Vector2(0f, -0.35f);
                visual.Sweep.rectTransform.offsetMax = new Vector2(0f, 0.35f);
            }
        }

        private static void ApplyBorderColor(ReportCellVisual visual, Color color)
        {
            if (visual?.Borders == null)
                return;

            for (int i = 0; i < visual.Borders.Count; i++)
            {
                if (visual.Borders[i] != null)
                    visual.Borders[i].color = color;
            }
        }

        private static TextMeshProUGUI FindTitleText(HUDManager hud)
        {
            if (hud == null)
                return null;

            return FindPerformanceReportTitleText(hud);
        }

        private static TextMeshProUGUI FindPerformanceReportTitleText(HUDManager hud)
        {
            var visited = new HashSet<int>();
            foreach (Transform root in EnumerateReportSearchRoots(hud))
            {
                if (root == null || !visited.Add(root.GetInstanceID()))
                    continue;

                var texts = root.GetComponentsInChildren<TextMeshProUGUI>(true);
                var title = texts.FirstOrDefault(IsPerformanceReportTitleCandidate);
                if (title != null)
                    return title;
            }

            return null;
        }

        // The glyphs a figure may need beyond letters and digits. The vanilla report
        // font does not carry all of them - "+$240" rendered as a fallback-font plus and a
        // missing-glyph box - so the fallback template (the row draws in the 3270 face when it
        // is found) is the first vanilla report text whose own font (no fallbacks) has every
        // one. The last chosen font is kept only to log a change of template once.
        private const string ReportFigureGlyphs = "$+-%/";
        private static TMP_FontAsset _reportGlyphFont;

        private static TextMeshProUGUI FindBoxTextTemplate(HUDManager hud, TextMeshProUGUI fallback)
        {
            var candidates = new List<TextMeshProUGUI>();
            var playerNames = hud?.statsUIElements?.playerNamesText;
            if (playerNames != null)
            {
                for (int i = 0; i < playerNames.Length; i++)
                {
                    if (playerNames[i] != null)
                        candidates.Add(playerNames[i]);
                }
            }

            if (hud?.statsUIElements?.quotaNumerator != null)
                candidates.Add(hud.statsUIElements.quotaNumerator);
            if (hud?.statsUIElements?.gradeLetter != null)
                candidates.Add(hud.statsUIElements.gradeLetter);
            if (fallback != null)
                candidates.Add(fallback);
            if (candidates.Count == 0)
                return null;

            TextMeshProUGUI chosen = candidates[0];
            for (int i = 0; i < candidates.Count; i++)
            {
                if (FontHasGlyphs(candidates[i].font, ReportFigureGlyphs))
                {
                    chosen = candidates[i];
                    break;
                }
            }

            if (_reportGlyphFont != chosen.font)
            {
                _reportGlyphFont = chosen.font;
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] Report text template: " +
                    $"'{DescribeTransform(chosen.transform)}' font='{(chosen.font != null ? chosen.font.name : "<none>")}', " +
                    $"missing figure glyphs='{MissingGlyphs(chosen.font, ReportFigureGlyphs)}'.");
            }

            return chosen;
        }

        private static bool FontHasGlyphs(TMP_FontAsset font, string glyphs)
        {
            return font != null && MissingGlyphs(font, glyphs).Length == 0;
        }

        private static string MissingGlyphs(TMP_FontAsset font, string glyphs)
        {
            if (font == null)
                return glyphs;

            var missing = new StringBuilder();
            for (int i = 0; i < glyphs.Length; i++)
            {
                if (!font.HasCharacter(glyphs[i], false, false))
                    missing.Append(glyphs[i]);
            }

            return missing.ToString();
        }

        private static RectTransform FindCanvasRoot(HUDManager hud, TextMeshProUGUI titleText)
        {
            Canvas canvas = FindCanvas(titleText)
                ?? FindCanvas(hud?.statsUIElements?.quotaNumerator)
                ?? FindCanvas(hud?.endgameStatsAnimator);
            if (canvas != null && canvas.transform is RectTransform canvasRect)
                return canvasRect;

            if (hud?.endgameStatsAnimator != null && hud.endgameStatsAnimator.transform is RectTransform animatorRect)
                return animatorRect;

            var reportRoot = FindReportRoot(hud, titleText);
            if (reportRoot != null)
                return reportRoot;

            return titleText != null ? titleText.rectTransform : null;
        }

        private static RectTransform FindReportContentRoot(HUDManager hud, TextMeshProUGUI titleText)
        {
            var reportRoot = FindReportRoot(hud, titleText);
            if (reportRoot != null && !IsCanvasRoot(reportRoot))
                return reportRoot;

            if (titleText?.transform?.parent is RectTransform titleParent && !IsCanvasRoot(titleParent))
                return titleParent;

            if (hud?.endgameStatsAnimator != null && hud.endgameStatsAnimator.transform is RectTransform animatorRoot)
                return animatorRoot;

            return reportRoot;
        }

        private static bool IsCanvasRoot(RectTransform rect)
        {
            return rect != null && rect.GetComponent<Canvas>() != null;
        }

        private static Canvas FindCanvas(Component component)
        {
            return component != null ? component.GetComponentInParent<Canvas>(true) : null;
        }

        private static IEnumerable<Transform> EnumerateReportSearchRoots(HUDManager hud)
        {
            if (hud == null)
                yield break;

            if (hud.endgameStatsAnimator != null)
                yield return hud.endgameStatsAnimator.transform;

            Canvas statsCanvas = FindCanvas(hud.statsUIElements?.quotaNumerator);
            if (statsCanvas != null)
                yield return statsCanvas.transform;

            Canvas titleCanvas = FindCanvas(hud.EndOfRunStatsText);
            if (titleCanvas != null)
                yield return titleCanvas.transform;

            if (hud.HUDContainer != null)
                yield return hud.HUDContainer.transform;

            yield return hud.transform;
        }

        private static bool IsPerformanceReportTitleCandidate(TextMeshProUGUI text)
        {
            return text != null
                && !string.IsNullOrWhiteSpace(text.text)
                && (text.text.IndexOf("PERFORMANCE REPORT", StringComparison.OrdinalIgnoreCase) >= 0
                    || IsContractTitle(text.text));
        }

        private static RectTransform FindUsefulParentRect(TextMeshProUGUI text, RectTransform canvasRoot)
        {
            if (text == null)
                return null;

            Transform current = text.transform.parent;
            for (int i = 0; current != null && current != canvasRoot && i < 4; i++, current = current.parent)
            {
                var rect = current as RectTransform;
                if (IsUsefulRect(rect))
                    return rect;
            }

            return text.rectTransform;
        }

        private static bool IsUsefulRect(RectTransform rect)
        {
            return rect != null
                && rect.rect.width > 20f
                && rect.rect.height > 10f;
        }

        private static bool TryEncapsulateRect(RectTransform rect, RectTransform canvasRoot, ref LocalRectBounds bounds)
        {
            if (rect == null || canvasRoot == null)
                return false;

            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            for (int i = 0; i < corners.Length; i++)
                bounds.Encapsulate(canvasRoot.InverseTransformPoint(corners[i]));
            return true;
        }

        private static bool TryGetLocalRectBounds(
            RectTransform rect,
            RectTransform canvasRoot,
            out LocalRectBounds bounds)
        {
            bounds = new LocalRectBounds();
            return TryEncapsulateRect(rect, canvasRoot, ref bounds);
        }

        private static RectTransform FindReportRoot(HUDManager hud, TextMeshProUGUI titleText)
        {
            if (hud?.statsUIElements == null)
                return null;

            Transform quota = hud.statsUIElements.quotaNumerator != null
                ? hud.statsUIElements.quotaNumerator.transform
                : null;
            Transform grade = hud.statsUIElements.gradeLetter != null
                ? hud.statsUIElements.gradeLetter.transform
                : null;

            if (titleText != null && quota != null && grade != null)
            {
                for (Transform current = titleText.transform.parent; current != null; current = current.parent)
                {
                    if (quota.IsChildOf(current) && grade.IsChildOf(current))
                        return current as RectTransform;
                }
            }

            if (quota == null || grade == null)
                return titleText != null ? titleText.transform.parent as RectTransform : null;

            for (Transform current = quota; current != null; current = current.parent)
            {
                if (grade.IsChildOf(current))
                    return current as RectTransform;
            }

            return null;
        }

        private static void DestroyChild(RectTransform parent, string childName)
        {
            if (parent == null || string.IsNullOrWhiteSpace(childName))
                return;

            var child = parent.Find(childName);
            if (child != null)
                UnityEngine.Object.Destroy(child.gameObject);
        }

        private static bool IsContractTitle(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string value = text.Trim();
            // The live format is "<CONTRACT> \u00B7 SUCCESSFUL/FAILURE" - subject first,
            // so it is a suffix match. The FULFILLED/VOIDED suffixes and the status-first
            // prefixes before them stay recognized: Restore has to hand back a title written
            // by an older build of this assembly that a save/session carried across.
            return value.EndsWith(" \u00B7 SUCCESSFUL", StringComparison.OrdinalIgnoreCase)
                || value.EndsWith(" \u00B7 FAILURE", StringComparison.OrdinalIgnoreCase)
                || value.EndsWith(" \u00B7 FULFILLED", StringComparison.OrdinalIgnoreCase)
                || value.EndsWith(" \u00B7 VOIDED", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("CONTRACT COMPLETE:", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("CONTRACT FAILED:", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("DIRECTIVE COMPLETE:", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("DIRECTIVE FAILED:", StringComparison.OrdinalIgnoreCase);
        }

        private static string DescribeText(TextMeshProUGUI text)
        {
            if (text == null)
                return "<null>";

            string value = text.text ?? string.Empty;
            value = value.Replace("\r\n", "\\n").Replace('\n', ' ').Replace('\r', ' ');
            if (value.Length > 80)
                value = value.Substring(0, 80) + "...";

            return $"'{value}' at '{DescribeTransform(text.transform)}'";
        }

        // The ledger row and every Y4NGZ_ subtree, a HUD theme's round-end frame included.
        private static bool IsCustomReportTransform(Transform transform)
        {
            return PerformanceReportCustomSubtree.Contains(transform);
        }

        private static string SanitizeLogText(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            value = value.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
            return value.Length > 40 ? value.Substring(0, 40) + "..." : value;
        }

        private static string DescribeTransform(Component component)
        {
            return component != null ? DescribeTransform(component.transform) : "<null>";
        }

        private static string DescribeTransform(Transform transform)
        {
            return transform != null ? GetTransformPath(transform) : "<null>";
        }

        private static string GetTransformPath(Transform transform)
        {
            if (transform == null)
                return "<null>";

            var parts = new List<string>();
            for (Transform current = transform; current != null; current = current.parent)
                parts.Add(current.name);
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private static string FormatBounds(LocalRectBounds bounds)
        {
            if (!bounds.HasAny)
                return "<empty>";

            return $"({bounds.MinX:0.0},{bounds.MinY:0.0})-({bounds.MaxX:0.0},{bounds.MaxY:0.0})";
        }

        private static bool IsReasonableBounds(LocalRectBounds bounds, RectTransform canvasRoot)
        {
            if (!bounds.HasAny || canvasRoot == null)
                return false;

            Rect root = canvasRoot.rect;
            return ReportLayout.IsReasonableSpan(
                bounds.MaxX - bounds.MinX,
                bounds.MaxY - bounds.MinY,
                ReportLayout.MaxReasonableSpan(root.width, root.height));
        }

        private struct LocalRectBounds
        {
            internal bool HasAny;
            internal float MinX;
            internal float MaxX;
            internal float MinY;
            internal float MaxY;
            internal float Width => HasAny ? MaxX - MinX : 0f;
            internal float Height => HasAny ? MaxY - MinY : 0f;

            internal void Encapsulate(Vector3 point)
            {
                if (!HasAny)
                {
                    HasAny = true;
                    MinX = MaxX = point.x;
                    MinY = MaxY = point.y;
                    return;
                }

                MinX = Mathf.Min(MinX, point.x);
                MaxX = Mathf.Max(MaxX, point.x);
                MinY = Mathf.Min(MinY, point.y);
                MaxY = Mathf.Max(MaxY, point.y);
            }

            internal void Encapsulate(LocalRectBounds other)
            {
                if (!other.HasAny)
                    return;

                Encapsulate(new Vector3(other.MinX, other.MinY, 0f));
                Encapsulate(new Vector3(other.MaxX, other.MaxY, 0f));
            }

            internal bool Overlaps(LocalRectBounds other, float padding)
            {
                if (!HasAny || !other.HasAny)
                    return false;

                return MaxX >= other.MinX - padding
                    && MinX <= other.MaxX + padding
                    && MaxY >= other.MinY - padding
                    && MinY <= other.MaxY + padding;
            }
        }

        private readonly struct AnimatedAmount
        {
            internal readonly TextMeshProUGUI Text;
            internal readonly ContractPerformanceReportBox Box;
            internal readonly ReportCellVisual Visual;

            internal AnimatedAmount(
                TextMeshProUGUI text,
                ContractPerformanceReportBox box,
                ReportCellVisual visual)
            {
                Text = text;
                Box = box;
                Visual = visual;
            }
        }

        private sealed class ReportCellVisual
        {
            internal readonly RectTransform Rect;
            internal readonly Image Fill;
            internal readonly List<Image> Borders;
            internal readonly Image Sweep;
            internal readonly GameObject DirectionArrow;
            internal GameObject TextRoot;

            internal ReportCellVisual(RectTransform rect, Image fill, List<Image> borders, Image sweep, GameObject directionArrow = null)
            {
                Rect = rect;
                Fill = fill;
                Borders = borders;
                Sweep = sweep;
                DirectionArrow = directionArrow;
            }
        }

        // The legacy row's cells under the report sequence; Text and Image writes only.
        private sealed class LegacyReportCells : IPerformanceReportCells
        {
            private readonly List<AnimatedAmount> _amounts;
            private readonly TextMeshProUGUI[] _footers;

            internal LegacyReportCells(List<AnimatedAmount> amounts, TextMeshProUGUI[] footers)
            {
                _amounts = amounts;
                _footers = footers;
            }

            public int Count => _amounts != null ? _amounts.Count : 0;

            public ContractPerformanceReportBox Box(int index) => _amounts[index].Box;

            public void Begin()
            {
            }

            public void Prepare(int index, string value)
            {
                AnimatedAmount item = _amounts[index];
                if (item.Text != null && value != null)
                    item.Text.text = value;
            }

            public bool Reveal(int index)
            {
                ReportCellVisual visual = _amounts[index].Visual;
                if (visual == null)
                    return false;

                SetCellVisible(visual, true);
                return true;
            }

            public void Fade(int index, float alpha) => ApplyCellAlpha(_amounts[index].Visual, alpha);

            public void Activate(int index) => SetCellActive(_amounts[index].Visual, true);

            public void SetValue(int index, string value)
            {
                TextMeshProUGUI text = _amounts[index].Text;
                if (text != null)
                    text.text = value;
            }

            public void Scan(int index, float progress, int direction) =>
                SetActiveScanlineProgress(_amounts[index].Visual, progress, direction);

            public void ShowDirection(int index, bool shown)
            {
                AnimatedAmount item = _amounts[index];
                SetFinalQuotaDirectionArrowActive(item.Visual, item.Box, shown);
            }

            public bool Confirm(int index, bool strong) => _amounts[index].Visual != null;

            public void Flash(int index, float pulse, bool strong)
            {
                ReportCellVisual visual = _amounts[index].Visual;
                ApplyBorderColor(visual, Color.Lerp(NeutralColor, ActiveColor, pulse));
                if (visual.Fill != null)
                    visual.Fill.color = new Color(ActiveColor.r, ActiveColor.g, ActiveColor.b, strong ? 0.20f * pulse : 0.12f * pulse);
            }

            public void Deactivate(int index) => SetCellActive(_amounts[index].Visual, false);

            public void ShowFooter() => ShowFooterTexts(_footers);

            public void End()
            {
            }
        }

        // The report cues' pre-amplified copies at [Contract HUD Audio] Report Cue Boost, kept for the
        // process: one per vanilla clip, built at its first boosted cue and reused by every later one.
        private static readonly PerformanceReportCueBoostCache<AudioClip> ReportCueBoosts =
            new PerformanceReportCueBoostCache<AudioClip>(
                BuildBoostedReportCue,
                WarnUnboostableReportCue,
                clip => clip != null,
                copy =>
                {
                    if (copy != null)
                        UnityEngine.Object.Destroy(copy);
                });

        // A copy of clip with its samples boosted (PerformanceReportAudioPolicy.ApplyBoost), or null when its
        // samples cannot be read: GetData reads PCM only from a DecompressOnLoad clip whose data is loaded. Vanilla's
        // four report clips are DecompressOnLoad and preloaded.
        private static AudioClip BuildBoostedReportCue(AudioClip clip, float boost)
        {
            if (clip.loadType != AudioClipLoadType.DecompressOnLoad || clip.loadState != AudioDataLoadState.Loaded)
                return null;

            AudioClip copy = null;
            try
            {
                var data = new float[clip.samples * clip.channels];
                if (!clip.GetData(data, 0))
                    return null;

                PerformanceReportAudioPolicy.ApplyBoost(data, boost);
                copy = AudioClip.Create(
                    clip.name + " (report boost x" + boost.ToString("0.##", CultureInfo.InvariantCulture) + ")",
                    clip.samples, clip.channels, clip.frequency, false);
                if (copy.SetData(data, 0))
                    return copy;

                UnityEngine.Object.Destroy(copy);
                return null;
            }
            catch (Exception e)
            {
                // Only a failed build gets here, so at most once per clip per boost (the cache reports it unboostable).
                if (copy != null)
                    UnityEngine.Object.Destroy(copy);
                ContractsBootstrap.Log?.LogWarning($"[Contracted] report cue {clip.name} boost build threw {e.GetType().Name}: {e.Message}");
                return null;
            }
        }

        private static void WarnUnboostableReportCue(AudioClip clip)
        {
            string line = $"[Contracted] report cue {clip.name} cannot be boosted: loadType={clip.loadType}";
            if (clip.loadType == AudioClipLoadType.DecompressOnLoad)
                line += $", loadState={clip.loadState}";
            ContractsBootstrap.Log?.LogWarning(line);
        }

        // The game side of one report's sequence on hud: the report's speed, the realtime and the endgame animator
        // reading its report clock runs on, the vanilla sounds, the XP hold and hand-off, and the control tips.
        private sealed class ReportSequenceHost : IPerformanceReportSequenceHost
        {
            private readonly HUDManager _hud;
            private readonly IPerformanceReportCells _cells;
            private readonly int _visibleBoxCount;
            private readonly bool _preview;

            internal ReportSequenceHost(HUDManager hud, IPerformanceReportCells cells, int visibleBoxCount, bool preview, float speed)
            {
                _hud = hud;
                _cells = cells;
                _visibleBoxCount = visibleBoxCount;
                _preview = preview;
                Speed = speed;
            }

            public bool GroupedSummary => _cells is PerformanceReportPrefabCells
                && RoundEndTheme.HasPrefabView
                && HudThemePackages.Active?.Theme is HudTheme.Hairline or HudTheme.Immersive;

            public float UnscaledDeltaTime => Time.unscaledDeltaTime;

            public float Realtime => Time.realtimeSinceStartup;

            public float Speed { get; }

            public EndgameStatsReading ReadEndgameStats() => ReadEndgameStatsForReport(_hud);

            public void OpenReport()
            {
                XpHandoff.OpenReport(Time.realtimeSinceStartup);
                SuppressControlTipLinesForReport(_hud, true);
            }

            public void Engaged()
            {
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] Performance report sequence engaged: " +
                    $"boxes={_visibleBoxCount}, sequenceItems={_cells.Count}, " +
                    $"animatedValues={CountAnimatedReportValueCells(_cells)}, preview={_preview}.");
            }

            /// <summary>
            /// One vanilla HUDManager clip on <c>HUDManager.UIAudio</c>, the source vanilla plays them on,
            /// at <see cref="PerformanceReportAudioPolicy"/>'s gain under the <c>[Contract HUD Audio]</c> keys. Not
            /// through ContractHudAudio: its HUD-visible gate would mute the report while vanilla hides the HUD, and
            /// its cooldown would drop a count's settle cue right after the cell's reveal. Above a
            /// <c>Report Cue Boost</c> of 1 the clip is its cached pre-amplified copy (<see cref="ReportCueBoosts"/>).
            /// </summary>
            public void Play(PerformanceReportCue cue)
            {
                float volume = PerformanceReportAudioPolicy.EffectiveVolume(
                    PerformanceReportAudioPolicy.Gain(cue),
                    ContractsBootstrap.ContractHudAudioEnabled != null && ContractsBootstrap.ContractHudAudioEnabled.Value,
                    ContractsBootstrap.ContractHudAudioVolume != null ? ContractsBootstrap.ContractHudAudioVolume.Value : 0f);
                if (!(volume > 0f) || _hud == null || _hud.UIAudio == null)
                    return;

                AudioClip clip = ResolveReportClip(_hud, PerformanceReportAudioPolicy.Clip(cue));
                if (clip == null)
                    return;

                float boost = PerformanceReportAudioPolicy.ClampReportCueBoost(
                    ContractsBootstrap.ContractHudAudioReportCueBoost != null
                        ? ContractsBootstrap.ContractHudAudioReportCueBoost.Value
                        : PerformanceReportAudioPolicy.MinReportCueBoost);
                _hud.UIAudio.PlayOneShot(ReportCueBoosts.Resolve(clip, boost), volume);
            }

            public void HandOff()
            {
                XpHandoff.CloseReport(Time.realtimeSinceStartup);
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.ReportDiag] Performance report sequence handing off to the existing XP window: " +
                    XpHandoff.FormatForLog() + ".");
                StartXpHandoff(_hud);
                RestoreControlTipLinesAfterReportClose(_hud);
            }

            // Another mod may replace or shorten the clip arrays: a missing index plays nothing.
            private static AudioClip ResolveReportClip(HUDManager hud, PerformanceReportClip clip) => clip switch
            {
                PerformanceReportClip.ComputerBeep4 => hud.dialogueBleeps?.ElementAtOrDefault(3),
                PerformanceReportClip.TipsHUD2 => hud.tipsSFX?.ElementAtOrDefault(1),
                PerformanceReportClip.LevelUp => hud.levelIncreaseSFX,
                PerformanceReportClip.LevelDown => hud.levelDecreaseSFX,
                _ => null,
            };
        }

        // The stock panel's on-screen player rows past vanilla's four, MoreCompany's slots 4-7, under a report sequence:
        // a row's Symbol and Notes objects hide together and show together. Slots 8 and up MoreCompany parks off
        // screen; they are never touched.
        private sealed class StockPlayerRows : IPerformanceReportStockRows
        {
            // The player rows EndgameStats.anim reveals, and the on-screen rows MoreCompany clones.
            private const int AnimatedSlots = 4;
            private const int OnScreenSlots = 8;
            private readonly EndOfGameStatUIElements _stats;

            internal StockPlayerRows(EndOfGameStatUIElements stats)
            {
                _stats = stats;
            }

            public int Count
            {
                get
                {
                    if (_stats == null || _stats.playerStates == null || _stats.playerNotesText == null)
                        return 0;
                    int slots = Math.Min(Math.Min(_stats.playerStates.Length, _stats.playerNotesText.Length), OnScreenSlots);
                    return Math.Max(0, slots - AnimatedSlots);
                }
            }

            public void HideAll()
            {
                for (int slot = AnimatedSlots, end = AnimatedSlots + Count; slot < end; slot++)
                {
                    Hide(_stats.playerStates[slot]);
                    Hide(_stats.playerNotesText[slot]);
                }
            }

            public void Show(int index)
            {
                if (index < 0 || index >= Count)
                    return;

                ShowHidden(_stats.playerStates[AnimatedSlots + index]);
                ShowHidden(_stats.playerNotesText[AnimatedSlots + index]);
            }

            public void ShowAll() => ShowHiddenStockRows();

            // Only an object that shows now is hidden and recorded, so showing never reveals what was hidden before.
            private static void Hide(Component part)
            {
                if (part == null || !part.gameObject.activeSelf)
                    return;

                part.gameObject.SetActive(false);
                HiddenStockRowObjects.Add(part.gameObject);
            }

            private static void ShowHidden(Component part)
            {
                if (part != null && HiddenStockRowObjects.Remove(part.gameObject))
                    part.gameObject.SetActive(true);
            }
        }
    }
}
