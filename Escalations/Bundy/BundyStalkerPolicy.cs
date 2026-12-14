namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// What a kill does to the Stranger: only the Pest Control rig kills him, every other kill is the full
/// knockdown, and a kill that lands during a paired finisher or on a dead body changes nothing.
/// </summary>
internal enum BundyKillOutcome { Die, KnockDown, Ignore }

/// <summary>
/// The Stranger's stalker rules as pure decisions, with no Unity and no Netcode types, so the headless
/// regression fixture links this file directly. The host applies the answers; the clients follow.
/// </summary>
internal static class BundyStalkerPolicy
{
    /// <summary>
    /// A dead Stranger ignores every kill; the rig's mark kills him; a kill during a paired finisher is ignored
    /// so the finisher completes; any other kill is the full knockdown.
    /// </summary>
    internal static BundyKillOutcome DecideKill(bool rigCaptured, bool pairedAction, bool alreadyDead)
    {
        if (alreadyDead)
        {
            return BundyKillOutcome.Ignore;
        }

        if (rigCaptured)
        {
            return BundyKillOutcome.Die;
        }

        return pairedAction ? BundyKillOutcome.Ignore : BundyKillOutcome.KnockDown;
    }

    /// <summary>
    /// The rig's zap is never refused. A stun grenade or zap gun is refused during the immunity after he
    /// rises, a paired finisher, a knockdown, a sprint-arrival attack chain and a portal sequence.
    /// </summary>
    internal static bool AcceptStun(bool fromRig, bool immunityActive, bool pairedAction, bool knockdownActive, bool sprintArrivalActive, bool portalActive)
    {
        return fromRig || !(immunityActive || pairedAction || knockdownActive || sprintArrivalActive || portalActive);
    }
}
