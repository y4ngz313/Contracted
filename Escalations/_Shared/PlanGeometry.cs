using UnityEngine;

namespace Y4NGZCompany.Escalations._Shared
{
    internal static class PlanGeometry
    {
        // A slab test in the box's own XZ plane: a and b in the box's frame about its centre, half its half
        // extents. Height is ignored on purpose: every corner is a floor point and the box stands taller than
        // what walks there - a crate's footprint swept by a soldier's body (BlacksiteCargoLayout
        // .RouteCrossesFootprint) and a non-carving gate leaf's obstacle (SwitchGates.CrossesShutLeaf) - so any
        // plan overlap is a hit.
        internal static bool SegmentCrossesBox(Vector3 a, Vector3 b, Vector3 half)
        {
            float t0 = 0f, t1 = 1f;
            return Slab(a.x, b.x - a.x, half.x, ref t0, ref t1) && Slab(a.z, b.z - a.z, half.z, ref t0, ref t1);
        }

        private static bool Slab(float origin, float delta, float half, ref float t0, ref float t1)
        {
            if (Mathf.Abs(delta) < 1e-6f) return Mathf.Abs(origin) <= half;
            float near = (-half - origin) / delta, far = (half - origin) / delta;
            if (near > far) { float swap = near; near = far; far = swap; }
            t0 = Mathf.Max(t0, near); t1 = Mathf.Min(t1, far);
            return t0 <= t1;
        }
    }
}
