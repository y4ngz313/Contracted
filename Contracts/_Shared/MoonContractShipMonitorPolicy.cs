namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// What the ship monitor does at one refresh, from its inputs alone. Pure BCL, so TerminalCompatibilityRegression
    /// drives the decision <see cref="MoonContractShipMonitor"/> acts on.
    /// </summary>
    internal static class MoonContractShipMonitorPolicy
    {
        internal readonly struct Decision
        {
            /// <summary>Build and write the contract text with the monitor style.</summary>
            internal readonly bool Write;

            /// <summary>Put back the TMP properties the mod captured before its first write.</summary>
            internal readonly bool RestoreStyle;

            /// <summary>Call the game's own route display refresh now.</summary>
            internal readonly bool VanillaRefresh;

            /// <summary>The game's refresh is still owed: the monitor cannot take it yet.</summary>
            internal readonly bool VanillaPending;

            internal Decision(bool write, bool restoreStyle, bool vanillaRefresh, bool vanillaPending)
            {
                Write = write;
                RestoreStyle = restoreStyle;
                VanillaRefresh = vanillaRefresh;
                VanillaPending = vanillaPending;
            }
        }

        /// <summary>
        /// A monitor the setting never allowed a write to is left alone: no style, no text, no game refresh. On a
        /// monitor the mod wrote to, the style comes back at once and the game's refresh follows once. The refresh also
        /// sets and plays the level video and takes the map camera, so it waits while a monitor lease holds the
        /// monitors and while the label is not on screen (the radar view of a landed round); both are re-read each
        /// refresh and the pending refresh runs at the first one where neither holds.
        /// </summary>
        /// <param name="enabled">The Ship Monitor Text setting.</param>
        /// <param name="wroteThisMonitor">The mod wrote to this monitor instance and has not restored it since.</param>
        /// <param name="vanillaPending">An earlier switch-off still owes the game's refresh.</param>
        /// <param name="leaseHolds">A takeover or quota reward screen wins a monitor (QuotaTakeover or QuotaAnnouncement lease).</param>
        /// <param name="labelShown">The monitor label is enabled: the info view, not the radar, a takeover or a CCTV feed.</param>
        internal static Decision Decide(
            bool enabled, bool wroteThisMonitor, bool vanillaPending, bool leaseHolds, bool labelShown)
        {
            if (enabled)
                return new Decision(write: true, restoreStyle: false, vanillaRefresh: false, vanillaPending: false);

            if (!wroteThisMonitor && !vanillaPending)
                return default;

            bool refreshNow = !leaseHolds && labelShown;
            return new Decision(write: false, restoreStyle: wroteThisMonitor, vanillaRefresh: refreshNow, vanillaPending: !refreshNow);
        }
    }
}
