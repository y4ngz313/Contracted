using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// #2194: the Stranger's realistic body as an optional data bundle shipped by Y4NGZContent. Used only
    /// when the validated rig carries no original body of its own. The skin prefab mirrors the rig's
    /// hierarchy (GameObjects, Transforms and the body renderers only), so every renderer and bone maps
    /// by its path from the root. Nothing here can reject the Stranger: a missing or unusable skin
    /// leaves the vanilla-friendly body.
    /// </summary>
    internal static class BundyRealisticSkin
    {
        internal const string BundleFileName = "y4ngz-stranger-skin.bundle";
        internal const string PrefabName = "Y4NGZ_StrangerRealisticSkin";
        internal static GameObject Prefab { get; private set; }

        /// <summary>Called once by <see cref="BundyAssetSet"/> when the rig has no original body.</summary>
        internal static bool TryLoad(GameObject rigPrefab)
        {
            AssetBundle bundle = null;
            try
            {
                string path = BundyContentFiles.Find(BundleFileName);
                if (path == null)
                {
                    BundyPlugin.Log?.LogInfo($"[Bundy] Realistic skin not installed ({BundleFileName} ships with Y4NGZContent).");
                    return false;
                }

                bundle = AssetBundle.LoadFromFile(path);
                Require(bundle != null, "the bundle could not be opened");
                GameObject[] prefabs = bundle.LoadAllAssets<GameObject>();
                GameObject prefab = prefabs.FirstOrDefault(p => p != null && p.name == PrefabName);
                Require(prefab != null, "prefab '" + PrefabName + "' is missing");
                int renderers = Map(prefab, rigPrefab, null);
                Prefab = prefab;
                BundyPlugin.Log?.LogInfo($"[Bundy] Realistic skin validated: {renderers} renderers from '{path}'.");
                return true;
            }
            catch (Exception e)
            {
                Prefab = null;
                if (bundle != null)
                {
                    try { bundle.Unload(true); }
                    catch (Exception unload) { BundyPlugin.Log?.LogWarning("[Bundy] Realistic skin unload failed: " + unload.Message); }
                }
                BundyPlugin.Log?.LogWarning("[Bundy] Realistic skin rejected; the vanilla-friendly body is used: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// Adds the body renderers to this instance. True when the instance has its body afterwards,
        /// including when there is no separate skin to attach. Idempotent.
        /// </summary>
        internal static bool TryAttach(BundyAIBase instance)
        {
            if (instance == null || Prefab == null)
                return true;
            if (instance.GetComponent<BundyRealisticSkinMarker>() != null)
                return true;

            var added = new List<Component>();
            try
            {
                Map(Prefab, instance.gameObject, added);
                ApplySharedProbeAnchor(instance.gameObject);
                Renderer[] renderers = added.OfType<Renderer>().ToArray();
                instance.gameObject.AddComponent<BundyRealisticSkinMarker>().Renderers = renderers;
                instance.skinnedMeshRenderers = (instance.skinnedMeshRenderers ?? Array.Empty<SkinnedMeshRenderer>())
                    .Concat(renderers.OfType<SkinnedMeshRenderer>()).Where(r => r != null).Distinct().ToArray();
                instance.meshRenderers = (instance.meshRenderers ?? Array.Empty<MeshRenderer>())
                    .Concat(renderers.OfType<MeshRenderer>()).Where(r => r != null).Distinct().ToArray();
                BundyLipsync face = instance.GetComponent<BundyLipsync>();
                if (face != null)
                    face.RebuildBindings();
                BundyPlugin.Log?.LogInfo($"[Bundy] Realistic skin attached: renderers={renderers.Length}, " +
                    $"face channels={(face != null ? face.BoundChannelCount : 0)} on {(face != null ? face.BoundRendererCount : 0)} renderers.");
                return true;
            }
            catch (Exception e)
            {
                ResetSharedProbeAnchor(added.OfType<Renderer>());
                foreach (Component component in added)
                    if (component != null) UnityEngine.Object.Destroy(component);
                BundyPlugin.Log?.LogWarning("[Bundy] Realistic skin failed to attach on this instance: " + e.Message);
                return false;
            }
        }

        // Validates the skin against a rig and, when <paramref name="added"/> is given, builds the
        // renderers on it. Returns the renderer count.
        private static int Map(GameObject skin, GameObject rig, List<Component> added)
        {
            Require(skin != null && rig != null, "skin or rig is missing");
            foreach (Component component in skin.GetComponentsInChildren<Component>(true))
                Require(component is Transform || component is SkinnedMeshRenderer || component is MeshRenderer || component is MeshFilter,
                    "unexpected component in the skin: " + (component != null ? component.GetType().Name : "missing script"));

            Renderer[] sources = skin.GetComponentsInChildren<Renderer>(true);
            Require(sources.Length > 0, "the skin has no renderers");
            Transform sharedProbeAnchor = added != null ? ResolveSharedProbeAnchor(rig.transform) : null;
            foreach (Renderer source in sources)
            {
                Transform target = Resolve(rig.transform, skin.transform, source.transform);
                Require(target.GetComponent<Renderer>() == null, "the rig already has a renderer at " + source.name);
                Require(source.sharedMaterials.Length > 0 && source.sharedMaterials.All(m => m != null && m.shader != null),
                    "missing material or shader: " + source.name);

                var sourceSkin = source as SkinnedMeshRenderer;
                Transform[] bones = null;
                Transform rootBone = null;
                Mesh mesh;
                if (sourceSkin != null)
                {
                    mesh = sourceSkin.sharedMesh;
                    Require(mesh != null && mesh.vertexCount > 0 && mesh.bindposes.Length == sourceSkin.bones.Length,
                        "invalid mesh or bindposes: " + source.name);
                    bones = sourceSkin.bones.Select(bone => bone != null ? Resolve(rig.transform, skin.transform, bone) : null).ToArray();
                    rootBone = sourceSkin.rootBone != null ? Resolve(rig.transform, skin.transform, sourceSkin.rootBone) : null;
                }
                else
                {
                    MeshFilter filter = source.GetComponent<MeshFilter>();
                    mesh = filter != null ? filter.sharedMesh : null;
                    Require(mesh != null && mesh.vertexCount > 0, "invalid mesh: " + source.name);
                }

                if (added == null)
                    continue;

                Renderer live;
                if (sourceSkin != null)
                {
                    SkinnedMeshRenderer liveSkin = target.gameObject.AddComponent<SkinnedMeshRenderer>();
                    added.Add(liveSkin);
                    liveSkin.sharedMesh = mesh;
                    // Imported bindposes are kept: only the bone references move to the live skeleton.
                    liveSkin.bones = bones;
                    liveSkin.rootBone = rootBone;
                    liveSkin.localBounds = sourceSkin.localBounds;
                    liveSkin.updateWhenOffscreen = true;
                    liveSkin.quality = sourceSkin.quality;
                    liveSkin.skinnedMotionVectors = sourceSkin.skinnedMotionVectors;
                    for (int i = 0; i < mesh.blendShapeCount; i++)
                        liveSkin.SetBlendShapeWeight(i, sourceSkin.GetBlendShapeWeight(i));
                    live = liveSkin;
                }
                else
                {
                    MeshFilter liveFilter = target.gameObject.AddComponent<MeshFilter>();
                    added.Add(liveFilter);
                    liveFilter.sharedMesh = mesh;
                    live = target.gameObject.AddComponent<MeshRenderer>();
                    added.Add(live);
                }

                live.sharedMaterials = source.sharedMaterials;
                live.shadowCastingMode = source.shadowCastingMode;
                live.receiveShadows = source.receiveShadows;
                live.renderingLayerMask = source.renderingLayerMask;
                live.lightProbeUsage = source.lightProbeUsage;
                live.reflectionProbeUsage = source.reflectionProbeUsage;
                live.probeAnchor = sharedProbeAnchor;
                live.motionVectorGenerationMode = source.motionVectorGenerationMode;
                live.enabled = source.enabled;
            }

            return sources.Length;
        }

        internal static Transform ResolveSharedProbeAnchor(Transform rigRoot)
        {
            if (rigRoot == null)
                return null;

            Transform armature = FindChildRecursive(rigRoot, "Armature");
            return BundySkinProbePolicy.ResolveAnchor(
                rigRoot,
                path => rigRoot.Find(path),
                boneName => (armature != null ? FindChildRecursive(armature, boneName) : null)
                    ?? FindChildRecursive(rigRoot, boneName));
        }

        /// <summary>
        /// Unifies <c>probeAnchor</c> (and <c>updateWhenOffscreen</c> on skinned meshes) across
        /// every active body and head renderer on the Stranger, skipping hand-held props.
        /// </summary>
        internal static void ApplySharedProbeAnchor(GameObject rig)
        {
            if (rig == null)
                return;

            Transform sharedProbeAnchor = ResolveSharedProbeAnchor(rig.transform);
            if (sharedProbeAnchor == null)
                return;

            Transform chainsawProp = FindChildRecursive(rig.transform, "BundyProp_Chainsaw");
            Renderer[] allRenderers = rig.GetComponentsInChildren<Renderer>(true);
            var bodyRenderers = new List<Renderer>(allRenderers.Length);
            for (int i = 0; i < allRenderers.Length; i++)
            {
                Renderer renderer = allRenderers[i];
                if (renderer == null)
                    continue;
                if (!(renderer is SkinnedMeshRenderer) && !(renderer is MeshRenderer))
                    continue;
                if (chainsawProp != null && renderer.transform.IsChildOf(chainsawProp))
                    continue;
                bodyRenderers.Add(renderer);
            }

            BundySkinProbePolicy.ApplyToRenderers(
                bodyRenderers,
                sharedProbeAnchor,
                renderer => renderer is SkinnedMeshRenderer,
                (renderer, anchor) => renderer.probeAnchor = anchor,
                (renderer, offscreen) => ((SkinnedMeshRenderer)renderer).updateWhenOffscreen = offscreen);
        }

        internal static void ResetSharedProbeAnchor(IEnumerable<Renderer> renderers)
        {
            BundySkinProbePolicy.ResetProbeAnchors<Renderer, Transform>(
                renderers,
                (renderer, anchor) =>
                {
                    if (renderer != null)
                        renderer.probeAnchor = anchor;
                });
        }

        private static Transform FindChildRecursive(Transform parent, string childName)
        {
            if (parent == null)
                return null;

            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (string.Equals(child.name, childName, StringComparison.Ordinal))
                    return child;

                Transform nested = FindChildRecursive(child, childName);
                if (nested != null)
                    return nested;
            }

            return null;
        }

        private static Transform Resolve(Transform rigRoot, Transform skinRoot, Transform node)
        {
            var names = new List<string>();
            for (Transform t = node; t != skinRoot; t = t.parent)
            {
                Require(t != null, "a skin node lies outside the skin prefab");
                names.Add(t.name);
            }

            if (names.Count == 0)
                return rigRoot;
            names.Reverse();
            string path = string.Join("/", names);
            Transform found = rigRoot.Find(path);
            Require(found != null, "the rig has no node at " + path);
            return found;
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }

    /// <summary>Marks an instance that received the realistic skin, so the attach runs once.</summary>
    internal sealed class BundyRealisticSkinMarker : MonoBehaviour
    {
        internal Renderer[] Renderers;
    }
}
