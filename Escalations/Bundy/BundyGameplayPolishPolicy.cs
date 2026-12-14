using System;

namespace Y4NGZCompany.Escalations.Bundy;

internal enum BundyPerceptionActionKind : byte
{
    None = 0,
    Attack = 1,
    Finisher = 2,
    PullStart = 3,
    Stagger = 4,
    Emote = 5,
    DoorSaw = 6,
}

/// <summary>
/// Pure, Unity-free shared gameplay polish rules (#2210 D6):
/// - Direct vs. inferred live-target window update (inferred footsteps never grant live wallhack tracking).
/// - Hit-gated first-attack taunt arming (whiffs neither fire nor burn the one-time taunt).
/// - Action-perception gating (taunt/emote ticks keep refreshing Stranger perception; only stagger pauses it).
/// - Delayed battery-siege wall-impact audio timer (fires at impact delay, cancels cleanly on death/stop/interrupt).
/// </summary>
internal static class BundyGameplayPolishPolicy
{
    internal const float BatterySiegeImpactIdle = float.PositiveInfinity;

    /// <summary>
    /// Updates <c>_strangerLiveTargetUntil</c> ONLY on direct-sight / live contacts, never on
    /// inferred-noise contacts, and never shortens an existing longer direct-sight live window.
    /// </summary>
    internal static float ResolveLiveTargetUntil(
        float currentLiveTargetUntil,
        float now,
        float sightMemoryGraceSeconds,
        bool isDirectContact)
    {
        if (!isDirectContact)
            return currentLiveTargetUntil;

        float candidate = now + Math.Max(0f, sightMemoryGraceSeconds);
        return Math.Max(currentLiveTargetUntil, candidate);
    }

    /// <summary>
    /// Arms the one-time first-attack taunt ONLY when a basic attack actually lands damage on a
    /// player. A whiffed swing leaves <paramref name="hasActedOnce"/> false so the first landed
    /// hit still triggers the signature taunt without double-arming on subsequent hits.
    /// </summary>
    internal static bool TryArmFirstAttackTaunt(bool hitLanded, ref bool hasActedOnce)
    {
        if (!hitLanded || hasActedOnce)
            return false;

        hasActedOnce = true;
        return true;
    }

    /// <summary>
    /// Whether Stranger perception continues ticking during the given action. Stagger/knockdown
    /// suspends perception; taunts (<see cref="BundyPerceptionActionKind.Emote"/>) and combat
    /// actions keep refreshing sight and target state so Bundy never goes blind while taunting.
    /// </summary>
    internal static bool PerceptionTicksDuringAction(BundyPerceptionActionKind actionKind) =>
        actionKind != BundyPerceptionActionKind.Stagger;

    /// <summary>Schedules a battery-siege wall-impact sound for <paramref name="impactDelaySeconds"/> after swing start.</summary>
    internal static float ScheduleBatterySiegeImpact(float now, float impactDelaySeconds) =>
        now + Math.Max(0f, impactDelaySeconds);

    /// <summary>Cancels any pending battery-siege wall-impact sound.</summary>
    internal static float CancelBatterySiegeImpact() => BatterySiegeImpactIdle;

    /// <summary>
    /// Advances the pending battery-siege wall-impact timer. Auto-cancels on non-server peers,
    /// death, siege animation stop, or an interrupting action; returns true once when due.
    /// </summary>
    internal static bool TryConsumeDueBatterySiegeImpact(
        ref float pendingImpactAt,
        float now,
        bool isServer,
        bool isEnemyDead,
        bool swingPoseActive,
        bool interrupted)
    {
        if (!isServer || isEnemyDead || !swingPoseActive || interrupted)
        {
            pendingImpactAt = BatterySiegeImpactIdle;
            return false;
        }

        if (float.IsPositiveInfinity(pendingImpactAt) || now < pendingImpactAt)
            return false;

        pendingImpactAt = BatterySiegeImpactIdle;
        return true;
    }
}
