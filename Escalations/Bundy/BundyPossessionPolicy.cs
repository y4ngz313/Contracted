using System;
using Y4NGZCore.Modules.Possession;

namespace Y4NGZCompany.Escalations.Bundy;

internal enum BundyPossessionPrimaryAction : byte
{
    None = 0,
    Finisher = 1,
    SawLockedDoor = 2,
    OpenUnlockedDoor = 3,
    BasicSlash = 4,
}

internal enum BundyPossessionPrimaryContext : byte
{
    Slash = 0,
    Execute = 1,
    SawLockedDoor = 2,
    OpenDoor = 3,
}

internal enum BundyPossessionPortalTargetVerdict : byte
{
    Valid = 0,
    NoLivingTarget = 1,
    TargetInShip = 2,
    TargetSheltered = 3,
}

internal enum BundyPossessionStatusCode : byte
{
    None = 0,
    PortalBlockedShip = 1,
    PortalBlockedNoTarget = 2,
    PortalBlockedNoSpot = 3,
    PortalBlockedBusy = 4,
    SprintWallAbort = 5,
    FinisherBlockedCramped = 6,
}

internal enum BundyPossessedJumpRecovery : byte
{
    SnapToLanding = 0,
    RecoverToLaunchOrigin = 1,
    KeepPosition = 2,
}

internal enum BundyPossessedPortalTransitDecision : byte
{
    UsePrecomputedRing = 0,
    UseLiveSearchRing = 1,
    ContinueSearch = 2,
    EnterAtLanding = 3,
    ReturnToExit = 4,
}

/// <summary>
/// Pure gameplay, safety, HUD, and descriptor rules for first-party possession of The Stranger
/// (<c>BundyAIChainsaw</c>) through <see cref="ExternalPossessionRegistry"/>. Contains no Unity or
/// Netcode references so headless regression suites execute these exact methods directly.
/// </summary>
internal static class BundyPossessionPolicy
{
    internal const string EnemyTypeName = "BundyAIChainsaw";
    internal const string DisplayName = "The Stranger";

    internal const float DefaultOrbitDistance = 4.4f;
    internal const float DefaultPivotHeight = 2.15f;
    internal const float IdleTurnAngularSpeedDegPerSec = 320f;

    internal const float FinisherMaxRangeMeters = 2.75f;
    internal const int FinisherLowHealthThreshold = 40;
    internal const float FinisherFrontMinDot = 0.25f;
    internal const float FinisherPointBlankRangeMeters = 1.25f;

    internal const float DoorInteractMaxRangeMeters = 2.5f;
    internal const float DoorInteractMinDot = 0.35f;
    internal const float DoorPointBlankRangeMeters = 1.35f;

    internal const float PostActionAttackGraceSeconds = 0.25f;

    internal const float PortalCooldownSeconds = 25f;
    internal const float PortalSearchMaxSeconds = 1.0f;
    internal const float PortalSearchTotalBudgetMs = 18.0f;
    internal const float PortalSearchInitialStepBudgetMs = 6.0f;
    internal const float PortalSearchTickStepBudgetMs = 3.0f;

    internal const float SprintCooldownSeconds = 20f;
    internal const float SprintMaxDurationSeconds = 12f;
    internal const float SprintArrivalSwingRangeMeters = 5.0f;
    internal const float SprintStallGraceAfterStartSeconds = 0.45f;
    internal const float SprintStallAbortSeconds = 1.75f;
    internal const float SprintStallMinProgressMeters = 0.35f;
    internal const float SprintStallSpeedThresholdMps = 0.45f;
    internal const float SprintAimMaxRangeMeters = 40f;
    internal const float SprintAimMinDot = 0.70f;

    internal const float JumpCooldownSeconds = 0.6f;
    internal const float JumpLaunchUpSpeed = 6.2f;
    internal const float JumpGravity = 18.0f;
    internal const float JumpMaxAirSeconds = 2.2f;
    internal const float JumpMinLandElapsedSeconds = 0.14f;
    internal const float JumpHorizontalSpeedScale = 1.05f;
    internal const float JumpAirControlAccel = 6.0f;
    internal const float JumpNavSampleRadiusMeters = 3.5f;
    internal const float JumpMaxFloorSnapDeltaY = 2.5f;

    internal const float StatusMessageDurationSeconds = 2.6f;

