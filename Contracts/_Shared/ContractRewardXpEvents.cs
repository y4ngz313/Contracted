using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The copies of one contract reward XP award and the rule that sends them: the engine-free half of
    /// <see cref="ContractProgressionEvents.PublishRewardXp"/>, so a .NET suite compiles it.
    /// </summary>
    internal static class ContractRewardXpEvents
    {
        /// <summary>
        /// The return rule of <see cref="ContractProgressionEvents.PublishRewardXp"/>. Off the server (a client of a live
        /// session) nothing is built or sent and the answer is false. On the server or offline every copy
        /// <paramref name="build"/> makes for <paramref name="actionId"/> and <paramref name="amount"/> goes through
        /// <paramref name="send"/>, and the answer is whether there was one: no creditable participant pays nobody.
        /// </summary>
        internal static bool Publish(bool serverOrOffline, string actionId, int amount,
            Func<string, int, List<ContractProgressionEvent>> build, Action<ContractProgressionEvent> send)
        {
            if (!serverOrOffline)
                return false;

            List<ContractProgressionEvent> copies = build(actionId, amount);
            foreach (ContractProgressionEvent copy in copies)
                send(copy);
            return copies.Count > 0;
        }

        /// <summary>
        /// One <see cref="ContractProgressionEventKind.ContractRewardXp"/> copy per attributable participant, each
        /// crew-wide with <paramref name="amount"/> in Count and its own id. Empty when no participant is attributable.
        /// </summary>
        internal static List<ContractProgressionEvent> Build(int schemaVersion, string roundId, string actionId, int amount,
            IEnumerable<ulong> participants, string contractName, string riskLevel)
        {
            var copies = new List<ContractProgressionEvent>();
            foreach (ulong playerClientId in participants)
            {
                if (!ContractProgressionEventIds.IsAttributable(playerClientId))
                    continue;

                copies.Add(new ContractProgressionEvent
                {
                    SchemaVersion = schemaVersion,
                    EventId = ContractProgressionEventIds.ContractRewardXp(roundId, actionId, playerClientId),
                    Kind = ContractProgressionEventKind.ContractRewardXp,
                    PlayerClientId = playerClientId,
                    ContractId = contractName,
                    ContractType = contractName,
                    SourceLabel = "Contract reward",
                    RiskLevel = riskLevel,
                    Count = amount,
                    ContractSucceeded = true,
                    CrewWide = true
                });
            }

            return copies;
        }
    }
}
