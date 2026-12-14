using UnityEngine;

namespace Y4NGZCompany.Contracts.Payload
{
    /// <summary>
    /// #1305 K2 (R31): what stopped a cart's route proof, and so whether the cart's own motor may call it immovable.
    /// None: nothing the motor met - a proven route, a route refusal (start, goal, path, link, corners), or a body
    /// that can move (an attached rigidbody); it never arms the stuck memory. Physical: the motor's own refusal at
    /// ground geometry (a step, a ledge) or a static collider; the only kind that arms and latches it. Door: a door
    /// leaf, open or shut, or a sealed doorway; the haul waits for it. WrongLeg: the cart's leg was published in the
    /// other world than the cart now stands in (#1305 R30), so no proof was run; the haul waits.
    /// </summary>
    internal enum PayloadCartBlockerKind : byte { None, Physical, Door, WrongLeg }

    /// <summary>
    /// #1305 K2: one refusal's blocker: its <see cref="PayloadCartBlockerKind"/>, the hit collider's name (null for
    /// ground, ledge, step, a route refusal, a wrong leg or a sealed doorway) and where it refused (the proof's
    /// RefusedAt, the goal for WrongLeg). <see cref="ToString"/> is the <c>blocker=</c> value on the release lines.
    /// </summary>
    internal readonly struct PayloadCartBlocker
    {
        internal readonly PayloadCartBlockerKind Kind;
        internal readonly string Collider;
        internal readonly Vector3 Pose;

        internal PayloadCartBlocker(PayloadCartBlockerKind kind, string collider, Vector3 pose)
        {
            Kind = kind;
            Collider = collider;
            Pose = pose;
        }

        public override string ToString() => $"{Kind}:{Collider ?? "none"}";
    }
}