    internal static bool CanPossess(bool allowBossPossession, bool isEnemyDead, bool rigCaptured) =>
        allowBossPossession && !isEnemyDead && !rigCaptured;

    internal static bool IsFinisherVictimEligible(bool inForcedCriticalWindow, int health, bool criticallyInjured) =>
        inForcedCriticalWindow || criticallyInjured || health <= FinisherLowHealthThreshold;

    /// <summary>
    /// Resolves [LMB] priority: Auto-Finisher > Closed Door (Locked Saw / Unlocked Open) > Basic Chainsaw Slash.
    /// When a qualifying finisher victim is in front but clearance fails or Y4NGZInteractions is absent,
    /// falls back directly to BasicSlash rather than interacting with a nearby door.
    /// </summary>
    internal static BundyPossessionPrimaryAction ResolvePrimaryAction(
        bool canAct,
        bool allowLethal,
        bool hasFrontVictimInFinisherRange,
        bool victimFinisherEligible,
        bool interactionsAvailable,
        bool finisherClearancePassed,
        bool hasFrontClosedDoor,
        bool doorIsLocked,
        bool doorSawAvailable,
        bool basicAttackReady,
        out bool finisherCrampedFallback)
    {
        finisherCrampedFallback = false;
        if (!canAct)
            return BundyPossessionPrimaryAction.None;

        if (allowLethal && hasFrontVictimInFinisherRange && victimFinisherEligible)
        {
            if (interactionsAvailable && finisherClearancePassed)
                return BundyPossessionPrimaryAction.Finisher;

            finisherCrampedFallback = interactionsAvailable && !finisherClearancePassed;
            return basicAttackReady ? BundyPossessionPrimaryAction.BasicSlash : BundyPossessionPrimaryAction.None;
        }

        if (hasFrontClosedDoor)
        {
            if (doorIsLocked)
            {
                if (doorSawAvailable)
                    return BundyPossessionPrimaryAction.SawLockedDoor;
            }
            else
            {
                return BundyPossessionPrimaryAction.OpenUnlockedDoor;
            }
        }

        return basicAttackReady ? BundyPossessionPrimaryAction.BasicSlash : BundyPossessionPrimaryAction.None;
    }

    internal static bool ShouldSuppressBasicAttackDamage(
        bool activeActionSuppressDamage,
        bool isAfterlifePossessed,
        bool possessedAllowLethal) =>
        activeActionSuppressDamage || (isAfterlifePossessed && !possessedAllowLethal);

    internal static BundyPossessionPrimaryContext ResolveHudPrimaryContext(
        bool allowLethal,
        bool hasFrontVictimInFinisherRange,
        bool victimFinisherEligible,
        bool interactionsAvailable,
        bool hasFrontClosedDoor,
        bool doorIsLocked,
        bool doorSawAvailable)
    {
        if (allowLethal && hasFrontVictimInFinisherRange && victimFinisherEligible)
            return interactionsAvailable
                ? BundyPossessionPrimaryContext.Execute
                : BundyPossessionPrimaryContext.Slash;

        if (hasFrontClosedDoor)
        {
            if (doorIsLocked && doorSawAvailable)
                return BundyPossessionPrimaryContext.SawLockedDoor;
            if (!doorIsLocked)
                return BundyPossessionPrimaryContext.OpenDoor;
        }

        return BundyPossessionPrimaryContext.Slash;
    }

    internal static BundyPossessionPortalTargetVerdict EvaluatePortalTarget(
        bool isLiving,
        bool isAtShip,
        bool isShelteredInClosedShip)
    {
        if (!isLiving)
            return BundyPossessionPortalTargetVerdict.NoLivingTarget;
        if (isShelteredInClosedShip)
            return BundyPossessionPortalTargetVerdict.TargetSheltered;
        if (isAtShip)
            return BundyPossessionPortalTargetVerdict.TargetInShip;
        return BundyPossessionPortalTargetVerdict.Valid;
    }

