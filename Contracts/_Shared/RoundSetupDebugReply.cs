namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The reply text the round-setup debug APIs share: a changing call answers <c>ok: </c> or
    /// <c>refused: </c> and one sentence, and refuses outside a game and on a client. This part is
    /// free of Unity so rows can link it; the game-facing part is in RoundSetupDebugReply.Runtime.
    /// </summary>
    internal static partial class RoundSetupDebugReply
    {
        internal const string HostOnly = "refused: host only";
        internal const string NotInGame = "refused: not in a game.";

        internal static string Ok(string sentence) => "ok: " + sentence;

        internal static string Refused(string sentence) => "refused: " + sentence;
    }
}
