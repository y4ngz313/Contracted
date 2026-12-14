using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// #1788 S3 (V1-V5), every peer, presentation only: the Masked a Blacksite soldier turned into wears that soldier's
    /// body. Nothing here is replicated or authoritative. The soldier's replicated spawn state (IsConverted +
    /// ConvertedIntoId) asks for the look from ApplyConvertedState on every peer, late joiners included; the look is
    /// built from that Masked's own Update postfix, so vanilla Start has already cached its renderers and the clone
    /// never joins EnemyAI.skinnedMeshRenderers. No RPC, no NetworkVariable, nothing on the vanilla prefab.
    ///
    /// <para><b>Teardown.</b> <see cref="Forget"/> (the soldier's OnNetworkDespawn) and <see cref="Reset"/>
    /// (MaskedVsSoldiers.Reset, round teardown) restore the living Masked and destroy the clone; a destroyed Masked
    /// takes its child clone with it and the next tick drops the entry. A request whose Masked never spawns on this
    /// peer is dropped after <see cref="PendingGiveUpSeconds"/>, from any Masked's update or the turned soldier's own
    /// (<see cref="ExpirePending"/>), so the bound holds when no Masked updates here at all.</para>
    ///
    /// <para><b>Fallback.</b> A soldier rig that does not map onto the Masked metarig (the legacy mixamorig prefab),
    /// missing bindposes or a missing head pair keeps the plain vanilla Masked, logged once a round.</para>
    ///
    /// <para><b>Test seams.</b> <see cref="Request"/>, <see cref="Tick"/>, <see cref="AfterMaskedUpdate"/>,
    /// <see cref="ExpirePending"/>, <see cref="Forget"/>, <see cref="Reset"/>, <see cref="PendingCount"/> and
    /// <see cref="LookCount"/> are internal so the native fixture can drive them on synthetic rigs.</para>
    /// </summary>
    internal static class MaskedSoldierLook
    {
        internal const float PendingGiveUpSeconds = 30f;

        private struct PendingLook
        {
            internal BlacksiteSoldierAI Soldier;
            internal ulong MaskedId;
            internal float Since;
        }

        private static readonly List<PendingLook> Pending = new List<PendingLook>();
        private static readonly List<MaskedSoldierLookPose> Looks = new List<MaskedSoldierLookPose>();
        private static bool _fallbackLogged, _giveUpLogged;

        internal static int PendingCount => Pending.Count;
        internal static int LookCount => Looks.Count;

        /// <summary>Every peer, from ApplyConvertedState: this soldier now shows as the Masked <paramref name="maskedId"/>.</summary>
        internal static void Request(BlacksiteSoldierAI soldier, ulong maskedId)
        {
            if (soldier == null || maskedId == 0) return;
            for (int i = 0; i < Looks.Count; i++)
                if (Looks[i] != null && ReferenceEquals(Looks[i].Soldier, soldier)) return;
            for (int i = 0; i < Pending.Count; i++)
                if (ReferenceEquals(Pending[i].Soldier, soldier)) return;
            Pending.Add(new PendingLook { Soldier = soldier, MaskedId = maskedId, Since = Time.realtimeSinceStartup });
        }

        /// <summary>Every peer, after MaskedPlayerEnemy.Update; one count check when nothing is asked for or worn.</summary>
        internal static void AfterMaskedUpdate(MaskedPlayerEnemy masked)
        {
            if (Pending.Count == 0 && Looks.Count == 0) return;
            Tick(masked, Time.realtimeSinceStartup);
        }

        internal static void Tick(MaskedPlayerEnemy masked, float now)
        {
            for (int i = Looks.Count - 1; i >= 0; i--)
            {
                var look = Looks[i];
                // A destroyed Masked took the clone (its child) with it; nothing is left to restore.
                if (look == null) { Looks.RemoveAt(i); continue; }
                if (look.Soldier == null) { look.Teardown(); Looks.RemoveAt(i); }
            }
            if (Pending.Count == 0 || masked == null) return;
            ulong id = masked.NetworkObjectId;
            for (int i = Pending.Count - 1; i >= 0; i--)
            {
                var entry = Pending[i];
                if (entry.Soldier == null) { Pending.RemoveAt(i); continue; }
                if (entry.MaskedId != id) continue;
                Pending.RemoveAt(i);
                Build(entry.Soldier, masked, id);
            }
            ExpirePending(now);
        }

        /// <summary>Every peer: a request whose Masked has not spawned here within the bound keeps the vanilla look,
        /// logged once a round. Also from the turned soldier's Update, so no Masked has to exist on this peer.</summary>
        internal static void ExpirePending(float now)
        {
            if (Pending.Count == 0) return;
            for (int i = Pending.Count - 1; i >= 0; i--)
            {
                var entry = Pending[i];
                if (entry.Soldier == null) { Pending.RemoveAt(i); continue; }
                if (now - entry.Since <= PendingGiveUpSeconds) continue;
                Pending.RemoveAt(i);
                if (_giveUpLogged) continue;
                _giveUpLogged = true;
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] #1788 Masked turn keeps the vanilla look for member {entry.Soldier.MemberIndex}: "
                    + $"Masked id {entry.MaskedId} did not spawn on this peer within {PendingGiveUpSeconds:0} s.");
            }
        }

        /// <summary>Every peer, from the soldier's OnNetworkDespawn: his look leaves the Masked, which shows as vanilla again.</summary>
        internal static void Forget(BlacksiteSoldierAI soldier)
        {
            for (int i = Pending.Count - 1; i >= 0; i--)
                if (ReferenceEquals(Pending[i].Soldier, soldier)) Pending.RemoveAt(i);
            for (int i = Looks.Count - 1; i >= 0; i--)
            {
                var look = Looks[i];
                if (look == null) { Looks.RemoveAt(i); continue; }
                if (!ReferenceEquals(look.Soldier, soldier)) continue;
                look.Teardown();
                Looks.RemoveAt(i);
            }
        }

        /// <summary>Every peer, from MaskedVsSoldiers.Reset: every look and request is dropped and the log latches reopen.</summary>
        internal static void Reset()
        {
            for (int i = 0; i < Looks.Count; i++)
                if (Looks[i] != null) Looks[i].Teardown();
            Looks.Clear();
            Pending.Clear();
            _fallbackLogged = false;
            _giveUpLogged = false;
        }

        private static void Build(BlacksiteSoldierAI soldier, MaskedPlayerEnemy masked, ulong id)
        {
            var binding = soldier.RigBinding;
            Transform visualRoot = binding != null ? binding.VisualRoot : null;
            string reason;
            MaskedSoldierLookPose look = null;
            if (visualRoot == null) reason = "the soldier has no bound visual root";
            else look = MaskedSoldierLookPose.TryCreate(soldier, visualRoot, binding.WeaponRoot, masked, out reason);
            if (look == null)
            {
                if (_fallbackLogged) return;
                _fallbackLogged = true;
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] #1788 Masked turn keeps the vanilla look for member {soldier.MemberIndex}: {reason}.");
                return;
            }
            Looks.Add(look);
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] #1788 Masked id {id} wears member {soldier.MemberIndex}'s look: "
                + $"{look.CopiedBones} bones copied a frame, {look.MaskCount} mask objects {look.MaskRule}.");
        }
    }

    /// <summary>
    /// #1788 S3: the per-Masked half of <see cref="MaskedSoldierLook"/>, on the clone root under the Masked root. Late
    /// (32000, as BlacksiteCarryPresentation) so the Masked's animator, rig constraints and vanilla LateUpdate have
    /// posed its metarig. Each frame, allocation-free: every mapped soldier bone takes the Masked bone's root-space
    /// rotation delta from bind, R_s = (R_m_now * inv(R_m_bind)) * R_s_bind, written parent-to-child; the soldier hips
    /// follow the Masked root bone's root-space translation from bind scaled by the hips-height ratio; the clone
    /// renderers copy rendererLOD0's layer and enabled; the mask objects ride the soldier head.
    /// </summary>
    [DefaultExecutionOrder(32000)]
    internal sealed class MaskedSoldierLookPose : MonoBehaviour
    {
        internal const string CloneSuffix = "_MaskedLook";
        // The face point is the mean of the head-weighted vertices within this many metres of the most forward one.
        private const float FaceSlabMetres = .03f;
        private const float HeadWeightFloor = .5f;
        private static readonly List<Vector3> Vertices = new List<Vector3>();

        internal BlacksiteSoldierAI Soldier { get; private set; }
        internal int CopiedBones => _dst.Length;
        internal int MaskCount => _masks.Length;
        internal string MaskRule { get; private set; }

        private Transform _maskedRoot, _cloneRoot, _maskedHips, _cloneHead;
        private Transform[] _src, _dst;
        private Quaternion[] _pre, _parentOffset, _now;
        private int[] _ancestor, _hipsSlots;
        private Vector3[] _hipsBind;
        private Matrix4x4[] _hipsParentInverse;
        private Vector3 _maskedHipsBind;
        private float _hipsScale;
        private Matrix4x4 _rootToClone;
        private SkinnedMeshRenderer _lod0;
        private GameObject _lod0Object;
        private SkinnedMeshRenderer[] _renderers;
        private GameObject[] _rendererObjects;
        private int _layer = -1;
        private bool _shown;
        private Renderer[] _hidden;
        private bool[] _hiddenWas;
        private Transform[] _masks;
        private Vector3[] _maskPoint, _maskPosition, _maskScale;
        private Quaternion[] _maskRotation;
        private bool _tornDown;

        private sealed class Source
        {
            internal SkinnedMeshRenderer Renderer;
            internal Transform[] Bones;
            internal Matrix4x4[] Bind;
            internal int[] Map;
        }

        private void LateUpdate() => Apply();

        internal void Apply()
        {
            if (_tornDown || _maskedRoot == null) return;
            Quaternion frame = Quaternion.Inverse(_cloneRoot.rotation);
            for (int k = 0; k < _dst.Length; k++)
            {
                Quaternion target = frame * _src[k].rotation * _pre[k];
                _now[k] = target;
                int ancestor = _ancestor[k];
                Quaternion parent = ancestor >= 0 ? _now[ancestor] * _parentOffset[k] : _parentOffset[k];
                _dst[k].localRotation = Quaternion.Inverse(parent) * target;
            }
            Vector3 hips = _rootToClone.MultiplyVector((_maskedRoot.InverseTransformPoint(_maskedHips.position) - _maskedHipsBind) * _hipsScale);
            for (int h = 0; h < _hipsSlots.Length; h++)
                _dst[_hipsSlots[h]].localPosition = _hipsParentInverse[h].MultiplyPoint3x4(_hipsBind[h] + hips);
            if (_lod0 != null)
            {
                int layer = _lod0Object.layer;
                bool shown = _lod0.enabled;
                if (layer != _layer || shown != _shown)
                {
                    _layer = layer;
                    _shown = shown;
                    for (int r = 0; r < _renderers.Length; r++)
                    {
                        _rendererObjects[r].layer = layer;
                        _renderers[r].enabled = shown;
                    }
                }
            }
            for (int m = 0; m < _masks.Length; m++)
                if (_masks[m] != null) _masks[m].position = _cloneHead.TransformPoint(_maskPoint[m]);
        }

        /// <summary>Restores the living Masked (body renderers, mask poses) and destroys the clone. Idempotent.</summary>
        internal void Teardown()
        {
            if (_tornDown) return;
            _tornDown = true;
            for (int i = 0; i < _hidden.Length; i++)
                if (_hidden[i] != null) _hidden[i].forceRenderingOff = _hiddenWas[i];
            for (int m = 0; m < _masks.Length; m++)
            {
                if (_masks[m] == null) continue;
                _masks[m].localPosition = _maskPosition[m];
                _masks[m].localRotation = _maskRotation[m];
                _masks[m].localScale = _maskScale[m];
            }
            UnityEngine.Object.Destroy(gameObject);
        }

        internal static MaskedSoldierLookPose TryCreate(BlacksiteSoldierAI soldier, Transform visualRoot, Transform weaponRoot,
            MaskedPlayerEnemy masked, out string reason)
        {
            reason = null;
            if (masked == null) { reason = "the Masked is gone"; return null; }
            SkinnedMeshRenderer lod0 = masked.rendererLOD0;
            Mesh maskedMesh = lod0 != null ? lod0.sharedMesh : null;
            Transform[] maskedBones = lod0 != null ? lod0.bones : null;
            Matrix4x4[] maskedBind = maskedMesh != null ? maskedMesh.bindposes : null;
            if (maskedMesh == null || maskedBones == null || maskedBones.Length == 0 || maskedBind.Length != maskedBones.Length)
            { reason = "the Masked LOD0 renderer has no bindposes for its bones"; return null; }
            if (!TryMaskedBindFrame(masked, maskedMesh, maskedBind, out Matrix4x4 maskedFrame, out int maskedRootIndex)
                || maskedBones[maskedRootIndex] == null)
            { reason = "the Masked root bone is missing"; return null; }

            var maskedIndex = new Dictionary<string, int>(maskedBones.Length, StringComparer.Ordinal);
            for (int j = 0; j < maskedBones.Length; j++)
            {
                if (maskedBones[j] == null) continue;
                string key = maskedBones[j].name.Replace('.', '_');
                if (!maskedIndex.ContainsKey(key)) maskedIndex.Add(key, j);
            }
            int maskedHead = HeadIndex(masked, maskedBones);
            if (maskedHead < 0) { reason = "the Masked mask hangs from no metarig bone"; return null; }

            // Only renderers whose weighted bones all map are kept. Nothing else of the soldier (equipment, weapon,
            // lights, audio, colliders, scan node, animator) is copied: the clone is rebuilt from transforms and skin.
            var kept = new List<Source>();
            string rejection = null;
            foreach (SkinnedMeshRenderer renderer in visualRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (renderer == null || (weaponRoot != null && renderer.transform.IsChildOf(weaponRoot))) continue;
                if (TryMapSource(renderer, visualRoot, maskedIndex, out Source source, out string why)) kept.Add(source);
                else if (rejection == null) rejection = why;
            }
            if (kept.Count == 0) { reason = rejection ?? "the soldier has no skinned renderer"; return null; }

            // Soldier bind in clone-root (visual root) space, straight from his bindposes: his live bones are posed.
            var bind = new Dictionary<Transform, Matrix4x4>();
            Transform soldierHead = null;
            Source headSource = null;
            int headSlot = -1;
            foreach (var source in kept)
            {
                Matrix4x4 meshToVisual = visualRoot.worldToLocalMatrix * source.Renderer.transform.localToWorldMatrix;
                for (int i = 0; i < source.Bones.Length; i++)
                {
                    Transform bone = source.Bones[i];
                    if (bone == null) continue;
                    if (!bind.ContainsKey(bone)) bind.Add(bone, meshToVisual * source.Bind[i].inverse);
                    if (soldierHead == null && source.Map[i] == maskedHead) { soldierHead = bone; headSource = source; headSlot = i; }
                }
            }
            if (soldierHead == null) { reason = "no soldier bone maps the Masked head"; return null; }

            // The clone root stands under the Masked root where the visual root stands under the soldier root, so the
            // two characters share one root space and the soldier's feet meet the Masked's ground.
            Matrix4x4 visualLocal = soldier.transform.worldToLocalMatrix * visualRoot.localToWorldMatrix;
            int layer = lod0.gameObject.layer;
            var cloneObject = new GameObject(visualRoot.name + CloneSuffix) { layer = layer };
            Transform cloneRoot = cloneObject.transform;
            cloneRoot.SetParent(masked.transform, false);
            Decompose(visualLocal, out Vector3 rootPosition, out Quaternion rootRotation, out Vector3 rootScale);
            cloneRoot.localPosition = rootPosition;
            cloneRoot.localRotation = rootRotation;
            cloneRoot.localScale = rootScale;

            var needed = new HashSet<Transform>();
            foreach (var source in kept)
            {
                Need(source.Renderer.transform, visualRoot, needed);
                if (source.Renderer.rootBone != null) Need(source.Renderer.rootBone, visualRoot, needed);
                foreach (Transform bone in source.Bones)
                    if (bone != null) Need(bone, visualRoot, needed);
            }
            var clones = new Dictionary<Transform, Transform> { { visualRoot, cloneRoot } };
            CloneBranch(visualRoot, cloneRoot, visualRoot, needed, bind, clones, layer);

            var look = cloneObject.AddComponent<MaskedSoldierLookPose>();
            look.Soldier = soldier;
            look._maskedRoot = masked.transform;
            look._cloneRoot = cloneRoot;
            look._lod0 = lod0;
            look._lod0Object = lod0.gameObject;
            look.BuildRenderers(kept, clones, lod0);
            look.BuildCopy(kept, bind, clones, visualRoot, visualLocal, maskedBones, maskedBind, maskedFrame, maskedRootIndex);
            look.HideMaskedBody(masked, maskedBones[maskedRootIndex]);
            look.BuildMasks(masked, maskedBones[maskedHead], maskedFrame * maskedBind[maskedHead].inverse, maskedMesh, maskedFrame,
                maskedHead, clones[soldierHead], visualLocal * bind[soldierHead], headSource, headSlot, soldier.transform);
            look.Apply();
            return look;
        }

        // The vanilla LOD1 transform is not the Masked mesh's bind frame (SMR * inverse(bindpose) puts the hips 3.3 m too
        // high at scale .74 instead of .166). The root bone fixes the frame instead: the prefab's spine chain is authored
        // at bind. The live instance stands in when no prefab with the same mesh is reachable.
        private static bool TryMaskedBindFrame(MaskedPlayerEnemy masked, Mesh mesh, Matrix4x4[] bindposes, out Matrix4x4 frame, out int rootIndex)
        {
            frame = Matrix4x4.identity;
            rootIndex = 0;
            MaskedPlayerEnemy reference = masked;
            GameObject prefab = masked.enemyType != null ? masked.enemyType.enemyPrefab : null;
            MaskedPlayerEnemy authored = prefab != null ? prefab.GetComponent<MaskedPlayerEnemy>() : null;
            if (authored != null && authored.rendererLOD0 != null && authored.rendererLOD0.sharedMesh == mesh) reference = authored;
            Transform[] bones = reference.rendererLOD0.bones;
            if (bones.Length != bindposes.Length) return false;
            Transform rootBone = reference.rendererLOD0.rootBone;
            rootIndex = rootBone != null ? Array.IndexOf(bones, rootBone) : -1;
            if (rootIndex < 0) rootIndex = 0;
            if (bones[rootIndex] == null) return false;
            frame = reference.transform.worldToLocalMatrix * bones[rootIndex].localToWorldMatrix * bindposes[rootIndex];
            return true;
        }

        // The metarig bone the vanilla mask hangs from (spine.004).
        private static int HeadIndex(MaskedPlayerEnemy masked, Transform[] bones)
        {
            if (masked.maskTypes == null) return -1;
            foreach (GameObject mask in masked.maskTypes)
            {
                if (mask == null) continue;
                for (Transform t = mask.transform.parent; t != null; t = t.parent)
                {
                    int index = Array.IndexOf(bones, t);
                    if (index >= 0) return index;
                }
            }
            return -1;
        }

        private static bool TryMapSource(SkinnedMeshRenderer renderer, Transform visualRoot, Dictionary<string, int> maskedIndex,
            out Source source, out string why)
        {
            source = null;
            why = null;
            Mesh mesh = renderer.sharedMesh;
            Transform[] bones = renderer.bones;
            if (mesh == null || bones == null || bones.Length == 0) { why = $"soldier renderer '{renderer.name}' has no skinned mesh"; return false; }
            Matrix4x4[] bindposes = mesh.bindposes;
            if (bindposes.Length != bones.Length) { why = $"soldier renderer '{renderer.name}' has {bindposes.Length} bindposes for {bones.Length} bones"; return false; }
            bool[] weighted = WeightedBones(mesh, bones);
            var map = new int[bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                map[i] = -1;
                Transform bone = bones[i];
                if (bone == null || bone == visualRoot || !bone.IsChildOf(visualRoot))
                {
                    if (weighted[i]) { why = $"soldier renderer '{renderer.name}' bone {i} is not under its visual root"; return false; }
                    continue;
                }
                if (maskedIndex.TryGetValue(bone.name, out int j)) map[i] = j;
                else if (weighted[i]) { why = $"soldier bone '{bone.name}' has no Masked metarig counterpart"; return false; }
            }
            source = new Source { Renderer = renderer, Bones = bones, Bind = bindposes, Map = map };
            return true;
        }

        // A readable mesh names its weighted bones; otherwise every bone but the unweighted '_end' leaves must map.
        private static bool[] WeightedBones(Mesh mesh, Transform[] bones)
        {
            var weighted = new bool[bones.Length];
            if (mesh.isReadable)
            {
                NativeArray<BoneWeight1> weights = mesh.GetAllBoneWeights();
                if (weights.Length > 0)
                {
                    for (int w = 0; w < weights.Length; w++)
                    {
                        BoneWeight1 weight = weights[w];
                        if (weight.weight > 0f && weight.boneIndex >= 0 && weight.boneIndex < weighted.Length) weighted[weight.boneIndex] = true;
                    }
                    return weighted;
                }
            }
            for (int i = 0; i < weighted.Length; i++)
                weighted[i] = bones[i] == null || !bones[i].name.EndsWith("_end", StringComparison.Ordinal);
            return weighted;
        }

        private static void Need(Transform t, Transform visualRoot, HashSet<Transform> needed)
        {
            for (; t != null && t != visualRoot; t = t.parent)
                if (!needed.Add(t)) return;
        }

        // Transforms only: every needed node under the visual root, bones at their bind (from bindposes), anything else at
        // its authored local pose. No component of the soldier is copied.
        private static void CloneBranch(Transform source, Transform clone, Transform visualRoot, HashSet<Transform> needed,
            Dictionary<Transform, Matrix4x4> bind, Dictionary<Transform, Transform> clones, int layer)
        {
            for (int c = 0; c < source.childCount; c++)
            {
                Transform child = source.GetChild(c);
                if (!needed.Contains(child)) continue;
                Transform copy = new GameObject(child.name) { layer = layer }.transform;
                copy.SetParent(clone, false);
                if (bind.TryGetValue(child, out Matrix4x4 childBind))
                {
                    Decompose(InVisual(source, visualRoot, bind).inverse * childBind, out Vector3 position, out Quaternion rotation, out Vector3 scale);
                    copy.localPosition = position;
                    copy.localRotation = rotation;
                    copy.localScale = scale;
                }
                else
                {
                    copy.localPosition = child.localPosition;
                    copy.localRotation = child.localRotation;
                    copy.localScale = child.localScale;
                }
                clones.Add(child, copy);
                CloneBranch(child, copy, visualRoot, needed, bind, clones, layer);
            }
        }

        // A node's pose in visual-root space as the clone holds it at rest: a bone at its bind, anything else as authored.
        private static Matrix4x4 InVisual(Transform t, Transform visualRoot, Dictionary<Transform, Matrix4x4> bind)
        {
            if (t == visualRoot) return Matrix4x4.identity;
            return bind.TryGetValue(t, out Matrix4x4 matrix) ? matrix : visualRoot.worldToLocalMatrix * t.localToWorldMatrix;
        }

        private void BuildRenderers(List<Source> kept, Dictionary<Transform, Transform> clones, SkinnedMeshRenderer lod0)
        {
            _renderers = new SkinnedMeshRenderer[kept.Count];
            _rendererObjects = new GameObject[kept.Count];
            for (int s = 0; s < kept.Count; s++)
            {
                SkinnedMeshRenderer from = kept[s].Renderer;
                var bones = new Transform[kept[s].Bones.Length];
                for (int i = 0; i < bones.Length; i++)
                    bones[i] = kept[s].Bones[i] != null && clones.TryGetValue(kept[s].Bones[i], out Transform bone) ? bone : null;
                GameObject host = clones[from.transform].gameObject;
                var renderer = host.AddComponent<SkinnedMeshRenderer>();
                renderer.sharedMesh = from.sharedMesh;
                renderer.bones = bones;
                renderer.rootBone = from.rootBone != null && clones.TryGetValue(from.rootBone, out Transform rootBone) ? rootBone : null;
                renderer.sharedMaterials = from.sharedMaterials;
                renderer.localBounds = from.localBounds;
                renderer.updateWhenOffscreen = from.updateWhenOffscreen;
                renderer.quality = from.quality;
                renderer.skinnedMotionVectors = from.skinnedMotionVectors;
                renderer.motionVectorGenerationMode = from.motionVectorGenerationMode;
                renderer.lightProbeUsage = from.lightProbeUsage;
                renderer.reflectionProbeUsage = from.reflectionProbeUsage;
                renderer.renderingLayerMask = from.renderingLayerMask;
                renderer.shadowCastingMode = lod0.shadowCastingMode;
                renderer.receiveShadows = lod0.receiveShadows;
                for (int b = 0; b < from.sharedMesh.blendShapeCount; b++)
                    renderer.SetBlendShapeWeight(b, from.GetBlendShapeWeight(b));
                renderer.enabled = lod0.enabled;
                _renderers[s] = renderer;
                _rendererObjects[s] = host;
            }
        }

        private void BuildCopy(List<Source> kept, Dictionary<Transform, Matrix4x4> bind, Dictionary<Transform, Transform> clones,
            Transform visualRoot, Matrix4x4 visualLocal, Transform[] maskedBones, Matrix4x4[] maskedBind, Matrix4x4 maskedFrame, int maskedRootIndex)
        {
            // Every soldier bone with a metarig counterpart, ordered root-first so a parent is written before its children.
            var bones = new List<Transform>();
            var targets = new List<int>();
            foreach (var source in kept)
                for (int i = 0; i < source.Bones.Length; i++)
                    if (source.Map[i] >= 0 && !bones.Contains(source.Bones[i]))
                    {
                        bones.Add(source.Bones[i]);
                        targets.Add(source.Map[i]);
                    }
            int count = bones.Count;
            var depth = new int[count];
            var order = new int[count];
            for (int k = 0; k < count; k++)
            {
                order[k] = k;
                for (Transform t = bones[k]; t != visualRoot; t = t.parent) depth[k]++;
            }
            Array.Sort(depth, order);

            Quaternion visualRotation = Rotation(visualLocal);
            _src = new Transform[count];
            _dst = new Transform[count];
            _pre = new Quaternion[count];
            _parentOffset = new Quaternion[count];
            _now = new Quaternion[count];
            _ancestor = new int[count];
            var slot = new Dictionary<Transform, int>(count);
            int roots = 0;
            for (int k = 0; k < count; k++)
            {
                Transform bone = bones[order[k]];
                int j = targets[order[k]];
                slot.Add(bone, k);
                _src[k] = maskedBones[j];
                _dst[k] = clones[bone];
                _pre[k] = Quaternion.Inverse(Rotation(maskedFrame * maskedBind[j].inverse)) * visualRotation * Rotation(bind[bone]);
                // The nearest written ancestor, and the bind rotation from its frame to this bone's parent: nodes in
                // between keep their bind pose in the clone, so that offset is constant.
                _ancestor[k] = -1;
                Transform ancestorBone = null;
                for (Transform t = bone.parent; t != null && t != visualRoot; t = t.parent)
                    if (slot.TryGetValue(t, out int ancestor)) { _ancestor[k] = ancestor; ancestorBone = t; break; }
                Quaternion parentBind = Rotation(InVisual(bone.parent, visualRoot, bind));
                _parentOffset[k] = ancestorBone != null ? Quaternion.Inverse(Rotation(bind[ancestorBone])) * parentBind : parentBind;
                if (ancestorBone == null) roots++;
            }

            // The topmost written bones (the soldier's spine_001) also take the Masked root bone's (spine) translation
            // from bind, scaled by the hips-height ratio.
            _hipsSlots = new int[roots];
            _hipsBind = new Vector3[roots];
            _hipsParentInverse = new Matrix4x4[roots];
            _maskedHips = maskedBones[maskedRootIndex];
            _maskedHipsBind = (maskedFrame * maskedBind[maskedRootIndex].inverse).GetColumn(3);
            _rootToClone = visualLocal.inverse;
            float soldierHips = 0f;
            for (int k = 0, h = 0; k < count; k++)
            {
                if (_ancestor[k] >= 0) continue;
                Transform bone = bones[order[k]];
                _hipsSlots[h] = k;
                _hipsBind[h] = bind[bone].GetColumn(3);
                _hipsParentInverse[h] = InVisual(bone.parent, visualRoot, bind).inverse;
                if (h == 0) soldierHips = visualLocal.MultiplyPoint3x4(_hipsBind[h]).y;
                h++;
            }
            _hipsScale = soldierHips > .05f && _maskedHipsBind.y > .05f ? soldierHips / _maskedHipsBind.y : 1f;
        }

        // rendererLOD0-2 and the badges/stickers on the body bones; never the mask objects, their eye glow or particles.
        private void HideMaskedBody(MaskedPlayerEnemy masked, Transform maskedRootBone)
        {
            var hidden = new List<Renderer>();
            foreach (SkinnedMeshRenderer lod in new[] { masked.rendererLOD0, masked.rendererLOD1, masked.rendererLOD2 })
                if (lod != null && !hidden.Contains(lod)) hidden.Add(lod);
            foreach (Renderer renderer in maskedRootBone.GetComponentsInChildren<Renderer>(true))
            {
                if (!(renderer is MeshRenderer || renderer is SkinnedMeshRenderer) || hidden.Contains(renderer) || UnderMask(masked, renderer.transform)) continue;
                hidden.Add(renderer);
            }
            _hidden = hidden.ToArray();
            _hiddenWas = new bool[_hidden.Length];
            for (int i = 0; i < _hidden.Length; i++)
            {
                _hiddenWas[i] = _hidden[i].forceRenderingOff;
                _hidden[i].forceRenderingOff = true;
            }
        }

        private static bool UnderMask(MaskedPlayerEnemy masked, Transform t)
        {
            if (masked.maskTypes != null)
                foreach (GameObject mask in masked.maskTypes)
                    if (mask != null && t.IsChildOf(mask.transform)) return true;
            return false;
        }

        // The mask objects stay the Masked's (children of its head). Face-anchored: the vanilla mask world pose at bind,
        // moved by (soldier face point - Masked face point), then carried by the soldier head; rotation and size stay
        // vanilla (the Masked head turns with the same delta). Without readable meshes: re-parented, i.e. the vanilla
        // local offset and scale at the soldier head's world scale.
        private void BuildMasks(MaskedPlayerEnemy masked, Transform maskedHead, Matrix4x4 maskedHeadBind, Mesh maskedMesh,
            Matrix4x4 maskedFrame, int maskedHeadIndex, Transform cloneHead, Matrix4x4 soldierHeadBind, Source headSource, int headSlot,
            Transform soldierRoot)
        {
            _cloneHead = cloneHead;
            var candidates = new List<Transform>();
            if (masked.maskTypes != null)
                foreach (GameObject mask in masked.maskTypes)
                    if (mask != null) candidates.Add(mask.transform);
            if (masked.maskFloodParticle != null) candidates.Add(masked.maskFloodParticle.transform);
            if (masked.maskEyesGlow != null)
                foreach (MeshRenderer glow in masked.maskEyesGlow)
                    if (glow != null) candidates.Add(glow.transform);
            if (masked.maskEyesGlowLight != null) candidates.Add(masked.maskEyesGlowLight.transform);
            // Only objects under the head, and only the outermost of them: an eye glow rides its own mask.
            var driven = new List<Transform>();
            foreach (Transform candidate in candidates)
            {
                if (candidate == maskedHead || !candidate.IsChildOf(maskedHead) || driven.Contains(candidate)) continue;
                bool nested = false;
                foreach (Transform other in candidates)
                    if (other != candidate && other != maskedHead && other.IsChildOf(maskedHead) && candidate.IsChildOf(other)) { nested = true; break; }
                if (!nested) driven.Add(candidate);
            }

            Matrix4x4 soldierMeshToRoot = soldierRoot.worldToLocalMatrix * headSource.Renderer.transform.localToWorldMatrix;
            bool anchored = TryFacePoint(maskedMesh, maskedHeadIndex, maskedFrame, out Vector3 maskedFace)
                & TryFacePoint(headSource.Renderer.sharedMesh, headSlot, soldierMeshToRoot, out Vector3 soldierFace);
            Vector3 faceShift = soldierFace - maskedFace;
            float ratio = Scale(soldierHeadBind) / Mathf.Max(1e-6f, Scale(maskedHeadBind));
            MaskRule = anchored
                ? $"face-anchored on his head (shift {faceShift.x:0.000},{faceShift.y:0.000},{faceShift.z:0.000} m)"
                : $"re-parented on his head (scale x{ratio:0.000})";

            _masks = driven.ToArray();
            _maskPoint = new Vector3[_masks.Length];
            _maskPosition = new Vector3[_masks.Length];
            _maskRotation = new Quaternion[_masks.Length];
            _maskScale = new Vector3[_masks.Length];
            Matrix4x4 soldierHeadInverse = soldierHeadBind.inverse;
            for (int m = 0; m < _masks.Length; m++)
            {
                Transform mask = _masks[m];
                _maskPosition[m] = mask.localPosition;
                _maskRotation[m] = mask.localRotation;
                _maskScale[m] = mask.localScale;
                Vector3 inHead = maskedHead.InverseTransformPoint(mask.position);
                if (anchored)
                    _maskPoint[m] = soldierHeadInverse.MultiplyPoint3x4(maskedHeadBind.MultiplyPoint3x4(inHead) + faceShift);
                else
                {
                    _maskPoint[m] = inHead;
                    mask.localScale = _maskScale[m] * ratio;
                }
            }
        }

        // The mean of the vertices skinned mostly to the head within FaceSlabMetres of the most forward (+Z) one, in the
        // character's root space at bind.
        private static bool TryFacePoint(Mesh mesh, int headIndex, Matrix4x4 meshToRoot, out Vector3 face)
        {
            face = Vector3.zero;
            if (mesh == null || !mesh.isReadable || headIndex < 0) return false;
            NativeArray<byte> perVertex = mesh.GetBonesPerVertex();
            NativeArray<BoneWeight1> weights = mesh.GetAllBoneWeights();
            mesh.GetVertices(Vertices);
            try
            {
                if (perVertex.Length != Vertices.Count || weights.Length == 0) return false;
                float front = float.MinValue;
                for (int v = 0, w = 0; v < Vertices.Count; w += perVertex[v], v++)
                    if (HeadWeight(perVertex[v], weights, w, headIndex) > HeadWeightFloor)
                        front = Mathf.Max(front, meshToRoot.MultiplyPoint3x4(Vertices[v]).z);
                if (front == float.MinValue) return false;
                int count = 0;
                Vector3 sum = Vector3.zero;
                for (int v = 0, w = 0; v < Vertices.Count; w += perVertex[v], v++)
                {
                    if (HeadWeight(perVertex[v], weights, w, headIndex) <= HeadWeightFloor) continue;
                    Vector3 point = meshToRoot.MultiplyPoint3x4(Vertices[v]);
                    if (point.z < front - FaceSlabMetres) continue;
                    sum += point;
                    count++;
                }
                face = sum / count;
                return true;
            }
            finally
            {
                Vertices.Clear();
            }
        }

        private static float HeadWeight(int influences, NativeArray<BoneWeight1> weights, int first, int headIndex)
        {
            float head = 0f;
            for (int b = 0; b < influences; b++)
                if (weights[first + b].boneIndex == headIndex) head += weights[first + b].weight;
            return head;
        }

        private static Quaternion Rotation(Matrix4x4 m) => Quaternion.LookRotation(m.GetColumn(2), m.GetColumn(1));

        private static float Scale(Matrix4x4 m) => ((Vector3)m.GetColumn(0)).magnitude;

        private static void Decompose(Matrix4x4 m, out Vector3 position, out Quaternion rotation, out Vector3 scale)
        {
            position = m.GetColumn(3);
            rotation = Rotation(m);
            scale = new Vector3(((Vector3)m.GetColumn(0)).magnitude, ((Vector3)m.GetColumn(1)).magnitude, ((Vector3)m.GetColumn(2)).magnitude);
        }
    }
}
