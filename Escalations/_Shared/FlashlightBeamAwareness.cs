using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.Escalations._Shared
{
    /// <summary>A switched-on held flashlight's beam as this peer shows it: the emitting light's
    /// position and forward, with the range and half-angle already capped by
    /// <see cref="FlashlightBeamAwareness.ClampBeam"/>.</summary>
    internal readonly struct HeldFlashlightBeam
    {
        internal readonly Vector3 Origin;
        internal readonly Vector3 Direction;
        internal readonly float Range;
        internal readonly float HalfAngleDegrees;

        internal HeldFlashlightBeam(Vector3 origin, Vector3 direction, float range, float halfAngleDegrees)
        {
            Origin = origin;
            Direction = direction;
            Range = range;
            HalfAngleDegrees = halfAngleDegrees;
        }
    }

    internal static partial class FlashlightBeamAwareness
    {
        // RaycastNonAlloc results for the occlusion rays. The target's own colliders are skipped, so
        // the first hit alone (what Physics.Linecast reports) is not enough.
        private static readonly RaycastHit[] OcclusionHits = new RaycastHit[16];

        internal static PerceptionVector ToPerception(Vector3 value) => new PerceptionVector(value.x, value.y, value.z);

        internal static Vector3 ToVector3(PerceptionVector value) => new Vector3(value.X, value.Y, value.Z);

        /// <summary>The player's held, switched-on flashlight beam on this peer, if any. Held means
        /// <c>currentlyHeldObjectServer</c> is a <see cref="FlashlightItem"/> whose
        /// <c>playerHeldBy</c> is this player and which is not pocketed, so a pocketed flashlight
        /// lighting the helmet lamp never counts. The battery must be present and not empty.</summary>
        internal static bool TryGetActiveHeldBeam(PlayerControllerB player, out HeldFlashlightBeam beam)
        {
            beam = default;
            if (player == null)
                return false;

            FlashlightItem flashlight = player.currentlyHeldObjectServer as FlashlightItem;
            if (flashlight == null)
                return false;

            Battery battery = flashlight.insertedBattery;
            Light light = ResolveEmittingLight(player, flashlight);
            if (!QualifiesAsActiveHeldBeam(
                    flashlight.playerHeldBy == player,
                    flashlight.isPocketed,
                    flashlight.isBeingUsed,
                    battery != null && !battery.empty,
                    light != null))
                return false;

            ClampBeam(light.range, light.spotAngle, out float range, out float halfAngleDegrees);
            Transform lightTransform = light.transform;
            beam = new HeldFlashlightBeam(lightTransform.position, lightTransform.forward, range, halfAngleDegrees);
            return true;
        }

        /// <summary>Vanilla's enemy sight test (EnemyAI.CheckLineOfSightForPlayer): a ray each way
        /// between the points against <c>StartOfRound.collidersAndRoomMaskAndDefault</c>, triggers
        /// ignored, so a one-sided surface blocks from either side. Colliders under
        /// <paramref name="ignoreRoot"/> never block.</summary>
        internal static bool IsLineClear(Vector3 from, Vector3 to, Transform ignoreRoot)
        {
            Vector3 delta = to - from;
            float distance = delta.magnitude;
            if (distance < 1e-4f)
                return true;

            Vector3 direction = delta / distance;
            StartOfRound round = StartOfRound.Instance;
            int mask = round != null ? round.collidersAndRoomMaskAndDefault : Physics.DefaultRaycastLayers;
            return !HasOccluder(from, direction, distance, mask, ignoreRoot)
                && !HasOccluder(to, -direction, distance, mask, ignoreRoot);
        }

        /// <summary>The light this peer shows for the held flashlight: the item's own bulb on the
        /// holder's peer (FlashlightItem.SwitchFlashlight, owner branch), else the holder's helmet
        /// light the item selected, which every other peer turns on instead
        /// (PlayerControllerB.ChangeHelmetLight(flashlightTypeID, on)). Null when neither is on.</summary>
        private static Light ResolveEmittingLight(PlayerControllerB player, FlashlightItem flashlight)
        {
            Light bulb = flashlight.flashlightBulb;
            if (bulb != null && bulb.isActiveAndEnabled)
                return bulb;

            Light[] helmetLights = player.allHelmetLights;
            int typeId = flashlight.flashlightTypeID;
            if (helmetLights == null || typeId < 0 || typeId >= helmetLights.Length)
                return null;

            Light helmet = player.helmetLight;
            return helmet != null && helmet == helmetLights[typeId] && helmet.isActiveAndEnabled ? helmet : null;
        }

        private static bool HasOccluder(Vector3 origin, Vector3 direction, float distance, int mask, Transform ignoreRoot)
        {
            int count = Physics.RaycastNonAlloc(origin, direction, OcclusionHits, distance, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                Collider collider = OcclusionHits[i].collider;
                if (collider == null)
                    continue;
                if (ignoreRoot != null && collider.transform.IsChildOf(ignoreRoot))
                    continue;
                return true;
            }
            return false;
        }
    }
}
