using System;
using System.Collections;
using System.IO;
using BepInEx;
using UnityEngine;
using UnityEngine.Networking;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1684. The contract card's loose UI one-shots (<c>ContractAudio\UI\*.ogg</c>, staged beside the DLL by the
    /// csproj's contract-audio glob), loaded once per game session in a coroutine on the HUD's persistent host. Until a
    /// clip loads, or for the session when its file is missing or unreadable, <see cref="Get"/> returns null and
    /// ContractHudAudio plays the vanilla clip its slot falls back to (<see cref="ContractHudAudioPolicy.Fallback"/>).
    ///
    /// <para>The clips are session assets: nothing destroys them, and <c>DontUnloadUnusedAsset</c> keeps a scene
    /// change's unused-asset sweep off them. A host destroyed mid-load stops the coroutine with it; the next host's
    /// <see cref="EnsureLoaded"/> restarts the load from the first file still pending, so no file is lost or loaded
    /// twice.</para>
    /// </summary>
    internal static class ContractHudClipLibrary
    {
        private static readonly AudioClip[] Clips = new AudioClip[ContractHudAudioPolicy.ClipCount];
        // A file that is missing or failed to load has logged its one warning and stays on its fallback.
        private static readonly bool[] Unavailable = new bool[ContractHudAudioPolicy.ClipCount];
        private static MonoBehaviour _loadHost;
        private static bool _loaded;

        /// <summary>The loaded clip for a loose slot; null for a vanilla slot or a clip not loaded (yet).</summary>
        internal static AudioClip Get(ContractHudAudioClip slot)
        {
            int index = (int)slot;
            return (uint)index < (uint)Clips.Length ? Clips[index] : null;
        }

        /// <summary>Starts the one-time load on <paramref name="host"/> unless it finished or runs on a live host.</summary>
        internal static void EnsureLoaded(MonoBehaviour host)
        {
            if (_loaded || host == null || _loadHost != null)
                return;
            _loadHost = host;
            host.StartCoroutine(LoadAll());
        }

        /// <summary>
        /// #1684. The first existing <see cref="ContractHudAudioPolicy.CandidatePaths"/> entry for a ContractAudio\UI
        /// file, or null; <paramref name="candidates"/> is every path tried. The typewriter loop resolves through here too.
        /// </summary>
        internal static string ResolvePath(string fileName, out string[] candidates)
        {
            candidates = ContractHudAudioPolicy.CandidatePaths(
                Path.GetDirectoryName(typeof(ContractsBootstrap).Assembly.Location) ?? string.Empty,
                Paths.PluginPath,
                AppDomain.CurrentDomain.BaseDirectory,
                fileName);
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                    return candidates[i];
            }
            return null;
        }

        private static IEnumerator LoadAll()
        {
            int loaded = 0, total = 0;
            for (int i = 0; i < Clips.Length; i++)
            {
                var slot = (ContractHudAudioClip)i;
                string fileName = ContractHudAudioPolicy.FileName(slot);
                if (fileName == null)
                    continue;
                total++;
                if (Clips[i] == null && !Unavailable[i])
                    yield return Load(slot, fileName);
                loaded += Clips[i] != null ? 1 : 0;
            }

            _loaded = true;
            _loadHost = null;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Contract card UI clips loaded: {loaded} of {total} (ContractAudio/UI).");
        }

        private static IEnumerator Load(ContractHudAudioClip slot, string fileName)
        {
            string path;
            string[] candidates;
            try
            {
                path = ResolvePath(fileName, out candidates);
            }
            catch (Exception exception)
            {
                MarkUnavailable(slot, $"'{fileName}' could not be looked up: {exception.GetType().Name}: {exception.Message}");
                yield break;
            }

            if (path == null)
            {
                MarkUnavailable(slot, $"'{fileName}' is missing; tried {string.Join(", ", candidates)}");
                yield break;
            }

            yield return ContractAudioLoader.LoadClipCoroutine(
                path,
                clip =>
                {
                    clip.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                    Clips[(int)slot] = clip;
                },
                err => MarkUnavailable(slot, $"loading '{path}' failed: {err}"),
                clipName: "Y4NGZ_ContractHud_" + Path.GetFileNameWithoutExtension(fileName),
                overrideType: AudioType.OGGVORBIS);
        }

        private static void MarkUnavailable(ContractHudAudioClip slot, string reason)
        {
            Unavailable[(int)slot] = true;
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts] Contract card UI clip unavailable ({reason}); playing its vanilla HUDManager fallback.");
        }
    }
}
