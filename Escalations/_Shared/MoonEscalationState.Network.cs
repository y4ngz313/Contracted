using System;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCore.Modules.Net;
namespace Y4NGZCompany.Escalations._Shared
{
    internal static partial class MoonEscalationState
    {
        private const string MsgState = "lgu.contracts.escalation.blacksite.state";
        private const string MsgCrateOpenRequest = "lgu.contracts.escalation.blacksite.crate.request";
        private const string MsgCrateOpened = "lgu.contracts.escalation.blacksite.crate.opened";

        private static readonly NamedMessageRegistration BlacksiteMessages = BuildBlacksiteMessages();
        /// <summary>Resends the current escalation state to a player who joined after it
        /// started. Serviced from <see cref="EnsureNetworkHandlers"/>, which runs every tick.</summary>
        private static readonly EscalationLateJoinResync _lateJoinResync =
            new EscalationLateJoinResync("[MoonContracts.Blacksite]", SendStateToClient);

        private static NamedMessageRegistration BuildBlacksiteMessages()
        {
            var registration = new NamedMessageRegistration(
                "blacksite escalation",
                new NamedMessageHandler(MsgState, OnReceiveState),
                new NamedMessageHandler(MsgCrateOpenRequest, OnReceiveCrateOpenRequest),
                new NamedMessageHandler(MsgCrateOpened, OnReceiveCrateOpened));
            registration.Registered += _ =>
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.Blacksite] Network message handlers registered.");
            return registration;
        }

        private static void EnsureNetworkHandlers()
        {
            // Attach/detach and flush before registration, whatever its outcome, so the late-join
            // subscription tracks the singleton every tick rather than only on the pass that
            // (re)registers the handlers.
            _lateJoinResync.Sync(NetworkManager.Singleton);
            BlacksiteMessages.EnsureRegistered();
        }

