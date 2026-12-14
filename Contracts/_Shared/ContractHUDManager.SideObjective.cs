using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Experience.UITheme;
using Y4NGZCore.Modules.ShipSystems;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The card's in-card sections under the main objective, stacked top to bottom
    /// in slot order: the ship-power FAULT, the host-published Wesley OPTIONAL objective and the
    /// CodeRebirth crashed-ship OPTIONAL objective. Each is one <see cref="ContractHudSideSection"/>
    /// drawn by the same code: a header naming its kind and source over one action row
    /// (<see cref="BuildSectionText"/>), its own row cues, and the same completion hold, fade and
    /// collapse. A first observed reveal pops the row in and types it with the card's typewriter loop,
    /// then sweeps the row once with its kind's reveal cue; a live completion confirms and ticks the
    /// checkbox. Later seeds, phase changes and card reopens show the full row without replay or cue.
    /// </summary>
    internal partial class ContractHUDManager
    {
        private const int NoSideRevision = int.MinValue;
        private const float SideSectionTopPadding = 10f;
        // The header takes a 20-unit title type; the row keeps the body's 22.
        private const string SideHeaderSizeTag = "<size=20>";
        // The slots, in their fixed top-to-bottom order on the card.
        private const int ShipPowerSlot = 0;
        private const int WesleySlot = 1;
        private const int CrashedShipSlot = 2;
        private const int SideSlotCount = 3;
        // The local sources are polled at this rate, not every frame.
        private const float LocalSidePollSeconds = .1f;
        // A first reveal pops its row in from this scale over the card's layout tween.
        private const float SideRowPopScale = .92f;
        // A live completion ticks its checkbox over this long.
        private const float SideStrikeSeconds = .25f;
        // After a new lobby or a join, the local sources' readings only seed for this long, so a
        // fault the host already had (ShipSystems' snapshot lands a round trip after its "not broken"
        // default) reads as hydration, not a reveal. Joins happen in orbit, where no new battery failure
        // starts within it.
        private const float SideSessionSeedSeconds = 10f;

        /// <summary>One section's drawing, and the per-slot HUD state its policy does not hold.</summary>
        private sealed class SideSlot
        {
            internal SideSlot(ContractHudSideKind kind, bool roundOnly, bool local,
                string rowName, string textName, string marksName, string dividerName)
            {
                Kind = kind;
                RoundOnly = roundOnly;
                LocalReveal = local ? new ContractHudLocalRevealPolicy() : null;
                RowName = rowName;
                TextName = textName;
                MarksName = marksName;
                DividerName = dividerName;
            }

            internal readonly ContractHudSideKind Kind;
            /// <summary>Opens a card with no contract only while a round is live; the fault opens one
            /// whenever it shows, in orbit included.</summary>
            internal readonly bool RoundOnly;
            /// <summary>The reveal rule of a source this peer reads itself; null for the host-revealed Wesley slot.</summary>
            internal readonly ContractHudLocalRevealPolicy LocalReveal;
            // Y4NGZUI themes resolve the battery and Wesley rows by these GameObject paths.
            internal readonly string RowName;
            internal readonly string TextName;
            internal readonly string MarksName;
            internal readonly string DividerName;

            internal RectTransform Row;
            internal CanvasGroup Group;
            internal TextMeshProUGUI Text;
            internal Image Divider;
            internal ContractHudLineArt Marks;
            internal ContractHudRowCueRenderer Cues;
            internal bool TextDirty = true;
            internal bool RevealPending;
            /// <summary>The phase a pending or typing reveal was raised for.</summary>
            internal SideObjectivePhase RevealPhase;
            internal bool WasActive;
            internal float ContentHeight;
            /// <summary>The text's widest line unwrapped (the stack styles' width rule), and the room its
            /// height was measured at, so a new card width re-measures it.</summary>
            internal float ContentWidth;
            internal float MeasuredRoom = -1f;
            /// <summary>The row's entrance pop and completion strike, while they run.</summary>
            internal Coroutine Pop;
            internal Coroutine Strike;
        }

        private readonly ContractHudSideSection[] _sideSections =
        {
            new ContractHudSideSection(),
            new ContractHudSideSection(),
            new ContractHudSideSection(),
        };
        private readonly SideSlot[] _sideSlots =
        {
            new SideSlot(ContractHudSideKind.Fault, roundOnly: false, local: true,
                "BatteryFailureRow", "BatteryFailureObjective", "BatteryFailureMarker", "ObjectiveDivider"),
            new SideSlot(ContractHudSideKind.Optional, roundOnly: true, local: false,
                "SideObjectiveSection", "SideObjectiveText", "SideObjectiveCheckbox", "SideObjectiveDivider"),
            new SideSlot(ContractHudSideKind.Optional, roundOnly: true, local: true,
                "CrashedShipSection", "CrashedShipText", "CrashedShipCheckbox", "CrashedShipDivider"),
        };
        // Per-slot heights for the stacking rules, refilled in place.
        private readonly float[] _sideHeights = new float[SideSlotCount];
        // The local sources' rows, refilled in place by each poll.
        private readonly List<MoonContractObjective> _localSideRows = new List<MoonContractObjective>(2);
        private readonly ContractHudSideRevealPolicy _sideReveal = new ContractHudSideRevealPolicy();
        // Each slot's scan pin, made on its live reveal and dropped when it leaves the card.
        private readonly SideObjectiveScanPins _sideScanPins = new SideObjectiveScanPins(SideSlotCount);
        // The StartOfRound the local reveal rules were last reseeded for (one per lobby).
        private StartOfRound _sideSessionStart;
        private SideObjectiveSnapshot _sideRevealSnapshot;
        // One reveal types at a time: the slot it is typing, or -1.
        private int _sideRevealSlot = -1;
        private Coroutine _sideRevealCoroutine;
        private Coroutine _sideOpeningTween;
        private bool _sideRevealOpening;
        private int _sideRevision = NoSideRevision;
        // Every section's text needs a rebuild (font verification, theme change); a reading change
        // marks only its own slot.
        private bool _sideTextDirty = true;
        // A theme restyle met a reveal typing, so the font changed without a re-measure;
        // the shown texts are measured once the card is at rest (RemeasureSideTextAfterRestyle).
        private bool _sideRemeasurePending;
        // The stack height the last ResizeLiveCard laid out, so a change is resized exactly once;
        // negative after a reset, so the next card to show a section always lays it out.
        private float _sideAppliedHeight;
        private float _nextSidePollAt;
        // _sectionsOnly is a card opened by its in-card sections with no moon contract; it
        // closes once no section needs it.
        private bool _sectionsOnly;
        // The sections-only state the last poll restyled for (false after a Hide), so a
        // sections-only card is restyled when that state flips, not on every 0.1 s poll.
        private bool _sideStyledSectionsOnly;

        /// <summary>The section is drawn: it takes height, and the card is not mid-arrival.</summary>
        private bool SideSlotShown(int i) => ContractHudArrival.ContentVisible(_isSettled, _sideSections[i].Reserved)
            && _sideSlots[i].Row != null && (!_sideSlots[i].RevealPending || _animCoroutine == null);

        // A previously revealed section reserves its destination height during flight even
        // though its pixels are gated. A new reveal still opens later via its own tween.
        private float SideSlotHeight(int i) => (SideSlotShown(i)
            || (!_isSettled && _sideSections[i].Reserved && !_sideSlots[i].RevealPending && _sideSlots[i].Row != null))
            ? _sideSlots[i].ContentHeight : 0f;

        /// <summary>The room every in-card section takes on the card.</summary>
        private float SideSectionHeight => FillSideHeights(excludePendingReveals: false);

        /// <summary>Writes each slot's height into <see cref="_sideHeights"/> and returns the stack.
        /// Leaving out pending reveals gives the size a reveal opens from.</summary>
        private float FillSideHeights(bool excludePendingReveals)
        {
            for (int i = 0; i < _sideHeights.Length; i++)
                _sideHeights[i] = excludePendingReveals && _sideSlots[i].RevealPending ? 0f : SideSlotHeight(i);
            return ContractHudSideSectionLayout.StackHeight(_sideHeights);
        }

        private void BuildSideSection(Transform parent)
        {
            StopSideReveal(keepPending: true);
            if (AnySideRevealPending())
                _sideAppliedHeight = -1f;
            for (int i = 0; i < _sideSlots.Length; i++)
                BuildSideSlot(i, parent);
            ApplySideSectionTheme();
        }

        /// <summary>The one factory for a section's row, text, checkbox art, divider and cues.</summary>
        private void BuildSideSlot(int i, Transform parent)
        {
            SideSlot slot = _sideSlots[i];
            // A rebuilt card's row starts at rest; motion on the row it replaces stops here.
            StopSideMotion(i);
            slot.Row = new GameObject(slot.RowName, typeof(RectTransform), typeof(CanvasGroup)).GetComponent<RectTransform>();
            slot.Row.SetParent(parent, false);
            slot.Group = slot.Row.GetComponent<CanvasGroup>();
            slot.Group.interactable = false;
            slot.Group.blocksRaycasts = false;

            slot.Text = new GameObject(slot.TextName, typeof(RectTransform)).AddComponent<TextMeshProUGUI>();
            slot.Text.transform.SetParent(slot.Row, false);
            // The body row size, so the checkbox art and the row cues measure it like the body.
            slot.Text.fontSize = ContractHudSkinPolicy.BodyFontSize(StackStyled);
            slot.Text.fontStyle = FontStyles.Normal;
            slot.Text.alignment = TextAlignmentOptions.TopLeft;
            slot.Text.enableWordWrapping = true;
            slot.Text.overflowMode = TextOverflowModes.Overflow;
            slot.Text.richText = true;
            slot.Text.raycastTarget = false;
            slot.Text.text = string.Empty;
            AssignVanillaFont(slot.Text);
            var rect = slot.Text.rectTransform;
            rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero; rect.offsetMax = new Vector2(0f, -SideSectionTopPadding);

            var marks = new GameObject(slot.MarksName, typeof(RectTransform));
            marks.transform.SetParent(slot.Text.transform, false);
            slot.Marks = marks.AddComponent<ContractHudLineArt>();
            slot.Marks.raycastTarget = false;
            slot.Marks.ObjectiveText = slot.Text;
            rect = slot.Marks.rectTransform;
            rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero; rect.offsetMax = Vector2.zero;

            slot.Divider = new GameObject(slot.DividerName, typeof(RectTransform)).AddComponent<Image>();
            slot.Divider.transform.SetParent(slot.Row, false);
            slot.Divider.raycastTarget = false;
            rect = slot.Divider.rectTransform;
            rect.anchorMin = new Vector2(0f, 1f); rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(0f, -1f); rect.offsetMax = Vector2.zero;

            slot.Cues = new ContractHudRowCueRenderer(slot.Text);
            // A rebuilt card starts from the section's current rows without replaying a cue.
            slot.Cues.Observe(_sideSections[i].CueRows, seedOnly: true);
            slot.TextDirty = true;
            slot.Row.gameObject.SetActive(false);
        }

        private void LayoutSideSection()
        {
            if (_sideSlots[0].Row == null)
                return;
            FillSideHeights(excludePendingReveals: false);
            // The presentation's padding; unthemed, the texts keep the measured card's room through a width tween.
            ContractHudCardMetrics metrics = CardMetrics;
            float rightInset = BodyRightInset(_cardRect != null ? _cardRect.sizeDelta.x : CurrentCardWidth);
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                SideSlot slot = _sideSlots[i];
                bool shown = SideSlotShown(i);
                if (slot.Row.gameObject.activeSelf != shown)
                    slot.Row.gameObject.SetActive(shown);
                if (!shown)
                    continue;
                float bottom = ContractHudSideSectionLayout.SectionBottom(metrics.BottomPadding, _sideHeights, i);
                slot.Row.anchorMin = Vector2.zero; slot.Row.anchorMax = new Vector2(1f, 0f); slot.Row.pivot = new Vector2(.5f, 0f);
                slot.Row.offsetMin = new Vector2(metrics.SidePadding, bottom);
                slot.Row.offsetMax = new Vector2(-rightInset, bottom + slot.ContentHeight);
                slot.Divider.enabled = ContractHudSideSectionLayout.Divider(!_sectionsOnly, _sideHeights, i);
            }
            // A card its sections opened alone shows no contract title, icon or body.
            _titleText.enabled = !_sectionsOnly;
            _objectiveText.enabled = ContractHudArrival.ContentVisible(_isSettled, !_sectionsOnly);
            // The status lines follow the body's gate (our own node).
            if (_statusText != null) _statusText.enabled = _objectiveText.enabled;
            if (_contractIcon != null) _contractIcon.gameObject.SetActive(!_sectionsOnly);
            if (_objectiveMarks != null) _objectiveMarks.gameObject.SetActive(ContractHudArrival.ContentVisible(_isSettled, !_sectionsOnly));
        }

        /// <summary>
        /// Update. Reads the sources (Wesley when its revision moves, the local sources every
        /// <see cref="LocalSidePollSeconds"/>, or now when forced); then, while a section is live or a
        /// poll ran, it runs the completion timelines, opens or closes a sections-only card, rebuilds
        /// changed text, resizes the card when the stack's height changes, starts the next reveal and
        /// ticks every section's row cues.
        /// </summary>
        private void TickSideSection(bool forcePoll = false)
        {
            float now = Time.unscaledTime;
            bool observed = ObserveWesleySection(now);
            bool polled = forcePoll || now >= _nextSidePollAt;
            bool localChanged = false;
            if (polled)
            {
                _nextSidePollAt = now + LocalSidePollSeconds;
                ReseedLocalRevealsOnNewSession(now);
                localChanged = ObserveShipPowerSection(now);
                localChanged |= ObserveCrashedShipSection(now);
            }
            if (!observed && !localChanged && !polled && !AnySideSectionActive())
                return;

            if (_sideRevealCoroutine != null && (_animCoroutine != null || !_isSettled))
            {
                // Main arrival owns the shared card layout; resume this reveal after it settles.
                StopSideReveal(keepPending: true);
                LayoutSideSection();
            }
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                _sideSections[i].Tick(now);
                bool active = _sideSections[i].Active;
                if (_sideSlots[i].WasActive && !active)
                {
                    // A section leaving the card plays nothing; its motion rests.
                    ReleaseSideCues(i);
                    StopSideMotion(i);
                    _sideScanPins.Release(i);
                }
                _sideSlots[i].WasActive = active;
            }

            // HoldsCard is false until a section shows work (an unrevealed Wesley objective publishes
            // the Hidden phase), so an unseen objective never opens a card.
            if (!_isShowing && SideSectionsWantCard())
            {
                if (!OpenSectionsOnlyCard())
                    return;
                localChanged = true;
                // Start a reveal at the size without the sections still to reveal, not a stale
                // previous card size; unthemed, at the width its sections fit.
                if (AnySideRevealPending())
                {
                    float width = MeasureSectionsOnlyOpeningWidth();
                    float opening = FillSideHeights(excludePendingReveals: true);
                    ApplyCardLayout(new Vector2(width,
                        CardHeight(ContractHudSideSectionLayout.SectionsOnlyHeight(CardMetrics.BottomPadding, opening))));
                    _themeBinding.RefreshLayout();
                }
            }
            if (!_isShowing || _cardRect == null)
                return;

            if (_sectionsOnly && CloseSectionsOnlyCardIfUnneeded())
                return;

            RebuildDirtySideText();
            // Every section's stage, reveal and the card's docking move what it holds room for.
            // A prefab card fits its width to the section rows it is sent, which the stock height can miss,
            // so there a changed OPTIONAL or fault text re-measures too. At an unchanged stock height the resize
            // animates: a same-size card only re-measures its belt, and a running tween is retargeted, not snapped.
            int sectionsRevision = _cardSource.SectionsRevision;
            PublishCardSource();
            float height = SideSectionHeight;
            bool heightChanged = height != _sideAppliedHeight;
            bool refit = _cardSource.SectionsRevision != sectionsRevision && _themeBinding.Card.Attachment is IHudContractCardView;
            if (heightChanged || refit)
            {
                if (_isSettled && _animCoroutine == null)
                {
                    // The existing smoothstep layout tween opens a first reveal and closes a collapse.
                    bool revealOpening = AnySideRevealPending();
                    Coroutine previousTween = _layoutTweenCoroutine;
                    ResizeLiveCard(_objectiveText.text, animate: revealOpening || !heightChanged
                        || (!_sectionsOnly && height < _sideAppliedHeight));
                    if (revealOpening && !object.ReferenceEquals(previousTween, _layoutTweenCoroutine))
                        _sideOpeningTween = _layoutTweenCoroutine;
                }
                else if (_animCoroutine != null && _arrivalBaseHeight > 0f)
                {
                    // A section that changes during the flight or the arrival typewriter moves the
                    // destination now; ResizeLiveCard keeps the measured first objective.
                    ResizeLiveCard(_objectiveText.text, animate: false);
                }
            }
            if (_sideRevealCoroutine == null && _animCoroutine == null)
                StartNextSideReveal();
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                SideSlot slot = _sideSlots[i];
                if (slot.Group == null || !SideSlotShown(i) || (_sideRevealOpening && i == _sideRevealSlot))
                    continue;
                float alpha = SideObjectivePolicy.RowAlpha(slot.RevealPending, _sideSections[i].Alpha(now));
                if (slot.Group.alpha != alpha)
                    slot.Group.alpha = alpha;
            }
            TickSideCues(now);
            if (polled)
                MaintainSideCard(localChanged);
        }

        /// <summary>The Wesley section follows Contract S each time its revision moves. True when it did.</summary>
        private bool ObserveWesleySection(float now)
        {
            int revision = SideObjectiveState.Revision;
            if (revision == _sideRevision)
                return false;

            SideSlot slot = _sideSlots[WesleySlot];
            SideObjectiveSnapshot snapshot = SideObjectiveNetwork.Current;
            SideObjectivePhase phase = SideObjectiveState.Phase;
            // A row still waiting to reveal, or typing, has not been announced; nor is its completion.
            bool revealUnderway = SideRevealUnderway(WesleySlot);
            bool continuingReveal = revealUnderway
                && phase == slot.RevealPhase && snapshot.SameObjective(_sideRevealSnapshot);
            StopSideReveal(keepPending: continuingReveal, only: WesleySlot);
            _sideRevision = revision;
            bool newlyRevealed = _sideReveal.Observe(snapshot, phase);
            slot.RevealPending = slot.RevealPending || newlyRevealed;
            if (newlyRevealed)
            {
                _sideRevealSnapshot = snapshot;
                slot.RevealPhase = phase;
            }
            ContractHudSideStage before = _sideSections[WesleySlot].Stage;
            _sideSections[WesleySlot].Observe(phase, slot.Kind, SideObjectiveState.Title, SideObjectiveState.Row, now);
            OnSideReadingChanged(WesleySlot, seedCues: continuingReveal);
            if (ContractHudSideSection.AnnouncedCompletion(before, _sideSections[WesleySlot].Stage, revealUnderway))
                OnSideObjectiveCompleted(WesleySlot);
            return true;
        }

        /// <summary>
        /// The ship-power FAULT. The emergency is read live from the ShipSystems provider on
        /// every poll, and the rows through the escalation, which re-reads the provider's wording on
        /// every call, so a wording change shows on the next poll.
        /// </summary>
        private bool ObserveShipPowerSection(float now)
        {
            var start = StartOfRound.Instance;
            bool emergency = ShipSystemsServices.IsRestoreObjectiveActive || ShipSystemsServices.IsBatteryBroken;
            // The escalation resolves on its own update, which can run after this poll on the frame
            // power returns: its still-active state carries that frame, and its restored latch keeps
            // the completed rows readable so the section holds its completion row.
            bool visible = ShipPowerEscalationObjectiveState.RestoredThisRun
                || SideObjectiveLocalPolicy.ShipPowerVisible(
                    emergency || ShipPowerEscalationObjectiveState.IsActive,
                    start != null && start.inShipPhase,
                    start == null || start.shipIsLeaving,
                    ShipSystemsServices.IsRestoreRecoveryActionableInOrbit);
            if (visible)
            {
                ShipPowerEscalationObjectiveState.ReadObjectives(_localSideRows);
                // A run reset leaves the battery broken with the escalation inactive until its
                // next update; the live recover row keeps the section from reading Hidden in that gap.
                if (SideObjectiveLocalPolicy.NeedsRecoverFallback(emergency, _localSideRows.Count))
                    _localSideRows.Add(new MoonContractObjective(
                        ShipPowerEscalationObjectiveState.RestoreRecoveryObjectiveText, 0, 1, key: SideObjectiveLocalPolicy.ShipPowerRecoverKey));
            }
            else
                _localSideRows.Clear();
            SideObjectivePhase phase = SideObjectiveLocalPolicy.Resolve(visible, _localSideRows,
                SideObjectiveLocalPolicy.ShipPowerRestoredText, SideObjectiveLocalPolicy.ShipPowerRestoredKey,
                out MoonContractObjective row);
            return ObserveLocalSideSlot(ShipPowerSlot, phase, SideObjectiveLocalPolicy.ShipPowerTitle, row, now);
        }

        /// <summary>The CodeRebirth crashed ship, from this peer's own impact and search state.
        /// It stays active after the search, so its completion row is read until the round resets.</summary>
        private bool ObserveCrashedShipSection(float now)
        {
            bool visible = CodeRebirthCrashedShipObjectiveState.IsActive;
            if (visible)
                CodeRebirthCrashedShipObjectiveState.ReadObjectives(_localSideRows);
            else
                _localSideRows.Clear();
            SideObjectivePhase phase = SideObjectiveLocalPolicy.Resolve(visible, _localSideRows,
                SideObjectiveLocalPolicy.CrashedShipSearchedText, SideObjectiveLocalPolicy.CrashedShipSearchedKey,
                out MoonContractObjective row);
            return ObserveLocalSideSlot(CrashedShipSlot, phase, SideObjectiveLocalPolicy.CrashedShipTitle, row, now);
        }

        /// <summary>
        /// A local source's poll reading. With no host reveal, the section types in when its
        /// work appears while the card watches (<see cref="ContractHudLocalRevealPolicy"/>). True
        /// when the section changed; a repeated reading leaves a typing reveal alone.
        /// </summary>
        private bool ObserveLocalSideSlot(int i, SideObjectivePhase phase, string title, in MoonContractObjective row, float now)
        {
            SideSlot slot = _sideSlots[i];
            bool newlyRevealed = slot.LocalReveal.Observe(phase, now);
            // A row still waiting to reveal, or typing, has not been announced; nor is its completion.
            bool revealUnderway = SideRevealUnderway(i);
            bool continuingReveal = !newlyRevealed && revealUnderway && phase == slot.RevealPhase;
            ContractHudSideStage before = _sideSections[i].Stage;
            if (!_sideSections[i].Observe(phase, slot.Kind, title, row, now) && !newlyRevealed)
                return false;
            StopSideReveal(keepPending: continuingReveal, only: i);
            if (newlyRevealed)
            {
                slot.RevealPending = true;
                slot.RevealPhase = phase;
            }
            OnSideReadingChanged(i, seedCues: continuingReveal);
            if (ContractHudSideSection.AnnouncedCompletion(before, _sideSections[i].Stage, revealUnderway))
                OnSideObjectiveCompleted(i);
            return true;
        }

        /// <summary>
        /// A new StartOfRound (a new lobby, or this peer joining one) opens the local reveal rules'
        /// seed window (<see cref="SideSessionSeedSeconds"/>). The manager outlives lobbies, and the menu's
        /// hidden readings would otherwise arm a join's catch-up reading as a reveal.
        /// </summary>
        private void ReseedLocalRevealsOnNewSession(float now)
        {
            StartOfRound start = StartOfRound.Instance;
            if (start == null || ReferenceEquals(start, _sideSessionStart))
                return;
            _sideSessionStart = start;
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                if (_sideSlots[i].LocalReveal != null)
                    _sideSlots[i].LocalReveal.Reseed(now + SideSessionSeedSeconds);
            }
        }

        /// <summary>A section took a new reading: its text is rebuilt on the next tick that shows it,
        /// and its cue tracker sees the row as it is (never through the completion pins, since the count can fall).</summary>
        private void OnSideReadingChanged(int i, bool seedCues)
        {
            SideSlot slot = _sideSlots[i];
            slot.TextDirty = true;
            if (slot.Cues != null)
                slot.Cues.Observe(_sideSections[i].CueRows, seedOnly: seedCues);
            // A section taking or changing a row (a reveal, progress, its completion) wakes the Contract
            // Card mode; one leaving the card does not.
            if (_sideSections[i].Reserved)
                WakeCardMode(snap: false);
        }

        private bool AnySideSectionActive()
        {
            for (int i = 0; i < _sideSections.Length; i++)
                if (_sideSections[i].Active)
                    return true;
            return false;
        }

        private bool AnySideRevealPending()
        {
            for (int i = 0; i < _sideSlots.Length; i++)
                if (_sideSlots[i].RevealPending)
                    return true;
            return false;
        }

        private bool AnySideRevealUnderway() => _sideRevealCoroutine != null || AnySideRevealPending();

        private bool SideRevealUnderway(int i) => _sideSlots[i].RevealPending
            || (_sideRevealCoroutine != null && _sideRevealSlot == i);

        /// <summary>A section that holds a card asks for one: the fault whenever there is a local player
        /// (its own rule already hides it in orbit and on departure), the others only in a live round.</summary>
        private bool SideSectionsWantCard()
        {
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                if (!_sideSections[i].HoldsCard)
                    continue;
                if (_sideSlots[i].RoundOnly ? RoundAllowsSideCard() : LocalPlayerPresent())
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The single owner of closing a card with no contract, over every section, so a card one
        /// section is still fading out is never snapped shut by another.
        /// True when it hid the card.
        /// </summary>
        private bool CloseSectionsOnlyCardIfUnneeded()
        {
            switch (ContractHudSideSection.CloseSectionsOnlyCard(_sideSections))
            {
                // HideCard, not Hide: the landing goes on, so a skipped Salvage reveal stays restorable.
                case ContractHudSectionsOnlyClose.Fade:
                    HideCard(immediate: false);
                    return true;
                case ContractHudSectionsOnlyClose.Immediate:
                    HideCard(immediate: true);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The poll's card upkeep: lays the sections out and keeps
        /// a card with no contract scaled, styled and presented like the contract card.
        /// </summary>
        private void MaintainSideCard(bool changed)
        {
            LayoutSideSection();
            // A themed card re-asserts its tints on every ApplyTheme, so restyle only on change.
            bool restyle = changed || _sectionsOnly != _sideStyledSectionsOnly;
            _sideStyledSectionsOnly = _sectionsOnly;
            if (!_sectionsOnly)
                return;
            ApplyUnitAdapter(false);
            if (restyle)
                ApplyTheme();
            ApplyPresentationVisibility(ShouldPresent());
        }

        private static bool LocalPlayerPresent()
        {
            var network = GameNetworkManager.Instance;
            return network != null && network.localPlayerController != null;
        }

        /// <summary>The round is live and there is a local player to show a no-contract card to.</summary>
        private static bool RoundAllowsSideCard()
        {
            var start = StartOfRound.Instance;
            return start != null && !start.inShipPhase && !start.shipIsLeaving && LocalPlayerPresent();
        }

        private void StartNextSideReveal()
        {
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                SideSlot slot = _sideSlots[i];
                if (!slot.RevealPending || slot.Text == null || !SideSlotShown(i))
                    continue;
                slot.RevealPending = false;
                _sideRevealOpening = true;
                _sideRevealSlot = i;
                slot.Group.alpha = 0f;
                _sideRevealCoroutine = StartCoroutine(RevealSideSection(i));
                return;
            }
        }

        private IEnumerator RevealSideSection(int i)
        {
            SideSlot slot = _sideSlots[i];
            ContractHudSideSection section = _sideSections[i];
            // Main arrival owns the shared resize; the section starts only after it finishes.
            while (_layoutTweenCoroutine != null)
                yield return null;
            if (_animCoroutine != null || !_isSettled)
            {
                slot.RevealPending = true;
                EndSideReveal();
                _sideAppliedHeight = -1f;
                LayoutSideSection();
                yield break;
            }
            if (slot.Text == null || !SideSlotShown(i))
            {
                EndSideReveal();
                yield break;
            }
            // Bracket builds the block's own segment first; the row types once the growth passes half way
            // (Minimal and Framed blocks type at once). The row stays hidden meanwhile (_sideRevealOpening).
            if (_presentation == ContractCardPresentation.Bracket && _mainBracket != null)
            {
                ContractHudBracketSegment segment = _subSegments[i];
                segment.Begin(Time.unscaledTime);
                while (segment.Visible && !segment.TypewriterReady)
                {
                    yield return null;
                    if (_animCoroutine != null || !_isSettled)
                    {
                        slot.RevealPending = true;
                        EndSideReveal();
                        _sideAppliedHeight = -1f;
                        LayoutSideSection();
                        yield break;
                    }
                    if (slot.Text == null || !SideSlotShown(i))
                    {
                        EndSideReveal();
                        yield break;
                    }
                }
            }

            slot.Text.maxVisibleCharacters = 0;
            _sideRevealOpening = false;
            slot.Group.alpha = section.Alpha(Time.unscaledTime);
            StartSidePop(i);
            yield return TypewriterText(slot.Text, slot.Text.text, ContractHudTypewriterOwner.Side);
            if (_animCoroutine != null || !_isSettled || !SideSlotShown(i))
            {
                // The main card may have taken over during typing; never sweep an invisible row.
                if (_animCoroutine != null && section.Reserved)
                {
                    slot.RevealPending = true;
                    _sideAppliedHeight = -1f;
                }
                EndSideReveal();
                LayoutSideSection();
                yield break;
            }
            if (slot.Cues != null)
                slot.Cues.PlayRevealSweep(section.Row.SignatureKey, Time.unscaledTime);
            OnSideObjectiveRevealed(i);
            EndSideReveal();
        }

        private void EndSideReveal()
        {
            _sideRevealOpening = false;
            _sideRevealCoroutine = null;
            _sideRevealSlot = -1;
            // Every end of the reveal, a stopped one included (its typing tail never runs), lets go of the loop.
            ReleaseTypewriterLoop(ContractHudTypewriterOwner.Side);
        }

        /// <summary>
        /// Stops the typing reveal and drops pending ones, or keeps them pending to start again.
        /// <paramref name="only"/> limits it to one slot, and leaves alone a slot with no reveal under way.
        /// </summary>
        private void StopSideReveal(bool keepPending = false, int only = -1)
        {
            if (only >= 0 && !SideRevealUnderway(only))
                return;
            // ResizeLiveCard shares one tween with the main card. Cancel only the one a reveal
            // opened; never stop a later main-owned layout animation.
            if (_sideOpeningTween != null)
            {
                if (object.ReferenceEquals(_sideOpeningTween, _layoutTweenCoroutine))
                {
                    StopLayoutTween();
                    _sideAppliedHeight = -1f;
                }
                _sideOpeningTween = null;
            }
            if (_sideRevealCoroutine != null && (only < 0 || only == _sideRevealSlot))
            {
                StopCoroutine(_sideRevealCoroutine);
                _sideSlots[_sideRevealSlot].RevealPending = keepPending;
                EndSideReveal();
            }
            float now = Time.unscaledTime;
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                if (only >= 0 && i != only)
                    continue;
                SideSlot slot = _sideSlots[i];
                if (!keepPending)
                    slot.RevealPending = false;
                if (slot.Text != null)
                    slot.Text.maxVisibleCharacters = int.MaxValue;
                if (slot.Group != null && _sideSections[i].Reserved)
                    slot.Group.alpha = _sideSections[i].Alpha(now);
            }
        }

        /// <summary>A section finished its first reveal: the OPTIONAL tally or the FAULT warning.</summary>
        private void OnSideObjectiveRevealed(int i)
        {
            ContractHudAudio.PlayCard(ContractHudAudioPolicy.SideReveal(_sideSlots[i].Kind));
            PinSideSubject(i);
        }

        /// <summary>
        /// A live completion the card announces (<see cref="ContractHudSideSection.AnnouncedCompletion"/>):
        /// the short confirm, only on a card the player can see, then the checkbox strike and the scan pin's
        /// completion row. A late join, a hydration or a reopened card never reaches here (its first sighting
        /// goes Hidden to Collapsed), nor does a row whose reveal is still pending or typing.
        /// </summary>
        private void OnSideObjectiveCompleted(int i)
        {
            if (_isShowing)
                ContractHudAudio.PlayCard(ContractHudAudioKind.SideComplete);
            StartSideStrike(i);
            _sideScanPins.Complete(i, ContractHudObjectivePresentation.WithCounter(_sideSections[i].Row));
        }

        /// <summary>
        /// Pins slot <paramref name="i"/>'s subject on this peer's scan HUD, resolved once here on the
        /// reveal edge (the sight refresh has stopped by now): header the section's title, subtext its row.
        /// It runs inside RevealSideSection's coroutine before EndSideReveal, so a fault in a source's
        /// lookup or in the pin is reported and swallowed: the reveal finishes and later reveals still start.
        /// </summary>
        private void PinSideSubject(int i)
        {
            try
            {
                if (!TryResolveSideSubject(i, out Transform subject, out Vector3 point))
                    return;
                ContractHudSideSection section = _sideSections[i];
                _sideScanPins.Reveal(i, subject, point,
                    SideObjectiveScanPinPolicy.Header(section.Kind, section.Title),
                    ContractHudObjectivePresentation.WithCounter(section.Row));
            }
            catch (Exception e)
            {
                SideObjectiveScanPins.ReportFault(e);
            }
        }

        /// <summary>The world object slot <paramref name="i"/>'s objective is about, found on this peer.</summary>
        private static bool TryResolveSideSubject(int i, out Transform subject, out Vector3 point)
        {
            subject = null;
            point = default;
            switch (i)
            {
                case WesleySlot:
                    StartOfRound start = StartOfRound.Instance;
                    var player = start != null ? start.localPlayerController : null;
                    if (player == null)
                        return false;
                    Vector3 near = player.transform.position;
                    switch (SideObjectiveNetwork.Current.Source)
                    {
                        case SideObjectiveSource.WesleyInterior:
                            return SideObjectiveWesleyInteriorSource.TryResolvePinSubject(near, out subject, out point);
                        case SideObjectiveSource.WesleyTrial:
                            return SideObjectiveWesleyTrialSource.TryResolvePinSubject(near, out subject, out point);
                        default:
                            return false;
                    }
                case CrashedShipSlot:
                    return CodeRebirthCrashedShipObjectiveState.TryGetPinSubject(out subject, out point);
                default:
                    // ShipPowerSlot: Core's ship-power contracts carry state and wording only, no world
                    // object; the exterior station and the spare battery already carry ShipSystems scan nodes.
                    return false;
            }
        }

        /// <summary>The row's entrance on a first reveal: it scales up from
        /// <see cref="SideRowPopScale"/> with the card's layout smoothstep while its text types.</summary>
        private void StartSidePop(int i)
        {
            // A reveal starts a fresh row, so any earlier motion on this slot rests first.
            StopSideMotion(i);
            SideSlot slot = _sideSlots[i];
            if (slot.Row != null)
                slot.Pop = StartCoroutine(PopSideRow(slot));
        }

        private IEnumerator PopSideRow(SideSlot slot)
        {
            RectTransform row = slot.Row;
            row.localScale = new Vector3(SideRowPopScale, SideRowPopScale, 1f);
            float elapsed = 0f;
            while (elapsed < LayoutTweenDuration)
            {
                yield return null;
                if (row == null)
                    break;
                elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / LayoutTweenDuration);
                float scale = Mathf.LerpUnclamped(SideRowPopScale, 1f, t * t * (3f - 2f * t));
                row.localScale = new Vector3(scale, scale, 1f);
            }
            if (row != null)
                row.localScale = Vector3.one;
            slot.Pop = null;
        }

        /// <summary>The completion strike: the completion row's checkbox ticks over
        /// <see cref="SideStrikeSeconds"/> the way the body's advance ticks, under the row's dim tier.</summary>
        private void StartSideStrike(int i)
        {
            StopSideStrike(i);
            SideSlot slot = _sideSlots[i];
            if (slot.Marks != null)
                slot.Strike = StartCoroutine(StrikeSideRow(slot));
        }

        private IEnumerator StrikeSideRow(SideSlot slot)
        {
            ContractHudLineArt marks = slot.Marks;
            marks.CheckProgress = 0f;
            float elapsed = 0f;
            while (elapsed < SideStrikeSeconds)
            {
                yield return null;
                if (marks == null)
                    break;
                elapsed += Time.unscaledDeltaTime;
                marks.CheckProgress = Mathf.Clamp01(elapsed / SideStrikeSeconds);
            }
            slot.Strike = null;
        }

        /// <summary>Ends slot <paramref name="i"/>'s pop and strike at their rest pose: full
        /// scale and a fully drawn tick, which every row marker draws at rest.</summary>
        private void StopSideMotion(int i)
        {
            StopSidePop(i);
            StopSideStrike(i);
        }

        private void StopSidePop(int i)
        {
            SideSlot slot = _sideSlots[i];
            if (slot.Pop != null)
            {
                StopCoroutine(slot.Pop);
                slot.Pop = null;
            }
            if (slot.Row != null)
                slot.Row.localScale = Vector3.one;
        }

        private void StopSideStrike(int i)
        {
            SideSlot slot = _sideSlots[i];
            if (slot.Strike != null)
            {
                StopCoroutine(slot.Strike);
                slot.Strike = null;
            }
            if (slot.Marks != null)
                slot.Marks.CheckProgress = 1f;
        }

        /// <summary>Rebuilds every section's text (font verification, theme changes).</summary>
        private void RebuildSideText()
        {
            _sideTextDirty = false;
            _sideRemeasurePending = false;
            for (int i = 0; i < _sideSlots.Length; i++)
                RebuildSideText(i);
        }

        /// <summary>Rebuilds every section's text when all are dirty, else only the dirty ones.</summary>
        private void RebuildDirtySideText()
        {
            if (_sideTextDirty)
            {
                RebuildSideText();
                return;
            }
            for (int i = 0; i < _sideSlots.Length; i++)
                if (_sideSlots[i].TextDirty)
                    RebuildSideText(i);
        }

        private void RebuildSideText(int i)
        {
            SideSlot slot = _sideSlots[i];
            // Font verification and theme changes rebuild TMP without consuming the reveal.
            if (_sideRevealCoroutine != null && _sideRevealSlot == i)
                StopSideReveal(keepPending: true, only: i);
            slot.TextDirty = false;
            ContractHudSideSection section = _sideSections[i];
            if (slot.Text == null || !section.Reserved)
                return;
            string text = BuildSectionText(section);
            slot.Text.text = text;
            UpdateSideSlotMarkerTint(slot, section);
            StageCardSection(i, section);
            MeasureSideSlot(slot, text);
        }

        /// <summary>
        /// The one place a section's header and row become card text, for every source: the
        /// kind and source payload in the header type, then the row through the card's own formatter.
        /// The stack styles draw it as a sub block, folded to one line beside the stock belt.
        /// </summary>
        private string BuildSectionText(ContractHudSideSection section)
        {
            if (StackStyled)
                return ContractHudCardStackComposer.FormatSubBlock(section.Kind, section.Title, section.Row, _subCompact,
                    section.Dimmed, _cardInks);
            ContractHudCardLook look = ContractUiTheme.CardLook;
            string tint = ContractUiTheme.RoleHex(section.Dimmed ? look.DimRole : look.TextRole);
            string header = ContractHudObjectivePresentation.Escape(ContractHudSideSection.Header(section.Kind, section.Title));
            return SideHeaderSizeTag + "<color=" + tint + ">" + header + "</color></size>\n"
                + FormatObjectiveLine(section.Row);
        }

        /// <summary>
        /// A section's height at the card's current text room, and, unthemed, its widest line unwrapped for the
        /// width rule. A theme's card measures at its fixed 500 less the legacy padding.
        /// </summary>
        private void MeasureSideSlot(SideSlot slot, string text)
        {
            float room = CardTextRoom;
            slot.MeasuredRoom = room;
            slot.ContentHeight = SideSectionTopPadding + slot.Text.GetPreferredValues(text, room, 4000f).y;
            slot.ContentWidth = StackStyled ? slot.Text.GetPreferredValues(text, UnwrappedExtent, UnwrappedExtent).x : 0f;
        }

        /// <summary>The width rule moved the card's text room: every section measured at another room re-measures its height.</summary>
        private void RemeasureSideHeights(float room)
        {
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                SideSlot slot = _sideSlots[i];
                if (slot.Text == null || !_sideSections[i].Reserved || slot.MeasuredRoom == room)
                    continue;
                slot.MeasuredRoom = room;
                slot.ContentHeight = SideSectionTopPadding + slot.Text.GetPreferredValues(slot.Text.text, room, 4000f).y;
            }
        }

        /// <summary>
        /// The restyle's deferred section re-measure (<see cref="_sideRemeasurePending"/>), run by
        /// RemeasureAfterRestyle once the reveal has typed and the card is at rest: every shown text is
        /// measured in its current font; the texts, reveals and row cues are untouched.
        /// </summary>
        private void RemeasureSideTextAfterRestyle()
        {
            if (!_sideRemeasurePending)
                return;
            _sideRemeasurePending = false;
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                SideSlot slot = _sideSlots[i];
                if (slot.Text != null && _sideSections[i].Reserved)
                    MeasureSideSlot(slot, slot.Text.text);
            }
        }

        private void TickSideCues(float now)
        {
            float glow = 0f;
            bool failure = false;
            bool ticked = false;
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                ContractHudRowCueRenderer cues = _sideSlots[i].Cues;
                if (cues == null || !cues.Tick(now) || !SideSlotShown(i))
                    continue;
                if (!ticked || cues.Glow > glow)
                {
                    glow = cues.Glow;
                    failure = cues.GlowIsFailure;
                }
                ticked = true;
            }
            if (!ticked)
                return;
            // One frame edge for every text: the body's own glow wins while it is the brighter one.
            float bodyGlow = _rowCues != null ? _rowCues.Glow : 0f;
            if (glow >= bodyGlow)
                ApplyCardGlow(glow, failure);
        }

        private void ReleaseSideCues(int i)
        {
            ContractHudRowCueRenderer cues = _sideSlots[i].Cues;
            if (cues == null)
                return;
            cues.Clear();
            if (_rowCues != null && _rowCues.Glow > 0f)
                return;
            for (int j = 0; j < _sideSlots.Length; j++)
                if (_sideSlots[j].Cues != null && _sideSlots[j].Cues.Glow > 0f)
                    return;
            ApplyCardGlow(0f, false);
        }

        private static readonly Color HudDangerMarkerColor = new Color32(0xFF, 0x5A, 0x4E, 0xFF);

        private void UpdateSideSlotMarkerTint(SideSlot slot, ContractHudSideSection section)
        {
            if (slot.Marks == null)
                return;
            if (StackStyled && slot.Kind == ContractHudSideKind.Fault)
            {
                slot.Marks.color = section.Dimmed
                    ? ContractUiTheme.Role(ContractHudColorRole.AccentDim)
                    : HudDangerMarkerColor;
                return;
            }
            slot.Marks.color = ContractUiTheme.Role(ContractUiTheme.CardLook.TextRole);
        }

        private void ApplySideSectionTheme()
        {
            Color text = ContractUiTheme.Role(ContractUiTheme.CardLook.TextRole);
            // Minimal and Bracket draw no dividers; their colour hides them, never their enabled flag.
            Color divider = text;
            if (StyleHidesFrame)
                divider.a = 0f;
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                SideSlot slot = _sideSlots[i];
                if (slot.Text != null) slot.Text.color = text;
                if (slot.Divider != null) slot.Divider.color = divider;
                UpdateSideSlotMarkerTint(slot, _sideSections[i]);
            }
        }

        /// <summary>The verified vanilla font for every section's text; each is rebuilt and
        /// re-measured with it on the next tick.</summary>
        private void AssignSideSectionFonts()
        {
            for (int i = 0; i < _sideSlots.Length; i++)
                if (_sideSlots[i].Text != null)
                    AssignVanillaFont(_sideSlots[i].Text);
            _sideTextDirty = true;
        }

        /// <summary>
        /// Hide: forgets every section, so the next frame reads each source as a first sighting. A
        /// section still in progress returns (on a sections-only card if no contract is up); one
        /// already recovered stays gone. The rows keep their last pixels for the card's fade-out, with
        /// any pop or strike snapped to rest.
        /// </summary>
        private void ResetSideSection()
        {
            StopSideReveal();
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                _sideSections[i].Reset();
                SideSlot slot = _sideSlots[i];
                slot.TextDirty = true;
                slot.WasActive = false;
                if (slot.Cues != null)
                    slot.Cues.Clear();
                StopSideMotion(i);
            }
            _sideScanPins.ReleaseAll();
            _sideRevision = NoSideRevision;
            _nextSidePollAt = 0f;
            _sideStyledSectionsOnly = false;
            _sideTextDirty = true;
            _sideRemeasurePending = false;
            _sideAppliedHeight = -1f;
        }
    }
}
