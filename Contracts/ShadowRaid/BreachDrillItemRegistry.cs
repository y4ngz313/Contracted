using System;
using System.Collections.Generic;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Core.Compat;
namespace Y4NGZCompany.Contracts.ShadowRaid
{
    internal static class BreachDrillItemRegistry
    {
        private const string DawnItemKey = "breach_drill";
        private const string PrefabName = "LGU_BreachDrillItem";
        private const string ItemName = "Shadow Raid Drill";
        private const float MinimumRootPickupWidth = 1.7f;
        private const float MinimumRootPickupHeight = 1.35f;
        private const float MinimumRootPickupDepth = 2.05f;
        private const float FallbackPickupRootGroundOffset = MinimumRootPickupHeight * 0.5f;
        private const float VisualFloorClearance = 0.03f;

        // --- Resting pose ------------------------------------------------------------------------
        // The visual is centred on the pickup root, its long axis is +Z (the pickup collider
        // minimums are 1.7 x 1.35 x 2.05, i.e. depth dominant) and its authored identity pose is
        // the drilling pose: standing on its base with the bit pointing horizontally forward, which
        // is exactly what AlignToContainer assumes when it only ever yaws the drill into the
        // container. DrillRestingRotation is the x/z euler vanilla forces once the item has settled
        // on the floor (y stays free); Item.verticalOffset lifts the root by half the mesh height.
        //
        // BreachDrillItem centres the drill between HoldForward's animated hands in each view,
        // bit forward. UpdateCarriedRepresentation scales
        // the visual root down while a player carries it so the ~1.5 m body does not swallow the
        // camera.
        private static readonly Vector3 DrillRestingRotation = Vector3.zero;
        // ------------------------------------------------------------------------------------------

        private static bool _registrationAttempted;

        internal static GameObject Prefab { get; private set; }
        internal static Item ItemProperties { get; private set; }
        internal static bool Registered { get; private set; }
        internal static float GroundVerticalOffset { get; private set; } = 0.7f;

        /// <summary>Name of the visual root instantiated under the pickup root; the carried representation scales this transform.</summary>
        internal const string VisualRootName = "BreachDrillVisual";

        /// <summary>Full-size renderer bounds of the centred visual in the pickup root's frame; sizes the carried representation.</summary>
        internal static Vector3 VisualSize { get; private set; } = new Vector3(1.7f, 1.35f, 2.05f);

