using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCore.Players;

namespace Y4NGZCompany.Contracts.Whistleblower
{
    public sealed partial class WhistleblowerEnemyAI
    {
        // Zero closes the prompt. Each new opportunity rejects packets still in
        // flight from before custody, a knockdown or another interruption.
        private readonly NetworkVariable<uint> _opportunity = new NetworkVariable<uint>();
        private readonly NetworkVariable<ulong> _securedBy = new NetworkVariable<ulong>(ulong.MaxValue);
        private uint _nextOpportunity;
        private uint _localAttempt;
        private float _nextPulse;
        private readonly Dictionary<ulong, WhistleblowerFugitivePolicy.Hold> _holds = new();
        private readonly List<ulong> _invalidHolds = new();

        internal bool Secured => _securedBy.Value != ulong.MaxValue;
        internal bool CanSecure => _opportunity.Value != 0 && !Neutralized && !IsInCustody && !_knockedDown.Value;
        internal ulong CompletionClientId => Secured ? _securedBy.Value : LastAttackerClientId;

        private void ConfigureSecureTrigger()
        {
            if (_trigger == null)
                return;

            InteractTriggerSetup.ConfigureCommonTrigger(_trigger, true, WhistleblowerFugitivePolicy.SecureSeconds);
            _trigger.hoverTip = "Secure witness [E]";
            _trigger.holdTip = "Securing witness";
            _trigger.disabledHoverTip = string.Empty;
            _triggerCollider = _trigger.GetComponent<Collider>();
            _trigger.holdingInteractEvent.AddListener(PulseSecure);
            _trigger.onStopInteract.AddListener(CancelSecure);
            _trigger.onInteract.AddListener(FinishSecure);
            UpdateSecurePrompt();
        }

        private void UpdateSecurePrompt()
        {
            if (_trigger == null || _triggerCollider == null)
                return;
            if (_localAttempt != 0 && (_localAttempt != _opportunity.Value || !CanSecure))
            {
                _localAttempt = 0;
                var player = StartOfRound.Instance?.localPlayerController;
                if (player != null && player.hoveringOverTrigger == _trigger && HUDManager.Instance != null)
                    HUDManager.Instance.holdFillAmount = 0f;
            }
            bool visible = CanSecure && IsSpawned;
            if (visible && _trigger.hoverIcon == null)
                InteractTriggerSetup.ApplyInteractionIcons(_trigger);
            _trigger.interactable = visible;
            if (_triggerCollider.enabled != visible)
                _triggerCollider.enabled = visible;
        }

        private void PulseSecure(float progress)
        {
            if (!CanSecure || !IsSpawned)
                return;
            if (_localAttempt != 0 && Time.unscaledTime < _nextPulse)
                return;
            _localAttempt = _opportunity.Value;
            _nextPulse = Time.unscaledTime + WhistleblowerFugitivePolicy.PulseSeconds;
            SecureServerRpc(_localAttempt, false, false);
        }

        private void CancelSecure(PlayerControllerB unused)
        {
            if (_localAttempt != 0 && IsSpawned)
                SecureServerRpc(_localAttempt, true, false);
            _localAttempt = 0;
        }

        private void FinishSecure(PlayerControllerB player)
        {
            if (_localAttempt != 0 && IsSpawned && player != null && player.IsOwner)
                SecureServerRpc(_localAttempt, false, true);
            _localAttempt = 0;
        }

        private bool MaySecureServer()
        {
            var start = StartOfRound.Instance;
            return IsSpawned && !Neutralized && currentBehaviourStateIndex == CoweringState
                && !_knockdownActive && !IsInCustody && !_custodyHeldAboard && !_agentUnbound
                && start != null && start.shipHasLanded && !start.shipIsLeaving && !start.inShipPhase
                && MoonContractState.IsOpenWitness(this);
        }

        private bool InReach(ulong clientId)
        {
            var player = PlayerLookup.ByActualClientId(clientId);
            if (!ObservingPlayerIsEligible(player) || player.actualClientId != clientId || player.inSpecialInteractAnimation
                || (player.transform.position - transform.position).sqrMagnitude > 9f)
                return false;
            Vector3 origin = player.gameplayCamera != null
                ? player.gameplayCamera.transform.position : player.transform.position + Vector3.up;
            return !Physics.Linecast(origin, transform.position + Vector3.up * 1.3f,
                StartOfRound.Instance.collidersAndRoomMask, QueryTriggerInteraction.Ignore);
        }

        private void CloseOpportunityServer()
        {
            _holds.Clear();
            if (_opportunity.Value != 0)
                _opportunity.Value = 0;
        }

        private void TickSecureServer()
        {
            if (!MaySecureServer())
            {
                CloseOpportunityServer();
                return;
            }
            if (_opportunity.Value == 0)
                _opportunity.Value = ++_nextOpportunity;
            if (_holds.Count == 0)
                return;

            double now = NetworkManager.ServerTime.Time;
            _invalidHolds.Clear();
            foreach (var pair in _holds)
                if (!pair.Value.Live(now) || !InReach(pair.Key))
                    _invalidHolds.Add(pair.Key);
            foreach (ulong id in _invalidHolds)
                _holds.Remove(id);
        }

        [ServerRpc(RequireOwnership = false)]
        private void SecureServerRpc(uint opportunity, bool cancel, bool finish, ServerRpcParams rpc = default)
        {
            if (!IsServer || opportunity == 0 || opportunity != _opportunity.Value)
                return;
            ulong sender = rpc.Receive.SenderClientId;
            if (cancel || !MaySecureServer() || !InReach(sender))
            {
                _holds.Remove(sender);
                return;
            }
            _holds.TryGetValue(sender, out var hold);
            bool complete = hold.Advance(NetworkManager.ServerTime.Time, finish);
            if (!finish)
            {
                _holds[sender] = hold;
                return;
            }
            _holds.Remove(sender);
            if (!complete)
                return;

            // Keep the living idle pose. The replicated winner closes both
            // custody and death paths before notifying the shared contract.
            _securedBy.Value = sender;
            CloseOpportunityServer();
            _observed.Value = false;
            _neutralizedNotified = true;
            StopAgent();
            MoonContractState.NotifyWhistleblowerNeutralized(this);
            ShowTipClientRpc(TipTitle, "Witness secured.", false);
        }
    }
}
