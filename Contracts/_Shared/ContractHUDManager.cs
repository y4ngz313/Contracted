using System.Collections;
using System.Collections.Generic;
using System;
using System.Text;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Networking;
using UnityEngine.UI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Experience.Fonts;
using Y4NGZCompany.Experience.UITheme;
namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Manages the contract HUD element lifecycle and animations.
    ///
    /// <para>The component lives on a persistent, invisible GameObject. The card itself is
    /// built lazily as a child of the game's own HUD container
    /// (<c>HUDManager.HUDContainer</c>, the <c>IngamePlayerHUD</c> object on the camera-space
    /// <c>Systems/UI/Canvas</c>), so it is rendered by the UI camera with the same
    /// post-processing, group alpha, HUD animator and HideHUD behaviour as every vanilla HUD
    /// element, and it sits beneath the pause menu (a later sibling of the container) exactly
    /// like the clock and quota boxes. A ScreenSpaceOverlay canvas is only a fallback
    /// for the moment no HUD container exists. All layout math stays in the card's own
    /// 1920x1080-referenced units through a scale adapter root, so every authored size, the
    /// shared motion offset and the prompt-stack reservation keep their meaning.</para>
    /// </summary>
    internal partial class ContractHUDManager : MonoBehaviour
    {
        internal static ContractHUDManager Instance { get; private set; }

        // The card hangs off the vanilla HUD container through a scale adapter root that
        // maps the card's 1080-tall reference units onto the container's rect. The fallback
        // canvas is created only when no HUD container exists and is destroyed as soon as one
        // does. `_attachedParent` is the transform the current card was built under; a
        // destroyed or replaced parent is detected through Unity's overridden null semantics.
        private RectTransform _adapterRoot;
        private Transform _attachedParent;
        private Canvas _fallbackCanvas;
        private Canvas _hostCanvas;
        private Vector2 _adapterParentSize;
        private CanvasGroup _canvasGroup;
        private RectTransform _cardRect;
        private RectMask2D _arrivalMask;
        private float _arrivalDockedHeight;
        private float _arrivalBaseHeight;
        private bool _arrivalBeltReserved;
        private bool _arrivalFlashing;
        private RectTransform _titleRect;
        private RectTransform _objectiveRect;
        private TextMeshProUGUI _titleText;
        private TextMeshProUGUI _objectiveText;
        // The alert belt carries the escalation and hazard lines; the card has no eyebrow line or in-body hazard sections.
        private readonly ContractHudAlertBelt _alertBelt = new ContractHudAlertBelt();
        private static readonly List<ContractHudAlertSegment> _beltSegments = new List<ContractHudAlertSegment>(6);
        private static readonly StringBuilder _beltSegmentBuilder = new StringBuilder(96);
        private AudioSource _typewriterAudioSource;
        // The typing coroutines that hold the loop; it stops when the last one ends (ContractHudTypewriterHold).
        private readonly ContractHudTypewriterHold _typewriterLoop = new ContractHudTypewriterHold();
        private AudioClip _typewriterClip;
        private bool _typewriterAudioLoadFailed;
        private static bool _typewriterFallbackWarningLogged;
        private readonly List<Image> _borderImages = new List<Image>();
        // The card's and belt's hold on the active HUD theme package.
        private readonly ContractHudThemeBinding _themeBinding = new ContractHudThemeBinding();

        private Coroutine _animCoroutine;
        private Coroutine _liveCoroutine;
        private Coroutine _loadTypewriterAudioCoroutine;
        private Coroutine _objectiveTypeCoroutine;
        private Coroutine _layoutTweenCoroutine;
        private Coroutine _fadeCoroutine;
        private Coroutine _textSwapFadeCoroutine;
        private bool _vanillaFontVerified;
        // A restyle met a running arrival, advance, typewriter, cross-fade, layout tween or
        // OPTIONAL reveal; the body is re-measured once, when that card comes to rest (RemeasureAfterRestyle).
        private bool _restyleRemeasurePending;
        // The lobby warm built the card shell but not its sections yet (BuildCardSections).
        private bool _cardSectionsPending;
        private readonly Dictionary<TextMeshProUGUI, Material> _hudTextMaterials = new Dictionary<TextMeshProUGUI, Material>();

        // Boolean action steps seen complete this round stay complete on the card even if the
        // provider reports them incomplete again; each suppressed regression is logged once per key.
        private readonly HashSet<string> _pinnedCompleteKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _regressionLoggedKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> _regressedKeyScratch = new List<string>();

        // The border/corner children are created once, so this reference list is stable for the
        // lifetime of the card; the poll never looks them up by name.
        private readonly List<GameObject> _borderObjects = new List<GameObject>();
        private bool _borderObjectsCached;
        private bool _borderVisible;
        private string _cachedTitle;
        private MoonContractType _cachedTitleContract = (MoonContractType)(-1);
        private bool _cachedTitleStruck;

        private static AccessTools.FieldRef<HUDManager, bool> _hudHiddenRef;
        private static bool _hudHiddenRefResolved;

        private bool _isShowing;
        private ContractHudArrivalState _arrivalState;
        private bool _isSettled => _arrivalState.IsSettled;
        private bool _isCompact;
        private MoonContractType _displayedContract = MoonContractType.None;
        // The landing (moon and day) whose Salvage card was skipped or taken down because
        // the moon showed no contract, so a later verdict that makes the moon ordinary can show it.
        private SelectableLevel _noContractSkipLevel;
        private int _noContractSkipDay = -1;
        private string _lastLiveText = string.Empty;

        // The value lives with the footprint arithmetic that reserves it (ContractHudSkinPolicy).
        private const float SettledScale = ContractHudSkinPolicy.SettledScale;
        // The card's width, paddings, rhythm and minimum heights live with the width rule
        // (ContractHudCardWidth, ContractHudCardMetrics.For(_presentation)); a theme's card keeps the legacy numbers.
        private const float LiveCardBeltGap = 6f;
        private const float LiveCardPromptClearance = 18f;
        private const float LayoutTweenDuration = 0.24f;
        private const float TypewriterCharDelay = 0.045f;
        private const float TypewriterPitch = 0.70f;
        private const float TypewriterVolume = 0.55f;
        private const float TextSwapFadeDuration = 0.15f;
        private const float CornerMargin = 24f;
        private const float ContractMotionScale = 0.62f;
        private const string TypewriterClipFileName = "digital_text_sequence_terminal_01.wav";

        // The card's own unit space: 1 unit = 1 pixel on a 1080-tall screen, which is what
        // every constant above was authored in and what the prompt overlay's reservation reads.
        private const float ReferenceHeight = 1080f;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);
            // The card is built on demand under the vanilla HUD container (EnsureCardBuilt);
            // only the typewriter source, which belongs to this persistent object, is created here.
            _typewriterAudioSource = gameObject.AddComponent<AudioSource>();
            _typewriterAudioSource.playOnAwake = false;
            _typewriterAudioSource.loop = true;
            _typewriterAudioSource.spatialBlend = 0f;
            _typewriterAudioSource.volume = TypewriterVolume;
            _typewriterAudioSource.pitch = TypewriterPitch;
            _loadTypewriterAudioCoroutine = StartCoroutine(LoadTypewriterAudio());
            // The card's loose UI one-shots load once per session on this persistent host; a later host resumes
            // a load this one did not finish (ContractHudClipLibrary).
            ContractHudClipLibrary.EnsureLoaded(this);
            // The stack's inks follow the colour preset and the HUD theme (RepaintCardInks); the hide below resolves the style.
            RebuildCardInks();
            Hide(immediate: true);
            SceneManager.sceneLoaded += OnSceneLoaded;
            UiTheme.ThemeChanged += OnUiThemeChanged;
            // The card and belt re-resolve their theme renderers on a package change only;
            // the preset repaint stays on ThemeChanged above.
            // Belt transitions play their theme cues through one delegate made here, and a
            // package change that swapped an attachment relays the card out (OnThemeRestyled).
            _alertBelt.CuesRaised = _themeBinding.PlayBeltCues;
            _themeBinding.Restyled = OnThemeRestyled;
            // The card ink follows the drawn HUD theme, and a switch that keeps the effective preset at
            // Default raises no ThemeChanged; the binding repaints once the switch's attachments have settled.
            _themeBinding.ThemeSwitched = RepaintCardInks;
            // A new belt attachment (theme switch, re-bind) reads the belt's steady state, so a
            // lethal strip keeps its Warning across a theme round trip.
            _themeBinding.BeltSteadyCues = _alertBelt.SteadyCues;
            // The card's meaning for a prefab theme, set once; the slot keeps it across rebuilds.
            _themeBinding.Card.SetSource(_cardSource);
            _themeBinding.Subscribe();
            // The under-pause-menu channel. The card is beneath the menu by construction, so
            // it keeps drawing while the menu is open and dims with the rest of the vanilla HUD.
            GameplayUiVisibility.UnderPauseMenuVisibilityChanged += OnGameplayUiVisibilityChanged;
            Y4NGZCore.Modules.Hud.AlertTakeoverHudSignal.Changed += OnAlertTakeoverChanged;
            GameplayHudMotion.MotionSampled += OnHudMotionSampled;
            // The card needs both channels. MotionSampled follows the shared offset, which publishes
            // only when it actually moved; LayoutChanged is the explicit "re-derive your anchors" ping
            // for a resolution or safe-area change.
            GameplayHudMotion.LayoutChanged += OnHudLayoutChanged;
            ApplyPresentationVisibility(ShouldPresent());
        }

        private void OnDestroy()
        {
            ReleaseHudTextMaterials();
            SceneManager.sceneLoaded -= OnSceneLoaded;
            UiTheme.ThemeChanged -= OnUiThemeChanged;
            _themeBinding.Unsubscribe();
            GameplayUiVisibility.UnderPauseMenuVisibilityChanged -= OnGameplayUiVisibilityChanged;
            Y4NGZCore.Modules.Hud.AlertTakeoverHudSignal.Changed -= OnAlertTakeoverChanged;
            GameplayHudMotion.MotionSampled -= OnHudMotionSampled;
            GameplayHudMotion.LayoutChanged -= OnHudLayoutChanged;
            ClearTypewriterLoop();
            if (_typewriterClip != null)
            {
                Destroy(_typewriterClip);
                _typewriterClip = null;
            }
            ContractHudLayoutBridge.SetReservedPromptTop(0f);
            _controlTipOffset.Restore();
            if (Instance == this)
                Instance = null;
        }

        internal bool IsShowingMainContractCard => _isShowing && !_sectionsOnly;
        internal MoonContractType DisplayedContract => _displayedContract;

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (mode != LoadSceneMode.Single)
                return;

            if (scene.name != "SampleSceneRelay")
                Hide(immediate: true);
        }

        internal void ShowContract()
        {
            MoonContractState.RefreshAssignments("hud reveal");
            var contractType = MoonContractState.GetCurrentContract();
            _noContractSkipLevel = null;
            if (contractType == MoonContractType.None && !MoonContractState.CurrentLevelSupportsSalvageContract())
            {
                RememberNoContractSkip();
                ContractsBootstrap.Log.LogDebug("No active moon contract - skipping HUD.");
                return;
            }

            // Host assignment sync and the landing hook may both ask for the same reveal.
            // A real departure or reset clears this identity in HideCard.
            if (ContractHudArrival.AlreadyShowing(IsShowingMainContractCard, _displayedContract == contractType,
                _cardRect != null, _animCoroutine != null || _liveCoroutine != null))
                return;

            var definition = MoonContractCatalog.Get(contractType);
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] HUD reveal contract: {MoonContractState.GetCurrentContractDebugContext()}, title='{definition.Title}'.");
            // A reused sections-only card may still be visible here. Close its body
            // before font/theme/layout work or an independent poll can touch the old pixels.
            _arrivalState = _arrivalState.Begin();
            _sectionsOnly = false;
            _arrivalBaseHeight = 0f;
            _arrivalDockedHeight = 0f;
            _arrivalBeltReserved = false;
            _sideAppliedHeight = -1f;
            _restyleRemeasurePending = false;
            if (_canvasGroup != null) _canvasGroup.alpha = 0f;
            StopSideReveal(keepPending: true);
            StopLayoutTween();
            _alertBelt.Hide();
            // Every reveal's first sighting of an escalation arrives, as the card's own arrival replays.
            _alertBelt.ResetEdges();
            _displayedContract = contractType;
            // The completion pins belong to one contract for one round.
            _pinnedCompleteKeys.Clear();
            _regressionLoggedKeys.Clear();
            // The card is (re)built under whatever HUD container exists right now.
            if (!EnsureCardBuilt())
                return;
            // The lobby warm built the card before the screen could change; its host rect is read again here.
            ApplyUnitAdapter(force: false);
            // The Contract Card mode snaps under the arrival's zero alpha; the new rows seed afresh.
            OpenCardMode();
            EnsureVanillaFont();
            ApplyTheme();
            ApplyPresentationVisibility(ShouldPresent());

            if (_animCoroutine != null)
            {
                StopCoroutine(_animCoroutine);
                _animCoroutine = null;
            }
            ClearArrivalReveal();
            if (_liveCoroutine != null)
            {
                StopCoroutine(_liveCoroutine);
                _liveCoroutine = null;
            }
            if (_fadeCoroutine != null)
            {
                StopCoroutine(_fadeCoroutine);
                _fadeCoroutine = null;
            }
            StopObjectiveTypewriter();
            if (_textSwapFadeCoroutine != null)
            {
                StopCoroutine(_textSwapFadeCoroutine);
                _textSwapFadeCoroutine = null;
            }
            // A new contract fits its width afresh with no status lines from the last card, and a style change
            // that met the old card lands before the arrival lays anything out.
            ClearStatusText();
            _widthTracker.Rebound();
            ApplyCardPresentationNow();
            // No rule, segment or flicker survives from the last card (a fading one included).
            ResetStyleChrome();
            LayoutSideSection();
            ClearTypewriterLoop();

            // Tells the RoundManager.Update timing pass that this is the reveal frame, so
            // its report escapes the rate limit. It is armed here, past
            // every bail-out, so a moon with no contract never marks a reveal frame that does
            // not happen.
            MoonContractRuntimePatch.MarkRevealFrame();

            _animCoroutine = StartCoroutine(AnimateSequence());
        }

        private static double RevealMillisecondsSince(long startTimestamp)
        {
            return (System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp)
                * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        /// <summary>
        /// The current moon's no-contract verdict turned on after the landing reveal (the
        /// host saw a desk, a Special Moons change, or the host's verdict reached this client). Takes
        /// the live Salvage card down, as a moon with no contract shows none; a real contract or a
        /// sections-only card stays.
        /// </summary>
        internal bool HideSalvageCardForNoContractMoon()
        {
            if (!_isShowing || _sectionsOnly || _displayedContract != MoonContractType.None)
                return false;

            HideCard(immediate: false);
            RememberNoContractSkip();
            return true;
        }

        /// <summary>
        /// The current moon's no-contract verdict turned off after this landing's reveal
        /// skipped the Salvage card for it (or <see cref="HideSalvageCardForNoContractMoon"/> took it
        /// down). Runs that reveal now, while the ship is still landed there and no live card is
        /// showing; a sections-only card is taken over, as on the landing reveal.
        /// </summary>
        internal bool RestoreSalvageCardForOrdinaryMoon()
        {
            StartOfRound start = StartOfRound.Instance;
            if (start == null || _noContractSkipLevel == null || !ReferenceEquals(start.currentLevel, _noContractSkipLevel)
                || LandingDay(start) != _noContractSkipDay || !start.shipHasLanded || start.shipIsLeaving || start.inShipPhase)
                return false;
            if (_isShowing && !_sectionsOnly)
                return false;

            ShowContract();
            return true;
        }

        private void RememberNoContractSkip()
        {
            StartOfRound start = StartOfRound.Instance;
            _noContractSkipLevel = start != null ? start.currentLevel : null;
            _noContractSkipDay = start != null ? LandingDay(start) : -1;
        }

        // One landing is a moon on a day, as SpecialMoonRule keys its desk probe.
        private static int LandingDay(StartOfRound start) => start.gameStats != null ? start.gameStats.daysSpent : 0;

        /// <summary>
        /// Takes the card down and forgets a skipped Salvage reveal. The lifecycle callers
        /// (departure, ship ready to land, end of game, disconnect, scene load) end the landing that skip
        /// belonged to, and the manager outlives lobbies, so a later landing on the same moon and day
        /// must not inherit it. The two mid-landing hides that keep it, the no-contract suppression and a
        /// sections-only card closing, call <see cref="HideCard"/>.
        /// </summary>
        internal void Hide(bool immediate = false)
        {
            _noContractSkipLevel = null;
            _noContractSkipDay = -1;
            HideCard(immediate);
        }

        private void HideCard(bool immediate)
        {
            if (_animCoroutine != null)
            {
                StopCoroutine(_animCoroutine);
                _animCoroutine = null;
            }

            if (_liveCoroutine != null)
            {
                StopCoroutine(_liveCoroutine);
                _liveCoroutine = null;
            }

            if (_fadeCoroutine != null)
            {
                StopCoroutine(_fadeCoroutine);
                _fadeCoroutine = null;
            }

            if (_textSwapFadeCoroutine != null)
            {
                StopCoroutine(_textSwapFadeCoroutine);
                _textSwapFadeCoroutine = null;
            }

            StopObjectiveTypewriter();
            ClearTypewriterLoop();
            StopLayoutTween();
            ClearArrivalReveal();
            _arrivalDockedHeight = 0f;
            _arrivalBaseHeight = 0f;
            _arrivalBeltReserved = false;
            _restyleRemeasurePending = false;
            // A fading hide keeps its chrome drawn for the collapse and flicker before the fade (PlayHideChrome).
            ResetPresentation(keepChrome: !immediate && _canvasGroup != null);
            // Every in-card section re-reads its source next frame as a first sighting.
            ResetSideSection();
            // Pity-timer and other word-pulse requests belong to one round and one lobby.
            ContractHudWordPulse.Clear();
            _pinnedCompleteKeys.Clear();
            _regressionLoggedKeys.Clear();
            _alertBelt.Hide();
            ContractHudAlerts.Clear();
            Core.Compatibility.WeatherChangeAlerts.Reset();
            _sectionsOnly = false;
            _isShowing = false;
            _arrivalState = _arrivalState.Begin();
            _isCompact = false;
            _displayedContract = MoonContractType.None;
            _lastLiveText = string.Empty;
            // A fading card keeps its content until FadeOut ends; any other hide empties it now. The
            // strip is already gone (_alertBelt.Hide above), so the fading card's belt goes now too.
            if (immediate || _canvasGroup == null)
            {
                PublishCardSource();
                // The status lines go with the rest of an emptied card; a fading card keeps them until FadeOut ends.
                ClearStatusText();
            }
            else
                _cardSource.PublishBeltHidden();
            ApplyPresentationVisibility(ShouldPresent());
            ContractHudLayoutBridge.SetReservedPromptTop(0f);

            // The card may not exist yet, or its scene may already have taken it.
            // A hidden card takes a pending style change now (a fading one at the end of FadeOut).
            if (_canvasGroup == null)
            {
                ApplyPendingCardPresentation(restyleLiveCard: false);
                return;
            }

            if (immediate)
            {
                _canvasGroup.alpha = 0f;
                ApplyPendingCardPresentation(restyleLiveCard: false);
                return;
            }

            BeginHideFade();
        }

        /// <summary>
        /// Opens the settled card with no moon contract for its in-card sections (the
        /// ship-power fault and the optional objectives). Title, icon and body stay off while
        /// <see cref="_sectionsOnly"/> holds; a later ShowContract takes the card over.
        /// </summary>
        private bool OpenSectionsOnlyCard()
        {
            if (!EnsureCardBuilt())
                return false;
            if (_fadeCoroutine != null)
            {
                StopCoroutine(_fadeCoroutine);
                _fadeCoroutine = null;
            }
            // The sections fit their own width, with no status lines left from a faded body and any pending style.
            ClearStatusText();
            _widthTracker.Rebound();
            ApplyCardPresentationNow();

            _sectionsOnly = true; _isShowing = true; _arrivalState = _arrivalState.Dock(); _isCompact = true;
            _canvasGroup.alpha = 1f; _cardRect.localScale = Vector3.one * SettledScale;
            // No title or main block, so no flicker or rule; Bracket draws a segment beside each shown side block.
            ResetStyleChrome();
            _chromeLive = true;
            // The card pops in, and the Contract Card mode snaps with it.
            OpenCardMode();
            _titleText.text = string.Empty; _objectiveText.text = string.Empty;
            PublishCardSource();
            _cardRect.anchoredPosition = GetMotionAdjustedSettledPosition();
            _liveCoroutine = StartCoroutine(LiveUpdateLoop());
            ApplyUnitAdapter(false);
            ApplyTheme();
            ApplyPresentationVisibility(ShouldPresent());
            return true;
        }

        /// <summary>
        /// Makes sure a card exists under the current vanilla HUD container, building or
        /// rebuilding it when the container appeared, changed or was destroyed with its scene.
        /// Falls back to an overlay canvas of its own only while no HUD container exists, and
        /// tears that fallback down the moment the real container is available. Returns false
        /// only if nothing at all could host the card. The card is built at alpha 0, so the
        /// lobby warm builds it long before the reveal shows anything.
        /// A card the warm left with its sections pending is finished here, so every
        /// caller other than the warm still gets the whole card.
        /// </summary>
        internal bool EnsureCardBuilt()
        {
            if (!EnsureCardShellBuilt(out _))
                return false;
            if (_cardSectionsPending)
                BuildCardSections();
            return true;
        }

        /// <summary>
        /// The root, card rect, border and the two card texts, without the sections
        /// (<see cref="BuildCardSections"/>). <paramref name="built"/> says whether this call
        /// built them, so the lobby warm reports only the frame that paid for it.
        /// </summary>
        private bool EnsureCardShellBuilt(out bool built)
        {
            built = false;
            Transform hudContainer = ResolveVanillaHudContainer();
            Transform target = hudContainer != null ? hudContainer : EnsureFallbackCanvas().transform;

            // Unity's overridden equality: a destroyed adapter root or parent compares equal to
            // null here, so a container that went away with its scene forces a rebuild.
            if (_adapterRoot != null && _attachedParent != null && _attachedParent == target)
                return true;

            // Release any theme attachment while the old views still exist.
            _themeBinding.Unbind();
            // A provisional height read belongs to the attachment just released.
            _cardHeightProvisional = false;
            // The status fade drives a text that goes with the old tree.
            StopStatusFade();
            if (_adapterRoot != null)
                Destroy(_adapterRoot.gameObject);
            ReleaseHudTextMaterials();
            _adapterRoot = null;
            _canvasGroup = null;
            _cardRect = null;
            _modeGroup = null;
            // The flicker's blip and alpha went with the old card; the new one starts at rest.
            CancelFlicker();
            _arrivalMask = null;
            _arrivalFlashing = false;
            if (hudContainer != null && _fallbackCanvas != null)
            {
                Destroy(_fallbackCanvas.gameObject);
                _fallbackCanvas = null;
            }

            BuildCardShell(target);
            _attachedParent = target;
            built = true;
            return _adapterRoot != null;
        }

        // The manager, the card shell and the card's sections (RunLobbyWarmStage).
        internal const int LobbyWarmStageCount = 3;

        /// <summary>
        /// True once every vanilla input the card build reads exists: the HUD container, laid out (the
        /// unit adapter reads its size), and the clock and weight counter texts the card's face and
        /// material come from. The lobby warm starts here, so the card it builds is the one a landing
        /// build would make.
        /// </summary>
        internal static bool LobbyWarmInputsReady()
        {
            HUDManager hud = HUDManager.Instance;
            if (hud == null || hud.HUDContainer == null || hud.clockNumber == null || hud.weightCounter == null)
                return false;
            var container = hud.HUDContainer.transform as RectTransform;
            return container != null && container.rect.width >= 1f && container.rect.height >= 1f;
        }

        /// <summary>
        /// One stage of the lobby warm per frame, so the manager, the card shell and the card's
        /// sections (with the card fonts verified, which the reveal would otherwise do) each take a step.
        /// Nothing is shown: the card stays at alpha 0 until the reveal. A stage with nothing left to
        /// build (the manager exists, or the card already sits under this HUD) does nothing and reports nothing.
        /// </summary>
        internal static void RunLobbyWarmStage(int stage)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            string receipt;
            if (stage == 0)
            {
                if (Instance != null)
                    return;
                EnsureInstance();
                receipt = "HUD.Warm.EnsureInstance";
            }
            else
            {
                ContractHUDManager hud = Instance;
                if (hud == null)
                    return;
                if (stage == 1)
                {
                    if (!hud.EnsureCardShellBuilt(out bool built) || !built)
                        return;
                    receipt = "HUD.Warm.EnsureCardBuilt.Card";
                }
                else
                {
                    if (hud._adapterRoot == null || !hud._cardSectionsPending)
                        return;
                    hud.EnsureCardBuilt();
                    // The font scan and the card's face are settled here, not on the reveal frame.
                    hud.EnsureVanillaFont();
                    receipt = "HUD.Warm.EnsureCardBuilt.Sections";
                }
            }

            ContractsBootstrap.Log?.LogInfo(
                "[MoonContracts.Timing] HUD warm step " + (stage + 1) + "/" + LobbyWarmStageCount + ": "
                + receipt + "=" + RevealMillisecondsSince(start).ToString("0.00") + "ms");
        }

        private static Transform ResolveVanillaHudContainer()
        {
            HUDManager hud = HUDManager.Instance;
            GameObject container = hud != null ? hud.HUDContainer : null;
            return container != null ? container.transform : null;
        }

        /// <summary>
        /// The overlay canvas used only when no vanilla HUD container exists when a card is
        /// requested. Its scaler gives the card's units the same 1080-tall reference space
        /// as the container does.
        /// </summary>
        private Canvas EnsureFallbackCanvas()
        {
            if (_fallbackCanvas != null)
                return _fallbackCanvas;

            var canvasGo = new GameObject("FallbackCanvas");
            canvasGo.transform.SetParent(transform, false);
            _fallbackCanvas = canvasGo.AddComponent<Canvas>();
            _fallbackCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _fallbackCanvas.sortingOrder = 100;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, ReferenceHeight);
            scaler.matchWidthOrHeight = 1f;
            return _fallbackCanvas;
        }

        private void BuildCardShell(Transform parent)
        {
            // No GraphicRaycaster. The card is presentation only — it has no pointer
            // handlers, no Selectables, and the root CanvasGroup sets blocksRaycasts and
            // interactable false — so it never takes part in an EventSystem pointer query.
            var rootGo = new GameObject("Y4NGZ_ContractHud", typeof(RectTransform), typeof(CanvasGroup));
            rootGo.transform.SetParent(parent, false);
            // Last sibling: over the vanilla HUD's own children, still under QuickMenu, which is
            // a later sibling of the container on the same canvas.
            rootGo.transform.SetAsLastSibling();
            _adapterRoot = rootGo.GetComponent<RectTransform>();
            _adapterRoot.anchorMin = new Vector2(0.5f, 0.5f);
            _adapterRoot.anchorMax = new Vector2(0.5f, 0.5f);
            _adapterRoot.pivot = new Vector2(0.5f, 0.5f);
            _canvasGroup = rootGo.GetComponent<CanvasGroup>();
            _canvasGroup.interactable = false;
            _canvasGroup.blocksRaycasts = false;
            _canvasGroup.alpha = 0f;

            Canvas host = parent.GetComponentInParent<Canvas>();
            _hostCanvas = host != null ? host.rootCanvas : null;
            _borderImages.Clear();
            _borderObjects.Clear();
            _borderObjectsCached = false;
            _vanillaFontVerified = false;
            ContractHudLayoutBridge.SetReservedPromptTop(0f);
            ApplyUnitAdapter(force: true);

            var cardGo = new GameObject("ContractCard", typeof(RectTransform), typeof(RectMask2D));
            cardGo.transform.SetParent(_adapterRoot, false);
            _cardRect = cardGo.GetComponent<RectTransform>();
            _arrivalMask = cardGo.GetComponent<RectMask2D>();
            _arrivalMask.enabled = false;
            // The Contract Card mode's own group (ContractHUDManager.CardMode.cs).
            BuildCardModeGroup(cardGo);
            _cardRect.anchorMin = Vector2.one;
            _cardRect.anchorMax = Vector2.one;
            _cardRect.pivot = Vector2.one;
            _cardRect.anchoredPosition = GetSettledPosition();

            // No filled backdrop. The vanilla clock and quota boxes are the DialogueBoxSimple
            // frame over nothing — the world reads straight through them — and the card follows.
            // Reuse the actual clock artwork with its rendered slice width, without its tilt.
            CreateBorder(cardGo.transform);

            var titleGo = new GameObject("TitleText");
            titleGo.transform.SetParent(cardGo.transform, false);
            _titleText = titleGo.AddComponent<TextMeshProUGUI>();
            // 24 px once docked (ContractHudSkinPolicy.TitleFontSize).
            _titleText.fontSize = ContractHudSkinPolicy.TitleFontSize;
            // One weight across the card: the vanilla clock and quota boxes set their
            // headers in the regular face.
            _titleText.fontStyle = FontStyles.Normal;
            _titleText.color = ContractUiTheme.Role(ContractUiTheme.CardLook.TextRole);
            _titleText.alignment = TextAlignmentOptions.TopLeft;
            _titleText.enableWordWrapping = false;
            _titleText.overflowMode = TextOverflowModes.Overflow;
            _titleText.raycastTarget = false;
            // The departed Shadow Raid title is struck with a TMP tag, so rich text is
            // on by intent, not by TMP's default. BuildLiveTitle escapes the name it wraps.
            _titleText.richText = true;
            _titleRect = _titleText.rectTransform;
            AssignVanillaFont(_titleText);

            var objGo = new GameObject("ObjectiveText");
            objGo.transform.SetParent(cardGo.transform, false);
            _objectiveText = objGo.AddComponent<TextMeshProUGUI>();
            // The presentation's body size; ApplyCardStyleToNodes re-asserts it after every restyle.
            _objectiveText.fontSize = ContractHudSkinPolicy.ActionFontSize(StackStyled, Screen.height);
            _objectiveText.fontStyle = FontStyles.Normal;
            _objectiveText.color = ContractUiTheme.Role(ContractUiTheme.CardLook.TextRole);
            _objectiveText.alignment = TextAlignmentOptions.TopLeft;
            _objectiveText.enableWordWrapping = true;
            _objectiveText.overflowMode = TextOverflowModes.Overflow;
            _objectiveText.richText = true;
            _objectiveText.raycastTarget = false;
            _objectiveRect = _objectiveText.rectTransform;
            AssignVanillaFont(_objectiveText);
            // Row cues are vertex edits on this text, so they belong to this card build.
            _rowCues = new ContractHudRowCueRenderer(_objectiveText);
            BuildPresentationArt(cardGo.transform);
            // The stack's status lines, under the body so a theme that hides the body hides them.
            BuildStatusText();
            // Minimal's rule and Bracket's segments, our own nodes under the card.
            BuildStyleChrome();

            // The UI camera culls to the UI layer alone; a freshly created object is on Default
            // and would never be drawn. Every child inherits the container's layer.
            ApplyLayerRecursively(rootGo, parent.gameObject.layer);
            // An active theme's card renderer takes the finished shell over.
            _themeBinding.BindCard(_cardRect);
            _cardSectionsPending = true;
            // The new nodes take the presentation, resolved again now the slot may hold a theme, at a fresh width.
            _widthTracker.Rebound();
            ResolveCardStyleTarget();
            if (_presentationPending)
                ApplyCardPresentation(restyleLiveCard: false);
            else
                ApplyCardStyleToNodes();
        }

        /// <summary>
        /// The belt and the in-card sections, built under the shell, then the first layout.
        /// Every reader of these parts
        /// already treats an unbuilt one as absent, and a shown card always went through
        /// <see cref="EnsureCardBuilt"/>, which runs this first.
        /// </summary>
        private void BuildCardSections()
        {
            _cardSectionsPending = false;
            Transform card = _cardRect;
            // The belt sits between the title rule and the objective body. Built after
            // the body so it draws over the backdrop but under nothing that matters.
            _alertBelt.Build(card, AssignBeltFont);
            BuildSideSection(card);
            ApplyCardLayout(_cardRect.sizeDelta);
            ApplyLayerRecursively(_adapterRoot.gameObject, _adapterRoot.parent.gameObject.layer);
            _themeBinding.BindBelt(_alertBelt.Root);
            // The sections take the presentation's markers, size and divider alpha; the belt its chrome and its
            // label's face, which a theme bound just now holds at the Framed look and the clone face (ReFaceBelt).
            ApplyCardStyleToNodes();
            ApplyBeltStyle();
        }

        private static void ApplyLayerRecursively(GameObject root, int layer)
        {
            root.layer = layer;
            Transform t = root.transform;
            for (int i = 0; i < t.childCount; i++)
                ApplyLayerRecursively(t.GetChild(i).gameObject, layer);
        }

        /// <summary>
        /// Sizes and scales the adapter root so the card's 1080-tall reference units map
        /// onto the host rect: on the vanilla HUD container that is the 16:9 rect the game's
        /// aspect fitter maintains (about 900x506 canvas units, so one card unit is 0.469 of
        /// them), on the fallback canvas it is the canvas itself (one to one). Re-run on layout
        /// changes and on the live poll; writes only when the host rect actually changed.
        /// </summary>
        private void ApplyUnitAdapter(bool force)
        {
            if (_adapterRoot == null)
                return;

            var parentRect = _adapterRoot.parent as RectTransform;
            Vector2 parentSize = parentRect != null ? parentRect.rect.size : Vector2.zero;
            if (parentSize.x < 1f || parentSize.y < 1f)
            {
                // Not laid out yet: fall back to the host canvas's own extent in canvas units.
                float canvasScale = _hostCanvas != null && _hostCanvas.scaleFactor > 0.001f
                    ? _hostCanvas.scaleFactor
                    : Mathf.Max(0.001f, Screen.height / ReferenceHeight);
                parentSize = new Vector2(Screen.width / canvasScale, Screen.height / canvasScale);
            }

            if (!force && (parentSize - _adapterParentSize).sqrMagnitude < 0.25f)
                return;

            _adapterParentSize = parentSize;
            float unitScale = parentSize.y / ReferenceHeight;
            _adapterRoot.localScale = new Vector3(unitScale, unitScale, 1f);
            _adapterRoot.anchoredPosition = Vector2.zero;
            _adapterRoot.sizeDelta = new Vector2(parentSize.x / unitScale, ReferenceHeight);

            if (!force && _cardRect != null && _isShowing)
            {
                if (_isSettled)
                    _cardRect.anchoredPosition = GetMotionAdjustedSettledPosition();
                UpdateReservedPromptTop();
            }
        }

        /// <summary>Screen pixels per card unit, for converting the safe-area insets.</summary>
        private float PixelsPerCardUnit()
        {
            float canvasScale = _hostCanvas != null && _hostCanvas.scaleFactor > 0.001f
                ? _hostCanvas.scaleFactor
                : Mathf.Max(0.001f, Screen.height / ReferenceHeight);
            float unitScale = _adapterRoot != null ? _adapterRoot.localScale.y : 1f;
            return Mathf.Max(0.001f, canvasScale * unitScale);
        }





        /// <summary>
        /// The card can be built before HUDManager exists, so the initial
        /// AssignVanillaFont can miss the terminal font. Re-assert it on the first
        /// reveal that runs with a live HUDManager.
        /// </summary>
        private void EnsureVanillaFont()
        {
            var hud = HUDManager.Instance;
            // Wait until the HUD clock's shared material exists so CarryHudUnderlay copies the dark drop-shadow underlay.
            if (_vanillaFontVerified || hud == null || hud.clockNumber == null || hud.clockNumber.fontSharedMaterial == null)
                return;

            AssignCardFonts();
            _alertBelt.AssignFont(AssignBeltFont);
            _vanillaFontVerified = true;
            // The fonts were re-assigned, so attached themes re-assert their own first, and
            // the belt pass is measured with those; the in-card sections re-measure on their next tick.
            _themeBinding.RefreshStyle();
            _alertBelt.Remeasure();
        }

        /// <summary>Every card text and the in-card sections take the current presentation's face.</summary>
        private void AssignCardFonts()
        {
            if (_titleText != null)
                AssignVanillaFont(_titleText);
            if (_objectiveText != null)
                AssignVanillaFont(_objectiveText);
            if (_statusText != null)
                AssignVanillaFont(_statusText);
            AssignSideSectionFonts();
        }

        /// <summary>A card text or section: the face of the current presentation.</summary>
        private void AssignVanillaFont(TextMeshProUGUI tmp) => AssignVanillaFont(tmp, StackStyled);

        /// <summary>
        /// The alert belt label: #2226 D2 applies the same distance-field 3270 + clock drop-shadow underlay clone
        /// across Vanilla card styles and themed belts alike.
        /// </summary>
        private void AssignBeltFont(TextMeshProUGUI tmp)
        {
            _beltStockFace = BeltStockFace;
            AssignVanillaFont(tmp, stackStyled: StackStyled);
        }

        private void AssignVanillaFont(TextMeshProUGUI tmp, bool stackStyled)
        {
            // #2226 D2: both Vanilla card styles (Framed, Minimal, Bracket) and Themed base cards use the true
            // distance-field 3270 asset with a per-text material clone carrying the clock's dark drop-shadow underlay.
            if (VanillaFonts.TryGetHud3270Sdf(out TMP_FontAsset sdf))
            {
                Material source = sdf.material;
                if (source != null)
                {
                    Material look = VanillaFonts.HudClockMaterial();

                    if (_hudTextMaterials.TryGetValue(tmp, out var material) && material != null && material.shader != source.shader)
                    {
                        // A clone made from the clock material on another shader: start over from the SDF one.
                        Destroy(material);
                        material = null;
                    }

                    if (material == null)
                    {
                        material = new Material(source);
                        material.name = "ContractHUD " + tmp.name;
                        _hudTextMaterials[tmp] = material;
                    }
                    else
                    {
                        material.CopyPropertiesFromMaterial(source);
                        material.shaderKeywords = source.shaderKeywords;
                    }

                    if (look != null)
                        VanillaFonts.CarryHudUnderlay(material, look);
                    ContractHudTextFace.TryApplyUnderlaid(tmp, sdf, material, default);
                    tmp.UpdateMeshPadding();
                    return;
                }
            }

            if (ContractHudTextFace.TryApplyUnderlaid(tmp, null, null, stackStyled ? VanillaHudText.StockFace(HUDManager.Instance) : default))
                return;

            // No distance-field 3270 loaded: the clock font and a clone of the clock's material.
            if (HUDManager.Instance != null && HUDManager.Instance.clockNumber != null)
            {
                TextMeshProUGUI clock = HUDManager.Instance.clockNumber;
                var vanillaFont = clock.font;
                if (vanillaFont != null)
                {
                    tmp.font = vanillaFont;
                    // Preserve the complete vanilla preset, including its own shadow settings.
                    // Own the copy so TMP never modifies the clock's shared material.
                    if (clock.fontSharedMaterial != null)
                    {
                        if (!_hudTextMaterials.TryGetValue(tmp, out var material))
                        {
                            material = new Material(clock.fontSharedMaterial);
                            material.name = "ContractHUD " + tmp.name;
                            _hudTextMaterials.Add(tmp, material);
                        }
                        else
                            material.CopyPropertiesFromMaterial(clock.fontSharedMaterial);
                        tmp.fontSharedMaterial = material;
                        tmp.UpdateMeshPadding();
                    }
                    return;
                }
            }

            var fonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
            foreach (var f in fonts)
            {
                if (f.name.Contains("3270") || f.name.Contains("edunline") || f.name.Contains("EdgeOf"))
                {
                    tmp.font = f;
                    return;
                }
            }
        }

        private void ReleaseHudTextMaterials()
        {
            foreach (var material in _hudTextMaterials.Values)
                if (material != null) Destroy(material);
            _hudTextMaterials.Clear();
        }

        private void CreateBorder(Transform parent)
        {
            _cardFrame = ContractHudFrame.Create(parent, "BorderFrame");
            _borderImages.Add(_cardFrame);
        }

        private IEnumerator AnimateSequence()
        {
            yield return AnimateApprovedArrival();
        }

        private IEnumerator TypewriterText(TextMeshProUGUI tmp, string fullText, ContractHudTypewriterOwner owner, int startVisibleCharacters = 0)
        {
            tmp.text = fullText ?? string.Empty;
            tmp.maxVisibleCharacters = 0;
            tmp.ForceMeshUpdate();

            int visibleCharacters = tmp.textInfo.characterCount;
            int startVisible = Mathf.Clamp(startVisibleCharacters, 0, visibleCharacters);
            if (visibleCharacters <= 0)
            {
                tmp.maxVisibleCharacters = int.MaxValue;
                yield break;
            }

            tmp.maxVisibleCharacters = startVisible;
            if (startVisible >= visibleCharacters)
            {
                tmp.maxVisibleCharacters = int.MaxValue;
                yield break;
            }

            StartTypewriterLoop(owner);

            for (int i = startVisible + 1; i <= visibleCharacters; i++)
            {
                tmp.maxVisibleCharacters = i;
                yield return new WaitForSecondsRealtime(TypewriterCharDelay);
            }

            tmp.maxVisibleCharacters = int.MaxValue;

            ReleaseTypewriterLoop(owner);
        }

        private Vector2 GetCenteredPosition()
        {
            // The adapter root is the card's whole coordinate space, sized in card units.
            float hostWidth = _adapterRoot != null && _adapterRoot.rect.width > 1f
                ? _adapterRoot.rect.width
                : Screen.width / Mathf.Max(0.001f, Screen.height / ReferenceHeight);
            float hostHeight = _adapterRoot != null && _adapterRoot.rect.height > 1f
                ? _adapterRoot.rect.height
                : ReferenceHeight;
            Vector2 scaledSize = _cardRect.sizeDelta * _cardRect.localScale.x;
            return new Vector2(
                -hostWidth * 0.5f + scaledSize.x * 0.5f,
                -hostHeight * 0.5f + scaledSize.y * 0.5f);
        }

        private Vector2 GetSettledPosition()
        {
            float pixelsPerUnit = PixelsPerCardUnit();
            Rect safeArea = Screen.safeArea;
            float rightInset = Mathf.Max(0f, Screen.width - safeArea.xMax) / pixelsPerUnit;
            float topInset = Mathf.Max(0f, Screen.height - safeArea.yMax) / pixelsPerUnit;
            float beltOffset = 0f;
            if (BeltShownOrReserved)
            {
                // A themed belt is measured (Hairline docks it above the card in its prefab's
                // BeltDock, so the card moves down by that reach; a belt docked under the card needs no
                // push-down); the Vanilla strip above the card keeps its constant.
                bool themed = _themeBinding.Belt.IsThemed;
                float above = 0f;
                if (themed)
                    MeasureBeltExtents(out above, out _);
                beltOffset = ContractHudSkinPolicy.BeltPushDown(themed,
                    ContractHudAlertBelt.Height + LiveCardBeltGap, above, SettledScale);
            }
            return new Vector2(-(CornerMargin + rightInset), -(CornerMargin + topInset + beltOffset));
        }

        // The belt shows (docked) or is reserved for the arrival destination: it occupies screen space.
        private bool BeltShownOrReserved
            => (_isSettled && _alertBelt.IsActive) || (!_isSettled && _arrivalBeltReserved);

        // GetWorldCorners' reused output, so measuring a themed belt never allocates.
        private static readonly Vector3[] BeltCorners = new Vector3[4];

        /// <summary>
        /// How far the belt reaches above the card's top edge and below its bottom edge, in
        /// ContractCard-local units (0 where it does not). A theme may re-parent the belt, so its rect is
        /// measured rather than assumed.
        /// </summary>
        private void MeasureBeltExtents(out float above, out float below)
        {
            above = 0f;
            below = 0f;
            var belt = _alertBelt.Root as RectTransform;
            if (_cardRect == null || belt == null)
                return;
            belt.GetWorldCorners(BeltCorners);
            float top = float.MinValue, bottom = float.MaxValue;
            for (int i = 0; i < BeltCorners.Length; i++)
            {
                float y = _cardRect.InverseTransformPoint(BeltCorners[i]).y;
                if (y > top) top = y;
                if (y < bottom) bottom = y;
            }
            Rect card = _cardRect.rect;
            above = Mathf.Max(0f, top - card.yMax);
            below = Mathf.Max(0f, card.yMin - bottom);
        }

        private Vector2 GetMotionAdjustedSettledPosition()
        {
            // Plus the style flicker's blip, so the per-frame settled writes keep it while it runs.
            return GetSettledPosition() + GameplayHudMotion.CurrentOffset * ContractMotionScale + new Vector2(_flickerOffset, 0f);
        }

        private IEnumerator LiveUpdateLoop()
        {
            while (_isShowing)
            {
                // Vanilla hides its own HUD for cutscenes, the death transition and the
                // fired sequence. The card is a HUD surface, so it follows. The state is
                // re-read every tick, so the card comes back on the next poll once the hide
                // clears; nothing latches.
                bool hudHidden = IsVanillaHudHidden();
                // The host rect can change with the resolution; one rect read per poll.
                ApplyUnitAdapter(force: false);
                ApplyPresentationVisibility(GameplayUiVisibility.IsVisibleUnderPauseMenu && !hudHidden
                    && !Y4NGZCore.Modules.Hud.AlertTakeoverHudSignal.IsActive);

                // A dead or spectating local player cannot act on the card, so the whole
                // poll body — including the salvage scans — is skipped until they respawn.
                if (!hudHidden && !IsLocalPlayerSpectating())
                {
                    // Two vanilla field reads per poll; posts a belt segment on change.
                    Core.Compatibility.WeatherChangeAlerts.Sample();
                    RenderLivePanel(force: false);
                    // The vanilla tip stack changes with whatever the player is looking at, and
                    // that never routes through a card layout event. Re-checking on the live tick keeps
                    // a tip that lights up mid-round from landing on the card; the call writes only
                    // when the required offset actually moved.
                    UpdateReservedPromptTop();
                }

                yield return new WaitForSecondsRealtime(0.25f);
            }
        }

        /// <summary>
        /// <c>HUDManager.HideHUD(bool)</c> is the vanilla entry point, but the state it
        /// writes (<c>hudHidden</c>) is private, so it is read through a cached field ref
        /// rather than patched. A failed resolve degrades to "not hidden".
        /// </summary>
        private static bool IsVanillaHudHidden()
        {
            var hud = HUDManager.Instance;
            if (hud == null)
                return false;

            if (!_hudHiddenRefResolved)
            {
                _hudHiddenRefResolved = true;
                try
                {
                    _hudHiddenRef = AccessTools.FieldRefAccess<HUDManager, bool>("hudHidden");
                }
                catch (Exception e)
                {
                    _hudHiddenRef = null;
                    ContractsBootstrap.Log?.LogWarning(
                        "[MoonContracts] HUDManager.hudHidden is unavailable; the contract card will not follow vanilla HUD hides: "
                        + e.Message);
                }
            }

            if (_hudHiddenRef == null)
                return false;

            return _hudHiddenRef(hud);
        }

        private static bool IsLocalPlayerSpectating()
        {
            var network = GameNetworkManager.Instance;
            var local = network != null ? network.localPlayerController : null;
            if (local == null)
                return false;

            // Spectating always implies isPlayerDead, and vanilla only clears
            // spectatedPlayerScript on revive, so the death flag is the safe signal: a stale
            // spectate reference must never freeze a living player's card.
            return local.isPlayerDead;
        }

        private void RenderLivePanel(bool force)
        {
            if (_displayedContract == MoonContractType.None && !MoonContractState.CurrentLevelSupportsSalvageContract())
                return;
            bool beltChanged = UpdateAlertBelt();
            if (_isSettled) _cardRect.anchoredPosition = GetMotionAdjustedSettledPosition();
            // The ticker and state gathering continue, but volatile counter updates must not
            // interrupt the check/expand/type/collapse transaction.
            var objectives = GetPresentedObjectives();
            // A change of the body's rows wakes a faded card; the same rows re-rendered never do.
            ObserveCardModeContent(objectives);
            // Judged before the busy gate, so the tracker always compares consecutive polls.
            ConsumeChangeDetection(objectives, seedOnly: false);
            var next = ContractHudObjectivePresentation.Select(objectives);
            bool interrupted = _presentationBusy;
            if (interrupted)
            {
                if (!next.HasValue || !next.Value.IsFailed) return;
                StopObjectiveTypewriter();
                _objectiveText.alpha = 1f;
            }
            var completed = ContractHudObjectivePresentation.CompletedPrevious(objectives, _activeObjective, next);
            _activeObjective = next;
            if (!force && completed.HasValue && ContractHudObjectivePresentation.BlackoutPair(objectives) == null)
            {
                _objectiveTypeCoroutine = StartCoroutine(AnimateObjectiveAdvance(completed.Value, _audioEligibleForLastPoll));
                return;
            }
            _isCompact = true;
            // Unthemed, the body is the stack's main row(s) and its status lines change on their own (a
            // countdown); a theme's card keeps the legacy merged body.
            bool stack = StackStyled;
            string nextText = stack ? ComposeStackBody(objectives) : BuildLiveObjectiveText(objectives);
            if (stack && !force && !interrupted && nextText == _lastLiveText && StatusValueOnlyChanged)
            {
                // Only a status line's value moved (a countdown's digits): it swaps in place and the card re-measures;
                // the title, the theme pass and the body stay as they are (an interrupted advance re-renders in full).
                _cardSource.Step = ContractHudCardRows.Live(_displayedContract, objectives, _cardSource.Rows);
                PublishCardSource();
                if (ContractHudObjectivePresentation.IsDriveDeparted(next) != _titleStruck)
                    ApplyLiveTitle(next);
                ShowStatusBlock(crossFade: false);
                ResizeLiveCard(_lastLiveText, animate: true);
                if (beltChanged) _themeBinding.RefreshLayout();
                return;
            }
            if (!force && nextText == _lastLiveText && !(stack && StatusBlockChanged))
            {
                // The struck title follows the selected row, not the body text. The
                // arrival and advance sequences write the body without passing here, so a card
                // that reached the departed row that way strikes its title on the next poll.
                if (ContractHudObjectivePresentation.IsDriveDeparted(next) != _titleStruck)
                    ApplyLiveTitle(next);
                if (beltChanged)
                {
                    ApplyCardLayout(_cardRect.sizeDelta);
                    // The belt's dock showing or hiding lays a prefab card out again, so its height is read
                    // again (a height last read while its instance was inactive goes with it); the stock card keeps its
                    // size.
                    if (BeltChangedCardHeight() != _cardRect.sizeDelta.y)
                        ResizeLiveCard(_lastLiveText, animate: true);
                    _themeBinding.RefreshLayout();
                    UpdateReservedPromptTop();
                }
                return;
            }
            _cardSource.Step = ContractHudCardRows.Live(_displayedContract, objectives, _cardSource.Rows);
            ApplyLiveTitle(next);
            ApplyObjectiveText(nextText, force);
            if (stack)
                ShowStatusBlock(crossFade: !force);
        }

        /// <summary>Writes the live title and its struck state together, then re-tints it.</summary>
        private void ApplyLiveTitle(MoonContractObjective? selected)
        {
            _titleStruck = ContractHudObjectivePresentation.IsDriveDeparted(selected);
            _titleText.text = BuildLiveTitle();
            ApplyTheme();
            PublishCardSource();
        }

        private void ApplyObjectiveText(string nextText, bool force, bool fadeSwap = false)
        {
            StopObjectiveTypewriter();
            _lastLiveText = nextText;
            ResizeLiveCard(nextText, animate: !force);

            if (fadeSwap && isActiveAndEnabled)
            {
                // Full <-> compact layout swaps cross-fade the body text instead of
                // snapping.
                if (_textSwapFadeCoroutine != null)
                    StopCoroutine(_textSwapFadeCoroutine);
                _textSwapFadeCoroutine = StartCoroutine(FadeObjectiveSwap(nextText));
                return;
            }

            _objectiveText.alpha = 1f;
            _objectiveText.text = nextText;
            _objectiveText.maxVisibleCharacters = int.MaxValue;
        }

        private IEnumerator FadeObjectiveSwap(string nextText)
        {
            float half = TextSwapFadeDuration * 0.5f;
            float elapsed = 0f;
            while (elapsed < half)
            {
                elapsed += Time.unscaledDeltaTime;
                _objectiveText.alpha = Mathf.Lerp(1f, 0f, Mathf.Clamp01(elapsed / half));
                yield return null;
            }

            _objectiveText.text = nextText;
            _objectiveText.maxVisibleCharacters = int.MaxValue;

            elapsed = 0f;
            while (elapsed < half)
            {
                elapsed += Time.unscaledDeltaTime;
                _objectiveText.alpha = Mathf.Lerp(0f, 1f, Mathf.Clamp01(elapsed / half));
                yield return null;
            }

            _objectiveText.alpha = 1f;
            _textSwapFadeCoroutine = null;
        }

        private void StopObjectiveTypewriter()
        {
            _presentationBusy = false;
            if (_objectiveTypeCoroutine != null)
            {
                StopCoroutine(_objectiveTypeCoroutine);
                _objectiveTypeCoroutine = null;
            }

            ReleaseTypewriterLoop(ContractHudTypewriterOwner.Objective);
        }

        private static string ToPlainObjectiveText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            var sb = new StringBuilder(text.Length);
            bool insideTag = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '<')
                {
                    insideTag = true;
                    continue;
                }

                if (insideTag)
                {
                    if (c == '>')
                        insideTag = false;
                    continue;
                }

                if (c == '\r')
                    continue;

                sb.Append(c);
            }

            return sb.ToString();
        }

        private string BuildLiveTitle()
        {
            // The title depends on nothing but the displayed contract and whether it is struck,
            // so it is built once per pair instead of once per poll.
            if (_cachedTitle != null && _cachedTitleContract == _displayedContract && _cachedTitleStruck == _titleStruck)
                return _cachedTitle;

            _cachedTitleContract = _displayedContract;
            _cachedTitleStruck = _titleStruck;
            _cachedTitle = ContractHudObjectivePresentation.Title(
                _displayedContract == MoonContractType.None
                    ? "SALVAGE"
                    : MoonContractCatalog.Get(_displayedContract).DisplayName.ToUpperInvariant(),
                _titleStruck);
            return _cachedTitle;
        }

        /// <summary>
        /// The displayed contract's rows with the completion pins applied. Every card read
        /// goes through here so selection, the idle timer and the advance animation agree.
        /// A one-way action stepping backwards is logged once. Reversible steps opt out.
        /// </summary>
        private List<MoonContractObjective> GetPresentedObjectives()
        {
            var objectives = MoonContractState.GetObjectives(_displayedContract);
            _regressedKeyScratch.Clear();
            ContractHudObjectivePresentation.PinCompletedActions(objectives, _pinnedCompleteKeys, _regressedKeyScratch);
            for (int i = 0; i < _regressedKeyScratch.Count; i++)
            {
                string key = _regressedKeyScratch[i];
                if (_regressionLoggedKeys.Add(key))
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts] Objective '{key}' on {_displayedContract} reported incomplete after completing; " +
                        "the card keeps it complete for the round. The provider should latch it (#880).");
            }
            return objectives;
        }

        private string BuildLiveObjectiveText(IReadOnlyList<MoonContractObjective> objectives)
        {
            if (_displayedContract == MoonContractType.None)
                return FormatObjectiveLine(ContractHudCardRows.Salvage);
            var pair = ContractHudObjectivePresentation.BlackoutPair(objectives);
            if (pair != null)
                return FormatObjectiveLine(pair[0]) + "\n" + FormatObjectiveLine(pair[1]);
            var objective = ContractHudObjectivePresentation.Select(objectives);
            if (!objective.HasValue)
                return ContractHudCardRows.AllComplete;
            // A failed row closes the card, so the voided line belongs under it here. Select
            // returns the failed row first and WithStatusContext passes it straight through, so this
            // is the one place the live card can say the contract is over instead of showing a lone
            // red step. The departed Shadow Raid drive is the exception; its struck title
            // says the contract is over, so its row is the whole body.
            if (objective.Value.IsFailed)
                return ContractHudObjectivePresentation.AppendsVoidedLine(objective.Value)
                    ? FormatObjectiveLine(objective.Value) + "\n" + FormatVoidedLine()
                    : FormatObjectiveLine(objective.Value);
            return FormatObjectiveLine(ContractHudObjectivePresentation.WithStatusContext(objective.Value, objectives));
        }

        /// <summary>The one wording for a contract that can no longer be completed.</summary>
        private static string FormatVoidedLine()
            => $"<color={ContractUiTheme.RoleHex(ContractUiTheme.CardLook.DimRole)}>Contract voided.</color>";

        private static string FormatObjectiveLine(MoonContractObjective objective)
        {
            // A failed row is danger red because it is the crew's problem; a failed row that
            // is also LOST is grey, because the object has left the moon and the red would be
            // telling them to act on something that is gone. A live lethal row keeps the danger
            // tier the row type documents - "their ship has it" is the last moment
            // the crew can still do something about it, so it reads as loud as it is.
            ContractHudCardLook look = ContractUiTheme.CardLook;
            string tint = objective.IsFailed
                    ? (objective.Lost ? ContractUiTheme.RoleHex(look.DimRole) : ContractUiTheme.DangerHex)
                : objective.Lethal ? ContractUiTheme.DangerHex
                : ContractUiTheme.RoleHex(objective.IsComplete ? look.DimRole : look.TextRole);
            if (objective.Kind == MoonContractObjectiveKind.Status)
                return $"<color={tint}>{ContractHudObjectivePresentation.Escape(objective.Text)}</color>";
            string marker = objective.IsFailed ? "[!]" : objective.IsComplete ? "[X]" : "[ ]";
            // The counter is appended here and nowhere else; row text never carries one.
            string text = ContractHudObjectivePresentation.WithCounter(objective);
            // Invisible marker characters carry row identity/metrics for procedural checkboxes.
            // A TMP indent keeps wrapped lines aligned to the text, never under the box.
            return $"<indent=32><pos=0><alpha=#00>{marker}<alpha=#FF><pos=32><color={tint}>{text}</color></indent>";
        }

        /// <summary>
        /// Rebuilds the belt's segment list from every active source and hands it to
        /// the belt. Returns true when the belt's content or activity changed. Segment text is
        /// <c>NAME · objective</c>; a counted objective carries its counter inline.
        /// </summary>
        private bool UpdateAlertBelt()
        {
            _beltSegments.Clear();
            if (MoonEscalationState.HasActiveEscalation)
                AppendBeltSegments(MoonEscalationState.ActiveTitle, MoonEscalationState.GetActiveObjectives(), audible: true);
            // The crashed ship's line slides in silently; its sound belongs to the card's side section.
            if (CodeRebirthCrashedShipObjectiveState.IsActive)
                AppendBeltSegments(CodeRebirthCrashedShipObjectiveState.ActiveTitle, CodeRebirthCrashedShipObjectiveState.GetActiveObjectives(), audible: false);
            // Ship Systems owns a persistent fault panel independently of this card.
            ContractHudAlerts.Collect(_beltSegments);

            // Edges are read only once docked, so the preflight consumes no arrival; an empty list is
            // still observed, so a source that ended is forgotten and its return arrives again.
            // A line or posted alert joining the strip, or a line on it advancing or failing, wakes the
            // Contract Card mode (never a removal or a repeated poll).
            bool lineJoined = _isSettled && _alertBelt.ObserveEdges(_beltSegments);
            bool wasActive = _alertBelt.IsActive;

            // Preflight still collects the segments to reserve the settled destination,
            // but SetSegments must never activate the nested strip before docking.
            bool changed = _alertBelt.SetSegments(ContractHudArrival.ContentVisible(_isSettled, _beltSegments.Count > 0)
                ? _beltSegments : null);
            // So does the strip coming up.
            if (lineJoined || (!wasActive && _alertBelt.IsActive))
                WakeCardMode(snap: false);
            // A theme attached to the belt hears about content changes only, never per frame.
            if (changed)
            {
                _themeBinding.RefreshBelt();
                PublishCardSource();
            }
            return changed;
        }

        private static void AppendBeltSegments(string title, IReadOnlyList<MoonContractObjective> objectives, bool audible)
        {
            if (objectives == null || objectives.Count == 0)
                return;

            // One segment per source: the first pending objective, or the last line when
            // everything is settled (a failed disrupt, an extracted drive). The belt is a
            // headline strip, not a checklist, so it never lists every line.
            MoonContractObjective selected = objectives[objectives.Count - 1];
            for (int i = 0; i < objectives.Count; i++)
            {
                if (!objectives[i].IsComplete)
                {
                    selected = objectives[i];
                    break;
                }
            }

            bool lethal = false;
            int progress = 0;
            for (int i = 0; i < objectives.Count; i++)
            {
                MoonContractObjective objective = objectives[i];
                lethal |= objective.Lethal;
                // Finished steps only; a status line's state is copy, so its change is never an advance.
                if (objective.IsComplete && objective.Kind != MoonContractObjectiveKind.Status) progress++;
            }

            _beltSegmentBuilder.Length = 0;
            ContractHudAlertText.Append(_beltSegmentBuilder, title, selected);

            _beltSegments.Add(new ContractHudAlertSegment
            {
                Text = _beltSegmentBuilder.ToString(),
                Key = ContractHudAlertText.Identity(title, selected, lethal),
                Lethal = lethal,
                // A provider line always has a source; null is reserved for posted alerts.
                Source = title ?? string.Empty,
                Audible = audible,
                Failed = selected.IsFailed,
                Progress = progress
            });
        }

        /// <summary>The belt scroll is the one thing on the card that moves every
        /// frame, so it has its own Update rather than riding the quarter-second poll. The
        /// vanilla control-tip offset rides the same Update because it must hand the
        /// stock tips back the frame the card stops holding room, whether or not a card shows.</summary>
        private void Update()
        {
            // The card style first, so this frame's sections rebuild and measure in it.
            TickCardStyle();
            if (_isShowing) EnsureVanillaFont();
            TickRowCues();
            TickSideSection();
            if (_restyleRemeasurePending || _sideRemeasurePending) RemeasureAfterRestyle();
            // A prefab card sized while it could not lay out re-measures once it can, belt or not.
            if (_cardHeightProvisional) SettleProvisionalCardHeight();
            // The style flicker, rule and bracket, before the card mode writes the group alpha the flicker scales.
            TickStyleChrome();
            // Once per frame, after this frame's section wakes.
            TickCardMode(Time.unscaledDeltaTime);
            // After the card mode, so the tips follow the reservation it just published.
            TickControlTipOffset();

            if (!_isShowing || !_alertBelt.IsActive)
                return;

            if (_adapterRoot == null || !_adapterRoot.gameObject.activeInHierarchy)
                return;

            _alertBelt.Tick(Time.unscaledDeltaTime);
        }

        private Vector2 MeasureStockCardSize(string objectiveText, bool compact)
        {
            ContractHudCardMetrics metrics = CardMetrics;
            _objectiveText.fontSize = ContractHudSkinPolicy.ActionFontSize(StackStyled, Screen.height);
            // The stack styles fit the width to their content (MeasureStackCardSize); a theme's card keeps the
            // legacy fixed width, merged body and metrics.
            if (StackStyled)
                return MeasureStackCardSize(objectiveText, compact, metrics);
            float width = ContractHudCardWidth.ThemedCardWidth;
            float contentWidth = width - metrics.SidePadding * 2f;
            float bodyHeight = _objectiveText.GetPreferredValues(objectiveText ?? string.Empty, contentWidth, 4000f).y;
            _mainBlockHeight = bodyHeight;
            _statusBlockHeight = 0f;
            float minimum = compact ? metrics.CompactMinHeight : metrics.MinHeight;
            float height = ContractHudArrival.DockedHeight(bodyHeight, minimum, metrics.TopPadding,
                metrics.TitleHeight, metrics.TitleGap, metrics.BottomPadding, SideSectionHeight);
            return new Vector2(width, _sectionsOnly
                ? ContractHudSideSectionLayout.SectionsOnlyHeight(metrics.BottomPadding, SideSectionHeight)
                : height);
        }

        private void ResizeLiveCard(string objectiveText, bool animate)
        {
            if (_cardRect == null || _titleText == null || _objectiveText == null) return;
            if (_isShowing && _animCoroutine != null && _arrivalBaseHeight > 0f)
            {
                // An in-card section may change while the intro, flight or typewriter is active.
                // Preserve the measured first objective; never resize from its still-empty TMP
                // text or start a competing layout tween during arrival.
                float arrivalStock = ContractHudArrival.ArrivalDestinationHeight(_arrivalBaseHeight, SideSectionHeight);
                _arrivalDockedHeight = CardHeight(arrivalStock);
                LogCardSize(arrivalStock);
                _sideAppliedHeight = SideSectionHeight;
                if (_isSettled)
                {
                    ApplyCardLayout(new Vector2(CurrentCardWidth, _arrivalDockedHeight));
                    _themeBinding.RefreshLayout();
                }
                return;
            }
            // Text size stays fixed: long objectives grow the card (unthemed, wider up to the cap, then taller).
            // A prefab card's height is its laid-out content (CardHeight); unthemed it is the stock size.
            Vector2 stock = MeasureStockCardSize(objectiveText, _isCompact);
            Vector2 target = new Vector2(stock.x, CardHeight(stock.y));
            LogCardSize(stock.y);
            _sideAppliedHeight = SideSectionHeight;
            if (!animate) { StopLayoutTween(); ApplyCardLayout(target); _themeBinding.RefreshLayout(); return; }
            if ((target - _cardRect.sizeDelta).sqrMagnitude <= .01f)
            {
                // A prefab card can widen at the same height, and its docked belt with it.
                // The stack's status lines can move inside an unchanged size, so a card at rest lays out again
                // (a running tween's frames already do).
                if (StackStyled && _layoutTweenCoroutine == null)
                    ApplyCardLayout(target);
                else
                    LayoutAlertBelt();
                return;
            }
            StopLayoutTween();
            _layoutTweenCoroutine = StartCoroutine(AnimateCardLayout(_cardRect.sizeDelta, target));
        }

        private IEnumerator AnimateCardLayout(Vector2 startSize, Vector2 targetSize)
        {
            float elapsed = 0f;
            while (elapsed < LayoutTweenDuration)
            {
                elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / LayoutTweenDuration);
                float smooth = t * t * (3f - 2f * t);
                ApplyCardLayout(Vector2.Lerp(startSize, targetSize, smooth));
                yield return null;
            }

            ApplyCardLayout(targetSize);
            // The finished tween, not each of its frames, tells an attached theme.
            _themeBinding.RefreshLayout();
            _layoutTweenCoroutine = null;
        }

        private void StopLayoutTween()
        {
            if (_layoutTweenCoroutine != null)
            {
                StopCoroutine(_layoutTweenCoroutine);
                _layoutTweenCoroutine = null;
            }
        }

        private void ApplyCardLayout(Vector2 size)
        {
            if (_cardRect == null || _titleRect == null || _objectiveRect == null) return;
            _cardRect.sizeDelta = size;
            LayoutSideSection();
            ApplyHeaderPose(_headerExpansion);
            // Unthemed, a separate strip above the card (a theme may dock it elsewhere: Hairline moves it
            // into its card prefab's BeltDock above the card); no objective space is consumed by
            // escalation text.
            LayoutAlertBelt();
            ContractHudCardMetrics metrics = CardMetrics;
            _objectiveRect.anchorMin = Vector2.zero;
            _objectiveRect.anchorMax = Vector2.one;
            _objectiveRect.pivot = new Vector2(.5f, .5f);
            _objectiveRect.offsetMin = new Vector2(metrics.SidePadding,
                ContractHudSideSectionLayout.BodyBottom(metrics.BottomPadding, SideSectionHeight));
            _objectiveRect.offsetMax = new Vector2(-BodyRightInset(size.x),
                -(metrics.TopPadding + metrics.TitleHeight + metrics.TitleGap));
            // The status lines under the main row(s), then the stack's geometry for the rule and the bracket.
            LayoutStatusText();
            StoreStackLayout(size);
            UpdateReservedPromptTop();
        }

        // Re-measures the strip only when its width moved (ContractHudAlertBelt.Layout).
        private void LayoutAlertBelt() => _alertBelt.Layout(-(ContractHudAlertBelt.Height + LiveCardBeltGap), 0f);

        private void UpdateReservedPromptTop()
        {
            if (_cardRect == null || _canvasGroup == null)
            {
                ContractHudLayoutBridge.SetReservedPromptTop(0f);
                return;
            }

            // During arrival reserve the measured first-objective footprint rather than the
            // transient 600x190 intro. Motion is applied separately by the prompt overlay.
            // A themed belt docked under the card also reserves its measured depth.
            float beltBelow = 0f;
            if (_themeBinding.Belt.IsThemed && BeltShownOrReserved)
                MeasureBeltExtents(out _, out beltBelow);
            // A card the Never mode hides holds no room; a faded FadeAfter15Seconds card keeps its room.
            float reservedTop = ContractHudSkinPolicy.ReservedPromptTop(_isShowing,
                GameplayUiVisibility.IsVisibleUnderPauseMenu && !CardModeHidesLiveCard, _canvasGroup.alpha, _isSettled,
                _cardRect.localScale.y, _cardRect.sizeDelta.y, _arrivalDockedHeight,
                Mathf.Abs(GetSettledPosition().y), LiveCardPromptClearance, beltBelow);
            // Without Y4NGZUI this reservation feeds VanillaControlTipOffset, which moves
            // the stock tips below it; with Y4NGZUI installed its prompt stack reads it.
            ContractHudLayoutBridge.SetReservedPromptTop(reservedTop);
        }

        private IEnumerator LoadTypewriterAudio()
        {
            string path;
            try
            {
                path = ContractHudClipLibrary.ResolvePath(TypewriterClipFileName, out _);
            }
            catch (Exception exception)
            {
                MarkTypewriterAudioUnavailable(
                    $"path lookup threw {exception.GetType().Name}: {exception.Message}");
                yield break;
            }

            if (string.IsNullOrEmpty(path))
            {
                MarkTypewriterAudioUnavailable($"'{TypewriterClipFileName}' is missing.");
                yield break;
            }

            yield return ContractAudioLoader.LoadClipCoroutine(
                path,
                clip => _typewriterClip = clip,
                err => MarkTypewriterAudioUnavailable($"loading '{path}' failed: {err}"),
                clipName: "LGU_ContractTypewriter",
                overrideType: AudioType.WAV);
        }

        private void MarkTypewriterAudioUnavailable(string reason)
        {
            _typewriterAudioLoadFailed = true;
            if (_typewriterFallbackWarningLogged)
                return;

            _typewriterFallbackWarningLogged = true;
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts] Contract typewriter audio unavailable ({reason}); "
                + "using vanilla HUDManager.dialogueBleeps[0] when available.");
        }

        private static AudioClip ResolveVanillaTypewriterClip()
        {
            HUDManager hudManager = HUDManager.Instance;
            if (hudManager == null
                || hudManager.dialogueBleeps == null
                || hudManager.dialogueBleeps.Length == 0)
            {
                return null;
            }

            return hudManager.dialogueBleeps[0];
        }

        private void PlayTypewriterSound()
        {
            if (_typewriterAudioSource == null || !CardAudioVisible())
                return;

            AudioClip clip = _typewriterClip;
            if (clip == null && _typewriterAudioLoadFailed)
                clip = ResolveVanillaTypewriterClip();
            if (clip == null)
                return;

            _typewriterAudioSource.Stop();
            _typewriterAudioSource.clip = clip;
            _typewriterAudioSource.pitch = TypewriterPitch;
            _typewriterAudioSource.volume = TypewriterVolume;
            _typewriterAudioSource.Play();
        }

        private void StopTypewriterSound()
        {
            if (_typewriterAudioSource != null)
                _typewriterAudioSource.Stop();
        }

        /// <summary>
        /// <paramref name="owner"/> starts typing. A loop another typer is playing carries on without a restart;
        /// a silent one (no typer yet, or one a hide muted or that had no clip yet) starts, but only while the card root
        /// is presented, the same root ApplyPresentationVisibility switches off when it mutes the loop. The hold is taken
        /// either way, so the owner's release stays balanced.
        /// </summary>
        private void StartTypewriterLoop(ContractHudTypewriterOwner owner)
        {
            _typewriterLoop.Acquire(owner);
            if (_typewriterAudioSource != null && !_typewriterAudioSource.isPlaying
                && _adapterRoot != null && _adapterRoot.gameObject.activeSelf)
                PlayTypewriterSound();
        }

        /// <summary><paramref name="owner"/> stopped typing, at its end or its stop site; the last typer stops the loop.</summary>
        private void ReleaseTypewriterLoop(ContractHudTypewriterOwner owner)
        {
            if (_typewriterLoop.Release(owner))
                StopTypewriterSound();
        }

        /// <summary>Every typing coroutine was stopped at once, so none holds the loop any more.</summary>
        private void ClearTypewriterLoop()
        {
            _typewriterLoop.Clear();
            StopTypewriterSound();
        }

        private IEnumerator FadeOut()
        {
            // The style's hide chrome first (Bracket's collapse, the Minimal/Bracket flicker), pumped inside this
            // coroutine so every stop of _fadeCoroutine stops it too.
            for (IEnumerator chrome = PlayHideChrome(); chrome.MoveNext();)
                yield return chrome.Current;
            float duration = 0.5f;
            float start = _canvasGroup != null ? _canvasGroup.alpha : 0f;
            float elapsed = 0f;
            while (elapsed < duration)
            {
                elapsed += Time.unscaledDeltaTime;
                // The card can be destroyed with its scene mid-fade.
                if (_canvasGroup == null)
                {
                    _fadeCoroutine = null;
                    PublishCardSource();
                    ClearStatusText();
                    ResetStyleChrome();
                    ApplyPendingCardPresentation(restyleLiveCard: false);
                    yield break;
                }
                _canvasGroup.alpha = Mathf.Lerp(start, 0f, elapsed / duration);
                yield return null;
            }

            if (_canvasGroup != null)
                _canvasGroup.alpha = 0f;
            _fadeCoroutine = null;
            PublishCardSource();
            // The faded card's status lines and chrome go with it, and a style change that met the fade lands now.
            ClearStatusText();
            ResetStyleChrome();
            ApplyPendingCardPresentation(restyleLiveCard: false);
        }

        private void SetBorderVisible(bool visible, bool reapplyTheme = true)
        {
            if (reapplyTheme)
                ApplyTheme();

            if (_cardRect == null)
                return;

            // The frame (or the four edges) is created once per card build and never
            // reparented, so the name scan over the card's children only runs on the first call
            // after a build instead of on every 0.25s poll.
            if (!_borderObjectsCached)
            {
                _borderObjects.Clear();
                var card = _cardRect.transform;
                for (int i = 0; i < card.childCount; i++)
                {
                    var child = card.GetChild(i);
                    if (child.name.StartsWith("Border"))
                        _borderObjects.Add(child.gameObject);
                }

                _borderObjectsCached = true;
                _borderVisible = !visible;
            }

            if (_borderVisible == visible)
                return;

            _borderVisible = visible;
            for (int i = 0; i < _borderObjects.Count; i++)
            {
                if (_borderObjects[i] != null)
                    _borderObjects[i].SetActive(visible);
            }
        }

        private void ApplyTheme()
        {
            ContractHudCardLook look = ContractUiTheme.CardLook;
            Color text = ContractUiTheme.Role(look.TextRole);
            // A struck title is dim, and the theme keeps it dim rather than repainting it.
            if (_titleText != null)
                _titleText.color = _titleStruck ? ContractUiTheme.Role(look.DimRole) : text;
            if (_objectiveText != null)
                _objectiveText.color = text;
            _alertBelt.ApplyTheme();
            ApplySideSectionTheme();
            if (_contractIcon != null) _contractIcon.color = text;
            if (_objectiveMarks != null) _objectiveMarks.color = text;
            Color frame = ContractUiTheme.Role(look.FrameRole);
            for (int i = 0; i < _borderImages.Count; i++)
            {
                if (_borderImages[i] != null)
                    _borderImages[i].color = frame;
            }
            // The style chrome's accent, then the glow over it.
            RefreshChromeAccent();
            ReapplyCardGlow();
            // Contracted rewrote the colours, so attached themes re-assert their own.
            _themeBinding.RefreshStyle();
        }

        /// <summary>The colour preset repaint (<see cref="RepaintCardInks"/>).</summary>
        private void OnUiThemeChanged(HudColorPreset preset) => RepaintCardInks();

        /// <summary>
        /// The card ink repaint, idempotent: on a colour preset change and, through
        /// <see cref="ContractHudThemeBinding.ThemeSwitched"/>, on a drawn HUD theme change once the old theme's
        /// attachments have restored their stock. A card that is not built (or went with its HUD parent) is
        /// left for the next build, which reads the current preset; a live card repaints and re-renders. The
        /// final layout pass republishes the prompt-stack footprint and tells an attached theme.
        /// </summary>
        private void RepaintCardInks()
        {
            // The SIDE text carries its tints inline, so it is rebuilt on its next tick.
            _sideTextDirty = true;
            // So do the stack's rows and sub blocks; their inks follow the preset.
            RebuildCardInks();
            RefreshChromeAccent();
            if (ContractHudSkinPolicy.RepaintPath(_cardRect != null) == ContractHudSkinRepaint.None)
                return;

            ApplyTheme();
            if (_isShowing && _isSettled)
                RenderLivePanel(force: true);
            if (_cardRect != null)
            {
                ApplyCardLayout(_cardRect.sizeDelta);
                _themeBinding.RefreshLayout();
            }
        }

        /// <summary>
        /// A package change swapped the card's or belt's theme attachment. A HUD theme switch
        /// raises no <see cref="UiTheme.ThemeChanged"/>, so nothing else relays the card out. The new
        /// attachment may have swapped the card's fonts, so the sections are re-measured with them and a
        /// resting live or sections-only card re-measures its body with one non-animated resize (no
        /// typewriter, row cue, audio or poll is touched). The arrival, an objective advance, a
        /// typewriter, a text cross-fade, a layout tween and an OPTIONAL reveal keep their own layouts,
        /// and that card gets the same resize once it comes to rest (a typing OPTIONAL row is re-measured
        /// first). The settled card and the prompt reservation follow the new theme's belt placement, then
        /// both attachments hear about the layout.
        /// </summary>
        private void OnThemeRestyled()
        {
            if (_cardRect == null)
                return;
            // A theme that took or released the belt flips its label's face; re-faced before the re-measure.
            ReFaceBelt();
            _alertBelt.Remeasure();
            // An OPTIONAL row still typing keeps its reveal (RebuildSideText would restart it); its text is
            // re-measured in the new font once it has typed and the card is at rest (RemeasureAfterRestyle).
            if (_sideRevealCoroutine == null)
                RebuildSideText();
            else
                _sideRemeasurePending = true;
            if (_isShowing && _isSettled)
                _cardRect.anchoredPosition = GetMotionAdjustedSettledPosition();
            _restyleRemeasurePending = false;
            if (LiveCardAtRest)
            {
                ResizeLiveCard(_lastLiveText, animate: false);
                return;
            }
            _restyleRemeasurePending = _isShowing;
            ApplyCardLayout(_cardRect.sizeDelta);
            _themeBinding.RefreshLayout();
        }

        /// <summary>
        /// A shown live or sections-only card with no motion running on its body, its size or
        /// its OPTIONAL reveal.
        /// </summary>
        private bool LiveCardAtRest => _isShowing && _isSettled && _animCoroutine == null
            && !_presentationBusy && _layoutTweenCoroutine == null && _objectiveTypeCoroutine == null
            && _textSwapFadeCoroutine == null && _sideRevealCoroutine == null;

        /// <summary>
        /// The restyle's deferred non-animated resize, once the card is at rest, after a deferred
        /// OPTIONAL re-measure, so the section rect, the card and the prompt reservation take the new height.
        /// </summary>
        private void RemeasureAfterRestyle()
        {
            if (!LiveCardAtRest)
                return;
            _restyleRemeasurePending = false;
            RemeasureSideTextAfterRestyle();
            ResizeLiveCard(_lastLiveText, animate: false);
        }

        private void OnGameplayUiVisibilityChanged(bool visible)
        {
            ApplyPresentationVisibility(visible && !IsVanillaHudHidden()
                && !Y4NGZCore.Modules.Hud.AlertTakeoverHudSignal.IsActive);
        }

        private void OnAlertTakeoverChanged(bool active, float fadeSeconds)
        {
            ApplyPresentationVisibility(ShouldPresent());
        }

        /// <summary>
        /// The card is presented when the shared gameplay-UI gate allows it, no full-focus alert
        /// takeover is active, and vanilla is not hiding its own HUD.
        /// </summary>
        private static bool ShouldPresent()
        {
            return GameplayUiVisibility.IsVisibleUnderPauseMenu
                && !Y4NGZCore.Modules.Hud.AlertTakeoverHudSignal.IsActive
                && !IsVanillaHudHidden();
        }

        private void OnHudMotionSampled(Vector2 offset)
        {
            if (!_isShowing || !_isSettled || _cardRect == null)
                return;

            _cardRect.anchoredPosition = GetSettledPosition() + offset * ContractMotionScale + new Vector2(_flickerOffset, 0f);
        }

        /// <summary>
        /// The screen geometry changed, so the settled corner did too: re-anchor against it and
        /// republish the reservation, since <see cref="GetSettledPosition"/> insets by
        /// <c>Screen.safeArea</c> and the prompt stack's clearance is measured from it.
        /// </summary>
        private void OnHudLayoutChanged()
        {
            if (!_isShowing || _cardRect == null)
                return;

            // The host rect follows the screen, so the adapter is re-derived first.
            ApplyUnitAdapter(force: true);
            // Re-measure at rest when crossing the compact-output threshold, never replay the introduction.
            if (_objectiveText != null && StackStyled &&
                !Mathf.Approximately(_objectiveText.fontSize, ContractHudSkinPolicy.ActionFontSize(true, Screen.height)))
                _restyleRemeasurePending = true;
            if (_isSettled)
                _cardRect.anchoredPosition = GetMotionAdjustedSettledPosition();

            UpdateReservedPromptTop();
        }

        private void ApplyPresentationVisibility(bool visible)
        {
            // The whole card root is switched, not a canvas. Under the vanilla HUD
            // container this is the same mechanism HideHUD uses one level up.
            bool activated = false;
            if (_adapterRoot != null && _adapterRoot.gameObject.activeSelf != visible)
            {
                _adapterRoot.gameObject.SetActive(visible);
                activated = visible;
            }

            if (!visible)
            {
                StopTypewriterSound();
                ContractHudLayoutBridge.SetReservedPromptTop(0f);
                return;
            }

            // An inactive prefab card cannot lay out, so a height read while hidden is stale;
            // it is read again once, on the flip: a live or sections-only card takes the restyle's deferred
            // resize once at rest (RemeasureAfterRestyle), so a running arrival, tween or OPTIONAL reveal
            // keeps its own layout. A stock-measured card needs none.
            if (activated && _isShowing && _themeBinding.Card.Attachment is IHudContractCardView)
                _restyleRemeasurePending = true;

            UpdateReservedPromptTop();
        }

        internal static void EnsureInstance()
        {
            if (Instance != null)
                return;

            var go = new GameObject("LGUContractHUD_Canvas");
            go.AddComponent<ContractHUDManager>();
        }
    }

    public static class ContractHudLayoutBridge
    {
        private static float _contractReservedTop;

        /// <summary>The first free top-right Y position below the contract card.</summary>
        public static float GetReservedPromptTop()
        {
            return _contractReservedTop;
        }

        /// <summary>The first free Y position below the contract card and anything docked under it.</summary>
        public static float GetStackedPromptTop()
        {
            return _contractReservedTop;
        }

        internal static void SetReservedPromptTop(float value)
        {
            _contractReservedTop = Mathf.Max(0f, value);
        }
    }
}
