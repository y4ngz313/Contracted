using System.Collections.Generic;
using Y4NGZCore.Modules.ShipSystems;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
namespace Y4NGZCompany.Escalations._Shared
{
    internal static class ShipPowerEscalationObjectiveState
    {
        // #611 task 1.3: the ship-power reads below used to come through
        // Type.GetType("…ShipSystemsApi, Y4NGZCompany") and four cached MethodInfo handles. That
        // string names the monolith; post-split it resolves to null, the lookup latches its
        // failure, and this escalation reports "no power emergency" for the rest of the session
        // with nothing in the log to say why. They are Y4NGZCore capability reads now, with the
        // absent case defined by the contract (no emergency) rather than by a failed lookup.
        private static bool _active;
        private static bool _restoreInProgress;
        private static bool _apparatusRecovered;
        private static bool _restored;
        private static float _nextCarryCheck;

        internal static bool IsActive => _active;

        /// <summary>
        /// #1614: true from the update that resolves an emergency until the next one starts or the
        /// round resets. The card's FAULT section reads the completed rows through it, so it can hold
        /// its completion row after a fault it drew. Local on every peer, like the rest of this state.
        /// </summary>
        internal static bool RestoredThisRun => _restored;

        internal static void ResetRunState()
        {
            _active = false;
            _restoreInProgress = false;
            _apparatusRecovered = false;
            _restored = false;
        }

        internal static void UpdateRuntime()
        {
            // No early-out on provider presence any more: absent reads false, which drives the
            // same "emergency resolved" path a real recovery does, so a mid-session teardown of
            // the ship-power system closes an open escalation instead of stranding it.
            bool restoreObjectiveActive = ShipSystemsServices.IsRestoreObjectiveActive;
            bool batteryBroken = ShipSystemsServices.IsBatteryBroken;
            bool emergencyActive = restoreObjectiveActive || batteryBroken;

            if (emergencyActive)
            {
                if (!_active || !_restoreInProgress)
                {
                    _active = true;
                    _apparatusRecovered = false;
                    _nextCarryCheck = 0f;
                    _restored = false;
                    ContractsBootstrap.Log?.LogInfo("[MoonContracts.ShipPower] Ship power emergency escalation activated.");
                }

                _restoreInProgress = true;
                // A part can be dropped, destroyed or lost with its carrier. Poll the
                // crew at most four times a second and keep power edges immediate.
                float now = UnityEngine.Time.unscaledTime;
                if (now >= _nextCarryCheck)
                {
                    _nextCarryCheck = now + .25f;
                    _apparatusRecovered = ShipSystemsServices.IsAnyPlayerHoldingRestoreItem;
                }
                _restored = false;
                return;
            }

            if (_active && _restoreInProgress)
            {
                _restoreInProgress = false;
                _restored = true;
                _active = false;
                ContractsBootstrap.Log?.LogInfo("[MoonContracts.ShipPower] Ship power emergency escalation resolved.");
            }
        }

        /// <summary>The card keeps both restored rows during its completion hold.</summary>
        internal static void ReadObjectives(List<MoonContractObjective> objectives)
        {
            objectives.Clear();
            if (!_active && !_restored)
                return;

            // Explicit key: the recovery text comes from the Upgrades API and can vary
            // without a state change, so the identity is pinned here (#520).
            objectives.Add(new MoonContractObjective(
                RestoreRecoveryObjectiveText,
                _apparatusRecovered || _restored ? 1 : 0,
                1,
                key: SideObjectiveLocalPolicy.ShipPowerRecoverKey));

            if (_apparatusRecovered || _restored)
            {
                objectives.Add(new MoonContractObjective(
                    SideObjectiveLocalPolicy.ShipPowerInstallText,
                    _restored ? 1 : 0,
                    1,
                    key: "shippower.install"));
            }
        }

        /// <summary>
        /// The owner's current wording for the recovery step, or this escalation's own when the
        /// owner has none. Read live so the card follows a mode change without an activation edge.
        /// </summary>
        internal static string RestoreRecoveryObjectiveText
        {
            get
            {
                string text = ShipSystemsServices.RestoreRecoveryObjectiveText;
                return string.IsNullOrWhiteSpace(text) ? SideObjectiveLocalPolicy.ShipPowerRecoverFallbackText : text;
            }
        }
    }
}
