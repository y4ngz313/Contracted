namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// #1702 S11 D4: which BloodFX gib kind a chainsaw finisher variant asks for, given the kinds the
/// host currently authorizes for <c>Bundy.Chainsaw</c> (bit <c>1 &lt;&lt; kind</c>).
/// </summary>
internal static class BundyFinisherGibKind
{
    internal const int None = 0;
    internal const int Full = 1;
    internal const int Partial = 2;
    internal const int Split = 3;
    internal const int Tear = 4;
    internal const int Spill = 5;

    // Kinds 1..5 except Tear: BloodFX's Tear needs the Eyeless Dog's jaw pin and is never asked for.
    private const int SelectableKinds = (1 << Full) | (1 << Partial) | (1 << Split) | (1 << Spill);

    /// <summary>NeckSlash takes the whole body, SawMiddle cuts it in two, StabLift opens it.</summary>
    internal static int Preferred(int bodyIndex)
    {
        switch (bodyIndex <= 0 ? 0 : bodyIndex >= 2 ? 2 : bodyIndex)
        {
            case 0: return Full;
            case 1: return Split;
            default: return Partial;
        }
    }

    internal static int Select(int bodyIndex, int authorizedMask)
    {
        int mask = authorizedMask & SelectableKinds;
        if (mask == 0)
            return None;

        int preferred = Preferred(bodyIndex);
        if ((mask & (1 << preferred)) != 0)
            return preferred;

        // One authorized kind is the legacy single configured kind (Creature Mod under an old host).
        if ((mask & (mask - 1)) == 0)
            return LowestKind(mask);

        return (mask & (1 << Full)) != 0 ? Full : LowestKind(mask);
    }

    private static int LowestKind(int mask)
    {
        for (int kind = Full; kind <= Spill; kind++)
        {
            if ((mask & (1 << kind)) != 0)
                return kind;
        }

        return None;
    }
}