    /// <summary>
    /// Selects a portal target index from candidate snapshots. When escalation targeting is active,
    /// evaluates the assigned target directly; otherwise picks the nearest living non-ship, non-sheltered
    /// player and reports a ship/sheltered refusal when all living players are sheltered or in the ship.
    /// </summary>
    internal static int SelectPortalTargetIndex(
        bool strangerTargetingActive,
        int assignedTargetIndex,
        bool[] isLiving,
        bool[] isAtShip,
        bool[] isSheltered,
        float[] distances,
        out BundyPossessionPortalTargetVerdict verdict)
    {
        if (isLiving == null || isAtShip == null || isSheltered == null || distances == null || isLiving.Length == 0)
        {
            verdict = BundyPossessionPortalTargetVerdict.NoLivingTarget;
            return -1;
        }

        int count = Math.Min(Math.Min(isLiving.Length, isAtShip.Length), Math.Min(isSheltered.Length, distances.Length));
        if (strangerTargetingActive)
        {
            if (assignedTargetIndex < 0 || assignedTargetIndex >= count)
            {
                verdict = BundyPossessionPortalTargetVerdict.NoLivingTarget;
                return -1;
            }

            verdict = EvaluatePortalTarget(
                isLiving[assignedTargetIndex],
                isAtShip[assignedTargetIndex],
                isSheltered[assignedTargetIndex]);
            return verdict == BundyPossessionPortalTargetVerdict.Valid ? assignedTargetIndex : -1;
        }

        int bestIndex = -1;
        float bestDistance = float.PositiveInfinity;
        bool sawShipOrShelteredLiving = false;
        bool sawShelteredLiving = false;

        for (int i = 0; i < count; i++)
        {
            BundyPossessionPortalTargetVerdict candidate = EvaluatePortalTarget(isLiving[i], isAtShip[i], isSheltered[i]);
            if (candidate == BundyPossessionPortalTargetVerdict.Valid)
            {
                float d = float.IsFinite(distances[i]) ? distances[i] : float.PositiveInfinity;
                if (d < bestDistance)
                {
                    bestDistance = d;
                    bestIndex = i;
                }
            }
            else if (candidate == BundyPossessionPortalTargetVerdict.TargetSheltered)
            {
                sawShipOrShelteredLiving = true;
                sawShelteredLiving = true;
            }
            else if (candidate == BundyPossessionPortalTargetVerdict.TargetInShip)
            {
                sawShipOrShelteredLiving = true;
            }
        }

        if (bestIndex >= 0)
        {
            verdict = BundyPossessionPortalTargetVerdict.Valid;
            return bestIndex;
        }

        if (sawShelteredLiving)
            verdict = BundyPossessionPortalTargetVerdict.TargetSheltered;
        else if (sawShipOrShelteredLiving)
            verdict = BundyPossessionPortalTargetVerdict.TargetInShip;
        else
            verdict = BundyPossessionPortalTargetVerdict.NoLivingTarget;
        return -1;
    }

    internal static bool ShouldSpendPortalCooldown(bool portalStarted) => portalStarted;

    internal static BundyPossessionStatusCode StatusCodeForPortalRefusal(BundyPossessionPortalTargetVerdict verdict)
    {
        switch (verdict)
        {
            case BundyPossessionPortalTargetVerdict.TargetInShip:
            case BundyPossessionPortalTargetVerdict.TargetSheltered:
                return BundyPossessionStatusCode.PortalBlockedShip;
            case BundyPossessionPortalTargetVerdict.NoLivingTarget:
                return BundyPossessionStatusCode.PortalBlockedNoTarget;
            default:
                return BundyPossessionStatusCode.None;
        }
    }

    internal static bool ShouldContinuePortalSearch(float elapsedSeconds, float cpuBudgetSpentMs) =>
        elapsedSeconds >= 0f
        && elapsedSeconds < PortalSearchMaxSeconds
        && cpuBudgetSpentMs >= 0f
        && cpuBudgetSpentMs < PortalSearchTotalBudgetMs;

