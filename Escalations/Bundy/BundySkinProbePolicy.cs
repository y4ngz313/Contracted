using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// Pure, Unity-free rules for unifying HDRP Light Probe / Reflection Probe sampling and
/// offscreen skinning bounds across every body and facial renderer on the Stranger.
/// </summary>
internal static class BundySkinProbePolicy
{
    internal const string CanonicalProbeAnchorPath = "Visual/Armature/root/pelvis/spine_01/spine_02/spine_03";
    internal const string PrimaryBoneName = "spine_03";
    internal const string FallbackBoneName = "pelvis";

    /// <summary>
    /// Resolves one shared probe anchor on the rig: exact canonical <c>spine_03</c> path first,
    /// then recursive <c>spine_03</c>, then <c>pelvis</c>, and finally the rig root itself.
    /// </summary>
    internal static TNode ResolveAnchor<TNode>(
        TNode rigRoot,
        Func<string, TNode> findByPath,
        Func<string, TNode> findByName)
        where TNode : class
    {
        if (rigRoot == null)
            return null;

        if (findByPath != null)
        {
            TNode exact = findByPath(CanonicalProbeAnchorPath);
            if (exact != null)
                return exact;
        }

        if (findByName != null)
        {
            TNode spine = findByName(PrimaryBoneName);
            if (spine != null)
                return spine;

            TNode pelvis = findByName(FallbackBoneName);
            if (pelvis != null)
                return pelvis;
        }

        return rigRoot;
    }

    /// <summary>
    /// Assigns the shared probe anchor to every non-null renderer and forces
    /// <c>updateWhenOffscreen = true</c> on every skinned renderer so facial parts cannot
    /// sample ceiling shadow probes or frustum-cull independently from the body.
    /// </summary>
    internal static int ApplyToRenderers<TRenderer, TAnchor>(
        IEnumerable<TRenderer> renderers,
        TAnchor sharedAnchor,
        Func<TRenderer, bool> isSkinned,
        Action<TRenderer, TAnchor> setProbeAnchor,
        Action<TRenderer, bool> setUpdateWhenOffscreen)
        where TRenderer : class
    {
        if (renderers == null || setProbeAnchor == null)
            return 0;

        int applied = 0;
        foreach (TRenderer renderer in renderers)
        {
            if (renderer == null)
                continue;

            setProbeAnchor(renderer, sharedAnchor);
            if (isSkinned != null && setUpdateWhenOffscreen != null && isSkinned(renderer))
                setUpdateWhenOffscreen(renderer, true);
            applied++;
        }

        return applied;
    }

    /// <summary>Clears the probe anchor on every non-null renderer when unmapping a skin.</summary>
    internal static int ResetProbeAnchors<TRenderer, TAnchor>(
        IEnumerable<TRenderer> renderers,
        Action<TRenderer, TAnchor> setProbeAnchor)
        where TRenderer : class
        where TAnchor : class
    {
        if (renderers == null || setProbeAnchor == null)
            return 0;

        int reset = 0;
        foreach (TRenderer renderer in renderers)
        {
            if (renderer == null)
                continue;

            setProbeAnchor(renderer, null);
            reset++;
        }

        return reset;
    }
}
