using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using UnityEngine;
using UnityEngine.Networking;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Contracts.Whistleblower
{
    // Loads the Whistleblower combat foley (.ogg pools deployed under
    // ContractAudio/Whistleblower) once per game session, and finds the vanilla stun
    // grenade whose pin and bang he plays.
    internal static class WhistleblowerSoundLibrary
    {
        private static readonly string[] SwingMissFiles =
        {
            "universal_swing_miss_light_ufx_1.ogg",
            "universal_swing_miss_light_ufx_2.ogg",
        };

        private static readonly string[] BluntHitFiles =
        {
            "blunt_hit_body_ufx_1.ogg",
            "blunt_hit_body_ufx_2.ogg",
            "blunt_hit_body_ufx_3.ogg",
            "blunt_hit_body_ufx_4.ogg",
        };

        // #982: the punch landing on a player. It plays at the victim, not at him, so it
        // is its own pool rather than a reuse of the blunt-hit foley he takes himself.
        private static readonly string[] PunchImpactFiles =
        {
            "impact_body_ufx_2.ogg",
        };

        private static readonly string[] FootstepFiles =
        {
            "footstep_concrete_ufx_1.ogg",
            "footstep_concrete_ufx_2.ogg",
            "footstep_concrete_ufx_3.ogg",
            "footstep_concrete_ufx_4.ogg",
        };

        private static readonly List<AudioClip> SwingMiss = new List<AudioClip>();
        private static readonly List<AudioClip> BluntHits = new List<AudioClip>();
        private static readonly List<AudioClip> PunchImpacts = new List<AudioClip>();
        private static readonly List<AudioClip> Footsteps = new List<AudioClip>();
        private static bool _loadStarted;
        private static StunGrenadeItem _stunGrenade;

        /// <summary>
        /// Starts the one-time load. #984: called from plugin bootstrap against the plugin's
        /// own persistent host (ContractsBootstrap.Initialize), because loading eleven .ogg
        /// files over UnityWebRequest from WhistleblowerEnemyAI.Start left the first seconds
        /// after he spawned silent — the first swing and the first hit had no clip yet. The
        /// Start call stays as the fallback for a pool that never warmed.
        /// </summary>
        internal static void EnsureLoaded(MonoBehaviour host)
        {
            if (_loadStarted || host == null)
                return;

            _loadStarted = true;
            host.StartCoroutine(LoadAll());
        }

        internal static AudioClip RandomSwingMiss() => RandomFrom(SwingMiss);

        internal static AudioClip RandomFootstep() => RandomFrom(Footsteps);

        /// <summary>#982: the body impact for a landed punch, played at the victim on every client.</summary>
        internal static AudioClip RandomPunchImpact() => RandomFrom(PunchImpacts);

        internal static AudioClip DeterministicBluntHit(int seed)
        {
            if (BluntHits.Count == 0)
                return null;
            return BluntHits[Mathf.Abs(seed) % BluntHits.Count];
        }

        /// <summary>
        /// The vanilla stun grenade prefab in the item catalog. A find is kept for the session, and
        /// each clip it lacks is warned about once; a miss is asked again on the next call and warned
        /// about once per session.
        /// </summary>
        internal static StunGrenadeItem VanillaStunGrenade()
        {
            if (_stunGrenade != null)
                return _stunGrenade;

            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allItemsList == null || round.allItemsList.itemsList == null)
                return null;

            foreach (Item item in round.allItemsList.itemsList)
            {
                // The Easter egg is a StunGrenadeItem too: no pin, and a damaging blast.
                StunGrenadeItem grenade = item != null && item.spawnPrefab != null
                    ? item.spawnPrefab.GetComponent<StunGrenadeItem>()
                    : null;
                if (grenade != null && !grenade.dontRequirePullingPin && !grenade.spawnDamagingShockwave)
                {
                    if (grenade.pullPinSFX == null && LogGate.Once("Contracted.Whistleblower.pullPinMissing", LogScope.Session))
                        ContractsBootstrap.Log?.LogWarning(
                            "[MoonContracts] Whistleblower: the vanilla stun grenade has no pullPinSFX; his wind-up plays no pin.");
                    if (grenade.explodeSFX == null && LogGate.Once("Contracted.Whistleblower.explodeMissing", LogScope.Session))
                        ContractsBootstrap.Log?.LogWarning(
                            "[MoonContracts] Whistleblower: the vanilla stun grenade has no explodeSFX; his grenade plays no bang.");
                    return _stunGrenade = grenade;
                }
            }

            if (LogGate.Once("Contracted.Whistleblower.stunGrenadeMissing", LogScope.Session))
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts] Whistleblower: no vanilla stun grenade in the item catalog; his grenade plays no pin or bang.");
            return null;
        }

        private static AudioClip RandomFrom(List<AudioClip> pool)
        {
            if (pool.Count == 0)
                return null;
            return pool[UnityEngine.Random.Range(0, pool.Count)];
        }

        private static IEnumerator LoadAll()
        {
            string directory = ResolveAudioDirectory();
            if (directory == null)
            {
                // #984: the preload now runs at plugin init, long before a round exists, so a
                // directory that cannot be resolved there must not permanently disable the
                // foley. Release the latch and let the in-round Start call try again.
                _loadStarted = false;
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts] Whistleblower sound directory not found; retrying on first spawn.");
                yield break;
            }

            yield return LoadPool(directory, SwingMissFiles, SwingMiss);
            yield return LoadPool(directory, BluntHitFiles, BluntHits);
            yield return LoadPool(directory, PunchImpactFiles, PunchImpacts);
            yield return LoadPool(directory, FootstepFiles, Footsteps);
            // #984: same reasoning — a load that produced nothing at all (files missing at
            // init, storage not ready) stays retryable rather than latching silence in.
            if (SwingMiss.Count == 0 && BluntHits.Count == 0 && PunchImpacts.Count == 0 && Footsteps.Count == 0)
                _loadStarted = false;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Whistleblower foley loaded: {SwingMiss.Count} swing, {BluntHits.Count} blunt, {PunchImpacts.Count} punch impact, {Footsteps.Count} footstep clips.");
        }

        private static IEnumerator LoadPool(string directory, string[] files, List<AudioClip> target)
        {
            foreach (string file in files)
            {
                string path = Path.Combine(directory, file);
                if (!File.Exists(path))
                {
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Whistleblower sound missing: {path}");
                    continue;
                }

                yield return ContractAudioLoader.LoadClipCoroutine(
                    path,
                    clip => target.Add(clip),
                    err => ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Failed loading Whistleblower sound '{file}': {err}"),
                    overrideType: AudioType.OGGVORBIS);
            }
        }

        private static string ResolveAudioDirectory()
            => ContractAudioLoader.ResolveContractAudioFolder("Whistleblower", FootstepFiles[0]);
    }
}
