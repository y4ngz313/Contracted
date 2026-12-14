using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Security;

namespace Y4NGZCompany.Contracts.ContainmentBreach
{
    internal static class ContainmentWaveHunter
    {
        private sealed class Member
        {
            internal EnemyAI Enemy;
            internal NetworkObject Object;
            internal ulong Id;
            internal int Wave;
            internal float NextPulse;
            internal Vector3 Approach;
            internal float InitialDistance;
            internal bool FirstPulse = true;
            internal bool Approached;

            internal bool StillSpawned => Object != null && Object.IsSpawned && Object.NetworkObjectId == Id;
        }

        // Membership survives death, disabled navigation and leaving the interior.
        // Only the host adds objects, directly from SpawnEnemyGameObject's return value.
        private static readonly List<Member> Members = new List<Member>(8);
        private static readonly List<EnemyAI> PulseBuffer = new List<EnemyAI>(8);
        private static readonly List<EnemyAI> FirstPulseBuffer = new List<EnemyAI>(1);

        internal static void ResetRunState()
        {
            Release();
            EnemyLocationPulseService.ResetRunState();
        }

        internal static void Release()
        {
            foreach (var member in Members)
            {
                if (!member.StillSpawned || NetworkManager.Singleton?.IsServer != true) continue;
                try
                {
                    // Vanilla OnDestroy releases grabs and removes the AI from SpawnedEnemies.
                    // DespawnEnemyOnServer would also deduct power we never consumed.
                    member.Object.Despawn();
                }
                catch (Exception e)
                {
                    ContractsBootstrap.Log?.LogWarning($"[Containment] Could not release wave {member.Wave} object {member.Id}: {e.Message}");
                }
            }
            Members.Clear();
            FirstPulseBuffer.Clear();
            PulseBuffer.Clear();
        }

        internal static bool Register(NetworkObjectReference spawned, int wave, Vector3 destination)
        {
            if (!spawned.TryGet(out var obj) || obj == null || !obj.IsSpawned || NetworkManager.Singleton?.IsServer != true)
                return false;
            var enemy = obj.GetComponentInParent<EnemyAI>();
            if (enemy == null || enemy.NetworkObject != obj)
                return false;
            // Direct spawns skip the natural budget. Suppress vanilla's matching subtraction
            // on ordinary death too, including a creature defeated before release.
            enemy.removedPowerLevel = true;
            var agent = enemy.GetComponent<NavMeshAgent>();
            if (!EnemyLocationPulseService.IsValidInteriorEnemy(enemy) || !enemy.isActiveAndEnabled
                || agent == null || !agent.isActiveAndEnabled || !agent.isOnNavMesh)
            {
                obj.Despawn();
                return false;
            }
            Members.Add(new Member
            {
                Enemy = enemy, Object = obj, Id = obj.NetworkObjectId, Wave = wave,
                Approach = destination, InitialDistance = Vector3.Distance(enemy.transform.position, destination)
            });
            return true;
        }

        internal static void Tick()
        {
            if (Members.Count == 0) return;
            float now = Time.unscaledTime;
            PulseBuffer.Clear();
            foreach (var member in Members)
            {
                var enemy = member.Enemy;
                if (!member.StillSpawned || !EnemyLocationPulseService.IsValidInteriorEnemy(enemy))
                    continue;
                if (!member.Approached && Vector3.Distance(enemy.transform.position, member.Approach) <= member.InitialDistance - 3f)
                {
                    member.Approached = true;
                    ContractsBootstrap.Log?.LogDebug($"[Containment] Wave {member.Wave} enemy {member.Id} closed 3 m on its initial approach.");
                }
                // Never redirect an active pursuit. Peer-owned AI keeps vanilla control.
                if (now < member.NextPulse || !enemy.IsOwner || enemy.movingTowardsTargetPlayer
                    || enemy.inSpecialAnimationWithPlayer != null || enemy.agent == null
                    || !enemy.agent.isActiveAndEnabled || !enemy.agent.isOnNavMesh)
                    continue;
                member.NextPulse = now + EnemyLocationPulseService.PulseIntervalSeconds;
                if (member.FirstPulse)
                {
                    // Wait one mechanics tick for EnemyAI.Start before setting the validated destination.
                    member.FirstPulse = false;
                    FirstPulseBuffer.Clear();
                    FirstPulseBuffer.Add(enemy);
                    EnemyLocationPulseService.PulseEnemiesToward(FirstPulseBuffer, member.Approach, now,
                        EnemyLocationPulseService.PulseIntervalSeconds);
                }
                else
                    PulseBuffer.Add(enemy);
            }
            EnemyLocationPulseService.PulseEnemies(PulseBuffer, now);
        }
    }
}
