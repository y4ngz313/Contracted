using System;
using System.IO;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts.Whistleblower
{
    // The clips the driver binds, in the order WhistleblowerVisualAssets caches them.
    internal enum WhistleblowerClip
    {
        Idle,
        CombatIdle,
        Walk,
        Sprint,
        PunchLeft,
        PunchRight,
        Evade,
        Hurt,
        Stumble,
        CrawlBackward,
        GetUp,
        Die,
    }

    // #1702 S14: the Whistleblower's only visual, the vanilla player rig in y4ngz-whistleblower.bundle
    // (docs/assets/40-whistleblower-vanilla-rig.md). The prefab, its avatar and all twelve clips are
    // accepted together or not at all: a missing or invalid sidecar leaves Prefab null and Ready
    // false, and the Whistleblower does not register.
    internal static class WhistleblowerVisualAssets
    {
        internal const string FileName = "y4ngz-whistleblower.bundle";
        internal const int ClipCount = 12;

        private static readonly AnimationClip[] Clips = new AnimationClip[ClipCount];
        private static bool _attempted;
        // Kept loaded for the session: every spawned witness instantiates from it.
        private static AssetBundle _bundle;

        internal static GameObject Prefab { get; private set; }
        internal static bool Ready { get; private set; }

        /// <summary>Whether a load has been tried; loads nothing.</summary>
        internal static bool LoadAttempted => _attempted;

        internal static string Address(WhistleblowerClip clip)
        {
            switch (clip)
            {
                case WhistleblowerClip.Idle:
                    return WhistleblowerVanillaRigAssets.Idle;
                case WhistleblowerClip.CombatIdle:
                    return WhistleblowerVanillaRigAssets.CombatIdle;
                case WhistleblowerClip.Walk:
                    return WhistleblowerVanillaRigAssets.Walk;
                case WhistleblowerClip.Sprint:
                    return WhistleblowerVanillaRigAssets.Sprint;
                case WhistleblowerClip.PunchLeft:
                    return WhistleblowerVanillaRigAssets.PunchLeft;
                case WhistleblowerClip.PunchRight:
                    return WhistleblowerVanillaRigAssets.PunchRight;
                case WhistleblowerClip.Evade:
                    return WhistleblowerVanillaRigAssets.Evade;
                case WhistleblowerClip.Hurt:
                    return WhistleblowerVanillaRigAssets.Hurt;
                case WhistleblowerClip.Stumble:
                    return WhistleblowerVanillaRigAssets.Stumble;
                case WhistleblowerClip.CrawlBackward:
                    return WhistleblowerVanillaRigAssets.CrawlBackward;
                case WhistleblowerClip.GetUp:
                    return WhistleblowerVanillaRigAssets.GetUp;
                case WhistleblowerClip.Die:
                    return WhistleblowerVanillaRigAssets.Die;
                default:
                    throw new ArgumentOutOfRangeException(nameof(clip), clip, null);
            }
        }

        internal static AnimationClip Clip(WhistleblowerClip clip)
        {
            int index = (int)clip;
            return Ready && index >= 0 && index < ClipCount ? Clips[index] : null;
        }

        internal static void Load(string bundlePath)
        {
            if (_attempted)
                return;
            _attempted = true;

            if (string.IsNullOrEmpty(bundlePath) || !File.Exists(bundlePath))
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts] {FileName} not found at '{bundlePath}'; the Whistleblower will not register.");
                return;
            }

            AssetBundle bundle = null;
            string failure;
            try
            {
                bundle = AssetBundle.LoadFromFile(bundlePath);
                failure = bundle == null ? "the bundle could not be opened" : Accept(bundle);
            }
            catch (Exception exception)
            {
                failure = exception.GetType().Name + ": " + exception.Message;
            }

            if (failure != null)
            {
                if (bundle != null)
                    bundle.Unload(true);
                Prefab = null;
                Array.Clear(Clips, 0, ClipCount);
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts] Whistleblower vanilla rig rejected from {FileName}: {failure}; the Whistleblower will not register.");
                return;
            }

            _bundle = bundle;
            Ready = true;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Whistleblower vanilla rig loaded from {FileName}: prefab '{WhistleblowerVanillaRigAssets.Prefab}', {ClipCount} clips.");
        }

        // Returns the first failed check, or null when the prefab, its avatar and every clip pass.
        private static string Accept(AssetBundle bundle)
        {
            GameObject prefab = bundle.LoadAsset<GameObject>(WhistleblowerVanillaRigAssets.Prefab);
            if (prefab == null)
                return $"prefab '{WhistleblowerVanillaRigAssets.Prefab}' is missing";

            // The root carries the Animator; a child is accepted when the root has none.
            Animator animator = prefab.GetComponent<Animator>();
            if (animator == null)
                animator = prefab.GetComponentInChildren<Animator>(true);
            if (animator == null)
                return $"prefab '{WhistleblowerVanillaRigAssets.Prefab}' has no Animator";

            Avatar avatar = animator.avatar;
            if (avatar == null || !avatar.isValid || !avatar.isHuman
                || !string.Equals(avatar.name, WhistleblowerVanillaRigAssets.AvatarName, StringComparison.Ordinal))
            {
                return $"prefab '{WhistleblowerVanillaRigAssets.Prefab}' needs the valid humanoid avatar " +
                    $"'{WhistleblowerVanillaRigAssets.AvatarName}' (found '{(avatar != null ? avatar.name : "none")}')";
            }

            for (int i = 0; i < ClipCount; i++)
            {
                string address = Address((WhistleblowerClip)i);
                AnimationClip clip = bundle.LoadAsset<AnimationClip>(address);
                if (clip == null)
                    return $"clip '{address}' is missing";
                if (clip.legacy)
                    return $"clip '{address}' is a legacy clip";
                if (!clip.humanMotion)
                    return $"clip '{address}' is not humanoid";
                if (clip.length <= 0.05f)
                    return $"clip '{address}' is {clip.length:0.000} s long";

                Clips[i] = clip;
            }

            Prefab = prefab;
            return null;
        }
    }
}
