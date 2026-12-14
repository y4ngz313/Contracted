using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BepInEx;
using LethalLib.Modules;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering;

using Y4NGZCore.Assets;
using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
using Y4NGZCompany.Escalations.Congregation;
using Y4NGZCompany.Contracts.Payload;
using Y4NGZCompany.Contracts.Whistleblower;
using Y4NGZCompany.Contracts.ShadowRaid;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class ContractAssetLoader
    {
        private const string BundleFileName = ContractedBundlePaths.LguContracts;
        private const string PestControlTrapArtKitName = "PestControlTrapArtKit";
        private const string PestControlZapKitName = "PestControlZapKit";
        private const string BlacksiteSoldierName = "BlacksiteSoldier";
        private const string BlacksiteSoldierControllerName = "BlacksiteInsurgentRuntime";
        private const string BlacksiteCrateName = "BlacksiteCargoCrate";
        private const string PayloadCartName = "PayloadCart";
        private const string CultistRedName = "CultistRed";
        private const string CultistBlackName = "CultistBlack";
        private const string CultistWhiteName = "CultistWhite";
        // The sidecar prefab keeps the retired main-bundle name as its stable network hash key.
        private const string SeraphimPrefabName = "Ophaim_fullmesh";
        private const string SeraphimHolyEffectName = "HolyEffect";
        private const string SeraphimExecutionEffectName = "HolyEffect5";
        private const string SeraphimBloodEffectName = "BloodEffect3";
        private const string SeraphimBeamCueName = "SFX_SpellCast01Heal";
        private const string SeraphimExecutionImpactName = "SeraphimExecutionImpact";
        private const string BreachHardDriveVisualName = "BreachHardDrive";
        private const string SurveyBeaconVisualName = "SurveyBeacon";
        private const string BreachContainerDoorOpenClipName = "universfield-opening-metal-door-199581";
        private const string ContainmentLockdownDoorsName = "ContainmentLockdownDoors";
        private const string DefaultBreachContainerVisualName = "Shipping Container 20 Foot";
        private const string BreachSmallContainerVisualName = "Shipping Container 10 Foot";
        private const string BreachMediumContainerVisualName = "Shipping Container 20 Foot";
        private const string BreachLargeContainerVisualName = "Shipping Container 40 Foot";
        private static readonly HashSet<string> PreparedInteriorSupportPrefabs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<int> RegisteredBlacksiteNetworkPrefabs = new HashSet<int>();
        private static readonly HashSet<int> RegisteredInteriorSupportPrefabs = new HashSet<int>();
        private static GameObject _hiddenPrefabHolder;

        internal static AssetBundle Bundle { get; private set; }
        internal static GameObject WhistleblowerVisualPrefab { get; private set; }
        internal static GameObject PestControlTrapArtKitPrefab { get; private set; }

        /// <summary>The authored zap art. Null leaves the zap without arcs, flash or ash pile; the
        /// zap effects log that once on the first zap, and the host's kill and despawn run on time.</summary>
        internal static GameObject PestControlZapKitPrefab { get; private set; }
        internal static GameObject BlacksiteSoldierPrefab { get; private set; }
        internal static GameObject BlacksiteShipPrefab { get; private set; }
        private static AssetBundle _blacksiteShipBundle;
        private static volatile string _blacksiteShipBundleSha256;
        internal static string BlacksiteShipBundleSha256 => _blacksiteShipBundleSha256;
        private static AssetBundle _congregantBundle;
        internal static GameObject BlacksiteCratePrefab { get; private set; }
        internal static GameObject PayloadCartPrefab { get; private set; }
        internal static GameObject WasteDisposalIncineratorPrefab { get; private set; }
        internal static RuntimeAnimatorController BlacksiteSoldierController { get; private set; }
        internal static EnemyType BlacksiteSoldierEnemyType { get; private set; }
        internal static AudioClip[] BlacksiteGunshotSingleClips { get; private set; } = Array.Empty<AudioClip>();
        internal static AudioClip BlacksiteGunshotBurstClip { get; private set; }
        internal static AudioClip[] BlacksiteFootstepClips { get; private set; } = Array.Empty<AudioClip>();
        internal static AudioClip BlacksiteBatonEquipClip { get; private set; }
        internal static AudioClip BlacksiteBatonStowClip { get; private set; }
        internal static AudioClip[] BlacksiteGearFoleyClips { get; private set; } = Array.Empty<AudioClip>();
        internal static AudioClip[] BlacksiteHitReactionClips { get; private set; } = Array.Empty<AudioClip>();
        internal static AudioClip[] BlacksiteDeathReactionClips { get; private set; } = Array.Empty<AudioClip>();
        private static readonly Dictionary<BlacksiteVoiceEvent, AudioClip[]> BlacksiteVoiceClips =
            new Dictionary<BlacksiteVoiceEvent, AudioClip[]>();

        // blacksite-equipment.bundle, SHA-256 94be40e31b4f (the LZMA re-pack of Unity build a832e0017adf):
        // preserve the equipment copy's precedence for these voice stems only.
        private static readonly HashSet<string> BlacksiteEquipmentVoiceStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "unitisinbound",
            "unitismovingin",
            "readyweapons",
            "weaponsoffsafeprepforcontact",
            "weareinaninfestationzone",
            "chatter_alert1",
            "chatter_callcontacttarget1",
            "designatetargetas",
            "engaging",
            "executingfullresponse",
            "chatter_callcontactparasitics",
            "readyweaponshostilesinbound",
            "cover",
            "coverme",
            "fixsightlinesmovein",
            "callhotpoint",
            "chatter_affirmative",
            "chatter_affirmative2",
            "chatter_confirmsectornotsterile",
            "sectorisnotsecure",
            "overwatchconfirmhvtcontained",
            "heavyresistance",
            "overwatchrequestreinforcement",
            "overwatchrequestreserveactivation",
            "overwatchsectoroverrun",
            "isfinalteamunitbackup",
            "targetblackout",
            "chatter_affirmativewegothimnow",
            "sectorissecurenovison",
            "unitisclosing",
            "chatter_callhotpoint",
            "engagedincleanup",
            "Chatter_administer",
        };
        private static readonly HashSet<string> MissingBlacksiteAndShadowRaidAudioClips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static GameObject CultistRedPrefab { get; private set; }
        internal static GameObject CultistBlackPrefab { get; private set; }
        internal static GameObject CultistWhitePrefab { get; private set; }
        internal static RuntimeAnimatorController CultistRedController { get; private set; }
        internal static RuntimeAnimatorController CultistBlackController { get; private set; }
        internal static RuntimeAnimatorController CultistWhiteController { get; private set; }
        internal static EnemyType CultistRedEnemyType { get; private set; }
        internal static EnemyType CultistBlackEnemyType { get; private set; }
        internal static EnemyType CultistWhiteEnemyType { get; private set; }
        internal static AudioClip CultistDetectionSuspenseClip { get; private set; }
        internal static AudioClip[] CultistFootstepClips { get; private set; } = Array.Empty<AudioClip>();
        internal static bool CultistAssetsReady => CultistRedPrefab != null && CultistBlackPrefab != null && CultistWhitePrefab != null;
        internal static GameObject SeraphimPrefab { get; private set; }
        internal static RuntimeAnimatorController SeraphimController { get; private set; }
        internal static AudioClip SeraphimHolyChantClip { get; private set; }
        internal static AudioClip[] SeraphimVoiceClips { get; private set; } = Array.Empty<AudioClip>();
        internal static GameObject SeraphimHolyEffectPrefab { get; private set; }
        internal static GameObject SeraphimExecutionEffectPrefab { get; private set; }
        internal static GameObject SeraphimBloodEffectPrefab { get; private set; }
        internal static AudioClip SeraphimBeamCueClip { get; private set; }
        internal static AudioClip SeraphimExecutionImpactClip { get; private set; }
        internal static EnemyType SeraphimEnemyType { get; private set; }
        internal static bool SeraphimAssetsReady => SeraphimPrefab != null;
        internal static GameObject BreachHardDriveVisualPrefab { get; private set; }
        /// <summary>Authored Survey Beacon handheld. Null when the bundle lacks it; <c>SurveyBeaconItemRegistry</c> then logs one Error and the survey spawn delivers no beacon.</summary>
        internal static GameObject SurveyBeaconVisualPrefab { get; private set; }
        internal static Sprite SurveyBeaconIconSprite { get; private set; }
        internal static AudioClip BreachContainerDoorOpenClip { get; private set; }
        internal static GameObject BreachContainerVisualPrefab { get; private set; }
        internal static GameObject BreachSmallContainerVisualPrefab { get; private set; }
        internal static GameObject BreachMediumContainerVisualPrefab { get; private set; }
        internal static GameObject BreachLargeContainerVisualPrefab { get; private set; }
        internal static GameObject ContainmentLockdownDoorsPrefab { get; private set; }
        internal static Material ContainmentLockdownDoorsMaterial { get; private set; }

        // The cache header follows the loaded ship bytes without delaying asset startup.
        private static void HashBlacksiteShipBundle(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.SequentialScan))
                using (SHA256 sha256 = SHA256.Create())
                {
                    byte[] hash = sha256.ComputeHash(stream);
                    const string digits = "0123456789abcdef";
                    char[] hex = new char[hash.Length * 2];
                    for (int i = 0; i < hash.Length; i++)
                    {
                        hex[i * 2] = digits[hash[i] >> 4];
                        hex[i * 2 + 1] = digits[hash[i] & 15];
                    }
                    _blacksiteShipBundleSha256 = new string(hex);
                }
            }
            catch (Exception ex)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Ship bundle SHA-256 unavailable path={path}: {ex.Message}; the Blacksite landing placement cache stays off this session; check that blacksite-ship.bundle is readable.");
            }
        }

        internal static void Load()
        {
            if (Bundle != null)
                return;

            // The Whistleblower's only visual is the vanilla-rig sidecar, which needs
            // nothing from lgucontracts.bundle. A missing or invalid sidecar only leaves
            // WhistleblowerVisualPrefab null; the rest of Load() still runs.
            WhistleblowerVisualAssets.Load(Path.Combine(
                Path.GetDirectoryName(typeof(ContractAssetLoader).Assembly.Location),
                WhistleblowerVisualAssets.FileName));
            WhistleblowerVisualPrefab = WhistleblowerVisualAssets.Prefab;

            string path = FindBundlePath();
            if (string.IsNullOrWhiteSpace(path))
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] {BundleFileName} not found in any searched folder ({string.Join(", ", BundleCandidates().Select(candidate => Path.GetDirectoryName(candidate)))}); the contract assets it carries will not load.");
                return;
            }

            Bundle = AssetBundle.LoadFromFile(path);
            if (Bundle == null)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] AssetBundle.LoadFromFile returned null for {path}.");
                return;
            }

            PestControlTrapArtKitPrefab = LoadAssetByName<GameObject>(PestControlTrapArtKitName);
            if (PestControlTrapArtKitPrefab == null)
            {
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts.PestControl] PestControlTrapArtKit is missing from lgucontracts.bundle; " +
                    "the trap will use its primitive visual fallback.");
            }

            PestControlZapKitPrefab = LoadAssetByName<GameObject>(PestControlZapKitName);

            // Optional visual only. The network prefab and gameplay footprint are code-owned, so
            // a missing or renamed art prefab falls back procedurally without disabling the contract.
            WasteDisposalIncineratorPrefab = LoadAssetByName<GameObject>("WasteDisposalIncinerator")
                                                ?? LoadAssetByName<GameObject>("WasteDisposalIncineratorKit")
                                                ?? LoadAssetByName<GameObject>("Incinerator");
            BlacksiteSoldierPrefab = LoadBlacksiteSoldierPrefab();
            string shipBundleFolder = Path.GetDirectoryName(typeof(ContractAssetLoader).Assembly.Location);
            string shipBundlePath = Path.Combine(shipBundleFolder, "blacksite-ship.bundle");
            if (_blacksiteShipBundle == null && File.Exists(shipBundlePath))
            {
                _blacksiteShipBundle = AssetBundle.LoadFromFile(shipBundlePath);
                if (_blacksiteShipBundle != null) _ = Task.Run(() => HashBlacksiteShipBundle(shipBundlePath));
            }
            BlacksiteShipPrefab = _blacksiteShipBundle != null ? _blacksiteShipBundle.LoadAsset<GameObject>("BlacksiteShip") : null;
            if (!BlacksiteLandingGeometry.ConfigureShip(BlacksiteShipPrefab != null ? BlacksiteShipPrefab.transform : null, out var geometryError))
            {
                const string shipDisabled = ". Blacksite deployment is disabled until the matching bundle is installed.";
                if (BlacksiteShipPrefab != null)
                    ContractsBootstrap.Log?.LogError("[Blacksite] Ship asset/DLL geometry mismatch: " + geometryError + shipDisabled);
                else
                    ContractsBootstrap.Log?.LogError("[Blacksite] Ship bundle unavailable: "
                        + (_blacksiteShipBundle != null ? "asset 'BlacksiteShip' is missing from blacksite-ship.bundle in " + shipBundleFolder
                        : File.Exists(shipBundlePath) ? "blacksite-ship.bundle in " + shipBundleFolder + " failed to load (AssetBundle.LoadFromFile returned null)"
                        : "blacksite-ship.bundle was not found in " + shipBundleFolder) + shipDisabled);
                BlacksiteShipPrefab = null;
            }
            BlacksiteRuntimePrewarm.LoadHullAudio(BlacksiteShipPrefab);
            BlacksiteCratePrefab = LoadConfiguredBlacksiteCratePrefab();
            ShadowRaidSurfaceAssets.ApplyCrate(BlacksiteCratePrefab);
            // Payload Haul cart. Null when PayloadCart is not in lgucontracts.bundle;
            // PayloadContract.TrySpawnCart handles the null gracefully.
            PayloadCartPrefab = LoadAssetByName<GameObject>(PayloadCartName);
            PreparePayloadCartPrefab(PayloadCartPrefab);
            BlacksiteSoldierController = LoadAssetByName<RuntimeAnimatorController>(BlacksiteSoldierControllerName);
            LoadBlacksiteAudio();
            BlacksiteSoldierEnemyType = CreateBlacksiteSoldierEnemyType(BlacksiteSoldierPrefab);
            if (BlacksiteSoldierPrefab != null)
                PrepareBlacksitePrefab(BlacksiteSoldierPrefab, BlacksiteSoldierName, soldier: true, transport: false, crate: false);
            PrepareBlacksitePrefab(BlacksiteShipPrefab, "BlacksiteShip", soldier: false, transport: true, crate: false);
            PrepareBlacksitePrefab(BlacksiteCratePrefab, BlacksiteCratePrefab != null ? BlacksiteCratePrefab.name : BlacksiteCrateName, soldier: false, transport: false, crate: true);
            LoadCultistAssets();
            LoadSeraphimAssets();
            LoadShadowRaidAssets();
            LoadSurveyAssets();
            LoadContainmentLockdownDoorAssets();

            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Loaded contract assets from {path}.");
        }

        internal static GameObject GetCultistPrefab(CultistRole role)
        {
            switch (role)
            {
                case CultistRole.Red:
                    return CultistRedPrefab;
                case CultistRole.White:
                    return CultistWhitePrefab;
                default:
                    return CultistBlackPrefab;
            }
        }

        internal static GameObject GetPreparedInteriorSupportPrefab(string assetName)
        {
            if (string.IsNullOrWhiteSpace(assetName) || Bundle == null)
                return null;

            GameObject prefab = LoadAssetByName<GameObject>(assetName);
            if (prefab == null)
                return null;

            if (PreparedInteriorSupportPrefabs.Add(assetName))
                PrepareInteriorSupportPrefab(prefab, assetName);

            return prefab;
        }

        internal static GameObject GetBreachContainerVisualPrefab(string sizeName)
        {
            string normalized = string.IsNullOrWhiteSpace(sizeName)
                ? "medium"
                : sizeName.Trim().ToLowerInvariant();

            switch (normalized)
            {
                case "s":
                case "small":
                case "50":
                case "0.5":
                    return BreachSmallContainerVisualPrefab
                           ?? BreachMediumContainerVisualPrefab
                           ?? BreachContainerVisualPrefab;
                case "l":
                case "large":
                case "100":
                case "1":
                    return BreachLargeContainerVisualPrefab
                           ?? BreachMediumContainerVisualPrefab
                           ?? BreachContainerVisualPrefab;
                default:
                    return BreachMediumContainerVisualPrefab
                           ?? BreachContainerVisualPrefab
                           ?? BreachSmallContainerVisualPrefab;
            }
        }

        internal static bool PrepareRuntimeInteriorSupportPrefab(GameObject prefab, string assetName)
        {
            if (prefab == null || string.IsNullOrWhiteSpace(assetName))
                return false;

            if (PreparedInteriorSupportPrefabs.Add(assetName))
                return PrepareInteriorSupportPrefab(prefab, assetName);

            return IsInteriorSupportPrefabRegistered(prefab);
        }

        internal static bool IsInteriorSupportPrefabRegistered(GameObject prefab)
        {
            return prefab != null && RegisteredInteriorSupportPrefabs.Contains(prefab.GetInstanceID());
        }

        internal static AudioClip[] GetBlacksiteVoiceClips(BlacksiteVoiceEvent voiceEvent)
        {
            return BlacksiteVoiceClips.TryGetValue(voiceEvent, out AudioClip[] clips)
                ? clips
                : Array.Empty<AudioClip>();
        }

        private static string[] BundleCandidates()
            => ContractedBundlePaths.BundleCandidates(BundleFileName);

        private static string FindBundlePath()
        {
            return PluginAssets.FindFile(typeof(ContractsBootstrap).Assembly, BundleFileName, ContractedBundlePaths.PackageFolderNames, probePluginRoot: true);
        }

        /// <summary>Whether lgucontracts.bundle is in any searched folder; loads nothing.</summary>
        internal static bool BundleFileExists => FindBundlePath() != null;

        private static T LoadAssetByName<T>(string assetName) where T : UnityEngine.Object
        {
            return LoadAssetByName<T>(assetName, preferredPathFragment: null);
        }

        private static T LoadAssetByName<T>(string assetName, string preferredPathFragment) where T : UnityEngine.Object
        {
            if (Bundle == null)
                return null;

            string[] bundledNames = Bundle.GetAllAssetNames();
            if (!string.IsNullOrEmpty(preferredPathFragment))
            {
                string normalizedFragment = preferredPathFragment.Replace('\\', '/');
                foreach (string bundledName in bundledNames)
                {
                    string normalizedName = bundledName.Replace('\\', '/');
                    string fileName = Path.GetFileNameWithoutExtension(normalizedName);
                    if (!string.Equals(fileName, assetName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (normalizedName.IndexOf(normalizedFragment, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    T preferred = Bundle.LoadAsset<T>(bundledName);
                    if (preferred != null)
                        return preferred;
                }
            }

            if (string.IsNullOrEmpty(preferredPathFragment))
            {
                T direct = Bundle.LoadAsset<T>(assetName);
                if (direct != null)
                    return direct;
            }

            foreach (string bundledName in bundledNames)
            {
                string fileName = Path.GetFileNameWithoutExtension(bundledName);
                if (!string.Equals(fileName, assetName, StringComparison.OrdinalIgnoreCase))
                    continue;

                T asset = Bundle.LoadAsset<T>(bundledName);
                if (asset != null)
                    return asset;
            }

            return null;
        }

        private static GameObject LoadBlacksiteSoldierPrefab()
        {
            const string variantName = "BlacksiteSoldierVanilla";
            GameObject variant = LoadAssetByName<GameObject>(variantName);
            if (variant == null)
            {
                if (LogGate.Once("Contracted.Blacksite.soldierPrefabMissing", LogScope.Session))
                {
                    ContractsBootstrap.Log?.LogError(
                        $"[MoonContracts.Blacksite] Soldier prefab '{variantName}' is missing from {BundleFileName}; " +
                        "this install cannot host Blacksite Retrieval, and as a client it has no soldier network prefab for a host's squad; reinstall the matching Contracted package.");
                }
                return null;
            }

            // PrepareBlacksitePrefab still validates the authored rig and registers the
            // canonical BlacksiteSoldier network hash from BlacksiteSoldierName.
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Blacksite] Soldier visual selected: '{variant.name}'.");
            return variant;
        }

        private static GameObject LoadConfiguredBlacksiteCratePrefab()
        {
            string configuredName = ContractsBootstrap.ShadowRaidRewardPrefabName.Value;
            if (string.IsNullOrWhiteSpace(configuredName))
                configuredName = BlacksiteCrateName;

            GameObject prefab = null;
            if (!string.Equals(configuredName, BlacksiteCrateName, StringComparison.OrdinalIgnoreCase))
            {
                prefab = LoadAssetByName<GameObject>(configuredName);
                if (prefab == null)
                {
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Configured Blacksite reward/cache prefab '{configuredName}' was not found in {BundleFileName}; falling back to '{BlacksiteCrateName}'.");
                }
            }

            prefab = prefab ?? LoadAssetByName<GameObject>(BlacksiteCrateName);
            if (prefab != null)
            {
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Blacksite reward/cache prefab selected: '{prefab.name}'" +
                    $"{(!string.Equals(configuredName, prefab.name, StringComparison.OrdinalIgnoreCase) ? $" (requested '{configuredName}')" : string.Empty)}.");
            }

            return prefab;
        }

        private static void PrepareBlacksitePrefab(GameObject prefab, string name, bool soldier, bool transport, bool crate)
        {
            if (prefab == null)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] {name} prefab missing from {BundleFileName}; Blacksite Retrieval will skip that asset.");
                return;
            }

            var networkObject = prefab.GetComponent<NetworkObject>();
            if (networkObject == null)
                networkObject = prefab.AddComponent<NetworkObject>();
            AssignStableNetworkHash(networkObject, name);
            networkObject.SynchronizeTransform = true;

            if (soldier)
            {
                RemoveDuplicateEnemyTransformAuthority(prefab, "Blacksite Soldier");
                if (!BlacksiteSoldierRigBinding.TryBind(prefab, out BlacksiteSoldierRigBinding rig, out string rigFailure))
                {
                    ContractsBootstrap.Log?.LogError(
                        $"[MoonContracts.Blacksite] Soldier prefab rejected because its authored rig contract is invalid: {rigFailure}. " +
                        "No runtime fuzzy repair will be attempted.");
                    if (BlacksiteSoldierEnemyType != null)
                        BlacksiteSoldierEnemyType.enemyPrefab = null;
                    BlacksiteSoldierEnemyType = null;
                    BlacksiteSoldierPrefab = null;
                    return;
                }
                SetTagSafe(prefab, "Enemy");
                prefab.layer = ResolveLayer("Enemies", 19);

                var agent = prefab.GetComponent<NavMeshAgent>();
                if (agent == null)
                    agent = prefab.AddComponent<NavMeshAgent>();
                agent.speed = 3.6f;
                agent.angularSpeed = 540f;
                agent.acceleration = 18f;
                agent.stoppingDistance = 7.5f;
                agent.radius = 0.45f;
                agent.height = 2.65f;
                agent.autoBraking = true;
                agent.updateRotation = true;
                agent.obstacleAvoidanceType = ObstacleAvoidanceType.HighQualityObstacleAvoidance;
                agent.enabled = false;

                var ai = prefab.GetComponent<BlacksiteSoldierAI>();
                if (ai == null)
                    ai = prefab.AddComponent<BlacksiteSoldierAI>();
                ai.enemyType = BlacksiteSoldierEnemyType;
                ai.agent = agent;
                ai.creatureAnimator = rig.Animator;
                ai.creatureSFX = rig.WeaponSource;
                ai.creatureVoice = rig.VoiceSource;
                ai.enemyBehaviourStates = CreateBlacksiteBehaviourStates();

                foreach (Animator animator in prefab.GetComponentsInChildren<Animator>(true))
                {
                    if (animator != null && animator.runtimeAnimatorController == null && BlacksiteSoldierController != null)
                        animator.runtimeAnimatorController = BlacksiteSoldierController;
                }

                EnsureSoldierCombatBindings(ai, rig);
                EnsureSoldierHitDetection(ai, rig);
                EnsureSoldierBodyCollision(ai);
            }
            else if (prefab.GetComponent<NetworkTransform>() == null)
            {
                prefab.AddComponent<NetworkTransform>();
            }

            if (transport)
            {
                if (prefab.GetComponent<BlacksiteShipController>() == null)
                    prefab.AddComponent<BlacksiteShipController>();
                if (prefab.GetComponent<BlacksiteRetrievalMissionController>() == null)
                    prefab.AddComponent<BlacksiteRetrievalMissionController>();
            }

            if (crate && prefab.GetComponent<ShadowRaidCargoCrate>() == null)
                prefab.AddComponent<ShadowRaidCargoCrate>();

            int prefabId = prefab.GetInstanceID();
            if (!RegisteredBlacksiteNetworkPrefabs.Add(prefabId))
                return;

            try
            {
                LethalLib.Modules.NetworkPrefabs.RegisterNetworkPrefab(prefab);
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Registered Blacksite network prefab '{name}'.");
            }
            catch (Exception e)
            {
                RegisteredBlacksiteNetworkPrefabs.Remove(prefabId);
                LogPrefabRegistrationFailed("Blacksite", name, e);
            }
        }

        private static void RemoveDuplicateEnemyTransformAuthority(GameObject prefab, string label)
        {
            NetworkTransform[] transforms = prefab.GetComponentsInChildren<NetworkTransform>(true);
            if (transforms == null || transforms.Length == 0)
                return;

            foreach (NetworkTransform networkTransform in transforms)
            {
                if (networkTransform != null)
                    UnityEngine.Object.DestroyImmediate(networkTransform, allowDestroyingAssets: true);
            }

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Removed {transforms.Length} NetworkTransform component(s) from {label}; EnemyAI owns steady-state transform replication.");
        }

        private static bool PrepareInteriorSupportPrefab(GameObject prefab, string assetName)
        {
            if (prefab == null)
                return false;

            var networkObject = prefab.GetComponent<NetworkObject>();
            if (networkObject == null)
                networkObject = prefab.AddComponent<NetworkObject>();
            AssignStableNetworkHash(networkObject, "InteriorSupport", assetName);
            networkObject.SynchronizeTransform = true;

            if (prefab.GetComponent<NetworkTransform>() == null)
                prefab.AddComponent<NetworkTransform>();

            try
            {
                LethalLib.Modules.NetworkPrefabs.RegisterNetworkPrefab(prefab);
                RegisteredInteriorSupportPrefabs.Add(prefab.GetInstanceID());
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Registered interior support network prefab '{assetName}'.");
                return true;
            }
            catch (Exception e)
            {
                LogPrefabRegistrationFailed("interior support", assetName, e);
                return false;
            }
        }

        /// <summary>
        /// Payload Haul cart. The bundled asset is visual-only (mesh + materials + HandleGrab/MagnetPoint
        /// children), so every runtime component is attached to the PREFAB here, at plugin init on host and
        /// client alike, and the prefab is registered with LethalLib. Adding the NetworkObject to a spawned
        /// instance instead would leave GlobalObjectIdHash at 0: clients would receive a CreateObjectMessage they could
        /// not resolve and the cart would exist on the host only.
        /// </summary>
        private static void PreparePayloadCartPrefab(GameObject prefab)
        {
            if (prefab == null)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Payload] {PayloadCartName} prefab missing from {BundleFileName}; the Payload Haul contract will skip the cart spawn.");
                return;
            }

            if (prefab.GetComponent<PayloadCartController>() == null)
                prefab.AddComponent<PayloadCartController>();

            if (prefab.GetComponent<PayloadCartVisualJuice>() == null)
                prefab.AddComponent<PayloadCartVisualJuice>();

            if (prefab.GetComponent<PayloadCartAudio>() == null)
                prefab.AddComponent<PayloadCartAudio>();

            if (prefab.GetComponent<BoxCollider>() == null)
                AddPayloadCartBoundsCollider(prefab);

            EnsureScanNode(prefab, "PAYLOAD CART", "sealed cargo", new Vector3(0f, 0.95f, 0f), 0.42f, Y4NGZCompany.Experience.Scan.ScanNodeRole.Objective, nodeType: Y4NGZCompany.Experience.Scan.ScanNodePolicy.PointOfInterest);

            var networkObject = prefab.GetComponent<NetworkObject>();
            if (networkObject == null)
                networkObject = prefab.AddComponent<NetworkObject>();
            AssignStableNetworkHash(networkObject, "Payload", PayloadCartName);
            networkObject.SynchronizeTransform = true;

            if (prefab.GetComponent<NetworkTransform>() == null)
                prefab.AddComponent<NetworkTransform>();

            try
            {
                LethalLib.Modules.NetworkPrefabs.RegisterNetworkPrefab(prefab);
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Registered payload cart network prefab '{PayloadCartName}'.");
            }
            catch (Exception e)
            {
                LogPrefabRegistrationFailed("payload cart", PayloadCartName, e);
            }
        }

        /// <summary>
        /// Root collider for the payload cart, encapsulating the authored child renderers in root-local space
        /// (orientation-agnostic vs. the FBX import axes). Driven off the shared meshes rather than
        /// <see cref="Renderer.bounds"/> because this runs on the prefab asset, which is never in a scene.
        /// TODO: constrain to the cage body (~0.74 W x 1.30 L x 1.20 H), excluding the handle overhang.
        /// </summary>
        private static void AddPayloadCartBoundsCollider(GameObject prefab)
        {
            Renderer[] renderers = prefab.GetComponentsInChildren<Renderer>(includeInactive: true);
            Matrix4x4 worldToRoot = prefab.transform.worldToLocalMatrix;
            bool initialized = false;
            Bounds local = new Bounds(Vector3.zero, Vector3.zero);
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null || !TryResolveRendererMeshBounds(renderer, out Bounds meshBounds))
                    continue;

                Matrix4x4 rendererToRoot = worldToRoot * renderer.transform.localToWorldMatrix;
                Vector3 min = meshBounds.min;
                Vector3 max = meshBounds.max;
                Vector3[] corners =
                {
                    new Vector3(min.x, min.y, min.z),
                    new Vector3(min.x, min.y, max.z),
                    new Vector3(min.x, max.y, min.z),
                    new Vector3(min.x, max.y, max.z),
                    new Vector3(max.x, min.y, min.z),
                    new Vector3(max.x, min.y, max.z),
                    new Vector3(max.x, max.y, min.z),
                    new Vector3(max.x, max.y, max.z),
                };

                foreach (Vector3 corner in corners)
                {
                    Vector3 rootPoint = rendererToRoot.MultiplyPoint3x4(corner);
                    if (!initialized)
                    {
                        local = new Bounds(rootPoint, Vector3.zero);
                        initialized = true;
                    }
                    else
                    {
                        local.Encapsulate(rootPoint);
                    }
                }
            }

            BoxCollider box = prefab.AddComponent<BoxCollider>();
            if (!initialized)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Payload] {PayloadCartName} prefab exposed no readable mesh bounds; the cart collider keeps the BoxCollider default extents.");
                return;
            }

            box.center = local.center;
            box.size = local.size;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload] {PayloadCartName} prefab collider fitted: center={box.center}, size={box.size}.");
        }

        private static bool TryResolveRendererMeshBounds(Renderer renderer, out Bounds bounds)
        {
            bounds = default;
            if (renderer is SkinnedMeshRenderer skinned)
            {
                if (skinned.sharedMesh == null)
                    return false;
                bounds = skinned.sharedMesh.bounds;
                return true;
            }

            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null)
                return false;

            bounds = filter.sharedMesh.bounds;
            return true;
        }

        private static EnemyType CreateBlacksiteSoldierEnemyType(GameObject prefab)
        {
            if (prefab == null)
                return null;

            var enemyType = ScriptableObject.CreateInstance<EnemyType>();
            enemyType.enemyName = "Blacksite Soldier";
            enemyType.enemyPrefab = prefab;
            enemyType.PowerLevel = 0f;
            enemyType.MaxCount = 10;
            enemyType.canDie = true;
            enemyType.canBeStunned = true;
            enemyType.canBeDestroyed = false;
            enemyType.destroyOnDeath = false;
            enemyType.stunTimeMultiplier = 0.75f;
            enemyType.doorSpeedMultiplier = 1.25f;
            enemyType.stunGameDifficultyMultiplier = 1f;
            enemyType.pushPlayerForce = 0f;
            enemyType.pushPlayerDistance = 0f;
            enemyType.disableAnimatorWhenFar = false;
            enemyType.isOutsideEnemy = true;
            enemyType.isDaytimeEnemy = false;
            enemyType.probabilityCurve = AnimationCurve.Constant(0f, 1f, 1f);
            enemyType.numberSpawnedFalloff = AnimationCurve.Linear(0f, 1f, 1f, 0f);
            enemyType.useNumberSpawnedFalloff = false;
            return enemyType;
        }

        private static void LoadCultistAssets()
        {
            // y4ngz-congregants.bundle is the only cultist visual. Without it the prefabs stay
            // null and TryStartCultEscalation skips The Congregation on CultistAssetsReady.
            LoadCongregantVisualBundle();

            CultistRedEnemyType = CreateCultistEnemyType(CultistRedPrefab, "Red Cultist", 8);
            CultistBlackEnemyType = CreateCultistEnemyType(CultistBlackPrefab, "Black Cultist", 8);
            CultistWhiteEnemyType = CreateCultistEnemyType(CultistWhitePrefab, "White Cultist", 3);
            LoadCultistAudio();

            PrepareCultistPrefab(CultistRedPrefab, CultistRedName, CultistRedEnemyType, CultistRedController, CultistRole.Red);
            PrepareCultistPrefab(CultistBlackPrefab, CultistBlackName, CultistBlackEnemyType, CultistBlackController, CultistRole.Black);
            PrepareCultistPrefab(CultistWhitePrefab, CultistWhiteName, CultistWhiteEnemyType, CultistWhiteController, CultistRole.White);

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Cultist assets loaded: red={(CultistRedPrefab != null)}, black={(CultistBlackPrefab != null)}, white={(CultistWhitePrefab != null)}.");
        }

        // Sidecar clip contract: every clip is `<Role>Congregant_<Clip>_v<Revision>`. The revision is
        // read from the clip names because a RuntimeAnimatorController exposes no parameter defaults
        // (VisualRevision) without a live Animator.
        private const int MinimumCongregantVisualRevision = 12;
        private static readonly string[] RequiredCongregantClips =
        {
            "Idle", "Walk", "Run", "PrayEnter", "PrayLoop", "PrayExit",
            "Hit", "Death", "Flee", "KnifeInward", "KnifeOutward", "DrumSwing"
        };

        private static void LoadCongregantVisualBundle()
        {
            string path = Path.Combine(Path.GetDirectoryName(typeof(ContractAssetLoader).Assembly.Location) ?? string.Empty, "y4ngz-congregants.bundle");
            if (!File.Exists(path))
            {
                ContractsBootstrap.Log?.LogError("[MoonContracts.Cult] y4ngz-congregants.bundle not found at " + path + "; The Congregation is unavailable without its cultists.");
                return;
            }
            AssetBundle candidate = null;
            try
            {
                candidate = AssetBundle.LoadFromFile(path);
                if (candidate == null) throw new InvalidDataException("Bundle could not be loaded");
                var roles = new[] { "red", "black", "white" };
                var prefabs = roles.Select(role => candidate.LoadAsset<GameObject>("cultist" + role + ".prefab")).ToArray();
                var controllers = roles.Select(role => candidate.LoadAsset<RuntimeAnimatorController>("cultist" + role + ".controller")).ToArray();
                for (int i = 0; i < roles.Length; i++)
                {
                    if (prefabs[i] == null || prefabs[i].GetComponentInChildren<Animator>(true) == null)
                        throw new InvalidDataException("cultist" + roles[i] + ".prefab is missing or has no Animator");
                    if (controllers[i] == null)
                        throw new InvalidDataException("cultist" + roles[i] + ".controller is missing");
                    if (!HasCompleteCongregantClips(controllers[i], out string problem))
                        throw new InvalidDataException("cultist" + roles[i] + ".controller " + problem);
                }
                CultistRedPrefab = prefabs[0]; CultistBlackPrefab = prefabs[1]; CultistWhitePrefab = prefabs[2];
                CultistRedController = controllers[0]; CultistBlackController = controllers[1]; CultistWhiteController = controllers[2];
                _congregantBundle = candidate;
                ContractsBootstrap.Log?.LogInfo("[MoonContracts.Cult] Loaded complete congregant visuals and animations for all three roles.");
            }
            catch (Exception e)
            {
                if (candidate != null) candidate.Unload(true);
                ContractsBootstrap.Log?.LogError("[MoonContracts.Cult] y4ngz-congregants.bundle rejected (" + e.Message + "); The Congregation is unavailable without its cultists.");
            }
        }

        /// <summary>True when the controller carries all twelve contract clips at VisualRevision
        /// <see cref="MinimumCongregantVisualRevision"/> or later; otherwise
        /// <paramref name="problem"/> names the missing and outdated clips.</summary>
        private static bool HasCompleteCongregantClips(RuntimeAnimatorController controller, out string problem)
        {
            var revisions = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (AnimationClip clip in controller.animationClips)
            {
                if (clip == null || !TryParseCongregantClipName(clip.name, out string motion, out int revision))
                    continue;
                revisions[motion] = revisions.TryGetValue(motion, out int seen) ? Math.Min(seen, revision) : revision;
            }

            string[] missing = RequiredCongregantClips.Where(name => !revisions.ContainsKey(name)).ToArray();
            string[] outdated = RequiredCongregantClips
                .Where(name => revisions.TryGetValue(name, out int revision) && revision < MinimumCongregantVisualRevision)
                .Select(name => name + " v" + revisions[name])
                .ToArray();
            if (missing.Length == 0 && outdated.Length == 0)
            {
                problem = null;
                return true;
            }

            var parts = new List<string>(2);
            if (missing.Length > 0) parts.Add("lacks clips " + string.Join(", ", missing));
            if (outdated.Length > 0) parts.Add("has clips below VisualRevision " + MinimumCongregantVisualRevision + ": " + string.Join(", ", outdated));
            problem = string.Join("; ", parts);
            return false;
        }

        private static bool TryParseCongregantClipName(string name, out string motion, out int revision)
        {
            const string Marker = "Congregant_";
            motion = null;
            revision = 0;
            int start = name.IndexOf(Marker, StringComparison.Ordinal);
            int suffix = name.LastIndexOf("_v", StringComparison.Ordinal);
            if (start < 0 || suffix <= start + Marker.Length
                || !int.TryParse(name.Substring(suffix + 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out revision))
                return false;
            start += Marker.Length;
            motion = name.Substring(start, suffix - start);
            return true;
        }

        private static void LoadSeraphimAssets()
        {
            // y4ngz-seraphim.bundle is the only Seraphim visual. Without it SeraphimPrefab stays
            // null and the finale completes without the summon on SeraphimAssetsReady.
            LoadSeraphimVisualBundle();
            SeraphimHolyEffectPrefab = LoadAssetByName<GameObject>(SeraphimHolyEffectName);
            SeraphimExecutionEffectPrefab = LoadAssetByName<GameObject>(SeraphimExecutionEffectName);
            SeraphimBloodEffectPrefab = LoadAssetByName<GameObject>(SeraphimBloodEffectName);
            SeraphimHolyChantClip = LoadContractAudioClip("Seraphim_HolyChant");
            SeraphimBeamCueClip = LoadContractAudioClip(SeraphimBeamCueName);
            SeraphimExecutionImpactClip = LoadContractAudioClip(SeraphimExecutionImpactName)
                                          ?? LoadContractAudioClip("universfield-fast-body-fall-impact-352725");
            SeraphimVoiceClips = LoadContractAudioClips(
                "Seraphim_Voice1",
                "Seraphim_Voice2",
                "Seraphim_Voice3",
                "Seraphim_Voice4",
                "Seraphim_Voice5",
                "SeraphimVoice5",
                "Seraphim_Voice6",
                "Seraphim_Voice7",
                "Seraphim_Voice8",
                "Seraphim_Voice9",
                "Seraphim_Voice10",
                "Seraphim_Voice11");

            SeraphimEnemyType = CreateSeraphimEnemyType(SeraphimPrefab);
            PrepareSeraphimPrefab(SeraphimPrefab);
            PrewarmSeraphimPrefab(SeraphimPrefab);
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Seraphim enemy assets loaded: prefab={(SeraphimPrefab != null)}, enemyType={(SeraphimEnemyType != null)}, controller={(SeraphimController != null)}, " +
                $"chant={(SeraphimHolyChantClip != null)}, voices={SeraphimVoiceClips.Length}, holyEffect={(SeraphimHolyEffectPrefab != null)}, executionEffect={(SeraphimExecutionEffectPrefab != null)}, " +
                $"bloodEffect={(SeraphimBloodEffectPrefab != null)}, beamCue={(SeraphimBeamCueClip != null)}, executionImpact={(SeraphimExecutionImpactClip != null)}.");
        }

        /// <summary>
        /// Loads the containment lockdown sliding doors. A missing prefab leaves one Error at
        /// start-up and Core's LockdownGates builds no gates.
        /// </summary>
        private static void LoadContainmentLockdownDoorAssets()
        {
            ContainmentLockdownDoorsPrefab = LoadAssetByName<GameObject>(ContainmentLockdownDoorsName);
            ContainmentLockdownDoorsMaterial = LoadAssetByName<Material>(ContainmentLockdownDoorsName);

            if (ContainmentLockdownDoorsPrefab == null)
            {
                ReportLockdownDoorsMissing();
                return;
            }

            int halfCount = ContainmentLockdownDoorsPrefab.transform.childCount;
            int rendererCount = ContainmentLockdownDoorsPrefab.GetComponentsInChildren<Renderer>(true)?.Length ?? 0;

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] ContainmentLockdownDoors visual loaded: prefab='{ContainmentLockdownDoorsPrefab.name}', " +
                $"halves={halfCount}, renderers={rendererCount}, " +
                $"material={(ContainmentLockdownDoorsMaterial != null ? ContainmentLockdownDoorsMaterial.name : "none")}.");
        }

        /// <summary>
        /// One Error per session when the lockdown doors prefab is absent. The loader reports it at
        /// start-up; Core's LockdownGates reports it at the first gate when the bundle never loaded, because its
        /// prefab request reaches Contracted's prefab delegate, which calls this.
        /// </summary>
        internal static void ReportLockdownDoorsMissing()
        {
            if (!LogGate.Once("Contracted.Containment.DoorsPrefabMissing", LogScope.Session))
                return;

            ContractsBootstrap.Log?.LogError(
                "[MoonContracts] ContainmentLockdownDoors prefab is not in lgucontracts.bundle; " +
                "containment lockdown spawns no gates; reinstall Contracted so lgucontracts.bundle matches the DLL.");
        }

        private static void LoadSurveyAssets()
        {
            SurveyBeaconVisualPrefab = LoadAssetByName<GameObject>(SurveyBeaconVisualName, preferredPathFragment: "Contracts/Survey")
                                       ?? LoadAssetByName<GameObject>(SurveyBeaconVisualName);
            // Hotbar icon; a bundle without it keeps the vanilla blank icon.
            SurveyBeaconIconSprite = LoadAssetByName<Sprite>("SurveyBeacon_Icon", preferredPathFragment: "Contracts/Survey")
                                     ?? LoadAssetByName<Sprite>("SurveyBeacon_Icon");
        }

        private static void LoadShadowRaidAssets()
        {
            BreachHardDriveVisualPrefab = LoadAssetByName<GameObject>(BreachHardDriveVisualName);
            BreachContainerDoorOpenClip = LoadContractAudioClipOrWarn(BreachContainerDoorOpenClipName);
            string containerName = ContractsBootstrap.ShadowRaidContainerPrefabName.Value;
            if (string.IsNullOrWhiteSpace(containerName))
                containerName = DefaultBreachContainerVisualName;
            BreachSmallContainerVisualPrefab = LoadAssetByName<GameObject>(BreachSmallContainerVisualName);
            BreachMediumContainerVisualPrefab = LoadAssetByName<GameObject>(BreachMediumContainerVisualName)
                                                ?? BreachSmallContainerVisualPrefab;
            BreachLargeContainerVisualPrefab = LoadAssetByName<GameObject>(BreachLargeContainerVisualName)
                                               ?? BreachMediumContainerVisualPrefab
                                               ?? BreachSmallContainerVisualPrefab;
            BreachContainerVisualPrefab = LoadAssetByName<GameObject>(containerName)
                                          ?? BreachMediumContainerVisualPrefab
                                          ?? LoadAssetByName<GameObject>(DefaultBreachContainerVisualName)
                                          ?? BreachSmallContainerVisualPrefab;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.ShadowRaid] Shadow Raid assets loaded: hardDrive={(BreachHardDriveVisualPrefab != null ? BreachHardDriveVisualPrefab.name : "none")}, " +
                $"containerDefault={(BreachContainerVisualPrefab != null ? BreachContainerVisualPrefab.name : "none")}, " +
                $"small={(BreachSmallContainerVisualPrefab != null ? BreachSmallContainerVisualPrefab.name : "none")}, " +
                $"medium={(BreachMediumContainerVisualPrefab != null ? BreachMediumContainerVisualPrefab.name : "none")}, " +
                $"large={(BreachLargeContainerVisualPrefab != null ? BreachLargeContainerVisualPrefab.name : "none")}, " +
                $"doorOpenClip={(BreachContainerDoorOpenClip != null ? BreachContainerDoorOpenClip.name : "none")}.");
        }

        private static void PrepareSeraphimPrefab(GameObject prefab)
        {
            // Null only when y4ngz-seraphim.bundle failed; LoadSeraphimVisualBundle logged the error.
            if (prefab == null)
                return;

            var networkObject = prefab.GetComponent<NetworkObject>();
            if (networkObject == null)
                networkObject = prefab.AddComponent<NetworkObject>();
            AssignStableNetworkHash(networkObject, "CultSeraphim", SeraphimPrefabName);
            networkObject.SynchronizeTransform = true;

            // EnemyAI's serverPosition/SmoothDamp owns steady-state replication and every peer drives
            // the rise itself; a NetworkTransform on top would write every client's transform as well.
            RemoveDuplicateEnemyTransformAuthority(prefab, "Seraphim");

            SetTagSafe(prefab, "Enemy");
            prefab.layer = ResolveLayer("Enemies", 19);

            var agent = prefab.GetComponent<NavMeshAgent>();
            if (agent == null)
                agent = prefab.AddComponent<NavMeshAgent>();
            agent.speed = 7.25f;
            agent.angularSpeed = 180f;
            agent.acceleration = 24f;
            agent.stoppingDistance = Mathf.Clamp(ContractsBootstrap.CultSeraphimAttackRange.Value * 0.45f, 8f, 26f);
            agent.radius = 1.6f;
            agent.height = 5.5f;
            agent.baseOffset = SeraphimEnemyAI.ResolveHoverHeight();
            agent.autoBraking = true;
            agent.updateRotation = false;
            agent.obstacleAvoidanceType = ObstacleAvoidanceType.HighQualityObstacleAvoidance;
            agent.enabled = false;

            var ai = prefab.GetComponent<SeraphimEnemyAI>();
            if (ai == null)
                ai = prefab.AddComponent<SeraphimEnemyAI>();
            ai.enemyType = SeraphimEnemyType;
            ai.agent = agent;
            ai.creatureAnimator = prefab.GetComponentInChildren<Animator>(true);
            ai.creatureSFX = EnsureAudioSource(prefab, "SeraphimEnemySFX", 0.88f, 16f, 150f);
            ai.creatureVoice = EnsureAudioSource(prefab, "SeraphimEnemyVoice", 0.92f, 18f, 170f);
            ai.enemyBehaviourStates = CreateSeraphimBehaviourStates();

            foreach (Animator animator in prefab.GetComponentsInChildren<Animator>(true))
            {
                if (animator == null)
                    continue;
                animator.applyRootMotion = false;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }

            EnsureSeraphimHitDetection(prefab, ai);
            EnsureScanNode(prefab, "?#$0%[]", "SIGNAL CORRUPT", new Vector3(0f, 0.75f, 0f), 5.5f, Y4NGZCompany.Experience.Scan.ScanNodeRole.GiantEnemy, nodeType: Y4NGZCompany.Experience.Scan.ScanNodePolicy.Danger);

            try
            {
                LethalLib.Modules.NetworkPrefabs.RegisterNetworkPrefab(prefab);
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Registered seraphim enemy network prefab '{SeraphimPrefabName}'.");
            }
            catch (Exception e)
            {
                LogPrefabRegistrationFailed("seraphim", SeraphimPrefabName, e);
            }
        }

        private static EnemyType CreateSeraphimEnemyType(GameObject prefab)
        {
            if (prefab == null)
                return null;

            var enemyType = ScriptableObject.CreateInstance<EnemyType>();
            enemyType.enemyName = "The Congregation Ophanim";
            enemyType.enemyPrefab = prefab;
            enemyType.PowerLevel = 0f;
            enemyType.MaxCount = 1;
            enemyType.canDie = true;
            enemyType.canBeStunned = true;
            enemyType.canBeDestroyed = false;
            enemyType.destroyOnDeath = false;
            enemyType.stunTimeMultiplier = 0.45f;
            enemyType.doorSpeedMultiplier = 1f;
            enemyType.stunGameDifficultyMultiplier = 1f;
            enemyType.pushPlayerForce = 0f;
            enemyType.pushPlayerDistance = 0f;
            enemyType.disableAnimatorWhenFar = false;
            enemyType.isOutsideEnemy = true;
            enemyType.isDaytimeEnemy = false;
            enemyType.probabilityCurve = AnimationCurve.Constant(0f, 1f, 1f);
            enemyType.numberSpawnedFalloff = AnimationCurve.Linear(0f, 1f, 1f, 0f);
            enemyType.useNumberSpawnedFalloff = false;
            return enemyType;
        }

        private static EnemyBehaviourState[] CreateSeraphimBehaviourStates()
        {
            return new[]
            {
                new EnemyBehaviourState { name = "Rising", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Chasing", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Attacking", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Dead", IsAnimTrigger = false, parameterString = string.Empty },
            };
        }

        private static void EnsureSeraphimHitDetection(GameObject prefab, SeraphimEnemyAI ai)
        {
            if (prefab == null || ai == null)
                return;

            var rootCollider = prefab.GetComponent<CapsuleCollider>();
            if (rootCollider == null)
                rootCollider = prefab.AddComponent<CapsuleCollider>();
            rootCollider.enabled = true;
            rootCollider.isTrigger = true;
            rootCollider.center = Vector3.zero;
            rootCollider.radius = 0.42f;
            rootCollider.height = 0.62f;
            WireEnemyCollision(prefab, ai);

            Transform collision = prefab.transform.Find("SeraphimEnemyHitProxy");
            if (collision == null)
            {
                var obj = new GameObject("SeraphimEnemyHitProxy");
                collision = obj.transform;
                collision.SetParent(prefab.transform, false);
                collision.localPosition = Vector3.zero;
            }

            collision.gameObject.layer = ResolveLayer("Enemies", 19);
            SetTagSafe(collision.gameObject, "Enemy");

            var collider = collision.GetComponent<SphereCollider>();
            if (collider == null)
                collider = collision.gameObject.AddComponent<SphereCollider>();
            collider.enabled = true;
            collider.isTrigger = true;
            collider.center = Vector3.zero;
            collider.radius = 0.48f;

            var rb = collision.GetComponent<Rigidbody>();
            if (rb == null)
                rb = collision.gameObject.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            WireEnemyCollision(collision.gameObject, ai);
        }

        private static void LoadCultistAudio()
        {
            CultistDetectionSuspenseClip = LoadContractAudioClip("CultDetectionSuspense");
            CultistFootstepClips = LoadContractAudioClips(
                "Footstep Concrete Running 1_01",
                "Footstep Concrete Running 1_02",
                "Footstep Concrete Running 1_03",
                "Footstep Concrete Running 1_04",
                "Footstep Concrete Running 1_05");

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Cultist audio loaded: suspense={(CultistDetectionSuspenseClip != null)}, footsteps={CultistFootstepClips.Length}.");
        }

        private static void PrepareCultistPrefab(GameObject prefab, string name, EnemyType enemyType, RuntimeAnimatorController controller, CultistRole role)
        {
            // Null only when y4ngz-congregants.bundle failed; LoadCongregantVisualBundle logged the error.
            if (prefab == null)
                return;

            var networkObject = prefab.GetComponent<NetworkObject>();
            if (networkObject == null)
                networkObject = prefab.AddComponent<NetworkObject>();
            AssignStableNetworkHash(networkObject, "Cultist." + name);
            networkObject.SynchronizeTransform = true;

            // EnemyAI's serverPosition/SmoothDamp is the cultists' only transform path; a
            // NetworkTransform on top would also write every client's transform.
            RemoveDuplicateEnemyTransformAuthority(prefab, name);

            SetTagSafe(prefab, "Enemy");
            prefab.layer = ResolveLayer("Enemies", 19);

            var agent = prefab.GetComponent<NavMeshAgent>();
            if (agent == null)
                agent = prefab.AddComponent<NavMeshAgent>();
            agent.speed = 1.65f;
            agent.angularSpeed = 720f;
            agent.acceleration = 12f;
            agent.stoppingDistance = 0.8f;
            agent.radius = 0.42f;
            agent.height = 2.70f;
            agent.baseOffset = 0f;
            agent.autoBraking = true;
            agent.updateRotation = true;
            agent.obstacleAvoidanceType = ObstacleAvoidanceType.MedQualityObstacleAvoidance;
            agent.enabled = false;

            var ai = prefab.GetComponent<CongregantAI>();
            if (ai == null)
                ai = prefab.AddComponent<CongregantAI>();
            ai.enemyType = enemyType;
            ai.agent = agent;
            ai.creatureAnimator = prefab.GetComponentInChildren<Animator>(true);
            ai.creatureSFX = EnsureAudioSource(prefab, name + "SFX", 0f, 3f, 35f);
            MuteAudioSource(ai.creatureSFX);
            ai.creatureVoice = ai.creatureSFX;
            ai.enemyBehaviourStates = CreateCultistBehaviourStates();

            foreach (Animator animator in prefab.GetComponentsInChildren<Animator>(true))
            {
                if (animator == null)
                    continue;
                if (animator.runtimeAnimatorController == null && controller != null)
                    animator.runtimeAnimatorController = controller;
                animator.applyRootMotion = false;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }

            CongregantCollision.Ensure(ai);
            EnsureScanNode(
                prefab,
                role == CultistRole.White ? "Cult Leader" : "Cultist",
                "The Congregation",
                new Vector3(0f, 1.38f, 0f),
                1.03f,
                Y4NGZCompany.Experience.Scan.ScanNodeRole.Enemy,
                nodeType: Y4NGZCompany.Experience.Scan.ScanNodePolicy.Danger);

            try
            {
                LethalLib.Modules.NetworkPrefabs.RegisterNetworkPrefab(prefab);
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Registered cultist network prefab '{name}' ({role}).");
            }
            catch (Exception e)
            {
                LogPrefabRegistrationFailed("cultist", name, e);
            }
        }

        private static EnemyType CreateCultistEnemyType(GameObject prefab, string enemyName, int maxCount)
        {
            if (prefab == null)
                return null;

            var enemyType = ScriptableObject.CreateInstance<EnemyType>();
            enemyType.enemyName = enemyName;
            enemyType.enemyPrefab = prefab;
            enemyType.PowerLevel = 0f;
            enemyType.MaxCount = maxCount;
            enemyType.canDie = true;
            enemyType.canBeStunned = true;
            enemyType.canBeDestroyed = false;
            enemyType.destroyOnDeath = false;
            enemyType.stunTimeMultiplier = 0.85f;
            enemyType.doorSpeedMultiplier = 1f;
            enemyType.stunGameDifficultyMultiplier = 1f;
            enemyType.pushPlayerForce = 0f;
            enemyType.pushPlayerDistance = 0f;
            enemyType.disableAnimatorWhenFar = false;
            enemyType.isOutsideEnemy = true;
            enemyType.isDaytimeEnemy = false;
            enemyType.probabilityCurve = AnimationCurve.Constant(0f, 1f, 1f);
            enemyType.numberSpawnedFalloff = AnimationCurve.Linear(0f, 1f, 1f, 0f);
            enemyType.useNumberSpawnedFalloff = false;
            return enemyType;
        }

        private static EnemyBehaviourState[] CreateCultistBehaviourStates()
        {
            return new[]
            {
                new EnemyBehaviourState { name = "Traveling", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Ritual", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Stare", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Aggro", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Dead", IsAnimTrigger = false, parameterString = "Dead", boolValue = true },
            };
        }

        private static EnemyBehaviourState[] CreateBlacksiteBehaviourStates()
        {
            return new[]
            {
                new EnemyBehaviourState { name = "Deploying", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Moving", IsAnimTrigger = false, parameterString = string.Empty },
                new EnemyBehaviourState { name = "Contact", IsAnimTrigger = true, parameterString = "Fire" },
                new EnemyBehaviourState { name = "Dead", IsAnimTrigger = false, parameterString = "Dead", boolValue = true },
            };
        }

        private static void LoadBlacksiteAudio()
        {
            BlacksiteGunshotSingleClips = LoadContractAudioClipsOrWarn("gunshot01", "gunshot02");
            BlacksiteGunshotBurstClip = LoadContractAudioClipOrWarn("gunshot_3_round_burst");
            // A15-F10: prewarm normalized rifle shot copies at load time instead of stalling on the first gunshot frame.
            for (int i = 0; i < BlacksiteGunshotSingleClips.Length; i++)
                BlacksiteAudioPolicy.NormalizedShot(BlacksiteGunshotSingleClips[i]);
            BlacksiteAudioPolicy.NormalizedShot(BlacksiteGunshotBurstClip);
            BlacksiteFootstepClips = LoadEmbeddedBlacksiteFootsteps();
            if (BlacksiteFootstepClips.Length == 0)
                BlacksiteFootstepClips = LoadContractAudioClipsOrWarn("BootsLinoleum_01", "BootsLinoleum_02", "BootsLinoleum_03", "BootsLinoleum_04", "BootsLinoleum_05", "footstep_01", "footstep_02");
            BlacksiteBatonEquipClip = LoadEmbeddedWav("item_equip_ufx_3.wav");
            BlacksiteBatonStowClip = LoadEmbeddedWav("item_equip_ufx_2.wav");
            BlacksiteGearFoleyClips = LoadContractAudioClipsOrWarn("Gear_01", "Gear_02", "Gear_03", "Gear_04", "Gear_05");
            BlacksiteHitReactionClips = LoadContractAudioClipsOrWarn("Hit_01", "Hit_02", "Hit_03");
            BlacksiteDeathReactionClips = LoadContractAudioClipsOrWarn(
                "Death_01", "Death_02", "Death_03", "Death_04", "Death_05", "Death_06", "Death_07");

            BlacksiteVoiceClips.Clear();
            BlacksiteVoiceClips[BlacksiteVoiceEvent.InitialEntry] = LoadBlacksiteVoiceClips(
                "unitisinbound",
                "unitismovingin",
                "containmentproceeding",
                "readyweapons",
                "weaponsoffsafeprepforcontact",
                "weareinaninfestationzone");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.PlayerContact] = LoadBlacksiteVoiceClips(
                "chatter_alert1",
                "chatter_callcontacttarget1",
                "designatetargetas",
                "engaging",
                "executingfullresponse",
                "takehimdown");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.MonsterContact] = LoadBlacksiteVoiceClips(
                "chatter_callcontactparasitics",
                "readyweaponshostilesinbound",
                "visualonexogens",
                "outbreak");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.TacticalAction] = LoadBlacksiteVoiceClips(
                "cover",
                "coverme",
                "fixsightlinesmovein",
                "callhotpoint",
                "chatter_affirmative",
                "chatter_affirmative2",
                "combine-move-in");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.DriveMissing] = LoadBlacksiteVoiceClips(
                "chatter_confirmsectornotsterile",
                "sectorisnotsecure");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.DriveAcquired] = LoadBlacksiteVoiceClips(
                "overwatchconfirmhvtcontained",
                "containmentproceeding",
                "contained");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.CasualtyEscalation] = LoadBlacksiteVoiceClips(
                "heavyresistance",
                "overwatchrequestreinforcement",
                "overwatchrequestreserveactivation",
                "overwatchsectoroverrun",
                "isfinalteamunitbackup");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.KillClear] = LoadBlacksiteVoiceClips(
                "targetblackout",
                "chatter_affirmativewegothimnow",
                "sectorissecurenovison",
                "onedown",
                "combine-one-down-1",
                "targetsterlized");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.BackupRequested] = LoadBlacksiteVoiceClips("overwatchrequestreinforcement", "overwatchrequestreserveactivation", "isfinalteamunitbackup");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.BackupAcknowledged] = LoadBlacksiteVoiceClips("unitismovingin", "executingfullresponse", "unitisclosing", "closing");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.Searching] = LoadBlacksiteVoiceClips("sectorisnotsecure", "chatter_confirmsectornotsterile", "unitisclosing", "fixsightlinesmovein", "lostcontact", "hasnegativemovement", "combine-negative-movement");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.Reacquired] = LoadBlacksiteVoiceClips("chatter_callcontacttarget1", "engaging", "chatter_callhotpoint", "designatetargetas", "targetcompromisedmovein");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.CargoDeposited] = LoadBlacksiteVoiceClips("overwatchconfirmhvtcontained", "containmentproceeding", "engagedincleanup", "delivered");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.Pickup] = LoadBlacksiteVoiceClips("unitisinbound", "unitismovingin", "containmentproceeding", "reportpositions");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.Patrol] = LoadBlacksiteVoiceClips("engagedincleanup", "unitisclosing", "Chatter_administer", "readyweapons", "sectorissecurenovison", "weareinaninfestationzone", "weaponsoffsafeprepforcontact", "containmentproceeding", "antiseptic", "combine-stay-alert", "stayalertreportsightlines");
            // The chatter moments and the two response pools. A stem the bundle does not
            // carry is skipped by LoadBlacksiteVoiceClips, so a pool stays short rather than failing.
            // bouncer, Aggro_01, Kill_01, Chatter_01 and Chatter_02 wait for Lawson to identify them.
            BlacksiteVoiceClips[BlacksiteVoiceEvent.ObjectiveSighted] = LoadBlacksiteVoiceClips("priority1objective", "designatetargetas", "callhotpoint");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.WitnessSighted] = LoadBlacksiteVoiceClips("prioritytwoescapee", "targetcompromisedmovein");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.WitnessTaken] = LoadBlacksiteVoiceClips("contained", "overwatchconfirmhvtcontained", "chatter_affirmativewegothimnow");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.ObjectiveTaken] = LoadBlacksiteVoiceClips("containmentproceeding", "contained", "engagedincleanup");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.ObjectiveLost] = LoadBlacksiteVoiceClips("lostcontact", "sectorisnotsecure", "chatter_confirmsectornotsterile");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.MemberBoarded] = LoadBlacksiteVoiceClips("unitisinbound", "closing", "closing2");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.ShipDeparting] = LoadBlacksiteVoiceClips("thatsitwrapitup", "unitismovingin");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.AcknowledgeOrder] = LoadBlacksiteVoiceClips("copy", "copythat", "chatter_affirmative", "chatter_affirmative2");
            BlacksiteVoiceClips[BlacksiteVoiceEvent.AcknowledgeContact] = LoadBlacksiteVoiceClips("closing", "closing2", "covering", "engaging", "combine-move-in");

            int contextualVoiceCount = BlacksiteVoiceClips.Values
                .SelectMany(clips => clips)
                .Where(clip => clip != null)
                .Select(clip => clip.name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Blacksite audio loaded: singles={BlacksiteGunshotSingleClips.Length}, " +
                $"burst={(BlacksiteGunshotBurstClip != null)}, " +
                $"steps={BlacksiteFootstepClips.Length}, equip={(BlacksiteBatonEquipClip != null)}, " +
                $"stow={(BlacksiteBatonStowClip != null)}, gear={BlacksiteGearFoleyClips.Length}, " +
                $"hit={BlacksiteHitReactionClips.Length}, death={BlacksiteDeathReactionClips.Length}, voices={contextualVoiceCount}.");
        }

        private static AudioClip[] LoadEmbeddedBlacksiteFootsteps()
        {
            string[] names =
            {
                "BootsLinoleum_01.wav",
                "BootsLinoleum_02.wav",
                "BootsLinoleum_03.wav",
                "BootsLinoleum_04.wav",
                "BootsLinoleum_05.wav"
            };

            var clips = new List<AudioClip>();
            foreach (string name in names)
            {
                AudioClip clip = LoadEmbeddedWav(name);
                if (clip != null)
                    clips.Add(clip);
            }

            if (clips.Count > 0)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Loaded {clips.Count}/{names.Length} embedded Blacksite footstep clips.");

            return clips.ToArray();
        }

        private static AudioClip LoadEmbeddedWav(string fileName)
        {
            try
            {
                Assembly assembly = typeof(ContractAssetLoader).Assembly;
                string resourceName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(name => name.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(resourceName))
                    return null;

                using (Stream stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                        return null;

                    return ContractAudioLoader.DecodePcmWav(stream, Path.GetFileNameWithoutExtension(fileName));
                }
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Failed loading embedded Blacksite clip '{fileName}': {e.Message}");
                return null;
            }
        }

        private static AudioClip[] LoadBlacksiteVoiceClips(params string[] names)
        {
            return LoadDistinctAudioClips(LoadBlacksiteVoiceClip, names);
        }

        private static AudioClip[] LoadContractAudioClipsOrWarn(params string[] names)
        {
            return LoadDistinctAudioClips(LoadContractAudioClipOrWarn, names);
        }

        /// <summary>lgucontracts.bundle only. Cult and Seraphim clips never live in the Blacksite
        /// equipment bundle, whose lookup warns once for every name it lacks.</summary>
        private static AudioClip[] LoadContractAudioClips(params string[] names)
        {
            return LoadDistinctAudioClips(LoadContractAudioClip, names);
        }

        private static AudioClip[] LoadDistinctAudioClips(Func<string, AudioClip> load, string[] names)
        {
            AudioClip[] clips = names
                .Select(load)
                .Where(clip => clip != null)
                .GroupBy(clip => clip.name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToArray();
            return clips ?? Array.Empty<AudioClip>();
        }

        private static AudioClip LoadBlacksiteVoiceClip(string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName))
                return null;

            if (BlacksiteEquipmentVoiceStems.Contains(shortName))
            {
                AudioClip clip = BlacksiteEquipmentAssets.Load<AudioClip>(shortName, warnOnMiss: false);
                if (clip != null)
                    return clip;
            }

            return LoadContractAudioClipOrWarn(shortName);
        }

        private static AudioClip LoadContractAudioClipOrWarn(string shortName)
        {
            AudioClip clip = LoadContractAudioClip(shortName);
            if (clip == null && !string.IsNullOrWhiteSpace(shortName) && MissingBlacksiteAndShadowRaidAudioClips.Add(shortName))
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts] no AudioClip named '{shortName}' in {BundleFileName} " +
                    $"({BlacksiteEquipmentAssets.FileName} does not ship it either); every use of it is silently skipped until a bundle is rebuilt.");
            return clip;
        }

        private static AudioClip LoadContractAudioClip(string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName))
                return null;

            return LoadAssetByName<AudioClip>(shortName)
                ?? LoadAssetByName<AudioClip>(shortName + ".wav")
                ?? LoadAssetByName<AudioClip>(shortName + ".ogg")
                ?? LoadAssetByName<AudioClip>(shortName + ".mp3");
        }

        private static AudioSource EnsureAudioSource(GameObject prefab, string childName, float volume, float minDistance, float maxDistance)
        {
            Transform child = FindChildRecursive(prefab.transform, childName);
            GameObject audioObject;
            if (child == null)
            {
                audioObject = new GameObject(childName);
                audioObject.transform.SetParent(prefab.transform, false);
                audioObject.transform.localPosition = new Vector3(0f, 1.8f, 0f);
            }
            else
            {
                audioObject = child.gameObject;
            }

            var audio = audioObject.GetComponent<AudioSource>();
            if (audio == null)
                audio = audioObject.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;
            audio.rolloffMode = AudioRolloffMode.Linear;
            audio.volume = volume;
            audio.minDistance = minDistance;
            audio.maxDistance = maxDistance;
            audio.priority = 76;
            return audio;
        }

        private static void MuteAudioSource(AudioSource audio)
        {
            if (audio == null)
                return;

            audio.playOnAwake = false;
            audio.Stop();
            audio.clip = null;
            audio.volume = 0f;
            audio.mute = true;
        }

        private static void EnsureScanNode(GameObject prefab, string headerText, string subText, Vector3 localPosition, float radius, Y4NGZCompany.Experience.Scan.ScanNodeRole role, int nodeType)
        {
            if (prefab == null)
                return;

            Transform scan = FindChildRecursive(prefab.transform, "ScanNode")
                             ?? FindChildRecursive(prefab.transform, "SeraphimScanNode")
                             ?? FindChildRecursive(prefab.transform, "CultistScanNode")
                             ?? FindChildRecursive(prefab.transform, prefab.name + "ScanNode");
            if (scan == null)
            {
                var obj = new GameObject("ScanNode");
                scan = obj.transform;
                scan.SetParent(prefab.transform, false);
            }

            scan.name = "ScanNode";
            scan.localPosition = localPosition;
            scan.localRotation = Quaternion.identity;
            scan.localScale = Vector3.one;
            SetTagSafe(scan.gameObject, "DoNotSet");

            SphereCollider collider = scan.GetComponent<SphereCollider>();
            if (collider == null)
                collider = scan.gameObject.AddComponent<SphereCollider>();
            collider.enabled = true;
            collider.isTrigger = true;
            collider.center = Vector3.zero;
            collider.radius = Mathf.Max(0.15f, radius);

            BoxCollider box = scan.GetComponent<BoxCollider>();
            if (box != null)
                box.enabled = false;

            ScanNodeProperties scanNode = scan.GetComponent<ScanNodeProperties>();
            if (scanNode == null)
                scanNode = scan.gameObject.AddComponent<ScanNodeProperties>();
            Y4NGZCompany.Experience.Scan.ScanNodePolicy.Apply(scanNode, role, nodeType, headerText, subText);
            scanNode.scrapValue = 0;
        }

        private static bool TryResolveNavMeshPlacement(Vector3 origin, float sampleDistance, out Vector3 resolved)
        {
            float baseRadius = Mathf.Max(0.5f, sampleDistance);
            float[] radii = { baseRadius, baseRadius * 2f, baseRadius * 4f };
            for (int i = 0; i < radii.Length; i++)
            {
                if (NavMesh.SamplePosition(origin, out NavMeshHit hit, radii[i], NavMesh.AllAreas))
                {
                    resolved = hit.position;
                    return true;
                }
            }

            RoundManager round = RoundManager.Instance;
            if (round != null)
            {
                Vector3 projected = round.GetNavMeshPosition(origin, round.navHit, radii[radii.Length - 1]);
                if (NavMesh.SamplePosition(projected, out NavMeshHit projectedHit, baseRadius, NavMesh.AllAreas))
                {
                    resolved = projectedHit.position;
                    return true;
                }
            }

            resolved = origin;
            return false;
        }

        internal static bool TryActivateAgentOnNavMesh(GameObject root, float sampleDistance)
        {
            if (root == null)
                return FailNavMeshActivation(null, default, sampleDistance, "noRoot", "there is no object to place");

            Vector3 spawnAt = root.transform.position;
            var agent = root.GetComponent<NavMeshAgent>() ?? root.GetComponentInChildren<NavMeshAgent>(true);
            if (agent == null)
                return FailNavMeshActivation(root, spawnAt, sampleDistance, "noAgent", "the prefab has no NavMeshAgent");

            // Unity logs "Failed to create agent because it is not close enough to the NavMesh" from
            // NavMeshAgent.OnEnable, so the position has to be resolved *before* the agent is enabled.
            // A single SamplePosition at the requested radius is not always enough on procedural
            // interiors, so widen the search and fall back to RoundManager's own projection before
            // giving up; if nothing resolves, leave the agent disabled rather than enabling it
            // off-mesh (an off-mesh agent then errors on every CalculatePath/SetDestination).
            if (!TryResolveNavMeshPlacement(spawnAt, sampleDistance, out Vector3 targetPosition))
                return FailNavMeshActivation(root, spawnAt, sampleDistance, "noNavMesh", "no NavMesh position was found within the widened sample distance");

            root.transform.position = targetPosition;

            try
            {
                agent.enabled = true;
                if (agent.isOnNavMesh)
                    return true;

                if (agent.Warp(targetPosition))
                    return true;

                agent.enabled = false;
                return FailNavMeshActivation(root, spawnAt, sampleDistance, "warpRefused", "NavMeshAgent.Warp refused the resolved position " + targetPosition.ToString("0.0"));
            }
            catch (Exception ex)
            {
                try
                {
                    agent.enabled = false;
                }
                catch
                {
                    // Best-effort rollback of an agent the failure above may have destroyed.
                }

                return FailNavMeshActivation(root, spawnAt, sampleDistance, "warpThrew", "enabling or warping the agent threw " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static bool FailNavMeshActivation(GameObject root, Vector3 spawnAt, float sampleDistance, string reasonKey, string reason)
        {
            string name = root != null ? root.name.Replace("(Clone)", string.Empty).Trim() : "<null>";
            if (LogGate.Once("Contracted.NavMesh.activate." + name + "." + reasonKey))
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.NavMesh] Could not activate a NavMesh agent on '{name}' at {(root != null ? spawnAt.ToString("0.0") : "an unknown position")} " +
                    $"(sample distance {sampleDistance:0.0}): {reason}; the enemy spawned without a working NavMesh agent and will not path; " +
                    "check the moon's NavMesh near the spawn point.");
            }

            return false;
        }

        private static void EnsureSoldierHitDetection(BlacksiteSoldierAI ai, BlacksiteSoldierRigBinding rig)
        {
            if (ai == null || rig == null || !rig.IsValid || rig.HitCapsule == null)
                return;

            GameObject collision = rig.HitCapsule.gameObject;
            collision.layer = ResolveLayer("Enemies", 19);
            SetTagSafe(collision, "Enemy");
            CapsuleCollider collider = rig.HitCapsule;
            collider.enabled = true;
            collider.isTrigger = true;

            var rb = collision.GetComponent<Rigidbody>();
            if (rb == null)
                rb = collision.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            WireEnemyCollision(collision, ai);

            foreach (EnemyAICollisionDetect detect in ai.GetComponentsInChildren<EnemyAICollisionDetect>(true))
            {
                if (detect == null)
                    continue;
                detect.mainScript = ai;
                detect.canCollideWithEnemies = true;
                detect.onlyCollideWhenGrounded = false;
            }
        }

        // Body presence, created on the prefab so every peer has it. Separate from the
        // trigger hit capsule above: no EnemyAICollisionDetect, no tag, no rigidbody.
        private static void EnsureSoldierBodyCollision(BlacksiteSoldierAI ai)
        {
            if (ai == null)
                return;

            CapsuleCollider body = EnemyBodyCollision.Ensure(ai.gameObject, BlacksiteBodyCollision.ObjectName,
                BlacksiteBodyCollision.Radius, BlacksiteBodyCollision.Height, BlacksiteBodyCollision.CenterY, kinematic: false);
            BlacksiteBodyCollision.AttachMarker(body);
            if (body == null)
            {
                ContractsBootstrap.Log?.LogError("[MoonContracts.Blacksite] Soldier body capsule could not be created; players will walk through soldiers.");
                return;
            }

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Blacksite] Soldier body capsule ready: layer={body.gameObject.layer}, " +
                $"radius={body.radius:0.00}, height={body.height:0.00}, centerY={body.center.y:0.00}, trigger={body.isTrigger}.");
        }

        private static void EnsureSoldierCombatBindings(BlacksiteSoldierAI ai, BlacksiteSoldierRigBinding rig)
        {
            if (ai == null || rig == null || !rig.IsValid)
                return;

            ai.ApplyRigBinding(rig);

            Animator animator = rig.Animator;
            var forwarder = animator.GetComponent<BlacksiteAnimationEventForwarder>();
            if (forwarder == null)
                forwarder = animator.gameObject.AddComponent<BlacksiteAnimationEventForwarder>();
            forwarder.Init(ai);
        }

        private static void WireEnemyCollision(GameObject host, EnemyAI ai)
        {
            if (host == null || ai == null)
                return;

            var detect = host.GetComponent<EnemyAICollisionDetect>();
            if (detect == null)
                detect = host.AddComponent<EnemyAICollisionDetect>();
            detect.mainScript = ai;
            detect.onlyCollideWhenGrounded = false;
        }

        private static Transform FindChildRecursive(Transform root, string childName)
        {
            if (root == null || string.IsNullOrWhiteSpace(childName))
                return null;
            if (string.Equals(root.name, childName, StringComparison.OrdinalIgnoreCase))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildRecursive(root.GetChild(i), childName);
                if (found != null)
                    return found;
            }
            return null;
        }

        internal static int ResolveLayer(string name, int fallback)
        {
            int layer = LayerMask.NameToLayer(name);
            return layer >= 0 ? layer : fallback;
        }

        internal static void SetTagSafe(GameObject obj, string tag)
        {
            if (obj == null)
                return;

            try
            {
                obj.tag = tag;
            }
            catch (Exception e)
            {
                if (LogGate.Once("Contracted.Assets.tagMissing." + tag, LogScope.Session))
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts] Could not set tag '{tag}' on '{obj.name}': {e.GetType().Name}: {e.Message}; " +
                        "the object keeps its tag, so enemy hits or scans on it may not register; check that this game version defines the tag.");
                }
            }
        }

        private static void AssignStableNetworkHash(NetworkObject networkObject, string hashKey)
        {
            AssignStableNetworkHash(networkObject, "Blacksite", hashKey);
        }

        /// <summary>
        /// Root for a runtime-built network prefab. NGO instantiates network prefab clones without ever
        /// activating them, so a template whose root is <c>SetActive(false)</c> replicates as an invisible,
        /// never-updating object on every client with no error. The root therefore keeps
        /// <c>activeSelf == true</c> and is parked under a persistent inactive holder instead, reproducing the
        /// <c>activeSelf=True / activeInHierarchy=False</c> state a bundled prefab asset has: no Awake on the
        /// template, active clones on every peer.
        /// </summary>
        internal static GameObject CreateHiddenPrefabRoot(string name)
        {
            var root = new GameObject(name);
            ParkHiddenPrefabRoot(root);
            return root;
        }

        /// <summary>
        /// Deferred form of <see cref="CreateHiddenPrefabRoot"/>, for templates that must be assembled while
        /// active (renderer bounds only resolve on an active hierarchy) and hidden afterwards.
        /// </summary>
        internal static void ParkHiddenPrefabRoot(GameObject root)
        {
            if (root == null)
                return;

            root.transform.SetParent(GetHiddenPrefabHolder().transform, worldPositionStays: false);
            root.SetActive(true);
        }

        private static GameObject GetHiddenPrefabHolder()
        {
            if (_hiddenPrefabHolder == null)
            {
                _hiddenPrefabHolder = new GameObject("MoonContracts_NetworkPrefab_RuntimeHolder");
                _hiddenPrefabHolder.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_hiddenPrefabHolder);
                _hiddenPrefabHolder.hideFlags = HideFlags.HideAndDontSave;
            }

            return _hiddenPrefabHolder;
        }

        /// <summary>One line per runtime-built network prefab, so a client log alone proves the registration.</summary>
        internal static void LogRegisteredPrefab(string logTag, GameObject prefab, bool registered)
        {
            if (prefab == null)
            {
                ContractsBootstrap.Log?.LogWarning($"{logTag} NETWORK_PREFAB_INIT name=<null> activeSelf=n/a hash=0 registered=no");
                return;
            }

            ContractsBootstrap.Log?.LogInfo(
                $"{logTag} NETWORK_PREFAB_INIT name={prefab.name} activeSelf={prefab.activeSelf} " +
                $"hash={ReadStableNetworkHash(prefab.GetComponent<NetworkObject>())} registered={(registered ? "yes" : "no")}");
        }

        private static void LogPrefabRegistrationFailed(string kind, string name, Exception e)
        {
            if (LogGate.Once("Contracted.Assets.prefabRegister." + kind + "." + name, LogScope.Session))
            {
                ContractsBootstrap.Log?.LogError(
                    $"[MoonContracts] Registering the {kind} network prefab '{name}' failed: {e.Message}; it will not spawn over the network; check the LethalLib install.");
            }
        }

        internal static uint ReadStableNetworkHash(NetworkObject networkObject)
        {
            if (networkObject == null)
                return 0u;

            try
            {
                Type type = typeof(NetworkObject);
                PropertyInfo prop = type.GetProperty("GlobalObjectIdHash", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (prop != null && prop.CanRead)
                    return (uint)prop.GetValue(networkObject);

                FieldInfo field = type.GetField("GlobalObjectIdHash", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? type.GetField("<GlobalObjectIdHash>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                return field != null ? (uint)field.GetValue(networkObject) : 0u;
            }
            catch
            {
                return 0u;
            }
        }

        internal static void AssignStableNetworkHash(NetworkObject networkObject, string scope, string hashKey)
        {
            if (networkObject == null)
                return;

            try
            {
                uint hash = ContractNetworkHash.Compute(scope, hashKey);

                Type type = typeof(NetworkObject);
                PropertyInfo prop = type.GetProperty("GlobalObjectIdHash", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (prop != null && prop.CanWrite)
                {
                    prop.SetValue(networkObject, hash);
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts] {scope} NetworkObject hash set for {hashKey}: {hash}.");
                    return;
                }

                FieldInfo field = type.GetField("GlobalObjectIdHash", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? type.GetField("<GlobalObjectIdHash>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                if (field != null)
                {
                    field.SetValue(networkObject, hash);
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts] {scope} NetworkObject hash set for {hashKey}: {hash}.");
                    return;
                }

                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Could not locate NetworkObject.GlobalObjectIdHash for {scope} prefab '{hashKey}'.");
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogError($"[MoonContracts] Failed assigning {scope} NetworkObject hash for {hashKey}: {e}");
            }
        }
    }
}
