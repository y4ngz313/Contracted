using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        internal bool IsRequestingWorldInteraction(BlacksiteInteractionTask task) => _interactionCoordinator != null && _interactionCoordinator.IsRequesting(task);
        // A control claim (SwitchGates.Claim) holds while this member lives and its coordinator still runs the task that made it.
        public bool HoldsSwitchClaim(object token)
            => !isEnemyDead && token is BlacksiteInteractionTask task && !task.IsTerminal && IsRequestingWorldInteraction(task);

        /// <summary>
        /// This member's mission resource broker, or null off the server or before the
        /// mission exists. Every wait site that has a soldier reaches the one claim ledger through
        /// here rather than threading a broker through the navigator's constructors.
        /// </summary>
        internal BlacksiteResourceBroker ResourceBroker
            => TryGetMission(out BlacksiteRetrievalMissionController mission) && mission.IsServer
                ? mission.Blackboard.Broker
                : null;

        internal bool TryGetMission(out BlacksiteRetrievalMissionController mission) => TryGetMission(out mission, false);

        // ignoreTransportLoss is used by the stranded re-attach check, which must see the
        // mission while the member is still detached from it, and by the elevator link,
        // whose one lane lives in that mission's broker for survivors and squad alike.
        internal bool TryGetMission(out BlacksiteRetrievalMissionController mission, bool ignoreTransportLoss)
        {
            mission = null;
            if ((_transportLost && !ignoreTransportLoss) || NetworkManager.Singleton == null
                || NetworkObject == null
                || !NetworkObject.IsSpawned
                || !_spawnState.Value.IsConfigured
                || !_spawnState.Value.MissionReference.TryGet(out NetworkObject missionObject)
                || missionObject == null
                || !missionObject.IsSpawned)
            {
                return false;
            }

            mission = missionObject.GetComponent<BlacksiteRetrievalMissionController>();
            return mission != null;
        }

        // Resolved once per frame: custody is written on the server tick, so the
        // answer cannot change between two asks inside one frame.
        private Y4NGZCompany.Contracts.Whistleblower.WhistleblowerEnemyAI _escortedWitness;
        private int _escortedWitnessFrame = -1;

        /// <summary>
        /// The witness this soldier holds, resolved from the replicated escort id.
        ///
        /// It resolves the fact from the witness's end rather than by scanning the manifest's
        /// Carried records: <c>IsEscortedBy</c> is true only while the witness's own server-written
        /// <c>_custodyEscort</c> names this soldier. It also needs neither a spawned NetworkObject
        /// nor the SpawnManager, so the native fixture can drive the real resolution instead of a
        /// patched boolean.
        /// </summary>
        private bool TryGetEscortedWitness(out Y4NGZCompany.Contracts.Whistleblower.WhistleblowerEnemyAI witness)
        {
            if (_escortedWitnessFrame == Time.frameCount)
            { witness = _escortedWitness; return witness != null; }

            _escortedWitnessFrame = Time.frameCount;
            _escortedWitness = null;
            witness = null;
            if (!BlacksiteCustodySettings.EscortEnabled || isEnemyDead)
                return false;

            // The same live-enemy set BlacksiteShipController.BoardingSlot walks; one pass, no
            // allocation, and it ends on the first witness because MaxCount is 1.
            List<EnemyAI> enemies = RoundManager.Instance != null ? RoundManager.Instance.SpawnedEnemies : null;
            if (enemies == null)
                return false;
            for (int i = 0; i < enemies.Count; i++)
            {
                // The extraction seat ends custody, so a seated witness names nobody.
                if (!(enemies[i] is Y4NGZCompany.Contracts.Whistleblower.WhistleblowerEnemyAI held)
                    || !held.IsEscortedBy(this))
                {
                    continue;
                }

                _escortedWitness = held;
                witness = held;
                return true;
            }

            return false;
        }

        internal bool TryGetSquadDirector(out BlacksiteSquadDirector director)
        {
            director = _squadDirector;
            if (_transportLost || !TryGetMission(out var liveMission) || liveMission.IsTerminal)
            { _squadDirector = null; director = null; return false; }
            if (director != null)
                return true;
            if (!TryGetMission(out BlacksiteRetrievalMissionController mission))
                return false;
            director = mission.SquadDirector;
            _squadDirector = director;
            return director != null;
        }

        internal void CancelExtractionToRecoverDrive()
        {
            _extractingToShip = false;
            _boardedShip = false;
            if (IsServerAuthority()) _poseFlags.Value = (byte)(_poseFlags.Value & ~BoardedPoseFlag);
            ApplyBoardedVisualState(false);
            RequestImmediateDestinationRefresh();
        }

        internal void DropCarriedDriveServer(BlacksiteReleaseCause cause, string reason)
        {
            _driveCarrier = _driveCarrier ?? new BlacksiteDriveCarrier(this);
            if (TryGetMission(out var mission)) mission.Objectives.DropCarrier(this, cause, reason);
            _driveCarrier.DropServer(reason);
        }
    }
}
