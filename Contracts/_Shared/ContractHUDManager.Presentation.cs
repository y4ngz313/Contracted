using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using Y4NGZCompany.Experience.UITheme;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts._Shared
{
    internal partial class ContractHUDManager
    {
        private ContractHudLineArt _contractIcon;
        private ContractHudLineArt _objectiveMarks;
        private RectTransform _iconRect;
        private MoonContractObjective? _activeObjective;
        // The live title is struck and dimmed for the departed Shadow Raid drive.
        // Set with the title text (ApplyLiveTitle), cleared with the presentation; ApplyTheme tints by it.
        private bool _titleStruck;
        private bool _presentationBusy;
        private float _headerExpansion;

        private void BuildPresentationArt(Transform parent)
        {
            var icon = new GameObject("ContractIcon", typeof(RectTransform));
            icon.transform.SetParent(parent, false);
            _contractIcon = icon.AddComponent<ContractHudLineArt>();
            _contractIcon.raycastTarget = false;
            _contractIcon.color = ContractUiTheme.Role(ContractUiTheme.CardLook.TextRole);
            _iconRect = _contractIcon.rectTransform;
            var marks = new GameObject("ObjectiveCheckboxes", typeof(RectTransform));
            marks.transform.SetParent(_objectiveRect, false);
            _objectiveMarks = marks.AddComponent<ContractHudLineArt>();
            _objectiveMarks.raycastTarget = false;
            _objectiveMarks.color = ContractUiTheme.Role(ContractUiTheme.CardLook.TextRole);
            _objectiveMarks.ObjectiveText = _objectiveText;
            var rect = _objectiveMarks.rectTransform;
            rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero; rect.offsetMax = Vector2.zero;
        }

        private void ClearArrivalReveal()
        {
            if (_arrivalMask != null)
            {
                _arrivalMask.enabled = false;
                _arrivalMask.padding = Vector4.zero;
            }
            if (_arrivalFlashing)
            {
                _arrivalFlashing = false;
                ApplyTheme();
            }
        }

        private static bool DirectArrival => HudPresentationPreferences.ReduceMotion ||
            ContractsBootstrap.ContractCardReducedMotion?.Value == true;

        // A restyle or interruption during the flight goes straight to the latest card.
        // No later layout pass or wake replays a consumed introduction.
        private bool ContinueArrival(HudSurfaceAttachment owner) =>
            ReferenceEquals(owner, _themeBinding.Card.Attachment) && !DirectArrival && CardAudioVisible()
            && GameplayUiVisibility.IsVisible;

        private IEnumerator FlyToDocked(Vector2 targetSize, HudSurfaceAttachment owner)
        {
            var start = new ContractHudArrivalGeometry(_cardRect.anchoredPosition.x, _cardRect.anchoredPosition.y,
                _cardRect.localScale.x, _cardRect.sizeDelta.x, _cardRect.sizeDelta.y, 1f);
            float elapsed = 0f;
            while (elapsed < ContractHudArrival.FlightSeconds && ContinueArrival(owner))
            {
                elapsed += Time.unscaledDeltaTime;
                Vector2 targetPosition = GetMotionAdjustedSettledPosition();
                _arrivalDockedHeight = ArrivalDockedHeight();
                var end = new ContractHudArrivalGeometry(targetPosition.x, targetPosition.y,
                    SettledScale, targetSize.x, _arrivalDockedHeight, 0f);
                ContractHudArrivalGeometry frame = ContractHudArrival.Flight(in start, in end, elapsed);
                _cardRect.anchoredPosition = new Vector2(frame.X, frame.Y);
                _cardRect.localScale = Vector3.one * frame.Scale;
                _headerExpansion = frame.HeaderPose;
                ApplyCardLayout(new Vector2(frame.Width, frame.Height));
                // Land in this same coroutine step as the final layout: Update must not
                // change a section between the sampled destination and the settled handoff.
                if (elapsed < ContractHudArrival.FlightSeconds) yield return null;
            }
        }

        private void DockCard(Vector2 targetSize, bool direct)
        {
            _headerExpansion = 0f;
            _isCompact = true;
            _cardRect.localScale = Vector3.one * SettledScale;
            // Docking is the sole body-visibility handoff. Refresh the in-card sections from their
            // real sources now (not the 0.1 s poll cache), then relayout at the measured destination.
            _arrivalState = _arrivalState.Dock();
            TickSideSection(forcePoll: true);
            _arrivalDockedHeight = ArrivalDockedHeight();
            ApplyCardLayout(new Vector2(targetSize.x, _arrivalDockedHeight));
            OnCardSettled(direct);
            UpdateAlertBelt();
            _arrivalBeltReserved = false;
            _cardRect.anchoredPosition = GetMotionAdjustedSettledPosition();
            UpdateReservedPromptTop();
            // The docked layout, once; the flight frames above never refresh a theme.
            _themeBinding.RefreshLayout();
        }

        private void ResetPresentation(bool keepChrome = false)
        {
            _activeObjective = null;
            _titleStruck = false;
            _presentationBusy = false;
            _headerExpansion = 0f;
            // A pending provisional re-measure belongs to the card this reset ends.
            _cardHeightProvisional = false;
            if (_objectiveMarks != null) _objectiveMarks.CheckProgress = 1f;
            ResetRowCues();
            // A status fade (arrival fade-in or cross-fade) never outlives its card's presentation.
            StopStatusFade();
            // The style chrome (flicker, rule, segments) resets with its card; a fading hide keeps what is drawn
            // for its collapse and flicker, and FadeOut resets it at the end.
            if (keepChrome)
                HoldStyleChromeForHide();
            else
                ResetStyleChrome();
            // Every hide (round reset and scene load included) and arrival
            // (re)start passes here, so an attached theme drops an intro still running to its docked
            // rest pose. The seconds are ignored; unthemed, nothing is called.
            _themeBinding.PlayCard(HudMotionCue.Hide);
        }

        private void SelectContractIcon()
        {
            if (_contractIcon == null) return;
            _contractIcon.gameObject.SetActive(true);
            _contractIcon.Icon = _displayedContract switch
            {
                MoonContractType.Survey => ContractHudLineArt.Shape.Beacon,
                MoonContractType.BlackoutAudit => ContractHudLineArt.Shape.Bolt,
                MoonContractType.LguDefusal => ContractHudLineArt.Shape.Warning,
                MoonContractType.PestControl or MoonContractType.LguExtermination => ContractHudLineArt.Shape.Target,
                MoonContractType.Whistleblower or MoonContractType.LguDataRetrieval => ContractHudLineArt.Shape.Document,
                MoonContractType.ContainmentBreach or MoonContractType.LguExorcism => ContractHudLineArt.Shape.Shield,
                _ => ContractHudLineArt.Shape.Case
            };
            _contractIcon.SetVerticesDirty();
        }

        private void ApplyHeaderPose(float expansion)
        {
            if (_titleText == null || _cardRect == null) return;
            _headerExpansion = expansion;
            float width = _cardRect.sizeDelta.x;
            _titleText.fontSize = Mathf.Lerp(32f, 46f, expansion);
            float titleWidth = _titleText.GetPreferredValues(_titleText.text, 2000f, 100f).x;
            float iconSize = Mathf.Lerp(36f, 58f, expansion);
            // A theme's card keeps the legacy header (20 in, 14 to the title, 18 right, 110 reserved beside the
            // title); the stack styles inset by their side padding with the width rule's 8-unit icon gap, so a title
            // the card was widened for never shrinks.
            bool legacy = !StackStyled;
            ContractHudCardMetrics metrics = CardMetrics;
            float pad = metrics.SidePadding;
            float iconGap = legacy ? 14f : ContractHudCardStackComposer.TitleIconGapUnits;
            float titleRoom = legacy ? width - 110f : width - 2f * pad - (iconSize + iconGap);
            // Long contract names fit the intro header without leaking outside the frame.
            if (titleWidth > titleRoom)
            {
                _titleText.fontSize *= titleRoom / titleWidth;
                titleWidth = titleRoom;
            }
            float groupLeft = Mathf.Max(pad, (width - titleWidth - iconSize - (legacy ? 20f : iconGap)) * .5f);
            float left = Mathf.Lerp(pad, groupLeft, expansion);
            float top = Mathf.Lerp(metrics.TopPadding, (_cardRect.sizeDelta.y - iconSize) * .5f, expansion);
            if (_iconRect != null)
            {
                _iconRect.anchorMin = _iconRect.anchorMax = new Vector2(0f, 1f);
                _iconRect.pivot = new Vector2(0f, 1f);
                _iconRect.anchoredPosition = new Vector2(left, -top);
                _iconRect.sizeDelta = Vector2.one * iconSize;
            }
            _titleRect.anchorMin = _titleRect.anchorMax = new Vector2(0f, 1f);
            _titleRect.pivot = new Vector2(0f, 1f);
            float titleLeft = left + iconSize + iconGap;
            _titleRect.anchoredPosition = new Vector2(titleLeft, -(top + 2f));
            _titleRect.sizeDelta = new Vector2(width - titleLeft - (legacy ? 18f : pad), Mathf.Max(60f, iconSize));
        }

        private IEnumerator WaitForVanillaTimeArrival()
        {
            // QuotaAppear (3.383 seconds in vanilla) drives the time/quota introduction.
            // The landing hook already runs after it in vanilla; this also respects modded
            // duration and delayed animator evaluation without adding another fixed delay.
            yield return null;
            float waited = 0f;
            while (waited < 12f)
            {
                var hud = HUDManager.Instance;
                var animator = hud != null ? hud.quotaAnimator : null;
                if (animator == null || !animator.isActiveAndEnabled || animator.runtimeAnimatorController == null)
                    yield break;
                var current = animator.GetCurrentAnimatorStateInfo(0);
                bool arriving = current.IsName("QuotaAppear") && current.normalizedTime < 1f;
                if (animator.IsInTransition(0))
                    arriving |= animator.GetNextAnimatorStateInfo(0).IsName("QuotaAppear");
                if (!arriving) yield break;
                waited += Time.unscaledDeltaTime;
                yield return null;
            }
        }

        private IEnumerator AnimateApprovedArrival()
        {
            ResetPresentation();
            _isShowing = true; _arrivalState = _arrivalState.Begin(); _isCompact = false;
            _arrivalDockedHeight = 0f;
            _arrivalBaseHeight = 0f;
            _arrivalBeltReserved = false;
            _canvasGroup.alpha = 0f;
            _objectiveText.text = string.Empty;
            // Hold the status lines with the main row until the title docks.
            ClearStatusText();
            _objectiveText.alpha = ContractHudArrival.ContentVisible(_isSettled) ? 1f : 0f;
            _objectiveText.maxVisibleCharacters = int.MaxValue;
            _alertBelt.Hide();
            _titleText.text = BuildLiveTitle();
            // The intro starts with the title alone; the rows follow once they are measured.
            _cardSource.ClearStaged();
            PublishCardSource();
            SelectContractIcon();
            ApplyTheme();
            _headerExpansion = 1f;
            // B7-F4: clamp intro scale slightly on long titles (e.g. CONTAINMENT BREACH) so the
            // title banner never collides with the right-hand control tips.
            string introTitle = _titleText != null ? _titleText.text : string.Empty;
            float clampedIntroScale = introTitle != null && introTitle.Length >= 15
                ? Mathf.Min(ContractHudArrival.IntroScale, 1.18f)
                : ContractHudArrival.IntroScale;
            _cardRect.localScale = Vector3.one * clampedIntroScale;
            ApplyCardLayout(new Vector2(ContractHudArrival.IntroWidth, ContractHudArrival.IntroHeight));
            _themeBinding.RefreshLayout();
            _cardRect.anchoredPosition = GetCenteredPosition();
            yield return WaitForVanillaTimeArrival();

            // Let an initial menu or HUD takeover clear before sampling the first objective.
            // A disabled card still hydrates silently so turning it back on never replays the cue.
            while (!CardModeHidesLiveCard && (!ShouldPresent() || !GameplayUiVisibility.IsVisible))
                yield return null;
            WakeCardMode(snap: true);
            // Measure the FIRST pending objective at its final docked width before revealing
            // the intro. The same measurement serves later live/objective-advance layouts.
            var arrivalRows = GetPresentedObjectives();
            _activeObjective = ContractHudObjectivePresentation.Select(arrivalRows);
            // Unthemed, the stack's main row(s), its status lines staged for the typing; a theme's card keeps the
            // legacy merged body.
            bool stack = StackStyled;
            string objective = stack ? ComposeStackBody(arrivalRows) : BuildLiveObjectiveText(arrivalRows);
            _cardSource.Step = ContractHudCardRows.Live(_displayedContract, arrivalRows, _cardSource.Rows);
            PublishCardSource();
            // Seed the mode so a change during arrival wakes the card.
            ObserveCardModeContent(arrivalRows);
            if (stack)
            {
                // The stack measures its sections in the form the reserved belt gives them, so it collects the
                // destination segments (without activating the strip) before measuring.
                UpdateAlertBelt();
                _arrivalBeltReserved = _beltSegments.Count > 0;
                SyncSubCompaction();
            }
            Vector2 dockedSize = MeasureStockCardSize(objective, compact: true);
            _arrivalBaseHeight = dockedSize.y - SideSectionHeight;
            _arrivalDockedHeight = ArrivalDockedHeight();
            _sideAppliedHeight = SideSectionHeight;
            if (!stack)
            {
                // Collect the destination segments without activating the strip before docking.
                UpdateAlertBelt();
                _arrivalBeltReserved = _beltSegments.Count > 0;
            }

            HudSurfaceAttachment owner = _themeBinding.Card.Attachment;
            bool visor = owner != null && HudThemePackages.Active?.Theme == HudTheme.Immersive;
            bool centered = ContractHudArrival.CenterTitle(DirectArrival, visor, CardModeHidesLiveCard);
            // Start playback on the first visible wipe, rail pulse or direct fade. Waiting for
            // the instruction to settle adds the entire flight plus the mixer's latency.
            if (CardAudioVisible() && GameplayUiVisibility.IsVisible)
                ContractHudAudio.PlayCard(ContractHudAudioKind.Arrival);
            if (centered)
                yield return CenteredTitle(dockedSize, owner);

            bool animate = ContinueArrival(owner);
            // A mid-flight setting change ends any special handling on the original attachment.
            if (centered && !animate)
                _themeBinding.PlayCard(HudMotionCue.Hide);
            DockCard(dockedSize, !animate);
            _objectiveText.text = objective;
            _objectiveText.maxVisibleCharacters = int.MaxValue;
            if (animate) FadeInStatusBlock();
            else ShowStatusBlock(crossFade: false);
            if (animate && visor)
                _themeBinding.PlayCard(HudMotionCue.Intro);
            else if (animate && owner is IHudContractCardView)
                _themeBinding.PlayCard(HudMotionCue.Show);

            ConsumeChangeDetection(arrivalRows, seedOnly: true);
            _cardRect.anchoredPosition = GetMotionAdjustedSettledPosition();
            UpdateReservedPromptTop();
            // Reveal the instruction as one unit. The rail reaches it after the title print.
            float duration = animate && visor ? .72f : ContractHudArrival.ReadableSeconds;
            float elapsed = 0f;
            do
            {
                elapsed += Time.unscaledDeltaTime;
                float alpha = Mathf.Clamp01(elapsed / ContractHudArrival.ReadableSeconds);
                if (!centered) _canvasGroup.alpha = alpha;
                if (animate && !visor) _objectiveText.alpha = alpha;
                yield return null;
            } while (elapsed < duration);
            _canvasGroup.alpha = 1f;
            _objectiveText.alpha = 1f;
            RemeasureArrivedCard(objective);
            _lastLiveText = objective;
            PublishCardSource();
            _arrivalBaseHeight = 0f;
            _arrivalDockedHeight = 0f;
            _animCoroutine = null;
            // A style change that met the arrival lands now, before the live loop's first poll.
            ApplyPendingCardPresentation(restyleLiveCard: true);
            _liveCoroutine = StartCoroutine(LiveUpdateLoop());
        }

        private IEnumerator CenteredTitle(Vector2 dockedSize, HudSurfaceAttachment owner)
        {
            _arrivalMask.padding = new Vector4(0f, _arrivalMask.canvasRect.height, 0f, 0f);
            _arrivalMask.enabled = true;
            _canvasGroup.alpha = 1f;
            // A theme that animates its own arrival chrome replaces only the stock border flash.
            float themeIntroSeconds = _themeBinding.PlayCard(HudMotionCue.Intro);
            int stockFlashFrames = ContractHudArrival.StockFlashFrames(themeIntroSeconds);
            float elapsed = 0f;
            int flashFrames = 0;
            while ((elapsed < ContractHudArrival.WipeSeconds || flashFrames < stockFlashFrames) && ContinueArrival(owner))
            {
                elapsed += Time.unscaledDeltaTime;
                float revealed = Mathf.Clamp01(elapsed / ContractHudArrival.WipeSeconds);
                _arrivalMask.padding = owner is IHudContractCardView
                    ? new Vector4(0f, 0f, _arrivalMask.canvasRect.width * (1f - revealed), 0f)
                    : new Vector4(0f, _arrivalMask.canvasRect.height * (1f - revealed), 0f, 0f);
                if (flashFrames < stockFlashFrames)
                {
                    _cardFrame.SetGlow(ContractUiTheme.White, .55f);
                    _arrivalFlashing = true;
                    flashFrames++;
                }
                else if (_arrivalFlashing)
                {
                    _arrivalFlashing = false;
                    ApplyTheme();
                }
                UpdateReservedPromptTop();
                yield return null;
            }
            ClearArrivalReveal();
            float until = Time.unscaledTime + ContractHudArrival.HoldSeconds;
            while (Time.unscaledTime < until && ContinueArrival(owner))
                yield return null;
            _isCompact = true;
            yield return FlyToDocked(dockedSize, owner);
        }

        private IEnumerator AnimateObjectiveAdvance(MoonContractObjective completed, bool audioEligible)
        {
            _presentationBusy = true;
            _isCompact = false;
            // Unthemed, the completed row is a stack main row, as is the next one typed under it.
            string previous = StackStyled
                ? ContractHudCardStackComposer.FormatMainRow(completed, _cardInks)
                : FormatObjectiveLine(completed);
            _objectiveText.text = previous;
            _objectiveText.maxVisibleCharacters = int.MaxValue;
            _objectiveText.alpha = 1f;
            // The completed row alone while its check lands, under the contract's live clock.
            _cardSource.Step = ContractHudCardRows.Advance(completed, false, _displayedContract, GetPresentedObjectives(),
                _cardSource.Rows);
            PublishCardSource();
            // The row's semantic completion may have sounded this same poll; land the
            // checkbox tick midway through its fill, outside the global audio window.
            // "Return to orbit" completing plays nothing; its fill still animates.
            double advanceCueAt = Time.realtimeSinceStartupAsDouble + ContractHudAudioPolicy.GlobalCooldownSeconds;
            bool advanceCueAttempted = false;
            float elapsed = 0f;
            while (elapsed < .3f)
            {
                elapsed += Time.unscaledDeltaTime;
                if (!advanceCueAttempted && Time.realtimeSinceStartupAsDouble >= advanceCueAt)
                {
                    advanceCueAttempted = true;
                    if (audioEligible && ContractHudAudioPolicy.PlaysAdvanceTick(completed))
                        ContractHudAudio.PlayCard(ContractHudAudioKind.ObjectiveAdvance);
                }
                _objectiveMarks.CheckProgress = Mathf.Clamp01(elapsed / .3f);
                yield return null;
            }
            _objectiveMarks.CheckProgress = 1f;
            yield return new WaitForSecondsRealtime(.25f);
            var nextRows = GetPresentedObjectives();
            string next = AdvanceBody(nextRows);
            string expanded = previous + "\n" + next;
            _cardSource.Step = ContractHudCardRows.Advance(completed, true, _displayedContract, nextRows,
                _cardSource.Rows);
            PublishCardSource();
            ResizeLiveCard(expanded, animate: true);
            while (_layoutTweenCoroutine != null) yield return null;
            _objectiveText.ForceMeshUpdate();
            int prefix = _objectiveText.textInfo.characterCount + 1;
            yield return TypewriterText(_objectiveText, expanded, ContractHudTypewriterOwner.Objective, startVisibleCharacters: prefix);
            yield return new WaitForSecondsRealtime(.85f);
            // Re-read after the hold. Rapid progress cannot leave an obsolete step at rest.
            next = AdvanceBody(GetPresentedObjectives());
            yield return FadeObjectiveSwap(next);
            _isCompact = true;
            _cardSource.Step = ContractHudCardRows.Live(_displayedContract, GetPresentedObjectives(), _cardSource.Rows);
            PublishCardSource();
            ResizeLiveCard(next, animate: true);
            while (_layoutTweenCoroutine != null) yield return null;
            _activeObjective = ContractHudObjectivePresentation.Select(GetPresentedObjectives());
            _lastLiveText = next;
            _presentationBusy = false;
            _objectiveTypeCoroutine = null;
        }

        /// <summary>
        /// The advance's next body: a theme's card keeps the legacy line; unthemed, the stack's main row(s), its status
        /// lines shown at once (a cross-fade when their lines changed with the step).
        /// </summary>
        private string AdvanceBody(List<MoonContractObjective> rows)
        {
            if (!StackStyled)
                return BuildLiveObjectiveText(rows);
            string body = ComposeStackBody(rows);
            ShowStatusBlock(crossFade: true);
            return body;
        }
    }
}
