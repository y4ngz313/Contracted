using GameNetcodeStuff;
using HarmonyLib;
using Unity.Netcode;

namespace Y4NGZCompany.Contracts.Survey
{
    /// <summary>
    /// <c>private void GrabObjectClientRpc(bool grabValidated, NetworkObjectReference grabbedObject)</c>,
    /// whose body writes the grabber's <c>isInsideFactory</c> onto the grabbed item on every peer.
    /// Signature checked against the decompiled PlayerControllerB.
    /// </summary>
    [HarmonyPatch(typeof(PlayerControllerB), "GrabObjectClientRpc", new[] { typeof(bool), typeof(NetworkObjectReference) })]
    internal static class SurveyBeaconGrabObjectClientRpcPatch
    {
        [HarmonyPostfix]
        private static void Postfix(PlayerControllerB __instance, bool grabValidated)
        {
            if (grabValidated)
                SurveyDroneItem.NoteGrabbedBy(__instance);
        }
    }
}
