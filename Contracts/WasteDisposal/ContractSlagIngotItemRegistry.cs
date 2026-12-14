using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Experience.Scan;

namespace Y4NGZCompany.Contracts.WasteDisposal
{
    internal static class ContractSlagIngotItemRegistry
    {
        internal const string DisplayName = "Fused Slag Ingot";
        private static bool _attempted;
        internal static GameObject Prefab { get; private set; }
        internal static Item ItemProperties { get; private set; }

        internal static bool EnsureRegistered()
        {
            if (_attempted)
                return Prefab != null && ItemProperties != null;
            _attempted = true;
            GameObject visual = ContractSlagIngotAssets.Visual;
            if (visual == null || ContractSlagIngotAssets.Icon == null)
                return false;
            GameObject root = null;
            try
            {
                root = ContractAssetLoader.CreateHiddenPrefabRoot("ContractSlagIngot");
                root.layer = LayerMask.NameToLayer("Props");
                root.tag = "PhysicsProp";
                NetworkObject obj = root.AddComponent<NetworkObject>();
                obj.SynchronizeTransform = true;
                obj.SceneMigrationSynchronization = true;
                obj.DontDestroyWithOwner = true;
                ContractAssetLoader.AssignStableNetworkHash(obj, "WasteDisposal", "ContractSlagIngot");
                Rigidbody body = root.AddComponent<Rigidbody>();
                body.mass = 1.1f;
                body.useGravity = true;
                body.angularDrag = 4f;
                AudioSource audio = root.AddComponent<AudioSource>();
                audio.playOnAwake = false;
                audio.spatialBlend = 1f;
                audio.rolloffMode = AudioRolloffMode.Linear;
                audio.minDistance = 1f;
                audio.maxDistance = 12f;
                PhysicsProp prop = root.AddComponent<PhysicsProp>();
                prop.grabbable = true;
                prop.grabbableToEnemies = false;
                prop.propBody = body;
                prop.originalScale = Vector3.one;
                prop.customGrabTooltip = "Grab ingot";
                GameObject model = UnityEngine.Object.Instantiate(visual, root.transform, false);
                // The sidecar's scale-one, base-centre pivot and identity rotation are authoritative.
                MeshRenderer renderer = model.GetComponentInChildren<MeshRenderer>(true);
                if (renderer == null)
                    throw new InvalidOperationException("ContractSlagIngot has no renderer.");
                Bounds bounds = renderer.localBounds;
                BoxCollider collider = root.AddComponent<BoxCollider>();
                collider.center = root.transform.InverseTransformPoint(renderer.transform.TransformPoint(bounds.center));
                collider.size = bounds.size;
                prop.mainObjectRenderer = renderer;
                prop.propColliders = new Collider[] { collider };
                root.AddComponent<WasteDisposalItemProtection>();

                GameObject scan = ContractItemPrefabBuilder.CreateScanNodeVolume(root, collider.center, collider.size);
                ScanNodeProperties node = scan.AddComponent<ScanNodeProperties>();
                ScanNodePolicy.Apply(node, ScanNodeRole.Pickup, ScanNodePolicy.Scrap, DisplayName, "Value: $0");

                Item item = ScriptableObject.CreateInstance<Item>();
                item.name = "ContractSlagIngot Item";
                item.itemName = DisplayName;
                item.itemIcon = ContractSlagIngotAssets.Icon;
                item.spawnPositionTypes = new List<ItemGroup>();
                item.isScrap = true;
                item.isConductiveMetal = true;
                item.weight = 1.03f;
                item.canBeGrabbedBeforeGameStart = true;
                // The host supplies a verified resting position. A second vanilla
                // floor search on each peer can put the item on a different level.
                item.itemSpawnsOnGround = false;
                item.spawnPrefab = root;
                item.grabAnimationTime = 0.25f;
                item.syncGrabFunction = true;
                item.syncUseFunction = true;
                item.syncDiscardFunction = true;
                item.toolTips = Array.Empty<string>();
                item.meshVariants ??= Array.Empty<Mesh>();
                item.materialVariants ??= Array.Empty<Material>();
                item.clinkAudios ??= Array.Empty<AudioClip>();
                item.allowDroppingAheadOfPlayer = true;
                item.canBeInspected = true;
                prop.itemProperties = item;
                DawnLibCompat.FixMixerGroups(root);
                DawnLibCompat.RegisterNetworkPrefab(root);
                DawnLibCompat.RegisterItem("contract_slag_ingot", item);
                Prefab = root;
                ItemProperties = item;
                return true;
            }
            catch (Exception e)
            {
                if (root != null)
                    UnityEngine.Object.DestroyImmediate(root);
                ContractsBootstrap.Log?.LogError("[WasteDisposal.Ingot] Registration failed: " + e);
                return false;
            }
        }

