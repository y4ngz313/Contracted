using System;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// #1878. The single rule for how many monsters the containment cage must catch. The host
    /// reads the count for the moon's risk tier and replicates it on the trap; every decision
    /// that asks "is the contract met?" (the objective row, the locate pity collector, the CCTV
    /// rig marker, and which progression event a capture publishes) goes through here, so the
    /// regression suite exercises the same rule production runs.
    ///
    /// Deliberately free of Unity and Netcode types so the headless regression suite can link it.
    /// </summary>
    internal static class PestControlCaptureProgress
    {
        internal const int MinRequired = 1;
        internal const int MaxRequired = 8;

        /// <summary>Which progression event a credited cage drop publishes.</summary>
        internal enum CaptureEvent
        {
            /// <summary>A capture that is not the completion beat: repeatable capture credit.</summary>
            Capture,

            /// <summary>The drop that first brings the total to the required count.</summary>
            Completed
        }

        internal static int ClampRequired(int required)
        {
            return Math.Min(MaxRequired, Math.Max(MinRequired, required));
        }

        /// <summary>
        /// The host's replicated count when it has arrived; otherwise the local config's count for
        /// the moon, which only stands in until the trap's value lands.
        /// </summary>
        internal static int ResolveRequired(int replicated, int fallback)
        {
            return replicated > 0 ? ClampRequired(replicated) : ClampRequired(fallback);
        }

        /// <summary>The objective row's progress: the captured total, never past the required count.</summary>
        internal static int ObjectiveComplete(int captured, int required)
        {
            return Math.Min(ClampRequired(required), Math.Max(0, captured));
        }

        internal static bool IsSatisfied(int captured, int required)
        {
            return captured >= ClampRequired(required);
        }

        /// <summary>
        /// A drop completes the contract only when it carries the total from below the required
        /// count to at or above it, so the completion fires exactly once per trap. Every other
        /// credited drop, before or after, is a plain capture.
        /// </summary>
        internal static CaptureEvent Classify(int totalBefore, int totalAfter, int required)
        {
            int clamped = ClampRequired(required);
            return totalBefore < clamped && totalAfter >= clamped
                ? CaptureEvent.Completed
                : CaptureEvent.Capture;
        }
    }
}
