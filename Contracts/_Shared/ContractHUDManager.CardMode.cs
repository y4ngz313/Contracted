using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The client-local Contract Card setting (<see cref="ContractsBootstrap.ContractCardDisplay"/>), read
    /// every frame so a change applies at once. Its alpha (<see cref="ContractCardModeFade"/>) lives on a
    /// CanvasGroup of its own on <c>ContractCard</c>, under the root group the arrival and the hide fades write,
    /// so the two multiply and neither animation changes. Everything the card draws
    /// hangs under it: the stock texts and frame, the in-card sections, the alert belt (at Contracted's place or in
    /// Hairline's prefab <c>BeltDock</c>) and a prefab theme's card instance.
    ///
    /// <para><b>Wakes.</b> A new contract card and a sections-only card snap it to its target (each
    /// under its own zero or popping root alpha); a line or posted alert joining the belt, a belt line advancing a
    /// step or failing, the strip coming up,
    /// a change of the body's rows (<see cref="ContractCardModeFade.ContentKey"/>) and an in-card section taking
    /// or changing a row wake it. The quarter-second poll re-rendering the same content never does.</para>
    /// </summary>
    internal partial class ContractHUDManager
    {
        private readonly ContractCardModeFade _cardModeFade = new ContractCardModeFade();
        private CanvasGroup _modeGroup;
        // The alpha last written to _modeGroup, so a card at rest writes nothing.
        private float _modeGroupAlpha = 1f;
        // The mode fade's last answer; the group draws it times the style flicker (_flickerAlpha).
        private float _cardModeAlpha = 1f;
        private bool _cardModeReleasesFootprint;

        // Unbound config (no Contracted bootstrap yet): the card shows as in Always.
        private static ContractCardMode CardMode
        {
            get
            {
                var entry = ContractsBootstrap.ContractCardDisplay;
                return entry != null ? entry.Value : ContractCardMode.Always;
            }
        }

        /// <summary>Never: no prompt-stack room and no typewriter sound.</summary>
        private bool CardModeHidesLiveCard => ContractCardModeFade.ReleasesFootprint(CardMode);

        private void BuildCardModeGroup(GameObject card)
        {
            _modeGroup = card.AddComponent<CanvasGroup>();
            _modeGroup.interactable = false;
            _modeGroup.blocksRaycasts = false;
            _modeGroup.alpha = 1f;
            _modeGroupAlpha = 1f;
        }

        /// <summary>A snap lands this frame, before anything draws, under the card's own zero or popping alpha.</summary>
        private void WakeCardMode(bool snap)
        {
            _cardModeFade.Wake(Time.realtimeSinceStartup, snap);
            if (snap)
                TickCardMode(0f);
        }

        /// <summary>A new card: its rows' first observation is recorded, not compared, and the mode snaps.</summary>
        private void OpenCardMode()
        {
            _cardModeFade.ReseedContent();
            WakeCardMode(snap: true);
        }

        private void ObserveCardModeContent(IReadOnlyList<MoonContractObjective> objectives)
        {
            _cardModeFade.ObserveContent(ContractCardModeFade.ContentKey((int)_displayedContract, objectives),
                Time.realtimeSinceStartup);
        }

        private void TickCardMode(float deltaTime)
        {
            ContractCardMode mode = CardMode;
            // The quota intro and the first typewriter can outlast the idle interval.
            // Start reading time when the instruction has actually finished arriving.
            bool readable = _animCoroutine == null && _adapterRoot != null && _adapterRoot.gameObject.activeInHierarchy;
            _cardModeAlpha = _cardModeFade.Step(mode, Time.realtimeSinceStartup, deltaTime, readable);
            WriteModeGroupAlpha();

            bool releases = ContractCardModeFade.ReleasesFootprint(mode);
            if (releases == _cardModeReleasesFootprint)
                return;
            _cardModeReleasesFootprint = releases;
            if (releases)
                StopTypewriterSound();
            // A hidden card publishes no room already; ApplyPresentationVisibility republishes it on its return.
            if (_adapterRoot != null && _adapterRoot.gameObject.activeSelf)
                UpdateReservedPromptTop();
        }

        /// <summary>The mode fade times the settle/hide flicker, written only when it changed.</summary>
        private void WriteModeGroupAlpha()
        {
            float alpha = _cardModeAlpha * _flickerAlpha;
            if (_modeGroup == null || alpha == _modeGroupAlpha)
                return;
            _modeGroup.alpha = alpha;
            _modeGroupAlpha = alpha;
        }
    }
}
