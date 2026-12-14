using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>Round-owned value publication, independent of the enemy or fixture that made the scrap.</summary>
    internal sealed class ContractScrapValueSync : NetworkBehaviour
    {
        private sealed class Entry
        {
            internal NetworkObjectReference Reference;
            internal GrabbableObject Item;
            internal ulong Revision;
            internal int Value;
            internal bool CountInLevel;
            internal bool Applied;
            internal bool Retired;
        }

        private static GameObject _prefab;
        private static ContractScrapValueSync _instance;
        private readonly Dictionary<ulong, Entry> _entries = new Dictionary<ulong, Entry>();
        private ulong _revision;

        internal static void Register()
        {
            if (_prefab != null)
                return;
            _prefab = ContractAssetLoader.CreateHiddenPrefabRoot("ContractScrapValueSync");
            NetworkObject obj = _prefab.AddComponent<NetworkObject>();
            obj.SynchronizeTransform = false;
            obj.DontDestroyWithOwner = true;
            ContractAssetLoader.AssignStableNetworkHash(obj, "Contracts", "ScrapValueSync");
            _prefab.AddComponent<ContractScrapValueSync>();
            DawnLibCompat.RegisterNetworkPrefab(_prefab);
        }

        internal static bool Ready => _instance != null && _instance.IsServer && _instance.IsSpawned;

        internal static void BeginRoundServer()
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer || _prefab == null)
                return;
            if (_instance != null && _instance.IsSpawned)
                _instance.NetworkObject.Despawn(true);
            GameObject root = Instantiate(_prefab);
            root.hideFlags = HideFlags.None;
            root.SetActive(true);
            root.GetComponent<NetworkObject>().Spawn(false);
        }

        internal static bool PublishServer(GrabbableObject item, int value, bool addToLevelTotal)
        {
            if (!Ready || item == null || item.NetworkObject == null || !item.NetworkObject.IsSpawned ||
                (addToLevelTotal && RoundManager.Instance == null))
            {
                ContractsBootstrap.Log?.LogError("[Contracts.ScrapValue] Cannot publish without the round owner and a spawned item.");
                return false;
            }
            ulong id = item.NetworkObjectId;
            if (_instance._entries.TryGetValue(id, out Entry existing) && existing.Item == item && !existing.Retired)
                return existing.Value == value && existing.CountInLevel == addToLevelTotal;
            var entry = new Entry
            {
                Reference = new NetworkObjectReference(item.NetworkObject), Item = item,
                Revision = ++_instance._revision, Value = Mathf.Max(0, value), CountInLevel = addToLevelTotal,
            };
            _instance._entries[id] = entry;
            Apply(entry);
            _instance.PublishClientRpc(entry.Reference, entry.Revision, entry.Value, entry.CountInLevel);
            return true;
        }

        public override void OnNetworkSpawn()
        {
            _instance = this;
            if (!IsServer)
                RequestReplayServerRpc();
        }

        public override void OnNetworkDespawn()
        {
            _entries.Clear();
            if (_instance == this)
                _instance = null;
            base.OnNetworkDespawn();
        }

        // The owner is spawned before any contract output. A late join requests its snapshot only
        // after NGO has spawned the owner locally; unresolved item references wait for item spawn.
        [ServerRpc(RequireOwnership = false)]
        private void RequestReplayServerRpc(ServerRpcParams rpcParams = default)
        {
            var target = new ClientRpcParams
            {
                Send = new ClientRpcSendParams { TargetClientIds = new[] { rpcParams.Receive.SenderClientId } },
            };
            foreach (Entry entry in _entries.Values)
                if (!entry.Retired && entry.Item != null && entry.Item.NetworkObject.IsSpawned)
                    PublishClientRpc(entry.Reference, entry.Revision, entry.Value, entry.CountInLevel, target);
        }

        [ClientRpc]
        private void PublishClientRpc(NetworkObjectReference reference, ulong revision, int value, bool countInLevel, ClientRpcParams target = default)
        {
            if (IsServer)
                return;
            ulong id = reference.NetworkObjectId;
            if (_entries.TryGetValue(id, out Entry previous) && previous.Revision >= revision)
                return;
            var entry = new Entry { Reference = reference, Revision = revision, Value = value, CountInLevel = countInLevel };
            _entries[id] = entry;
            TryApply(entry);
        }

        [ClientRpc]
        private void RetireClientRpc(ulong id, ulong revision)
        {
            if (IsServer)
                return;
            if (!_entries.TryGetValue(id, out Entry entry) || entry.Revision <= revision)
                _entries[id] = new Entry { Revision = revision, Retired = true };
        }

        private void LateUpdate()
        {
            if (!IsSpawned)
                return;
            foreach (KeyValuePair<ulong, Entry> pair in _entries)
            {
                Entry entry = pair.Value;
                if (entry.Retired)
                    continue;
                if (IsServer)
                {
                    if (entry.Item == null || !entry.Item.NetworkObject.IsSpawned)
                    {
                        entry.Retired = true;
                        RetireClientRpc(pair.Key, entry.Revision);
                    }
                }
                else if (!entry.Applied)
                {
                    TryApply(entry);
                }
                else if (entry.Item == null || !entry.Item.NetworkObject.IsSpawned)
                {
                    // Keep a tombstone: duplicate/replayed packets must not bind to a reused ID.
                    entry.Retired = true;
                }
            }
        }

        private static void TryApply(Entry entry)
        {
            if (!entry.Reference.TryGet(out NetworkObject obj))
                return;
            entry.Item = obj.GetComponent<GrabbableObject>();
            if (entry.Item != null)
                Apply(entry);
        }

        private static void Apply(Entry entry)
        {
            if (entry.Applied || (entry.CountInLevel && RoundManager.Instance == null))
                return;
            entry.Item.SetScrapValue(entry.Value);
            if (entry.CountInLevel)
                RoundManager.Instance.totalScrapValueInLevel += entry.Value;
            entry.Applied = true;
        }

        [HarmonyPatch(typeof(StartOfRound))]
        internal static class Lifecycle
        {
            [HarmonyPrefix, HarmonyPatch("StartGame")]
            private static void StartGamePrefix() => BeginRoundServer();
        }
    }
}
