using System;
using System.Collections.Generic;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Core.Compat;
namespace Y4NGZCompany.Contracts.ShadowRaid
{
    internal static class BreachHardDriveItemRegistry
    {
        private const string DawnItemKey = "breach_hard_drive";
        private const string PrefabName = "LGU_BreachHardDriveItem";
        private const string ItemName = "Blacksite Hard Drive";
        private const float TargetMaxVisualDimension = 0.62f;
        private const float MinimumPickupWidth = 0.52f;
        private const float MinimumPickupHeight = 0.24f;
        private const float MinimumPickupDepth = 0.38f;

        /// <summary>Gap between the resting mesh's bottom face and the floor.</summary>
        private const float RestingFloorClearance = 0.015f;

        private static bool _registrationAttempted;

        /// <summary>Half the centred mesh height plus clearance: what Item.verticalOffset lifts the root by at rest.</summary>
        internal static float GroundVerticalOffset { get; private set; } = 0.12f;

        internal const int ScrapValue = 200;
        internal static GameObject Prefab { get; private set; }
        internal static Item ItemProperties { get; private set; }
        internal static bool Registered { get; private set; }

        internal static bool Register()
        {
            if (Registered && Prefab != null && ItemProperties != null)
                return true;
            if (_registrationAttempted)
                return Prefab != null && ItemProperties != null;

            _registrationAttempted = true;

            GameObject visualPrefab = ContractAssetLoader.BreachHardDriveVisualPrefab;
            if (visualPrefab == null)
            {
                ContractsBootstrap.Log?.LogWarning("[MoonContracts.Blacksite] Could not register hard drive item; bundled BreachHardDrive visual was not found.");
                return false;
            }

            try
            {
                Prefab = BuildItemPrefab(visualPrefab);
                ItemProperties = BuildItemProperties(Prefab);

                PhysicsProp prop = Prefab.GetComponent<PhysicsProp>();
                prop.itemProperties = ItemProperties;
                ItemProperties.spawnPrefab = Prefab;

                DawnLibCompat.FixMixerGroups(Prefab);
                DawnLibCompat.RegisterNetworkPrefab(Prefab);
                DawnLibCompat.RegisterItem(DawnItemKey, ItemProperties);

                Registered = true;
                ContractsBootstrap.Log?.LogInfo("[MoonContracts.Blacksite] Registered the shared Blacksite hard drive as a DawnLib item prefab.");
                ContractAssetLoader.LogRegisteredPrefab("[MoonContracts.Blacksite]", Prefab, registered: true);
                return true;
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogError($"[MoonContracts.Blacksite] Failed to register hard drive item prefab: {e}");
                if (Prefab != null)
                    UnityEngine.Object.DestroyImmediate(Prefab);
                Prefab = null;
                ItemProperties = null;
                return false;
            }
        }

        internal static bool TryGet(out Item itemProperties)
        {
            itemProperties = null;
            if (!Register())
                return false;

            itemProperties = ItemProperties;
            return itemProperties != null && itemProperties.spawnPrefab != null;
        }

        private static GameObject BuildItemPrefab(GameObject visualPrefab)
        {
            GameObject root = ContractAssetLoader.CreateHiddenPrefabRoot(PrefabName);
            ContractItemPrefabBuilder.MarkAsProp(root);

            ContractItemPrefabBuilder.AddNetworkObject(root, "Blacksite", PrefabName);

            Rigidbody body = root.AddComponent<Rigidbody>();
            body.isKinematic = false;
            body.useGravity = true;
            body.mass = 1.1f;
            body.drag = 0.15f;
            body.angularDrag = 4f;

            // Vanilla PocketItem always dereferences an AudioSource on the item root.
            // Missing it aborts the drive-to-drill inventory switch halfway through.
            AudioSource audio = root.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;
            audio.rolloffMode = AudioRolloffMode.Linear;
            audio.minDistance = 1f;
            audio.maxDistance = 12f;

            PhysicsProp prop = root.AddComponent<PhysicsProp>();
            prop.grabbable = true;
            prop.grabbableToEnemies = false;
            prop.isInFactory = false;
            prop.scrapValue = ScrapValue;
            prop.rotateObject = false;
            prop.propBody = body;
            prop.originalScale = Vector3.one;
            prop.customGrabTooltip = "Grab hard drive";

            GameObject visual = UnityEngine.Object.Instantiate(visualPrefab, root.transform, false);
            visual.name = "BreachHardDriveVisual";
            visual.transform.localPosition = Vector3.zero;
            visual.transform.localRotation = Quaternion.identity;
            visual.transform.localScale = Vector3.one;
            ContractItemPrefabBuilder.StripRuntimeComponents(visual);
            NormalizeVisual(root.transform, visual);

            BoxCollider collider = CreatePickupCollider(root, visual);
            prop.propColliders = collider != null ? new Collider[] { collider } : Array.Empty<Collider>();
            prop.mainObjectRenderer = visual.GetComponentInChildren<MeshRenderer>(true);

            SetupScanNode(root, collider);
            root.AddComponent<BreachHardDriveItem>();

            return root;
        }

