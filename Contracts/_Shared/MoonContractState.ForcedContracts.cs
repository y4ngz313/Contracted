using System.Collections.Generic;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using Y4NGZCompany.RoundSetup;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        // Host-only round-setup debug forces, keyed by level index (RoundSetupContractDebugApi).
        // RefreshAssignments puts them over every roll; a client never holds one, so its table stays
        // the host snapshot.
        private static readonly Dictionary<int, RoundSetupForce<MoonContractType>> ForcedContracts =
            new Dictionary<int, RoundSetupForce<MoonContractType>>();
        private static readonly List<int> ForcedContractKeys = new List<int>();
        // Host: the level indexes whose one-shot force left the store this landing, used at the
        // landing or dropped when the ship left. Their values hold the table entries and the route
        // locks until the next orbit's re-roll, so the lobby's end puts the rolled picks back there too.
        private static readonly List<int> EndedOneShotContractIndices = new List<int>();

        internal static IReadOnlyDictionary<int, RoundSetupForce<MoonContractType>> ForcedContractSlots => ForcedContracts;

        /// <summary>
        /// False once the host's landing has begun loading (StartGame keeps the ship phase until the
        /// doors open): from then on the landed moon keeps its contract and its lock.
        /// </summary>
        internal static bool IsBeforeLanding(StartOfRound start)
            => start.inShipPhase && !start.beganLoadingNewLevel;

        /// <summary>Why <paramref name="contract"/> cannot be forced on <paramref name="level"/>, or null.</summary>
        internal static string GetForcedContractRefusal(SelectableLevel level, MoonContractType contract)
        {
            string interiorPoolFailure = null;
            if (MoonContractForceRule.NeedsInteriorPool(contract))
            {
                RoundManager round = RoundManager.Instance;
                bool built = contract == MoonContractType.BlackoutAudit
                    ? TryBuildBlackoutApprovedDungeonPool(round, level, level, out _, out interiorPoolFailure)
                    : TryBuildShadowRaidApprovedDungeonPool(round, level, level, out _, out interiorPoolFailure);
                if (built)
                    interiorPoolFailure = null;
                else if (contract == MoonContractType.ShadowRaid
                    && AuthoredInteriorPlacementStore.GetConfiguredFlowNames(AuthoredInteriorPlacementKinds.BlacksiteContainer).Count == 0)
                {
                    // Shadow Raid places containers procedurally when no authored BlacksiteContainer flows exist (#1498).
                    interiorPoolFailure = null;
                }
            }

            return MoonContractForceRule.Refusal(
                contract,
                MoonContractCatalog.Get(contract).DisplayName,
                level.PlanetName,
                MoonContractLguBridge.IsContractCapabilityAvailable(contract),
                IsNoContractLevel(level),
                interiorPoolFailure);
        }

        /// <summary>
        /// Host: forces <paramref name="contract"/> on the level at list index <paramref name="index"/>,
        /// puts it over the table at once and sends the snapshot.
        /// </summary>
        internal static void SetForcedContract(int index, MoonContractType contract, bool sticky)
        {
            if (!ForcedContracts.TryGetValue(index, out RoundSetupForce<MoonContractType> slot))
            {
                slot = new RoundSetupForce<MoonContractType>();
                ForcedContracts[index] = slot;
            }

            slot.Set(contract, sticky);
            StartOfRound start = StartOfRound.Instance;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Debug-forced {contract} on {FormatLevelForLog(start.levels[index])} ({(sticky ? "sticky" : "one landing")}).");
            if (Assignments.Count == 0)
            {
                RefreshAssignments("debug contract force", force: true);
                return;
            }

            ApplyForcedContractOverlay(start);
            SendAssignmentSnapshot();
            MoonContractShipMonitor.RefreshCurrent();
        }

        /// <summary>
        /// Host: drops the force on list index <paramref name="index"/>, or every force when it is
        /// negative, and puts each level's rolled contract back where the force went, then sends the
        /// snapshot. At the lobby's end (<paramref name="lobbyEnd"/>) the locks go back too, so do
        /// the levels whose one-shot left the store this landing, and nothing is sent. Returns how
        /// many forces were dropped.
        /// </summary>
        internal static int ClearForcedContracts(int index, bool lobbyEnd)
        {
            ForcedContractKeys.Clear();
            foreach (int key in ForcedContracts.Keys)
            {
                if (index < 0 || key == index)
                    ForcedContractKeys.Add(key);
            }

            for (int i = 0; i < ForcedContractKeys.Count; i++)
                ForcedContracts.Remove(ForcedContractKeys[i]);

            int dropped = ForcedContractKeys.Count;
            MoonContractForceRule.AddEndedOneShotKeys(ForcedContractKeys, lobbyEnd, EndedOneShotContractIndices);
            if (lobbyEnd)
                EndedOneShotContractIndices.Clear();

            StartOfRound start = StartOfRound.Instance;
            if (ForcedContractKeys.Count == 0 || start == null || start.levels == null || Assignments.Count == 0)
                return dropped;

            int[] levelIds = BuildLevelIds(start.levels);
            bool beforeLanding = lobbyEnd || IsBeforeLanding(start);
            int landedIndex = beforeLanding ? -1 : FindLevelIndex(start.currentLevel);
            int seed = RolledAssignmentSeed(start);
            var inputs = new ContractRollInputs();
            for (int i = 0; i < ForcedContractKeys.Count; i++)
            {
                int key = ForcedContractKeys[i];
                if (key < start.levels.Length && start.levels[key] != null)
                    MoonContractForceRule.SetPick(Assignments, LockedAssignments, levelIds, key,
                        PickContractForLevel(start.levels[key], seed, inputs, out _), beforeLanding, landedIndex);
            }

            if (!lobbyEnd)
            {
                SendAssignmentSnapshot();
                MoonContractShipMonitor.RefreshCurrent();
            }

            return dropped;
        }

        /// <summary>
        /// Host, from the StartGame prefix before the round's contract is primed: every force now
        /// belongs to this landing, and the landed level's force is used (a one-shot ends here).
        /// </summary>
        internal static void NoteForcedContractLandingStarted()
        {
            if (ForcedContracts.Count == 0)
                return;

            foreach (RoundSetupForce<MoonContractType> slot in ForcedContracts.Values)
                slot.NoteLandingStarted();

            SelectableLevel level = StartOfRound.Instance?.currentLevel;
            int index = FindLevelIndex(level);
            if (index < 0 || !ForcedContracts.TryGetValue(index, out RoundSetupForce<MoonContractType> landed)
                || !landed.TryUse(out MoonContractType forced))
                return;

            if (!landed.IsSet)
            {
                ForcedContracts.Remove(index);
                NoteEndedOneShot(index);
            }
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Landing on {FormatLevelForLog(level)} with debug-forced {forced}; the table holds {GetContractForLevel(level)}.");
        }

        /// <summary>Host, from the ShipLeave postfix: a one-shot that belonged to this landing ends, and
        /// its level waits for the next orbit's re-roll.</summary>
        internal static void NoteForcedContractShipLeft()
        {
            if (ForcedContracts.Count == 0)
                return;

            ForcedContractKeys.Clear();
            foreach (KeyValuePair<int, RoundSetupForce<MoonContractType>> entry in ForcedContracts)
            {
                entry.Value.NoteShipLeft();
                if (!entry.Value.IsSet)
                    ForcedContractKeys.Add(entry.Key);
            }

            for (int i = 0; i < ForcedContractKeys.Count; i++)
            {
                ForcedContracts.Remove(ForcedContractKeys[i]);
                NoteEndedOneShot(ForcedContractKeys[i]);
            }
        }

        private static void NoteEndedOneShot(int index)
        {
            if (!EndedOneShotContractIndices.Contains(index))
                EndedOneShotContractIndices.Add(index);
        }

        private static void ApplyForcedContractOverlay(StartOfRound start)
        {
            if (ForcedContracts.Count == 0)
                return;

            bool beforeLanding = IsBeforeLanding(start);
            MoonContractForceRule.Overlay(Assignments, LockedAssignments, ForcedContracts, BuildLevelIds(start.levels),
                beforeLanding, beforeLanding ? -1 : FindLevelIndex(start.currentLevel));
        }

        private static int[] BuildLevelIds(SelectableLevel[] levels)
        {
            var ids = new int[levels.Length];
            for (int i = 0; i < levels.Length; i++)
                ids[i] = levels[i] != null ? levels[i].levelID : MoonContractForceRule.NoLevel;
            return ids;
        }
    }
}
