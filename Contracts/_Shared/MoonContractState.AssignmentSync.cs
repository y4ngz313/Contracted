using System;
using Unity.Collections;
using Unity.Netcode;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.Lgu;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Modules.Quota;
using Y4NGZCore.Modules.Net;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static readonly MoonContractEffectSummarySnapshot AssignmentEffectSummaries = new MoonContractEffectSummarySnapshot();
        private static readonly int[] AssignmentSnapshotLevelIndices = new int[MoonContractEffectSummarySnapshot.MaxLevelCount];
        /// <summary>Moves when the host's reward or penalty texts change; the ship monitor re-reads its reward then.</summary>
        internal static int EffectSummaryRevision => AssignmentEffectSummaries.Revision;
        // ReadBytesSafe takes its destination by ref. Reused by the host writer or client reader.
        private static byte[] _assignmentEffectSummaryBuffer = new byte[MoonContractEffectSummarySnapshot.MaxTrailerBytes];

        // v3 folds the host's no-contract verdict into each row's flags byte (bit0 locked,
        // bit1 no-contract). The name carries the version so an older peer drops the message
        // instead of misreading it.
        private const string AssignmentSnapshotMessage = "Y4NGZCompany.ContractAssignments.v3";
        /// <summary>The host's no-contract verdicts from the last snapshot (client only).</summary>
        private static readonly MoonContractNoContractVerdicts HostNoContractVerdicts = new MoonContractNoContractVerdicts();
        /// <summary>The verdicts the host last sent (host only): each change logs once
        /// and reconciles the current moon's card.</summary>
        private static readonly MoonContractNoContractVerdicts SentNoContractVerdicts = new MoonContractNoContractVerdicts();
        private const string BlackoutZoneSnapshotMessage = "Y4NGZCompany.BlackoutZones.v1";
        // The ambient surge is scheduled on the host and broadcast, so every
        // machine pulses the same zone at the same moment with the same stutter.
        private const string BlackoutSurgeMessage = "Y4NGZCompany.BlackoutSurge.v1";
        private const string SurveyStateSnapshotMessage = "Y4NGZCompany.SurveyState.v2";
        private const string ContainmentStateSnapshotMessage = "Y4NGZCompany.ContainmentState.v1";
        // A16-F3: host-approved forced interior pool (Blackout Audit / Shadow Raid), sent before
        // GenerateNewFloor so host and clients always roll from the exact same dungeonFlowTypes.
        // #2226: carries trailing sourceCandidateCount and FNV-1a sourceCandidateSignature over
        // (count, flowId, rarity) so clients reject stale pre-LLL or re-weighted snapshots.
        private const string ApprovedFlowsSnapshotMessage = "Y4NGZCompany.ApprovedFlows.v1";
        private static int _hostApprovedFlowsLevelId = -1;
        private static MoonContractType _hostApprovedFlowsContract = MoonContractType.None;
        private static int _hostApprovedFlowsSourceCandidateCount = -1;
        private static bool _hostApprovedFlowsHasSourceSignature;
        private static int _hostApprovedFlowsSourceCandidateSignature;
        private static IntWithRarity[] _hostApprovedFlows;
        private static readonly NamedMessageRegistration AssignmentMessages = BuildAssignmentMessages();
        private static float _nextAssignmentSnapshotAt;

        private static NamedMessageRegistration BuildAssignmentMessages()
        {
            var registration = new NamedMessageRegistration(
                "contract assignments",
                new NamedMessageHandler(AssignmentSnapshotMessage, OnAssignmentSnapshot),
                new NamedMessageHandler(BlackoutZoneSnapshotMessage, OnBlackoutZoneSnapshot),
                new NamedMessageHandler(BlackoutSurgeMessage, OnBlackoutSurge),
                new NamedMessageHandler(SurveyStateSnapshotMessage, OnSurveyStateSnapshot),
                new NamedMessageHandler(ContainmentStateSnapshotMessage, OnContainmentStateSnapshot),
                new NamedMessageHandler(ApprovedFlowsSnapshotMessage, OnApprovedFlowsSnapshot),
                new NamedMessageHandler(LocateReportMessage, OnCrewLocateReport),
                new NamedMessageHandler(LocateStateMessage, OnCrewLocateStateSnapshot));
            registration.Registered += _ =>
            {
                AssignmentEffectSummaries.Clear();
                // A new messaging manager is a new lobby; its host sends its own verdicts.
                HostNoContractVerdicts.Clear();
                SentNoContractVerdicts.Clear();
                ClearHostApprovedFlows();
                ResetCrewLocateState();
                _nextAssignmentSnapshotAt = 0f;
            };
            return registration;
        }

        internal static void ClearHostApprovedFlows()
        {
            _hostApprovedFlowsLevelId = -1;
            _hostApprovedFlowsContract = MoonContractType.None;
            _hostApprovedFlowsSourceCandidateCount = -1;
            _hostApprovedFlowsHasSourceSignature = false;
            _hostApprovedFlowsSourceCandidateSignature = 0;
            _hostApprovedFlows = null;
        }

        internal static void ComputeSourceCandidatesInfo(IntWithRarity[] flows, out int count, out int signature)
        {
            count = flows != null ? flows.Length : 0;
            uint hash = ApprovedDungeonFlowPoolRule.BeginSourceCandidateSignature(count);
            for (int i = 0; i < count; i++)
            {
                IntWithRarity entry = flows[i];
                int id = entry != null ? entry.id : -1;
                int rarity = entry != null ? entry.rarity : 0;
                hash = ApprovedDungeonFlowPoolRule.AddCandidateToSignature(hash, id, rarity);
            }

            signature = unchecked((int)hash);
        }

        internal static void BroadcastApprovedFlowsForStartGame()
        {
            if (NetworkManager.Singleton?.IsServer != true)
                return;
            RoundManager round = RoundManager.Instance;
            SelectableLevel level = StartOfRound.Instance?.currentLevel ?? round?.currentLevel;
            if (round == null || level == null)
                return;

            ComputeSourceCandidatesInfo(level.dungeonFlowTypes, out int sourceCandidateCount, out int sourceCandidateSignature);
            MoonContractType contract = GetCurrentContract();
            IntWithRarity[] approved = null;
            if (contract == MoonContractType.BlackoutAudit)
            {
                ClearBlackoutFlowScanCache();
                // #2226: round.currentLevel is still the previous moon at StartOfRound.StartGame prefix
                // time; evaluate both native flows and eligibility against destination `level`.
                TryBuildBlackoutApprovedDungeonPool(round, level, level, out approved, out _);
            }
            else if (contract == MoonContractType.ShadowRaid)
            {
                TryBuildShadowRaidApprovedDungeonPool(round, level, level, out approved, out _);
            }

            if (approved == null || approved.Length == 0)
            {
                ClearHostApprovedFlows();
                // Replicate an explicit empty snapshot (count = 0) so clients drop any cached pool too.
                SendApprovedFlowsSnapshot(level.levelID, contract, 0, 0, Array.Empty<IntWithRarity>());
                return;
            }

            SendApprovedFlowsSnapshot(level.levelID, contract, sourceCandidateCount, sourceCandidateSignature, approved);
        }

        internal static void SendApprovedFlowsSnapshot(
            int levelId,
            MoonContractType contract,
            int sourceCandidateCount,
            int sourceCandidateSignature,
            IntWithRarity[] approvedFlows)
        {
            CustomMessagingManager manager = NetworkManager.Singleton?.CustomMessagingManager;
            if (manager == null || NetworkManager.Singleton?.IsServer != true)
                return;

            int count = approvedFlows != null ? Math.Min(approvedFlows.Length, 64) : 0;
            using (var writer = new FastBufferWriter(sizeof(int) * (5 + count * 2), Allocator.Temp))
            {
                writer.WriteValueSafe(levelId);
                writer.WriteValueSafe((int)contract);
                writer.WriteValueSafe(count);
                for (int i = 0; i < count; i++)
                {
                    writer.WriteValueSafe(approvedFlows[i] != null ? approvedFlows[i].id : -1);
                    writer.WriteValueSafe(approvedFlows[i] != null ? approvedFlows[i].rarity : 0);
                }
                writer.WriteValueSafe(sourceCandidateCount);
                writer.WriteValueSafe(sourceCandidateSignature);
                manager.SendNamedMessageToAll(ApprovedFlowsSnapshotMessage, writer, NetworkDelivery.ReliableSequenced);
            }
        }

        internal static bool TryGetHostApprovedFlows(SelectableLevel level, MoonContractType contract, out IntWithRarity[] approvedFlows, out string reason)
        {
            approvedFlows = null;
            reason = null;
            if (level == null)
                return false;

            ComputeSourceCandidatesInfo(level.dungeonFlowTypes, out int currentCandidateCount, out int currentCandidateSignature);
            var header = new ApprovedFlowsSnapshotHeader(
                _hostApprovedFlows != null && _hostApprovedFlows.Length > 0,
                _hostApprovedFlowsLevelId,
                _hostApprovedFlowsContract,
                _hostApprovedFlowsSourceCandidateCount,
                _hostApprovedFlowsHasSourceSignature,
                _hostApprovedFlowsSourceCandidateSignature);
            if (!ApprovedDungeonFlowPoolRule.MatchesHostSnapshot(
                    in header,
                    level.levelID,
                    contract,
                    currentCandidateCount,
                    currentCandidateSignature,
                    out bool rejectedForCandidateMismatch))
            {
                if (rejectedForCandidateMismatch)
                {
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts] Ignoring stale pre-LLL host approved flow snapshot for {level.PlanetName} "
                        + $"(snapshotCandidates={_hostApprovedFlowsSourceCandidateCount}@0x{_hostApprovedFlowsSourceCandidateSignature:X8}, "
                        + $"currentCandidates={currentCandidateCount}@0x{currentCandidateSignature:X8}); "
                        + "computing deterministic post-LLL pool locally.");
                }
                return false;
            }

            approvedFlows = _hostApprovedFlows;
            reason = $"host-replicated approved flow pool ({approvedFlows.Length} flow(s), sourceCandidates={_hostApprovedFlowsSourceCandidateCount}@0x{_hostApprovedFlowsSourceCandidateSignature:X8})";
            return true;
        }

        private static void OnApprovedFlowsSnapshot(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton?.IsServer == true)
                return;
            if (reader.Length - reader.Position < sizeof(int) * 3)
                return;

            reader.ReadValueSafe(out int levelId);
            reader.ReadValueSafe(out int contractValue);
            reader.ReadValueSafe(out int count);
            if (!Enum.IsDefined(typeof(MoonContractType), contractValue) || count < 0 || count > 64)
                return;
            if (count == 0)
            {
                ClearHostApprovedFlows();
                return;
            }
            if (reader.Length - reader.Position < count * sizeof(int) * 2)
                return;

            SelectableLevel level = FindLevelById(levelId);
            IntWithRarity[] nativeFlows = level != null ? level.dungeonFlowTypes : null;
            var flows = new System.Collections.Generic.List<IntWithRarity>(count);
            for (int i = 0; i < count; i++)
            {
                reader.ReadValueSafe(out int flowId);
                reader.ReadValueSafe(out int rarity);
                if (flowId < 0)
                    continue;
                LevelAmbienceLibrary ambience = null;
                if (nativeFlows != null)
                {
                    for (int n = 0; n < nativeFlows.Length; n++)
                    {
                        if (nativeFlows[n] != null && nativeFlows[n].id == flowId)
                        {
                            ambience = nativeFlows[n].overrideLevelAmbience;
                            break;
                        }
                    }
                }
                flows.Add(new IntWithRarity(flowId, rarity, ambience));
            }

            int sourceCandidateCount = -1;
            if (reader.Length - reader.Position >= sizeof(int))
                reader.ReadValueSafe(out sourceCandidateCount);

            bool hasSourceSignature = false;
            int sourceCandidateSignature = 0;
            if (reader.Length - reader.Position >= sizeof(int))
            {
                reader.ReadValueSafe(out sourceCandidateSignature);
                hasSourceSignature = true;
            }

            if (flows.Count == 0)
            {
                ClearHostApprovedFlows();
                return;
            }

            _hostApprovedFlowsLevelId = levelId;
            _hostApprovedFlowsContract = (MoonContractType)contractValue;
            _hostApprovedFlowsSourceCandidateCount = sourceCandidateCount;
            _hostApprovedFlowsHasSourceSignature = hasSourceSignature;
            _hostApprovedFlowsSourceCandidateSignature = sourceCandidateSignature;
            _hostApprovedFlows = flows.ToArray();
        }

        private static void TryRegisterAssignmentSnapshotHandler()
        {
            AssignmentMessages.EnsureRegistered();
            // On every call, after the assignment handlers, so a failed quota registration is
            // retried on the next tick.
            QuotaSyncNetwork.EnsureNetworkHandlers();
        }

        private static void SendAssignmentSnapshot()
        {
            StartOfRound start = StartOfRound.Instance;
            CustomMessagingManager manager = NetworkManager.Singleton?.CustomMessagingManager;
            if (start?.levels == null || manager == null || NetworkManager.Singleton?.IsServer != true) return;
            int count = Math.Min(start.levels.Length, MoonContractEffectSummarySnapshot.MaxLevelCount);
            AssignmentEffectSummaries.BeginWrite(count);
            for (int i = 0; i < count; i++)
            {
                SetAssignmentEffectSummary(i, start.levels[i], ContractEffectDirection.Reward);
                SetAssignmentEffectSummary(i, start.levels[i], ContractEffectDirection.Penalty);
            }
            int summaryBytes = AssignmentEffectSummaries.Write(_assignmentEffectSummaryBuffer);
            MoonContractType current = GetCurrentContract();
            LguContractRuntime.GetSnapshotPayload(
                out byte flags, out byte demonIndex, out byte ritualRemaining, out byte wiresRemaining, out string serial);
            // Size from the captured LGU payload, including the complete serial.
            int lguBytes = LguContractRuntime.HasSnapshotPayload(current)
                ? checked(1 + sizeof(int) * 3 + 5 + (string.IsNullOrEmpty(serial) ? 0 : FastBufferWriter.GetWriteSize(serial)))
                : 1;
            int capacity = checked(sizeof(int) + count * (sizeof(int) * 2 + sizeof(byte)) + lguBytes + summaryBytes);
            SelectableLevel currentLevel = start.currentLevel;
            bool currentFlipped = false;
            bool currentNoContract = false;
            using (var writer = new FastBufferWriter(capacity, Allocator.Temp))
            {
                writer.WriteValueSafe(count);
                for (int i = 0; i < count; i++)
                {
                    // Computed fresh on every send, because a desk sighting can arrive
                    // after the orbit roll; bit0 locked, bit1 no-contract.
                    bool noContract = IsNoContractLevelLocally(start.levels[i]);
                    if (NoteSentNoContractVerdict(i, start.levels[i], noContract) && ReferenceEquals(start.levels[i], currentLevel))
                    {
                        currentFlipped = true;
                        currentNoContract = noContract;
                    }
                    writer.WriteValueSafe(i);
                    writer.WriteValueSafe((int)(Assignments.TryGetValue(i, out MoonContractType contract) ? contract : MoonContractType.None));
                    writer.WriteValueSafe(MoonContractNoContractRule.EncodeRowFlags(LockedAssignments.ContainsKey(i), noContract));
                }
                WriteLguProgressTrailer(writer, current, flags, demonIndex, ritualRemaining, wiresRemaining, serial);
                writer.WriteBytesSafe(_assignmentEffectSummaryBuffer, summaryBytes);
                // 1024 leaves room for named-message/transport headers within one packet.
                manager.SendNamedMessageToAll(AssignmentSnapshotMessage, writer, writer.Length <= 1024
                    ? NetworkDelivery.ReliableSequenced : NetworkDelivery.ReliableFragmentedSequenced);
            }
            // The host's own card follows its verdict too: it never applies its own snapshot.
            if (currentFlipped)
                ReconcileNoContractCard(currentLevel, !currentNoContract, currentNoContract);
        }

        private static void SetAssignmentEffectSummary(int entry, SelectableLevel level, ContractEffectDirection direction)
        {
            if (!AssignmentEffectSummaries.SetSummary(entry, direction, GetContractEffectSummaryForLevel(level, direction))
                && LogGate.Once("Contracted.Effects.summaryTableFull"))
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Effects] Effect summary table full ({MoonContractEffectSummarySnapshot.MaxStringTableBytes} bytes); " +
                    $"{level.PlanetName}'s {direction.ToString().ToLowerInvariant()} text and later new texts are not sent, " +
                    "so clients show none for them; shorten or share effect packages.");
        }

        // One line each time the host's no-contract verdict for a level turns on or off.
        private static bool NoteSentNoContractVerdict(int index, SelectableLevel level, bool noContract)
        {
            byte rowFlags = MoonContractNoContractRule.EncodeRowFlags(false, noContract);
            if (!SentNoContractVerdicts.Record(index, level != null ? level.levelID : -1, rowFlags))
                return false;

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Host no-contract verdict for {FormatLevelForLog(level)}: {noContract} (a None assignment shows '{MoonContractNoContractRule.Label}' on every peer).");
            return true;
        }

        /// <summary>
        /// The current moon's no-contract presentation changed, perhaps after its landing
        /// reveal (the host's fresh verdict, or the host's row reaching a client). The card follows on
        /// every peer: turning on takes the Salvage card down; turning off runs a reveal this landing
        /// skipped for it. A real assignment always shows and is left alone.
        /// </summary>
        private static void ReconcileNoContractCard(SelectableLevel level, bool wasNoContract, bool isNoContract)
        {
            ContractHUDManager hud = ContractHUDManager.Instance;
            if (wasNoContract == isNoContract || level == null || hud == null || GetContractForLevel(level) != MoonContractType.None)
                return;

            if (isNoContract ? hud.HideSalvageCardForNoContractMoon() : hud.RestoreSalvageCardForOrdinaryMoon())
            {
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] {FormatLevelForLog(level)} {(isNoContract ? "now shows no contract; hid" : "takes Salvage again; showed")} the Salvage card.");
            }
        }


        /// <summary>
        /// The round the trailer is stamped with, spelled exactly as the progression
        /// ledger spells its round id: the map seed and the level. Both are host-owned values
        /// the vanilla start sequence replicates before anyone lands, so the host and every
        /// client derive the same pair without Contracted owning a counter of its own.
        /// </summary>
        private static void GetLguTrailerRound(out int seed, out int levelId)
        {
            StartOfRound start = StartOfRound.Instance;
            seed = start != null ? start.randomMapSeed : 0;
            levelId = start?.currentLevel != null ? start.currentLevel.levelID : -1;
        }

        /// <summary>
        /// Appends this round's LGU objective progress so a late joiner, who missed every
        /// one of LGU's progress ClientRpcs, still gets a card that reflects the round.
        ///
        /// Appended rather than versioned, the way <c>QuotaRoundEndReport</c> appends its
        /// <c>Ownership</c> bytes. A host without this build simply stops writing
        /// after the level entries and the reader below finds no bytes left; a client without it
        /// reads the entries it knows and ignores the tail. Neither direction needs a version
        /// number, because the trailer is only ever read after a complete level table.
        ///
        /// The contract type and the round stamp lead the payload. The snapshot rebroadcasts
        /// every five seconds and the payload only ever raises progress, so without an identity
        /// a trailer written at the end of one round would fold into the next one - or into a
        /// different directive - and close objectives nobody had touched.
        /// </summary>
        private static void WriteLguProgressTrailer(FastBufferWriter writer, MoonContractType current,
            byte flags, byte demonIndex, byte ritualRemaining, byte wiresRemaining, string serial)
        {
            if (!LguContractRuntime.HasSnapshotPayload(current))
            {
                writer.WriteValueSafe((byte)0);
                return;
            }

            GetLguTrailerRound(out int roundSeed, out int roundLevelId);

            writer.WriteValueSafe((byte)1);
            writer.WriteValueSafe((int)current);
            writer.WriteValueSafe(roundSeed);
            writer.WriteValueSafe(roundLevelId);
            writer.WriteValueSafe(flags);
            writer.WriteValueSafe(demonIndex);
            writer.WriteValueSafe(ritualRemaining);
            writer.WriteValueSafe(wiresRemaining);
            writer.WriteValueSafe(string.IsNullOrEmpty(serial) ? (byte)0 : (byte)1);
            if (!string.IsNullOrEmpty(serial))
                writer.WriteValueSafe(serial);
        }

        /// <summary>
        /// Reads the trailer if the host sent one. Nothing is cleared on a miss: the
        /// payload only ever adds progress this peer has not seen for itself.
        ///
        /// A trailer stamped with another contract or another round is dropped outright. A host
        /// on an older build writes the level table and stops, or writes a trailer without the
        /// stamp; both leave fewer bytes here than the header needs, so the guarded read simply
        /// finds nothing and this peer keeps deriving its card locally.
        /// </summary>
        private static bool ReadLguProgressTrailer(FastBufferReader reader)
        {
            if (!reader.TryBeginRead(sizeof(byte)))
                return false;

            reader.ReadByte(out byte present);
            if (present == 0)
                return true;

            if (!reader.TryBeginRead(sizeof(int) * 3 + sizeof(byte) * 5))
                return false;

            reader.ReadValueSafe(out int contractValue);
            reader.ReadValueSafe(out int roundSeed);
            reader.ReadValueSafe(out int roundLevelId);
            reader.ReadByte(out byte flags);
            reader.ReadByte(out byte demonIndex);
            reader.ReadByte(out byte ritualRemaining);
            reader.ReadByte(out byte wiresRemaining);
            reader.ReadByte(out byte hasSerial);

            string serial = null;
            if (hasSerial != 0)
            {
                int serialStart = reader.Position;
                if (!reader.TryBeginRead(sizeof(int)))
                    return false;
                reader.ReadValueSafe(out int serialLength);
                if (serialLength < 0 || serialLength > (reader.Length - reader.Position) / sizeof(char)
                    || !reader.TryBeginRead(serialLength * sizeof(char)))
                    return false;
                reader.Seek(serialStart);
                reader.ReadValueSafe(out serial);
            }

            MoonContractType current = GetCurrentContract();
            if (current == MoonContractType.None || contractValue != (int)current)
                return true;

            GetLguTrailerRound(out int seed, out int levelId);
            if (!LguProgressRules.IsTrailerForCurrentRound(roundSeed, seed, roundLevelId, levelId))
                return true;

            LguContractRuntime.ApplySnapshotPayload(flags, demonIndex, ritualRemaining, wiresRemaining, serial);
            return true;
        }

        private static void OnAssignmentSnapshot(ulong senderClientId, FastBufferReader reader)
        {
            if (senderClientId != NetworkManager.ServerClientId) return;
            // The server's own assignments are authoritative; applying its own broadcast
            // would wipe LockedAssignments and reopen locked contracts to overwrites.
            if (NetworkManager.Singleton?.IsServer == true) return;
            if (!reader.TryBeginRead(sizeof(int)))
            {
                ContractMessageDrops.Dropped(ContractsBootstrap.Log, "Assignment", "short read",
                    $"sender={senderClientId}, length={reader.Length} (no room for the entry count); the snapshot is not applied and this client keeps its previous assignments");
                return;
            }
            reader.ReadValueSafe(out int count);
            StartOfRound start = StartOfRound.Instance;
            if (count < 0 || count > MoonContractEffectSummarySnapshot.MaxLevelCount)
            {
                ContractMessageDrops.Dropped(ContractsBootstrap.Log, "Assignment", "bad count",
                    $"sender={senderClientId}, length={reader.Length}, count={count} (limit {MoonContractEffectSummarySnapshot.MaxLevelCount}); the snapshot is not applied and this client keeps its previous assignments");
                return;
            }
            if (!reader.TryBeginRead(count * (sizeof(int) * 2 + sizeof(byte))))
            {
                ContractMessageDrops.Dropped(ContractsBootstrap.Log, "Assignment", "short buffer",
                    $"sender={senderClientId}, length={reader.Length}, count={count} (needs {count * (sizeof(int) * 2 + sizeof(byte))} more bytes); the snapshot is not applied and this client keeps its previous assignments");
                return;
            }
            // Whether the current moon showed no contract before this snapshot, so a host verdict
            // that differs from what this client revealed (its own rule, before the first row)
            // reconciles the card either way.
            SelectableLevel currentLevel = start != null ? start.currentLevel : null;
            bool currentShowedNoContract = PresentsNoContract(currentLevel);
            Assignments.Clear();
            LockedAssignments.Clear();
            // The summaries are replaced below by Read, which publishes only a real change.
            HostNoContractVerdicts.Clear();
            int noContractRows = 0;
            int skippedRows = 0;
            int negativeRows = 0;
            int firstNegativeIndex = 0;
            int undefinedRows = 0;
            int firstUndefinedIndex = 0;
            int firstUndefinedValue = 0;
            for (int entry = 0; entry < count; entry++)
            {
                reader.ReadValueSafe(out int index);
                reader.ReadValueSafe(out int contractValue);
                reader.ReadValueSafe(out byte rowFlags);
                AssignmentSnapshotLevelIndices[entry] = -1;
                if (index < 0 || !Enum.IsDefined(typeof(MoonContractType), contractValue))
                {
                    skippedRows++;
                    if (index < 0)
                    {
                        if (negativeRows++ == 0)
                            firstNegativeIndex = index;
                    }
                    else if (undefinedRows++ == 0)
                    {
                        firstUndefinedIndex = index;
                        firstUndefinedValue = contractValue;
                    }
                    continue;
                }
                MoonContractType contract = (MoonContractType)contractValue;
                bool locked = MoonContractNoContractRule.IsLocked(rowFlags);
                Assignments[index] = contract;
                AssignmentSnapshotLevelIndices[entry] = index;
                if (locked)
                    LockedAssignments[index] = contract;
                SelectableLevel level = start?.levels != null && index < start.levels.Length ? start.levels[index] : null;
                if (CanUseLevelIdAlias(start, index, level) && !Assignments.ContainsKey(level.levelID))
                {
                    Assignments[level.levelID] = contract;
                    if (locked)
                        LockedAssignments[level.levelID] = contract;
                }
                HostNoContractVerdicts.Record(index, level != null ? level.levelID : -1, rowFlags);
                if (MoonContractNoContractRule.IsNoContract(rowFlags))
                    noContractRows++;
            }
            if (negativeRows > 0)
            {
                ContractMessageDrops.Dropped(ContractsBootstrap.Log, "Assignment", "negative level index",
                    $"sender={senderClientId}, length={reader.Length}, count={count}, {negativeRows} row(s) skipped (first index {firstNegativeIndex}); those levels show no host assignment");
            }
            if (undefinedRows > 0)
            {
                ContractMessageDrops.Dropped(ContractsBootstrap.Log, "Assignment", "undefined contract value",
                    $"sender={senderClientId}, length={reader.Length}, count={count}, {undefinedRows} row(s) skipped (first: level index {firstUndefinedIndex} holds contract value {firstUndefinedValue}, which this build does not define); "
                    + "the host may run a newer Contracted, and those levels show no host assignment");
            }
            if (ReadLguProgressTrailer(reader))
            {
                int summaryBytes = Math.Min(reader.Length - reader.Position, _assignmentEffectSummaryBuffer.Length);
                reader.ReadBytesSafe(ref _assignmentEffectSummaryBuffer, summaryBytes);
                AssignmentEffectSummaries.Read(_assignmentEffectSummaryBuffer.AsSpan(0, summaryBytes),
                    AssignmentSnapshotLevelIndices.AsSpan(0, count));
            }
            else
            {
                AssignmentEffectSummaries.Read(ReadOnlySpan<byte>.Empty, default);
            }
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Applied host assignment snapshot ({count} level entries, {noContractRows} no-contract)."
                + (skippedRows > 0 ? $" {skippedRows} row(s) skipped." : string.Empty));
            MoonContractShipMonitor.RefreshCurrent();
            ReconcileClientContractCard(currentLevel, currentShowedNoContract);
        }

        private static void ReconcileClientContractCard(SelectableLevel currentLevel, bool wasNoContract)
        {
            if (currentLevel == null)
                return;

            bool isNoContract = PresentsNoContract(currentLevel);
            MoonContractType currentContract = GetContractForLevel(currentLevel);
            ContractHUDManager hud = ContractHUDManager.Instance;

            // A6-F1: If the host disabled/withdrew the active contract mid-round (e.g., Pest Control
            // falling back to Salvage), re-type the live client card so it stops showing the withdrawn contract.
            if (hud != null && hud.IsShowingMainContractCard && hud.DisplayedContract != currentContract)
            {
                if (currentContract == MoonContractType.None && !CurrentLevelSupportsSalvageContract())
                    hud.Hide();
                else if (IsContractRuntimeActive())
                    hud.ShowContract();
                return;
            }

            // A7-F10: A late joiner who arrived after openingDoorsSequence never ran the landing
            // reveal. Once the host's assignment snapshot lands on an already-landed moon, reveal
            // the card once without racing a normal landing's openingDoorsSequence.
            if (IsContractRuntimeActive()
                && !StartOfRoundPatches.OpeningDoorsStartedThisLanding
                && (hud == null || !hud.IsShowingMainContractCard))
            {
                if (currentContract != MoonContractType.None || CurrentLevelSupportsSalvageContract())
                {
                    ContractHUDManager.EnsureInstance();
                    ContractHUDManager.Instance?.ShowContract();
                    return;
                }
            }

            ReconcileNoContractCard(currentLevel, wasNoContract, isNoContract);
        }
    }
}
