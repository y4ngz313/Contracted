using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Core.Compatibility
{
    /// <summary>
    /// Finds live <see cref="NetworkBehaviour"/> components among the spawned network objects. A
    /// scene-wide <c>FindObjectsOfType</c> walks every object in the level and costs tens of
    /// milliseconds on a landed moon; the spawned-object list is a small fraction of that. A
    /// NetworkBehaviour that was never network-spawned is inert, so nothing a caller could act on
    /// is missed.
    ///
    /// The result matches <c>FindObjectsOfType</c>: components on active GameObjects
    /// (<c>activeInHierarchy</c>; a disabled component still counts), each once, in ascending
    /// <c>GetInstanceID()</c> order. The searched type must be a <see cref="NetworkBehaviour"/>.
    /// Nothing here allocates per call.
    /// </summary>
    internal static class SpawnedNetworkSearch
    {
        private static readonly List<NetworkBehaviour> Scratch = new List<NetworkBehaviour>(16);

        /// <summary>The active component of <paramref name="type"/> with the lowest instance id under
        /// any spawned network object, or null.</summary>
        internal static Component FindFirst(Type type)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || manager.SpawnManager == null)
                return null;

            Component first = null;
            int firstId = 0;
            foreach (NetworkObject spawned in manager.SpawnManager.SpawnedObjectsList)
            {
                if (spawned == null)
                    continue;

                spawned.GetComponentsInChildren<NetworkBehaviour>(false, Scratch);
                for (int i = 0; i < Scratch.Count; i++)
                {
                    NetworkBehaviour behaviour = Scratch[i];
                    if (behaviour == null || !behaviour.gameObject.activeInHierarchy || !type.IsInstanceOfType(behaviour))
                        continue;

                    int id = behaviour.GetInstanceID();
                    if (first == null || id < firstId)
                    {
                        first = behaviour;
                        firstId = id;
                    }
                }
            }

            Scratch.Clear();
            return first;
        }

        /// <summary>Replaces <paramref name="results"/> with every active <see cref="NetworkBehaviour"/>
        /// assignable to <paramref name="type"/> under the spawned network objects, without
        /// duplicates, by ascending instance id.</summary>
        internal static void FindAll(Type type, List<Component> results)
        {
            results.Clear();
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || manager.SpawnManager == null)
                return;

            foreach (NetworkObject spawned in manager.SpawnManager.SpawnedObjectsList)
            {
                if (spawned == null)
                    continue;

                spawned.GetComponentsInChildren<NetworkBehaviour>(false, Scratch);
                for (int i = 0; i < Scratch.Count; i++)
                {
                    NetworkBehaviour behaviour = Scratch[i];
                    if (behaviour != null && behaviour.gameObject.activeInHierarchy && type.IsInstanceOfType(behaviour))
                        results.Add(behaviour);
                }
            }

            Scratch.Clear();
            SortByInstanceId(results);

            // A behaviour under nested network objects was added once per enclosing object; equal ids are adjacent now.
            int kept = 0;
            for (int i = 0; i < results.Count; i++)
            {
                if (kept == 0 || results[kept - 1].GetInstanceID() != results[i].GetInstanceID())
                    results[kept++] = results[i];
            }

            if (kept < results.Count)
                results.RemoveRange(kept, results.Count - kept);
        }

        /// <summary>In-place shell sort: no delegate, no temporary array.</summary>
        private static void SortByInstanceId(List<Component> list)
        {
            for (int gap = list.Count / 2; gap > 0; gap /= 2)
            {
                for (int i = gap; i < list.Count; i++)
                {
                    Component item = list[i];
                    int id = item.GetInstanceID();
                    int j = i;
                    while (j >= gap && list[j - gap].GetInstanceID() > id)
                    {
                        list[j] = list[j - gap];
                        j -= gap;
                    }

                    list[j] = item;
                }
            }
        }
    }
}
