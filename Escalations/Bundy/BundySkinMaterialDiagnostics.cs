using System;
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>Recognises Bundy's body skin materials by renderer and material name, for the body skin tint.</summary>
public static class BundySkinMaterialDiagnostics
{
    internal static bool IsBundyBodySkinMaterial(Renderer renderer, Material material)
    {
        if (renderer == null || material == null)
            return false;

        string rendererName = renderer.name ?? string.Empty;
        string materialName = material.name ?? string.Empty;
        return rendererName.IndexOf("Bundy_WorkingMesh_REWEIGHT_ME", StringComparison.OrdinalIgnoreCase) >= 0 ||
            rendererName.IndexOf("Bundy_WorkingMesh", StringComparison.OrdinalIgnoreCase) >= 0 ||
            rendererName.IndexOf("_R33_Bundy_Body", StringComparison.OrdinalIgnoreCase) >= 0 ||
            rendererName.IndexOf("_R27_Bundy_Body", StringComparison.OrdinalIgnoreCase) >= 0 ||
            materialName.IndexOf("Bundy_Mat", StringComparison.OrdinalIgnoreCase) >= 0 ||
            materialName.IndexOf("Bundy_AccuRig", StringComparison.OrdinalIgnoreCase) >= 0 ||
            materialName.IndexOf("Bundy_R27_Skin", StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
