using UnityEngine;
using Y4NGZCompany.Experience.Scan;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The scan node a registered Blackout Audit breaker carries. Vanilla breaker boxes have none, so every
    /// peer adds this runtime child when it registers the breaker's zone and removes it when the zones clear.
    /// </summary>
    internal static class BlackoutBreakerScanNode
    {
        internal const string NodeName = "BlackoutBreakerScanNode";
        private const float NodeRadius = 0.5f;

        /// <summary>Builds the node at the breaker's visual centre, or reconfigures the existing child of the same name.</summary>
        internal static ScanNodeProperties Ensure(Transform breaker)
        {
            if (breaker == null)
                return null;

            Vector3 centre = ContractObjectiveLocateSight.ResolveHintWorldPosition(breaker);
            Transform existing = breaker.Find(NodeName);
            GameObject scanObject;
            if (existing != null)
            {
                scanObject = existing.gameObject;
            }
            else
            {
                scanObject = new GameObject(NodeName);
                scanObject.transform.SetParent(breaker, false);
            }
            scanObject.transform.position = centre;

            SphereCollider collider = scanObject.GetComponent<SphereCollider>();
            if (collider == null)
                collider = scanObject.AddComponent<SphereCollider>();
            collider.radius = NodeRadius;
            collider.isTrigger = true;
            collider.enabled = true;

            ScanNodeProperties node = scanObject.GetComponent<ScanNodeProperties>();
            if (node == null)
                node = scanObject.AddComponent<ScanNodeProperties>();
            ScanNodePolicy.Apply(node, ScanNodeRole.Objective, ScanNodePolicy.PointOfInterest, "BREAKER BOX", "blackout audit");
            node.scrapValue = 0;
            return node;
        }

        /// <summary>Removes the node from a breaker that outlives its zone. It leaves the breaker at once, so an
        /// <see cref="Ensure"/> in the same frame builds a fresh child instead of reusing one about to be destroyed.</summary>
        internal static void Remove(Transform breaker)
        {
            if (breaker == null)
                return;

            Transform existing = breaker.Find(NodeName);
            if (existing == null)
                return;

            existing.SetParent(null, false);
            Object.Destroy(existing.gameObject);
        }
    }
}
