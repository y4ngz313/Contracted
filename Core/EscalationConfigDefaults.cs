namespace Y4NGZCompany.Core
{
    /// <summary>
    /// The default [Escalations] selection weights and the Congregation switch: the one place the
    /// bootstrap's bindings and the schema migration both read. With Congregation disabled by
    /// default, <see cref="NoneWeight"/> (0.90) weighs against Stranger (0.05) and Blacksite
    /// Retrieval (0.05) for a total of 1.00, so 10% of landings escalate (5% each). Enabling
    /// Congregation adds its 0.05 weight (total 1.05, ~14.3% of landings escalate).
    /// </summary>
    internal static class EscalationConfigDefaults
    {
        internal const float NoneWeight = 0.90f;
        internal const float StrangerChance = 0.05f;
        internal const float BlacksiteRetrievalChance = 0.05f;
        internal const float CongregationChance = 0.05f;
        internal const bool CongregationEnabled = false;
    }
}
