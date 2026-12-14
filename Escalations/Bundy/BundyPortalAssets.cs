using System;
using System.Linq;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// The Stranger's portal prefab and sounds, from an optional data bundle that Y4NGZContent ships.
    /// Opened and validated as a whole once at plugin start, after the required asset set and never part of
    /// it: absent or invalid, <see cref="Ready"/> stays false and the Stranger spawns and relocates without
    /// portals. No hash check: the bundle is checked by its structure (<see cref="BundyPortalAssetRules"/>).
    /// </summary>
    internal static class BundyPortalAssets
    {
        private static readonly AudioClip[] s_clips = new AudioClip[BundyPortalAssetRules.ClipNames.Length];
        private static GameObject s_prefab;
        private static bool s_attempted;

        /// <summary>True only when the bundle passed every check; every asset below is null otherwise.</summary>
        internal static bool Ready { get; private set; }

        internal static GameObject Prefab => Ready ? s_prefab : null;
        // Indices follow BundyPortalAssetRules.ClipNames.
        internal static AudioClip OpenClip => Ready ? s_clips[0] : null;
        internal static AudioClip LoopClip => Ready ? s_clips[1] : null;
        internal static AudioClip StepClip => Ready ? s_clips[2] : null;
        internal static AudioClip CloseClip => Ready ? s_clips[3] : null;

        internal static void Load()
        {
            if (s_attempted)
                return;
            s_attempted = true;

            AssetBundle bundle = null;
            string path = null;
            string failure;
            try
            {
                path = BundyContentFiles.Find(BundyPortalAssetRules.BundleFileName);
                if (path == null)
                {
                    BundyPlugin.Log.LogInfo(
                        $"[Bundy] Stranger portal not installed ({BundyPortalAssetRules.BundleFileName} ships with Y4NGZContent).");
                    return;
                }

                bundle = AssetBundle.LoadFromFile(path);
                failure = bundle == null ? "it could not be opened as an AssetBundle" : Validate(bundle);
            }
            catch (Exception e)
            {
                failure = $"{e.GetType().Name}: {e.Message}";
            }

            if (failure == null)
            {
                Ready = true;
                BundyPlugin.Log.LogInfo(
                    $"[Bundy] Stranger portal validated: {BundyPortalAssetRules.PrefabName} and {s_clips.Length} clips from '{path}'.");
                return;
            }

            s_prefab = null;
            Array.Clear(s_clips, 0, s_clips.Length);
            string unload = string.Empty;
            if (bundle != null)
            {
                try { bundle.Unload(true); }
                catch (Exception e) { unload = $" (unloading it threw {e.GetType().Name}: {e.Message})"; }
            }

            BundyPlugin.Log.LogWarning(
                $"[Bundy] Stranger portal rejected ({failure}) from '{path}'{unload}; the Stranger spawns and relocates without portals.");
        }

        // Null when the bundle meets the whole contract and its assets are stored; otherwise the first broken rule.
        private static string Validate(AssetBundle bundle)
        {
            GameObject prefab = bundle.LoadAllAssets<GameObject>()
                .FirstOrDefault(p => p != null && p.name == BundyPortalAssetRules.PrefabName);
            if (prefab == null)
                return $"prefab {BundyPortalAssetRules.PrefabName} is missing";

            string failure = ValidatePrefab(prefab);
            if (failure != null)
                return failure;

            AudioClip[] clips = bundle.LoadAllAssets<AudioClip>();
            for (int i = 0; i < s_clips.Length; i++)
            {
                string name = BundyPortalAssetRules.ClipNames[i];
                AudioClip clip = clips.FirstOrDefault(c => c != null && BundyPortalAssetRules.IsClip(name, c.name));
                if (clip == null)
                    return $"clip {name} is missing";
                if (clip.loadState == AudioDataLoadState.Unloaded)
                    clip.LoadAudioData();
                if (clip.loadState != AudioDataLoadState.Loaded)
                    return $"clip {name} audio data unavailable";
                s_clips[i] = clip;
            }

            s_prefab = prefab;
            return null;
        }

        private static string ValidatePrefab(GameObject prefab)
        {
            foreach (Component component in prefab.GetComponentsInChildren<Component>(true))
            {
                if (component == null)
                    return "a missing script";
                string type = component.GetType().FullName;
                if (!BundyPortalAssetRules.IsAllowedComponent(type))
                    return $"component {type} on {component.name} is not allowed";
            }

            Transform root = prefab.transform;
            Transform disc = root.Find(BundyPortalAssetRules.DiscChild);
            MeshFilter filter = disc != null ? disc.GetComponent<MeshFilter>() : null;
            MeshRenderer discRenderer = disc != null ? disc.GetComponent<MeshRenderer>() : null;
            if (filter == null || discRenderer == null)
                return "Disc needs a MeshFilter and a MeshRenderer";
            if (filter.sharedMesh == null || filter.sharedMesh.vertexCount == 0)
                return "Disc has no mesh vertices";
            Material[] discMaterials = discRenderer.sharedMaterials;
            if (discMaterials.Length != 1 || discMaterials[0] == null || discMaterials[0].shader == null)
                return "Disc needs exactly one material with a shader";
            Shader discShader = discMaterials[0].shader;
            if (discShader.name != BundyPortalAssetRules.DiscShaderName)
                return $"Disc shader is {discShader.name}, not {BundyPortalAssetRules.DiscShaderName}";
            foreach (string property in BundyPortalAssetRules.DiscProperties)
                if (!discMaterials[0].HasProperty(property))
                    return $"Disc material has no {property}";

            Transform rim = root.Find(BundyPortalAssetRules.RimChild);
            if (rim == null || rim.GetComponent<ParticleSystem>() == null)
                return "Rim needs a particle system on itself";
            bool rimChildSystem = false;
            foreach (Transform child in rim)
                rimChildSystem |= child.GetComponent<ParticleSystem>() != null;
            if (!rimChildSystem)
                return "Rim has no direct child particle system";

            Transform burst = root.Find(BundyPortalAssetRules.BurstChild);
            if (burst == null || burst.GetComponent<ParticleSystem>() == null || burst.GetComponentsInChildren<ParticleSystem>(true).Length != 1)
                return "Burst needs exactly one particle system, on itself";

            Transform anchor = root.Find(BundyPortalAssetRules.LightAnchorChild);
            if (anchor == null || anchor.GetComponents<Component>().Length != 1)
                return "LightAnchor needs to be a bare transform";
            // Both are direct children of the root, so their local positions share the prefab's space.
            float anchorForward = anchor.localPosition.z - disc.localPosition.z;
            if (!BundyPortalAssetRules.IsLightAnchorClearOfDisc(anchorForward))
                return $"LightAnchor is {anchorForward:0.###} m in front of Disc, under {BundyPortalAssetRules.LightAnchorMinForwardMeters} m";

            foreach (ParticleSystem system in prefab.GetComponentsInChildren<ParticleSystem>(true))
            {
                if (system.main.playOnAwake)
                    return $"particle system {system.name} plays on awake";
                if (system.collision.enabled || system.lights.enabled || system.trails.enabled || system.subEmitters.enabled)
                    return $"particle system {system.name} uses collision, lights, trails or sub-emitters";
            }

            // A particle renderer is checked by its particle material only: its second slot is the trail
            // material, which Unity often serialises empty, and trails are refused above.
            foreach (Renderer renderer in prefab.GetComponentsInChildren<Renderer>(true))
            {
                Material[] materials = renderer is ParticleSystemRenderer ? new[] { renderer.sharedMaterial } : renderer.sharedMaterials;
                if (materials.Length == 0 || materials.Any(m => m == null || m.shader == null || !m.shader.isSupported))
                    return $"renderer {renderer.name} has a missing material, a missing shader or an unsupported shader";
            }

            return null;
        }
    }
}
