using System.Collections;
using System.IO;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Facility.Lockdown;

namespace Y4NGZCompany.Contracts.ContainmentBreach
{
    internal sealed class ContainmentBreachDirector : MonoBehaviour
    {
        private const string SlamClipFileName = "freesound_community-metallic-door-shut-98740.mp3";
        private static ContainmentBreachDirector _instance;
        private static AudioClip _slamClip;
        private bool _loadingStarted;

        // Published LethalCCTV 1.3.2 binds these five by name through reflection; they forward to Core's gates.
        internal static bool LockdownActive => LockdownGates.Active;
        internal static void PrepareLockdownGates() => LockdownGates.Prepare();
        internal static void BeginLockdown() => LockdownGates.Begin();
        internal static void PlayLockdownSlam() => LockdownGates.PlaySlam();
        internal static void EndLockdown() => LockdownGates.End();

        // Older Core releases expose Begin only. Resolve the quiet restoration once.
        internal static readonly System.Action ResumeLockdown =
            typeof(LockdownGates).GetMethod("ResumeLockdown", System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Static)?.CreateDelegate(typeof(System.Action)) as System.Action
            ?? LockdownGates.Begin;

        internal static void EnsureInstance()
        {
            if (_instance != null)
                return;

            var go = new GameObject("LGU_ContainmentBreachDirector");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<ContainmentBreachDirector>();
        }

        /// <summary>
        /// Contracted's gate assets for <see cref="LockdownGates.UseAssets"/>: the lockdown doors and
        /// their material from lgucontracts.bundle, the containment slam and the Contracted log.
        /// </summary>
        internal static LockdownGateAssets CreateGateAssets()
        {
            return new LockdownGateAssets(
                priority: 1,
                logTag: "MoonContracts",
                bundleName: "lgucontracts.bundle",
                log: () => ContractsBootstrap.Log,
                prefab: () =>
                {
                    GameObject prefab = ContractAssetLoader.ContainmentLockdownDoorsPrefab;
                    if (prefab == null)
                        ContractAssetLoader.ReportLockdownDoorsMissing();
                    return prefab;
                },
                fallbackDoorMaterial: () => ContractAssetLoader.ContainmentLockdownDoorsMaterial,
                slamClip: () =>
                {
                    EnsureInstance();
                    _instance.StartLoadingClips();
                    return _slamClip;
                });
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            StartLoadingClips();
        }

        private void StartLoadingClips()
        {
            if (_loadingStarted)
                return;

            _loadingStarted = true;
            StartCoroutine(LoadClips());
        }

        private IEnumerator LoadClips()
        {
            string folder = ContractAudioLoader.ResolveContractAudioFolder("Containment Breach", SlamClipFileName);
            if (string.IsNullOrWhiteSpace(folder))
                yield break;
            string slamPath = Path.Combine(folder, SlamClipFileName);
            if (File.Exists(slamPath))
            {
                yield return ContractAudioLoader.LoadClipCoroutine(
                    slamPath,
                    clip => _slamClip = clip,
                    err => ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Failed loading containment slam '{slamPath}': {err}"),
                    overrideType: AudioType.MPEG);
            }
            else
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Missing containment slam file: {slamPath}");
            }
        }

        // One short vanilla warning per edge, never a queued speech coroutine.
        internal static void Warn()
        {
            var hud = HUDManager.Instance;
            if (hud == null || hud.UIAudio == null || hud.warningSFX == null || hud.warningSFX.Length == 0)
                return;
            var player = StartOfRound.Instance?.localPlayerController;
            if (player != null && player.isInsideFactory && !player.isPlayerDead && hud.warningSFX[0] != null)
                hud.UIAudio.PlayOneShot(hud.warningSFX[0], 0.35f);
        }

        internal static void AnnounceVent(Vector3 position)
        {
            var clips = StartOfRound.Instance?.shutDoorMetal;
            if (clips == null || clips.Length == 0 || clips[0] == null) return;
            var cue = new GameObject("Containment vent");
            Destroy(cue, clips[0].length + 0.25f);
            cue.transform.position = position;
            var source = cue.AddComponent<AudioSource>();
            ContractSpatialAudio.ApplyFacilityCarryProfile(source, 45f);
            source.PlayOneShot(clips[0], 0.65f);
        }
    }
}
