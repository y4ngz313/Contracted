using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Y4NGZCompany.Facility.Interior.Placement.Authored;

using Y4NGZCompany.Contracts.ContainmentBreach;
using Y4NGZCompany.Contracts.Payload;
using Y4NGZCompany.Contracts.PestControl;
using Y4NGZCompany.Contracts.WasteDisposal;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Contracts.Survey;
using Y4NGZCompany.Contracts.Whistleblower;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
using Y4NGZCompany.Escalations.Congregation;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Lockdown;
using Y4NGZCompany.Core;
using Y4NGZCore.Lifecycle;
namespace Y4NGZCompany.Bootstrap
{
    /// <summary>How crew deaths raise the quota.</summary>
    public enum QuotaDeathPenaltyMode
    {
        Off,
        Static,
        Dynamic
    }

    internal static class ContractsBootstrap
    {
        // Contracts stay in Contracted, which keeps the historical id. Named
        // through the Core table rather than through Plugin.Guid so every bootstrap's owner id
        // reads from one place and the split's three ids are visible side by side.
        public const string PLUGIN_GUID = Y4NGZCore.Lifecycle.ModuleHarmonyIds.Contracted;
        public const string PLUGIN_NAME = "Y4NGZCompany Contracts";

        internal static ManualLogSource Log;
        internal static ConfigEntry<string> ContractMoonWeights;
        internal static ConfigEntry<string> ContractConstellationWeights;
        internal static ConfigEntry<string> ContractRewardEffectsByTier;
        internal static ConfigEntry<string> ContractPenaltyEffectsByTier;
        internal static ConfigEntry<string> QuotaOverhaulRewardEffectsByTier;
        internal static ConfigEntry<string> QuotaOverhaulPenaltyEffectsByTier;
        internal static ConfigEntry<bool> QuotaOverhaulEnabled;
        internal static ConfigEntry<int> QuotaStartingQuota;
        internal static ConfigEntry<bool> QuotaPlayerMultiplierEnabled;
        internal static ConfigEntry<float> QuotaPlayerMultiplierPerPlayer;
        internal static ConfigEntry<int> QuotaPlayerMultiplierThreshold;
        internal static ConfigEntry<int> QuotaPlayerMultiplierCap;
        internal static ConfigEntry<int> QuotaBaseIncreasePercent;
        // One mode entry replaces the Enabled + Dynamic boolean pair;
        // these derived views give the QuotaOverhaulRules call sites their Enabled and Dynamic booleans.
        internal static ConfigEntry<QuotaDeathPenaltyMode> QuotaDeathPenaltyModeEntry;
        internal static DerivedSetting<bool> QuotaDeathPenaltyEnabled;
        internal static DerivedSetting<bool> QuotaDeathPenaltyDynamic;
        internal static ConfigEntry<float> QuotaDeathPenaltyPercentPerPlayer;
        internal static ConfigEntry<float> QuotaDeathPenaltyDynamicCap;
        internal static ConfigEntry<float> QuotaDeathPenaltyThreshold;
        internal static ConfigEntry<float> QuotaDeathPenaltyRecoveryBonus;
        internal static ConfigEntry<string> QuotaHazardPayPercentByWeather;
        // Client-local HUD setting, bound even when Y4NGZUI is absent.
        internal static ConfigEntry<float> ReportSpeed;
        // Client-local; read at each 0.15 s ship monitor refresh.
        internal static ConfigEntry<bool> ShipMonitorText;
        internal static ConfigEntry<ContractCardMode> ContractCardDisplay;
        internal static ConfigEntry<bool> ContractCardReducedMotion;
        // Client-local look of the live card under the Vanilla HUD theme; read live.
        internal static ConfigEntry<ContractCardStyle> ContractCardStyleConfig;
        // Client-local objective hints. Read live on the RoundManager.Update tick.
        internal static ConfigEntry<bool> ObjectiveHintsEnabled;
        // A separate client-local one-shot accent on a completed Locate target; the master gate also applies.
        internal static ConfigEntry<bool> ObjectiveFirstSightGlintEnabled;
        // The spotter's dim, fading outline on a first-sighted side objective; the master gate also applies.
        internal static ConfigEntry<bool> ObjectiveFirstSightOutlineEnabled;
        internal static ConfigEntry<float> ObjectiveHintDelaySeconds;
        internal static ConfigEntry<float> ObjectiveHintBlinkSeconds;
        internal static ConfigEntry<float> ObjectiveHintRepeatSeconds;
        // Local HUD one-shots, never sent over the network.
        internal static ConfigEntry<bool> ContractHudAudioEnabled;
        internal static ConfigEntry<float> ContractHudAudioVolume;
        // Client-local gain on the performance report's cues above vanilla's level; read at each cue.
        internal static ConfigEntry<float> ContractHudAudioReportCueBoost;
        internal static BlackoutBalanceConfig BlackoutBalance;
        internal static SurveyBalanceConfig SurveyBalance;
        internal static PestControlBalanceConfig PestControlBalance;
        internal static ShadowRaidBalanceConfig ShadowRaidBalance;
        internal static PayloadBalanceConfig PayloadBalance;
        internal static WasteDisposalBalanceConfig WasteDisposalBalance;
        internal static ContainmentBalanceConfig ContainmentBalance;
        internal static WhistleblowerBalanceConfig WhistleblowerBalance;
        // One Escalations section with a master switch; each escalation's
        // Enabled view is master && its own entry.
        internal static ConfigEntry<bool> EscalationsEnabled;
        internal static ConfigEntry<float> EscalationNoneChance;
        private static ConfigEntry<bool> _strangerEnabledEntry;
        private static ConfigEntry<bool> _blacksiteEnabledEntry;
        private static ConfigEntry<bool> _congregationEnabledEntry;
        internal static DerivedSetting<bool> StrangerEscalationEnabled;
        internal static DerivedSetting<bool> BlacksiteRetrievalEnabled;
        internal static DerivedSetting<bool> CultEscalationEnabled;
        internal static ConfigEntry<float> StrangerEscalationChance;
        internal static ConfigEntry<bool> StrangerEscalationForce;
        internal static ConfigEntry<float> StrangerEscalationMinDelaySeconds;
        internal static ConfigEntry<float> StrangerEscalationMaxDelaySeconds;
        internal static ConfigEntry<float> BlacksiteRetrievalChance;
        internal static ConfigEntry<bool> BlacksiteRetrievalForce;
        internal static ConfigEntry<float> BlacksiteRetrievalMinDelaySeconds;
        internal static ConfigEntry<float> BlacksiteRetrievalMaxDelaySeconds;
        internal static ConfigEntry<int> BlacksiteRetrievalSoldierCount;
        internal static ConfigEntry<bool> BlacksiteLandingPlacementCacheEnabled;
        internal static ConfigEntry<float> CultEscalationChance;
        internal static ConfigEntry<string> CultEscalationBannedWeathers;
        internal static ConfigEntry<bool> CultEscalationForce;
        internal static ConfigEntry<float> CultEscalationMinDelaySeconds;
        internal static ConfigEntry<float> CultEscalationMaxDelaySeconds;
        internal static ConfigEntry<int> CultEscalationRedCount;
        internal static ConfigEntry<int> CultEscalationBlackCount;
        internal static ConfigEntry<int> CultEscalationWhiteCount;
        internal static ConfigEntry<int> CultistHealth;
        internal static ConfigEntry<int> CultistAttackDamage;
        // Congregation and Seraphim encounter micro-tuning is not configurable;
        // these hold the shipped defaults.
        // The ceremony runs on progress, not phase timers. Defaults live beside the
        // Unity-free model (CongregationProgress) so the regression suite drives the same numbers.
        internal static readonly FixedSetting<float> CultCeremonyRedPrayProgress = FixedSetting.Of(CongregationProgress.DefaultRedPrayThreshold);
        internal static readonly FixedSetting<float> CultCeremonyAllPrayProgress = FixedSetting.Of(CongregationProgress.DefaultAllPrayThreshold);
        internal static readonly FixedSetting<float> CultCeremonyBeatProgress = FixedSetting.Of(CongregationProgress.DefaultBeatProgress);
        internal static readonly FixedSetting<float> CultCeremonyPrayLoopProgress = FixedSetting.Of(CongregationProgress.DefaultPrayLoopProgress);
        internal static readonly FixedSetting<float> CultCeremonyAllPresentProgressPerSecond = FixedSetting.Of(CongregationProgress.DefaultAllPresentProgressPerSecond);
        internal static readonly FixedSetting<float> CultCeremonyStallRuinSeconds = FixedSetting.Of(CongregationProgress.DefaultStallRuinSeconds);
        internal static readonly FixedSetting<float> CultCeremonySpeedUpEtaSeconds = FixedSetting.Of(CongregationProgress.DefaultSpeedUpEtaSeconds);
        internal static readonly FixedSetting<float> CultCeremonySpeedUpProgress = FixedSetting.Of(CongregationProgress.DefaultSpeedUpProgress);
        internal static readonly FixedSetting<float> CultCeremonyDrumSpeedUpTempo = FixedSetting.Of(CongregationProgress.DefaultDrumSpeedUpTempo);
        internal static readonly FixedSetting<float> CultCeremonyDrumSpeedUpRampSeconds = FixedSetting.Of(CongregationProgress.DefaultDrumSpeedUpRampSeconds);
        internal static readonly FixedSetting<float> CultEscalationCloseDetectionRadius = FixedSetting.Of(5.5f);
        internal static readonly FixedSetting<float> CultEscalationSoundDetectionRadius = FixedSetting.Of(18f);
        internal static readonly FixedSetting<float> CultEscalationStareSeconds = FixedSetting.Of(2f);
        internal static readonly FixedSetting<float> CultistAggroMoveSpeed = FixedSetting.Of(2.15f);
        internal static readonly FixedSetting<float> CultistAttackRange = FixedSetting.Of(1.65f);
        internal static readonly FixedSetting<float> CultistAttackCooldownSeconds = FixedSetting.Of(1.35f);
        internal static readonly FixedSetting<float> CultSeraphimScale = FixedSetting.Of(3f);
        internal static readonly FixedSetting<float> CultSeraphimHoverHeight = FixedSetting.Of(20f);
        internal static readonly FixedSetting<float> CultSeraphimRiseDurationSeconds = FixedSetting.Of(4.5f);
        internal static readonly FixedSetting<float> CultSeraphimBeamRange = FixedSetting.Of(170f);
        internal static readonly FixedSetting<float> CultSeraphimAttackRange = FixedSetting.Of(42f);
        internal static readonly FixedSetting<float> CultSeraphimAttackCooldownSeconds = FixedSetting.Of(7.5f);
        internal static readonly FixedSetting<float> CultSeraphimPeriodicVoiceSeconds = FixedSetting.Of(20f);
        internal static readonly FixedSetting<bool> CultSeraphimCullCultistsOnSpawn = FixedSetting.Of(true);
        internal static ConfigEntry<bool> InteriorPlacementDetailedRejectLogging;
        internal static ConfigEntry<bool> ShadowRaidDebugEnabled;
        internal static ConfigEntry<bool> BlacksiteUatOutputMuted;
        internal static ConfigEntry<bool> BlacksiteHelmetLightShadows;
        internal static ConfigEntry<bool> BlacksiteSoldierPresentationLod;
        // The host's Blacksite landing search budget (inside / outside the ship) and bound.
        internal static ConfigEntry<float> BlacksiteLandingSliceMilliseconds;
        internal static ConfigEntry<float> BlacksiteLandingOutsideSliceMilliseconds;
        internal static ConfigEntry<float> BlacksiteLandingSearchMaxSeconds;
        internal static ConfigEntry<bool> PerformanceTimingLogging;
        internal static ConfigEntry<bool> PerformanceReportPreviewEnabled;
        // Bundled prefab wiring, not gameplay tuning; not exposed in the config.
        internal static readonly FixedSetting<string> ShadowRaidDrillPrefabName = FixedSetting.Of("BreachDrill");
        internal static readonly FixedSetting<string> ShadowRaidContainerPrefabName = FixedSetting.Of("Shipping Container 20 Foot");
        internal static readonly FixedSetting<string> ShadowRaidRewardPrefabName = FixedSetting.Of("BlacksiteCargoCrate");
        internal static ConfigEntry<bool> SuppressLguContractShop;
        internal static ContractSelectionConfig ContractSelection;
        private static Harmony _harmony;

