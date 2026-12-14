using UnityEngine;

namespace Y4NGZCompany.Contracts.Survey
{
    // Follow the vanilla one-hand socket. No arm bone lookup or constraint on
    // the other hand. The authored +Z face points up and toward the reader.
    internal sealed class SurveyBeaconCarryPose
    {
        internal bool Apply(GrabbableObject item)
        {
            if (item == null || !item.isHeld || item.isPocketed || item.parentObject == null)
                return false;
            var holder = item.playerHeldBy;
            if (holder == null || holder.isPlayerDead || holder.inSpecialInteractAnimation)
                return false;

            Solve(item.parentObject.position, holder.transform.forward, item.parentObject == holder.localItemHolder,
                out Vector3 position, out Quaternion rotation);
            item.transform.SetPositionAndRotation(position + rotation * item.itemProperties.positionOffset,
                rotation * Quaternion.Euler(item.itemProperties.rotationOffset));
            return true;
        }

        internal static void Solve(Vector3 socket, Vector3 playerForward, bool firstPerson,
            out Vector3 position, out Quaternion rotation)
        {
            Vector3 forward = Vector3.ProjectOnPlane(playerForward, Vector3.up).normalized;
            if (forward.sqrMagnitude < .001f) forward = Vector3.forward;
            var right = Vector3.Cross(Vector3.up, forward);
            rotation = Quaternion.AngleAxis(firstPerson ? -30f : -15f, right)
                * Quaternion.LookRotation(Vector3.up, forward);
            position = socket + rotation * new Vector3(0f, 0.025f, 0.07f);
        }
    }
}
