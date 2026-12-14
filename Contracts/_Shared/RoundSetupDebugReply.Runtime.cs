using System;

namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class RoundSetupDebugReply
    {
        /// <summary>Null when this peer may change round setup, else the refusal.</summary>
        internal static string AuthorityRefusal(StartOfRound start)
        {
            if (start == null)
                return NotInGame;
            return NetRole.IsServerOrHost(start) ? null : HostOnly;
        }

        /// <summary>Logs a call that threw and answers with its message.</summary>
        internal static string InternalError(string site, Exception exception)
        {
            MoonContractCatchReporter.Report("RoundSetup." + site, $"[RoundSetup] {site} failed", exception, includeStackOnFirst: true);
            return $"refused: internal error: {exception.Message?.TrimEnd('.')}.";
        }
    }
}
