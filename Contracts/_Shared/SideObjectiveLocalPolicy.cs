using System.Collections.Generic;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1614. How a side source this peer reads from its own state (ship power, the CodeRebirth
    /// crashed ship) becomes one card section reading: the same phases and the same one row that
    /// Contract S gives <see cref="ContractHudSideSection"/> for the host-published Wesley objective.
    /// Nothing here is networked; each peer resolves its own escalation state. Unity-free and
    /// Netcode-free: tests/ContractHudPresentationRegression links this file.
    /// </summary>
    internal static class SideObjectiveLocalPolicy
    {
        // Header payloads and completion rows (#1684: headers read FAILURE · SHIP POWER and CRASHED SHIP).
        internal const string ShipPowerTitle = "SHIP POWER";
        internal const string ShipPowerRestoredText = "Power restored";
        internal const string ShipPowerRestoredKey = "shippower.restored";
        /// <summary>Key of the live recover row; the escalation and the HUD's reset-gap fallback must agree.</summary>
        internal const string ShipPowerRecoverKey = "shippower.recover";
        internal const string CrashedShipTitle = "CRASHED SHIP";
        internal const string CrashedShipSearchedText = "Wreckage searched";
        internal const string CrashedShipSearchedKey = "crashship.searched";
        // The rows the escalation states write (the fixture reads them from here, so the copy-style rows see the shipped strings).
        internal const string ShipPowerRecoverFallbackText = "Recover the apparatus";
        internal const string ShipPowerInstallText = "Use exterior socket";
        internal const string CrashedShipSearchText = "Search the wreckage";

        /// <summary>
        /// Not visible, or nothing to do, is Hidden. Otherwise the first objective not yet complete is
        /// the Progress row; with every objective complete the section reads Recovered, its row the
        /// source's completion line, which the section holds only after a Progress it drew.
        /// </summary>
        internal static SideObjectivePhase Resolve(bool visible, IReadOnlyList<MoonContractObjective> objectives,
            string completionText, string completionKey, out MoonContractObjective row)
        {
            row = default;
            if (!visible || objectives == null || objectives.Count == 0)
                return SideObjectivePhase.Hidden;

            for (int i = 0; i < objectives.Count; i++)
            {
                if (!objectives[i].IsComplete)
                {
                    row = objectives[i];
                    return SideObjectivePhase.Progress;
                }
            }

            row = new MoonContractObjective(completionText, 1, 1, key: completionKey);
            return SideObjectivePhase.Recovered;
        }

        /// <summary>
        /// The ship-power emergency shows while landed; in orbit only when a recovery action is
        /// available on the ship; never once the ship is leaving (the #883 battery row's rule).
        /// </summary>
        internal static bool ShipPowerVisible(bool active, bool inShipPhase, bool shipIsLeaving, bool actionable)
            => active && !shipIsLeaving && (!inShipPhase || actionable);

        /// <summary>
        /// The escalation's rows are empty between a run reset and its next update while the
        /// ShipSystems emergency is still live (for example an outage that began in orbit). The HUD
        /// observer then reads the live recover row itself, so a poll in that gap never reads Hidden.
        /// <see cref="Resolve"/> stays the pure rows-to-phase rule.
        /// </summary>
        internal static bool NeedsRecoverFallback(bool emergency, int rowCount) => emergency && rowCount == 0;
    }
}
