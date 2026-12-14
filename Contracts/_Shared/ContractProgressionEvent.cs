namespace Y4NGZCompany.Contracts._Shared
{
    public sealed class ContractProgressionEvent
    {
        public int SchemaVersion { get; internal set; }
        public string EventId { get; internal set; }
        public ContractProgressionEventKind Kind { get; internal set; }
        public ulong PlayerClientId { get; internal set; }
        public string ContractId { get; internal set; }
        public string ContractType { get; internal set; }
        public string SourceLabel { get; internal set; }
        public string RiskLevel { get; internal set; }
        public int Count { get; internal set; }
        public float Seconds { get; internal set; }
        public bool ContractSucceeded { get; internal set; }
        /// <summary>
        /// Every player in the round received this same occurrence, so it is a crew award
        /// and not something this player did (<see cref="ContractProgressionEventIds.IsCrewWide"/>).
        /// The host decides it once per occurrence and it rides the wire as a trailing byte, so
        /// every copy on every peer agrees. Additive like the kinds: SchemaVersion stays
        /// 1, an older peer ignores the byte, and a consumer that reads no such property treats
        /// every award as its own. The report hides crew awards; the payout is unchanged.
        /// </summary>
        public bool CrewWide { get; internal set; }
    }
}
