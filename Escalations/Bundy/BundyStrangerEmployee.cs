using System;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// #897: the employee-body presentation. <see cref="BundyAssetSet"/> validated the prefab at plugin
    /// start; a rig remap that fails on this instance leaves the original body for the sack.
    /// </summary>
    internal static class BundyStrangerEmployee
    {
        internal static bool TryApplyToInstance(BundyAIBase instance)
        {
            if (instance == null || !BundyStrangerSack.Enabled) return false;
            var existing = instance.GetComponent<BundyStrangerEmployeeMarker>();
            if (existing != null && existing.Root != null) return true;
            if (!BundyStrangerEmployeeRig.TryAttach(instance.gameObject, instance.creatureAnimator, BundyAssetSet.EmployeePrefab, out var marker, out string failure))
            {
                BundyPlugin.Log?.LogWarning("[Bundy] Employee body skipped; the sack goes over the original body: " + failure);
                return false;
            }
            RefreshVisibilityCaches(instance);
            BundyPlugin.Log?.LogInfo($"[Bundy] Employee body attached: renderers={marker.Renderers.Length}, " +
                $"originalRenderersHidden={marker.ReplacedRenderers.Length}, canonicalBones=68, controller unchanged.");
            return true;
        }

        internal static void RefreshVisibilityCaches(BundyAIBase instance)
        {
            var marker = instance != null ? instance.GetComponent<BundyStrangerEmployeeMarker>() : null;
            if (marker == null || marker.Root == null) return;
            instance.skinnedMeshRenderers = BundyStrangerEmployeeRig.FilterVisibilityCache(
                instance.skinnedMeshRenderers ?? instance.GetComponentsInChildren<SkinnedMeshRenderer>(true), marker.Renderers, marker.ReplacedRenderers);
            instance.meshRenderers = BundyStrangerEmployeeRig.FilterVisibilityCache(
                instance.meshRenderers ?? instance.GetComponentsInChildren<MeshRenderer>(true), Array.Empty<MeshRenderer>(), marker.ReplacedRenderers);
            foreach (Renderer original in marker.ReplacedRenderers) if (original != null) original.enabled = false;
        }
    }
}
