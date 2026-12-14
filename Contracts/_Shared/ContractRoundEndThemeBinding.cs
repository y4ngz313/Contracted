using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using Y4NGZCompany.Experience.UITheme;
using Y4NGZCore.Lifecycle;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1523 (H3). Contracted's hold on the active HUD theme's round-end renderers for the two
    /// round-end views it presents: the performance report (<see cref="HudSurface.RoundReport"/>,
    /// rooted at <c>EndgameStats</c>) and the XP/rank box (<see cref="HudSurface.XpRank"/>, rooted at
    /// <c>EndgameStats/LevelUp</c>). Contracted registers itself as both surfaces' known owner
    /// (<see cref="RegisterOwnership"/>), so Y4NGZUI leaves them to this binding, and a slot binds only
    /// while <see cref="HudSurfaceOwnership.OwnerOf"/> names Contracted. Under the Vanilla theme every
    /// surface is Stock and no renderer exists, so nothing attaches and the report is Contracted's own.
    ///
    /// <para><b>Cues.</b> Report <see cref="HudMotionCue.Show"/>, then XP <see cref="HudMotionCue.Show"/>,
    /// when the stats are filled: the XP box binds and arms there, because Y4NGZUpgrades replaces the
    /// level-up and the replay Contracted queues then never runs it; the frame reveals itself only when
    /// the hidden page turns visible. Report <see cref="HudMotionCue.Advance"/> when the level-up runs,
    /// with XP <see cref="HudMotionCue.Show"/> only if that binds the XP box to a new root (re-arming a
    /// visible frame would restart its reveal); XP <see cref="HudMotionCue.Advance"/>, then XP
    /// <see cref="HudMotionCue.Hide"/>, then report <see cref="HudMotionCue.Hide"/> when the XP window
    /// hands the screen back (#1523 R1). This ends the whole presentation: both Hairline tenants stay
    /// hidden until their next Show even if vanilla leaves a page visible. A cue never moves vanilla or
    /// Contracted timing: its length is ignored.
    /// A report the ship-ready-to-land teardown left published during the hand-off stops being a rebuild
    /// candidate at EndXp; the card keeps it through its Hide and the next clear drops it (#1523 R2).</para>
    ///
    /// <para><b>Roots.</b> The last root each view began on is kept, so a theme or ownership change that
    /// hands a surface back to Contracted re-attaches to the same view without waiting for the next
    /// round; the views stay bound across rounds (vanilla hides the pages between them). Re-resolves on
    /// <see cref="HudThemePackages.Changed"/> and <see cref="HudSurfaceOwnership.OwnershipChanged"/>
    /// only, never per frame.</para>
    ///
    /// <para><b>Stock report</b>. A fill reads <see cref="HudRoundEndVanillaSource.HandsReportToStock"/>, and so
    /// does each theme or ownership change until the report is stock, so a renderer switched to that draws fewer rows
    /// than the report on screen hands it back before anything attaches. A report the source hands back to stock ends
    /// its reveal, releases XP before the report and keeps the roots as publication identity for late XP notes. The
    /// level-up, theme changes and ownership changes cannot bind those views again until the next fill that ran; a
    /// skipped fill leaves that per-report decision alone. Contracted declares that its report keeps as many rows as the
    /// report renderer draws (<see cref="HudRoundEndRowCapacity.DeclareOwner"/>).</para>
    ///
    /// <para>Every entry point is isolated: a theme that throws logs one warning per surface through the
    /// sink Contracted passes in, and the round end carries on. The report and XP tenants share one
    /// Core source; no Y4NGZUI reference is required.</para>
    ///
    /// <para><b>Reveal (#1523 G3f).</b> Contracted's report sequence plays its per-tile reveal on the report view
    /// as beats on the shared source: <see cref="BeginReveal"/> hands out a token, and a beat carrying any other
    /// token is dropped, so a sequence a preview or a retry replaced never plays on. The published boxes stay the
    /// settled truth; a reveal only holds tiles back and shows transient values. A rebind of the report view by a
    /// theme or ownership change, <see cref="Unbind"/>, <see cref="ClearReportOverride"/> and a new Fill end the
    /// reveal, so the view shows settled tiles and the old sequence's later beats are dropped.</para>
    /// </summary>
    internal sealed class ContractRoundEndThemeBinding
    {
        private readonly HudSurfaceSlot _report = new HudSurfaceSlot(HudSurface.RoundReport);
        private readonly HudSurfaceSlot _xp = new HudSurfaceSlot(HudSurface.XpRank);
        private readonly HudRoundEndVanillaSource _source = new HudRoundEndVanillaSource();
        private readonly List<HudRoundEndFooterCell> _footerCells = new List<HudRoundEndFooterCell>(5);
        private readonly Action<string> _warn;
        private readonly Action<bool> _reportPresentationChanged;
        // One warning per surface for the session: a theme that throws once usually throws every time.
        private readonly bool[] _warned = new bool[HudSurfaces.Count];
        private Transform _reportRoot;
        private Transform _xpRoot;
        // The report on screen went back to stock; decided at each report fill that ran and at each change until then.
        private bool _stockReport;
        // #1523 G3f: the running reveal's token, 0 while none runs; the last one handed out.
        private int _revealToken;
        private int _lastRevealToken;
        // #1523 R2: ship-ready-to-land ran while the XP hand-off still showed the report; EndXp drops the
        // rebuild candidate and the next ClearReportOverride clears the source.
        private bool _clearOverrideAtEndXp;

        /// <summary>
        /// Creates an unbound binding; <paramref name="warn"/> receives its one-per-surface warnings.
        /// </summary>
        internal ContractRoundEndThemeBinding(Action<string> warn, Action<bool> reportPresentationChanged = null)
        {
            _warn = warn;
            _reportPresentationChanged = reportPresentationChanged;
            _report.SetSource(_source);
            _xp.SetSource(_source);
        }

        internal HudSurfaceSlot Report => _report;
        internal HudSurfaceSlot Xp => _xp;
        internal bool HasPrefabView => _report.Attachment is IHudRoundEndView;
        internal ContractPerformanceReportData PublishedReport { get; private set; }
        internal IReadOnlyList<ContractPerformanceReportBox> PublishedBoxes { get; private set; }

        // Late XP notes and renderer swaps may update only the report this HUD published, including stock reports.
        internal ContractPerformanceReportData ReportFor(Transform endgameRoot) =>
            endgameRoot != null && ReferenceEquals(_reportRoot, endgameRoot) ? PublishedReport : null;

        /// <summary>
        /// #1882: copies Contracted's notes for the stock slots Core imported, not the compact row indices: by slot, the
        /// text of each label Contracted owns into <paramref name="notesBySlot"/>, and into
        /// <paramref name="noteLinesBySlot"/> the lines <paramref name="composed"/> holds for that slot while the label
        /// still reads the text they were composed with. Each buffer is reused, growing only to cover the highest
        /// imported slot; every other entry is cleared, so an unwritten slot keeps vanilla's notes and a slot without
        /// lines has its text split by Core. The existing label-state dictionary supplies ownership without allocating a
        /// predicate on each publication.
        /// </summary>
        internal void CopyReportNotes<TNoteState>(
            TextMeshProUGUI[] stockNotes, Dictionary<TextMeshProUGUI, TNoteState> noteStates,
            IReadOnlyList<ContractComposedNotes> composed, ref string[] notesBySlot,
            ref IReadOnlyList<HudRoundEndNoteLine>[] noteLinesBySlot)
        {
            HudRoundEndState state = _source.Current;
            // ReadReport imports slots in stock order, so the last imported slot is the highest.
            int required = state.RowCount == 0 ? 0 : state.Rows[state.RowCount - 1].Slot + 1;
            if (notesBySlot.Length < required)
                notesBySlot = new string[required];
            else
                Array.Clear(notesBySlot, 0, notesBySlot.Length);
            if (noteLinesBySlot.Length < required)
                noteLinesBySlot = new IReadOnlyList<HudRoundEndNoteLine>[required];
            else
                Array.Clear(noteLinesBySlot, 0, noteLinesBySlot.Length);

            for (int i = 0; i < state.RowCount; i++)
            {
                int slot = state.Rows[i].Slot;
                TextMeshProUGUI text = stockNotes != null && slot < stockNotes.Length ? stockNotes[slot] : null;
                if (text == null || !noteStates.ContainsKey(text))
                    continue;

                string notes = text.text;
                notesBySlot[slot] = notes;
                ContractComposedNotes lines = composed != null && slot < composed.Count ? composed[slot] : null;
                if (lines != null && string.Equals(lines.Text, notes, StringComparison.Ordinal))
                    noteLinesBySlot[slot] = lines.Lines;
            }
        }

        /// <summary>
        /// Lays the report over the source: its title and outcome stamp, the notes and note lines by slot
        /// (<see cref="CopyReportNotes"/>; null keeps vanilla's), the themed footer cells and the grade.
        /// </summary>
        internal void PublishReport(
            ContractPerformanceReportData report, string displayedTitle, IReadOnlyList<string> notesBySlot,
            IReadOnlyList<IReadOnlyList<HudRoundEndNoteLine>> noteLinesBySlot, IReadOnlyList<ContractPerformanceReportBox> boxes)
        {
            ContractPerformanceReportUi.FillRoundEndFooterCells(_footerCells, boxes);
            string outcome = ContractPerformanceReportUi.RoundEndOutcome(report);
            _source.SetReportOverride(ContractPerformanceReportUi.RoundEndTitle(displayedTitle, outcome),
                notesBySlot, noteLinesBySlot, _footerCells, report.GradeOverride, outcome, report.Completed);
            PublishedReport = report;
            PublishedBoxes = boxes;
        }

        internal void ClearReportOverride()
        {
            _clearOverrideAtEndXp = false;
            EndActiveReveal();
            PublishedReport = null;
            PublishedBoxes = null;
            _footerCells.Clear();
            _source.ClearReportOverride();
        }

        /// <summary>
        /// #1523 R2: the ship-ready-to-land teardown. While the XP hand-off still owns the screen
        /// (<paramref name="handOffInFlight"/>) the report stays published, so the card never redraws
        /// vanilla's report under it; <see cref="EndXp"/> drops the rebuild candidate and the next
        /// <see cref="ClearReportOverride"/> clears the source. Otherwise clears now.
        /// </summary>
        internal void ClearReportOverrideOrDefer(bool handOffInFlight)
        {
            if (handOffInFlight)
                _clearOverrideAtEndXp = true;
            else
                ClearReportOverride();
        }

        /// <summary>
        /// #1523 G3f: a report sequence starts its per-tile reveal: the report view's tiles sit hidden until its
        /// beats show them. A reveal still running ends first. Returns the token the sequence's beats carry.
        /// </summary>
        internal int BeginReveal()
        {
            EndActiveReveal();
            _lastRevealToken = _lastRevealToken == int.MaxValue ? 1 : _lastRevealToken + 1;
            int token = _lastRevealToken;
            _revealToken = token;
            try
            {
                _source.BeginReveal();
            }
            catch (Exception ex)
            {
                RevealFailed(ex);
            }
            return token;
        }

        /// <summary>#1523 G3f: the reveal <paramref name="token"/> began shows meter slot <paramref name="slot"/>.</summary>
        internal void RevealCell(int token, int slot) => Beat(token, HudRoundEndBeat.Reveal, slot, null);

        /// <summary>
        /// #1523 G3f: a transient value (a count-up frame, a grade flicker) for meter slot <paramref name="slot"/> of
        /// the reveal <paramref name="token"/> began; the published report is untouched.
        /// </summary>
        internal void SetCellValue(int token, int slot, string value) => Beat(token, HudRoundEndBeat.Value, slot, value);

        /// <summary>#1523 G3f: the reveal <paramref name="token"/> began flashes meter slot <paramref name="slot"/>.</summary>
        internal void ConfirmCell(int token, int slot) => Beat(token, HudRoundEndBeat.Confirm, slot, null);

        /// <summary>#1523 G3f: the reveal <paramref name="token"/> began is over: every tile shows its settled value.</summary>
        internal void EndReveal(int token)
        {
            if (token != 0 && token == _revealToken)
                EndActiveReveal();
        }

        /// <summary>
        /// Declares that Contracted's report keeps as many rows as the report renderer draws, then registers Contracted
        /// as the known owner of <see cref="HudSurface.RoundReport"/> and <see cref="HudSurface.XpRank"/>, loaded
        /// whenever this code runs. Called once at plugin start; Core ignores a repeat.
        /// </summary>
        internal static void RegisterOwnership()
        {
            HudRoundEndRowCapacity.DeclareOwner(ModuleHarmonyIds.Contracted);
            HudSurfaceOwnership.RegisterKnownOwner(HudSurface.RoundReport, ModuleHarmonyIds.Contracted, () => true);
            HudSurfaceOwnership.RegisterKnownOwner(HudSurface.XpRank, ModuleHarmonyIds.Contracted, () => true);
        }

        /// <summary>Follows package and ownership changes until <see cref="Unsubscribe"/>.</summary>
        internal void Subscribe()
        {
            HudThemePackages.Changed += Sync;
            HudSurfaceOwnership.OwnershipChanged += Sync;
        }

        /// <summary>Stops following changes and releases both views (plugin teardown).</summary>
        internal void Unsubscribe()
        {
            HudThemePackages.Changed -= Sync;
            HudSurfaceOwnership.OwnershipChanged -= Sync;
            Unbind();
        }

        /// <summary>
        /// The end-of-round stats were filled: binds the report root and the level-up root while Contracted
        /// owns each surface, and arms the theme's report reveal, then its XP reveal. The XP box arms here
        /// rather than at the level-up, which Y4NGZUpgrades replaces; its page stays hidden until shown.
        /// A stock report (#1882) keeps these roots as publication identity but attaches and cues nothing.
        /// </summary>
        internal void BeginReport(Transform endgameRoot, Transform levelUpRoot)
        {
            try
            {
                _reportRoot = endgameRoot;
                if (BindIfOwned(_report, endgameRoot))
                    Play(_report, HudMotionCue.Show);
            }
            catch (Exception ex)
            {
                Warn(HudSurface.RoundReport, "begin the report", ex);
            }

            // After the report: the XP box lives under the report root and attaches after it.
            try
            {
                _xpRoot = levelUpRoot;
                if (BindIfOwned(_xp, levelUpRoot))
                    Play(_xp, HudMotionCue.Show);
            }
            catch (Exception ex)
            {
                Warn(HudSurface.XpRank, "begin the XP box", ex);
            }
        }

        /// <summary>
        /// The FillEndGameStats postfix's one call, last of every postfix: only a fill that actually ran
        /// (<paramref name="ranOriginal"/>, Harmony's <c>__runOriginal</c>) on a live report root begins the
        /// report and arms the XP box (<see cref="BeginReport"/>), then refreshes the report view (#1789). A fill
        /// another mod's prefix skipped left vanilla's report unfilled, so it arms nothing and leaves the binding as
        /// it was, except that any fill ends a pending ship-ready deferral (#1523 R2). A report the source
        /// hands back to stock (#1882) instead releases XP before the report while retaining the roots for
        /// late XP notes; the latch prevents reattachment until the next fill that ran.
        /// </summary>
        internal void OnFillEndGameStats(Transform endgameRoot, Transform levelUpRoot, bool ranOriginal)
        {
            // #1523 R2: a new round's fill ends the previous round's deferral, even one another mod's prefix skipped.
            _clearOverrideAtEndXp = false;
            // Unity's null check: a missing or destroyed report root begins nothing.
            if (!ranOriginal || endgameRoot == null)
                return;
            // A Fill that ran starts a new report; same-report updates publish without entering here.
            ClearReportOverride();
            _source.ReadReport(HUDManager.Instance);
            _stockReport = _source.HandsReportToStock;
            if (_stockReport)
            {
                _reportRoot = endgameRoot;
                _xpRoot = levelUpRoot;
                ReleaseToStock();
                return;
            }
            BeginReport(endgameRoot, levelUpRoot);
            // #1789: a card kept from an earlier round (a Bind to the same root does nothing) claims the report's
            // children again, a player-count mod's slots built since included, and re-asserts its stock at the fill.
            RefreshReport();
        }

        /// <summary>
        /// Contracted changed the report view (its staged report is on screen, or it restored the vanilla
        /// report): the attachment re-measures and re-applies its styles.
        /// </summary>
        internal void RefreshReport()
        {
            try
            {
                _report.Refresh();
            }
            catch (Exception ex)
            {
                Warn(HudSurface.RoundReport, "refresh the report", ex);
            }
        }

        /// <summary>
        /// The level-up ran: the report hands over to the XP box. The XP box binds while Contracted owns
        /// it and arms the theme's XP reveal only when this binds it to a new root; the box the report fill
        /// already bound and armed is left alone. Nothing binds while this report is back on stock (#1882).
        /// </summary>
        internal void BeginXp(Transform levelUpRoot)
        {
            if (_stockReport)
                return;

            try
            {
                Play(_report, HudMotionCue.Advance);
                bool alreadyBound = (object)levelUpRoot != null && ReferenceEquals(_xp.Root, levelUpRoot);
                _xpRoot = levelUpRoot;
                if (BindIfOwned(_xp, levelUpRoot) && !alreadyBound)
                    Play(_xp, HudMotionCue.Show);
            }
            catch (Exception ex)
            {
                Warn(HudSurface.XpRank, "begin the XP box", ex);
            }
        }

        /// <summary>
        /// The XP window handed the screen back: play XP Advance, XP Hide, then report Hide (#1523 R1).
        /// Both Hairline tenants stay hidden until their next Show, even while vanilla's pages stay visible.
        /// A report the ship-ready-to-land teardown
        /// kept (<see cref="ClearReportOverrideOrDefer"/>) stops being a rebuild candidate; the source keeps
        /// it until the next <see cref="ClearReportOverride"/> (#1523 R2).
        /// </summary>
        internal void EndXp()
        {
            try
            {
                Play(_xp, HudMotionCue.Advance);
                Play(_xp, HudMotionCue.Hide);
                Play(_report, HudMotionCue.Hide);
            }
            catch (Exception ex)
            {
                Warn(HudSurface.XpRank, "end the XP box", ex);
            }

            // #1523 R2: the kept report stops being a rebuild candidate, so no theme-swap rebuild or late Notes
            // write republishes it. The source is left alone: clearing it raises Changed, and the card would
            // repaint vanilla's report during its Hide. The next ClearReportOverride clears it.
            if (_clearOverrideAtEndXp)
            {
                _clearOverrideAtEndXp = false;
                PublishedReport = null;
                PublishedBoxes = null;
            }
        }

        /// <summary>
        /// Releases both views and forgets their roots, the XP box first because it lives under the
        /// report root. Each attachment restores its vanilla view while the view still exists.
        /// Clears the per-report stock hand-back decision (#1882).
        /// </summary>
        internal void Unbind()
        {
            EndActiveReveal();
            _xpRoot = null;
            _reportRoot = null;
            _stockReport = false;
            _xp.Unbind();
            _report.Unbind();
            ClearReportOverride();
            _source.Clear();
        }

        /// <summary>
        /// A package or ownership change. A surface Contracted no longer owns is released; one it owns is
        /// bound again to its kept root, if that root still exists, and re-resolved. The XP box lives under
        /// the report root, so when the report's attachment is about to go (released or swapped) the XP
        /// box lets go first and attaches again after the report, as <see cref="Unbind"/> releases them.
        /// A report handed back to stock keeps its identity but cannot rebind until the next fill that ran. A
        /// change that leaves the report on screen more rows than the renderer now draws hands it back here, before any
        /// attach.
        /// </summary>
        private void Sync()
        {
            if (_stockReport)
                return;

            try
            {
                bool hadPrefabView = HasPrefabView;
                _stockReport = _source.HandsReportToStock;
                if (_stockReport)
                {
                    ReleaseToStock();
                }
                else
                {
                    bool ownsReport = IsOwnedByContracted(HudSurface.RoundReport);
                    bool ownsXp = IsOwnedByContracted(HudSurface.XpRank);
                    bool reportEnds = ReportAttachmentEnds(ownsReport);
                    // A reveal belongs to the view it began on; the view bound next shows settled tiles.
                    if (reportEnds)
                        EndActiveReveal();
                    if (!ownsXp || reportEnds)
                        _xp.Unbind();
                    SyncSlot(_report, _reportRoot, ownsReport);
                    SyncSlot(_xp, _xpRoot, ownsXp);
                }
                if (HasPrefabView != hadPrefabView)
                    _reportPresentationChanged?.Invoke(HasPrefabView);
            }
            catch (Exception ex)
            {
                Warn(HudSurface.RoundReport, "follow a theme change", ex);
            }
        }

        // The report on screen goes back to stock: its reveal ends and XP lets go before the report it lives under; the
        // roots stay as publication identity for late XP notes.
        private void ReleaseToStock()
        {
            EndActiveReveal();
            _xp.Unbind();
            _report.Unbind();
        }

        // Whether the report's current attachment is about to be disposed, released or swapped.
        private bool ReportAttachmentEnds(bool ownsReport)
        {
            if (!_report.IsThemed)
                return false;

            // Unity's null check: a destroyed report root is released, never re-attached.
            HudSurfaceRenderer target = ownsReport && _report.Root != null
                ? HudThemePackages.RendererFor(HudSurface.RoundReport)
                : null;
            return !ReferenceEquals(_report.Renderer, target);
        }

        // A beat of the running reveal; any other token's is dropped.
        private void Beat(int token, HudRoundEndBeat beat, int slot, string value)
        {
            if (token == 0 || token != _revealToken)
                return;

            try
            {
                if (beat == HudRoundEndBeat.Reveal)
                    _source.RevealCell(slot);
                else if (beat == HudRoundEndBeat.Value)
                    _source.SetCellValue(slot, value);
                else if (beat == HudRoundEndBeat.Confirm)
                    _source.ConfirmCell(slot);
            }
            catch (Exception ex)
            {
                RevealFailed(ex);
            }
        }

        // Ends the running reveal, if any: its token goes stale and every bound tile shows its settled value.
        private void EndActiveReveal()
        {
            if (_revealToken == 0)
                return;

            _revealToken = 0;
            try
            {
                _source.EndReveal();
            }
            catch (Exception ex)
            {
                Warn(HudSurface.RoundReport, "end the report's reveal", ex);
            }
        }

        // A theme that throws on a beat keeps its settled tiles for the rest of the report.
        private void RevealFailed(Exception ex)
        {
            Warn(HudSurface.RoundReport, "play the report's reveal", ex);
            EndActiveReveal();
        }

        private static void SyncSlot(HudSurfaceSlot slot, Transform keptRoot, bool owned)
        {
            if (!owned)
            {
                slot.Unbind();
                return;
            }

            // Unity's null check: a kept root destroyed with the HUD stays released.
            if ((object)slot.Root == null && keptRoot != null)
                slot.Bind(keptRoot);
            slot.Sync();
        }

        // Binds a live root while Contracted owns the surface and this report is not latched to stock.
        private bool BindIfOwned(HudSurfaceSlot slot, Transform root)
        {
            // Unity's null check: a missing or destroyed root binds nothing.
            if (_stockReport || root == null || !IsOwnedByContracted(slot.Surface))
            {
                slot.Unbind();
                return false;
            }

            slot.Bind(root);
            return true;
        }

        private static bool IsOwnedByContracted(HudSurface surface)
        {
            HudSurfaceOwner owner = HudSurfaceOwnership.OwnerOf(surface);
            return owner.Kind == HudSurfaceOwnerKind.ThirdParty
                && string.Equals(owner.OwnerId, ModuleHarmonyIds.Contracted, StringComparison.OrdinalIgnoreCase);
        }

        // The theme's motion for the cue, if the slot is themed; a throwing cue keeps Contracted's own motion.
        private void Play(HudSurfaceSlot slot, HudMotionCue cue)
        {
            HudSurfaceAttachment attachment = slot.Attachment;
            if (attachment == null)
                return;

            try
            {
                attachment.Play(cue);
            }
            catch (Exception ex)
            {
                Warn(slot.Surface, "play " + cue, ex);
            }
        }

        private void Warn(HudSurface surface, string action, Exception ex)
        {
            int index = (int)surface;
            if (_warned[index])
                return;
            _warned[index] = true;
            _warn?.Invoke(
                $"[MoonContracts] HUD theme attachment for {surface} failed to {action}; keeping Contracted's round end: {ex.Message}");
        }
    }

    /// <summary>
    /// One stock slot's Notes as Contracted last composed them (<see cref="PerformanceReportXpLedger.ComposeNotes"/>): the
    /// text written to the slot's label and the same lines with their XP, which
    /// <see cref="ContractRoundEndThemeBinding.CopyReportNotes"/> publishes while the label still reads that text. Null
    /// <see cref="Text"/> and no lines when the slot's label holds no composed Notes. Reused across compositions.
    /// </summary>
    internal sealed class ContractComposedNotes
    {
        internal string Text;
        internal readonly List<HudRoundEndNoteLine> Lines = new List<HudRoundEndNoteLine>(PerformanceReportXpLedger.MaxNoteLines);

        internal void Clear()
        {
            Text = null;
            Lines.Clear();
        }
    }
}