    /// <summary>
    /// Transit decision for a ghost-possessed [RMB] fire portal once Bundy finishes stepping into the exit ring.
    /// Commits the precomputed entrance ring immediately when the victim is still living, not at the ship, and on the
    /// same inside/outside side. If the victim died or entered the ship during the exit walk, returns to the exit.
    /// If the victim crossed inside/outside, accepts a live search spot immediately without waiting for the autonomous
    /// AI minimum transit dwell, while keeping the placement and hard-cap fallbacks.
    /// </summary>
    internal static BundyPossessedPortalTransitDecision EvaluatePossessedPortalTransit(
        float secondsInTransit,
        bool victimLiving,
        bool victimAtShip,
        bool hasPrecomputedRing,
        bool precomputedMatchesVictimSide,
        bool liveSpotFound,
        bool hasLanding)
    {
        if (secondsInTransit >= BundyPortalPolicy.TransitHardCapSeconds)
            return BundyPossessedPortalTransitDecision.ReturnToExit;

        if (!victimLiving || victimAtShip)
            return BundyPossessedPortalTransitDecision.ReturnToExit;

        if (hasPrecomputedRing && precomputedMatchesVictimSide)
            return BundyPossessedPortalTransitDecision.UsePrecomputedRing;

        if (liveSpotFound)
            return BundyPossessedPortalTransitDecision.UseLiveSearchRing;

        if (secondsInTransit >= BundyPortalPolicy.TransitPlacementSeconds)
            return hasLanding
                ? BundyPossessedPortalTransitDecision.EnterAtLanding
                : BundyPossessedPortalTransitDecision.ReturnToExit;

        return BundyPossessedPortalTransitDecision.ContinueSearch;
    }

    internal static bool CanStartPossessedSprint(
        bool isEnemyDead,
        bool rigCaptured,
        bool actionLocked,
        bool portalActive,
        bool airborne,
        bool stunnedOrKnockedDown,
        bool doorSawActive,
        bool pullStartOwed,
        bool sprintIdle,
        bool agentReady,
        float now,
        float cooldownUntil) =>
        !isEnemyDead
        && !rigCaptured
        && !actionLocked
        && !portalActive
        && !airborne
        && !stunnedOrKnockedDown
        && !doorSawActive
        && !pullStartOwed
        && sprintIdle
        && agentReady
        && now >= cooldownUntil;

    internal static bool IsSprintSteeringLocked(bool possessedSprintActive, bool sprintPhaseRunning) =>
        possessedSprintActive && sprintPhaseRunning;

    internal static bool ShouldTriggerSprintArrivalSwing(
        bool possessedSprintActive,
        bool sprintPhaseRunning,
        bool hasLivingVictimInRange,
        float victimDistanceMeters,
        bool clearLungePath) =>
        possessedSprintActive
        && sprintPhaseRunning
        && hasLivingVictimInRange
        && victimDistanceMeters <= SprintArrivalSwingRangeMeters
        && clearLungePath;

    internal static bool ShouldAbortPossessedSprintOnStall(
        float sprintElapsedSeconds,
        float stalledSeconds,
        float progressMeters,
        float planarSpeedMps)
    {
        if (sprintElapsedSeconds < SprintStallGraceAfterStartSeconds)
            return false;

        bool makingProgress = progressMeters >= SprintStallMinProgressMeters && planarSpeedMps >= SprintStallSpeedThresholdMps;
        if (makingProgress)
            return false;

        return stalledSeconds >= SprintStallAbortSeconds;
    }

    internal static bool ShouldAbortPossessedSprintOnTimeout(float sprintElapsedSeconds, float maxDurationSeconds) =>
        sprintElapsedSeconds >= Math.Max(1f, maxDurationSeconds);

    internal static bool CanStartPossessedJump(
        bool isEnemyDead,
        bool rigCaptured,
        bool actionLocked,
        bool portalActive,
        bool sprintActive,
        bool alreadyAirborne,
        bool stunnedOrKnockedDown,
        bool doorSawActive,
        bool pullStartOwed,
        bool agentGroundedOnNavMesh,
        float now,
        float cooldownUntil) =>
        !isEnemyDead
        && !rigCaptured
        && !actionLocked
        && !portalActive
        && !sprintActive
        && !alreadyAirborne
        && !stunnedOrKnockedDown
        && !doorSawActive
        && !pullStartOwed
        && agentGroundedOnNavMesh
        && now >= cooldownUntil;

    internal static void StepBallisticArc(
        float posY,
        float velY,
        float dt,
        float gravity,
        out float nextPosY,
        out float nextVelY)
    {
        float clampedDt = dt > 0f ? Math.Min(dt, 0.05f) : 0f;
        nextVelY = velY - Math.Max(0.1f, gravity) * clampedDt;
        nextPosY = posY + nextVelY * clampedDt;
    }

    internal static bool ShouldCheckJumpGroundContact(float elapsedSeconds, float velY) =>
        elapsedSeconds >= JumpMinLandElapsedSeconds && velY <= 0f;

