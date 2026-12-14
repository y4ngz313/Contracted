using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Core.Pilot;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// The <c>blacksite</c> section of the Y4NGZDebugTools pilot bus <c>status</c> reply
    /// (Y4NGZPerformance#45): the Blacksite mission, squad order and soldiers this peer already
    /// tracks, read-only.
    ///
    /// Shape: <c>{isHost, active, mission: null | {state, drive, outcome, activity, target,
    /// carrier, members, initialized}, order: null | {kind, formation, anchor, forward,
    /// confidence, uncertaintyRadius, exactContact, sequence, chosenEntranceId, progressToken},
    /// soldiers: [{id, member, squad, role, lifecycle, dead, pos, inCombat, engaged, shipGuard,
    /// carrier, behaviour, goal, intent, assignment: null | {orderKind, formation, goalKind,
    /// destination, objectId, kind, source, blocked, playerResponse}, target: null |
    /// {kind: "player", name, clientId} | {kind: "enemy", name, id}}]}</c>.
    ///
    /// Host-only (null on clients): <c>order</c>, and per soldier <c>engaged</c>,
    /// <c>behaviour</c>, <c>goal</c>, <c>intent</c>, <c>assignment</c> and <c>target</c>; the
    /// squad director, planner, decision state and combat selection exist only on the server.
    /// On a client <c>inCombat</c> reflects only the replicated weapon state, and
    /// <c>shipGuard</c> cannot see the host's called-in guards.
    /// </summary>
    internal static class BlacksitePilotSection
    {
        private const string SectionName = "blacksite";

        /// <summary>
        /// Registers the section, or logs at debug level and does nothing when the installed
        /// Y4NGZCore predates <c>PilotState</c>.
        /// </summary>
        internal static void TryRegister(ManualLogSource log)
        {
            try
            {
                RegisterCore();
            }
            catch (Exception e) when (e is TypeLoadException || e is MissingMethodException
                || e is MissingMemberException || e is System.IO.FileNotFoundException)
            {
                log.LogDebug("PilotState unavailable (older Y4NGZCore): " + e.GetType().Name);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RegisterCore()
        {
            PilotState.Register(SectionName, Snapshot);
        }

        private static object Snapshot()
        {
            NetworkManager network = NetworkManager.Singleton;
            bool isHost = network != null && network.IsServer;
            BlacksiteRetrievalMissionController mission = BlacksiteHardDriveObjectiveService.ActiveMission;
            bool hasMission = mission != null;

            object missionValue = null;
            object orderValue = null;
            if (hasMission)
            {
                missionValue = new
                {
                    state = mission.MissionState,
                    drive = mission.DriveState,
                    outcome = mission.Outcome,
                    activity = mission.ActivityStatus,
                    target = mission.TargetPosition,
                    carrier = mission.CarrierNetworkId,
                    members = mission.MemberCount,
                    initialized = mission.IsInitialized,
                };

                // ActiveMission only returns an initialized mission, and InitializeServer builds
                // the director, so this read creates nothing on the host; it is null on a client.
                BlacksiteSquadDirector director = mission.SquadDirector;
                if (director != null)
                {
                    BlacksiteSquadOrder order = director.CurrentOrder;
                    orderValue = new
                    {
                        kind = order.Kind,
                        formation = order.Formation,
                        anchor = order.Anchor,
                        forward = order.Forward,
                        confidence = order.Confidence,
                        uncertaintyRadius = order.UncertaintyRadius,
                        exactContact = order.ExactContact,
                        sequence = order.Sequence,
                        chosenEntranceId = director.ChosenEntranceId,
                        progressToken = director.ProgressToken,
                    };
                }
            }

            // The planner exists on the host only (Objectives.UpdateServer ticks it); reading it on a
            // client would construct an empty one, so the host gate comes first.
            BlacksiteObjectiveManifestController.BlacksiteSquadPlanner planner = isHost && hasMission ? mission.Objectives.Planner : null;
            var soldiers = new List<object>();
            RoundManager round = RoundManager.Instance;
            List<EnemyAI> enemies = round != null ? round.SpawnedEnemies : null;
            if (enemies != null)
            {
                for (int i = 0; i < enemies.Count; i++)
                {
                    if (!(enemies[i] is BlacksiteSoldierAI soldier) || soldier == null)
                        continue;
                    soldiers.Add(DescribeSoldier(soldier, isHost, planner));
                }
            }

            return new
            {
                isHost,
                active = Y4NGZCompany.Escalations._Shared.MoonEscalationState.IsBlacksiteActive,
                mission = missionValue,
                order = orderValue,
                soldiers,
            };
        }

        private static object DescribeSoldier(
            BlacksiteSoldierAI soldier, bool isHost, BlacksiteObjectiveManifestController.BlacksiteSquadPlanner planner)
        {
            ulong id = soldier.NetworkObjectId;
            object assignment = null;
            if (planner != null && planner.TryGetAssignment(id, out BlacksiteSquadAssignment a))
            {
                assignment = new
                {
                    orderKind = a.OrderKind,
                    formation = a.Formation,
                    goalKind = a.GoalKind,
                    destination = a.Destination,
                    objectId = a.ObjectId,
                    kind = a.Kind,
                    source = a.Source,
                    blocked = a.Blocked,
                    playerResponse = a.IsPlayerResponse,
                };
            }

            Vector3? goal = isHost ? soldier.BehaviourGoal : null;
            return new
            {
                id,
                member = soldier.MemberIndex,
                squad = soldier.SquadId,
                role = soldier.TacticalRole,
                lifecycle = soldier.EffectiveLifecycle,
                dead = soldier.ReplicatedDead,
                pos = soldier.transform.position,
                inCombat = soldier.InCombat,
                engaged = isHost ? (object)soldier.IsCombatEngaged : null,
                shipGuard = soldier.IsShipGuard,
                carrier = soldier.IsObjectiveCarrier,
                behaviour = isHost ? (object)soldier.SelectedBehaviour : null,
                goal = goal.HasValue ? (object)goal.Value : null,
                intent = isHost ? soldier.Intent.Reason : null,
                assignment,
                target = isHost ? DescribeContact(soldier.CombatContact) : null,
            };
        }

        private static object DescribeContact(Component contact)
        {
            if (contact == null)
                return null;
            if (contact is PlayerControllerB player)
                return new { kind = "player", name = player.playerUsername, clientId = player.playerClientId };
            if (contact is EnemyAI enemy)
            {
                string name = enemy.enemyType != null ? enemy.enemyType.enemyName : enemy.name;
                return new { kind = "enemy", name, id = enemy.NetworkObjectId };
            }
            // #1840: the courier drone is engaged through its hitbox (BlacksiteCombatController.CurrentContact).
            if (contact == BlacksiteCourierDroneBridge.HitboxOrNull())
            {
                BlacksiteCourierDroneBridge.TryGetDrone(out _, out _, out int health, out int maxHealth);
                return new { kind = "drone", name = contact.name, health, maxHealth };
            }
            return new { kind = "other", name = contact.name };
        }
    }
}
