using System;
using System.Collections.Generic;
using Unity.Netcode;

using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Diagnostics;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static readonly Dictionary<int, MoonContractType> Assignments =
            new Dictionary<int, MoonContractType>();
        private static readonly Dictionary<int, MoonContractType> LockedAssignments =
            new Dictionary<int, MoonContractType>();

        /// <summary>Previous roll, kept so the "Refreshed assignments" line can be
        /// Info only when the assignment set actually moved. Reused, never re-allocated.</summary>
        private static readonly Dictionary<int, MoonContractType> PreviousAssignments =
            new Dictionary<int, MoonContractType>();

        private static int _assignmentCycleKey = int.MinValue;
        private static int _assignmentSeed = int.MinValue;

        /// <summary>
        /// From the StartOfRound.Awake prefix, before anything of the new lobby reads the table: the
        /// table, its route locks, its rolled effect packages and the roll keys belonged to the last
        /// lobby. The host's first read then rolls afresh, and a client reads None until the host's
        /// snapshot arrives. The run reset's round guard goes too, so a first round on the last round's
        /// seed and level (a weekly challenge moon) still resets at its end.
        /// </summary>
        internal static void ResetLobbyState()
        {
            Assignments.Clear();
            LockedAssignments.Clear();
            EffectRolls.Clear();
            _landedEffectRollKey = -1;
            _assignmentCycleKey = int.MinValue;
            _assignmentSeed = int.MinValue;
            ClearHostApprovedFlows();
            ReleaseRunResetGuard();
        }

        internal static void RefreshAssignments(string reason, bool force = false, bool clearLocks = false)
        {
            TryRegisterAssignmentSnapshotHandler();
            var start = StartOfRound.Instance;
            if (start == null || start.levels == null)
                return;

            // Connected clients never roll locally: the host snapshot
            // (OnAssignmentSnapshot) is authoritative. A local roll would use this
            // machine's own map seed, quota state, and unsynced weight config, so the
            // terminal could list a contract the host never assigned — and the host's
            // next snapshot would silently replace it after routing.
            if (IsAssignmentAuthorityRemote())
                return;

            int cycleKey = BuildCycleKey(start);
            if (!force && Assignments.Count > 0)
            {
                if (!start.inShipPhase)
                    return;
                if (_assignmentCycleKey == cycleKey)
                    return;
            }

            // Locked (routed-to) contracts survive re-rolls so the contract the
            // terminal listed at route time is still the one active on landing,
            // even though the cycle key shifts with quota/day state and the map
            // seed changes at StartGame. Locks are wiped when a new orbit begins
            // (clearLocks, from SetShipReadyToLand) and with the lobby (ResetLobbyState).
            if (clearLocks)
            {
                _landedEffectRollKey = -1;
                LockedAssignments.Clear();
                EndedOneShotContractIndices.Clear();
            }

            PreviousAssignments.Clear();
            foreach (var entry in Assignments)
                PreviousAssignments[entry.Key] = entry.Value;

            Assignments.Clear();
            _assignmentCycleKey = cycleKey;
            _assignmentSeed = BuildAssignmentSeed(start, cycleKey);
            var inputs = new ContractRollInputs();
            try
            {
                ValidateContractLists(start, inputs);
            }
            catch (Exception ex)
            {
                if (LogGate.Once("Contracted.Config.validateFailed", LogScope.Session))
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Config] Allow/deny list check threw {ex.GetType().Name}: {ex.Message}; the allow/deny lists are not checked on this re-roll; later failures are not logged; "
                        + "the contract roll is unaffected, so check the Contracted allow/deny list spelling by hand.");
                }
            }

            Dictionary<int, string> noneReasons = null;
            for (int i = 0; i < start.levels.Length; i++)
            {
                var level = start.levels[i];
                if (level == null)
                    continue;

                MoonContractType contract = PickContractForLevel(level, _assignmentSeed, inputs, out string noneReason);
                if (noneReason != null)
                    (noneReasons ??= new Dictionary<int, string>())[i] = noneReason;
                Assignments[i] = contract;

                if (CanUseLevelIdAlias(start, i, level) && !Assignments.ContainsKey(level.levelID))
                    Assignments[level.levelID] = contract;
            }

            // Keep Assignments in agreement with surviving locks so snapshots,
            // logs, and direct Assignments readers all report the locked value.
            foreach (var locked in LockedAssignments)
                Assignments[locked.Key] = locked.Value;
            ApplyForcedContractOverlay(start);
            DropUnheldEffectRolls();

            // A re-roll that lands on the same assignment set is not news. The terminal catalogue
            // drives this on every render, so the unchanged case is Debug and only a real change is Info.
            string refreshed = $"[MoonContracts] Refreshed assignments ({reason}, cycle={cycleKey}, seed={_assignmentSeed}, mapSeed={start.randomMapSeed}).";
            if (AssignmentsChangedFromPrevious())
                ContractsBootstrap.Log?.LogInfo(refreshed);
            else
                ContractsBootstrap.Log?.LogDebug(refreshed);
            LogAssignmentSnapshot(start, reason, noneReasons);
            if (NetworkManager.Singleton?.IsServer == true)
                SendAssignmentSnapshot();
            MoonContractShipMonitor.RefreshCurrent();
        }

        private static bool AssignmentsChangedFromPrevious()
        {
            if (PreviousAssignments.Count != Assignments.Count)
                return true;

            foreach (var entry in Assignments)
            {
                if (!PreviousAssignments.TryGetValue(entry.Key, out MoonContractType previous) || previous != entry.Value)
                    return true;
            }

            return false;
        }

        private static void LogAssignmentSnapshot(StartOfRound start, string reason, Dictionary<int, string> noneReasons)
        {
            if (start?.levels == null)
                return;

            var entries = new List<string>();
            for (int i = 0; i < start.levels.Length; i++)
            {
                SelectableLevel level = start.levels[i];
                if (level == null)
                    continue;

                Assignments.TryGetValue(i, out MoonContractType contract);
                if (contract != MoonContractType.None || ReferenceEquals(level, start.currentLevel))
                {
                    string noneReason = null;
                    bool hasReason = contract == MoonContractType.None && noneReasons != null && noneReasons.TryGetValue(i, out noneReason);
                    entries.Add($"{i}:{FormatLevelForLog(level)}={contract}{(hasReason ? "(" + noneReason + ")" : string.Empty)}");
                }
            }

            string activeAssignments = entries.Count > 0
                ? string.Join("; ", entries)
                : "no non-salvage assignments";

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Assignment snapshot ({reason}): {GetCurrentContractDebugContext()}; assignments={activeAssignments}");
        }

        internal static MoonContractType GetCurrentContract()
        {
            var start = StartOfRound.Instance;
            if (start == null || start.currentLevel == null)
                return MoonContractType.None;
            return GetContractForLevel(start.currentLevel);
        }

        /// <summary>
        /// Is this peer's reading of the round's contract final, as opposed to merely
        /// untold? <see cref="GetCurrentContract"/> returns <see cref="MoonContractType.None"/> for
        /// both "this round has no contract" and "this machine has not been told yet", and a caller
        /// that may commit something on a no-contract round (Blacksite's selection gate) has to
        /// tell them apart.
        ///
        /// The answer is read from the two dictionaries <see cref="GetContractForLevel"/> already
        /// reads, so it can never disagree with the value that method returns and no new state is
        /// introduced. A peer that receives assignments from the host
        /// (<see cref="IsAssignmentAuthorityRemote"/>) is resolved only once the host snapshot has
        /// covered the current level - that snapshot is exactly what fills these dictionaries on a
        /// client, and a late joiner therefore reads false until it arrives. The host and solo play
        /// roll the table themselves (GetContractForLevel falls back to a local roll), so a current
        /// level is by itself enough there.
        /// </summary>
        internal static bool IsCurrentContractResolved()
        {
            var start = StartOfRound.Instance;
            SelectableLevel level = start?.currentLevel;
            if (level == null)
                return false;

            int key = GetAssignmentKey(level);
            if (key >= 0 && (LockedAssignments.ContainsKey(key) || Assignments.ContainsKey(key)))
                return true;

            return !IsAssignmentAuthorityRemote();
        }

        internal static MoonContractType GetContractForLevel(int levelIndex)
        {
            var start = StartOfRound.Instance;
            if (start == null || start.levels == null || levelIndex < 0 || levelIndex >= start.levels.Length)
                return MoonContractType.None;
            return GetContractForLevel(start.levels[levelIndex]);
        }

        internal static MoonContractType GetContractForLevelId(int levelId)
        {
            SelectableLevel level = FindLevelById(levelId);
            if (level != null)
                return GetContractForLevel(level);

            if (Assignments.Count == 0)
                RefreshAssignments("lazy level id lookup", force: true);

            if (Assignments.TryGetValue(levelId, out var assigned))
                return assigned;

            return MoonContractType.None;
        }

        internal static MoonContractType GetContractForLevel(SelectableLevel level)
        {
            if (level == null)
                return MoonContractType.None;

            if (Assignments.Count == 0)
                RefreshAssignments("lazy init", force: true);

            int key = GetAssignmentKey(level);
            if (key >= 0 && LockedAssignments.TryGetValue(key, out var locked))
                return locked;

            if (key >= 0 && Assignments.TryGetValue(key, out var assigned))
                return assigned;

            // Clients must not invent a contract for a level the host snapshot did not
            // cover; an ad-hoc local roll here can disagree with the host every frame.
            if (IsAssignmentAuthorityRemote())
                return MoonContractType.None;

            return PickContractForLevel(level, RolledAssignmentSeed(StartOfRound.Instance), new ContractRollInputs(), out _);
        }

        private static int RolledAssignmentSeed(StartOfRound start)
            => _assignmentSeed != int.MinValue ? _assignmentSeed : BuildAssignmentSeed(start, BuildCycleKey(start));

        // True on machines that receive assignments from the host instead of rolling
        // them: any connected non-server peer. Solo play and hosting both run the
        // embedded server, so this is false there.
        private static bool IsAssignmentAuthorityRemote()
        {
            NetworkManager network = NetworkManager.Singleton;
            return network != null && network.IsListening && !network.IsServer;
        }

        internal static bool LockContractForLevel(int levelIndex, string reason)
        {
            var start = StartOfRound.Instance;
            if (start == null || start.levels == null || levelIndex < 0 || levelIndex >= start.levels.Length)
                return false;

            return LockContractForLevel(start.levels[levelIndex], reason, $"levelIndex={levelIndex}");
        }

        internal static bool LockContractForLevelId(int levelId, string reason)
        {
            SelectableLevel level = FindLevelById(levelId);
            if (level == null)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Could not lock contract for levelId={levelId}; level was not found ({reason}).");
                return false;
            }

            return LockContractForLevel(level, reason, $"levelId={levelId}");
        }

        private static bool LockContractForLevel(SelectableLevel level, string reason, string source)
        {
            if (level == null)
                return false;

            int key = GetAssignmentKey(level);
            if (key < 0)
                return false;

            MoonContractType contract = GetContractForLevel(level);
            Assignments[key] = contract;
            LockedAssignments[key] = contract;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Locked contract for {FormatLevelForLog(level)} at key={key}: {contract} ({source}; {reason}).");
            return true;
        }

        /// <summary>True while a route lock holds the level's contract.</summary>
        internal static bool IsContractLocked(SelectableLevel level)
        {
            int key = GetAssignmentKey(level);
            return key >= 0 && LockedAssignments.ContainsKey(key);
        }

        /// <summary>
        /// The host's "this moon never takes a contract" verdict. A peer that takes its
        /// assignments from the host reads the verdict the host computed for the level's snapshot row;
        /// the host, solo play and a client before that row arrives use this machine's own rule, the
        /// special-moon half of <see cref="CanReceiveContract"/>. False for null. LethalCCTV's
        /// ContractsBridge reflects this method by name.
        /// </summary>
        public static bool IsNoContractLevel(SelectableLevel level)
        {
            if (level == null)
                return false;

            if (HostNoContractVerdicts.TryGetRemoteVerdict(IsAssignmentAuthorityRemote(), FindLevelIndex(level), level.levelID, out bool hostVerdict))
                return hostVerdict;

            return IsNoContractLevelLocally(level);
        }

        /// <summary>
        /// True when the level shows <see cref="MoonContractNoContractRule.Label"/> instead of a
        /// contract: a None assignment on a no-contract moon. A real assignment always shows.
        /// </summary>
        internal static bool PresentsNoContract(SelectableLevel level)
        {
            return level != null
                && GetContractForLevel(level) == MoonContractType.None
                && IsNoContractLevel(level);
        }

        /// <summary>The level's assignment as every surface shows it.</summary>
        internal static MoonContractDefinition GetPresentationForLevel(SelectableLevel level)
        {
            MoonContractType contract = GetContractForLevel(level);
            return MoonContractNoContractRule.Present(contract, contract == MoonContractType.None && IsNoContractLevel(level));
        }

        internal static MoonContractDefinition GetPresentationForLevel(int levelIndex)
        {
            var start = StartOfRound.Instance;
            if (start == null || start.levels == null || levelIndex < 0 || levelIndex >= start.levels.Length)
                return MoonContractCatalog.Get(MoonContractType.None);

            return GetPresentationForLevel(start.levels[levelIndex]);
        }

        internal static MoonContractDefinition GetPresentationForLevelId(int levelId)
        {
            SelectableLevel level = FindLevelById(levelId);
            if (level != null)
                return GetPresentationForLevel(level);

            return MoonContractCatalog.Get(GetContractForLevelId(levelId));
        }

        internal static string GetDisplayNameForLevel(int levelIndex)
        {
            return GetPresentationForLevel(levelIndex).DisplayName;
        }

        internal static string GetDisplayNameForLevelId(int levelId)
        {
            return GetPresentationForLevelId(levelId).DisplayName;
        }

        internal static string GetDisplayNameForLevel(SelectableLevel level)
        {
            return GetPresentationForLevel(level).DisplayName;
        }

        internal static string GetShortNameForLevel(int levelIndex)
        {
            return GetPresentationForLevel(levelIndex).ShortName;
        }

        internal static string GetShortNameForLevelId(int levelId)
        {
            return GetPresentationForLevelId(levelId).ShortName;
        }

        internal static string GetShortNameForLevel(SelectableLevel level)
        {
            return GetPresentationForLevel(level).ShortName;
        }

        internal static string GetGameplayDescriptionForLevel(int levelIndex)
        {
            return GetPresentationForLevel(levelIndex).GameplayDescription;
        }

        internal static string GetGameplayDescriptionForLevelId(int levelId)
        {
            return GetPresentationForLevelId(levelId).GameplayDescription;
        }

        /// <summary>
        /// Replaces an unsupported active directive with Salvage before round-end evaluation.
        /// Callers must prove the expected contract still owns the current moon so an
        /// asynchronous placement failure cannot overwrite a newer route.
        /// </summary>
        internal static bool DisableCurrentContractForRound(MoonContractType expectedContract, string reason)
        {
            SelectableLevel level = StartOfRound.Instance?.currentLevel;
            if (level == null || GetContractForLevel(level) != expectedContract)
                return false;

            ClearCurrentAssignmentForRound(level);

            _nextAssignmentSnapshotAt = 0f;
            MoonContractRoundEndState.ClearRoundStartContractSnapshot($"{expectedContract} unsupported");
            MoonContractShipMonitor.RefreshCurrent();

            // The contract card reveals on landing, which is before an asynchronous placement
            // resolver can report failure. Without this the HUD keeps showing the cancelled
            // directive and its objectives — "RIG THE TRAP" for a trap that never spawned. The
            // reveal path re-reads the current contract, and RefreshAssignments cannot re-roll
            // mid-round (it returns early once assignments exist and the ship has landed), so
            // this cannot resurrect the contract we just disabled.
            ContractHUDManager hud = ContractHUDManager.Instance;
            if (hud != null)
            {
                if (GetCurrentContract() == MoonContractType.None && !CurrentLevelSupportsSalvageContract())
                    hud.Hide();
                else if (IsContractRuntimeActive())
                    hud.ShowContract();
            }
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts] {MoonContractCatalog.Get(expectedContract).DisplayName} disabled for this round: {reason}. Falling back to Salvage.");
            return true;
        }

        /// <summary>
        /// True when <paramref name="level"/>'s <c>levelID</c> is an alias slot (distinct from its
        /// <c>levels[]</c> array index) that does not collide with another level standing at that
        /// array index. Shared by host assignment/clear and client snapshot apply so neither peer
        /// overwrites another moon's slot on modded moon packs.
        /// </summary>
        internal static bool CanUseLevelIdAlias(StartOfRound start, int index, SelectableLevel level)
        {
            if (level == null || level.levelID < 0 || level.levelID == index)
                return false;

            SelectableLevel[] levels = start != null ? start.levels : null;
            if (levels != null && level.levelID < levels.Length && levels[level.levelID] != null)
                return false;

            return true;
        }

        /// <summary>
        /// The level's assignment reads None for the rest of the round: its route lock is released and its
        /// rolled packages are dropped. A null level changes nothing.
        /// </summary>
        private static void ClearCurrentAssignmentForRound(SelectableLevel level)
        {
            int assignmentKey = GetAssignmentKey(level);
            if (assignmentKey >= 0)
            {
                Assignments[assignmentKey] = MoonContractType.None;
                LockedAssignments.Remove(assignmentKey);
                EffectRolls.Remove(assignmentKey);
            }
            if (CanUseLevelIdAlias(StartOfRound.Instance, assignmentKey, level))
            {
                Assignments[level.levelID] = MoonContractType.None;
                LockedAssignments.Remove(level.levelID);
            }
        }
    }
}