    internal static BundyPossessedJumpRecovery EvaluateJumpLandingRecovery(
        bool snapToNavMesh,
        bool landingSampleFound,
        float landingSampleDeltaY)
    {
        if (!snapToNavMesh)
            return BundyPossessedJumpRecovery.KeepPosition;

        if (landingSampleFound && Math.Abs(landingSampleDeltaY) <= JumpMaxFloorSnapDeltaY)
            return BundyPossessedJumpRecovery.SnapToLanding;

        return BundyPossessedJumpRecovery.RecoverToLaunchOrigin;
    }

    internal static bool ShouldSuspendOffNavMeshRelease(
        bool portalActive,
        bool dropJumpActive,
        bool possessedJumpActive,
        bool finisherActive,
        bool doorSawActive) =>
        portalActive || dropJumpActive || possessedJumpActive || finisherActive || doorSawActive;

    internal static bool ShouldSuspendSpecialAnimationRelease(
        bool finisherActive,
        bool portalActive,
        bool doorSawActive,
        bool pullStartActive) =>
        finisherActive || portalActive || doorSawActive || pullStartActive;

    internal static bool ShouldDeferAgentRestoreOnRelease(
        bool finisherActive,
        bool portalActive,
        bool doorSawActive,
        bool dropJumpActive,
        bool possessedJumpActive,
        bool pullStartActive,
        bool basicAttackActive,
        bool staggerOrKnockdownActive,
        bool possessedSprintActive) =>
        finisherActive
        || portalActive
        || doorSawActive
        || dropJumpActive
        || possessedJumpActive
        || pullStartActive
        || basicAttackActive
        || staggerOrKnockdownActive
        || possessedSprintActive;

    internal static string FormatStatusMessage(BundyPossessionStatusCode code)
    {
        switch (code)
        {
            case BundyPossessionStatusCode.PortalBlockedShip:
                return "Portal blocked (ship/sheltered)";
            case BundyPossessionStatusCode.PortalBlockedNoTarget:
                return "Portal blocked (no living target)";
            case BundyPossessionStatusCode.PortalBlockedNoSpot:
                return "Portal blocked (no valid spot)";
            case BundyPossessionStatusCode.PortalBlockedBusy:
                return "Portal unavailable right now";
            case BundyPossessionStatusCode.SprintWallAbort:
                return "Sprint aborted (obstacle)";
            case BundyPossessionStatusCode.FinisherBlockedCramped:
                return "Finisher cramped — slashing";
            default:
                return string.Empty;
        }
    }

