using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
namespace Y4NGZCompany.Escalations._Shared
{
    internal static partial class MoonEscalationState
    {
        private static readonly List<GameObject> SpawnedObjects = new List<GameObject>();

        private static void SpawnNetworkObject(GameObject obj)
        {
            if (obj == null || !IsServer())
                return;

            NetworkObject networkObject = obj.GetComponent<NetworkObject>();
            if (networkObject == null || networkObject.IsSpawned)
                return;

            try
            {
                using (new MoonContractTimingScope("Blacksite.Ship.NetworkSpawn.NGO"))
                    networkObject.Spawn();
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Network spawn failed for {obj.name}: {e.Message}");
            }
        }

        internal static void RegisterSpawnedObject(GameObject obj)
        {
            if (obj != null && !SpawnedObjects.Contains(obj))
                SpawnedObjects.Add(obj);
        }

        private static void TryDespawnObject(GameObject obj)
        {
            if (obj == null)
                return;

            if (TryDespawnNativeBlacksiteSoldier(obj))
                return;

            SpawnedObjects.Remove(obj);
            UnregisterSpawnedEnemy(obj);
            RetireSpawnedObject(obj);
        }

        /// <summary>Retires one spawned object. A live <see cref="NetworkObject"/> may only be
        /// retired by the server: destroying one on a client tears it out from under Netcode and
        /// desyncs the session, and the server's despawn is what removes it on that client anyway.
        /// Anything that is not a live network object - a client-local prop, an object whose spawn
        /// failed - is destroyed directly.</summary>
        private static void RetireSpawnedObject(GameObject obj)
        {
            if (obj == null)
                return;

            NetworkObject networkObject = obj.GetComponent<NetworkObject>();
            bool networkOwned = networkObject != null && networkObject.IsSpawned;
            if (networkOwned && !IsServer())
                return;

            try
            {
                if (networkOwned)
                    networkObject.Despawn(destroy: true);
                else
                    UnityEngine.Object.Destroy(obj);
            }
            catch
            {
                UnityEngine.Object.Destroy(obj);
            }
        }

        private static void DespawnSpawnedObjects()
        {
            for (int i = SpawnedObjects.Count - 1; i >= 0; i--)
            {
                GameObject obj = SpawnedObjects[i];
                if (obj == null)
                    continue;

                if (TryDespawnNativeBlacksiteSoldier(obj))
                    continue;

                UnregisterSpawnedEnemy(obj);
                RetireSpawnedObject(obj);
            }

            SpawnedObjects.Clear();
            BlacksiteSoldiers.Clear();
            _blacksiteShip = null;
        }

        private static bool TryDespawnNativeBlacksiteSoldier(GameObject obj)
        {
            if (obj == null || !IsServer() || RoundManager.Instance == null)
                return false;

            BlacksiteSoldierAI soldier = obj.GetComponent<BlacksiteSoldierAI>()
                ?? obj.GetComponentInChildren<BlacksiteSoldierAI>(true);
            NetworkObject networkObject = obj.GetComponent<NetworkObject>()
                ?? obj.GetComponentInChildren<NetworkObject>(true);
            if (soldier == null || networkObject == null || !networkObject.IsSpawned)
                return false;

            SpawnedObjects.Remove(obj);
            BlacksiteSoldiers.Remove(soldier);
            RoundManager.Instance.DespawnEnemyOnServer(networkObject);
            return true;
        }

        private static void UnregisterSpawnedEnemy(GameObject obj)
        {
            if (obj == null || RoundManager.Instance == null || RoundManager.Instance.SpawnedEnemies == null)
                return;

            EnemyAI enemy = obj.GetComponent<EnemyAI>() ?? obj.GetComponentInChildren<EnemyAI>();
            if (enemy != null)
                RoundManager.Instance.SpawnedEnemies.Remove(enemy);
        }

        private static Vector3 ResolveNavMeshPosition(Vector3 origin, float maxDistance)
        {
            if (TryResolveNavMeshPosition(origin, maxDistance, out Vector3 position))
                return position;
            return origin;
        }

        private static bool TryResolveNavMeshPosition(Vector3 origin, float maxDistance, out Vector3 position, StrangerSpawnPerfContext perf = null)
        {
            if (perf != null)
                perf.NavMeshSamples++;

            if (NavMesh.SamplePosition(origin, out NavMeshHit hit, maxDistance, NavMesh.AllAreas))
            {
                position = hit.position;
                return true;
            }

            position = origin;
            return false;
        }

        private static bool IsServer()
        {
            return RoundManager.Instance != null && RoundManager.Instance.IsServer;
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        private static Vector3 WithY(this Vector3 value, float y)
        {
            value.y = y;
            return value;
        }
    }
}