        private static Item BuildItemProperties(GameObject prefab)
        {
            Item item = ScriptableObject.CreateInstance<Item>();
            item.name = "LGU Blacksite Hard Drive Item";
            item.itemName = ItemName;
            item.itemIcon = ShadowRaidItemIcons.HardDrive;
            item.spawnPositionTypes = new List<ItemGroup>();
            item.twoHanded = false;
            item.twoHandedAnimation = false;
            item.canBeGrabbedBeforeGameStart = true;
            item.disallowUtilitySlot = true;
            item.weight = 1.03f;
            item.itemSpawnsOnGround = true;
            item.isConductiveMetal = true;
            item.isScrap = true;
            item.creditsWorth = ScrapValue;
            item.minValue = ScrapValue;
            item.maxValue = ScrapValue;
            item.spawnPrefab = prefab;
            item.requiresBattery = false;
            item.grabAnimationTime = 0.25f;
            item.syncGrabFunction = true;
            item.syncUseFunction = true;
            item.syncDiscardFunction = true;
            item.toolTips = Array.Empty<string>();
            item.meshVariants ??= Array.Empty<Mesh>();
            item.materialVariants ??= Array.Empty<Material>();
            item.clinkAudios ??= Array.Empty<AudioClip>();
            item.verticalOffset = GroundVerticalOffset;
            item.floorYOffset = 0;
            item.allowDroppingAheadOfPlayer = true;
            item.restingRotation = Vector3.zero;
            item.rotationOffset = Vector3.zero;
            item.positionOffset = Vector3.zero;
            item.meshOffset = false;
            item.canBeInspected = true;
            return item;
        }

        // The mesh is centred on the pickup root, the way vanilla scrap is, and Item.verticalOffset
        // lifts the root off the floor at rest. Centring keeps the drive on the hand anchor while
        // held and on a soldier's carry anchor, instead of a half-height above either.
        private static void NormalizeVisual(Transform root, GameObject visual)
        {
            if (root == null || visual == null || !ContractItemPrefabBuilder.TryGetLocalRendererBounds(root, visual, out Bounds bounds))
                return;

            float max = Mathf.Max(bounds.size.x, bounds.size.y, bounds.size.z, 0.001f);
            visual.transform.localScale *= TargetMaxVisualDimension / max;
            if (!ContractItemPrefabBuilder.TryGetLocalRendererBounds(root, visual, out bounds))
                return;

            visual.transform.localPosition -= bounds.center;
            if (!ContractItemPrefabBuilder.TryGetLocalRendererBounds(root, visual, out bounds))
                return;

            GroundVerticalOffset = Mathf.Max(0.02f, bounds.extents.y + RestingFloorClearance);
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Blacksite] Hard drive visual centred on pickup root: size={bounds.size.x:0.00},{bounds.size.y:0.00},{bounds.size.z:0.00}, " +
                $"center={bounds.center.x:0.00},{bounds.center.y:0.00},{bounds.center.z:0.00}, verticalOffset={GroundVerticalOffset:0.00}.");
        }

        private static BoxCollider CreatePickupCollider(GameObject root, GameObject visual)
        {
            BoxCollider collider = ContractItemPrefabBuilder.ReplaceCollidersWithPickupBox(root);
            if (ContractItemPrefabBuilder.TryGetLocalRendererBounds(root.transform, visual, out Bounds bounds))
            {
                collider.center = bounds.center;
                collider.size = new Vector3(
                    Mathf.Max(MinimumPickupWidth, bounds.size.x + 0.05f),
                    Mathf.Max(MinimumPickupHeight, bounds.size.y + 0.04f),
                    Mathf.Max(MinimumPickupDepth, bounds.size.z + 0.05f));
            }
            else
            {
                collider.center = new Vector3(0f, MinimumPickupHeight * 0.5f, 0f);
                collider.size = new Vector3(MinimumPickupWidth, MinimumPickupHeight, MinimumPickupDepth);
            }

            ContractItemPrefabBuilder.MarkAsProp(collider.gameObject);
            return collider;
        }

        private static void SetupScanNode(GameObject root, BoxCollider pickupCollider)
        {
            ScanNodeProperties scanNode = ContractItemPrefabBuilder.AddPickupScanNode(
                root,
                pickupCollider,
                upOffset: 0.08f,
                fallbackPosition: new Vector3(0f, 0.18f, 0f),
                sizePad: 0.08f,
                fallbackSize: new Vector3(0.42f, 0.24f, 0.36f),
                headerText: ItemName,
                subText: "contract data");
            scanNode.scrapValue = ScrapValue;
        }
    }
}
