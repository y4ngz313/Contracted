using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations._Shared;
namespace Y4NGZCompany.Facility.Interior
{
    internal static class InteriorInjectionService
    {
        /// <summary>
        /// Instantiates, activates, network-spawns and parents one prefab. #1498 B5: a caller that
        /// times its spawn passes <paramref name="stepTimingNames"/> - instantiate (Awake included),
        /// activate, NGO spawn (OnNetworkSpawn included) and parent, in that order - and each step
        /// is recorded under its name into the enclosing timing collection.
        /// </summary>
        internal static bool TrySpawnPrefabInstance(GameObject prefab, Vector3 position, Quaternion rotation, out NetworkObject spawnedObject, string[] stepTimingNames = null)
        {
            spawnedObject = null;
            if (prefab == null)
                return false;

            long step = MoonContractTimingScope.Timestamp();
            GameObject instance = UnityEngine.Object.Instantiate(prefab, position, rotation);
            RecordSpawnStep(stepTimingNames, 0, step);
            if (instance == null)
                return false;

            step = MoonContractTimingScope.Timestamp();
            if (!instance.activeSelf)
                instance.SetActive(true);
            RecordSpawnStep(stepTimingNames, 1, step);

            spawnedObject = instance.GetComponent<NetworkObject>();
            if (spawnedObject == null)
            {
                ContractsBootstrap.Log?.LogError($"[MoonContracts] Interior injection prefab '{prefab.name}' has no NetworkObject; the instance would exist on the host only. Aborting spawn.");
                UnityEngine.Object.Destroy(instance);
                return false;
            }

            if (!spawnedObject.IsSpawned)
            {
                step = MoonContractTimingScope.Timestamp();
                try
                {
                    spawnedObject.Spawn();
                }
                catch (System.Exception e)
                {
                    ContractsBootstrap.Log?.LogError(
                        $"[MoonContracts] Interior injection network spawn failed for prefab '{prefab.name}': {e.GetType().Name}: {e.Message}");
                    if (!spawnedObject.IsSpawned)
                        UnityEngine.Object.Destroy(instance);
                    spawnedObject = null;
                    return false;
                }
                RecordSpawnStep(stepTimingNames, 2, step);
                step = MoonContractTimingScope.Timestamp();
                if (StartOfRound.Instance?.propsContainer != null)
                    spawnedObject.TrySetParent(StartOfRound.Instance.propsContainer);
                RecordSpawnStep(stepTimingNames, 3, step);
            }

            return true;
        }

        private static void RecordSpawnStep(string[] stepTimingNames, int index, long startTicks)
        {
            if (stepTimingNames != null && index < stepTimingNames.Length)
                MoonContractTimingScope.Record(stepTimingNames[index], startTicks);
        }
    }
}
