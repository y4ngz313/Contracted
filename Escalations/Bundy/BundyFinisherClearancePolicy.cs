namespace Y4NGZCompany.Escalations.Bundy;

internal static class BundyFinisherClearancePolicy
{
    internal const int VariantCount = 3;
    internal const float BodyRadius = 0.30f;

    internal readonly struct Envelope
    {
        internal readonly float Forward;
        internal readonly float Lateral;
        internal readonly float Top;

        internal Envelope(float forward, float lateral, float top)
        {
            Forward = forward;
            Lateral = lateral;
            Top = top;
        }
    }

    // #1746 SP7, PAIR-FK-FINDINGS.md section 3: shipped victim clips up to the kill.
    // Travel is beyond the victim pin in metres; negative X is Bundy's left.
    // Re-measure these envelopes when the clips change. ChainsawFinisherActionId maps
    // body0 = NeckSlash, body1 = SawMiddle, body2 = StabLift.
    internal static Envelope GetEnvelope(int bodyIndex)
    {
        return bodyIndex switch
        {
            0 => new Envelope(1.08f, -0.43f, 2.09f),
            1 => new Envelope(1.39f, -0.13f, 2.12f),
            _ => new Envelope(2.11f, -0.34f, 3.41f)
        };
    }

    internal static int SelectVariant(int preferred, bool[] fits)
    {
        if (preferred >= 0 && preferred < VariantCount && fits[preferred])
            return preferred;

        // Body-index order is ascending forward travel, not the no-repeat selection order.
        for (int bodyIndex = 0; bodyIndex < VariantCount; bodyIndex++)
        {
            if (fits[bodyIndex])
                return bodyIndex;
        }

        return -1;
    }

    // Selection never refuses: the entry gate is the only refusal point.
    internal static int ResolveBeginVariant(int preferred, bool[] fits, bool fitsCurrent)
    {
        if (!fitsCurrent)
            return preferred;

        int selected = SelectVariant(preferred, fits);
        return selected >= 0 ? selected : preferred;
    }
}
