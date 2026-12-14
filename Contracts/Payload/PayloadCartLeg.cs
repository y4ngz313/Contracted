using UnityEngine;

namespace Y4NGZCompany.Contracts.Payload
{
    /// <summary>
    /// #1305 K1 (R30): the one leg of an NPC cart haul, in ONE world, published by the cart
    /// (<see cref="PayloadCartController.PublishNpcLegServer"/>) for one hold. Inside it ends at the approach of the entrance
    /// the pair will use, which the paired crossing then takes; outside it ends at the destination. The planner's order,
    /// the motor's plan, the release proof and the manifest's progress all read it. Default is no leg.
    /// </summary>
    internal readonly struct PayloadCartLeg
    {
        internal readonly bool Exists;
        /// <summary>The world the leg is in: the cart's world when it was published.</summary>
        internal readonly bool Outside;
        /// <summary>The entrance whose approach the leg ends at (null: the destination); kept while it is usable.</summary>
        internal readonly EntranceTeleport Entrance;
        /// <summary>At least 0: <see cref="Entrance"/>'s id, the paired crossing takes it; -1: the leg ends at the destination.</summary>
        internal readonly int EntranceId;
        /// <summary>Where the cart is hauled in this world: the entrance's approach, or the destination.</summary>
        internal readonly Vector3 Goal;
        internal bool Crosses => Exists && EntranceId >= 0;
        /// <summary>The operator's order: when <see cref="Crosses"/> the far-side endpoint toward the destination, which his own route reaches through <see cref="Entrance"/> (R16), else <see cref="Goal"/>.</summary>
        internal Vector3 OrderGoal { get; }

        internal PayloadCartLeg(bool outside, EntranceTeleport entrance, Vector3 goal, Vector3 orderGoal)
        {
            Exists = true; Outside = outside; Entrance = entrance; EntranceId = entrance != null ? entrance.entranceId : -1; Goal = goal;
            OrderGoal = entrance != null ? orderGoal : goal;
        }
    }
}
