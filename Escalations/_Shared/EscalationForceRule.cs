using System;

namespace Y4NGZCompany.Escalations._Shared
{
    internal enum EscalationForcePhase
    {
        Orbit,
        Round,
        Leaving
    }

    /// <summary>What one escalation kind is doing this round, as the debug force reads it.</summary>
    internal struct EscalationKindStatus
    {
        /// <summary>Selected or scheduled, and not started yet.</summary>
        internal bool Pending;
        /// <summary>Started, spawning, landing or active.</summary>
        internal bool Running;
        /// <summary>Completed (or, for the Congregation, ruined) this round.</summary>
        internal bool Finished;
    }

    /// <summary>The host's facts for one debug force of <see cref="EscalationForceRule.ApplyRefusal"/>.</summary>
    internal struct EscalationForceFacts
    {
        internal bool HasLevel;
        internal bool LevelSpawnsEnemies;
        /// <summary>What the forced kind's install is missing, or null.</summary>
        internal string MissingAssets;
        /// <summary>Blacksite only: the round's contract excludes a raid.</summary>
        internal bool ContractExcluded;
        internal string ContractName;
        /// <summary>Blacksite only: the payload cart was already placed for a round without a raid.</summary>
        internal bool CartPlacedWithoutRaid;
        internal EscalationKindStatus Stranger;
        internal EscalationKindStatus Congregation;
        internal EscalationKindStatus Blacksite;

        internal readonly EscalationKindStatus StatusOf(RuntimeEscalationKind kind)
        {
            switch (kind)
            {
                case RuntimeEscalationKind.Stranger:
                    return Stranger;
                case RuntimeEscalationKind.Congregation:
                    return Congregation;
                case RuntimeEscalationKind.BlacksiteRetrieval:
                    return Blacksite;
                default:
                    return default;
            }
        }
    }

    /// <summary>
    /// The host-only escalation debug force's decisions, free of Unity so rows can run them: which
    /// phase stores an armed kind and which applies it, what refuses a force, which pending kind it
    /// replaces and how its delay is chosen. A forced kind wins over chance, weights, timers and the
    /// config switches; it is refused only when it cannot run at all.
    /// </summary>
    internal static class EscalationForceRule
    {
        internal static readonly RuntimeEscalationKind[] ForceableKinds =
        {
            RuntimeEscalationKind.Stranger,
            RuntimeEscalationKind.Congregation,
            RuntimeEscalationKind.BlacksiteRetrieval
        };

        /// <summary>A kind's enum name, ignoring case and surrounding space. Numbers never parse.</summary>
        internal static bool TryParseKind(string text, out RuntimeEscalationKind kind)
        {
            string name = text?.Trim();
            for (int i = 0; i < ForceableKinds.Length; i++)
            {
                if (string.Equals(ForceableKinds[i].ToString(), name, StringComparison.OrdinalIgnoreCase))
                {
                    kind = ForceableKinds[i];
                    return true;
                }
            }

            kind = RuntimeEscalationKind.None;
            return false;
        }

        /// <summary>
        /// The ship's phase for a debug force. <paramref name="roundEnded"/> holds from the ship
        /// leaving until the next landing starts: the game clears <paramref name="shipIsLeaving"/>
        /// when the round ends, before the ship is back in orbit, and that stretch still counts as
        /// leaving. Doors opening before the ship has landed count as the round.
        /// </summary>
        internal static EscalationForcePhase PhaseOf(bool inShipPhase, bool shipIsLeaving, bool roundEnded)
        {
            if (inShipPhase)
                return EscalationForcePhase.Orbit;
            return shipIsLeaving || roundEnded ? EscalationForcePhase.Leaving : EscalationForcePhase.Round;
        }

        /// <summary>True when Arm stores the kind for the next landing; false when it applies now.</summary>
        internal static bool ArmStores(EscalationForcePhase phase) => phase != EscalationForcePhase.Round;

        /// <summary>Why Fire Now cannot run in this phase, or null during a round.</summary>
        internal static string FireNowRefusal(EscalationForcePhase phase)
        {
            switch (phase)
            {
                case EscalationForcePhase.Orbit:
                    return "The ship is in orbit; use Arm to force an escalation for the next landing.";
                case EscalationForcePhase.Leaving:
                    return "The round is over; use Arm to force an escalation for the next landing.";
                default:
                    return null;
            }
        }

        /// <summary>Why <paramref name="kind"/> cannot be forced into the running round, or null.</summary>
        internal static string ApplyRefusal(RuntimeEscalationKind kind, in EscalationForceFacts facts)
        {
            string title = Title(kind);
            if (!facts.HasLevel)
                return "There is no current moon.";
            if (!facts.LevelSpawnsEnemies)
                return "The current moon spawns no enemies or scrap.";
            if (facts.MissingAssets != null)
                return $"{title} cannot run: {facts.MissingAssets}.";
            if (kind == RuntimeEscalationKind.BlacksiteRetrieval && facts.ContractExcluded)
                return $"{title} cannot run on a {facts.ContractName} round.";
            if (kind == RuntimeEscalationKind.BlacksiteRetrieval && facts.CartPlacedWithoutRaid)
                return $"{title} cannot run: the payload cart was already placed for a round without a raid.";

            if (facts.StatusOf(kind).Finished)
                return $"{title} already finished this round.";
            for (int i = 0; i < ForceableKinds.Length; i++)
            {
                if (facts.StatusOf(ForceableKinds[i]).Running)
                    return $"{Title(ForceableKinds[i])} is already running this round.";
            }

            return null;
        }

        /// <summary>True when forcing <paramref name="kind"/> unschedules <paramref name="other"/>,
        /// a different kind that is selected or scheduled and has not started.</summary>
        internal static bool Replaces(RuntimeEscalationKind kind, RuntimeEscalationKind other, in EscalationForceFacts facts)
        {
            EscalationKindStatus status = facts.StatusOf(other);
            return other != kind && status.Pending && !status.Running;
        }

        /// <summary>The forced delay: <paramref name="requested"/> when it is 0 or more, else a draw
        /// (<paramref name="random01"/>, 0 to 1) inside the kind's own range.</summary>
        internal static float ResolveDelay(float requested, float minDelay, float maxDelay, float random01)
        {
            if (requested >= 0f)
                return requested;

            float t = random01 < 0f ? 0f : random01 > 1f ? 1f : random01;
            return minDelay + (maxDelay - minDelay) * t;
        }

        internal static string Title(RuntimeEscalationKind kind)
        {
            switch (kind)
            {
                case RuntimeEscalationKind.Stranger:
                    return "The Stranger";
                case RuntimeEscalationKind.Congregation:
                    return "The Congregation";
                case RuntimeEscalationKind.BlacksiteRetrieval:
                    return "Blacksite Retrieval";
                default:
                    return "No escalation";
            }
        }
    }
}