    internal static int BuildHudTips(
        string primaryKey,
        string secondaryKey,
        string specialKey,
        string jumpKey,
        string freeLookKey,
        string leaveKey,
        BundyPossessionPrimaryContext primaryContext,
        bool primaryReady,
        float portalCooldownRemaining,
        bool portalActive,
        bool portalSearching,
        float sprintCooldownRemaining,
        bool sprintActive,
        bool jumpReady,
        string statusMessage,
        string[] tipsBuffer,
        out int unaffordableMask)
    {
        unaffordableMask = 0;
        if (tipsBuffer == null || tipsBuffer.Length == 0)
            return 0;

        string pKey = NormalizeKey(primaryKey, "LMB");
        string sKey = NormalizeKey(secondaryKey, "RMB");
        string eKey = NormalizeKey(specialKey, "E");
        string jKey = NormalizeKey(jumpKey, "Space");
        string fKey = NormalizeKey(freeLookKey, "MMB");
        string lKey = NormalizeKey(leaveKey, "Q");

        int count = 0;

        if (count < tipsBuffer.Length)
        {
            string primaryLabel;
            switch (primaryContext)
            {
                case BundyPossessionPrimaryContext.Execute:
                    primaryLabel = $"Execute : [{pKey}]";
                    break;
                case BundyPossessionPrimaryContext.SawLockedDoor:
                    primaryLabel = $"Saw locked door : [{pKey}]";
                    break;
                case BundyPossessionPrimaryContext.OpenDoor:
                    primaryLabel = $"Open door : [{pKey}]";
                    break;
                default:
                    primaryLabel = $"Chainsaw slash : [{pKey}]";
                    break;
            }

            if (!primaryReady)
                unaffordableMask |= 1 << count;
            tipsBuffer[count++] = primaryLabel;
        }

        if (count < tipsBuffer.Length)
        {
            if (portalActive)
            {
                unaffordableMask |= 1 << count;
                tipsBuffer[count++] = $"Portaling... : [{sKey}]";
            }
            else if (portalSearching)
            {
                unaffordableMask |= 1 << count;
                tipsBuffer[count++] = $"Searching portal... : [{sKey}]";
            }
            else if (portalCooldownRemaining > 0.05f)
            {
                int seconds = Math.Max(1, (int)Math.Ceiling(portalCooldownRemaining));
                unaffordableMask |= 1 << count;
                tipsBuffer[count++] = $"Portal ({seconds}s) : [{sKey}]";
            }
            else
            {
                tipsBuffer[count++] = $"Portal : [{sKey}]";
            }
        }

        if (count < tipsBuffer.Length)
        {
            if (sprintActive)
            {
                unaffordableMask |= 1 << count;
                tipsBuffer[count++] = $"Sprint charging... : [{eKey}]";
            }
            else if (sprintCooldownRemaining > 0.05f)
            {
                int seconds = Math.Max(1, (int)Math.Ceiling(sprintCooldownRemaining));
                unaffordableMask |= 1 << count;
                tipsBuffer[count++] = $"Sprint charge ({seconds}s) : [{eKey}]";
            }
            else
            {
                tipsBuffer[count++] = $"Sprint charge : [{eKey}]";
            }
        }

        if (count < tipsBuffer.Length)
        {
            if (!jumpReady)
                unaffordableMask |= 1 << count;
            tipsBuffer[count++] = $"Jump : [{jKey}]";
        }

        if (count < tipsBuffer.Length)
            tipsBuffer[count++] = $"Free-look : [{fKey}] (Hold)";

        if (count < tipsBuffer.Length)
            tipsBuffer[count++] = $"Leave monster : [{lKey}]";

        if (!string.IsNullOrWhiteSpace(statusMessage) && count < tipsBuffer.Length)
            tipsBuffer[count++] = statusMessage.Trim();

        return count;
    }

    internal static ExternalPossessionDriverDescriptor CreateDescriptor(
        ExternalPossessionEligibilityHandler canPossess,
        ExternalPossessionStartHandler onPossessionStart,
        ExternalPossessionTickHandler onPossessionTick,
        ExternalPossessionEnemyHandler onLateUpdate,
        ExternalPossessionEnemyHandler onPossessionEnd,
        ExternalPossessionEnemyPredicate suspendOffNavMeshRelease,
        ExternalPossessionEnemyPredicate suspendSpecialAnimationRelease,
        ExternalPossessionEnemyPredicate deferAgentRestoreOnRelease,
        ExternalPossessionClientLeaseHandler onClientLeaseChanged,
        ExternalPossessionCameraOverrideHandler tryGetCameraOverride,
        ExternalPossessionHudTipsHandler buildHudTips)
    {
        return new ExternalPossessionDriverDescriptor(
            enemyTypeName: EnemyTypeName,
            displayName: DisplayName,
            onPossessionTick: onPossessionTick,
            usesGatedVanillaContactAttack: false,
            allowsAutomaticVanillaContactAttack: false,
            supportsIdleTurnInPlace: true,
            idleTurnAngularSpeedDegPerSec: IdleTurnAngularSpeedDegPerSec,
            suppressVanillaDoAIInterval: true,
            suppressVanillaUpdate: false,
            defaultOrbitDistance: DefaultOrbitDistance,
            defaultPivotHeight: DefaultPivotHeight,
            canPossess: canPossess,
            onPossessionStart: onPossessionStart,
            onLateUpdate: onLateUpdate,
            onPossessionEnd: onPossessionEnd,
            suspendOffNavMeshRelease: suspendOffNavMeshRelease,
            suspendSpecialAnimationRelease: suspendSpecialAnimationRelease,
            deferAgentRestoreOnRelease: deferAgentRestoreOnRelease,
            allowVanillaContactAttackOnClient: null,
            onClientLeaseChanged: onClientLeaseChanged,
            tryGetCameraOverride: tryGetCameraOverride,
            buildHudTips: buildHudTips,
            collectGhostOutlineTargets: null);
    }

    private static string NormalizeKey(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
