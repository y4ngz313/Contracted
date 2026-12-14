using System;

namespace Y4NGZCompany.Escalations._Shared
{
    /// <summary>What settled a round's escalation before the weights, or <see cref="Roll"/> when
    /// nothing did.</summary>
    internal enum RuntimeEscalationDrawStep
    {
        ArmedForce,
        MoonGate,
        Forced,
        Roll
    }

    /// <summary>The host's escalation switches for one roll.</summary>
    internal struct RuntimeEscalationSwitches
    {
        internal bool StrangerEnabled;
        internal bool StrangerForce;
        internal bool CongregationEnabled;
        internal bool CongregationForce;
        internal bool BlacksiteEnabled;
        internal bool BlacksiteForce;
        /// <summary>The round's contract lets Blacksite Retrieval be scheduled; without it neither
        /// its force nor its weight applies.</summary>
        internal bool BlacksiteContractEligible;
    }

    /// <summary>The configured weights of one roll; the Congregation's is already 0 under a banned weather.</summary>
    internal struct RuntimeEscalationWeights
    {
        internal float None;
        internal float Stranger;
        internal float Congregation;
        internal float Blacksite;
    }

    /// <summary>
    /// The host's once-per-round escalation pick, free of Unity so rows can run it: the forces in
    /// their order, then one weighted draw. The reasons are the text of the
    /// "Runtime escalation selected" line, which log tools read.
    /// </summary>
    internal static class RuntimeEscalationDraw
    {
        /// <summary>
        /// The forces, first match wins: the armed debug force the caller applied, the moon gate
        /// (<paramref name="kind"/> None), then Force Every Round for the Stranger, the Congregation
        /// and Blacksite Retrieval, each only while its kind is enabled and Blacksite only on an
        /// eligible contract (<paramref name="kind"/> that kind, <paramref name="reason"/> "forced").
        /// <see cref="RuntimeEscalationDrawStep.Roll"/> leaves the pick to <see cref="Roll"/>.
        /// </summary>
        internal static RuntimeEscalationDrawStep Forces(bool armedForceApplied, bool levelEligible, in RuntimeEscalationSwitches switches,
            out RuntimeEscalationKind kind, out string reason)
        {
            kind = RuntimeEscalationKind.Unrolled;
            reason = null;
            if (armedForceApplied)
                return RuntimeEscalationDrawStep.ArmedForce;

            if (!levelEligible)
            {
                kind = RuntimeEscalationKind.None;
                return RuntimeEscalationDrawStep.MoonGate;
            }

            if (switches.StrangerEnabled && switches.StrangerForce)
                kind = RuntimeEscalationKind.Stranger;
            else if (switches.CongregationEnabled && switches.CongregationForce)
                kind = RuntimeEscalationKind.Congregation;
            else if (switches.BlacksiteEnabled && switches.BlacksiteForce && switches.BlacksiteContractEligible)
                kind = RuntimeEscalationKind.BlacksiteRetrieval;
            else
                return RuntimeEscalationDrawStep.Roll;

            reason = "forced";
            return RuntimeEscalationDrawStep.Forced;
        }

        /// <summary>
        /// One weighted pick of None, the Stranger, the Congregation and Blacksite Retrieval, in that
        /// order. A disabled kind weighs 0, and Blacksite also without an eligible contract.
        /// <paramref name="random01"/> (0 to 1, both included) is called once, and only when the
        /// weights add up to more than 0. A draw of 1, or one that float rounding carries past the
        /// last band, picks Blacksite while it weighs more than 0, else None.
        /// </summary>
        internal static RuntimeEscalationKind Roll(in RuntimeEscalationSwitches switches, in RuntimeEscalationWeights weights,
            Func<float> random01, out string reason)
        {
            // The sum's order and the strict < comparisons decide the picks at the band edges.
            float noneWeight = weights.None;
            float strangerWeight = switches.StrangerEnabled ? weights.Stranger : 0f;
            float congregationWeight = switches.CongregationEnabled ? weights.Congregation : 0f;
            float blacksiteWeight = switches.BlacksiteEnabled && switches.BlacksiteContractEligible ? weights.Blacksite : 0f;
            float totalWeight = noneWeight + strangerWeight + congregationWeight + blacksiteWeight;
            if (totalWeight <= 0f)
            {
                reason = "all weights zero";
                return RuntimeEscalationKind.None;
            }

            float originalRoll = random01() * totalWeight;
            float roll = originalRoll;
            if (roll < noneWeight)
            {
                reason = RollReason(originalRoll, totalWeight);
                return RuntimeEscalationKind.None;
            }

            roll -= noneWeight;
            if (roll < strangerWeight)
            {
                reason = RollReason(originalRoll, totalWeight);
                return RuntimeEscalationKind.Stranger;
            }

            roll -= strangerWeight;
            if (roll < congregationWeight)
            {
                reason = RollReason(originalRoll, totalWeight);
                return RuntimeEscalationKind.Congregation;
            }

            if (blacksiteWeight > 0f)
            {
                reason = RollReason(originalRoll, totalWeight);
                return RuntimeEscalationKind.BlacksiteRetrieval;
            }

            reason = "Blacksite contract gate";
            return RuntimeEscalationKind.None;
        }

        // Formatted with the current culture; log tools read this text.
        private static string RollReason(float roll, float totalWeight) => $"roll={roll:0.000}/{totalWeight:0.000}";
    }
}