        internal static bool Register()
        {
            if (Registered && Prefab != null && ItemProperties != null)
                return true;
            if (_registrationAttempted)
                return Prefab != null && ItemProperties != null;

            _registrationAttempted = true;

            GameObject visualPrefab = ContractAssetLoader.GetPreparedInteriorSupportPrefab(ContractsBootstrap.ShadowRaidDrillPrefabName.Value);
            if (visualPrefab == null)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.ShadowRaid] Could not register Shadow Raid drill item; bundled visual '{ContractsBootstrap.ShadowRaidDrillPrefabName.Value}' was not found.");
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
                ContractsBootstrap.Log?.LogInfo("[MoonContracts.ShadowRaid] Registered Shadow Raid drill as a DawnLib item prefab.");
                ContractAssetLoader.LogRegisteredPrefab("[MoonContracts.ShadowRaid]", Prefab, registered: true);
                return true;
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogError(
                    $"[MoonContracts.ShadowRaid] Failed to register Shadow Raid drill item prefab: {e}; " +
                    "the drill is unavailable this session; check the exception, the DawnLib registration and the bundled drill visual.");
                if (Prefab != null)
                    UnityEngine.Object.DestroyImmediate(Prefab);
                Prefab = null;
                ItemProperties = null;
                return false;
            }
        }

        internal static bool TryGet(out GameObject prefab, out Item itemProperties)
        {
            if (!Register())
            {
                prefab = null;
                itemProperties = null;
                return false;
            }

            prefab = Prefab;
            itemProperties = ItemProperties;
            return prefab != null && itemProperties != null;
        }

        private static GameObject BuildItemPrefab(GameObject visualPrefab)
        {
            GameObject root = ContractAssetLoader.CreateHiddenPrefabRoot(PrefabName);
            root.transform.localScale = Vector3.one;
            ContractItemPrefabBuilder.MarkAsProp(root);

            ContractItemPrefabBuilder.AddNetworkObject(root, "Blacksite", PrefabName);

            Rigidbody body = root.AddComponent<Rigidbody>();
            body.isKinematic = false;
            body.useGravity = true;
            body.mass = 10f;
            body.drag = 0.12f;
            body.angularDrag = 8f;
            body.constraints = RigidbodyConstraints.FreezeRotation;

            PhysicsProp prop = root.AddComponent<PhysicsProp>();
            prop.grabbable = true;
            prop.grabbableToEnemies = false;
            prop.isInFactory = false;
            prop.scrapValue = 0;
            prop.rotateObject = false;
            prop.propBody = body;
            prop.originalScale = Vector3.one;
            prop.customGrabTooltip = "Grab Shadow Raid drill";

            AudioSource audio = root.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;
            audio.rolloffMode = AudioRolloffMode.Linear;
            audio.minDistance = 2f;
            audio.maxDistance = 26f;
            audio.volume = 0.28f;

            GameObject visual = UnityEngine.Object.Instantiate(visualPrefab, root.transform, false);
            visual.name = "BreachDrillVisual";
            visual.transform.localPosition = Vector3.zero;
            visual.transform.localRotation = Quaternion.identity;
            visual.transform.localScale = Vector3.one;
            StripNonVisualItemComponents(visual);
            CenterVisualOnPickupRoot(root, visual);

            PromoteAnchor(root.transform, visual.transform, "AttachPoint");
            PromoteAnchor(root.transform, visual.transform, "ActualDrillTip");
            PromoteAnchor(root.transform, visual.transform, "DrillTip");
            PromoteAnchor(root.transform, visual.transform, "SparkOrigin");
            PromoteAnchor(root.transform, visual.transform, "ScreenAnchor");

            BoxCollider rootCollider = CreatePickupCollider(root, visual);
            prop.propColliders = rootCollider != null ? new Collider[] { rootCollider } : Array.Empty<Collider>();
            prop.mainObjectRenderer = visual.GetComponentInChildren<MeshRenderer>(true);

            SetupScanNode(root, rootCollider);

            BreachDrillItem drill = root.AddComponent<BreachDrillItem>();
            drill.InitializeRuntime(MoonContractState.GetShadowRaidDrillDurationSecondsForCurrentMoon(), ItemName);

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.ShadowRaid] Shadow Raid drill item collider ready: layer={root.layer}, tag={root.tag}, center={FormatVector(rootCollider.center)}, size={FormatVector(rootCollider.size)}.");
            return root;
        }

        private static Item BuildItemProperties(GameObject prefab)
        {
            Item item = ScriptableObject.CreateInstance<Item>();
            item.name = "LGU Shadow Raid Drill Item";
            item.itemName = ItemName;
            item.itemIcon = ShadowRaidItemIcons.Drill;
            item.spawnPositionTypes = new List<ItemGroup>();
            item.twoHanded = true;
            item.twoHandedAnimation = true;
            item.grabAnim = "HoldForward";
            item.disableHandsOnWall = true;
            item.canBeGrabbedBeforeGameStart = true;
            item.disallowUtilitySlot = true;
            item.weight = 1.2f;
            item.itemSpawnsOnGround = true;
            item.isConductiveMetal = true;
            item.isScrap = false;
            item.creditsWorth = 0;
            item.minValue = 0;
            item.maxValue = 0;
            item.spawnPrefab = prefab;
            item.requiresBattery = false;
            item.batteryUsage = 0f;
            item.automaticallySetUsingPower = false;
            item.grabAnimationTime = 0.4f;
            item.syncGrabFunction = true;
            item.syncUseFunction = true;
            item.syncDiscardFunction = true;
            item.syncInteractLRFunction = true;
            item.toolTips = new[] { "Drop in front of the container lock" };
            item.meshVariants ??= Array.Empty<Mesh>();
            item.materialVariants ??= Array.Empty<Material>();
            item.clinkAudios ??= Array.Empty<AudioClip>();
            item.verticalOffset = GroundVerticalOffset;
            item.floorYOffset = 0;
            item.allowDroppingAheadOfPlayer = true;
            // Resting: the mesh stays centred on the pickup root and verticalOffset is what lifts the
            // root so the drill rests on the floor instead of through it. Carried: zero hand-frame
            // offsets; BreachDrillItem owns both held poses (see the note above).
            item.restingRotation = DrillRestingRotation;
            item.rotationOffset = Vector3.zero;
            item.positionOffset = Vector3.zero;
            item.meshOffset = false;
            item.canBeInspected = true;
            return item;
        }

        // Vanilla scrap keeps its mesh centred on the pickup root and lets Item.verticalOffset raise the
        // root off the floor when the item rests. Baking the whole ground offset into the visual's
        // local Y instead would leave the mesh hanging ~1.2m under the hand anchor while held.
        private static void CenterVisualOnPickupRoot(GameObject root, GameObject visual)
        {
            if (root == null || visual == null)
                return;

            if (!ContractItemPrefabBuilder.TryGetLocalRendererBounds(root.transform, visual, out Bounds bounds))
                return;

            visual.transform.localPosition -= bounds.center;
            if (!ContractItemPrefabBuilder.TryGetLocalRendererBounds(root.transform, visual, out bounds))
                return;

            // With the mesh centred on the root, the root has to sit half a mesh height (measured in the
            // resting pose, so a tilted restingRotation stays correct) above the floor for the drill to
            // look like it is standing on the ground rather than sunk into it.
            GroundVerticalOffset = Mathf.Max(0.05f, GetRestingHalfHeight(bounds) + VisualFloorClearance);
            VisualSize = bounds.size;

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.ShadowRaid] Shadow Raid drill visual centred on pickup root: size={FormatVector(bounds.size)}, " +
                $"center={FormatVector(bounds.center)}, verticalOffset={GroundVerticalOffset:0.00}, " +
                $"restingRotation={FormatVector(DrillRestingRotation)}; carried representation is scaled by BreachDrillItem.UpdateCarriedRepresentation.");
        }

        // Half height of the centred mesh once DrillRestingRotation is applied about the root pivot.
        private static float GetRestingHalfHeight(Bounds localBounds)
        {
            Quaternion resting = Quaternion.Euler(DrillRestingRotation);
            Vector3 extents = localBounds.extents;
            float half = 0f;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3(
                    (i & 1) == 0 ? -extents.x : extents.x,
                    (i & 2) == 0 ? -extents.y : extents.y,
                    (i & 4) == 0 ? -extents.z : extents.z);
                half = Mathf.Max(half, Mathf.Abs((resting * corner).y));
            }

            return half;
        }

        private static BoxCollider CreatePickupCollider(GameObject root, GameObject visual)
        {
            BoxCollider colliderRoot = ContractItemPrefabBuilder.ReplaceCollidersWithPickupBox(root);
            if (ContractItemPrefabBuilder.TryGetLocalRendererBounds(root.transform, visual, out Bounds bounds))
            {
                colliderRoot.center = bounds.center;
                colliderRoot.size = new Vector3(
                    Mathf.Max(MinimumRootPickupWidth, Mathf.Abs(bounds.size.x) + 0.35f),
                    Mathf.Max(MinimumRootPickupHeight, Mathf.Abs(bounds.size.y) + 0.35f),
                    Mathf.Max(MinimumRootPickupDepth, Mathf.Abs(bounds.size.z) + 0.45f));
            }
            else
            {
                // No renderers to measure: assume a root-centred body of the minimum pickup size, so the
                // collider stays on the pivot and the resting offset is just half that body height.
                GroundVerticalOffset = FallbackPickupRootGroundOffset + VisualFloorClearance;
                colliderRoot.center = Vector3.zero;
                colliderRoot.size = new Vector3(MinimumRootPickupWidth, MinimumRootPickupHeight, MinimumRootPickupDepth);
            }

            ContractItemPrefabBuilder.MarkAsProp(colliderRoot.gameObject);
            return colliderRoot;
        }

        private static void SetupScanNode(GameObject root, BoxCollider pickupCollider)
        {
            ScanNodeProperties scanNode = ContractItemPrefabBuilder.AddPickupScanNode(
                root,
                pickupCollider,
                upOffset: 0.2f,
                fallbackPosition: new Vector3(0f, 0.75f, 0f),
                sizePad: 0.15f,
                fallbackSize: new Vector3(1.3f, 0.9f, 1.3f),
                headerText: ItemName,
                subText: "drop near Shadow Raid container");
            scanNode.scrapValue = 0;
        }

        private static void PromoteAnchor(Transform root, Transform visualRoot, string name)
        {
            if (root == null || visualRoot == null || root.Find(name) != null)
                return;

            Transform source = FindDeepChild(visualRoot, name);
            if (source == null)
                return;

            Transform anchor = new GameObject(name).transform;
            anchor.SetParent(root, false);
            anchor.localPosition = root.InverseTransformPoint(source.position);
            anchor.localRotation = Quaternion.Inverse(root.rotation) * source.rotation;
            anchor.localScale = source.lossyScale;
        }

        private static Transform FindDeepChild(Transform root, string name)
        {
            if (root == null)
                return null;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (string.Equals(child.name, name, StringComparison.OrdinalIgnoreCase))
                    return child;

                Transform nested = FindDeepChild(child, name);
                if (nested != null)
                    return nested;
            }

            return null;
        }

        private static void StripNonVisualItemComponents(GameObject root)
        {
            if (root == null)
                return;

            Component[] components = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                if (component == null || component is Transform)
                    continue;

                if (component is NetworkObject
                    || component is NetworkBehaviour
                    || component is NetworkTransform
                    || component is Rigidbody
                    || component is Collider
                    || component is AudioSource
                    || component is ScanNodeProperties)
                {
                    UnityEngine.Object.DestroyImmediate(component);
                }
            }
        }

        private static string FormatVector(Vector3 value)
        {
            return $"{value.x:0.0},{value.y:0.0},{value.z:0.0}";
        }
    }
}
