using System;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>What <see cref="BundyStrangerSack.ApplyToInstance"/> left visible on an instance.</summary>
    internal enum BundyStrangerPresentation
    {
        // Vanilla-Friendly Stranger is off (or the sack could not attach): the original body, untouched.
        OriginalBody,
        // The employee body is on; the original body, head and hair renderers are hidden.
        EmployeeBody,
        // The employee rig remap failed on this instance: the sack sits on the visible original body.
        SackOverOriginalBody,
    }

    /// <summary>
    /// #761. The vanilla-friendly Stranger: one client-local config switch that mutes every
    /// vocal cue (gated in <c>BundyAIBase.PlayBundyAudioLocal</c> through
    /// <see cref="VoicelinesMuted"/>) and dresses him in the employee body, or, when that rig remap
    /// fails on an instance, parents a burlap sack to his head bone over the original body.
    ///
    /// Both prefabs are validated at plugin start by <see cref="BundyAssetSet"/> (#1746 SP8); Bundy
    /// is not registered without them, so no spawn opens a bundle. A rig without a head bone logs
    /// and leaves him bare-headed.
    ///
    /// Attachment contract (see docs/assets/13-vanilla-friendly-stranger-sack.md): the
    /// prefab is authored in the BODY MESH'S OWN SPACE — the sack sits on the head in the rig's
    /// rest pose, exactly where it would sit if it were part of the body FBX. At runtime the
    /// attachment root is parented to the head bone with its local matrix set to the body
    /// mesh's bind pose for that bone, which maps mesh space onto bone space; the prefab's own
    /// transform is kept inside that root untouched. Nothing about bone axes has to be known in
    /// Blender. Only when no skinned mesh carrying the head bone can be found does the root
    /// degrade to identity (bone space), which the log names explicitly.
    /// </summary>
    internal static class BundyStrangerSack
    {
        internal const string AttachmentRootName = "Y4NGZ_StrangerSackRoot";
        private const string ArmatureName = "Armature";
        private const string HeadBoneName = "head";

        /// <summary>
        /// The config switch as it applies on this machine. Default on: the vanilla-friendly Stranger
        /// is the shipped look. #2194: also on whenever the realistic body is not installed.
        /// </summary>
        internal static bool Enabled => BundyStrangerRules.VanillaFriendlyEffective(Configured, RealisticBodyAvailable);

        private static bool Configured => BundyPlugin.ModConfig?.VanillaFriendlyStranger?.Value ?? true;

        /// <summary>
        /// #2194: whether the validated Stranger rig carries the realistic body. Set once by
        /// <see cref="BundyAssetSet"/>; true until then, and when the rig could not be read.
        /// </summary>
        internal static bool RealisticBodyAvailable { get; private set; } = true;

        internal static void SetRealisticBodyAvailable(bool available)
        {
            RealisticBodyAvailable = available;
            if (BundyStrangerRules.SavedChoiceOverridden(Configured, available))
                BundyPlugin.Log?.LogInfo(
                    "[Bundy] 'Vanilla-Friendly Stranger' is off in the config, but the original body is not installed: " +
                    "he uses the vanilla-friendly look and stays mute. The saved setting is kept.");
        }

        /// <summary>Read by the audio path on every vocal cue. Same switch, named for what it does there.</summary>
        internal static bool VoicelinesMuted => Enabled;

        /// <summary>
        /// Called from <c>BundyAIBase.Start</c> on every client, before the original-body material pass
        /// (which it skips when this returns <see cref="BundyStrangerPresentation.EmployeeBody"/>).
        /// Idempotent: a second call on a dressed instance returns its presentation without changing it.
        /// </summary>
        internal static BundyStrangerPresentation ApplyToInstance(BundyAIBase instance)
        {
            if (instance == null)
                return BundyStrangerPresentation.OriginalBody;
            if (!Enabled)
            {
                // #2194: the original look. A rig without its own body takes it from the skin bundle.
                BundyRealisticSkin.TryAttach(instance);
                return BundyStrangerPresentation.OriginalBody;
            }

            if (BundyStrangerEmployee.TryApplyToInstance(instance))
                return BundyStrangerPresentation.EmployeeBody;

            GameObject root = null;
            try
            {
                if (instance.GetComponentInChildren<BundyStrangerSackMarker>(true) != null)
                    return BundyStrangerPresentation.SackOverOriginalBody;

                // The sack goes over the original body, so that body has to be there first.
                if (!BundyRealisticSkin.TryAttach(instance) || !RealisticBodyAvailable)
                    BundyPlugin.Log?.LogError(
                        "[Bundy] The employee body could not be fitted and no original body is installed: " +
                        "this Stranger shows only the sack and his saw.");

                Transform head = ResolveHeadBone(instance);
                if (head == null)
                {
                    BundyPlugin.Log?.LogWarning(
                        "[Bundy] Vanilla-friendly sack skipped: no 'head' bone was found on this instance, " +
                        "so he stays bare-headed. Voicelines are still muted.");
                    return BundyStrangerPresentation.OriginalBody;
                }

                root = new GameObject(AttachmentRootName);
                BundyStrangerSackMarker marker = root.AddComponent<BundyStrangerSackMarker>();
                root.transform.SetParent(head, false);
                root.transform.localPosition = Vector3.zero;
                root.transform.localRotation = Quaternion.identity;
                root.transform.localScale = Vector3.one;

                int layer = ResolveBodyLayer(instance);
                root.layer = layer;

                string placement = ApplyBindPoseToRoot(instance, head, root.transform)
                    ? "bind pose (mesh space)"
                    : "identity (bone space; no skinned mesh carried the head bone)";
                GameObject sack = UnityEngine.Object.Instantiate(BundyAssetSet.SackPrefab, root.transform, false);
                sack.name = BundyAssetValidation.SackPrefabName;

                PrepareRenderers(root, layer);
                marker.HiddenHair = HideHair(instance);

                BundyPlugin.Log?.LogInfo(
                    $"[Bundy] Vanilla-friendly sack attached to '{head.name}': prefab '{sack.name}', " +
                    $"placement={placement}, hairRenderersHidden={marker.HiddenHair?.Length ?? 0}, layer={layer}.");
                return BundyStrangerPresentation.SackOverOriginalBody;
            }
            catch (Exception e)
            {
                // No half-built root may stay behind: its marker would claim a sack on the next call.
                if (root != null)
                    UnityEngine.Object.Destroy(root);
                BundyPlugin.Log?.LogWarning($"[Bundy] Vanilla-friendly sack failed to attach; he stays bare-headed. {e.GetType().Name}: {e.Message}");
                return BundyStrangerPresentation.OriginalBody;
            }
        }

        private static Transform ResolveHeadBone(BundyAIBase instance)
        {
            Animator animator = instance.creatureAnimator ?? instance.GetComponentInChildren<Animator>(true);
            Transform searchRoot = instance.transform;
            if (animator != null)
                searchRoot = FindChildRecursive(animator.transform, ArmatureName) ?? animator.transform;

            Transform head = FindChildRecursive(searchRoot, HeadBoneName)
                ?? FindChildRecursive(instance.transform, HeadBoneName);
            if (head == null && animator != null && animator.avatar != null && animator.avatar.isHuman)
                head = animator.GetBoneTransform(HumanBodyBones.Head);
            return head;
        }

        /// <summary>
        /// Sets <paramref name="root"/>'s local transform to the body mesh's bind pose for the head
        /// bone. bindposes[i] maps mesh-local space into bone i's local space, so a child of the
        /// bone carrying that matrix places mesh-space authored geometry exactly where it sat on the
        /// rest pose and animates with the bone from there.
        /// </summary>
        private static bool ApplyBindPoseToRoot(BundyAIBase instance, Transform head, Transform root)
        {
            SkinnedMeshRenderer[] skinned = instance.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            SkinnedMeshRenderer best = null;
            int bestIndex = -1;
            foreach (SkinnedMeshRenderer smr in skinned)
            {
                if (smr == null || smr.sharedMesh == null)
                    continue;
                Transform[] bones = smr.bones;
                Matrix4x4[] bindposes = smr.sharedMesh.bindposes;
                if (bones == null || bindposes == null || bones.Length != bindposes.Length)
                    continue;
                int index = Array.IndexOf(bones, head);
                if (index < 0)
                    continue;
                // Prefer the richest skin: the body carries the whole rig, eyes/teeth carry a few bones.
                if (best == null || bones.Length > best.bones.Length)
                {
                    best = smr;
                    bestIndex = index;
                }
            }

            if (best == null)
                return false;

            Matrix4x4 bind = best.sharedMesh.bindposes[bestIndex];
            root.localPosition = bind.GetColumn(3);
            root.localRotation = bind.rotation;
            root.localScale = bind.lossyScale;
            return true;
        }

        private static void PrepareRenderers(GameObject root, int layer)
        {
            // The sack must never be a collider: the chainsaw blade hitbox, the body hitbox and the
            // gate probes all raycast around the head and a stray collider there would block them.
            foreach (Collider collider in root.GetComponentsInChildren<Collider>(true))
                UnityEngine.Object.Destroy(collider);

            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                t.gameObject.layer = layer;

            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                renderer.receiveShadows = true;
            }
        }

        private static int ResolveBodyLayer(BundyAIBase instance)
        {
            SkinnedMeshRenderer body = instance.GetComponentInChildren<SkinnedMeshRenderer>(true);
            return body != null ? body.gameObject.layer : instance.gameObject.layer;
        }

        /// <summary>
        /// Hair and scalp are alpha-blended cards that would poke through any sack; hide those
        /// renderers wholesale. Same material-name test as the cosmetic tint pass in
        /// <c>BundyAIBase.Setup.cs</c> so the two agree on what "hair" is.
        /// </summary>
        private static Renderer[] HideHair(BundyAIBase instance)
        {
            var hidden = new System.Collections.Generic.List<Renderer>();
            foreach (Renderer renderer in instance.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || renderer.GetComponentInParent<BundyStrangerSackMarker>() != null)
                    continue;
                bool isHair = false;
                foreach (Material shared in renderer.sharedMaterials)
                {
                    if (shared == null)
                        continue;
                    if (shared.name.IndexOf("Hair_Transparency", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        shared.name.IndexOf("Scalp_Transparency", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        isHair = true;
                        break;
                    }
                }
                if (!isHair || !renderer.enabled)
                    continue;
                renderer.enabled = false;
                hidden.Add(renderer);
            }
            return hidden.ToArray();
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
    }

    /// <summary>
    /// Marks the sack attachment root on an instance so <see cref="BundyStrangerSack.ApplyToInstance"/>
    /// is idempotent, and remembers what it hid so a debug path can restore it.
    /// </summary>
    internal sealed class BundyStrangerSackMarker : MonoBehaviour
    {
        internal Renderer[] HiddenHair;
    }
}
