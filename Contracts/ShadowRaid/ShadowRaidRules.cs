using System;

namespace Y4NGZCompany.Contracts.ShadowRaid
{
    internal static class ShadowRaidRules
    {
        internal const string DrillDefaults = "C=30, B=40, A=50, S=60";
        internal const float LatchSeconds = 1.5f;
        internal const float MinimumDropDepth = 0.12f;
        internal const float MaximumDropDepth = 1.85f;
        internal const int PlacementLimit = 4;
        internal const int StockAttemptLimit = 3;

        // Local coordinates relative to the door plane. Vertical distance is from
        // the supporting floor, independent of the height of the drill's pivot.
        internal static bool InsideDropStrip(float across, float depth) =>
            Math.Abs(across) <= 1.12f && depth >= MinimumDropDepth && depth <= MaximumDropDepth;

        internal static bool ValidSupport(float floorDelta, float upwardNormal, bool blocked) =>
            Math.Abs(floorDelta) <= 0.32f && upwardNormal >= 0.75f && !blocked;

        internal static bool CanLatch(bool stocked, bool open, ulong attached, ulong drill) =>
            stocked && !open && attached == 0 && drill != 0;

        internal static bool Breached(bool stocked, bool open, int completion) =>
            stocked && (open || completion > 0);

        internal static string DriveInstruction(bool open, bool recovered) =>
            open || recovered ? "Recover the hard drive" : "Open the cache inside the container";

        internal static bool NeedsShipFallback(bool queued, bool dropshipPresent, float elapsed) =>
            elapsed >= (queued && dropshipPresent ? 45f : 12f);

        internal static bool CanDeliver(bool ready, bool breached, bool recovered, bool lost) =>
            ready && !breached && !recovered && !lost;
    }
}