        internal static void BindConfig(ConfigFile Config, ManualLogSource Logger, bool warmEffectCaches = true)
        {
            Log = Logger;
            Y4NGZCore.Diagnostics.ModuleLog.Contracts = Logger;
            // Shared facility code in Y4NGZCore logs through this plugin's log source.
            Y4NGZCore.CoreDiagnostics.Log = Logger;

            ShipMonitorText = Config.Bind(
                ContractedConfigSections.Hud,
                "Ship Monitor Text",
                true,
                "Client only. Contracted writes the moon's contract on the ship's main monitor (ORBITING to REWARD). False leaves the monitor to the game and other mods: Contracted writes nothing there and puts the vanilla text and look back. A change made in an in-game config menu applies within a moment; an edit to this file applies at the next game start.");

            ReportSpeed = Config.Bind(
                ContractedConfigSections.Hud,
                "Report Speed",
                ContractPerformanceReportUi.DefaultReportSpeed,
                new ConfigDescription(
                    "Client only. How fast the end-of-round performance report plays when Contracted draws its row: 1 is the stock speed and 0.7 the slowest (0.8 plays it 1.25 times as long). The stock panel, the row's beats and its count-ups follow it; the XP count, the level-up count and the fines panel keep their own speed.",
                    new AcceptableValueRange<float>(ContractPerformanceReportUi.MinReportSpeed, ContractPerformanceReportUi.MaxReportSpeed)));

            ContractCardDisplay = Config.Bind(
                ContractedConfigSections.Hud,
                "Contract Card",
                ContractCardMode.Always,
                "Client only. Always shows the live contract card. Never hides the live card and its alert belt. FadeAfter15Seconds fades the card out after 15 seconds without an update and brings it back on any objective, side objective or alert change, or a new contract; the prompts below it do not move.");

            ContractCardReducedMotion = Config.Bind(
                ContractedConfigSections.Hud,
                "Reduce Contract Card Motion",
                false,
                "Client only. Show new assignments in their final position without the title flight, verb highlight or visor pulse. The HUD reduced motion setting also skips the introduction.");

            ContractCardStyleConfig = Config.Bind(
                ContractedConfigSections.Hud,
                "Contract Card Style",
                ContractCardStyleSettings.Default,
                "Client only. The look of the live contract card under the Vanilla HUD theme. Framed draws an outlined card. Minimal draws a rule under the title and no frame. Bracket draws an accent bracket on the card's right edge. Y4NGZ theme packages draw their own card and ignore this setting. Applies to the live card without a restart; a change made mid-animation lands when the card is at rest.");

            ObjectiveHintsEnabled = Config.Bind(
                ContractedConfigSections.ObjectiveHints,
                "Enabled",
                true,
                "Client only. Master switch for objective hints: the locate pity hint, the first-sight outline, the scan reveal outline and the locate-completion glint. Nothing is sent over the network; every player has their own cues.");

            ObjectiveFirstSightGlintEnabled = Config.Bind(
                ContractedConfigSections.ObjectiveHints,
                "First Sight Glint",
                true,
                "Client only. Give a completed Locate target (seen turning from unfound to found on a Contracted or LGU locate row) one brief, subtle material-emission accent per target per round. It no longer covers a side objective's first sighting; that is First Sight Outline. Never shows through walls or during a pity hint, and does not change its timer. Requires Objective Hints / Enabled.");

            ObjectiveFirstSightOutlineEnabled = Config.Bind(
                ContractedConfigSections.ObjectiveHints,
                "First Sight Outline",
                true,
                "Client only. The first time you sight a Wesley side-objective prop or enemy, draw a blue halo around it on your own screen that pops in and fades out over about 2 s. Parts behind walls show faintly. Once per target per round; a pity hint on the same target takes precedence. Requires Objective Hints / Enabled.");

            ObjectiveHintDelaySeconds = Config.Bind(
                ContractedConfigSections.ObjectiveHints,
                "Delay Seconds",
                ContractObjectiveLocateRules.DefaultHintDelaySeconds,
                new ConfigDescription(
                    "Client only. Seconds you must spend alive inside the facility, with the objective still unfound, before the hint plays. Time outside the facility pauses the count; finding the objective resets it.",
                    new AcceptableValueRange<float>(0f, 3600f)));

            ObjectiveHintBlinkSeconds = Config.Bind(
                ContractedConfigSections.ObjectiveHints,
                "Blink Seconds",
                ContractObjectiveLocateRules.DefaultHintBlinkSeconds,
                new ConfigDescription(
                    "Client only. How long the pulsing outline, HUD scan-pin chevron, and card word pulse hold each time the hint plays; the outline then fades out.",
                    new AcceptableValueRange<float>(ContractPityTimerSettings.MinBlinkSeconds, ContractPityTimerSettings.MaxBlinkSeconds)));

            ObjectiveHintRepeatSeconds = Config.Bind(
                ContractedConfigSections.ObjectiveHints,
                "Repeat Seconds",
                ContractObjectiveLocateRules.DefaultHintRepeatSeconds,
                new ConfigDescription(
                    "Client only. Seconds inside the facility after a hint before it plays again for the same unlocated objective. 0 plays it once per objective.",
                    new AcceptableValueRange<float>(0f, 3600f)));

            ContractHudAudioEnabled = Config.Bind(
                ContractedConfigSections.ContractHudAudio,
                "Enabled",
                true,
                "Client only. Play contract card and objective hint one-shots, and the performance report's sounds, through the vanilla HUD audio source.");

            ContractHudAudioVolume = Config.Bind(
                ContractedConfigSections.ContractHudAudio,
                "Volume",
                1f,
                new ConfigDescription(
                    "Client only. Master volume (0 to 1) for contract HUD one-shots; each cue has its own quieter mix level.",
                    new AcceptableValueRange<float>(0f, 1f)));

            ContractHudAudioReportCueBoost = Config.Bind(
                ContractedConfigSections.ContractHudAudio,
                "Report Cue Boost",
                PerformanceReportAudioPolicy.DefaultReportCueBoost,
                new ConfigDescription(
                    "Client only. Gain applied to the end-of-round report cues on top of vanilla's level (1 = vanilla). Lawson's second pass found vanilla's level too quiet under the end-of-round music.",
                    new AcceptableValueRange<float>(PerformanceReportAudioPolicy.MinReportCueBoost, PerformanceReportAudioPolicy.MaxReportCueBoost)));

            ContractMoonWeights = Config.Bind(
                ContractedConfigSections.Contracts,
                "Moon Contract Weights",
                string.Empty,
                "Host only. Per-moon contract weight overrides. Format: MoonName:Contract=Weight,Contract=Weight;OtherMoon:Contract=Weight.");

            ContractConstellationWeights = Config.Bind(
                ContractedConfigSections.Contracts,
                "Constellation Contract Weights",
                string.Empty,
                "Host only. Per-constellation contract weight overrides when constellation data is available. Format: ConstellationName:Contract=Weight,Contract=Weight.");

            ContractRewardEffectsByTier = Config.Bind(
                ContractedConfigSections.Contracts,
                "Reward Effects By Risk",
                ContractEffectConfig.DefaultRewardEffectsByTier,
                "Host only. Success rewards per risk tier. Separate tiers with semicolons, packages with |, and " +
                "effects with commas, e.g. D=60@quota_percent:15|40@credits:50,next_landing_item:Shovel;S=quota_flat:200. " +
                "When contracts are assigned, each moon rolls one package of its tier, weighted by the number before @ " +
                "(1-1000, default 100); that package is shown before landing and paid. A list without T= applies to all " +
                "tiers; none disables effects. Kinds: quota_percent (0-100, exclusive of 0), quota_flat and credits " +
                "(positive whole amounts), next_landing_item:Name[:quantity] (1-12), ship_upgrade:UpgradeId (one level), " +
                "xp:N (1-2000 XP for every player, needs Y4NGZ Upgrades). " +
                "At most 16 packages per tier and 8 effects per package. Quota effects need [Quota] Enabled; while the " +
                "QuotaOverhaul mod is installed, a package rolled from the QuotaOverhaul lists replaces them.");
            ContractPenaltyEffectsByTier = Config.Bind(
                ContractedConfigSections.Contracts,
                "Penalty Effects By Risk",
                ContractEffectConfig.DefaultPenaltyEffectsByTier,
                "Host only. Ordered, stacking failure penalties. Separate risk tiers with semicolons and effects " +
                "with commas, e.g. D=quota_percent:15,credits:50;S=quota_flat:200. Penalties take one list per tier: " +
                "a list with | or a weight@ prefix uses its first package and logs a warning. A list without T= applies " +
                "to all tiers; none disables effects. Allowed kinds: quota_percent (0-100, exclusive of 0), " +
                "quota_flat and credits (positive whole amounts); xp is refused. At most 8 effects per list. " +
                "Quota effects need [Quota] Enabled; while the QuotaOverhaul mod is installed, the QuotaOverhaul lists replace them.");
            QuotaOverhaulRewardEffectsByTier = Config.Bind(
                ContractedConfigSections.Contracts,
                "QuotaOverhaul Reward Effects By Risk",
                ContractEffectConfig.DefaultQuotaOverhaulRewardEffectsByTier,
                "Host only. Used while the QuotaOverhaul mod is installed, because it owns the quota. Each moon also " +
                "rolls one package of this list's tier; the quota effects in the moon's rolled reward package are replaced, " +
                "once and in their place, by that package; other effects stay, and a package without quota effects is " +
                "unchanged. Same format as Reward Effects By Risk, packages included. Kinds: credits, " +
                "next_landing_item:Name[:quantity], ship_upgrade:UpgradeId, xp:N (1-2000 XP for every player, needs " +
                "Y4NGZ Upgrades); quota effects are skipped. none adds nothing.");
            QuotaOverhaulPenaltyEffectsByTier = Config.Bind(
                ContractedConfigSections.Contracts,
                "QuotaOverhaul Penalty Effects By Risk",
                ContractEffectConfig.DefaultQuotaOverhaulPenaltyEffectsByTier,
                "Host only. Used while the QuotaOverhaul mod is installed, because it owns the quota. The quota effects in a " +
                "contract's penalty list are replaced, once and in their place, by this list's tier; other effects stay, and a " +
                "list without quota effects is unchanged. Same format as Penalty Effects By Risk (one list per tier). " +
                "Kind: credits (a crew that holds less pays what it holds); quota effects are skipped and xp is refused. " +
                "none adds nothing.");
            if (warmEffectCaches)
            {
                MoonContractState.GetCachedContractEffectTable(
                    ContractRewardEffectsByTier, Y4NGZCore.Modules.Quota.ContractEffectDirection.Reward);
                MoonContractState.GetCachedContractEffectTable(
                    ContractPenaltyEffectsByTier, Y4NGZCore.Modules.Quota.ContractEffectDirection.Penalty);
                MoonContractState.GetCachedContractEffectTable(
                    QuotaOverhaulRewardEffectsByTier, Y4NGZCore.Modules.Quota.ContractEffectDirection.Reward, quotaOverhaulFallback: true);
                MoonContractState.GetCachedContractEffectTable(
                    QuotaOverhaulPenaltyEffectsByTier, Y4NGZCore.Modules.Quota.ContractEffectDirection.Penalty, quotaOverhaulFallback: true);
            }

            QuotaHazardPayPercentByWeather = Config.Bind(
                ContractedConfigSections.Contracts,
                "Hazard Pay Percent By Weather",
                QuotaOverhaulRules.DefaultHazardPayPercentByWeather,
                "Host only. Extra quota reduction on contract success by weather. Format: Eclipse=10,Stormy=5. Ignored while QuotaOverhaul owns the quota.");

            SuppressLguContractShop = Config.Bind(
                ContractedConfigSections.Contracts,
                "Suppress LGU Contract Shop",
                true,
                "Host only. When true, Lategame Upgrades' own contract purchases (its shop's random and specified moon entries, and the 'contract' terminal command) are refused on the host, because Contracted assigns the contract for every moon itself. Clients are always refused whatever their own value says: LGU's purchase asks the host to overwrite the assignment for everyone, so only the host's value decides. Ignored when Lategame Upgrades is not installed.");

            ContractSelection = new ContractSelectionConfig(Config, warmEffectCaches);

            QuotaOverhaulEnabled = Config.Bind(
                ContractedConfigSections.Quota,
                "Enabled",
                true,
                "Host only. When true, Contracted manages base quota scaling, crew-loss quota penalties, hazard pay and quota contract effects. " +
                "While the QuotaOverhaul mod is installed, Contracted leaves the quota to it and keeps its performance report; leave this true then, or the report stays off too. " +
                "When false, Contracted's performance-report extension (title, ledger row, notes, XP hold) also stands down and vanilla's report is left untouched on every machine, unless a contract paid a credit, item or upgrade effect; a client may hold its XP screen for a moment until the host's round-end report arrives.");
            SyncScrapLostStampOwnership();
            QuotaOverhaulEnabled.SettingChanged += (_, __) => SyncScrapLostStampOwnership();

            QuotaStartingQuota = Config.Bind(
                ContractedConfigSections.Quota,
                "Starting Quota",
                200,
                new ConfigDescription(
                    "Host only. Base quota before first-quota player scaling. Ignored while QuotaOverhaul owns the quota.",
                    new AcceptableValueRange<int>(1, 1000000)));

            QuotaPlayerMultiplierEnabled = Config.Bind(
                ContractedConfigSections.Quota,
                "First Quota Player Scaling",
                true,
                "Host only. When true, the very first quota scales by player count. Ignored while QuotaOverhaul owns the quota.");

            QuotaPlayerMultiplierPerPlayer = Config.Bind(
                ContractedConfigSections.Quota,
                "First Quota Multiplier Per Player",
                0.25f,
                new ConfigDescription(
                    "Host only. Quota multiplier added for each counted player above the threshold on the first quota. Ignored while QuotaOverhaul owns the quota.",
                    new AcceptableValueRange<float>(0f, 10f)));

            QuotaPlayerMultiplierThreshold = Config.Bind(
                ContractedConfigSections.Quota,
                "First Quota Player Threshold",
                1,
                new ConfigDescription(
                    "Host only. Players up to and including this count do not increase the first quota. Ignored while QuotaOverhaul owns the quota.",
                    new AcceptableValueRange<int>(0, 32)));

            QuotaPlayerMultiplierCap = Config.Bind(
                ContractedConfigSections.Quota,
                "First Quota Player Cap",
                8,
                new ConfigDescription(
                    "Host only. Maximum player count used by first-quota scaling. Ignored while QuotaOverhaul owns the quota.",
                    new AcceptableValueRange<int>(1, 64)));

            QuotaBaseIncreasePercent = Config.Bind(
                ContractedConfigSections.Quota,
                "Quota Increase Percent",
                25,
                new ConfigDescription(
                    "Host only. Percent increase applied to the stored base quota whenever a quota is completed. Ignored while QuotaOverhaul owns the quota.",
                    new AcceptableValueRange<int>(0, 1000)));

            QuotaDeathPenaltyModeEntry = Config.Bind(
                ContractedConfigSections.Quota,
                "Death Penalty Mode",
                QuotaDeathPenaltyMode.Dynamic,
                "Host only. Off: crew deaths never raise the quota. Static: each death adds Death Penalty " +
                "Percent Per Player. Dynamic: the penalty scales from crew size up to Death Penalty Dynamic Cap. " +
                "Penalties below Death Penalty Minimum Threshold are waived. " +
                "Ignored while QuotaOverhaul owns the quota.");
            QuotaDeathPenaltyEnabled = new DerivedSetting<bool>(
                () => QuotaDeathPenaltyModeEntry.Value != QuotaDeathPenaltyMode.Off);
            QuotaDeathPenaltyDynamic = new DerivedSetting<bool>(
                () => QuotaDeathPenaltyModeEntry.Value == QuotaDeathPenaltyMode.Dynamic);

            QuotaDeathPenaltyPercentPerPlayer = Config.Bind(
                ContractedConfigSections.Quota,
                "Death Penalty Percent Per Player",
                0.12f,
                new ConfigDescription(
                    "Host only. Static crew-loss quota penalty per dead player when Death Penalty Mode is Static. Ignored while QuotaOverhaul owns the quota.",
                    new AcceptableValueRange<float>(0f, 1f)));

            QuotaDeathPenaltyDynamicCap = Config.Bind(
                ContractedConfigSections.Quota,
                "Death Penalty Dynamic Cap",
                0.5f,
                new ConfigDescription(
                    "Host only. Maximum dynamic quota penalty fraction for a full crew wipe. Ignored while QuotaOverhaul owns the quota.",
                    new AcceptableValueRange<float>(0f, 1f)));

            QuotaDeathPenaltyThreshold = Config.Bind(
                ContractedConfigSections.Quota,
                "Death Penalty Minimum Threshold",
                0.25f,
                new ConfigDescription(
                    "Host only. Minimum net crew-loss penalty fraction required before a quota death penalty applies (default 0.25 waives small single-death penalties in larger crews; 0 applies every death penalty). Ignored while QuotaOverhaul owns the quota.",
                    new AcceptableValueRange<float>(0f, 1f)));

            QuotaDeathPenaltyRecoveryBonus = Config.Bind(
                ContractedConfigSections.Quota,
                "Death Penalty Recovery Bonus",
                0.5f,
                new ConfigDescription(
                    "Host only. Fraction of one player's crew-loss quota penalty removed for each recovered body. Ignored while QuotaOverhaul owns the quota.",
                    new AcceptableValueRange<float>(0f, 1f)));

            BlackoutBalance = new BlackoutBalanceConfig(Config);
            SurveyBalance = new SurveyBalanceConfig(Config);
            PestControlBalance = new PestControlBalanceConfig(Config);
            ShadowRaidBalance = new ShadowRaidBalanceConfig(Config);
            PayloadBalance = new PayloadBalanceConfig(Config);
            WasteDisposalBalance = new WasteDisposalBalanceConfig(Config);

            ContainmentBalance = new ContainmentBalanceConfig(Config);
            WhistleblowerBalance = new WhistleblowerBalanceConfig(Config);
            // The witness-escort keys feed BlacksiteCustodySettings, which custody
            // reads every server tick. Applied here because the schema binds the keys and the
            // bootstrap wires them to the runtime.
            WhistleblowerBalance.ApplyCustodySettings();

            EscalationsEnabled = Config.Bind(
                ContractedConfigSections.Escalations,
                "Enabled",
                true,
                "Host only. Master switch: when false, no escalation of any kind can occur.");

            EscalationNoneChance = Config.Bind(
                ContractedConfigSections.Escalations,
                "No Escalation Weight",
                EscalationConfigDefaults.NoneWeight,
                new ConfigDescription(
                    "Host only. Selection weight for landing with no escalation, weighed against each enabled escalation's Chance. With the defaults (0.90 against Stranger 0.05 and Blacksite 0.05, Congregation off) total weight is 1.00 so 10% of landings escalate; enabling Congregation adds 0.05 (total 1.05, ~14.3%).",
                    new AcceptableValueRange<float>(0f, 1f)));

            _strangerEnabledEntry = Config.Bind(
                ContractedConfigSections.Escalations,
                "Stranger Enabled",
                true,
                "Host only. If true, The Stranger can be selected as the one runtime escalation on valid moons.");
            StrangerEscalationEnabled = new DerivedSetting<bool>(
                () => EscalationsEnabled.Value && _strangerEnabledEntry.Value);

            StrangerEscalationChance = Config.Bind(
                ContractedConfigSections.Escalations,
                "Stranger Chance",
                EscalationConfigDefaults.StrangerChance,
                new ConfigDescription(
                    "Host only. Selection weight for The Stranger; 0.05 is 5% of landings when enabled weights add up to 1.00 (~4.8% if Congregation is also enabled at default weights).",
                    new AcceptableValueRange<float>(0f, 1f)));

            StrangerEscalationForce = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Stranger Force Every Round",
                false,
                "Host only. Testing only. When true, The Stranger is selected on every valid moon.");

