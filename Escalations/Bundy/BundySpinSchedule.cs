using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// One revolution of the Stranger's spin attack. <see cref="StartSeconds"/> counts from the spin's start;
/// every other time counts from this revolution's own start.
/// </summary>
internal readonly struct BundySpinRevolution
{
    internal BundySpinRevolution(
        int number,
        int total,
        float startSeconds,
        float entryOffsetSeconds,
        float blendSeconds,
        float impactSeconds,
        float windowStartSeconds,
        float windowEndSeconds,
        float endSeconds,
        float recoverSeconds)
    {
        Number = number;
        Total = total;
        StartSeconds = startSeconds;
        EntryOffsetSeconds = entryOffsetSeconds;
        BlendSeconds = blendSeconds;
        ImpactSeconds = impactSeconds;
        WindowStartSeconds = windowStartSeconds;
        WindowEndSeconds = windowEndSeconds;
        EndSeconds = endSeconds;
        RecoverSeconds = recoverSeconds;
    }

    internal int Number { get; }
    internal int Total { get; }
    internal bool IsLast => Number == Total;
    internal float StartSeconds { get; }
    /// <summary>Where in the clip the revolution enters.</summary>
    internal float EntryOffsetSeconds { get; }
    /// <summary>Cross-fade length from the previous revolution; 0 for the first, which plays the clip from frame 0.</summary>
    internal float BlendSeconds { get; }
    internal float ImpactSeconds { get; }
    internal float WindowStartSeconds { get; }
    internal float WindowEndSeconds { get; }
    /// <summary>When the next revolution takes over, or, for the last revolution, when the animator leaves the spin.</summary>
    internal float EndSeconds { get; }
    /// <summary>When the animator leaves the spin: the revolution's recover fallback.</summary>
    internal float RecoverSeconds { get; }
}

/// <summary>
/// The Stranger's spin attack as one pure timeline, with no Unity and no Netcode types, so the headless
/// regression fixture links this file directly. The first revolution plays the full-spin clip from frame 0;
/// every later one cross-fades in at the end of the wind-up, and only the last plays on into the wind-down.
/// </summary>
internal static class BundySpinSchedule
{
    // Chainsaw_Attack_FullSpinSwing: 93 frames at 30 fps (wind-up 0-0.93 s, one 405-degree turn 0.93-2.27 s, wind-down 2.27-3.10 s).
    internal const float ClipSeconds = 3.10f;
    // The animator has left the spin by here: authored exit at 0.85 of the clip (2.635 s) plus its 0.25 s blend = 2.885 s.
    internal const float ExitSeconds = 2.9f;
    // Blade contact on the clip timeline, in the middle of the turn.
    internal const float ContactSeconds = 1.55f;
    // Frame 31, the end of the wind-up: the pelvis is already turning at 207 deg/s.
    internal const float LoopEntrySeconds = 31f / 30f;
    // Frame 61, exactly one turn after the entry: pelvis yaw within 0.1 deg of the entry's, turning at 200 deg/s.
    internal const float LoopTakeoverSeconds = 61f / 30f;
    // Cross-fade length into the next revolution.
    internal const float LoopBlendSeconds = 0.30f;

    /// <summary>
    /// Revolution <paramref name="number"/> of <paramref name="total"/>. The damage window is the one a basic
    /// attack opens around its impact: lead before it, trail after it.
    /// </summary>
    internal static BundySpinRevolution Revolution(int number, int total, float activeLeadSeconds, float activeTrailSeconds)
    {
        total = Math.Max(1, total);
        number = Math.Min(Math.Max(1, number), total);
        bool last = number == total;

        float entryOffsetSeconds = number == 1 ? 0f : LoopEntrySeconds;
        float endSeconds = (last ? ExitSeconds : LoopTakeoverSeconds) - entryOffsetSeconds;
        float startSeconds = number == 1 ? 0f : LoopTakeoverSeconds + (number - 2) * (LoopTakeoverSeconds - LoopEntrySeconds);
        float impactSeconds = ContactSeconds - entryOffsetSeconds;

        return new BundySpinRevolution(
            number,
            total,
            startSeconds,
            entryOffsetSeconds,
            number == 1 ? 0f : LoopBlendSeconds,
            impactSeconds,
            Math.Max(0f, impactSeconds - activeLeadSeconds),
            Math.Max(impactSeconds, impactSeconds + activeTrailSeconds),
            endSeconds,
            ExitSeconds - entryOffsetSeconds);
    }

    /// <summary>Length of the whole spin: the last revolution's start plus its play until the animator leaves the spin.</summary>
    internal static float ActionSeconds(int total)
    {
        BundySpinRevolution last = Revolution(total, total, 0f, 0f);
        return last.StartSeconds + last.EndSeconds;
    }

    /// <summary>
    /// Whether he walks at the target during this revolution. A lone spin never does. The first revolution
    /// lunges, so it only walks after its impact; middle revolutions walk throughout; the last walks until
    /// its impact and then holds for the wind-down.
    /// </summary>
    internal static bool AdvancesDuring(int number, int total, bool impactResolved)
    {
        if (total <= 1)
            return false;

        if (number <= 1)
            return impactResolved;

        return number < total || !impactResolved;
    }
}
