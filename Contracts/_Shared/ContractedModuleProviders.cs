using System;
using System.Collections.Generic;
using System.Linq;
using Y4NGZCore.Modules;
using Y4NGZCore.Modules.Objectives;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Registers Contracted's moon-assignment directory, contract catalogue and world-noise
    /// listener with Y4NGZCore, so no other assembly names a Contracted type. Called once from
    /// <c>ContractsBootstrap.Initialize</c>.
    /// </summary>
    internal static class ContractedModuleProviders
    {
        /// <summary>Idempotent: a second call does nothing.</summary>
        internal static void EnsureRegistered()
        {
            if (_assignments != null)
                return;

            _assignments = new MoonAssignmentDirectoryAdapter();

            // The world-noise listener registers with Contracted because it *is* an escalation's
            // perception: the publishers (ship battery, CCTV station, the vanilla patch sites)
            // know only the stable kind IDs, and this is the only thing in the profile that acts
            // on them.
            Escalations.Bundy.BundyEnvironmentalNoiseAdapter.EnsureRegistered();

            // The quota milestone owner has to enumerate every contract type to answer "is this
            // one gated?", and MoonContractType is ours. It reads this catalogue instead of the
            // enum, so it never names a Contracted type.
            _contractCatalog = BuildContractCatalog;
            QuotaUnlockCatalogs.Register(QuotaUnlockCategories.Assignment, _contractCatalog);

            // The terminal reads each moon's assignment through this capability, so it never
            // names a Contracted type.
            ModuleCapabilityRegistry.Register(ModuleCapabilities.MoonAssignments, _assignments);
        }

        private static MoonAssignmentDirectoryAdapter _assignments;

        /// <summary>
        /// The assignment table, projected onto the neutral DTO.
        ///
        /// <para>Each lookup gathers the presentation strings in one pass rather than one call per
        /// field.
        /// <see cref="MoonAssignmentPresentation.HasContent"/> decides "has an assignment", so a
        /// moon the producer knows nothing about reports false rather than a struct full of
        /// empty strings the consumer would have to test field by field.</para>
        ///
        /// <para><see cref="MoonAssignmentPresentation.NoAssignment"/> is true exactly for a
        /// <see cref="MoonContractType.None"/> assignment: the Salvage entry, and the "-" a
        /// no-contract moon shows (<see cref="MoonContractState.PresentsNoContract"/> is a None
        /// assignment by definition). A real contract locked on a no-contract moon still shows,
        /// so it is false there.</para>
        /// </summary>
        private sealed class MoonAssignmentDirectoryAdapter : IMoonAssignmentDirectory
        {
            public void RefreshAssignments(string reason) =>
                MoonContractState.RefreshAssignments(reason);

            public bool TryGetByLevelIndex(int levelIndex, out MoonAssignmentPresentation presentation)
            {
                presentation = new MoonAssignmentPresentation(
                    MoonContractState.GetDisplayNameForLevel(levelIndex),
                    MoonContractState.GetShortNameForLevel(levelIndex),
                    MoonContractState.GetPresentationForLevel(levelIndex).Title,
                    MoonContractState.GetGameplayDescriptionForLevel(levelIndex),
                    MoonContractState.GetGameplayDescriptionForLevel(levelIndex),
                    MoonContractState.GetPresentationForLevel(levelIndex).Art,
                    MoonContractState.GetContractEffectSummaryForLevel(levelIndex, ContractEffectDirection.Reward),
                    MoonContractState.GetContractEffectSummaryForLevel(levelIndex, ContractEffectDirection.Penalty),
                    noAssignment: MoonContractState.GetContractForLevel(levelIndex) == MoonContractType.None);
                return presentation.HasContent;
            }

            public bool TryGetByLevelId(int levelId, out MoonAssignmentPresentation presentation)
            {
                presentation = new MoonAssignmentPresentation(
                    MoonContractState.GetDisplayNameForLevelId(levelId),
                    MoonContractState.GetShortNameForLevelId(levelId),
                    MoonContractState.GetPresentationForLevelId(levelId).Title,
                    MoonContractState.GetGameplayDescriptionForLevelId(levelId),
                    MoonContractState.GetGameplayDescriptionForLevelId(levelId),
                    MoonContractState.GetPresentationForLevelId(levelId).Art,
                    MoonContractState.GetContractEffectSummaryForLevelId(levelId, ContractEffectDirection.Reward),
                    MoonContractState.GetContractEffectSummaryForLevelId(levelId, ContractEffectDirection.Penalty),
                    noAssignment: MoonContractState.GetContractForLevelId(levelId) == MoonContractType.None);
                return presentation.HasContent;
            }

            public bool LockByLevelIndex(int levelIndex, string reason) =>
                MoonContractState.LockContractForLevel(levelIndex, reason);

            public bool LockByLevelId(int levelId, string reason) =>
                MoonContractState.LockContractForLevelId(levelId, reason);
        }

        private static Func<IReadOnlyList<string>> _contractCatalog;

        /// <summary>
        /// Every contract type that exists, as the stable strings the milestone configuration
        /// uses — the enum member names, which is what players type into
        /// <c>UnlockContracts</c>. <see cref="MoonContractType.None"/> is excluded: it is the
        /// absence of a contract and is never gateable.
        /// </summary>
        private static IReadOnlyList<string> BuildContractCatalog() =>
            Enum.GetValues(typeof(MoonContractType))
                .Cast<MoonContractType>()
                .Where(type => type != MoonContractType.None)
                .Select(type => type.ToString())
                .ToArray();
    }
}