            StrangerEscalationMinDelaySeconds = Config.Bind(
                ContractedConfigSections.Escalations,
                "Stranger Min Delay Seconds",
                120f,
                new ConfigDescription(
                    "Host only. Minimum seconds after landing before The Stranger can start.",
                    new AcceptableValueRange<float>(10f, 900f)));

            StrangerEscalationMaxDelaySeconds = Config.Bind(
                ContractedConfigSections.Escalations,
                "Stranger Max Delay Seconds",
                180f,
                new ConfigDescription(
                    "Host only. Maximum seconds after landing before The Stranger can start.",
                    new AcceptableValueRange<float>(10f, 1200f)));

            _blacksiteEnabledEntry = Config.Bind(
                ContractedConfigSections.Escalations,
                "Blacksite Retrieval Enabled",
                true,
                "Host only. If true, Blacksite Retrieval can occur on valid moons. The team retrieves supported contract objectives; on other contracts it raids facility scrap or the apparatus.");
            BlacksiteRetrievalEnabled = new DerivedSetting<bool>(
                () => EscalationsEnabled.Value && _blacksiteEnabledEntry.Value);

            BlacksiteRetrievalChance = Config.Bind(
                ContractedConfigSections.Escalations,
                "Blacksite Retrieval Chance",
                EscalationConfigDefaults.BlacksiteRetrievalChance,
                new ConfigDescription(
                    "Host only. Selection weight for Blacksite Retrieval during an eligible contract; 0.05 is 5% of landings when enabled weights add up to 1.00 (~4.8% if Congregation is also enabled at default weights).",
                    new AcceptableValueRange<float>(0f, 1f)));

