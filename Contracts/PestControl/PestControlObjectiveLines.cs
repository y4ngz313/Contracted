using System.Collections.Generic;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// #1878. The Pest Control card rows as a pure function of what the caller has already
    /// measured: whether the crew has reached the cage, the captured high-water mark, and the
    /// required count. <c>PestControlContract.GetObjectives</c> keeps the state latches and
    /// hands the three values here, so the headless regression suite drives the same row
    /// construction the card consumes.
    ///
    /// Deliberately free of Netcode and engine calls of its own: <see cref="MoonContractObjective"/>
    /// is the only type it shares with the game.
    /// </summary>
    internal static class PestControlObjectiveLines
    {
        /// <summary>#1197. The locate row's key, shared with the pity timer's target read.</summary>
        internal const string LocateKey = "pest.locate";

        /// <summary>The capture row's key. The running count is a volatile payload, so the key stays fixed (#520).</summary>
        internal const string TrapKey = "pest.trap";

        internal static List<MoonContractObjective> Build(bool located, int capturedHighWater, int required)
        {
            int total = PestControlCaptureProgress.ClampRequired(required);

            // The combined action completes only once the cage has caught the required count.
            return new List<MoonContractObjective>
            {
                new MoonContractObjective("Locate the containment cage", located ? 1 : 0, 1, key: LocateKey),
                new MoonContractObjective("Lure a monster onto the platform and drop the cage",
                    PestControlCaptureProgress.ObjectiveComplete(capturedHighWater, required), total, key: TrapKey),
            };
        }
    }
}
