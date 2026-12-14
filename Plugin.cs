using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Y4NGZCompany.Core;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Lifecycle;

namespace Y4NGZCompany
{
    [BepInPlugin(Guid, Name, Version)]
    // Hard: Contracted compiles against Y4NGZCore (placement layer, compat shims
    // and the HUD theme-package registry, HudThemePackages and HudSurfaceSlot, from Core 1.0.12;
    // FixtureReservationRegistry.TryReserveObstacle, from Core 1.0.13; HudRoundEndVanillaSource.FilledStockRows
    // and HandsReportToStock, from Core 1.0.14: the Hairline round-end report is handed back to the stock
    // report through them; HudRoundEndStamps.ScrapLostOwned, from Core 1.0.15: the wipe stamps leave the
    // scrap loss to Contracted's report; BindingLabel, from Core 1.0.16: prompts name the bound key;
    // BundySpawnedSignal, BundySummonRegistry and AlertTakeoverHudSignal, from Core 1.0.19 (#2220); HudRoundEndNoteLine,
    // the seven-argument HudRoundEndVanillaSource.SetReportOverride and HudRoundEndFooterCell.Tone, from Core 1.0.20:
    // the themed report's note lines carry their XP and the CONTRACT cell its tone; ScanNodeRole.Objective and
    // ScanNodePolicy.ApplyRange, from Core 1.0.20) and must load after it.
    // 1.0.21 adds objective cue routing, motion preferences and structured report updates.
    [BepInDependency("com.y4ngz.core", "1.0.21")]
    // Soft: the theme/visibility/motion substrate lives in Y4NGZUI.dll, and Y4NGZUI is an
    // optional companion of every Y4NGZ package, this one included. Contracted does not
    // reference that assembly: the probe facades read Y4NGZCore's neutral
    // substrate (UiThemeState, UiThemeCommands, the two HUD signals), which Y4NGZUI publishes
    // into when installed and which answers with the Default palette, a visible HUD and a
    // resting offset when it is not. The flag only guarantees Y4NGZUI chainloads first when
    // present, so its config is bound before any contract UI reads the palette.
    [BepInDependency(Y4NGZCore.Lifecycle.ModuleHarmonyIds.Ui, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("evaisa.lethallib", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("com.github.teamxiaolan.dawnlib", BepInDependency.DependencyFlags.HardDependency)]
    // Soft: the terminal takeover reflects into ITAPI when present; contractlist works without it.
    [BepInDependency("WhiteSpike.InteractiveTerminalAPI", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("imabatby.lethallevelloader", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("darmuh.TerminalStuff", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.github.darmuh.LethalConstellations", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("Zaggy1024.PathfindingLib", BepInDependency.DependencyFlags.SoftDependency)]
    // Soft: the atmosphere plugin owns its own lifecycle and this mod plays
    // fine without it. The flag only guarantees it chainloads first, so Bundy's
    // escalation music bridge sees it registered on the first perception tick.
    [BepInDependency("com.y4ngz.atmosphere", BepInDependency.DependencyFlags.SoftDependency)]
    // Soft: the blood FX plugin owns its own lifecycle. Bundy's blood goes
    // through BundyBloodFXBridge, which falls back to the legacy particle rigs when this
    // is absent. The flag only guarantees it chainloads first, so the bridge's one-time
    // availability probe sees it registered.
    [BepInDependency("com.y4ngz.bloodfx", BepInDependency.DependencyFlags.SoftDependency)]
    // Soft: WeatherRegistry only lends its weather names to the mid-round weather
    // alert on the contract card. Detection itself reads vanilla fields, so this mod works
    // without it; the flag guarantees the registry chainloads first so the name lookup can
    // resolve its API by name on the first alert.
    [BepInDependency(Core.Compatibility.WeatherChangeAlerts.WeatherRegistryGuid, BepInDependency.DependencyFlags.SoftDependency)]
    // Soft: Lategame Upgrades owns its five contracts; Contracted only decides which one
    // a moon gets and hands it over through LategameUpgradesCompat by reflection, so this mod
    // works unchanged without it. The flag guarantees LGU chainloads first, which is what lets
    // the shim resolve its contract singleton and attach the shop-suppression prefixes during
    // our own load instead of waiting for a later retry.
    [BepInDependency(Core.Compatibility.LategameUpgradesCompat.PluginGuid, BepInDependency.DependencyFlags.SoftDependency)]
    // Soft: Wesley's Interiors secondary objectives become the card's side objective,
    // read by name through WesleysInteriorToolsCompat, so this mod works unchanged without them;
    // the flag only guarantees Wesley's tools chainload first when present.
    [BepInDependency(Core.Compatibility.WesleysInteriorToolsCompat.PluginGuid, BepInDependency.DependencyFlags.SoftDependency)]
    // Soft: Ship Systems is a separate plugin. Contracted works without it; the flag
    // only guarantees it chainloads first when present, so a monitor claim probe or a ship-layout
    // subscription it publishes into Y4NGZCore is already there on Contracted's first frame.
    [BepInDependency(Y4NGZCore.Lifecycle.ModuleHarmonyIds.ShipSystems, BepInDependency.DependencyFlags.SoftDependency)]
    // Soft: First Person View chainloads first when present, so the Payload cart's stand-down
    // (PayloadFirstPersonViewCompat) patches it at load, before Mono can inline its IsCouch check.
    [BepInDependency(Contracts.Payload.PayloadFirstPersonViewCompat.PluginGuid, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        // Aliased to the Core constant so the plugin GUIDs are declared in one table; the value
        // keeps existing config files and save data readable.
        public const string Guid = ModuleHarmonyIds.Contracted;
        // The display name mod managers show for this plugin's config. The GUID, not the name,
        // fixes the config filename and save identity.
        public const string Name = "Contracted";
        public const string Version = "1.0.9";

        /// <summary>
        /// This build's wire-protocol revision, advertised through
        /// <see cref="Y4NGZCore.Modules.Net.ModuleHandshakeService"/>. Covers this
        /// assembly's named messages, RPCs and replicated NetworkVariable layouts, not
        /// <see cref="Version"/>. Bump when an older peer would misread the wire contract.
        /// </summary>
        // Revision 10: the Payload cart drops its magnet pull NetworkVariable (_magnetPulling) and gains PlayPayloadMagnetConnectClientRpc, so an older peer's layout and RPC table differ.
        public const int ContractedProtocolRevision = 10;

        internal static Plugin Instance { get; private set; }
        internal static ManualLogSource Log { get; private set; }

        /// <summary>
        /// Name of the GameObject that owns <see cref="Y4NGZCompanyHost"/>. Every per-frame
        /// tick and every teardown this plugin performs hangs off that object's lifetime.
        /// </summary>
        internal const string HostObjectName = "Y4NGZCompany_Host";

        /// <summary>
        /// The MonoBehaviour anything in this assembly should run a coroutine on. Never use the
        /// plugin component itself: it lives on BepInEx's shared, externally destroyable
        /// manager object (see the note in <see cref="Awake"/>), while this is our own.
        /// </summary>
        internal static MonoBehaviour CoroutineHost { get; private set; }

        // One Harmony owner per plugin assembly, not one shared owner: UnpatchSelf() from one DLL
        // must not strip another's patches. Ship Systems and Monitor Takeover construct their own
        // Harmony on their own ids in their own plugin's Awake; Contracted must not construct,
        // patch under or UnpatchSelf those ids.
        private Harmony _harmonyContracted;
        private Y4NGZCompanyHost _host;

        /// <summary>
        /// Set by this component's own <c>OnApplicationQuit</c>, which Unity raises on every
        /// active MonoBehaviour before it starts destroying them. Read by
        /// <see cref="OnDestroy"/> only to choose the log line — never to change what is torn
        /// down. <see cref="Y4NGZCompanyHost"/> keeps its own copy of the same flag because the
        /// two components can be destroyed in either order.
        /// </summary>
        private bool _applicationQuitting;

        /// <summary>
        /// Pure BepInEx config migration and binding entrypoint usable without Unity or Harmony
        /// (for game-free config startup proofs).
        /// </summary>
        internal void BindConfig()
        {
            ManualLogSource log = Y4NGZCompany.Bootstrap.ContractsBootstrap.Log ?? Logger;
            Y4NGZCompanyConfigMigration.MigrateConfigSafely(Config, log);
            _ = new Y4NGZCompany.Escalations.Bundy.BundyConfig(Config);
            Y4NGZCompany.Bootstrap.ContractsBootstrap.BindConfig(Config, log, warmEffectCaches: false);
        }

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            // Bind this plugin's own log channels before anything can log, and only its own.
            // BepInEx chainload order is not ours to choose: binding another plugin's channels
            // here would, whenever Contracted awoke second, rebind them to Contracted's logger,
            // and every line on them for the rest of the session would carry the wrong plugin's
            // prefix. Contracted binds Contracts and Bundy; Ship Systems binds ShipSystems, Store
            // and Terminal, and Y4NGZMonitorTakeover binds Takeover, each in its own Awake.
            //
            // With Ship Systems NOT installed, nothing ever binds those three. That is handled,
            // not left dangling: every ModuleLog accessor falls back to CoreDiagnostics.Log
            // rather than returning null (see ModuleLog, "Never null"), so a shared Core service
            // reached from Contracted that happens to log on a Ship Systems channel writes to
            // Y4NGZCore's own BepInEx source instead of throwing.
            ModuleLog.Contracts = Logger;
            ModuleLog.Bundy = Logger;

            // Do not put runtime components on BepInEx's shared "BepInEx_Manager" object.
            // Verified against BepInEx 5.4.23.5 Chainloader.Start IL: DontDestroyOnLoad on the
            // manager object is unconditional, and Chainloader/HideManagerGameObject gates only
            // the hideFlags = HideAndDontSave store. With the BepInEx default (false) the shared
            // object is therefore findable via GameObject.Find("BepInEx_Manager"), and any mod
            // doing Find-based cleanup can destroy it plus every plugin component on it. A
            // self-owned, hide-flagged host is unreachable by name, so our lifetime is ours alone.
            var hostObject = new GameObject(HostObjectName)
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            UnityEngine.Object.DontDestroyOnLoad(hostObject);
            _host = hostObject.AddComponent<Y4NGZCompanyHost>();
            CoroutineHost = _host;

            NetcodeRuntimeBootstrap.Initialize(Logger, typeof(Plugin).Assembly);

            // The cross-plugin module handshake. Contracted joins it for the same
            // reason Ship Systems does: what the handshake compares is the module SET of the whole
            // install, and a plugin that does not announce is indistinguishable from a plugin that
            // is not there. Revision covers this assembly's own named messages (the contract
            // progression, quota sync, escalation state and announcement wire names), not its
            // Version - see ShipSystemsPlugin.ShipSystemsProtocolRevision for the bump rule.
            Y4NGZCore.Modules.Net.ModuleHandshakeService.Publish(
                Y4NGZCore.Lifecycle.ModuleIds.Contracted,
                ContractedProtocolRevision,
                Version);

            Y4NGZCompanyConfigMigration.MigrateConfigSafely(Config, Logger);
            // UiTheme and the whole "06 - UI Theme" block (player HUD included) live in
            // Y4NGZUI.dll, which binds them on its own ConfigFile in its own Awake — before this
            // one when it is installed, because our plugin attribute soft-depends on com.y4ngz.ui.
            // What this assembly owns are the contract-side seams Y4NGZUI must not know
            // about. They are written into Y4NGZCore's UiPresentationSeams rather than onto
            // Y4NGZUI's own fields, because Contracted does not reference Y4NGZUI at all —
            // Y4NGZUI reads the seams lazily at each use site, so this works whichever of the
            // two loaded first and is simply inert when Y4NGZUI is not installed.
            //
            // The round-end presentation gate: GameplayUiVisibility reads it through this seam,
            // not ContractPerformanceReportUi directly.
            Y4NGZCore.Modules.Hud.UiPresentationSeams.RoundEndPresentationActiveProbe =
                () => Y4NGZCompany.Contracts._Shared.ContractPerformanceReportUi.IsRoundEndPresentationActive
                    // A player who keeps the HUD for the report keeps Y4NGZUI's layers too.
                    && Y4NGZCompany.Contracts._Shared.ContractReportHudSetting.HidesHud;
            // The performance-report theme applicator: contract UI stays exempt from the
            // general-UI gate, so Y4NGZUI's report patch calls back into the applicator that
            // lives with the report code.
            Y4NGZCore.Modules.Hud.UiPresentationSeams.PerformanceReportApplicator =
                Y4NGZCompany.Experience.UITheme.PerformanceReportThemeApplicator.Apply;
            // The protected-slot bridge: an already-shipped Y4NGZUpgrades writes the resolver
            // onto this assembly's UiTheme facade field by reflection; Y4NGZUI reads it
            // through this source.
            Y4NGZCore.Modules.Hud.UiPresentationSeams.ProtectedSlotResolverSource =
                () => Y4NGZCompany.Experience.UITheme.UiTheme.ProtectedSlotResolver;
            // Contracted presents the round-end report and XP/rank box while installed, so
            // it registers as the known owner of both HUD surfaces and Y4NGZUI's round-end slots leave
            // them to Contracted's binding, which a HUD theme's renderers attach through. Core types
            // only; inert under the Vanilla theme, where every surface stays Stock.
            Y4NGZCompany.Contracts._Shared.ContractRoundEndThemeBinding.RegisterOwnership();
            Y4NGZCompany.Contracts._Shared.ContractPerformanceReportUi.RoundEndTheme.Subscribe();

            _harmonyContracted = new Harmony(ModuleHarmonyIds.Contracted);

            // Relocation mods can return a SandSpider indoors with a null homeNode,
            // making the owning peer throw from every subsequent vanilla AI interval.
            // Guarded so a game-version signature drift logs a warning instead of aborting Awake.
            Y4NGZCompany.Bootstrap.ContractsBootstrap.TryPatch(
                _harmonyContracted,
                typeof(Y4NGZCompany.Core.Compatibility.SandSpiderSearchStateGuardPatch),
                Logger);

            // Quota rollover publication belongs to Y4NGZMonitorTakeover. Contracted stages
            // objective outcome data in Core, but must not patch a second publisher when both
            // feature DLLs are installed.

            // Contracted's two modules are named directly because this file is Contracted's own
            // plugin; the other features initialise from their own plugins' Awake, so nothing here
            // names another feature's bootstrap type.
            //
            // Host object, not the plugin's own: BundyBootstrap AddComponents its debug
            // hotkey behaviour here when DebugLogs is on, and that component must share the
            // hardened lifetime rather than BepInEx's shared object.
            InitializeModule("Bundy", () => Y4NGZCompany.Bootstrap.BundyPlugin.Initialize(Config, Logger, hostObject, _harmonyContracted));
            InitializeModule("Contracts", () => Y4NGZCompany.Bootstrap.ContractsBootstrap.Initialize(Config, Logger, _harmonyContracted));

            // Read-only state for the Y4NGZDebugTools pilot bus. Guarded, so
            // an older Y4NGZCore without PilotState leaves the load untouched.
            Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksitePilotSection.TryRegister(Logger);
            Y4NGZCompany.Contracts._Shared.ContractsPilotSection.TryRegister(Logger);

            RegisterContractedTeardowns();

            // Only now that every module is initialized does the host start ticking and
            // become responsible for teardown.
            _host.Activate(_harmonyContracted, Logger);

            EffectiveConfigInventory.Write(Config, Logger);

            SplitAssemblyDiagnostics.Report(Logger);
            Logger.LogInfo($"{Name} v{Version} loaded.");
            LoadReceipt.Register(this, Logger, ContractedLoadReceipt.Tag, ContractedLoadReceipt.Bundles, ContractedLoadReceipt.BridgedGuids);
        }

        /// <summary>
        /// Safety net only, and it must stay one. The real teardown lives on
        /// <see cref="Y4NGZCompanyHost"/>; this runs the same sequence solely for the two cases
        /// that host cannot cover — see the three reachable branches below.
        ///
        /// <para><b>It must NOT tear down while the host is alive.</b> The same rule holds on
        /// <c>ShipSystemsPlugin.OnDestroy</c>, which carries the long note. This component rides on BepInEx's
        /// shared <c>BepInEx_Manager</c> object, which with the BepInEx default
        /// <c>Chainloader/HideManagerGameObject=false</c> is reachable by
        /// <c>GameObject.Find("BepInEx_Manager")</c> and is destroyed outright by some mods'
        /// cleanup. Running the teardown then removes this owner's tick registrations from
        /// <see cref="ModuleTickRegistry"/> (permanently — a torn-down owner may not
        /// re-register) and unpatches both Harmony owners, while
        /// <c>Y4NGZCompany_Host</c> is alive and still pumping. The plugin would be dead for the
        /// rest of the session with no error, because the loud message lives on
        /// <see cref="Y4NGZCompanyHost.OnDestroy"/>, which never ran.</para>
        ///
        /// <para><b>The three reachable branches, exactly.</b></para>
        /// <list type="number">
        /// <item><description><see cref="Y4NGZCompanyHost.HasTornDown"/> — the host already ran
        /// the shutdown. Nothing to do.</description></item>
        /// <item><description>A host that exists <em>and</em> is activated — the plugin is running
        /// normally and something destroyed BepInEx's shared object out from under it. Warn once
        /// and leave every patch and registration applied.</description></item>
        /// <item><description>Everything else — no host, or a host that was created but never
        /// activated. <see cref="Awake"/> assigns <c>_host</c> long before it reaches
        /// <c>_host.Activate</c>, so a throw in between leaves a live, unactivated host;
        /// <see cref="Y4NGZCompanyHost.OnDestroy"/> returns at its <c>!_activated</c> early-out in
        /// that state, making this branch the only path that can unwind the partial
        /// <c>Awake</c>. <c>TearDown</c> tolerates a null <c>Harmony</c>, which is the
        /// shape a pre-<c>Activate</c> failure leaves behind.</description></item>
        /// </list>
        /// </summary>
        private void OnApplicationQuit()
        {
            _applicationQuitting = true;
        }

        private void OnDestroy()
        {
            if (Y4NGZCompanyHost.HasTornDown)
                return;

            // Unity's overloaded null: a destroyed host compares equal to null and falls through
            // to the real teardown below. So does a host that exists but never reached Activate -
            // nothing else will ever tear that state down. Only a LIVE, ACTIVATED host means "the
            // plugin is still running and this is not a shutdown".
            if (_host != null && _host.IsActivated)
            {
                // Same branch, two very different situations. On an ordinary application quit
                // Unity may destroy BepInEx's manager object — and this component with it —
                // before it reaches the host, so this branch is on the normal exit path too.
                // Warning about "mid-session" destruction and "gameplay continues normally"
                // there would put a false alarm in every log the mod ever produces, which is
                // how a real one stops being read. The teardown decision is unchanged either
                // way: the host is alive and will run the shutdown from its own OnDestroy.
                if (_applicationQuitting)
                {
                    Logger.LogDebug(
                        "[Y4NGZCompany] Plugin component destroyed during application quit; "
                        + $"'{HostObjectName}' is still alive and owns the shutdown.");
                    return;
                }

                Logger.LogWarning(
                    "[Y4NGZCompany] The plugin component's GameObject was destroyed mid-session "
                    + $"(frame={Time.frameCount}; BepInEx [Chainloader] HideManagerGameObject is "
                    + "false, so BepInEx_Manager is destroyable by any mod's Find-based cleanup). "
                    + $"'{HostObjectName}' is alive, so nothing was torn down: the tick "
                    + "registrations and every Harmony patch this plugin applied remain ACTIVE and "
                    + "gameplay continues normally.");
                return;
            }

            Y4NGZCompanyHost.TearDown(_harmonyContracted, Logger);
        }

        /// <summary>
        /// Contracted's shutdown subscribers. Ship Systems' and Monitor Takeover's are
        /// registered by their own entry points: each plugin registers only what it owns and
        /// <see cref="ModuleTickRegistry"/> supplies the ordering.
        /// </summary>
        private static void RegisterContractedTeardowns()
        {
            // Stops following HUD theme changes and restores the vanilla report and XP
            // box before Contracted's patches go, at the slot Y4NGZUI's own HUD surfaces use.
            ModuleTickRegistry.RegisterTeardown(
                ModuleHarmonyIds.Contracted,
                ModuleTeardownOrder.GameplayHudSurfaces,
                "ContractRoundEndThemeBinding",
                Y4NGZCompany.Contracts._Shared.ContractPerformanceReportUi.RoundEndTheme.Unsubscribe);
            // Hands the stock control tips their game positions back before Contracted's
            // patches go, at the slot the other HUD surfaces restore vanilla in.
            ModuleTickRegistry.RegisterTeardown(
                ModuleHarmonyIds.Contracted,
                ModuleTeardownOrder.GameplayHudSurfaces,
                "ContractControlTipOffset",
                Y4NGZCompany.Contracts._Shared.ContractHUDManager.RestoreVanillaControlTips);
            ModuleTickRegistry.RegisterTeardown(
                ModuleHarmonyIds.Contracted,
                ModuleTeardownOrder.GameplayHudSurfaces,
                "ContractScrapLostStampOwnership",
                () => Y4NGZCompany.Experience.UITheme.HudRoundEndStamps.ScrapLostOwned = false);
        }

        internal static void InitializeModule(string label, Action initialize)
        {
            try
            {
                initialize();
            }
            catch (Exception ex)
            {
                Log.LogError($"Y4NGZCompany module '{label}' failed to initialize: {ex}");
            }
        }
    }

    /// <summary>
    /// Runtime host for the Contracted plugin: owns the per-frame tick and the teardown.
    ///
    /// This rides on the plugin's own <c>Y4NGZCompany_Host</c> GameObject
    /// (<see cref="HideFlags.HideAndDontSave"/> + <c>DontDestroyOnLoad</c>) rather than on
    /// BepInEx's shared manager object, which with the default
    /// <c>Chainloader/HideManagerGameObject=false</c> is discoverable by
    /// <c>GameObject.Find("BepInEx_Manager")</c> and therefore destroyable by any other mod's
    /// cleanup. Losing this component means Contracted's runtime tick, the quota tick and the
    /// gameplay-UI visibility publish all stop, and <c>Harmony.UnpatchSelf</c> strips every
    /// patch this plugin applied — so an unexpected destroy is logged loudly.
    /// </summary>
    internal sealed class Y4NGZCompanyHost : MonoBehaviour
    {
        private static bool _tornDown;

        private Harmony _harmony;
        private ManualLogSource _log;
        private bool _activated;
        private bool _applicationQuitting;

        /// <summary>True once the shutdown sequence has run, from either owner.</summary>
        internal static bool HasTornDown => _tornDown;

        /// <summary>
        /// True once <see cref="Activate"/> has run — i.e. once <c>Awake</c> finished and this
        /// host became responsible for the tick and the teardown.
        ///
        /// <para>Read by <see cref="Plugin.OnDestroy"/>, which must distinguish "the shared
        /// BepInEx manager object died under a running plugin" (this is true: leave everything
        /// applied) from "Awake threw after creating the host but before activating it" (this is
        /// false: nobody else will ever tear the partial state down, so the safety net must). This
        /// host's own <c>OnDestroy</c> returns early in the second case, so without this the
        /// teardown would be unreachable from either side.</para>
        /// </summary>
        internal bool IsActivated => _activated;

        internal void Activate(Harmony harmony, ManualLogSource log)
        {
            _harmony = harmony;
            _log = log;
            _activated = true;
        }

        /// <summary>
        /// The per-frame tick is a set of registrations in <see cref="ModuleTickRegistry"/>, run
        /// in the order declared by <see cref="ModuleTickOrder"/>. Every plugin has its own host
        /// and its own <c>LateUpdate</c>, so the relative order of callbacks spread across those
        /// hosts would otherwise be decided by Unity's script execution order rather than by
        /// anything this project controls. The registry also isolates a throwing subscriber, so
        /// one exception does not abort the frame's pump.
        /// </summary>
        private void LateUpdate()
        {
            if (!_activated)
                return;

            // Frame-scoped: every plugin's host pumps the whole registry so the
            // ModuleTickOrder sequence survives having more than one host, and the
            // frame token stops the second pump of the same frame running every
            // subscriber a second time.
            ModuleTickRegistry.Tick(Time.frameCount);
        }

        private void OnApplicationQuit()
        {
            _applicationQuitting = true;
        }

        private void OnDestroy()
        {
            if (!_activated)
                return;

            if (!_applicationQuitting)
            {
                _log?.LogError(
                    "[Y4NGZCompany] Host destroyed outside application shutdown " +
                    $"(frame={Time.frameCount}, host='{(gameObject != null ? gameObject.name : "<null>")}', " +
                    $"scene='{(gameObject != null ? gameObject.scene.name : "<null>")}'). " +
                    "Contracted's runtime tick, quota progression, the gameplay-UI publish and every Harmony " +
                    "patch this plugin applied are going down with it.");
            }

            TearDown(_harmony, _log);
        }

        /// <summary>
        /// Idempotent: the first caller (host or the plugin's safety-net OnDestroy) wins.
        ///
        /// <para>Shutdown subscribers run in <see cref="ModuleTeardownOrder"/>, each isolated
        /// rather than all sharing one try/catch, because one plugin's faulty shutdown
        /// must not silently skip another plugin's. See <see cref="ModuleTeardownOrder"/> for
        /// why that is deliberate.</para>
        ///
        /// <para><b>One Harmony owner, one <c>UnpatchSelf</c>.</b> Unpatching another
        /// plugin's id from here is the exact failure the separate ids exist to make
        /// impossible.</para>
        /// </summary>
        internal static void TearDown(Harmony harmony, ManualLogSource log)
        {
            if (_tornDown)
                return;
            _tornDown = true;

            // The owners this host is responsible for, named explicitly: only Contracted. Each
            // plugin's host names its own, which is why the registry latches per owner instead of
            // once per process. A process-wide latch would have the first host to die tear down
            // plugins that are still running, and then silence their own OnDestroy when it came.
            ModuleTickRegistry.RunTeardown(ModuleHarmonyIds.Contracted);

            // Release auxiliary Harmony instances owned by Contracted subsystems (each isolated so
            // one failure cannot skip the others or the primary Harmony unpatch below).
            Y4NGZCompany.Contracts.Payload.PayloadPushPatches.Unpatch();
            Y4NGZCompany.Core.Compatibility.WesleysInteriorToolsCompat.Unpatch();
            Y4NGZCompany.Escalations._Shared.CodeRebirthCrashedShipObjectiveState.Unpatch();

            if (harmony == null)
                return;

            try
            {
                harmony.UnpatchSelf();
            }
            catch (Exception ex)
            {
                log?.LogWarning(
                    "Y4NGZCompany shutdown warning: UnpatchSelf failed for Harmony id "
                    + $"'{harmony.Id}': {ex.Message}");
            }
        }
    }
}