            BlacksiteRetrievalForce = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Blacksite Retrieval Force Every Round",
                false,
                "Host only. Testing only. Bypasses chance and delay, but never the contract mode table (Containment Breach is never raided) and never an unresolved contract reading.");

            BlacksiteRetrievalMinDelaySeconds = Config.Bind(
                ContractedConfigSections.Escalations,
                "Blacksite Retrieval Min Delay Seconds",
                150f,
                new ConfigDescription(
                    "Host only. Minimum seconds after landing before Blacksite Retrieval can start.",
                    new AcceptableValueRange<float>(10f, 900f)));

            BlacksiteRetrievalMaxDelaySeconds = Config.Bind(
                ContractedConfigSections.Escalations,
                "Blacksite Retrieval Max Delay Seconds",
                360f,
                new ConfigDescription(
                    "Host only. Maximum seconds after landing before Blacksite Retrieval can start.",
                    new AcceptableValueRange<float>(10f, 1200f)));

            BlacksiteRetrievalSoldierCount = Config.Bind(
                ContractedConfigSections.Escalations,
                "Blacksite Retrieval Soldier Count",
                6,
                new ConfigDescription(
                    "Host only. Number of military hostiles spawned by Blacksite Retrieval.",
                    new AcceptableValueRange<int>(1, 10)));

