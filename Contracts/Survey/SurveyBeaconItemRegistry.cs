using System;
using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Core.Compat;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Contracts.Survey
{
    /// <summary>
    /// Builds the Survey Beacon item prefab around the bundled <c>SurveyBeacon</c> visual and
    /// registers it as a network prefab and DawnLib item. Mirrors
    /// <see cref="ShadowRaid.BreachHardDriveItemRegistry"/>. When the visual, or its
    /// <c>Screen_Arrow</c> child, is missing from <c>lgucontracts.bundle</c> nothing registers,
    /// start-up logs one Error, and the survey spawn delivers no beacon.
    /// </summary>
    internal static class SurveyBeaconItemRegistry
    {
        private const string DawnItemKey = "survey_beacon";
        private const string PrefabName = "LGU_SurveyBeaconItem";
        internal const string ItemName = "Survey Beacon";
        internal const string VisualName = "SurveyBeaconVisual";
        internal const string PickupProxyName = "Pickup";
        internal const string ScreenArrowName = "Screen_Arrow";
        /// <summary>The vanilla item whose drop sound (DropMetalBox) the beacon plays when it lands.</summary>
        private const string DropSoundDonorItemName = "Extension ladder";

        /// <summary>
        /// The beacon closes to 0.476 x 0.50 x 0.227 m including the mast stub;
        /// anything far past that is a unit slip.
        /// </summary>
        private const float MaximumVisualDimension = 0.65f;
        private const float MinimumPickupWidth = 0.40f;
        private const float MinimumPickupHeight = 0.25f;
        private const float MinimumPickupDepth = 0.18f;
        /// <summary>Body bottom in the item frame; the origin is the body centre.</summary>
        internal const float BodyBottomLocalY = -0.15f * InstrumentScale;
        internal const float InstrumentScale = 0.60f;

        private static bool _registrationAttempted;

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

            GameObject visualPrefab = ContractAssetLoader.SurveyBeaconVisualPrefab;
            if (visualPrefab == null || FindChildByName(visualPrefab.transform, ScreenArrowName) == null)
            {
                if (LogGate.Once("Contracted.Survey.BeaconPrefabMissing", LogScope.Session))
                {
                    ContractsBootstrap.Log?.LogError(
                        "[MoonContracts.Survey] SurveyBeacon prefab with a Screen_Arrow child is not in lgucontracts.bundle; " +
                        "the Survey Beacon item is not registered and the Survey contract cannot deliver beacons; " +
                        "reinstall Contracted so lgucontracts.bundle matches the DLL.");
                }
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
                ContractsBootstrap.Log?.LogInfo("[MoonContracts.Survey] Registered the Survey Beacon item prefab.");
                ContractAssetLoader.LogRegisteredPrefab("[MoonContracts.Survey]", Prefab, registered: true);
                return true;
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogError(
                    $"[MoonContracts.Survey] Failed to register the Survey Beacon item prefab: {e}; " +
                    "the Survey Beacon item is not registered and the Survey contract cannot deliver beacons; " +
                    "check the exception and that lgucontracts.bundle matches the DLL.");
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

        /// <summary>
        /// Gives the beacon item the donor item's drop sound, read from the game's item list, so
        /// vanilla plays it through the beacon's root audio source when it lands. Returns at once
        /// once the sound is set. A miss leaves the beacon silent on landing and logs once a session.
        /// </summary>
        internal static void EnsureDropSound()
        {
            Item beacon = ItemProperties;
            if (beacon == null)
                return;

            StartOfRound start = StartOfRound.Instance;
            List<Item> items = start != null && start.allItemsList != null ? start.allItemsList.itemsList : null;
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    Item item = items[i];
                    if (item == null)
                        continue;

                    if (string.Equals(item.itemName, DropSoundDonorItemName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (beacon.dropSFX == null && item.dropSFX != null)
                            beacon.dropSFX = item.dropSFX;
                        if (beacon.grabSFX == null && item.grabSFX != null)
                            beacon.grabSFX = item.grabSFX;
                        if (beacon.pocketSFX == null && item.pocketSFX != null)
                            beacon.pocketSFX = item.pocketSFX;
                    }
                }
            }

            if (beacon.dropSFX != null)
                return;

            if (LogGate.Once("Contracted.Survey.dropSoundDonorMissing", LogScope.Session))
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Survey] No item named '{DropSoundDonorItemName}' with a drop sound is in the game's item list; " +
                    "the Survey Beacon lands without a drop sound; check that no mod removed or renamed that vanilla item.");
            }
        }

        private static GameObject BuildItemPrefab(GameObject visualPrefab)
        {
            GameObject root = ContractAssetLoader.CreateHiddenPrefabRoot(PrefabName);
            ContractItemPrefabBuilder.MarkAsProp(root);

            ContractItemPrefabBuilder.AddNetworkObject(root, "Survey", PrefabName);

            // Vanilla items carry no Rigidbody; GrabbableObject moves them to the floor
            // itself and then stops. A simulated body would keep falling after that, and its collider
            // is told by GrabbableObject.Start to ignore the Room layer, so the beacon would sink
            // through the floor and the grab ray would meet the room first. Kinematic keeps the
            // propBody field satisfied without simulating.
            Rigidbody body = root.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.useGravity = false;
            body.mass = 0.9f;
            body.drag = 0.15f;
            body.angularDrag = 4f;

            PhysicsProp prop = root.AddComponent<PhysicsProp>();
            prop.grabbable = true;
            prop.grabbableToEnemies = false;
            prop.isInFactory = false;
            prop.scrapValue = 0;
            prop.rotateObject = false;
            prop.propBody = body;
            prop.originalScale = Vector3.one;
            InteractPrompt.Set(prop, "Grab survey beacon");
            // Every peer's copy carries the guidance and deploy behaviour.
            root.AddComponent<SurveyDroneItem>();

            GameObject visual = UnityEngine.Object.Instantiate(visualPrefab, root.transform, false);
            visual.name = VisualName;
            visual.transform.localPosition = Vector3.zero;
            visual.transform.localRotation = Quaternion.identity;
            visual.transform.localScale = Vector3.one * InstrumentScale;
            ContractItemPrefabBuilder.StripRuntimeComponents(visual);
            OrientScreenForward(visual.transform);
            ClampVisualScale(root.transform, visual);

            BoxCollider collider = CreatePickupCollider(root, visual);
            prop.propColliders = collider != null ? new Collider[] { collider } : Array.Empty<Collider>();
            prop.mainObjectRenderer = FindBodyRenderer(visual);

            SetupScanNode(root, collider);
            return root;
        }

        private static Item BuildItemProperties(GameObject prefab)
        {
            Item item = ScriptableObject.CreateInstance<Item>();
            item.name = "LGU Survey Beacon Item";
            item.itemName = ItemName;
            item.spawnPositionTypes = new List<ItemGroup>();
            item.twoHanded = false;
            item.twoHandedAnimation = false;
            item.grabAnim = string.Empty;
            item.disableHandsOnWall = false;
            item.canBeGrabbedBeforeGameStart = true;
            item.disallowUtilitySlot = true;
            item.weight = 1f;
            item.itemSpawnsOnGround = true;
            item.isConductiveMetal = true;
            item.isScrap = false;
            item.creditsWorth = 0;
            item.minValue = 0;
            item.maxValue = 0;
            item.spawnPrefab = prefab;
            item.requiresBattery = false;
            item.automaticallySetUsingPower = false;
            item.batteryUsage = 0f;
            item.grabAnimationTime = 0.4f;
            item.itemIcon = ContractAssetLoader.SurveyBeaconIconSprite;
            item.syncGrabFunction = true;
            item.syncUseFunction = true;
            item.syncDiscardFunction = true;
            item.toolTips = Array.Empty<string>();
            item.meshVariants ??= Array.Empty<Mesh>();
            item.materialVariants ??= Array.Empty<Material>();
            item.clinkAudios ??= Array.Empty<AudioClip>();
            // The prefab origin is the body centre and the box stands on its base, so the floor
            // offset is half the body height plus a hair. It rests upright.
            item.verticalOffset = -BodyBottomLocalY + 0.005f;
            item.floorYOffset = 0;
            // Drop under the meter, where the ready signal samples the floor.
            item.allowDroppingAheadOfPlayer = false;
            item.restingRotation = Vector3.zero;
            item.rotationOffset = Vector3.zero;
            item.positionOffset = Vector3.zero;
            item.meshOffset = false;
            item.canBeInspected = false;
            return item;
        }

        /// <summary>
        /// The arrow sits on the screen face, so the direction from the body centre to the arrow
        /// pivot (flattened on the body's up) is the screen normal whatever axis convention the
        /// FBX import chose. Rotate the visual so that normal is the item's +Z with up kept up;
        /// the held/resting offsets above are written against that frame.
        /// </summary>
        private static void OrientScreenForward(Transform visual)
        {
            Transform arrow = FindChildByName(visual, ScreenArrowName);
            if (arrow == null)
                return;

            Vector3 normal = visual.InverseTransformPoint(arrow.position);
            normal.y = 0f;
            if (normal.sqrMagnitude < 0.0001f)
                return;

            normal.Normalize();
            visual.localRotation = Quaternion.Inverse(Quaternion.LookRotation(normal, Vector3.up));
        }

        private static void ClampVisualScale(Transform root, GameObject visual)
        {
            if (!TryGetLocalRendererBounds(root, visual, out Bounds bounds))
                return;

            float max = Mathf.Max(bounds.size.x, bounds.size.y, bounds.size.z, 0.001f);
            if (max <= MaximumVisualDimension)
                return;

            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.Survey] SurveyBeacon visual spans {max:0.00} m; scaling it down to {MaximumVisualDimension:0.00} m. Check the FBX unit scale.");
            visual.transform.localScale *= MaximumVisualDimension / max;
        }

        private static MeshRenderer FindBodyRenderer(GameObject visual)
        {
            Transform body = FindChildByName(visual.transform, "Body");
            MeshRenderer bodyRenderer = body != null ? body.GetComponent<MeshRenderer>() : null;
            return bodyRenderer != null ? bodyRenderer : visual.GetComponentInChildren<MeshRenderer>(true);
        }

        private static BoxCollider CreatePickupCollider(GameObject root, GameObject visual)
        {
            BoxCollider collider = ContractItemPrefabBuilder.ReplaceCollidersWithPickupBox(root);

            // The authored Pickup box is the grab volume. It is a helper mesh, so hide it once its
            // bounds are read; the arrow/ring/legs stay.
            Transform proxy = FindChildByName(visual.transform, PickupProxyName);
            bool sized = false;
            if (proxy != null)
            {
                // Sized from mesh data, not renderer bounds. The prefab is parked under an
                // inactive holder while it is built and renderer bounds are empty there, so they
                // would give a zero-size grab box nobody could hover.
                if (TryGetLocalRendererBounds(root.transform, proxy.gameObject, out Bounds proxyBounds)
                    && proxyBounds.size.x > 0.02f && proxyBounds.size.y > 0.02f && proxyBounds.size.z > 0.02f)
                {
                    collider.center = proxyBounds.center;
                    collider.size = proxyBounds.size;
                    sized = true;
                }
                proxy.gameObject.SetActive(false);
            }

            if (!sized && TryGetLocalRendererBounds(root.transform, visual, out Bounds bounds) && bounds.size.sqrMagnitude > 0.0001f)
            {
                collider.center = bounds.center;
                collider.size = new Vector3(
                    Mathf.Max(MinimumPickupWidth, bounds.size.x + 0.03f),
                    Mathf.Max(MinimumPickupHeight, bounds.size.y + 0.03f),
                    Mathf.Max(MinimumPickupDepth, bounds.size.z + 0.03f));
                sized = true;
            }

            if (!sized)
            {
                collider.center = Vector3.zero;
                collider.size = new Vector3(MinimumPickupWidth, MinimumPickupDepth, MinimumPickupHeight);
            }

            ContractItemPrefabBuilder.MarkAsProp(collider.gameObject);
            return collider;
        }

        private static void SetupScanNode(GameObject root, BoxCollider pickupCollider)
        {
            ScanNodeProperties scanNode = ContractItemPrefabBuilder.AddPickupScanNode(
                root,
                pickupCollider,
                upOffset: 0.05f,
                fallbackPosition: new Vector3(0f, 0.1f, 0f),
                sizePad: 0.08f,
                fallbackSize: new Vector3(0.3f, 0.3f, 0.3f),
                headerText: ItemName,
                subText: "Company survey equipment");
            scanNode.scrapValue = 0;
        }

        internal static Transform FindChildByName(Transform root, string name)
        {
            if (root == null || string.IsNullOrEmpty(name))
                return null;

            Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < transforms.Length; i++)
            {
                Transform candidate = transforms[i];
                if (candidate == null || candidate == root)
                    continue;
                if (string.Equals(candidate.name, name, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }

            return null;
        }

        /// <summary>
        /// Bounds of every mesh under <paramref name="source"/> in <paramref name="root"/>'s local
        /// frame, read from the shared mesh so an inactive hierarchy measures the same as an
        /// active one.
        /// </summary>
        private static bool TryGetLocalRendererBounds(Transform root, GameObject source, out Bounds bounds)
        {
            bounds = default;
            if (root == null || source == null)
                return false;

            MeshFilter[] filters = source.GetComponentsInChildren<MeshFilter>(true);
            bool initialized = false;
            for (int i = 0; i < filters.Length; i++)
            {
                MeshFilter filter = filters[i];
                if (filter == null || filter.sharedMesh == null)
                    continue;

                Bounds meshBounds = filter.sharedMesh.bounds;
                Vector3 min = meshBounds.min;
                Vector3 max = meshBounds.max;
                Vector3[] corners =
                {
                    new Vector3(min.x, min.y, min.z),
                    new Vector3(min.x, min.y, max.z),
                    new Vector3(min.x, max.y, min.z),
                    new Vector3(min.x, max.y, max.z),
                    new Vector3(max.x, min.y, min.z),
                    new Vector3(max.x, min.y, max.z),
                    new Vector3(max.x, max.y, min.z),
                    new Vector3(max.x, max.y, max.z),
                };

                for (int corner = 0; corner < corners.Length; corner++)
                {
                    Vector3 local = root.InverseTransformPoint(filter.transform.TransformPoint(corners[corner]));
                    if (!initialized)
                    {
                        bounds = new Bounds(local, Vector3.zero);
                        initialized = true;
                    }
                    else
                    {
                        bounds.Encapsulate(local);
                    }
                }
            }

            return initialized;
        }
    }
}