        // The feed side is local +Z. Try the centre first, then either side
        // within the same front clearance used by the fixture placement checks.
        internal static bool TryFindOutput(Transform furnace, out Vector3 position)
        {
            position = default;
            if (Prefab == null || !Prefab.TryGetComponent(out BoxCollider box))
                return false;
            int mask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
            Vector3 half = box.size * 0.5f;
            for (int i = 0; i < 6; i++)
            {
                float side = i % 3 == 0 ? 0f : i % 3 == 1 ? -0.62f : 0.62f;
                Vector3 probe = furnace.TransformPoint(new Vector3(side, 0f, i < 3 ? 1.36f : 1.85f));
                if (!Physics.Raycast(probe + Vector3.up * 0.45f, Vector3.down, out var hit, 0.8f, mask, QueryTriggerInteraction.Ignore)
                    || hit.normal.y < 0.94f || hit.transform.IsChildOf(furnace))
                    continue;

                // The prefab is spawned with identity rotation and a base-centre pivot.
                // Sample its corners so it cannot balance on a lip or clip a slope.
                float top = hit.point.y;
                bool supported = true;
                for (int corner = 0; corner < 4; corner++)
                {
                    Vector3 offset = new Vector3((corner & 1) == 0 ? -half.x : half.x, 0f,
                        (corner & 2) == 0 ? -half.z : half.z);
                    if (!Physics.Raycast(hit.point + offset + Vector3.up * 0.14f, Vector3.down,
                            out var edge, 0.28f, mask, QueryTriggerInteraction.Ignore)
                        || edge.normal.y < 0.94f || edge.transform.IsChildOf(furnace))
                    {
                        supported = false;
                        break;
                    }
                    top = Mathf.Max(top, edge.point.y);
                }
                if (!supported) continue;

                Vector3 candidate = new Vector3(probe.x, top + 0.02f, probe.z);
                Vector3 clearance = new Vector3(half.x + 0.04f, Mathf.Max(0.38f, half.y), half.z + 0.04f);
                if (Physics.CheckBox(candidate + Vector3.up * clearance.y, clearance,
                        Quaternion.identity, mask, QueryTriggerInteraction.Ignore))
                    continue;
                position = candidate;
                return true;
            }
            return false;
        }

        internal static bool TrySpawnServer(Vector3 position, int value)
        {
            if (value <= 0 || !ContractScrapValueSync.Ready || RoundManager.Instance == null || !EnsureRegistered())
                return false;
            GameObject instance = null;
            try
            {
                instance = UnityEngine.Object.Instantiate(Prefab, position, Quaternion.identity, StartOfRound.Instance?.propsContainer);
                instance.hideFlags = HideFlags.None;
                instance.SetActive(true);
                PhysicsProp prop = instance.GetComponent<PhysicsProp>();
                prop.isInFactory = true;
                prop.startFallingPosition = instance.transform.localPosition;
                prop.targetFloorPosition = prop.startFallingPosition;
                prop.fallTime = 0f;
                NetworkObject obj = instance.GetComponent<NetworkObject>();
                obj.Spawn();
                // A3-F6: burned scrap was already counted in RoundManager.totalScrapValueInLevel
                // at generation time; pass addToLevelTotal=false so the ingot does not double-count it.
                if (ContractScrapValueSync.PublishServer(prop, value, addToLevelTotal: false))
                    return true;
            }
            catch (Exception e)
            {
                if (LogGate.Once("Contracted.WasteDisposal.ingotSpawnFailed", LogScope.Round))
                    ContractsBootstrap.Log?.LogError($"[MoonContracts.WasteDisposal] Ingot spawn failed; restoring inputs: {e.GetType().Name}: {e.Message}");
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts.WasteDisposal] Ingot spawn exception detail: {e}");
            }
            if (instance != null)
            {
                NetworkObject obj = instance.GetComponent<NetworkObject>();
                if (obj != null && obj.IsSpawned)
                    obj.Despawn(true);
                else
                    UnityEngine.Object.Destroy(instance);
            }
            return false;
        }
    }
}