        private static void SendStateToAll()
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.CustomMessagingManager == null || !manager.IsServer)
                return;

            var writer = new FastBufferWriter(128, Allocator.Temp);
            try
            {
                WriteState(ref writer);
                manager.CustomMessagingManager.SendNamedMessageToAll(MsgState, writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>The same payload aimed at one late joiner. See
        /// <see cref="EscalationLateJoinResync"/> for why this is targeted and retried.</summary>
        private static void SendStateToClient(ulong clientId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.CustomMessagingManager == null || !manager.IsServer)
                return;

            var writer = new FastBufferWriter(128, Allocator.Temp);
            try
            {
                WriteState(ref writer);
                manager.CustomMessagingManager.SendNamedMessage(MsgState, clientId, writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>Single definition of the state payload so the broadcast and the late-join
        /// resend can never drift apart from <see cref="OnReceiveState"/>'s read order.</summary>
        private static void WriteState(ref FastBufferWriter writer)
        {
            writer.WriteValueSafe((int)_runtimeEscalation);
            writer.WriteValueSafe(_strangerActive);
            writer.WriteValueSafe(_strangerComplete);
            writer.WriteValueSafe(_strangerScheduled);
            writer.WriteValueSafe(_active);
            writer.WriteValueSafe(_landingInProgress);
            writer.WriteValueSafe(_complete);
            writer.WriteValueSafe(_announcementShown);
            writer.WriteValueSafe(_cratesOpened);
            writer.WriteValueSafe(_cratesTotal);
            writer.WriteValueSafe(_strangerTargetPlayerIndex);
        }

        private static void SendCrateOpened(ulong networkObjectId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.CustomMessagingManager == null || !manager.IsServer)
                return;

            using (var writer = new FastBufferWriter(sizeof(ulong) + sizeof(int) * 2, Allocator.Temp))
            {
                writer.WriteValueSafe(networkObjectId);
                writer.WriteValueSafe(_cratesOpened);
                writer.WriteValueSafe(_cratesTotal);
                manager.CustomMessagingManager.SendNamedMessageToAll(MsgCrateOpened, writer);
            }
        }

        private static void OnReceiveState(ulong senderClientId, FastBufferReader reader)
        {
            if (!IsServerMessage(senderClientId))
            {
                ContractMessageDrops.Dropped(ContractsBootstrap.Log, "Blacksite", "state from a client other than the host",
                    $"sender={senderClientId}, length={reader.Length}; the Blacksite state is not applied");
                return;
            }

            try
            {
                reader.ReadValueSafe(out int runtimeEscalation);
                reader.ReadValueSafe(out bool strangerActive);
                reader.ReadValueSafe(out bool strangerComplete);
                reader.ReadValueSafe(out bool strangerScheduled);
                reader.ReadValueSafe(out bool active);
                reader.ReadValueSafe(out bool landingInProgress);
                reader.ReadValueSafe(out bool complete);
                reader.ReadValueSafe(out bool announcementShown);
                reader.ReadValueSafe(out int cratesOpened);
                reader.ReadValueSafe(out int cratesTotal);
                // Appended last so an older host's shorter payload still parses above.
                int strangerTargetPlayerIndex = -1;
                if (reader.TryBeginRead(sizeof(int)))
                    reader.ReadValue(out strangerTargetPlayerIndex);

                // Applied only after the last read, so a message that ends early leaves the previous state whole.
                bool wasStrangerActive = _strangerActive;
                bool wasStrangerComplete = _strangerComplete;
                _strangerActive = strangerActive;
                _strangerComplete = strangerComplete;
                _strangerScheduled = strangerScheduled;
                _active = active;
                _landingInProgress = landingInProgress;
                _complete = complete;
                _announcementShown = announcementShown;
                _cratesOpened = cratesOpened;
                _cratesTotal = cratesTotal;
                _strangerTargetPlayerIndex = strangerTargetPlayerIndex;
                _runtimeEscalation = (RuntimeEscalationKind)runtimeEscalation;

                // B6-F23: play subtle arrival and end cues on remote peers as The Stranger enters or concludes.
                if (!wasStrangerActive && _strangerActive)
                {
                    _strangerClientActivatedAt = Time.time;
                    ContractHudAudio.Play(ContractHudAudioKind.EscalationArrived);
                    Y4NGZCore.Modules.Bundy.BundySpawnedSignal.NotifySpawned(_strangerTargetPlayerIndex);
                }
                else if (!wasStrangerComplete && _strangerComplete)
                    ContractHudAudio.Play(ContractHudAudioKind.EscalationAdvanced);

                // Every Blacksite and Stranger lifecycle change is shown by the contract strip on every peer.
            }
            catch (Exception e)
            {
                ContractMessageDrops.ReadFailed(ContractsBootstrap.Log, "Blacksite", "State message unreadable", senderClientId, e);
            }
        }

        private static void OnReceiveCrateOpenRequest(ulong senderClientId, FastBufferReader reader)
        {
            if (!IsServer())
                return;

            try
            {
                reader.ReadValueSafe(out ulong networkObjectId);
                ShadowRaidCargoCrate crate = ShadowRaidCargoCrate.FindByNetworkId(networkObjectId);
                if (crate == null || crate.Opened)
                    return;

                PlayerControllerB opener = FindPlayerByClientId(senderClientId);
                if (opener == null)
                    return;

                crate.OpenFromServer(opener);
            }
            catch (Exception e)
            {
                ContractMessageDrops.ReadFailed(ContractsBootstrap.Log, "Blacksite", "Crate open request failed", senderClientId, e);
            }
        }

        private static void OnReceiveCrateOpened(ulong senderClientId, FastBufferReader reader)
        {
            if (!IsServerMessage(senderClientId))
                return;

            try
            {
                reader.ReadValueSafe(out ulong networkObjectId);
                reader.ReadValueSafe(out int cratesOpened);
                reader.ReadValueSafe(out int cratesTotal);
                // Applied only after the last read, so a message that ends early leaves the previous state whole.
                _cratesOpened = cratesOpened;
                _cratesTotal = cratesTotal;
                _active = true;
                _landingInProgress = false;
                _complete = _cratesTotal > 0 && _cratesOpened >= _cratesTotal;

                ShadowRaidCargoCrate crate = ShadowRaidCargoCrate.FindByNetworkId(networkObjectId);
                if (crate != null)
                    crate.ApplyOpenedLocal();
            }
            catch (Exception e)
            {
                ContractMessageDrops.ReadFailed(ContractsBootstrap.Log, "Blacksite", "Crate-opened message failed", senderClientId, e);
            }
        }

        private static PlayerControllerB FindPlayerByClientId(ulong clientId)
        {
            var players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null)
                return null;

            foreach (PlayerControllerB player in players)
            {
                if (player == null)
                    continue;
                if (player.actualClientId == clientId)
                    return player;
            }

            return null;
        }

        private static bool IsServerMessage(ulong senderClientId)
        {
            return senderClientId == NetworkManager.ServerClientId;
        }
    }
}
