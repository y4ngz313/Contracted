using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// #1863 D2: the chainsaw finisher victim's KillPlayer velocity is
/// <c>away * AwaySpeed + up * UpSpeed</c>, with <c>away</c> the horizontal unit direction from
/// Bundy to the victim. Being horizontal, the speed is <see cref="LevelSpeed"/> (~5.50 m/s) for
/// every pair, whatever the height difference, so it always stays at or above BloodVFX's 5 m/s blast
/// threshold: the gib is still a blast but the corpse travels less (was 8 and 4, ~8.9 m/s).
/// </summary>
internal static class BundyFinisherLaunch
{
    internal const float AwaySpeed = 5f;
    internal const float UpSpeed = 2.3f;

    /// <summary>The launch speed: <c>away</c> is a horizontal unit vector, perpendicular to up.</summary>
    internal static float LevelSpeed => (float)Math.Sqrt(AwaySpeed * AwaySpeed + UpSpeed * UpSpeed);
}
