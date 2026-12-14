using System;
using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// #2194 / #2210 D4: the Stranger's voice clips and optional pre-computed viseme tracks as an
    /// optional data bundle shipped by Y4NGZContent. Only clips named in <see cref="BundyVoiceTable"/>
    /// are taken, so the pack can never replace a saw, gore or door sound. The bundle keeps
    /// decompress-on-load so fallback envelope analysis can read sample data if visemes are absent.
    /// </summary>
    internal static class BundyVoicePack
    {
        internal const string BundleFileName = "y4ngz-stranger-voice.bundle";
        internal const string VisemeAssetName = "stranger_visemes";

        private static bool s_attempted;
        private static readonly List<AudioClip> s_clips = new List<AudioClip>();
        private static BundyVisemeTracks s_visemeTracks = BundyVisemeTracks.Empty;

        /// <summary>The installed voice clips; empty when the pack is absent. Opens the bundle once.</summary>
        internal static IReadOnlyList<AudioClip> Clips()
        {
            EnsureLoaded();
            return s_clips;
        }

        /// <summary>
        /// Pre-computed phoneme/viseme tracks loaded from <c>stranger_visemes</c> inside the voice
        /// bundle. Never null; empty when the pack is absent or an older bundle lacks the asset.
        /// </summary>
        internal static BundyVisemeTracks VisemeTracks()
        {
            EnsureLoaded();
            return s_visemeTracks;
        }

        private static void EnsureLoaded()
        {
            if (s_attempted)
                return;
            s_attempted = true;
            try
            {
                string path = BundyContentFiles.Find(BundleFileName);
                if (path == null)
                    return;
                AssetBundle bundle = AssetBundle.LoadFromFile(path);
                if (bundle == null)
                {
                    BundyPlugin.Log?.LogWarning($"[Bundy] Voice pack could not be opened: {path}");
                    return;
                }

                int skipped = 0;
                foreach (AudioClip clip in bundle.LoadAllAssets<AudioClip>())
                {
                    if (clip == null || !BundyVoiceTable.IsVoiceName(clip.name))
                    {
                        skipped++;
                        continue;
                    }
                    if (clip.loadState == AudioDataLoadState.Unloaded)
                        clip.LoadAudioData();
                    if (clip.loadState != AudioDataLoadState.Loaded)
                    {
                        BundyPlugin.Log?.LogWarning("[Bundy] Voice pack audio data unavailable: " + clip.name);
                        continue;
                    }
                    s_clips.Add(clip);
                }

                // Backwards-compatible optional viseme table: missing or malformed viseme data
                // logs one diagnostic line and falls back cleanly without rejecting the audio clips.
                LoadOptionalVisemes(bundle);

                BundyPlugin.Log?.LogInfo($"[Bundy] Voice pack loaded: {s_clips.Count} clips, {s_visemeTracks.Count} viseme tracks from '{path}'" +
                    (skipped > 0 ? $", {skipped} not in the voice table and ignored." : "."));
            }
            catch (Exception e)
            {
                s_clips.Clear();
                s_visemeTracks = BundyVisemeTracks.Empty;
                BundyPlugin.Log?.LogWarning("[Bundy] Voice pack rejected: " + e.Message);
            }
        }

        private static void LoadOptionalVisemes(AssetBundle bundle)
        {
            s_visemeTracks = BundyVisemeTracks.Empty;
            try
            {
                TextAsset visemeAsset = bundle.LoadAsset<TextAsset>(VisemeAssetName);
                if (visemeAsset == null)
                {
                    foreach (TextAsset candidate in bundle.LoadAllAssets<TextAsset>())
                    {
                        if (candidate != null &&
                            string.Equals(candidate.name, VisemeAssetName, StringComparison.OrdinalIgnoreCase))
                        {
                            visemeAsset = candidate;
                            break;
                        }
                    }
                }

                s_visemeTracks = BundyLipsyncEvaluator.LoadOptionalVisemeText(
                    visemeAsset != null ? visemeAsset.text : null,
                    out string message,
                    out bool isWarning);

                if (!string.IsNullOrEmpty(message))
                {
                    if (isWarning)
                        BundyPlugin.Log?.LogWarning(message);
                    else
                        BundyPlugin.Log?.LogInfo(message);
                }
            }
            catch (Exception e)
            {
                s_visemeTracks = BundyVisemeTracks.Empty;
                BundyPlugin.Log?.LogWarning("[Bundy] Voice pack viseme track load failed (" + e.Message + "); using envelope fallback.");
            }
        }
    }
}
