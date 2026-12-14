using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;
using Y4NGZCompany.Experience.Scan;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Build steps shared by the runtime-built Contracted item and network prefabs. Each registry calls
    /// the steps it uses, in its own order, and keeps every value that differs between registries.
    /// </summary>
    internal static class ContractItemPrefabBuilder
    {
        /// <summary>
        /// Adds the root NetworkObject with the five flags the registries set and the stable hash of
        /// <paramref name="hashScope"/> and <paramref name="hashKey"/> (<see cref="ContractNetworkHash"/>).
        /// </summary>
        internal static NetworkObject AddNetworkObject(GameObject root, string hashScope, string hashKey)
        {
            NetworkObject networkObject = root.AddComponent<NetworkObject>();
            networkObject.SynchronizeTransform = true;
            networkObject.SceneMigrationSynchronization = true;
            networkObject.SpawnWithObservers = true;
            networkObject.DontDestroyWithOwner = true;
            networkObject.AutoObjectParentSync = true;
            ContractAssetLoader.AssignStableNetworkHash(networkObject, hashScope, hashKey);
            return networkObject;
        }

        /// <summary>The PhysicsProp tag and the Props layer a grabbable item's root and pickup collider carry.</summary>
        internal static void MarkAsProp(GameObject obj)
        {
            ContractAssetLoader.SetTagSafe(obj, "PhysicsProp");
            obj.layer = ResolvePropsLayer();
        }

        private static int ResolvePropsLayer()
        {
            return ContractAssetLoader.ResolveLayer("Props", ContractAssetLoader.ResolveLayer("InteractableObject", 6));
        }

        /// <summary>
        /// Destroys every collider under <paramref name="root"/> and adds the solid pickup box on the root.
        /// The caller sizes it.
        /// </summary>
        internal static BoxCollider ReplaceCollidersWithPickupBox(GameObject root)
        {
            foreach (Collider existing in root.GetComponentsInChildren<Collider>(true))
            {
                if (existing != null)
                    UnityEngine.Object.DestroyImmediate(existing);
            }

            BoxCollider collider = root.AddComponent<BoxCollider>();
            collider.isTrigger = false;
            return collider;
        }

        /// <summary>
        /// Adds the pickup scan node: <paramref name="upOffset"/> above the pickup collider's centre and
        /// <paramref name="sizePad"/> larger on every axis, or the fallback position and size when there is
        /// no pickup collider. The caller sets <c>scrapValue</c>.
        /// </summary>
        internal static ScanNodeProperties AddPickupScanNode(
            GameObject root,
            BoxCollider pickupCollider,
            float upOffset,
            Vector3 fallbackPosition,
            float sizePad,
            Vector3 fallbackSize,
            string headerText,
            string subText)
        {
            GameObject scanObject = CreateScanNodeVolume(
                root,
                pickupCollider != null ? pickupCollider.center + Vector3.up * upOffset : fallbackPosition,
                pickupCollider != null ? pickupCollider.size + new Vector3(sizePad, sizePad, sizePad) : fallbackSize);

            ScanNodeProperties scanNode = scanObject.AddComponent<ScanNodeProperties>();
            ScanNodePolicy.Apply(scanNode, ScanNodeRole.Pickup, ScanNodePolicy.PointOfInterest, headerText, subText);
            return scanNode;
        }

        /// <summary>A <c>ScanNode</c> child of <paramref name="root"/> with the trigger box the scanner hits.</summary>
        internal static GameObject CreateScanNodeVolume(GameObject root, Vector3 localPosition, Vector3 size)
        {
            var scanObject = new GameObject("ScanNode");
            scanObject.transform.SetParent(root.transform, false);
            scanObject.transform.localPosition = localPosition;

            BoxCollider scanCollider = scanObject.AddComponent<BoxCollider>();
            scanCollider.isTrigger = true;
            scanCollider.size = size;
            return scanObject;
        }

        /// <summary>
        /// Bounds of every renderer under <paramref name="source"/> in <paramref name="root"/>'s local frame,
        /// built from each renderer's world bounds.
        /// </summary>
        internal static bool TryGetLocalRendererBounds(Transform root, GameObject source, out Bounds bounds)
        {
            bounds = default;
            if (root == null || source == null)
                return false;

            Renderer[] renderers = source.GetComponentsInChildren<Renderer>(true);
            bool initialized = false;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null)
                    continue;

                Bounds world = renderer.bounds;
                Vector3 min = world.min;
                Vector3 max = world.max;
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
                    Vector3 local = root.InverseTransformPoint(corners[corner]);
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

        /// <summary>
        /// Destroys the networking, physics, audio and scan components under a bundled visual, so the item
        /// root holds the only ones.
        /// </summary>
        internal static void StripRuntimeComponents(GameObject root)
        {
            if (root == null)
                return;

            Component[] components = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                if (component == null || component is Transform || component is Renderer || component is MeshFilter)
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
    }
}
