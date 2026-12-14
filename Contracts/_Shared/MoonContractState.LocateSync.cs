using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Modules.Net;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #2226 D3: crew-wide authoritative locate sync (<c>host &lt;-&gt; clients</c>) so when any
    /// crewmate sights, scans, or interacts with a locate target, every peer shares the located
    /// bitmask and terminates pity outlines and HUD chevrons identically. Re-broadcast on the
    /// 5 s periodic snapshot for late-join/reconnect safety, and cleared on round reset, lobby
    /// change, and disconnect.
    /// </summary>
    internal static partial class MoonContractState
    {
        private const string LocateReportMessage = "Y4NGZCompany.ContractLocateReport.v1";
        private const string LocateStateMessage = "Y4NGZCompany.ContractLocateState.v1";

        private static ContractLocateStamp _locateStamp;
        private static uint _crewLocatedMask;
        private static uint _pendingClientLocateMask;
        private static uint _lastSentClientLocateMask;
        private static float _nextClientLocateSendAt;

        internal static void ResetCrewLocateState()
        {
            _locateStamp = default;
            _crewLocatedMask = 0u;
            _pendingClientLocateMask = 0u;
            _lastSentClientLocateMask = 0u;
            _nextClientLocateSendAt = 0f;
        }

        internal static bool IsContractSlotLocated(MoonContractType contract, int slot)
        {
            if (!ContractObjectiveLocateRules.IsValidSlot(slot))
                return false;

            if (!EnsureCrewLocateStampMatchesActiveRound(contract))
                return false;

            return ContractObjectiveLocateRules.IsSlotLocated(_crewLocatedMask, slot);
        }

        /// <summary>
        /// Marks <paramref name="slot"/> located for <paramref name="contract"/> on this peer.
        /// On the server (or offline), folds into the authoritative mask and broadcasts immediately.
        /// On a client, folds optimistically for local HUD responsiveness (or when confirmed by
        /// replicated objective progress) and sends a throttled report to the host so the host
        /// validates and broadcasts crew-wide.
        /// </summary>
        internal static void ReportContractSlotLocated(MoonContractType contract, int slot, bool confirmedByProgress = false)
        {
            if (!ContractObjectiveLocateRules.IsValidSlot(slot)
                || !ContractObjectiveLocateRules.SupportsCrewLocateContract(contract))
                return;

            if (!EnsureCrewLocateStampMatchesActiveRound(contract))
                return;

            uint bit = ContractObjectiveLocateRules.SlotBit(slot);
            if ((_crewLocatedMask & bit) != 0u && (_pendingClientLocateMask & bit) == 0u)
                return;

            if (NetworkRole.IsServerOrNotListening())
            {
                if ((_crewLocatedMask & bit) == 0u)
                {
                    _crewLocatedMask |= bit;
                    SendCrewLocateStateSnapshot();
                }
                return;
            }

            // Local sighting or replicated progress immediately latches locally and queues host report
            // until the host's authoritative broadcast confirms the bit.
            _crewLocatedMask |= bit;
            if (!confirmedByProgress)
            {
                _pendingClientLocateMask |= bit;
                TryFlushPendingClientLocateReports(Time.unscaledTime);
            }
        }

        internal static void TickCrewLocateSync()
        {
            if (!IsContractRuntimeActive())
                return;

            MoonContractType current = GetCurrentContract();
            if (!ContractObjectiveLocateRules.SupportsCrewLocateContract(current))
                return;

            EnsureCrewLocateStampMatchesActiveRound(current);
            if (!NetworkRole.IsServerOrNotListening() && _pendingClientLocateMask != 0u)
                TryFlushPendingClientLocateReports(Time.unscaledTime);
        }

        internal static void SendCrewLocateStateSnapshot(bool allowEmptyMask = false)
        {
            CustomMessagingManager manager = NetworkManager.Singleton?.CustomMessagingManager;
            if (manager == null || NetworkManager.Singleton?.IsServer != true)
                return;
            if (!IsContractRuntimeActive())
                return;

            MoonContractType current = GetCurrentContract();
            if (!ContractObjectiveLocateRules.SupportsCrewLocateContract(current))
                return;

            if (!EnsureCrewLocateStampMatchesActiveRound(current) || (!allowEmptyMask && _crewLocatedMask == 0u))
                return;

            using (var writer = new FastBufferWriter(sizeof(int) * 3 + sizeof(uint), Allocator.Temp))
            {
                writer.WriteValueSafe(_locateStamp.RoundSeed);
                writer.WriteValueSafe(_locateStamp.LevelId);
                writer.WriteValueSafe((int)_locateStamp.Contract);
                writer.WriteValueSafe(_crewLocatedMask);
                manager.SendNamedMessageToAll(LocateStateMessage, writer, NetworkDelivery.ReliableSequenced);
            }
        }

        private static void TryFlushPendingClientLocateReports(float now)
        {
            if (_pendingClientLocateMask == 0u || now < _nextClientLocateSendAt)
                return;

            NetworkManager net = NetworkManager.Singleton;
            if (net == null || !net.IsListening || !net.IsClient || net.IsServer || net.CustomMessagingManager == null)
                return;

            _nextClientLocateSendAt = now + ContractObjectiveLocateRules.ClientReportResendSeconds;
            _lastSentClientLocateMask |= _pendingClientLocateMask;
            using (var writer = new FastBufferWriter(sizeof(int) * 3 + sizeof(uint), Allocator.Temp))
            {
                writer.WriteValueSafe(_locateStamp.RoundSeed);
                writer.WriteValueSafe(_locateStamp.LevelId);
                writer.WriteValueSafe((int)_locateStamp.Contract);
                writer.WriteValueSafe(_pendingClientLocateMask);
                NamedMessages.SendToServer(LocateReportMessage, writer);
            }
        }

        private static void OnCrewLocateReport(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton?.IsServer != true || !IsContractRuntimeActive())
                return;
            if (senderClientId == NetworkManager.ServerClientId)
                return;

            PlayerControllerB sender = FindLocateSenderPlayer(senderClientId);
            if (sender == null || !sender.isPlayerControlled || sender.isPlayerDead)
                return;

            if (!reader.TryBeginRead(sizeof(int) * 3 + sizeof(uint)))
                return;

            reader.ReadValueSafe(out int roundSeed);
            reader.ReadValueSafe(out int levelId);
            reader.ReadValueSafe(out int contractValue);
            reader.ReadValueSafe(out uint reportedMask);

            if (!System.Enum.IsDefined(typeof(MoonContractType), contractValue))
                return;

            MoonContractType current = GetCurrentContract();
            if (!ContractObjectiveLocateRules.SupportsCrewLocateContract(current)
                || !EnsureCrewLocateStampMatchesActiveRound(current))
                return;

            uint validMask = reportedMask & GetAllowedLocateSlotMask(current);
            var incoming = new ContractLocateStamp(roundSeed, levelId, (MoonContractType)contractValue);
            if (!ContractObjectiveLocateRules.TryMergeLocateMask(
                    in _locateStamp,
                    in incoming,
                    _crewLocatedMask,
                    validMask,
                    out uint merged))
            {
                // Re-broadcast the authoritative mask whenever the round stamp matches — even when the
                // reported bits were already set or out-of-range/ignored — so the reporting client
                // reconciles against the host snapshot and clears its pending mask instead of resending 1/s.
                if (ContractObjectiveLocateRules.MatchesRound(in incoming, in _locateStamp))
                    SendCrewLocateStateSnapshot(allowEmptyMask: true);
                return;
            }

            _crewLocatedMask = merged;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Crew locate updated by client {senderClientId} for {current} (mask=0x{_crewLocatedMask:X}).");
            SendCrewLocateStateSnapshot(allowEmptyMask: true);
        }

        private static void OnCrewLocateStateSnapshot(ulong senderClientId, FastBufferReader reader)
        {
            if (senderClientId != NetworkManager.ServerClientId || NetworkManager.Singleton?.IsServer == true)
                return;
            if (!IsContractRuntimeActive())
                return;
            if (!reader.TryBeginRead(sizeof(int) * 3 + sizeof(uint)))
                return;

            reader.ReadValueSafe(out int roundSeed);
            reader.ReadValueSafe(out int levelId);
            reader.ReadValueSafe(out int contractValue);
            reader.ReadValueSafe(out uint hostMask);

            if (!System.Enum.IsDefined(typeof(MoonContractType), contractValue))
                return;

            MoonContractType current = GetCurrentContract();
            if (!EnsureCrewLocateStampMatchesActiveRound(current))
                return;

            var incoming = new ContractLocateStamp(roundSeed, levelId, (MoonContractType)contractValue);
            if (!ContractObjectiveLocateRules.MatchesRound(in incoming, in _locateStamp))
                return;

            ContractObjectiveLocateRules.ReconcileClientSnapshot(
                hostMask,
                ref _crewLocatedMask,
                ref _pendingClientLocateMask,
                ref _lastSentClientLocateMask);
        }

        private static bool EnsureCrewLocateStampMatchesActiveRound(MoonContractType expectedContract)
        {
            if (expectedContract == MoonContractType.None || !IsContractRuntimeActive())
                return false;

            StartOfRound start = StartOfRound.Instance;
            SelectableLevel level = start != null ? start.currentLevel : null;
            if (start == null || level == null)
                return false;

            MoonContractType activeContract = GetCurrentContract();
            if (activeContract != expectedContract)
                return false;

            var activeStamp = new ContractLocateStamp(start.randomMapSeed, level.levelID, activeContract);
            if (!_locateStamp.Equals(activeStamp))
            {
                _locateStamp = activeStamp;
                _crewLocatedMask = 0u;
                _pendingClientLocateMask = 0u;
                _lastSentClientLocateMask = 0u;
                _nextClientLocateSendAt = 0f;
            }

            return true;
        }

        private static uint GetAllowedLocateSlotMask(MoonContractType contract)
        {
            switch (contract)
            {
                case MoonContractType.WasteDisposal:
                case MoonContractType.PestControl:
                    return 1u;
                case MoonContractType.LguDataRetrieval:
                case MoonContractType.LguExtermination:
                case MoonContractType.LguExtraction:
                case MoonContractType.LguExorcism:
                case MoonContractType.LguDefusal:
                    return 0x1Fu; // 5 LguContractObject kinds (0..4)
                case MoonContractType.BlackoutAudit:
                {
                    int count = Mathf.Clamp(BlackoutBreakerZones.Count, 1, ContractObjectiveLocateRules.MaxLocateSlots);
                    return count >= 32 ? uint.MaxValue : ((1u << count) - 1u);
                }
                case MoonContractType.ShadowRaid:
                    return 0xFFu; // up to 8 containers
                case MoonContractType.Survey:
                {
                    int count = _surveyTargets != null && _surveyTargets.Count > 0
                        ? Mathf.Clamp(_surveyTargets.Count, 1, MaxSurveyDrones)
                        : MaxSurveyDrones;
                    return (1u << count) - 1u;
                }
                default:
                    return 0u;
            }
        }

        private static PlayerControllerB FindLocateSenderPlayer(ulong senderClientId)
        {
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null)
                return null;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB p = players[i];
                if (p != null && p.isPlayerControlled && p.actualClientId == senderClientId)
                    return p;
            }

            return null;
        }
    }
}
