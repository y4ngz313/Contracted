using System;
using BepInEx.Logging;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Warnings for Contracted's named-message channels: a message dropped, a read that threw, a
    /// replay the host never answered. Each helper decides, gates (once per session per channel
    /// and reason, or once per round for a give-up) and writes through the caller's logger.
    /// Depends on nothing but BepInEx logging and <see cref="LogGate"/> so a test can link this file.
    /// </summary>
    internal static class ContractMessageDrops
    {
        private const string VersionHint =
            "the host and clients may run different Contracted versions; install the same version on host and clients";

        /// <summary>Returns <c>received == expected</c>; a mismatch warns once per session per channel naming both schema numbers.</summary>
        internal static bool SchemaMatches(ManualLogSource log, string channel, int received, int expected, ulong sender)
        {
            if (received == expected)
                return true;

            if (log != null && LogGate.Once("Contracted.Net." + channel + ".schema", LogScope.Session))
            {
                log.LogWarning(
                    $"[MoonContracts.{channel}] Dropped a message from client {sender}: schema {received}, this build reads schema {expected}; "
                    + $"messages with that schema are ignored; {VersionHint}.");
            }

            return false;
        }

        /// <summary>Warns once per session per channel and reason that a message was dropped; <paramref name="detail"/> names sender, length and values.</summary>
        internal static void Dropped(ManualLogSource log, string channel, string reason, string detail)
        {
            if (log != null && LogGate.Once("Contracted.Net." + channel + "." + reason, LogScope.Session))
                log.LogWarning($"[MoonContracts.{channel}] Dropped a message ({reason}): {detail}; {VersionHint}.");
        }

        /// <summary>Warns once per session per channel and <paramref name="what"/> that reading a message threw; the message is ignored.</summary>
        internal static void ReadFailed(ManualLogSource log, string channel, string what, ulong sender, Exception exception)
        {
            if (log != null && LogGate.Once("Contracted.Net." + channel + "." + what, LogScope.Session))
            {
                log.LogWarning(
                    $"[MoonContracts.{channel}] {what} from client {sender}: {exception.GetType().Name}: {exception.Message}; "
                    + $"that message is ignored; {VersionHint}.");
            }
        }

        /// <summary>Warns once per round that a client stopped asking the host for <paramref name="what"/> after <paramref name="requests"/> unanswered requests.</summary>
        internal static void ReplayGaveUp(ManualLogSource log, string channel, string what, int requests, string roundId)
        {
            if (log != null && LogGate.Once("Contracted.Net." + channel + ".replayGaveUp." + roundId))
            {
                log.LogWarning(
                    $"[MoonContracts.{channel}] Gave up asking the host for {what} of round '{roundId}' after {requests} request(s) with no answer; "
                    + $"this client may miss what happened earlier in the round; {VersionHint}.");
            }
        }
    }
}
