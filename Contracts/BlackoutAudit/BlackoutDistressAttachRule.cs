using System;

namespace Y4NGZCompany.Contracts.BlackoutAudit
{
    /// <summary>
    /// Pure-BCL scheduling rule for attaching cosmetic breaker distress rigs (10-ray wall probe,
    /// sparks, smoke, and loop audio) across frames after <c>BlackoutAudit</c> zone commit (#2226).
    ///
    /// <para>During any frame where <see cref="BlackoutInitTiming.HasWorkInFrame"/> is true
    /// (including the commit frame <c>F</c> itself, even after <see cref="BlackoutInitTiming.End"/>
    /// closed the init report), new distress-rig attachments wait; starting on frame <c>F + 1</c>
    /// (when <c>EnsureBlackoutAudit</c> returns early without calling <c>OpenCall</c>), at most one
    /// pending unrestored breaker zone attaches per frame.</para>
    /// </summary>
    internal static class BlackoutDistressAttachRule
    {
        internal static bool ShouldUpdateInPowerPass(
            bool hasAttachedEffect,
            bool allowImmediateDistressAttach,
            BlackoutInitTiming initMeter,
            int frame)
        {
            if (hasAttachedEffect)
                return true;
            if (!allowImmediateDistressAttach)
                return false;
            return initMeter == null || !initMeter.HasWorkInFrame(frame);
        }

        internal static int SelectNextPendingZoneIndex(
            bool completed,
            bool unsupportedThisRound,
            int zoneCount,
            BlackoutInitTiming initMeter,
            int frame,
            Func<int, bool> isZonePendingAttach)
        {
            if (completed || unsupportedThisRound || zoneCount <= 0 || isZonePendingAttach == null)
                return -1;
            if (initMeter != null && initMeter.HasWorkInFrame(frame))
                return -1;

            for (int i = 0; i < zoneCount; i++)
            {
                if (isZonePendingAttach(i))
                    return i;
            }

            return -1;
        }
    }
}
