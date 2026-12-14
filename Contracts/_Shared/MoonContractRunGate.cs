namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Whether the contract runtime pass may run this frame.
    ///
    /// GameNetworkManager.Disconnect's postfix calls MoonContractState.ResetRunState() while
    /// NetworkManager.IsListening is still true, so without this latch the very next
    /// RoundManager.Update postfix would pass its listening guard, re-roll Blacksite ("Runtime
    /// escalation selected") and re-run interior injection on a level that is already being torn
    /// down. IsListening cannot see that case, because at that instant it is still true: the
    /// disconnect is in flight, not finished.
    ///
    /// The rule is here, pure and free of UnityEngine and Harmony, because a Harmony postfix cannot
    /// be pinned without an editor and the ordering is the part worth pinning.
    /// BlacksiteTierTwoThreeRegression links this file and asserts it.
    ///
    /// The latch is process-wide and single-threaded: every writer is a Harmony patch on the Unity
    /// main thread, and every reader is the RoundManager.Update postfix on the same thread.
    /// </summary>
    internal static class MoonContractRunGate
    {
        private static bool _disconnecting;

        /// <summary>True between a disconnect and the next session or round start.</summary>
        internal static bool Disconnecting => _disconnecting;

        /// <summary>Latched by the GameNetworkManager.Disconnect postfix BEFORE it resets the run
        /// state, so no pass between the reset and netcode actually stopping can act on it.</summary>
        internal static void NoteDisconnect() => _disconnecting = true;

        /// <summary>Released by the StartOfRound.Awake prefix (a new session, on every peer), by the
        /// StartOfRound.StartGame prefix (the host's round start) and by the
        /// StartOfRound.SetShipReadyToLand postfix, which every peer runs. A latch that is never
        /// released would disable the contract runtime for the life of the process, so it is released
        /// at every point a new session or round is known to be beginning.</summary>
        internal static void NoteRunStarted() => _disconnecting = false;

        /// <summary>
        /// The whole gate: netcode is listening AND no disconnect is in flight. Both halves are
        /// passed in rather than read, so the rule can be asserted without a session.
        /// </summary>
        internal static bool ShouldRunRuntimePass(bool networkListening, bool disconnecting)
            => networkListening && !disconnecting;
    }
}
