using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZCompany.Contracts.Survey
{
    // The vanilla paths that let go of a held item on every peer, for the local player's own drop and
    // for another player's drop RPC alike: a drop or throw ends in SetObjectAsNoLongerHeld, a place on
    // a surface in PlaceGrabbableObject, and a death, disconnect or teleport in DropHeldItem. Each
    // postfix runs before the item falls. Signatures checked against the decompiled
    // PlayerControllerB.

    /// <summary>
    /// <c>public void SetObjectAsNoLongerHeld(bool droppedInElevator, bool droppedInShipRoom,
    /// Vector3 targetFloorPosition, GrabbableObject dropObject, int floorYRot = -1)</c>.
    /// </summary>
    [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.SetObjectAsNoLongerHeld),
        new[] { typeof(bool), typeof(bool), typeof(Vector3), typeof(GrabbableObject), typeof(int) })]
    internal static class SurveyBeaconSetObjectAsNoLongerHeldPatch
    {
        [HarmonyPostfix]
        private static void Postfix(GrabbableObject dropObject)
        {
            SurveyDroneItem.NoteLetGo(dropObject);
        }
    }

    /// <summary>
    /// <c>public void PlaceGrabbableObject(Transform parentObject, Vector3 positionOffset,
    /// bool matchRotationOfParent, GrabbableObject placeObject)</c>.
    /// </summary>
    [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.PlaceGrabbableObject),
        new[] { typeof(Transform), typeof(Vector3), typeof(bool), typeof(GrabbableObject) })]
    internal static class SurveyBeaconPlaceGrabbableObjectPatch
    {
        [HarmonyPostfix]
        private static void Postfix(GrabbableObject placeObject)
        {
            SurveyDroneItem.NoteLetGo(placeObject);
        }
    }

    /// <summary>
    /// <c>private void DropHeldItem(GrabbableObject dropItem, bool itemsFall, bool disconnecting,
    /// Vector3 syncedPlayerPosition, Vector3 syncedHeldObjectPosition, Vector3 syncedHeldObjectRotation,
    /// Vector3 syncedPlayerCamPosition, Vector3 syncedPlayerCamRotation, bool setInShip, bool setInElevator)</c>.
    /// </summary>
    [HarmonyPatch(typeof(PlayerControllerB), "DropHeldItem",
        new[]
        {
            typeof(GrabbableObject), typeof(bool), typeof(bool), typeof(Vector3), typeof(Vector3),
            typeof(Vector3), typeof(Vector3), typeof(Vector3), typeof(bool), typeof(bool),
        })]
    internal static class SurveyBeaconDropHeldItemPatch
    {
        [HarmonyPostfix]
        private static void Postfix(GrabbableObject dropItem)
        {
            SurveyDroneItem.NoteLetGo(dropItem);
        }
    }
}