            // The per-moon landing placement cache (BlacksiteLandingPlacementJob).
            BlacksiteLandingPlacementCacheEnabled = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Blacksite Landing Placement Cache",
                true,
                "Host only. Remembers each moon's proven Blacksite landing in BepInEx/config/" + Plugin.Guid + ".blacksite-landings.json. "
                + "A cached landing is re-checked each visit and, if anything changed, the full landing search runs instead. "
                + "Off always runs the full search and never reads or writes the file.");

            _congregationEnabledEntry = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation Enabled",
                EscalationConfigDefaults.CongregationEnabled,
                "Host only. If true, The Congregation cult escalation can occur on valid moons. Off by default.");
            CultEscalationEnabled = new DerivedSetting<bool>(
                () => EscalationsEnabled.Value && _congregationEnabledEntry.Value);

            CultEscalationChance = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation Chance",
                EscalationConfigDefaults.CongregationChance,
                new ConfigDescription(
                    "Host only. Selection weight for The Congregation when Congregation Enabled is true; with default weights enabled total becomes 1.05 (~4.8% Congregation, ~14.3% any escalation).",
                    new AcceptableValueRange<float>(0f, 1f)));

            CultEscalationBannedWeathers = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation Banned Weathers",
                CongregationWeatherBan.DefaultBannedWeathers,
                "Host only. Comma-separated weather names that block The Congregation; it is not rolled under them, and it is skipped if the weather turns to one before it starts. Names ignore case, spaces, '-' and '_' and match WeatherRegistry names (for example Meteor Shower). Empty allows every weather.");

            CultEscalationForce = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Congregation Force Every Round",
                false,
                "Host only. Testing only. When true, The Congregation starts shortly after landing on every valid moon.");

            CultEscalationMinDelaySeconds = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation Min Delay Seconds",
                150f,
                new ConfigDescription(
                    "Host only. Minimum seconds after landing before The Congregation can start.",
                    new AcceptableValueRange<float>(10f, 900f)));

            CultEscalationMaxDelaySeconds = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation Max Delay Seconds",
                360f,
                new ConfigDescription(
                    "Host only. Maximum seconds after landing before The Congregation can start.",
                    new AcceptableValueRange<float>(10f, 1200f)));

            CultEscalationRedCount = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation Red Cultists",
                2,
                new ConfigDescription(
                    "Host only. Number of red cultists spawned by The Congregation.",
                    new AcceptableValueRange<int>(0, 8)));

            CultEscalationBlackCount = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation Black Cultists",
                3,
                new ConfigDescription(
                    "Host only. Number of black cultists spawned by The Congregation.",
                    new AcceptableValueRange<int>(0, 8)));

            CultEscalationWhiteCount = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation White Cultists",
                1,
                new ConfigDescription(
                    "Host only. Number of white ritual cultists spawned by The Congregation.",
                    new AcceptableValueRange<int>(0, 3)));

            CultistHealth = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation Cultist Health",
                3,
                new ConfigDescription(
                    "Host only. Hit points for ritual cultists.",
                    new AcceptableValueRange<int>(1, 12)));

            CultistAttackDamage = Config.Bind(
                ContractedConfigSections.Escalations,
                "Congregation Attack Damage",
                35,
                new ConfigDescription(
                    "Host only. Damage dealt by a cultist stab.",
                    new AcceptableValueRange<int>(5, 100)));

            // The CCTV Security config surface is owned by LethalCCTV's own config file;
            // Contracted binds none of it.

            InteriorPlacementDetailedRejectLogging = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Detailed Placement Reject Logging",
                false,
                "Local only. When true, logs every rejected interior placement candidate. Leave false during normal play; failed plans still log compact reject summaries.");

            // The placement layer lives in Y4NGZCore and has no config of its
            // own, so hand it this toggle rather than have it reach back here.
            Y4NGZCore.CoreDiagnostics.DetailedPlacementRejectLoggingProvider =
                () => InteriorPlacementDetailedRejectLogging?.Value == true;

            ShadowRaidDebugEnabled = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Shadow Raid Debug Logging",
                false,
                "Local only. Enables rate-limited Shadow Raid and Blacksite Retrieval UAT diagnostics.");

            // Frame-cost A/B switches.
            BlacksiteUatOutputMuted = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Blacksite UAT Output Muted",
                false,
                "Local only. Blacksite [UAT] producers skip building their lines (each is still counted for the "
                + "[UAT][Cost] census); any remaining line is dropped at the log sink. The [UAT][Cost] "
                + "line still prints. For log I/O A/B. Needs Shadow Raid Debug Logging on.");

            BlacksiteHelmetLightShadows = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Blacksite Helmet Light Shadows",
                true,
                "Client only. When off, Blacksite soldier helmet lights cast no shadows. Performance A/B.");

            // The per-soldier presentation LOD (BlacksiteSoldierLodPolicy). Local to this peer.
            BlacksiteSoldierPresentationLod = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Blacksite Soldier Presentation LOD",
                true,
                "Client only. When off, every soldier runs full-rate animator, aim pose, helmet light and equipment presentation "
                + "on this client regardless of distance. Performance A/B.");

            // 1 ms a frame. A search takes about 1,600-1,900 frames at this slice
            // (18-21 s at 90 fps, 29-34 s at 56 fps); 0.5 ms doubles that, which delays the raid too much.
            BlacksiteLandingSliceMilliseconds = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Blacksite Landing Search Slice Milliseconds",
                1f,
                new ConfigDescription(
                    "Host only. Milliseconds a frame the Blacksite landing search may spend while you are inside "
                    + "the ship. Every frame runs one search step; a further step runs only if its last measured "
                    + "cost fits in what is left. Lower is smoother but the raid arrives later.",
                    new AcceptableValueRange<float>(0.1f, 8f)));

            BlacksiteLandingOutsideSliceMilliseconds = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Blacksite Landing Search Outside Slice Milliseconds",
                1f,
                new ConfigDescription(
                    "Host only. The same budget while you are outside the ship; never more than the inside value.",
                    new AcceptableValueRange<float>(0.1f, 8f)));

            BlacksiteLandingSearchMaxSeconds = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Blacksite Landing Search Max Seconds",
                90f,
                new ConfigDescription(
                    "Host only. Seconds the Blacksite landing search may run. At the bound a hover search keeps "
                    + "the obstructed rappel foot it has found; a search with no landing yet skips the raid.",
                    new AcceptableValueRange<float>(10f, 600f)));

            PerformanceTimingLogging = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Performance Timing Logging",
                false,
                "Local only. Developer profiling switch for the per-frame timing reports. Off, a runtime pass "
                + "only reports once it costs more than a whole frame at 60 fps, and it reports at "
                + "Info; the one-time Harmony patch census drops to Debug. On, the investigation "
                + "thresholds and Warning levels come back, so a pass over 5ms is reported loudly. "
                + "The once-per-round landing and HUD-reveal timing lines are unaffected either way.");

            // Local debug-only report preview. Off binds no input and does nothing.
            PerformanceReportPreviewEnabled = Config.Bind(
                ContractedConfigSections.Diagnostics,
                "Performance Report Preview",
                false,
                "Client only. Developer layout aid. On, Ctrl+Alt+F11 steps the performance report through a "
                + "hazard-pay sample, the same sample without hazard pay (both draw the five cells), "
                + "an eight-row sample when the HUD has more than four player slots, then "
                + "closed, in orbit or on a moon, "
                + "and Y4NGZDebugTools can open it too. The sample never reaches XP, tokens or the "
                + "save, and it will not open over a real round-end report. Leave off "
                + "for normal play.");
        }

        internal static void Initialize(ConfigFile Config, ManualLogSource Logger, Harmony harmony)
        {
            BindConfig(Config, Logger);
            PerformanceReportPreview.Initialize(PerformanceReportPreviewEnabled);

            // Eight seconds of high-rate gait and motion detail per soldier after a
            // failure transition.
            BlacksiteDiagnostics.DetailCapture.Configure(8f);

            ContractAssetLoader.Load();
            AuthoredInteriorPlacementStore.Load();
            // LethalCCTV owns the real mainframe/vault preview factory and assigns this
            // hook at its own bootstrap. Without LethalCCTV nothing ever claims it, the debug
            // GUI receives null for those kinds, and the capture UI aborts the edit session —
            // so claim the slot with proportioned primitive ghosts only while it is still
            // empty. Either load order stays correct: a factory LethalCCTV registered first is
            // kept, and one it registers later overwrites this fallback with the real prefabs.
            if (InteriorFixtureHooks.FixturePreviewFactory == null)
                InteriorFixtureHooks.FixturePreviewFactory = AuthoredInteriorPlacementDebugApi.CreateFixtureFallbackPreview;
            BreachDrillItemRegistry.Register();
            BreachHardDriveItemRegistry.Register();
            BlacksiteEquipmentAssets.Register();
            CongregationLoot.Register();
            SurveyBeaconItemRegistry.Register();
            WhistleblowerEnemyRegistry.Register();
            PestControlTrapRegistry.Register();
            WasteDisposalIncineratorRegistry.Register();
            ContractScrapValueSync.Register();
            ContractSlagIngotItemRegistry.EnsureRegistered();
            BreachContainerController.PrepareNetworkPrefab();

            _harmony = harmony ?? new Harmony(PLUGIN_GUID);
            // Every patch class and manual compat patch is isolated via TryPatch / TryApplyPatch
            // so a single signature drift or mod conflict logs a warning and cannot abort the rest
            // of Contracted's patches, round-event subscriptions, or capability registrations.
            TryPatch(typeof(StartOfRoundPatches));
            TryPatch(typeof(MoonContractStartOfRoundPatches));
            TryPatch(typeof(ContractScrapValueSync.Lifecycle));
            TryPatch(typeof(MoonContractShipMonitorPatches));
            TryPatch(typeof(BlackoutDungeonFlowPatch));
            TryPatch(typeof(BreachAuthoredTileInjectionCleanupPatch));
            TryPatch(typeof(BlackoutBreakerSpawnMapObjectPatch));
            TryPatch(typeof(BlackoutRefreshLightsPatch));
            TryPatch(typeof(BlackoutBreakerSwitchPatch));
            TryPatch(typeof(BlackoutBreakerLocalTriggerPatch));
            TryPatch(typeof(BlackoutBreakerReplicatedTriggerPatch));
            // Borrows the vanilla knife parts for CongregationLoot once Items are loaded.
            TryPatch(typeof(CongregationLootPatches));
            // A living Seraphim keeps its NavMeshAgent off instead of vanilla re-enabling it every frame.
            TryPatch(typeof(SeraphimAgentEnablePatch));
            TryPatch(typeof(MoonContractTerminalTextPatch));
            TryPatch(typeof(MoonContractOptionalTerminalCompatibilityStartPatch));
            // The renderer-independent contract list command.
            TryPatch(typeof(MoonContractsTerminalCommandStartPatch));
            TryPatch(typeof(MoonContractsTerminalCommandLoadPatch));
            TryPatch(typeof(MoonContractsTerminalCommandHelpPatch));
            // Applied manually - PatchAll throws on its zero-target TargetMethods
            // when darmuh's TerminalStuff is absent, killing the rest of this list.
            TryApplyPatch(nameof(MoonsPlusContractLabelPatch), () => MoonsPlusContractLabelPatch.Apply(_harmony));
            TryApplyPatch(nameof(MoonContractOptionalTerminalCompatibility), () => MoonContractOptionalTerminalCompatibility.Initialize(_harmony));
            // Applied by hand and only when LGU is loaded - the targets live in a foreign
            // assembly, so they cannot be named in a [HarmonyPatch] attribute.
            TryApplyPatch(nameof(Y4NGZCompany.Core.Compatibility.LategameUpgradesShopSuppression), () => Y4NGZCompany.Core.Compatibility.LategameUpgradesShopSuppression.Apply(_harmony));
            // 'contracts' prints our list while the LGU shop is suppressed. A prefix on
            // Interactive Terminal API's parser postfix, resolved by name like the patch above.
            TryApplyPatch(nameof(MoonContractLguTerminalTakeover), () => MoonContractLguTerminalTakeover.Apply(_harmony));
            // The objective-progress postfixes, same reasoning - LGU's contract objects
            // live in a foreign assembly, so their ClientRpcs are patched by hand and only when
            // LGU is loaded.
            TryApplyPatch(nameof(Y4NGZCompany.Core.Compatibility.LategameUpgradesContractObjects), () => Y4NGZCompany.Core.Compatibility.LategameUpgradesContractObjects.ApplyProgressPatches(_harmony));
            TryApplyPatch(nameof(Y4NGZCompany.Core.Compatibility.WesleysTrialsCompat), () => Y4NGZCompany.Core.Compatibility.WesleysTrialsCompat.ApplyLifecyclePatches(_harmony));
            TryPatch(typeof(MoonContractEscalationDepartureSweepPatch));
            TryPatch(typeof(MoonContractEndOfRoundPatch));
            SubscribeRoundEvents();
            TryPatch(typeof(ContractEffectPatches));
            TryPatch(typeof(QuotaOverhaulPlayerCountPatch));
            TryPatch(typeof(QuotaOverhaulSetNewProfitQuotaPatch));
            TryPatch(typeof(QuotaOverhaulSyncNewProfitQuotaPatch));
            TryPatch(typeof(MoonContractPrePerformanceReportPatch));
            TryPatch(typeof(MoonContractDaysLeftDelayPatch));
            TryPatch(typeof(MoonContractPlayerLevelDelayPatch));
            // The level-up that ran hands a HUD theme's round end from report to XP.
            TryPatch(typeof(MoonContractRoundEndThemeXpPatch));
            // The stats fill that ran arms a HUD theme's report and XP reveals.
            TryPatch(typeof(MoonContractRoundEndThemeReportPatch));
            TryApplyPatch(nameof(MoonContractUpgradesXpUiDelayPatch), () => MoonContractUpgradesXpUiDelayPatch.Apply(_harmony));
            TryPatch(typeof(MoonContractPenaltyAnimationPatch));
            TryPatch(typeof(SurveyDropshipOpenPatch));
            TryPatch(typeof(ContractDropshipAutoOpenPatch));
            TryPatch(typeof(SurveyBeaconCarryPatch));
            // Apply Shadow Raid drill carry pose after vanilla writes the hand socket (gated on BreachDrillItem.HasLive).
            TryPatch(typeof(BreachDrillCarryPatch));
            // A survey beacon a player lets go counts as carried and re-arms a joiner's muted drop clip.
            TryPatch(typeof(SurveyBeaconSetObjectAsNoLongerHeldPatch));
            TryPatch(typeof(SurveyBeaconPlaceGrabbableObjectPatch));
            TryPatch(typeof(SurveyBeaconDropHeldItemPatch));
            // Another player's grab sets a client's survey beacon inside flag from where it is held.
            TryPatch(typeof(SurveyBeaconGrabObjectClientRpcPatch));
            // Core builds the lockdown gates from Contracted's assets and installs the two entrance patches.
            TryApplyPatch(nameof(LockdownGates), () => LockdownGates.UseAssets(ContainmentBreachDirector.CreateGateAssets()));
            // A player pushing the Payload cart through an entrance takes it with him.
            TryPatch(typeof(PayloadCartEntranceTeleportPatch));
            // The terminal reads contract labels through the MoonAssignments capability (ContractedModuleProviders).
            TryPatch(typeof(WhistleblowerEnemySpawnGuardPatch));
            TryPatch(typeof(MoonContractRuntimePatch));
            // A local scan press outlines the unfound objectives in its scan tube.
            TryPatch(typeof(Y4NGZCompany.Contracts.ObjectiveHints.ObjectiveScanRevealPatch));
            TryPatch(typeof(BlacksiteRadMechAttackEventPatches));
            TryPatch(typeof(BlacksiteNativeShotgunPatch));
            TryPatch(typeof(BlacksiteSlimeRayPatch));
            TryPatch(typeof(BlacksiteVanillaStrategyPatches));
            TryPatch(typeof(BlacksiteVanillaUpdatePatches));
            TryPatch(typeof(BlacksiteCoilObservationPatch));
            TryPatch(typeof(BlacksiteBarberBeatPatch));
            TryPatch(typeof(BlacksiteJesterCrankPatch));
            TryPatch(typeof(BlacksiteCapturedPlayerCollisionPatches));
            TryPatch(typeof(BlacksiteNativePlayerCapturePatches));
            TryPatch(typeof(BlacksiteDogCollisionPatch));
            TryPatch(typeof(BlacksiteFleaRescuePatch));
            TryPatch(typeof(BlacksiteFleaPosePatch));
            TryPatch(typeof(BlacksiteSpiderWebPatch));
            TryPatch(typeof(BlacksiteVanillaHitClockPatches));
            TryPatch(typeof(BlacksiteBatonStun));
            TryPatch(typeof(MaskedVsSoldiersPatches));
            // Applied by hand, not PatchAll, so a GiantKiwiAI member this build cannot
            // resolve logs once and disables the release instead of throwing out of plugin init.
            TryApplyPatch(nameof(BlacksiteKiwiThreatPatches), () => BlacksiteKiwiThreatPatches.Apply(_harmony));

            TryPatch(typeof(MoonContractScrapGrabStatsPatch));
            TryPatch(typeof(BlacksiteSoldierHeldDriveGrabGuardPatch));
            TryPatch(typeof(MoonContractEnemyHitStatsPatch));
            TryPatch(typeof(MoonContractEnemyKillStatsPatch));
            // Payload push patches, First Person View stand-down included, apply at plugin init, not on the
            // Payload activation frame, where the PlayerControllerB.Update transpiler dominates a hitch. Every
            // patch body early-outs unless the local player is pushing a payload cart or has a two-handed item
            // in a cart pocket, so applying them early is behaviour-neutral.
            PayloadPushPatches.EnsureApplied();
            ContainmentBreachDirector.EnsureInstance();
            // Warm the Whistleblower foley here rather than on his Start. The pools are
            // eleven .ogg files streamed over UnityWebRequest, so loading them from Start leaves
            // his first swing, first hit and first steps silent. Plugin.CoroutineHost is the
            // plugin's own DontDestroyOnLoad host, so the load survives every scene change;
            // WhistleblowerEnemyAI.Start still calls EnsureLoaded as the fallback.
            WhistleblowerSoundLibrary.EnsureLoaded(Plugin.CoroutineHost);
            // The Payload cart's ten clips load on the same host for the same reason: a staged load at
            // the cart's own spawn, one clip per frame, put 80.78 ms of main-thread decode across the
            // nineteen frames right after touchdown. PayloadCartController.OnNetworkSpawn still calls
            // EnsureAudioLoads, which is a no-op once the load has started.
            PayloadCartAudio.EnsureAudioLoads(Plugin.CoroutineHost);
            // Everything another feature reads out of Contracted goes through
            // Y4NGZCore. Registered last, after the patches and the director, so a
            // consumer that resolves a capability the moment it appears finds the state behind
            // it already initialised.
            ContractedModuleProviders.EnsureRegistered();
            // Install after binding config; the optional settings host may arrive later.
            ContractHudSettingsRows.Install();
            Log.LogInfo($"{PLUGIN_NAME} v{Plugin.Version} loaded.");
            Log.LogInfo($"[MoonContracts.Build] module={typeof(ContractsBootstrap).Assembly.ManifestModule.ModuleVersionId}, location={typeof(ContractsBootstrap).Assembly.Location}, blacksite=landing-gear-v1.");
        }

        /// <summary>
        /// Contracted's reactions to Core's round events, subscribed once at startup. Within a
        /// moment they run by <c>order</c>; each reaction checks host or client itself.
        /// <c>StartOfRound.Instance</c> is the object that raised the event: <c>Awake</c> assigns
        /// it before <c>Start</c>, and vanilla calls <c>ResetShip</c> on itself.
        /// </summary>
        private static void SubscribeRoundEvents()
        {
            SubscribeRoundEvent(RoundEvent.SessionStarted, 100, "ContractScrapValueSync.BeginRoundServer",
                ContractScrapValueSync.BeginRoundServer);
            SubscribeRoundEvent(RoundEvent.SessionStarted, 200, "ContractEffectRuntime.OnSessionStart",
                ContractEffectRuntime.OnSessionStart);
            SubscribeRoundEvent(RoundEvent.SessionStarted, 300, "QuotaOverhaulRules.EnsureSaveStateLoaded", () =>
            {
                QuotaOverhaulRules.EnsureSaveStateLoaded(StartOfRound.Instance);
                QuotaOverhaulRules.RecordCurrentPlayerCountForFirstQuota();
            });
            // Vanilla's one ResetSavedGameValues call is on GameNetworkManager.Instance. Core raises
            // this for every isHostingGame call; the runtime's narrower save-host check decides first.
            SubscribeRoundEvent(RoundEvent.SavedValuesReset, 100, "ContractEffectRuntime.OnSavedGameValuesReset",
                () => ContractEffectRuntime.OnSavedGameValuesReset(GameNetworkManager.Instance));
            SubscribeRoundEvent(RoundEvent.RunReset, 100, "QuotaOverhaulRules.InitializeNewRun",
                () => QuotaOverhaulRules.InitializeNewRun(StartOfRound.Instance, "ship reset"));
            SubscribeRoundEvent(RoundEvent.RunReset, 200, "ContractEffectRuntime.OnRunReset",
                ContractEffectRuntime.OnRunReset);
        }

        private static void SubscribeRoundEvent(RoundEvent moment, int order, string label, System.Action callback)
        {
            if (!RoundEvents.Subscribe(moment, ModuleHarmonyIds.Contracted, order, label, callback))
                Log.LogWarning($"[MoonContracts.Lifecycle] Round event {moment} refused subscriber '{label}'; it will not run "
                    + "this session; check for a second Contracted start or an early plugin teardown.");
        }

        private static void SyncScrapLostStampOwnership()
        {
            // Contracted's report states the round's scrap loss only while the report/quota module is enabled.
            // When [Quota] Enabled is false, vanilla's report stays untouched so Core keeps ALL SCRAP LOST.
            Y4NGZCompany.Experience.UITheme.HudRoundEndStamps.ScrapLostOwned =
                QuotaOverhaulEnabled == null || QuotaOverhaulEnabled.Value;
        }

        private static bool TryPatch(System.Type patchType)
        {
            return TryPatch(_harmony, patchType, Log);
        }

        internal static bool TryPatch(Harmony harmony, System.Type patchType, ManualLogSource log)
        {
            if (harmony == null || patchType == null)
                return false;

            try
            {
                harmony.PatchAll(patchType);
                return true;
            }
            catch (System.Exception ex)
            {
                log?.LogWarning(
                    $"[MoonContracts.Patches] Patch '{patchType.Name}' failed to apply and was skipped "
                    + $"({ex.GetType().Name}: {ex.Message}); the rest of Contracted continues loading.");
                return false;
            }
        }

        private static bool TryApplyPatch(string label, System.Action apply)
        {
            return TryApplyPatch(label, apply, Log);
        }

        internal static bool TryApplyPatch(string label, System.Action apply, ManualLogSource log)
        {
            if (apply == null)
                return false;

            try
            {
                apply();
                return true;
            }
            catch (System.Exception ex)
            {
                log?.LogWarning(
                    $"[MoonContracts.Patches] Optional patch step '{label}' failed and was skipped "
                    + $"({ex.GetType().Name}: {ex.Message}); the rest of Contracted continues loading.");
                return false;
            }
        }
    }
}


