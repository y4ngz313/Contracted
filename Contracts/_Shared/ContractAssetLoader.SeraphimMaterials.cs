using System;
using UnityEngine;
using UnityEngine.Rendering;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Congregation;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>Renderer policy and prewarm for the validated y4ngz-seraphim.bundle prefab. Its
    /// authored materials stay as built (#845 M2): an opaque body that fogs like terrain and a
    /// fog-free central eye. Instances share these materials; nothing is cloned per spawn.</summary>
    internal static partial class ContractAssetLoader
    {
        private const float SeraphimRendererBoundsSize = 240f;
        private static bool _seraphimDegenerateBoundsLogged;

        private static void PrepareAuthoredSeraphimMaterials(GameObject prefab)
        {
            // The builder authored and the sidecar validation checked every material: opaque body
            // and cutout cards receive fog, the transparent central eye skips it. Only renderer
            // policy is applied here; spawns continue sharing these authored materials.
            foreach (SkinnedMeshRenderer renderer in prefab.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                renderer.enabled = true;
                renderer.forceRenderingOff = false;
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                renderer.allowOcclusionWhenDynamic = false;
                // Off-screen updates stay on for the rise (it starts underground and the Root
                // correction moves the pose); SeraphimEnemyAI turns them off afterwards and culls
                // against this box.
                renderer.updateWhenOffscreen = true;
                renderer.localBounds = ResolveSeraphimRendererBounds(renderer.localBounds, renderer.name);
            }
        }

        /// <summary>#1336 S3: the authored box, widened by <see cref="SeraphimFrameBudget.RendererBoundsMargin"/>
        /// for the animated rings, replaces the 240 m cube that kept the body from ever being culled.
        /// A degenerate authored box keeps that cube.</summary>
        private static Bounds ResolveSeraphimRendererBounds(Bounds authored, string rendererName)
        {
            Vector3 extents = authored.extents;
            if (SeraphimFrameBudget.IsBoundsExtentUsable(extents.x, extents.y, extents.z))
            {
                var expanded = new Vector3(
                    SeraphimFrameBudget.ExpandExtent(extents.x),
                    SeraphimFrameBudget.ExpandExtent(extents.y),
                    SeraphimFrameBudget.ExpandExtent(extents.z));
                return new Bounds(authored.center, expanded * 2f);
            }

            if (!_seraphimDegenerateBoundsLogged)
            {
                _seraphimDegenerateBoundsLogged = true;
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts] Seraphim renderer '{rendererName}' has a degenerate authored bounds box (extents {extents.ToString("F3")}); it keeps the {SeraphimRendererBoundsSize:0} m local bounds.");
            }
            return new Bounds(Vector3.zero, Vector3.one * SeraphimRendererBoundsSize);
        }

        /// <summary>Pre-touches what the first summon would otherwise pay for: shader support, mesh
        /// metadata and the Seraphim's shared beam line resources.</summary>
        private static void PrewarmSeraphimPrefab(GameObject prefab)
        {
            if (prefab == null)
                return;

            var perf = System.Diagnostics.Stopwatch.StartNew();
            int renderers = 0;
            int materials = 0;
            int meshes = 0;
            try
            {
                foreach (Renderer renderer in prefab.GetComponentsInChildren<Renderer>(true))
                {
                    if (renderer == null)
                        continue;

                    renderers++;
                    foreach (Material material in renderer.sharedMaterials)
                    {
                        if (material == null)
                            continue;
                        materials++;
                        if (material.shader != null)
                            _ = material.shader.isSupported;
                    }

                    if (renderer is SkinnedMeshRenderer skinned && skinned.sharedMesh != null)
                    {
                        meshes++;
                        _ = skinned.sharedMesh.vertexCount;
                    }
                    else
                    {
                        MeshFilter filter = renderer.GetComponent<MeshFilter>();
                        if (filter != null && filter.sharedMesh != null)
                        {
                            meshes++;
                            _ = filter.sharedMesh.vertexCount;
                        }
                    }
                }

                SeraphimEnemyAI.PrewarmSharedVisuals();
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Seraphim prefab prewarmed: renderers={renderers} materials={materials} meshes={meshes} elapsed={perf.Elapsed.TotalMilliseconds:0.00}ms.");
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts] Seraphim prefab prewarm skipped: {e.Message}");
            }
        }
    }
}
