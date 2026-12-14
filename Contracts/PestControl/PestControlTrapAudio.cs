using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Y4NGZCompany.Assets;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// #756 / #1702 S17. The Pest Control trap's authored cues, loaded from
    /// <c>y4ngz-contracted-audio.bundle</c> one step per frame by the round-start preload
    /// (<see cref="PestControlContract.PreloadTrapAudio"/>), or synchronously by the first trap's sound
    /// rig when that has not finished, so the first pull of a round is never silent. Everything here is
    /// optional: a missing clip leaves its slot null and <see cref="PestControlTrapSoundRig"/> falls back
    /// to the vanilla placeholder (slam, winch) or stays silent (lever, zap), logging once.
    /// </summary>
    internal static class PestControlTrapAudio
    {
        internal const string LeverClackAAddress = "contracts/pestcontrol/pest_lever_clack_a.wav";
        internal const string LeverClackBAddress = "contracts/pestcontrol/pest_lever_clack_b.wav";
        internal const string SlamAddress = "contracts/pestcontrol/pest_cage_slam.wav";
        internal const string WinchRunLoopAddress = "contracts/pestcontrol/pest_winch_run_loop.wav";
        internal const string WinchStopAddress = "contracts/pestcontrol/pest_winch_stop.wav";
        internal const string ZapAddress = "contracts/pestcontrol/pest_zap.wav";

        private const string LogPrefix = "[MoonContracts.PestControl]";

        private static readonly string[] CueAddresses =
        {
            LeverClackAAddress,
            LeverClackBAddress,
            SlamAddress,
            WinchRunLoopAddress,
            WinchStopAddress,
            ZapAddress
        };

        private static readonly List<AudioClip> LeverClipList = new List<AudioClip>(2);
        private static readonly HashSet<string> LoggedOnce = new HashSet<string>(StringComparer.Ordinal);
        private static int _loadedCues;

        /// <summary>True once every cue has been loaded.</summary>
        internal static bool IsLoaded => _loadedCues >= CueAddresses.Length;

        /// <summary>Lever clack; one of these is picked at random per pull. Empty when missing.</summary>
        internal static IReadOnlyList<AudioClip> LeverClips => LeverClipList;

        /// <summary>Cage landing. Null when missing.</summary>
        internal static AudioClip SlamClip { get; private set; }

        /// <summary>Seamless winch-running loop. Null when missing.</summary>
        internal static AudioClip WinchRunClip { get; private set; }

        /// <summary>Winch stop clunk at the end of the raise. Null when missing.</summary>
        internal static AudioClip WinchStopClip { get; private set; }

        /// <summary>#1702 S7 electric zap on a caught pest. Null when missing.</summary>
        internal static AudioClip ZapClip { get; private set; }

        /// <summary>
        /// One load step: opens the audio bundle, then each later step loads the next cue. True while
        /// a step remains after this one; loads nothing once every cue is loaded.
        /// </summary>
        internal static bool LoadNext()
        {
            if (IsLoaded)
                return false;

            if (!CompressedContractAudio.LoadAttempted)
            {
                using (new MoonContractTimingScope("PestControl.Audio.Bundle"))
                    CompressedContractAudio.EnsureBundle();
                return true;
            }

            string address = CueAddresses[_loadedCues++];
            AudioClip clip;
            using (new MoonContractTimingScope("PestControl.Audio.Load"))
                clip = CompressedContractAudio.Load(address);
            Store(address, clip);

            if (!IsLoaded)
                return true;

            ContractsBootstrap.Log?.LogInfo(
                $"{LogPrefix} Trap audio loaded: lever={LeverClipList.Count}/2 " +
                $"slam={(SlamClip != null ? "ok" : "fallback")} " +
                $"winchRun={(WinchRunClip != null ? "ok" : "fallback")} " +
                $"winchStop={(WinchStopClip != null ? "ok" : "missing")} " +
                $"zap={(ZapClip != null ? "ok" : "missing")}");
            return false;
        }

        /// <summary>Loads whatever the round-start preload has not, synchronously. Idempotent.</summary>
        internal static void EnsureLoaded()
        {
            while (LoadNext())
            {
            }
        }

        private static void Store(string address, AudioClip clip)
        {
            switch (address)
            {
                case LeverClackAAddress:
                case LeverClackBAddress:
                    if (clip != null)
                        LeverClipList.Add(clip);
                    break;
                case SlamAddress:
                    SlamClip = clip;
                    break;
                case WinchRunLoopAddress:
                    WinchRunClip = clip;
                    break;
                case WinchStopAddress:
                    WinchStopClip = clip;
                    break;
                case ZapAddress:
                    ZapClip = clip;
                    break;
            }
        }

        internal static AudioClip PickLeverClip()
        {
            if (LeverClipList.Count == 0)
                return null;

            return LeverClipList[UnityEngine.Random.Range(0, LeverClipList.Count)];
        }

        /// <summary>
        /// Vanilla stand-in for a missing slam: the metal door slam, the same clip the Containment
        /// lockdown gate uses.
        /// </summary>
        internal static AudioClip ResolveSlamFallback()
        {
            StartOfRound start = StartOfRound.Instance;
            AudioClip[] clips = start != null ? start.shutDoorMetal : null;
            if (clips == null)
                return null;

            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i] != null)
                    return clips[i];
            }

            return null;
        }

        /// <summary>Vanilla stand-in for a missing winch loop: StartOfRound's start-game whir.</summary>
        internal static AudioClip ResolveWinchFallback()
        {
            StartOfRound start = StartOfRound.Instance;
            if (start == null)
                return null;

            FieldInfo field = typeof(StartOfRound).GetField(
                "startGameWhir",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var source = field?.GetValue(start) as AudioSource;
            return source != null ? source.clip : null;
        }

        /// <summary>Warns once per session per <paramref name="key"/>; cue paths call this every play.</summary>
        internal static void LogOnce(string key, string message)
        {
            if (LoggedOnce.Add(key))
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} {message}");
        }
    }
}
