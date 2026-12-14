using System;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// The contract of the Stranger portal data bundle that Y4NGZContent ships: every name
    /// <see cref="BundyPortalAssets"/> checks, and the matching rules. Unity-free, so the headless suite
    /// checks the same rules the loader enforces.
    /// </summary>
    internal static class BundyPortalAssetRules
    {
        internal const string BundleFileName = "y4ngz-stranger-portal.bundle";
        internal const string PrefabName = "Y4NGZ_StrangerPortal";

        // Direct children of the prefab root.
        internal const string DiscChild = "Disc";
        internal const string RimChild = "Rim";
        internal const string BurstChild = "Burst";
        internal const string LightAnchorChild = "LightAnchor";

        // The least distance of LightAnchor in front of the disc along the prefab's +Z, so the runtime light
        // never sits inside the wall behind a ring.
        internal const float LightAnchorMinForwardMeters = 0.25f;

        internal const string DiscShaderName = "Y4NGZ/StrangerPortal/Hellscape";
        internal const string OpenProperty = "_Open";
        internal const string GlowProperty = "_Glow";
        internal static readonly string[] DiscProperties = { OpenProperty, GlowProperty };

        // The loader exposes them in this order: open, loop, step, close.
        internal static readonly string[] ClipNames = { "portal_open", "portal_loop", "portal_step", "portal_close" };

        // No collider, light, audio source, decal projector or script: the presenter adds the light and the
        // audio sources at runtime.
        private static readonly string[] s_allowedComponentTypes =
        {
            "UnityEngine.Transform",
            "UnityEngine.MeshFilter",
            "UnityEngine.MeshRenderer",
            "UnityEngine.ParticleSystem",
            "UnityEngine.ParticleSystemRenderer",
        };

        /// <summary>Whether a component of this full type name may sit anywhere in the prefab.</summary>
        internal static bool IsAllowedComponent(string fullTypeName) =>
            Array.IndexOf(s_allowedComponentTypes, fullTypeName) >= 0;

        /// <summary>
        /// The one rule for clips: a bundle clip is the required clip only when its name equals the
        /// required name exactly, case included.
        /// </summary>
        internal static bool IsClip(string requiredName, string clipName) =>
            string.Equals(requiredName, clipName, StringComparison.Ordinal);

        /// <summary>
        /// Whether LightAnchor sits far enough in front of the disc. <paramref name="forwardMeters"/> is the anchor's
        /// +Z position minus the disc's, in the prefab root's space; 0.1 mm absorbs float rounding in that difference.
        /// </summary>
        internal static bool IsLightAnchorClearOfDisc(float forwardMeters) =>
            forwardMeters >= LightAnchorMinForwardMeters - 0.0001f;
    }
}
