using System;

namespace Y4NGZCompany.Escalations.Bundy;

internal enum BundyHandIkCategory : byte
{
    None = 0,
    Blocked = 1,
    Locomotion = 2,
    BasicAttack = 3,
}

/// <summary>
/// Pure, Unity-free gating and default-weight rules for Bundy's right-hand chainsaw IK.
/// Compiled directly by both Y4NGZCompany and the headless regression suite.
/// </summary>
internal static class BundyHandIkPolicy
{
    /// <summary>
    /// Keep procedural shoulder flare disabled by default so clips own upper-arm silhouette cleanly.
    /// </summary>
    internal const float DefaultElbowsOutDegrees = 0f;

    /// <summary>
    /// Locomotion clips hold baked two-hand chainsaw grip, so constant runtime two-bone right-arm
    /// override stays disabled by default and never fights spine-space authored poles.
    /// </summary>
    internal const bool DefaultGenericTwoBoneGripEnabled = false;
    internal const float DefaultLocomotionPositionWeight = 0f;

    /// <summary>
    /// Basic attack clips swing the saw along authored trajectories; keep basic-attack IK off so
    /// runtime IK never yanks the right arm toward a static idle handle anchor.
    /// </summary>
    internal const bool DisableBasicAttackIk = true;
    internal const float DefaultBasicAttackPositionWeight = 0f;
    internal const float DefaultBasicAttackPeakPositionWeight = 0f;

    internal static BundyHandIkCategory ClassifyClipName(string clipName)
    {
        if (string.IsNullOrEmpty(clipName))
            return BundyHandIkCategory.Blocked;

        if (clipName.StartsWith("Atk_Attack_", StringComparison.OrdinalIgnoreCase) ||
            clipName.IndexOf("Chainsaw_Attack_", StringComparison.OrdinalIgnoreCase) >= 0 ||
            clipName.IndexOf("_Attack_", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return BundyHandIkCategory.BasicAttack;
        }

        // #2210 D3: Chainsaw_Taunt* explicitly belongs in Blocked. Pulling hand_r toward the
        // stale IDLE anchor across a 68-88 cm taunt arc caused a 126-degree across-chest twist.
        if (clipName.IndexOf("Chainsaw_Taunt", StringComparison.OrdinalIgnoreCase) >= 0)
            return BundyHandIkCategory.Blocked;

        if (clipName.IndexOf("Chainsaw_Idle", StringComparison.OrdinalIgnoreCase) >= 0 ||
            clipName.IndexOf("Chainsaw_Walk", StringComparison.OrdinalIgnoreCase) >= 0 ||
            clipName.IndexOf("Chainsaw_Run", StringComparison.OrdinalIgnoreCase) >= 0 ||
            clipName.IndexOf("Chainsaw_Turn", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return BundyHandIkCategory.Locomotion;
        }

        return BundyHandIkCategory.Blocked;
    }

    internal static float ResolvePositionWeight(
        BundyHandIkCategory category,
        bool stateGatedIk,
        bool disableBasicAttackIk,
        float locomotionPositionWeight,
        float basicAttackPositionWeight,
        float basicAttackPeakPositionWeight,
        float basicAttackBlend)
    {
        if (!stateGatedIk || category == BundyHandIkCategory.Locomotion)
            return Clamp01(locomotionPositionWeight);

        if (category == BundyHandIkCategory.BasicAttack && !disableBasicAttackIk)
        {
            float start = Clamp01(basicAttackPositionWeight);
            float peak = Clamp01(basicAttackPeakPositionWeight);
            float t = Clamp01(basicAttackBlend);
            return start + (peak - start) * t;
        }

        return 0f;
    }

    private static float Clamp01(float value)
    {
        if (value <= 0f)
            return 0f;
        if (value >= 1f)
            return 1f;
        return value;
    }
}
