using UnityEngine;

namespace Y4NGZCompany.Contracts._Shared
{
    internal enum MoonContractObjectiveKind
    {
        Action,
        Status
    }

    internal readonly struct MoonContractObjective
    {
        /// <summary>
        /// #1684. <see cref="Key"/> of the shared closing row every contract ends on
        /// (MoonContractState.GetObjectives). It lives here, on the engine-free row type, so the card's step-sound
        /// rule (ContractHudRowFeedback.IsReturnRow) and its headless fixture read the same value.
        /// </summary>
        internal const string ReturnObjectiveKey = "contract.return";

        internal readonly string Text;
        internal readonly int Complete;
        internal readonly int Total;
        internal readonly bool Failed;
        internal readonly MoonContractObjectiveKind Kind;

        /// <summary>
        /// Stable identity for HUD change detection, independent of the display text.
        /// Null falls back to <see cref="Text"/>, which is correct for objectives whose
        /// wording only changes when their meaning changes. Objectives whose text embeds
        /// a volatile payload (countdown timers, running totals) must pass an explicit
        /// key so the HUD does not treat every tick as a new objective (#520).
        /// </summary>
        internal readonly string Key;

        /// <summary>
        /// Marks an escalation condition that is immediately fatal rather than merely
        /// hazardous; the HUD renders lethal sections in the danger tier (#520).
        /// </summary>
        internal readonly bool Lethal;

        /// <summary>
        /// #1076: the failure was the objective LEAVING the moon in someone else's hands, not
        /// something the crew can still act on. Only meaningful beside <see cref="Failed"/>:
        /// ContractHUDManager.FormatObjectiveLine renders a failed-and-lost row in the dim tier
        /// instead of the danger tier, because a danger tint reads as "do something about this"
        /// and there is nothing left to do.
        /// </summary>
        internal readonly bool Lost;

        // A different instruction can wake the card without changing the step's identity.
        // Timers leave this off. A reversible action must also opt out of completion pinning.
        internal readonly bool WakeOnTextChange;
        internal readonly bool CanReopen;

        internal MoonContractObjective(
            string text,
            int complete,
            int total,
            bool failed = false,
            MoonContractObjectiveKind kind = MoonContractObjectiveKind.Action,
            string key = null,
            bool lethal = false,
            bool lost = false,
            bool wakeOnTextChange = false,
            bool canReopen = false)
        {
            Text = text;
            Complete = Mathf.Clamp(complete, 0, Mathf.Max(total, 0));
            Total = Mathf.Max(total, 0);
            Failed = failed;
            Kind = kind;
            Key = key;
            Lethal = lethal;
            Lost = lost;
            WakeOnTextChange = wakeOnTextChange;
            CanReopen = canReopen;
        }

        internal bool IsComplete => !Failed && (Total <= 0 || Complete >= Total);
        internal bool IsFailed => Failed;

        /// <summary>The identity the semantic signature is computed from.</summary>
        internal string SignatureKey => Key ?? Text ?? string.Empty;
    }
}
