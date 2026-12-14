using System.Globalization;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The card's meaning for a prefab theme (<see cref="ContractHudCardSource"/>), published at every
    /// point the card's content changes: the title and the contract's icon name, the live rows and the step they
    /// state (<see cref="RenderLivePanel"/>), the arrival and advance beats, the in-card sections, the belt's pass and
    /// the hide. Rows and their step are staged where they change and the texts are made plain where they are
    /// written, so a publish compares and never allocates. While the card slot's attachment is a prefab card
    /// (<see cref="IHudContractCardView"/>), every card height is the prefab's laid-out height for the published
    /// content; with any other attachment or none the stock height passes through unchanged.
    ///
    /// <para><b>Sections.</b> The prefab has one fault row and one OPTIONAL row. The fault row is the
    /// FAULT section (ship power), as its header and row (<see cref="ContractHudCardRows.Fault"/>); the OPTIONAL
    /// row is the first OPTIONAL section in slot order the card holds room for (the Wesley objective, else the
    /// crashed ship). A second OPTIONAL section shown at the same time has no prefab row. The OPTIONAL
    /// row's visible character count follows that section's reveal (<see cref="CardSideVisibleCharacters"/>): the
    /// section's tick publishes every frame it is active, so the prefab row types in with the stock one.</para>
    /// </summary>
    internal partial class ContractHUDManager
    {
        private readonly ContractHudCardSource _cardSource = new ContractHudCardSource();
        // The title text last made plain (compared by reference: the live title is cached) and its plain copy.
        private string _cardTitleShown;
        private string _cardTitle = string.Empty;
        // Each in-card section's row as the prefab states it, by slot (StageCardSection), and the FAULT
        // section's one-line text.
        private readonly HudCheckRow[] _cardSections = new HudCheckRow[SideSlotCount];
        private string _cardFault = string.Empty;
        // The last prefab card height read was the last laid-out one, not the published content's (its
        // instance was inactive); SettleProvisionalCardHeight re-measures the card once a read lays it out.
        private bool _cardHeightProvisional;
        // The card size inputs LogCardSize last logged (NaN: none yet).
        private float _loggedStockHeight = float.NaN;
        private float _loggedPreferredHeight = float.NaN;
        private float _loggedPlateUnits = float.NaN;
        private bool _loggedProvisional;

        private void PublishCardSource()
        {
            if (!_isShowing)
            {
                _cardSource.PublishHidden();
                return;
            }
            if (_sectionsOnly)
                _cardSource.ClearStaged();
            string belt = _alertBelt.IsActive ? _alertBelt.PassText : null;
            // The sections the card holds room for (the arrival reserves them before it docks); the prefab's own
            // Intro times when they show.
            int side = CardSectionSlot(ContractHudSideKind.Optional);
            int fault = CardSectionSlot(ContractHudSideKind.Fault);
            _cardSource.Publish(_displayedContract, _sectionsOnly ? null : CardTitle(), side >= 0,
                side >= 0 ? _cardSections[side] : default,
                fault >= 0 ? _cardFault : null, null, belt, belt != null && _alertBelt.HasLethal,
                side >= 0 ? CardSideVisibleCharacters(side) : -1);
        }

        // How much of slot i's row the prefab shows, so it types in with the stock text this slot's
        // reveal types (the same TypewriterText tick; nothing else times it): none while the reveal waits or opens.
        private int CardSideVisibleCharacters(int i)
        {
            SideSlot slot = _sideSlots[i];
            bool ownsReveal = _sideRevealSlot == i;
            bool typing = ownsReveal && _sideRevealCoroutine != null && !_sideRevealOpening;
            return ContractHudSideRevealPolicy.CardVisibleCharacters(slot.RevealPending || (ownsReveal && _sideRevealOpening),
                typing, slot.Text != null ? slot.Text.maxVisibleCharacters : int.MaxValue);
        }

        // The first section of kind in slot order that takes room on the card, or -1.
        private int CardSectionSlot(ContractHudSideKind kind)
        {
            for (int i = 0; i < _sideSlots.Length; i++)
            {
                if (_sideSlots[i].Kind == kind && SideSlotHeight(i) > 0f)
                    return i;
            }
            return -1;
        }

        // RebuildSideText stages each section's meaning where its card text is written.
        private void StageCardSection(int i, ContractHudSideSection section)
        {
            _cardSections[i] = ContractHudCardRows.Row(section.Row);
            if (_sideSlots[i].Kind == ContractHudSideKind.Fault)
                _cardFault = ContractHudCardRows.Fault(section.Title, _cardSections[i]);
        }

        private string CardTitle()
        {
            string shown = _titleText != null ? _titleText.text : null;
            if (!ReferenceEquals(shown, _cardTitleShown))
            {
                _cardTitleShown = shown;
                _cardTitle = ToPlainObjectiveText(shown);
            }
            return _cardTitle;
        }

        // Unthemed, Vanilla or a restyling theme: the stock height, untouched (ContractHudCardSource.CardHeight).
        private float CardHeight(float stockHeight)
        {
            HudSurfaceAttachment card = ReplayedCard();
            float height = ContractHudCardSource.CardHeight(stockHeight, card);
            NoteCardHeight(card);
            return height;
        }

        // The arrival's destination: the measured first objective with the sections as they are now.
        private float ArrivalDockedHeight() => CardHeight(
            ContractHudArrival.ArrivalDestinationHeight(_arrivalBaseHeight, SideSectionHeight));

        // The live card's height after a belt-only change (ContractHudCardSource.BeltChangedHeight);
        // a prefab card's is read again, as CardHeight reads it.
        private float BeltChangedCardHeight()
        {
            HudSurfaceAttachment card = ReplayedCard();
            float height = ContractHudCardSource.BeltChangedHeight(_cardRect.sizeDelta.y, card);
            NoteCardHeight(card);
            return height;
        }

        // The card slot's attachment. A prefab card lays out the content published now, so its reader replays
        // first.
        private HudSurfaceAttachment ReplayedCard()
        {
            HudSurfaceAttachment card = _themeBinding.Card.Attachment;
            if (card is IHudContractCardView)
                PublishCardSource();
            return card;
        }

        // Read after the height, so a read that laid the card out clears what an inactive one set.
        private void NoteCardHeight(HudSurfaceAttachment card) =>
            _cardHeightProvisional = card is IHudContractCardView view && view.HeightIsProvisional;

        /// <summary>
        /// Each frame a live or sections-only card holds a prefab height read while its instance could
        /// not lay out (<see cref="_cardHeightProvisional"/>): the prefab's height is read directly, never through
        /// <see cref="CardHeight"/>, so nothing is published per frame (an inactive instance answers its cache), and
        /// the first read that lays it out re-measures the card once. During the arrival that re-measure takes
        /// ResizeLiveCard's arrival branch, which docks the new height. Outside the arrival it waits, unread and still
        /// pending, for the card to be at rest (<see cref="LiveCardAtRest"/>), so an objective advance, an OPTIONAL
        /// reveal or a running tween keeps its own layout. So a height read while inactive never stays the card's size.
        /// </summary>
        private void SettleProvisionalCardHeight()
        {
            // ResizeLiveCard's arrival branch, exactly; _presentationBusy and the OPTIONAL reveal are clear then
            // (ResetPresentation and TickSideSection stop them for the arrival).
            bool arriving = _isShowing && _animCoroutine != null && _arrivalBaseHeight > 0f;
            if (!arriving && !LiveCardAtRest)
                return;
            if (!(_themeBinding.Card.Attachment is IHudContractCardView view))
            {
                _cardHeightProvisional = false;
                return;
            }
            _ = view.PreferredHeight;
            if (view.HeightIsProvisional)
                return;
            _cardHeightProvisional = false;
            ResizeLiveCard(_lastLiveText, animate: true);
        }

        /// <summary>
        /// Once per arrival, after the frame the dock first displays <paramref name="objective"/>.
        /// The card is drawn by then, so a prefab card reads its height again and
        /// ResizeLiveCard's arrival branch docks it, whatever height the flight docked. Unthemed nothing happens.
        /// </summary>
        private void RemeasureArrivedCard(string objective)
        {
            if (_themeBinding.Card.Attachment is IHudContractCardView)
                ResizeLiveCard(objective, animate: true);
        }

        /// <summary>
        /// While the card slot holds a prefab card, one debug line each time what sized it moves: the
        /// <paramref name="stockHeight"/>, the prefab's laid-out height, whether that height is provisional and the
        /// plate's width, read from <c>BeltDock</c>, which Core's fit narrows with Plate and Frame, in
        /// 1080p px (<see cref="HudContractCardWidth.DockedScale"/> per card unit) and card units. Nothing is
        /// formatted while they hold still.
        /// </summary>
        private void LogCardSize(float stockHeight)
        {
            if (!(_themeBinding.Card.Attachment is IHudContractCardView view))
                return;
            float preferred = view.PreferredHeight;
            bool provisional = view.HeightIsProvisional;
            RectTransform dock = view.BeltDock;
            float plate = dock != null ? dock.rect.width : 0f;
            if (stockHeight == _loggedStockHeight && preferred == _loggedPreferredHeight && plate == _loggedPlateUnits
                && provisional == _loggedProvisional)
                return;
            _loggedStockHeight = stockHeight;
            _loggedPreferredHeight = preferred;
            _loggedPlateUnits = plate;
            _loggedProvisional = provisional;
            ContractsBootstrap.Log?.LogDebug(string.Format(CultureInfo.InvariantCulture,
                "[MoonContracts] card size: stock={0:0.#} preferred={1:0.#} provisional={2} plate={3:0}px ({4:0.#}cu)",
                stockHeight, preferred, provisional ? "true" : "false",
                plate * HudContractCardWidth.DockedScale, plate));
        }
    }
}
