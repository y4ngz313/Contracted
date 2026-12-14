using UnityEngine;

namespace Y4NGZCompany.Escalations._Shared
{
    internal static partial class SwitchGates
    {
        // The route probe: a sphere of this radius cast along each segment this high above the route.
        internal const float PathProbeRadius = .34f;
        internal const float PathProbeHeight = 1.05f;
        private const int InteractableObjectLayerFallback = 9;
        private static readonly RaycastHit[] PathHits = new RaycastHit[24];
        private static readonly Collider[] TailHits = new Collider[64];
        private static int _interactableObjectLayer = -1;

        // The physical mask, solid bodies only: a thing that cannot block a body cannot be the thing blocking
        // this one.
        internal static int PhysicalMask => StartOfRound.Instance != null
            ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
            : ~0;

        /// <summary>
        /// The layer vanilla puts door leaves on (the asylum door), resolved by name once; 9 when the name is
        /// missing (it is layer 9 in every shipped build).
        /// </summary>
        internal static int InteractableObjectLayer
        {
            get
            {
                if (_interactableObjectLayer < 0)
                {
                    int resolved = LayerMask.NameToLayer("InteractableObject");
                    _interactableObjectLayer = resolved >= 0 ? resolved : InteractableObjectLayerFallback;
                }
                return _interactableObjectLayer;
            }
        }

        /// <summary>
        /// Whether a gate <paramref name="reader"/> accepts stands on a route within <paramref name="reach"/>
        /// walked metres of its first corner: the first segment of <paramref name="count"/>
        /// <paramref name="corners"/> with an accepted read answers, its nearest accepted hit kept by the
        /// reader; on a <paramref name="partial"/> route still inside reach at its end, the nearest accepted
        /// collider beside that end in any direction, because the door whose carve ended the route is beside
        /// that end, not necessarily toward the goal. The caller computes reach and resets its reader first.
        /// </summary>
        internal static bool TryFindGateOnRoute(Vector3[] corners, int count, bool partial, float reach, IRouteGateReader reader)
        {
            if (count == 0)
                return false;
            float walked = 0f;
            for (int i = 1; i < count && walked <= reach; i++)
            {
                if (TryProbeSegment(corners[i - 1], corners[i], reader, out float along))
                    return walked + along <= reach;
                walked += Vector3.Distance(corners[i - 1], corners[i]);
            }
            if (walked > reach || !partial)
                return false;

            // The same surface reach past the end, in every direction. No ClosestPoint: it is unsupported on
            // non-convex MeshColliders. A collider is read where its bounds come nearest the probe centre.
            Vector3 centre = corners[count - 1] + Vector3.up * PathProbeHeight;
            int interactableLayer = InteractableObjectLayer;
            int hits = Physics.OverlapSphereNonAlloc(
                centre,
                reach - walked + PathProbeRadius,
                TailHits,
                PhysicalMask | (1 << interactableLayer),
                QueryTriggerInteraction.Ignore);
            float best = float.PositiveInfinity;
            for (int i = 0; i < hits; i++)
            {
                Collider collider = TailHits[i];
                if (collider == null)
                    continue;
                float distance = collider.bounds.SqrDistance(centre);
                if (distance >= best || !reader.TryRead(collider, interactableLayer, collider.bounds.ClosestPoint(centre)))
                    continue;
                best = distance;
            }
            return best < float.PositiveInfinity;
        }

        // One segment's sphere cast, the nearest accepted hit first: a hit no nearer than the best accepted
        // one is skipped before the reader is asked. The reader is given where the cast met the collider, or
        // the cast's start when the sphere began inside it (a cast reports no point then).
        private static bool TryProbeSegment(Vector3 from, Vector3 to, IRouteGateReader reader, out float along)
        {
            along = 0f;
            Vector3 delta = to - from;
            float distance = delta.magnitude;
            if (distance < 0.05f)
                return false;

            Vector3 origin = from + Vector3.up * PathProbeHeight;
            // The physical mask PLUS the InteractableObject layer, where every DoorLock prefab puts its one
            // solid leaf collider and which collidersAndRoomMaskAndDefault (0x42000901) does not contain.
            int interactableLayer = InteractableObjectLayer;
            int mask = PhysicalMask | (1 << interactableLayer);
            int count = Physics.SphereCastNonAlloc(
                origin,
                PathProbeRadius,
                delta / distance,
                PathHits,
                distance,
                mask,
                QueryTriggerInteraction.Ignore);
            float bestDistance = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                Collider collider = PathHits[i].collider;
                if (collider == null || PathHits[i].distance >= bestDistance
                    || !reader.TryRead(collider, interactableLayer, PathHits[i].distance > 0f ? PathHits[i].point : origin))
                    continue;
                bestDistance = PathHits[i].distance;
            }

            along = bestDistance;
            return bestDistance < float.PositiveInfinity;
        }
    }
}
