using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The Vanilla card styles on the stock card. Every frame <see cref="TickCardStyle"/> resolves what the card
    /// draws (a theme package's card, or Framed, Minimal or Bracket) from the config, the settings preview and the card
    /// slot's attachment, so a config reload, a preview and a theme attach or detach all restyle the visible card the
    /// same way, with no round reset. A change lands only on a card at rest (<see cref="CardStyleApplySafe"/>); one that
    /// meets the arrival, an advance, a typewriter, a cross-fade, an OPTIONAL reveal or the fade-out
    /// waits (<see cref="_presentationPending"/>) and lands at its end, so a card is never half-styled.
    ///
    /// <para>Unthemed, the body is the stack (<see cref="ContractHudCardStack"/>): the main row(s) on ObjectiveText, the
    /// live status lines and <c>Contract voided.</c> on StatusText under them (never typed), the sections as sub blocks,
    /// and a content-fit width (<see cref="ContractHudCardWidthTracker"/>). A theme's card keeps the legacy body, markup,
    /// 500 width and metrics, and StatusText stays empty and inactive.</para>
    /// </summary>
    internal partial class ContractHUDManager
    {
        // StatusText sits this far under the main row(s)' measured height.
        private const float StatusBlockGap = 4f;
        // The stack styles draw the status line at 16 px docked and the body / section rows at 18 px docked (#2226 D2);
        // a theme's card keeps the legacy 22 row.
        private const float StatusFontSize = ContractHudSkinPolicy.SmallFontSize;
        private const float SubBlockFontSize = ContractHudSkinPolicy.StackBodyFontSize;
        private const float LegacySideFontSize = ContractHudSkinPolicy.ThemedBodyFontSize;
        // The docked title size ApplyHeaderPose eases to; the width rule measures the title at it.
        private const float DockedTitleFontSize = ContractHudSkinPolicy.TitleFontSize;
        // TMP's preferred width ignores wrapping, so any margin reads a text's widest line, its <indent> and <pos>
        // included (ContractHudCardStackComposer.LineExtent); this one only bounds the height pass.
        private const float UnwrappedExtent = 4000f;
        // A status line's value follows its last separator: a countdown's digits change in place.
        private const string StatusValueSeparator = " \u00B7 ";

        private ContractCardPresentation _presentation = ContractCardPresentation.Themed;
        private ContractCardPresentation _presentationTarget = ContractCardPresentation.Themed;
        private bool _presentationPending;
        // What the belt was last told; a themed belt keeps the Framed chrome whatever the card draws.
        private ContractCardPresentation _beltStyle = ContractCardPresentation.Themed;
        // The face rule the belt label was last given (BeltStockFace); each Build of the belt gives it afresh.
        private bool _beltStockFace;
        // The sections' form the side texts were built in: one line each while the stock belt shows or is reserved.
        private bool _subCompact;
        private readonly ContractHudCardStack _cardStack = new ContractHudCardStack();
        private ContractHudStackInks _cardInks;
        private readonly ContractHudCardWidthTracker _widthTracker = new ContractHudCardWidthTracker();
        private TextMeshProUGUI _statusText;
        private RectTransform _statusRect;
        private Coroutine _statusFadeCoroutine;
        private bool _statusFadeSwapped;
        private bool _statusFadeRunning;
        // The status block composed last and its lines' identity; then the block the status text shows (or is fading
        // to) and its identity. Only an identity change cross-fades.
        private string _statusBlock = string.Empty;
        private int _statusIdentity;
        private string _statusShownBlock = string.Empty;
        private int _statusShownIdentity;
        // The last measurement's main-row and status heights: they place StatusText and close the main block.
        private float _mainBlockHeight;
        private float _statusBlockHeight;
        private CardStackLayout _stackLayout;

        // The style chrome, our own children of ContractCard (never a theme-claimed node): Minimal's
        // rule under the title and Bracket's segments at the card's right edge, the main block's and one per side slot.
        // Each is active only in its presentation, so a theme's card never draws one.
        private static readonly string[] SubBracketNames = { "BracketShipPower", "BracketSideObjective", "BracketCrashedShip" };
        private ContractHudRuleGraphic _titleRule;
        private RectTransform _titleRuleRect;
        private ContractHudBracketGraphic _mainBracket;
        private readonly ContractHudBracketGraphic[] _subBrackets = new ContractHudBracketGraphic[SideSlotCount];
        private readonly ContractHudBracketSegment _mainSegment = new ContractHudBracketSegment();
        private readonly ContractHudBracketSegment[] _subSegments =
        {
            new ContractHudBracketSegment(), new ContractHudBracketSegment(), new ContractHudBracketSegment(),
        };
        // Each block's segment span this frame (main, then the side slots), after the 6-unit joins; refilled in place.
        private readonly float[] _segmentTops = new float[SideSlotCount + 1];
        private readonly float[] _segmentBottoms = new float[SideSlotCount + 1];
        private Color _chromeAccent = Color.white;
        // When the settle flicker hands over to the rule or bracket build; NaN when nothing waits.
        private float _chromeStartAt = float.NaN;
        // The rule's draw start; NaN while its fill rests.
        private float _ruleDrawStart = float.NaN;
        // A side block shown on a live card builds its own segment (settle, restyle, sections-only); never during a
        // hide or an arrival.
        private bool _chromeLive;
        // The flicker's start (NaN when idle), its alpha factor on the mode group, and the x offset baked into the card's
        // position right now (GetMotionAdjustedSettledPosition adds it, so the per-frame position writes keep it).
        private float _flickerStart = float.NaN;
        private float _flickerAlpha = 1f;
        private float _flickerOffset;

        /// <summary>
        /// Where the card's stack sits after the last <see cref="ApplyCardLayout"/>, each tween frame included,
        /// for the rule and the bracket: card-local units measured down from the card's top edge. The title block is
        /// the docked header (icon and title box); the main block runs from the title's top to the bottom of the last
        /// main, status or voided line (from the last measurement); a sub block runs from its text's top, under the block
        /// gap, to its slot's bottom, by slot index. A block the card does not draw reads top == bottom == 0.
        /// </summary>
        private struct CardStackLayout
        {
            internal float Width;
            internal float Height;
            internal float InnerLeft;
            internal float InnerRight;
            internal float TitleTop;
            internal float TitleBottom;
            internal float MainTop;
            internal float MainBottom;
            private float _sub0Top, _sub0Bottom, _sub1Top, _sub1Bottom, _sub2Top, _sub2Bottom;

            internal float SubTop(int slot) => slot == 0 ? _sub0Top : slot == 1 ? _sub1Top : _sub2Top;
            internal float SubBottom(int slot) => slot == 0 ? _sub0Bottom : slot == 1 ? _sub1Bottom : _sub2Bottom;
            internal bool SubShown(int slot) => SubBottom(slot) > SubTop(slot);

            internal void SetSub(int slot, float top, float bottom)
            {
                switch (slot)
                {
                    case 0: _sub0Top = top; _sub0Bottom = bottom; break;
                    case 1: _sub1Top = top; _sub1Bottom = bottom; break;
                    default: _sub2Top = top; _sub2Bottom = bottom; break;
                }
            }
        }

        private bool StackStyled => _presentation != ContractCardPresentation.Themed;

        // Minimal and Bracket draw no frame and no dividers.
        private bool StyleHidesFrame => _presentation == ContractCardPresentation.Minimal
            || _presentation == ContractCardPresentation.Bracket;

        private ContractHudCardMetrics CardMetrics => ContractHudCardMetrics.For(_presentation);

        /// <summary>The live card's width: a theme's card keeps 500; the stack styles the width rule's last answer.</summary>
        private float CurrentCardWidth => StackStyled ? _widthTracker.Current : ContractHudCardWidth.ThemedCardWidth;

        /// <summary>The room body and section text wraps at.</summary>
        private float CardTextRoom => ContractHudCardWidth.TextRoom(CurrentCardWidth, CardMetrics.SidePadding, 0f);

        /// <summary>The stack styles fold each section to one line while the stock (unthemed) belt shows or is reserved.</summary>
        private bool SubBlocksCompact => StackStyled && !_themeBinding.Belt.IsThemed && BeltShownOrReserved;

        /// <summary>
        /// The belt label takes Core's stock face under a Vanilla card style while no theme holds the belt,
        /// else the clone face (ContractHudTextFace.TryApplyBeltStock). Read live: it is what the belt draws now.
        /// </summary>
        private bool BeltStockFace => StackStyled && !_themeBinding.Belt.IsThemed;

        /// <summary>
        /// A presentation change may land: a shown card is at rest (no arrival, advance, typewriter, body
        /// cross-fade or OPTIONAL reveal), a hidden one has finished fading out.
        /// </summary>
        private bool CardStyleApplySafe => _isShowing
            ? _animCoroutine == null && !_presentationBusy && _objectiveTypeCoroutine == null
                && _textSwapFadeCoroutine == null && _sideRevealCoroutine == null
            : _fadeCoroutine == null;

        /// <summary>
        /// Update, first. Lands a resolved presentation change on a card at rest, keeps the belt's chrome on its own
        /// slot's answer and refolds the sections when the stock belt comes or goes. Allocates nothing.
        /// </summary>
        private void TickCardStyle()
        {
            ApplyPendingCardPresentation(restyleLiveCard: true);
            ApplyBeltStyle();
            if (SubBlocksCompact != _subCompact && _animCoroutine == null && _sideRevealCoroutine == null)
                SetSubCompaction(!_subCompact, resize: true);
        }

        private void ResolveCardStyleTarget()
        {
            var config = ContractsBootstrap.ContractCardStyleConfig;
            ContractCardPresentation next = ContractCardStyleSettings.Resolve(
                config != null ? config.Value : ContractCardStyleSettings.Default,
                ContractCardStyleSettings.Preview, _themeBinding.Card.IsThemed);
            if (next == _presentationTarget)
                return;
            _presentationTarget = next;
            _presentationPending = next != _presentation;
        }

        /// <summary>A resolved change lands once the card is at rest; <paramref name="restyleLiveCard"/> re-renders a shown one.</summary>
        private void ApplyPendingCardPresentation(bool restyleLiveCard)
        {
            ResolveCardStyleTarget();
            if (_presentationPending && CardStyleApplySafe)
                ApplyCardPresentation(restyleLiveCard);
        }

        /// <summary>A reset point (ShowContract, a shell rebuild) takes a resolved change before it lays anything out.</summary>
        private void ApplyCardPresentationNow()
        {
            ResolveCardStyleTarget();
            if (_presentationPending)
                ApplyCardPresentation(restyleLiveCard: false);
        }

        private void ApplyCardPresentation(bool restyleLiveCard)
        {
            bool wasThemed = _presentation == ContractCardPresentation.Themed;
            _presentationPending = false;
            _presentation = _presentationTarget;
            _subCompact = SubBlocksCompact;
            _widthTracker.Rebound();
            ApplyCardStyleToNodes();
            // The nodes took stock colours (ApplySideSectionTheme), some of them claimed by a theme: a theme attaching
            // or detaching re-asserts its own now, not at the next relayout.
            // The card texts and sections take the face of the new presentation (AssignVanillaFont), so the
            // theme adopts the new face as the stock it hands back. The belt label's face flips with them unless a theme
            // holds the belt: ApplyBeltStyle below re-faces it, lets its theme re-assert and re-measures its pass.
            bool themedChanged = wasThemed != (_presentation == ContractCardPresentation.Themed);
            if (themedChanged)
            {
                AssignCardFonts();
                _themeBinding.RefreshStyle();
            }
            // The old presentation's rule, segments and flicker go; a resting card draws the new one's chrome afresh.
            ResetStyleChrome();
            ApplyBeltStyle();
            // Every section's text follows the style; a hidden card rebuilds it on its next showing tick.
            _sideTextDirty = true;
            if (restyleLiveCard)
            {
                RestyleLiveCard();
                RestartStyleChrome();
            }
        }

        /// <summary>
        /// The presentation's marks on the built nodes: the frame's style flag (Minimal and Bracket draw none), the
        /// markers (the main row's square box; unthemed, a section's diamond or the fault's warning glyph), the body's
        /// and the section texts' size, the dividers' style alpha (ApplySideSectionTheme), StatusText, emptied and
        /// inactive for a theme's card, Minimal's failure flash on the body text and which chrome nodes are active.
        /// Never an enabled or active flag on a theme-claimed node. Re-run after every rebuild.
        /// </summary>
        private void ApplyCardStyleToNodes()
        {
            bool stack = StackStyled;
            if (_cardFrame != null)
                _cardFrame.StyleHidden = StyleHidesFrame;
            if (_objectiveMarks != null)
                _objectiveMarks.Marker = ContractHudLineArt.MarkerShape.Checkbox;
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                SideSlot slot = _sideSlots[i];
                if (slot.Marks != null)
                    slot.Marks.Marker = stack
                        ? MarkerShapeOf(ContractHudCardStackComposer.SubMarker(slot.Kind))
                        : ContractHudLineArt.MarkerShape.Checkbox;
                if (slot.Text != null)
                    slot.Text.fontSize = ContractHudSkinPolicy.SubBlockFontSize(stack);
            }
            // The body follows the presentation too: 18 px in the stack styles (#2226 D2), 22 units on a theme's card.
            if (_objectiveText != null)
                _objectiveText.fontSize = ContractHudSkinPolicy.ActionFontSize(stack, Screen.height);
            ApplySideSectionTheme();
            if (!stack)
                ClearStatusText();
            if (_statusText != null && _statusText.gameObject.activeSelf != stack)
                _statusText.gameObject.SetActive(stack);
            if (_rowCues != null)
                _rowCues.FailureFlash = _presentation == ContractCardPresentation.Minimal;
            ApplyChromeNodeActivity();
        }

        private static ContractHudLineArt.MarkerShape MarkerShapeOf(ContractHudStackMarker marker)
            => marker == ContractHudStackMarker.Diamond ? ContractHudLineArt.MarkerShape.Diamond
                : marker == ContractHudStackMarker.Warning ? ContractHudLineArt.MarkerShape.Warning
                : ContractHudLineArt.MarkerShape.Checkbox;

        /// <summary>
        /// The belt's chrome: Framed's look while a theme holds the belt slot, else the card's presentation.
        /// The label's face follows the same hold (<see cref="ReFaceBelt"/>), and a new face re-measures the showing pass.
        /// Two compares while nothing changed.
        /// </summary>
        private void ApplyBeltStyle()
        {
            ContractCardPresentation style = _themeBinding.Belt.IsThemed ? ContractCardPresentation.Themed : _presentation;
            if (style != _beltStyle)
            {
                _beltStyle = style;
                _alertBelt.SetStyle(style);
            }
            if (ReFaceBelt())
                _alertBelt.Remeasure();
        }

        /// <summary>
        /// The belt label's rule (<see cref="BeltStockFace"/>) flipped since the label was last faced: a
        /// presentation flip, or a theme taking or releasing the belt (the shell's BindBelt, a package change). The label
        /// takes its face again, then an attached theme re-asserts its own over it, its ledger adopting the new face as
        /// the stock it hands back; the caller re-measures the pass in the final font. An unbuilt or destroyed label
        /// takes nothing (its Build faces it), and is not retried. False, writing nothing, while the rule holds.
        /// </summary>
        private bool ReFaceBelt()
        {
            bool stock = BeltStockFace;
            if (stock == _beltStockFace)
                return false;
            _beltStockFace = stock;
            _alertBelt.AssignFont(AssignBeltFont);
            _themeBinding.RefreshBelt();
            return true;
        }

        /// <summary>The sections refold (one line beside the stock belt, header over row without it), then re-measure with the tween.</summary>
        private void SetSubCompaction(bool compact, bool resize)
        {
            _subCompact = compact;
            if (!AnySideSectionReserved())
                return;
            RebuildSideText();
            if (resize && _isShowing && _isSettled && _cardRect != null && _objectiveText != null)
                ResizeLiveCard(_objectiveText.text, animate: true);
        }

        /// <summary>The arrival measures its sections in the form the reserved belt gives them.</summary>
        private void SyncSubCompaction()
        {
            if (SubBlocksCompact != _subCompact)
                SetSubCompaction(!_subCompact, resize: false);
        }

        private bool AnySideSectionReserved()
        {
            for (int i = 0; i < _sideSections.Length; i++)
                if (_sideSections[i].Reserved)
                    return true;
            return false;
        }

        /// <summary>
        /// A resting live or sections-only card in the new presentation: its sections and body re-rendered from the
        /// current rows (no poll: change detection, cues and audio wait for the next one), the width rebound to the
        /// content and the 0.24 s layout tween. The header pose, paddings and StatusText follow each tween frame.
        /// </summary>
        private void RestyleLiveCard()
        {
            if (_cardRect == null || _objectiveText == null)
                return;
            RebuildSideText();
            if (!_isShowing || !_isSettled)
                return;
            if (!_sectionsOnly
                && (_displayedContract != MoonContractType.None || MoonContractState.CurrentLevelSupportsSalvageContract()))
            {
                string body = StackStyled
                    ? ComposeStackBody(GetPresentedObjectives())
                    : BuildLiveObjectiveText(GetPresentedObjectives());
                _lastLiveText = body;
                _objectiveText.text = body;
                _objectiveText.maxVisibleCharacters = int.MaxValue;
                _objectiveText.alpha = 1f;
                ShowStatusBlock(crossFade: false);
            }
            ResizeLiveCard(_objectiveText.text, animate: true);
        }

        /// <summary>The stack for the displayed contract's rows: stages its status block, returns the main row(s)' text.</summary>
        private string ComposeStackBody(IReadOnlyList<MoonContractObjective> objectives)
        {
            _cardStack.Compose(_displayedContract, objectives);
            _statusBlock = ContractHudCardStackComposer.FormatStatusBlock(_cardStack, _cardInks);
            _statusIdentity = StatusIdentity(_cardStack);
            return ContractHudCardStackComposer.FormatMainRows(_cardStack, _cardInks);
        }

        /// <summary>The staged status block differs from the one shown.</summary>
        private bool StatusBlockChanged => !string.Equals(_statusBlock, _statusShownBlock, StringComparison.Ordinal);

        /// <summary>Only a status line's value moved (a countdown's digits): the lines' identity is the one shown.</summary>
        private bool StatusValueOnlyChanged => StatusBlockChanged && _statusIdentity == _statusShownIdentity;

        /// <summary>
        /// The status block's line identity: the voided line, the line count and each line's key (or, without one, its
        /// label before the last separator). A countdown's digits leave it unchanged; it changes every time a line
        /// comes, goes or is renamed, which is what cross-fades.
        /// </summary>
        private static int StatusIdentity(ContractHudCardStack stack)
        {
            unchecked
            {
                IReadOnlyList<MoonContractObjective> rows = stack.StatusRows;
                int hash = (stack.Voided ? 1 : 0) * 31 + rows.Count;
                for (int i = 0; i < rows.Count; i++)
                    hash = hash * 31 + StatusLineIdentity(rows[i]);
                return hash;
            }
        }

        private static int StatusLineIdentity(in MoonContractObjective row)
        {
            if (!string.IsNullOrEmpty(row.Key))
                return row.Key.GetHashCode();
            string text = row.Text ?? string.Empty;
            int end = text.LastIndexOf(StatusValueSeparator, StringComparison.Ordinal);
            if (end < 0)
                end = text.Length;
            unchecked
            {
                int hash = 17;
                for (int i = 0; i < end; i++)
                    hash = hash * 31 + text[i];
                return hash;
            }
        }

        /// <summary>
        /// Shows the staged status block. A change of its lines' identity (a line added, removed or renamed, the voided
        /// line appearing) cross-fades over TextSwapFadeDuration when <paramref name="crossFade"/>; a value-only change
        /// (a countdown's digits) swaps in place. A theme's card draws none.
        /// </summary>
        private void ShowStatusBlock(bool crossFade)
        {
            if (_statusText == null || !StackStyled)
                return;
            bool identityChanged = _statusIdentity != _statusShownIdentity;
            _statusShownBlock = _statusBlock;
            _statusShownIdentity = _statusIdentity;
            if (_statusFadeCoroutine != null)
            {
                // A running fade lands on the newest block: before its swap it reads this one; after it, this one shows now.
                if (_statusFadeSwapped)
                    _statusText.text = _statusShownBlock;
                return;
            }
            if (crossFade && identityChanged && isActiveAndEnabled)
            {
                StartStatusFade(TextSwapFadeDuration * .5f, TextSwapFadeDuration * .5f);
                return;
            }
            _statusText.text = _statusShownBlock;
            _statusText.alpha = 1f;
        }

        /// <summary>The arrival: the staged status block fades in over TextSwapFadeDuration as the main row starts typing.</summary>
        private void FadeInStatusBlock()
        {
            if (_statusText == null || !StackStyled)
                return;
            StopStatusFade();
            _statusShownBlock = _statusBlock;
            _statusShownIdentity = _statusIdentity;
            if (_statusShownBlock.Length == 0 || !isActiveAndEnabled)
            {
                _statusText.text = _statusShownBlock;
                _statusText.alpha = 1f;
                return;
            }
            _statusText.alpha = 0f;
            StartStatusFade(0f, TextSwapFadeDuration);
        }

        // A fade that ends inside StartCoroutine (nothing to fade) must not be left looking like a running one.
        private void StartStatusFade(float outSeconds, float inSeconds)
        {
            _statusFadeRunning = true;
            Coroutine fade = StartCoroutine(FadeStatusSwap(outSeconds, inSeconds));
            _statusFadeCoroutine = _statusFadeRunning ? fade : null;
        }

        private IEnumerator FadeStatusSwap(float outSeconds, float inSeconds)
        {
            _statusFadeSwapped = false;
            float from = _statusText.alpha;
            if (_statusText.text.Length > 0)
            {
                for (float elapsed = 0f; elapsed < outSeconds;)
                {
                    elapsed += Time.unscaledDeltaTime;
                    _statusText.alpha = Mathf.Lerp(from, 0f, Mathf.Clamp01(elapsed / outSeconds));
                    yield return null;
                    // The card can go with its scene mid-fade.
                    if (_statusText == null) { EndStatusFade(); yield break; }
                }
            }
            _statusText.text = _statusShownBlock;
            _statusFadeSwapped = true;
            if (_statusShownBlock.Length > 0)
            {
                for (float elapsed = 0f; elapsed < inSeconds;)
                {
                    elapsed += Time.unscaledDeltaTime;
                    _statusText.alpha = Mathf.Lerp(0f, 1f, Mathf.Clamp01(elapsed / inSeconds));
                    yield return null;
                    if (_statusText == null) { EndStatusFade(); yield break; }
                }
            }
            _statusText.alpha = 1f;
            EndStatusFade();
        }

        private void EndStatusFade()
        {
            _statusFadeRunning = false;
            _statusFadeCoroutine = null;
        }

        /// <summary>A stopped fade leaves its block shown at full alpha.</summary>
        private void StopStatusFade()
        {
            if (_statusFadeCoroutine == null)
                return;
            StopCoroutine(_statusFadeCoroutine);
            EndStatusFade();
            if (_statusText == null)
                return;
            _statusText.text = _statusShownBlock;
            _statusText.alpha = 1f;
        }

        /// <summary>Empties the status lines, staged and shown, and stops their fade.</summary>
        private void ClearStatusText()
        {
            StopStatusFade();
            _statusBlock = string.Empty;
            _statusIdentity = 0;
            _statusShownBlock = string.Empty;
            _statusShownIdentity = 0;
            _statusBlockHeight = 0f;
            if (_statusText == null)
                return;
            _statusText.text = string.Empty;
            _statusText.alpha = 1f;
        }

        /// <summary>The stack's inks from the card ink: Awake, every preset change and HUD theme switch, never per frame.</summary>
        private void RebuildCardInks() => _cardInks = ContractUiTheme.StackInks();

        /// <summary>
        /// StatusText: a child of ObjectiveText, so a theme that hides the body hides it too, laid out from the body's
        /// top-left (<see cref="LayoutStatusText"/>) and as wide as the body, so it wraps at the card's text room.
        /// </summary>
        private void BuildStatusText()
        {
            var statusGo = new GameObject("StatusText", typeof(RectTransform));
            statusGo.transform.SetParent(_objectiveRect, false);
            _statusText = statusGo.AddComponent<TextMeshProUGUI>();
            _statusText.fontSize = StatusFontSize;
            _statusText.fontStyle = FontStyles.Normal;
            // The composer's colour tags carry every line's ink.
            _statusText.color = Color.white;
            _statusText.alignment = TextAlignmentOptions.TopLeft;
            _statusText.enableWordWrapping = true;
            _statusText.overflowMode = TextOverflowModes.Overflow;
            _statusText.richText = true;
            _statusText.raycastTarget = false;
            _statusText.text = string.Empty;
            _statusRect = _statusText.rectTransform;
            _statusRect.anchorMin = new Vector2(0f, 1f);
            _statusRect.anchorMax = Vector2.one;
            _statusRect.pivot = new Vector2(0f, 1f);
            _statusRect.offsetMin = Vector2.zero;
            _statusRect.offsetMax = Vector2.zero;
            AssignVanillaFont(_statusText);
            EndStatusFade();
            _statusBlock = string.Empty;
            _statusIdentity = 0;
            _statusShownBlock = string.Empty;
            _statusShownIdentity = 0;
            _mainBlockHeight = 0f;
            _statusBlockHeight = 0f;
        }

        /// <summary>
        /// The stack styles' size: every drawn line measured unwrapped (TMP's preferred width of each composed block is
        /// its widest line, indent included), the widest through the width rule, then every height at that width with
        /// wrap. The title is measured at its docked size behind the icon, and a sections-only card draws its
        /// sections alone.
        /// </summary>
        private Vector2 MeasureStackCardSize(string objectiveText, bool compact, in ContractHudCardMetrics metrics)
        {
            string body = objectiveText ?? string.Empty;
            bool bodyShown = !_sectionsOnly;
            bool status = bodyShown && _statusText != null && _statusBlock.Length > 0;
            float widest = WidestSubLine();
            if (bodyShown)
            {
                float title = MeasureDockedTitleWidth();
                widest = Mathf.Max(widest, ContractHudCardStackComposer.LineExtent(ContractHudStackLine.Title, title));
                widest = Mathf.Max(widest, _objectiveText.GetPreferredValues(body, UnwrappedExtent, UnwrappedExtent).x);
                if (status)
                    widest = Mathf.Max(widest, _statusText.GetPreferredValues(_statusBlock, UnwrappedExtent, UnwrappedExtent).x);
            }
            float width = _widthTracker.Next(widest, metrics.SidePadding);
            float room = ContractHudCardWidth.TextRoom(width, metrics.SidePadding, 0f);
            RemeasureSideHeights(room);
            _mainBlockHeight = bodyShown ? _objectiveText.GetPreferredValues(body, room, UnwrappedExtent).y : 0f;
            _statusBlockHeight = status ? _statusText.GetPreferredValues(_statusBlock, room, UnwrappedExtent).y : 0f;
            float sections = SideSectionHeight;
            if (_sectionsOnly)
                return new Vector2(width, ContractHudSideSectionLayout.SectionsOnlyHeight(metrics.BottomPadding, sections));
            float bodyHeight = _mainBlockHeight + (_statusBlockHeight > 0f ? StatusBlockGap + _statusBlockHeight : 0f);
            return new Vector2(width, ContractHudArrival.DockedHeight(bodyHeight,
                compact ? metrics.CompactMinHeight : metrics.MinHeight, metrics.TopPadding, metrics.TitleHeight,
                metrics.TitleGap, metrics.BottomPadding, sections));
        }

        /// <summary>The title's width at its docked size, whatever size the header pose holds it at now.</summary>
        private float MeasureDockedTitleWidth()
        {
            if (_titleText == null)
                return 0f;
            float size = _titleText.fontSize;
            float width = _titleText.GetPreferredValues(_titleText.text, 2000f, 100f).x;
            return size > 0f ? width * (DockedTitleFontSize / size) : width;
        }

        /// <summary>The widest line of every section that takes room, from its text's last measurement.</summary>
        private float WidestSubLine()
        {
            float widest = 0f;
            for (int i = 0; i < _sideSlots.Length; i++)
                if (SideSlotHeight(i) > 0f && _sideSlots[i].ContentWidth > widest)
                    widest = _sideSlots[i].ContentWidth;
            return widest;
        }

        /// <summary>
        /// The width a sections-only card opens its first reveal at: unthemed, the sections' texts are built first
        /// and the width rule fits them, so the card never opens at the previous card's width; a theme's card keeps 500.
        /// </summary>
        private float MeasureSectionsOnlyOpeningWidth()
        {
            if (!StackStyled)
                return CurrentCardWidth;
            RebuildDirtySideText();
            return MeasureStackCardSize(string.Empty, compact: true, CardMetrics).x;
        }

        /// <summary>
        /// The body and section texts' right inset. Unthemed they keep the measured card's text room while a width tween
        /// runs, so a widening card never re-wraps its new text mid-tween; a theme's card follows its frame.
        /// </summary>
        private float BodyRightInset(float cardWidth)
        {
            float pad = CardMetrics.SidePadding;
            return StackStyled ? pad + cardWidth - _widthTracker.Current : pad;
        }

        /// <summary>StatusText sits StatusBlockGap under the main row(s)' measured height, as tall as its measured block.</summary>
        private void LayoutStatusText()
        {
            if (_statusRect == null)
                return;
            float top = _mainBlockHeight + StatusBlockGap;
            _statusRect.offsetMin = new Vector2(0f, -(top + _statusBlockHeight));
            _statusRect.offsetMax = new Vector2(0f, -top);
        }

        private void StoreStackLayout(Vector2 size)
        {
            ContractHudCardMetrics metrics = CardMetrics;
            _stackLayout.Width = size.x;
            _stackLayout.Height = size.y;
            _stackLayout.InnerLeft = metrics.SidePadding;
            _stackLayout.InnerRight = size.x - metrics.SidePadding;
            if (_sectionsOnly)
            {
                _stackLayout.TitleTop = 0f;
                _stackLayout.TitleBottom = 0f;
                _stackLayout.MainTop = 0f;
                _stackLayout.MainBottom = 0f;
            }
            else
            {
                _stackLayout.TitleTop = metrics.TopPadding;
                _stackLayout.TitleBottom = metrics.TopPadding + metrics.TitleHeight;
                _stackLayout.MainTop = _stackLayout.TitleTop;
                _stackLayout.MainBottom = _stackLayout.TitleBottom + metrics.TitleGap + _mainBlockHeight
                    + (_statusBlockHeight > 0f ? StatusBlockGap + _statusBlockHeight : 0f);
            }
            for (int i = 0; i < SideSlotCount; i++)
            {
                float top = 0f;
                float bottom = 0f;
                if (_sideHeights[i] > 0f && SideSlotShown(i))
                {
                    bottom = size.y - ContractHudSideSectionLayout.SectionBottom(metrics.BottomPadding, _sideHeights, i);
                    top = bottom - _sideHeights[i] + SideSectionTopPadding;
                }
                _stackLayout.SetSub(i, top, bottom);
            }
            LayoutTitleRule();
        }

        /// <summary>Minimal's rule: <see cref="ContractHudCardMetrics.RuleOffset"/> under the title box, across the inner width.</summary>
        private void LayoutTitleRule()
        {
            if (_titleRuleRect == null)
                return;
            _titleRuleRect.anchoredPosition = new Vector2(_stackLayout.InnerLeft,
                -(_stackLayout.TitleBottom + ContractHudCardMetrics.RuleOffset));
            _titleRuleRect.sizeDelta = new Vector2(Mathf.Max(0f, _stackLayout.InnerRight - _stackLayout.InnerLeft),
                ContractHudCardMetrics.RuleThickness);
        }

        /// <summary>
        /// The settle frame, once the arrival docked and laid out at its measured destination
        /// (<see cref="_stackLayout"/> is final). The whole instruction appears in one fade. Minimal and Bracket
        /// flicker once, then (<see cref="ContractHudStyleMotion.ChromeStartDelay"/>) draw the rule or build the bracket
        /// (<see cref="TickStyleChrome"/>).
        /// </summary>
        private void OnCardSettled(bool direct)
        {
            _objectiveText.alpha = ContractHudArrival.ContentVisible(_isSettled) ? 1f : 0f;
            _objectiveText.maxVisibleCharacters = 0;
            if (direct)
            {
                StartStyleChrome(Time.unscaledTime - 1f);
                return;
            }
            float settledAt = Time.unscaledTime;
            if (!ContractHudStyleMotion.FlickersOnSettle(_presentation))
                return;
            _flickerStart = settledAt;
            _chromeStartAt = settledAt + ContractHudStyleMotion.ChromeStartDelay(_presentation);
        }

        /// <summary>
        /// A fading Hide. One coroutine in <see cref="_fadeCoroutine"/>, so every existing stop still ends it:
        /// <see cref="FadeOut"/> plays the style's hide chrome (<see cref="PlayHideChrome"/>) before the 0.5 s fade.
        /// </summary>
        private void BeginHideFade() => _fadeCoroutine = StartCoroutine(FadeOut());

        /// <summary>
        /// Before the fade, Bracket collapses every drawn segment to its centre
        /// (<see cref="ContractHudStyleMotion.BracketCollapseSeconds"/>), then Minimal and Bracket flicker once
        /// (<see cref="ContractHudStyleMotion.FlickerSeconds"/>), over <see cref="ContractHudStyleMotion.HideDelayBeforeFade"/>
        /// in all; a Bracket card with no segment drawn skips the collapse's wait. Framed and a theme's card go straight
        /// to the fade. A card destroyed with its scene ends it early. Pumped by FadeOut, so stopping the fade stops it too.
        /// </summary>
        private IEnumerator PlayHideChrome()
        {
            ContractCardPresentation style = _presentation;
            if (!ContractHudStyleMotion.FlickersOnSettle(style))
                yield break;
            float now = Time.unscaledTime;
            float delay = ContractHudStyleMotion.HideDelayBeforeFade(style);
            if (style == ContractCardPresentation.Bracket && !CollapseBracketSegments(now))
                delay -= ContractHudStyleMotion.BracketCollapseSeconds;
            // The flicker closes the delay.
            float flickerAt = now + Mathf.Max(0f, delay - ContractHudStyleMotion.FlickerSeconds);
            float end = now + delay;
            while (Time.unscaledTime < flickerAt && _canvasGroup != null)
                yield return null;
            if (_canvasGroup == null)
                yield break;
            _flickerStart = flickerAt;
            while (Time.unscaledTime < end && _canvasGroup != null)
                yield return null;
            CancelFlicker();
        }

        /// <summary>Starts every drawn segment's collapse; true when one was drawn.</summary>
        private bool CollapseBracketSegments(float now)
        {
            bool drawn = _mainSegment.Visible;
            _mainSegment.Collapse(now);
            for (int i = 0; i < _subSegments.Length; i++)
            {
                drawn |= _subSegments[i].Visible;
                _subSegments[i].Collapse(now);
            }
            return drawn;
        }

        /// <summary>
        /// The chrome nodes, built with every shell as children of ContractCard (so a theme's restyle of the
        /// stock nodes never reaches them), reset and coloured; <see cref="ApplyChromeNodeActivity"/> picks the active ones.
        /// </summary>
        private void BuildStyleChrome()
        {
            _titleRule = ContractHudStyleGraphics.Create<ContractHudRuleGraphic>(_cardRect, "TitleRule");
            _titleRule.Thickness = ContractHudCardMetrics.RuleThickness;
            _titleRuleRect = _titleRule.rectTransform;
            _titleRuleRect.anchorMin = _titleRuleRect.anchorMax = new Vector2(0f, 1f);
            _titleRuleRect.pivot = new Vector2(0f, 1f);
            _mainBracket = CreateBracketGraphic("BracketMain");
            for (int i = 0; i < _subBrackets.Length; i++)
                _subBrackets[i] = CreateBracketGraphic(SubBracketNames[i]);
            RefreshChromeAccent();
            ResetStyleChrome();
        }

        /// <summary>A segment's graphic spans the whole card, so its Centre and HalfSpan read in card units down from the top edge.</summary>
        private ContractHudBracketGraphic CreateBracketGraphic(string name)
        {
            var bracket = ContractHudStyleGraphics.Create<ContractHudBracketGraphic>(_cardRect, name);
            bracket.LineThickness = ContractHudStyleMotion.BracketLineUnits;
            bracket.EndTickLength = ContractHudStyleMotion.BracketEndTickUnits;
            RectTransform rect = bracket.rectTransform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            return bracket;
        }

        /// <summary>The rule lives only in Minimal and the segments only in Bracket; a theme's card and Framed have none.</summary>
        private void ApplyChromeNodeActivity()
        {
            SetChromeNodeActive(_titleRule, _presentation == ContractCardPresentation.Minimal);
            bool bracket = _presentation == ContractCardPresentation.Bracket;
            SetChromeNodeActive(_mainBracket, bracket);
            for (int i = 0; i < _subBrackets.Length; i++)
                SetChromeNodeActive(_subBrackets[i], bracket);
        }

        private static void SetChromeNodeActive(Graphic graphic, bool active)
        {
            if (graphic != null && graphic.gameObject.activeSelf != active)
                graphic.gameObject.SetActive(active);
        }

        /// <summary>
        /// The chrome at rest and empty: no flicker (alpha factor 1, offset 0), no rule, every segment hidden, no build
        /// waiting, and the nodes the presentation keeps active.
        /// </summary>
        private void ResetStyleChrome()
        {
            CancelFlicker();
            _chromeStartAt = float.NaN;
            _ruleDrawStart = float.NaN;
            _chromeLive = false;
            if (_titleRule != null)
                _titleRule.Fill = 0f;
            _mainSegment.Reset();
            PushSegment(_mainSegment, _mainBracket);
            for (int i = 0; i < _subSegments.Length; i++)
            {
                _subSegments[i].Reset();
                PushSegment(_subSegments[i], _subBrackets[i]);
            }
            ApplyChromeNodeActivity();
        }

        /// <summary>
        /// A fading hide keeps the drawn chrome for its collapse and flicker (PlayHideChrome): only a running flicker
        /// ends, a waiting build is dropped and no side block builds a segment any more.
        /// </summary>
        private void HoldStyleChromeForHide()
        {
            CancelFlicker();
            _chromeStartAt = float.NaN;
            _chromeLive = false;
        }

        /// <summary>
        /// The chrome's start: Minimal draws its rule under a contract's title, Bracket builds the main block's segment,
        /// and from now on every shown side block builds its own (<see cref="TickBracket"/>). A sections-only card has
        /// no title or main block, so only its side blocks draw.
        /// </summary>
        private void StartStyleChrome(float at)
        {
            _chromeStartAt = float.NaN;
            _chromeLive = true;
            if (_sectionsOnly)
                return;
            if (_presentation == ContractCardPresentation.Minimal)
                _ruleDrawStart = at;
            else if (_presentation == ContractCardPresentation.Bracket)
                _mainSegment.Begin(at);
        }

        /// <summary>A live presentation change on a resting card: the new chrome draws at once, with no flicker.</summary>
        private void RestartStyleChrome()
        {
            if (_isShowing && _isSettled)
                StartStyleChrome(Time.unscaledTime);
        }

        /// <summary>
        /// Update, before the card mode writes its alpha. The flicker, the settle chrome's start, the rule's draw and,
        /// in Bracket, every segment. Allocates nothing; idle it is a few compares.
        /// </summary>
        private void TickStyleChrome()
        {
            float now = Time.unscaledTime;
            TickFlicker(now);
            if (now >= _chromeStartAt)
                StartStyleChrome(_chromeStartAt);
            if (!float.IsNaN(_ruleDrawStart) && _titleRule != null)
            {
                float fill = ContractHudStyleMotion.RuleFill(now - _ruleDrawStart);
                _titleRule.Fill = fill;
                if (fill >= 1f)
                    _ruleDrawStart = float.NaN;
            }
            if (_presentation == ContractCardPresentation.Bracket && _mainBracket != null)
                TickBracket(now);
        }

        /// <summary>
        /// Bracket, every frame: each block's span from <see cref="_stackLayout"/> (the main block, then each shown side
        /// slot), neighbours joined <see cref="ContractHudStyleMotion.BracketSegmentGapUnits"/> apart, then every segment
        /// stepped toward its span (a moved span re-spans by itself) and pushed to its graphic. A side block that starts
        /// fading or leaves collapses its segment; one shown on a live card with no reveal of its own builds one (a reveal
        /// builds it in RevealSideSection).
        /// </summary>
        private void TickBracket(float now)
        {
            int above = -1;
            for (int block = 0; block <= SideSlotCount; block++)
            {
                float top = block == 0 ? _stackLayout.MainTop : _stackLayout.SubTop(block - 1);
                float bottom = block == 0 ? _stackLayout.MainBottom : _stackLayout.SubBottom(block - 1);
                _segmentTops[block] = top;
                _segmentBottoms[block] = bottom;
                if (!(bottom > top))
                    continue;
                if (above >= 0)
                    ContractHudStyleMotion.BracketJoin(_segmentBottoms[above], top,
                        out _segmentBottoms[above], out _segmentTops[block]);
                above = block;
            }
            StepSegment(_mainSegment, _mainBracket, now, 0);
            for (int i = 0; i < _subSegments.Length; i++)
            {
                ContractHudBracketSegment segment = _subSegments[i];
                bool live = _stackLayout.SubShown(i) && _sideSections[i].Stage != ContractHudSideStage.Fading;
                if (!live)
                    segment.Collapse(now);
                else if (_chromeLive && _isShowing && !segment.Visible && !SideRevealUnderway(i))
                    segment.Begin(now);
                StepSegment(segment, _subBrackets[i], now, i + 1);
            }
        }

        private void StepSegment(ContractHudBracketSegment segment, ContractHudBracketGraphic graphic, float now, int block)
        {
            float top = _segmentTops[block];
            float bottom = _segmentBottoms[block];
            segment.Step(now, (top + bottom) * .5f, (bottom - top) * .5f);
            PushSegment(segment, graphic);
        }

        private static void PushSegment(ContractHudBracketSegment segment, ContractHudBracketGraphic graphic)
        {
            if (graphic == null)
                return;
            graphic.Centre = segment.Centre;
            graphic.HalfSpan = segment.HalfSpan;
            graphic.EndTicks = segment.EndTicksVisible;
        }

        private void TickFlicker(float now)
        {
            if (float.IsNaN(_flickerStart))
                return;
            float seconds = now - _flickerStart;
            if (seconds >= ContractHudStyleMotion.FlickerSeconds)
            {
                CancelFlicker();
                return;
            }
            SetFlicker(ContractHudStyleMotion.FlickerAlpha(seconds), ContractHudStyleMotion.FlickerOffset(seconds));
        }

        /// <summary>Ends or interrupts the flicker: the card's alpha factor back to 1 and its blip back to 0.</summary>
        private void CancelFlicker()
        {
            _flickerStart = float.NaN;
            SetFlicker(1f, 0f);
        }

        /// <summary>
        /// The flicker multiplies the mode group's alpha and shifts the card by its blip. The shift moves whatever
        /// position the card holds by the change, so it rides on the settled, intro or hiding position alike.
        /// </summary>
        private void SetFlicker(float alpha, float offset)
        {
            if (offset != _flickerOffset)
            {
                if (_cardRect != null)
                    _cardRect.anchoredPosition += new Vector2(offset - _flickerOffset, 0f);
                _flickerOffset = offset;
            }
            if (alpha != _flickerAlpha)
            {
                _flickerAlpha = alpha;
                WriteModeGroupAlpha();
            }
        }

        /// <summary>
        /// The card ink on every chrome node: the vitals-matched ink under Vanilla (the palette accent under a recolour
        /// preset), the clock ink under Hairline. Each theme pass, colour preset change and HUD theme switch.
        /// </summary>
        private void RefreshChromeAccent()
        {
            _chromeAccent = ContractUiTheme.HudAccent;
            if (_titleRule != null)
                _titleRule.color = _chromeAccent;
            for (int i = 0; i < _subBrackets.Length; i++)
                if (_subBrackets[i] != null)
                    _subBrackets[i].color = _chromeAccent;
            ApplyMainBracketColour();
        }

        /// <summary>
        /// Bracket draws no frame, so its main segment carries the frame's row-cue glow: the accent blended toward white
        /// on a completion or the danger colour on a failure by the frame's own amount, at the accent's opacity.
        /// </summary>
        private void ApplyMainBracketColour()
        {
            if (_mainBracket == null)
                return;
            Color colour = _chromeAccent;
            if (_cardGlow > 0f)
            {
                colour = Color.Lerp(_chromeAccent, _cardGlowFailure ? ContractUiTheme.Danger : ContractUiTheme.White,
                    _cardGlow * ContractHudRowFeedback.GlowStrength);
                colour.a = _chromeAccent.a;
            }
            _mainBracket.color = colour;
        }
    }
}
