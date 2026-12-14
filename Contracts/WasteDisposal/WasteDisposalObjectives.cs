using System.Collections.Generic;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.WasteDisposal
{
    internal enum IncineratorState : byte
    {
        Loading = 0,
        Burning = 1,
        Paused = 2,
        Malfunctioned = 3,
        Complete = 4,
    }

    internal static class WasteDisposalObjectives
    {
        internal static void AppendCycle(List<MoonContractObjective> rows, IncineratorState state,
            bool doorOpen, int staged, int required)
        {
            bool committed = state != IncineratorState.Loading;
            string load = "Load scrap into the incinerator";
            if (!committed && required > 0)
            {
                if (staged >= required)
                    load = doorOpen ? "Close the incinerator door" : "Start the burn cycle";
                else
                    load = doorOpen ? $"Load scrap \u00B7 ${staged}/${required}" : "Open the incinerator door";
            }

            // Output creation can fail and restore the original scrap for another load.
            rows.Add(new MoonContractObjective(load, committed ? 1 : 0, 1, key: "waste.load",
                wakeOnTextChange: true, canReopen: true));
            string burn = state switch
            {
                IncineratorState.Burning => "Wait for the burn to finish",
                IncineratorState.Paused => "Resume the burn cycle",
                IncineratorState.Malfunctioned => "Repair the incinerator",
                _ => "Finish the burn cycle"
            };
            rows.Add(new MoonContractObjective(burn, state == IncineratorState.Complete ? 1 : 0, 1,
                key: "waste.burn", wakeOnTextChange: true));
        }
    }
}
