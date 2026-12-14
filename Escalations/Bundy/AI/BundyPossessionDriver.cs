using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Modules.Possession;

namespace Y4NGZCompany.Escalations.Bundy.AI;

/// <summary>
/// First-party, zero-reflection Afterlife possession driver for The Stranger (<see cref="BundyAIChainsaw"/>),
/// registered through <see cref="ExternalPossessionRegistry"/>.
/// </summary>
internal static class BundyPossessionDriver
{
    private static bool _registered;

    internal static void Register()
    {
        ExternalPossessionDriverDescriptor descriptor = BundyPossessionPolicy.CreateDescriptor(
            canPossess: CanPossess,
            onPossessionStart: OnPossessionStart,
            onPossessionTick: OnPossessionTick,
            onLateUpdate: OnLateUpdate,
            onPossessionEnd: OnPossessionEnd,
            suspendOffNavMeshRelease: SuspendOffNavMeshRelease,
            suspendSpecialAnimationRelease: SuspendSpecialAnimationRelease,
            deferAgentRestoreOnRelease: DeferAgentRestoreOnRelease,
            onClientLeaseChanged: OnClientLeaseChanged,
            tryGetCameraOverride: TryGetCameraOverride,
            buildHudTips: BuildHudTips);

        _registered = ExternalPossessionRegistry.Register(descriptor);
        BundyPlugin.Log?.LogInfo($"[BundyPossession] Registered ExternalPossessionRegistry driver for '{descriptor.EnemyTypeName}' (registered={_registered}, protocol={ExternalPossessionRegistry.ProtocolVersion}).");
    }

    internal static void Unregister()
    {
        if (!_registered)
            return;

        _registered = false;
        ExternalPossessionRegistry.Unregister(BundyPossessionPolicy.EnemyTypeName);
    }

    private static BundyAIChainsaw AsChainsaw(object enemy) =>
        enemy is BundyAIChainsaw bundy && bundy != null ? bundy : null;

    private static bool CanPossess(object enemy)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        return bundy != null && bundy.CanBePossessedByAfterlife();
    }

    private static void OnPossessionStart(object enemy, ulong enemyNetId, ulong controllerClientId, float serverNow)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        if (bundy != null)
            bundy.OnAfterlifePossessionStart(enemyNetId, serverNow);
    }

    private static void OnPossessionTick(
        object enemy,
        ulong enemyNetId,
        ulong controllerClientId,
        float moveX,
        float moveY,
        float lookYaw,
        float lookPitch,
        int inputFlags,
        int auxAction,
        bool allowLethal,
        float serverNow,
        float dt)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        if (bundy != null)
            bundy.OnAfterlifePossessionTick(moveX, moveY, lookYaw, lookPitch, inputFlags, allowLethal, serverNow, dt);
    }

    private static void OnLateUpdate(object enemy, ulong enemyNetId)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        if (bundy != null)
            bundy.OnAfterlifeLateUpdate();
    }

    private static void OnPossessionEnd(object enemy, ulong enemyNetId)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        if (bundy != null)
            bundy.OnAfterlifePossessionEnd();
    }

    private static bool SuspendOffNavMeshRelease(object enemy, ulong enemyNetId)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        return bundy != null && bundy.ShouldSuspendOffNavMeshReleaseForPossession();
    }

    private static bool SuspendSpecialAnimationRelease(object enemy, ulong enemyNetId)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        return bundy != null && bundy.ShouldSuspendSpecialAnimationReleaseForPossession();
    }

    private static bool DeferAgentRestoreOnRelease(object enemy, ulong enemyNetId)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        return bundy != null && bundy.ShouldDeferAgentRestoreOnPossessionRelease();
    }

    private static void OnClientLeaseChanged(object enemy, ulong enemyNetId, bool active)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        if (bundy != null)
            bundy.OnAfterlifeClientLeaseChanged(active);
    }

    private static bool TryGetCameraOverride(
        object enemy,
        out float pivotX,
        out float pivotY,
        out float pivotZ,
        out float pivotHeightOffset,
        out float desiredDistance,
        out bool snapImmediate)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        if (bundy != null)
            return bundy.TryGetPossessedCameraOverride(out pivotX, out pivotY, out pivotZ, out pivotHeightOffset, out desiredDistance, out snapImmediate);

        pivotX = 0f;
        pivotY = 0f;
        pivotZ = 0f;
        pivotHeightOffset = 0f;
        desiredDistance = 0f;
        snapImmediate = false;
        return false;
    }

    private static int BuildHudTips(
        object enemy,
        string primaryKey,
        string secondaryKey,
        string specialKey,
        string jumpKey,
        string freeLookKey,
        string leaveKey,
        string[] tipsBuffer,
        out int unaffordableMask)
    {
        BundyAIChainsaw bundy = AsChainsaw(enemy);
        if (bundy != null)
            return bundy.BuildPossessedHudTips(primaryKey, secondaryKey, specialKey, jumpKey, freeLookKey, leaveKey, tipsBuffer, out unaffordableMask);

        unaffordableMask = 0;
        return 0;
    }
}
