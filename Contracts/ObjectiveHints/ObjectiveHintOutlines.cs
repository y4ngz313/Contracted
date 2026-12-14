using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.ShipSystems.Rendering.Outlines;

namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    /// <summary>
    /// The gameplay-camera-only driver of Contracted's objective outlines. While any outline is up, a
    /// hidden child of the local gameplay camera (<see cref="HostName"/>) carries a registry-only Core
    /// <see cref="OutlineEffect"/> (<see cref="OutlineEffect.AttachRegistryHost"/>) that draws every
    /// objective outline as Core's stepped halo on <see cref="ObjectiveOutlineOwners.HintChannel"/>, Blue.
    /// The effect holds the camera's custom-pass lease (<see cref="LeaseName"/>) and keeps its pass off
    /// while no outline has an opacity above 0. The host is built once a request outlined something and
    /// destroyed with the last outline.
    ///
    /// <para>Each <see cref="ObjectiveOutlineOwner"/> keeps its own requests, one per target. A target's
    /// renderers share one envelope from <see cref="OutlineHaloStyle"/>: the vanilla scan-node pop-in from
    /// when it shows, a hold until its request ends, then the vanilla fade, after which it comes down. The
    /// host hears of an opacity only when it changed, so a hold costs nothing. A new request on a fading
    /// target resumes without a jump, and a refresh of a live one only moves its hold. No blink.
    /// <see cref="Show"/> requests a whole set (the pity window) and lets the owner's other targets fade,
    /// <see cref="Request"/> requests one target (a first sighting, a scan reveal), <see cref="Release"/> and
    /// <see cref="ReleaseRelated"/> end requests now so they fade, <see cref="Tick"/> writes every envelope
    /// once a frame, and <see cref="Clear"/> removes an owner's outlines at once (round reset, camera
    /// change, disable). A request on another camera is a camera change: everything comes down at once
    /// first. A host destroyed with its camera reads as showing nothing at once, and the next call drops
    /// its bookkeeping without touching it.</para>
    ///
    /// <para>One map holds every outlined renderer and its one target. The pity window wins a renderer: it
    /// takes a first-sight or scan-reveal renderer over at that target's last opacity, so its envelope starts
    /// where the other one was (<see cref="ObjectiveOutlineOwners.TakesOver"/>). Every other request skips a
    /// renderer already outlined, so an outline already showing is never cut short.</para>
    ///
    /// <para>Renderers are taken whether or not they are enabled, the way the squad-ping path of
    /// the CCTV bridge does, so a renderer CullFactory has switched off stays outlined. The filters
    /// are the bridge's own, minus its string-built helper test: particle, line and trail renderers,
    /// shadows-only renderers, layers the gameplay camera does not draw (map dots, radar and scan
    /// geometry), scan nodes, anything under a player or a different grabbable, and LOD levels past
    /// the first.</para>
    /// </summary>
    internal static class ObjectiveHintOutlines
    {
        private const string HostName = "Y4NGZ_ObjectiveHintOutlineHost";
        private const string LeaseName = "contracted-objective-hint";

        private sealed class TargetEntry
        {
            internal readonly List<Renderer> Renderers = new List<Renderer>(4);
            internal ObjectiveOutlineOwner Owner;
            internal Component Target;
            internal float ShownAt;
            internal float HoldUntil;
            /// <summary>The opacity last given to the host; -1 until the first, so that one always goes.</summary>
            internal float Opacity;
        }

        /// <summary>Each owner's targets, indexed by <see cref="ObjectiveOutlineOwner"/>.</summary>
        private static readonly List<TargetEntry>[] Owners = CreateOwnerLists();
        /// <summary>Every outlined renderer and the one target whose list holds it.</summary>
        private static readonly Dictionary<Renderer, TargetEntry> Outlined = new Dictionary<Renderer, TargetEntry>();
        private static readonly List<TargetEntry> FreeEntries = new List<TargetEntry>();
        private static readonly List<Renderer> RendererBuffer = new List<Renderer>();
        private static readonly List<LODGroup> LodGroupBuffer = new List<LODGroup>();
        private static readonly HashSet<Renderer> LodManaged = new HashSet<Renderer>();
        private static readonly HashSet<Renderer> LodPrimary = new HashSet<Renderer>();

        /// <summary>The host's effect; Unity's == null once the host is destroyed.</summary>
        private static OutlineEffect _effect;
        /// <summary>
        /// The camera the host is on: set with the host, cleared at its teardown or, when it died with its
        /// camera, by the next call. Readers pair it with <see cref="HostAlive"/>.
        /// </summary>
        private static Camera _camera;
        private static bool _shaderFailureLogged;
        private static Y4NGZPityHaloAlphaPass _pityAlphaPass;

        private static readonly int HaloAlphasId = Shader.PropertyToID("_Y4NGZHaloAlphas");
        private static FieldInfo _customPassVolumeField;
        private static FieldInfo _haloMaterialField;
        private static bool _effectFieldsResolved;

        private static List<TargetEntry>[] CreateOwnerLists()
        {
            var lists = new List<TargetEntry>[ObjectiveOutlineOwners.Count];
            for (int i = 0; i < lists.Length; i++)
                lists[i] = new List<TargetEntry>();
            return lists;
        }

        /// <summary>
        /// Requests every eligible renderer under <paramref name="targets"/> for
        /// <paramref name="owner"/> on <paramref name="gameplayCamera"/> until
        /// <paramref name="holdUntil"/>; the owner's targets not named here end their hold now and
        /// fade. False when nothing could be outlined (no camera, the shaders are unavailable, no
        /// eligible renderer); the card word still pulses then. A missing shader is logged once per
        /// session.
        /// </summary>
        internal static bool Show(ObjectiveOutlineOwner owner, Camera gameplayCamera, List<Component> targets, float now, float holdUntil)
        {
            DropDeadHost();
            List<TargetEntry> entries = Owners[(int)owner];
            for (int i = 0; i < entries.Count; i++)
            {
                TargetEntry entry = entries[i];
                if (!ContainsTarget(targets, entry.Target))
                    EndHold(entry, now);
            }

            if (gameplayCamera == null || targets == null || targets.Count == 0 || !ShadersResolved())
                return false;

            PrepareCamera(gameplayCamera);
            int cullingMask = gameplayCamera.cullingMask;
            bool shown = false;
            for (int i = 0; i < targets.Count; i++)
            {
                Component target = targets[i];
                if (target != null && RequestTarget(owner, target, cullingMask, now, holdUntil))
                    shown = true;
            }

            if (shown)
                EnsureHost(gameplayCamera);
            return shown;
        }

        /// <summary>
        /// Requests every eligible renderer under <paramref name="target"/> for
        /// <paramref name="owner"/> on <paramref name="gameplayCamera"/> until
        /// <paramref name="holdUntil"/>. True when the target is outlined for this owner.
        /// </summary>
        internal static bool Request(ObjectiveOutlineOwner owner, Camera gameplayCamera, Component target, float now, float holdUntil)
        {
            DropDeadHost();
            if (gameplayCamera == null || target == null || !ShadersResolved())
                return false;

            PrepareCamera(gameplayCamera);
            if (!RequestTarget(owner, target, gameplayCamera.cullingMask, now, holdUntil))
                return false;

            EnsureHost(gameplayCamera);
            return true;
        }

        /// <summary>Ends every request of <paramref name="owner"/> now: its outlines fade out.</summary>
        internal static void Release(ObjectiveOutlineOwner owner, float now)
        {
            DropDeadHost();
            List<TargetEntry> entries = Owners[(int)owner];
            for (int i = 0; i < entries.Count; i++)
                EndHold(entries[i], now);
        }

        /// <summary>
        /// Ends now, so they fade, the requests of <paramref name="owner"/> whose target is, contains or
        /// sits under one of <paramref name="targets"/>.
        /// </summary>
        internal static void ReleaseRelated(ObjectiveOutlineOwner owner, List<Component> targets, float now)
        {
            DropDeadHost();
            List<TargetEntry> entries = Owners[(int)owner];
            if (targets == null || targets.Count == 0 || entries.Count == 0)
                return;

            for (int i = 0; i < entries.Count; i++)
            {
                TargetEntry entry = entries[i];
                Component live = entry.Target;
                if (live == null)
                    continue;

                for (int t = 0; t < targets.Count; t++)
                {
                    Component candidate = targets[t];
                    if (candidate == null || !(ReferenceEquals(candidate, live)
                        || candidate.transform.IsChildOf(live.transform)
                        || live.transform.IsChildOf(candidate.transform)))
                        continue;

                    EndHold(entry, now);
                    break;
                }
            }
        }

        /// <summary>
        /// Once a frame, before rendering: writes every target's opacity for <paramref name="now"/>,
        /// takes down targets whose fade has ended or whose renderers are gone, and, after every owner,
        /// destroys the host with the last outline. One reference check while nothing is outlined.
        /// </summary>
        internal static void Tick(float now)
        {
            if (_camera is null || DropDeadHost())
                return;

            for (int o = 0; o < Owners.Length; o++)
            {
                List<TargetEntry> entries = Owners[o];
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    TargetEntry entry = entries[i];
                    PruneDestroyed(entry);
                    if (entry.Renderers.Count == 0 || OutlineHaloStyle.FadeFinished(now, entry.HoldUntil))
                    {
                        RemoveEntryAt(entries, i);
                        continue;
                    }

                    Apply(entry, now);
                }
            }

            DestroyHostIfIdle();
            EnsurePityHaloPass();
        }

        /// <summary>Whether <paramref name="owner"/> has anything up, live or fading; false once the host is gone.</summary>
        internal static bool IsShowing(ObjectiveOutlineOwner owner)
        {
            return Owners[(int)owner].Count > 0 && HostAlive();
        }

        /// <summary>Whether the outlines are on <paramref name="camera"/>; false while nothing is outlined or once the host is gone.</summary>
        internal static bool IsOnCamera(Camera camera)
        {
            return HostAlive() && ReferenceEquals(_camera, camera);
        }

        /// <summary>The owner of the objective outline <paramref name="renderer"/> carries, live or fading; false when it
        /// carries none. One lookup.</summary>
        internal static bool TryGetOwner(Renderer renderer, out ObjectiveOutlineOwner owner)
        {
            owner = default;
            if (!HostAlive() || renderer is null || !Outlined.TryGetValue(renderer, out TargetEntry entry))
                return false;

            owner = entry.Owner;
            return true;
        }

        /// <summary>
        /// Once a frame for a one-shot owner: removes <paramref name="owner"/>'s outlines at once when it is
        /// switched off (<paramref name="enabled"/> false: the switch, or the local player gone), or when
        /// <paramref name="camera"/> is missing, disabled or not the one they are on. One count read while
        /// the owner has nothing up.
        /// </summary>
        internal static void ClearUnlessShowingOn(ObjectiveOutlineOwner owner, Camera camera, bool enabled)
        {
            if (!IsShowing(owner))
                return;
            if (!enabled || camera == null || !camera.enabled || !IsOnCamera(camera))
                Clear(owner);
        }

        /// <summary>Removes <paramref name="owner"/>'s outlines at once; the host goes with the last outline, or
        /// now when it has none.</summary>
        internal static void Clear(ObjectiveOutlineOwner owner)
        {
            DropDeadHost();
            List<TargetEntry> entries = Owners[(int)owner];
            for (int i = entries.Count - 1; i >= 0; i--)
                RemoveEntryAt(entries, i);
            DestroyHostIfIdle();
            EnsurePityHaloPass();
        }

        /// <summary>
        /// Whether the host this driver built is alive. Unity's == null: a host destroyed with its camera
        /// is not a C# null, and reads as gone at once.
        /// </summary>
        private static bool HostAlive()
        {
            return !(_camera is null) && _effect != null;
        }

        /// <summary>
        /// The first step of every mutating call. A host destroyed with its camera (a scene change, a
        /// replaced player) rather than by this driver leaves its bookkeeping behind, which goes here
        /// without a call into the dead host: every target back to the pool, the map cleared, the effect
        /// and the camera forgotten. True when it dropped one.
        /// </summary>
        private static bool DropDeadHost()
        {
            if (_camera is null || _effect != null)
                return false;

            for (int o = 0; o < Owners.Length; o++)
            {
                List<TargetEntry> entries = Owners[o];
                for (int i = 0; i < entries.Count; i++)
                    ReturnEntry(entries[i]);
                entries.Clear();
            }

            Outlined.Clear();
            _pityAlphaPass = null;
            _effect = null;
            _camera = null;
            return true;
        }

        /// <summary>A missing shader is logged once per session, whichever owner hits it first.</summary>
        private static bool ShadersResolved()
        {
            if (OutlineRuntimeAssets.HasShaders())
                return true;

            if (!_shaderFailureLogged)
            {
                _shaderFailureLogged = true;
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts.Hints] The outline shaders could not be resolved (Y4NGZCore's y4ngz-outlinehalo.bundle has neither); objective hints pulse the card word only and first sightings draw no outline.");
            }
            return false;
        }

        /// <summary>One host, one camera: a request on another camera first removes everything at once, fades cut;
        /// the last <see cref="Clear"/> takes the host down.</summary>
        private static void PrepareCamera(Camera camera)
        {
            if (_camera is null || ReferenceEquals(_camera, camera))
                return;

            for (int o = 0; o < Owners.Length; o++)
                Clear((ObjectiveOutlineOwner)o);
        }

        /// <summary>
        /// Builds the host on <paramref name="camera"/> once a request outlined something, and gives it
        /// every target at its last opacity; a live host already has them. A host torn down earlier this
        /// frame is never reused.
        /// </summary>
        private static void EnsureHost(Camera camera)
        {
            if (_effect != null)
                return;

            _effect = OutlineEffect.AttachRegistryHost(camera, HostName, LeaseName);
            _camera = camera;
            _pityAlphaPass = null;
            EnsurePityHaloPass();
            for (int o = 0; o < Owners.Length; o++)
            {
                List<TargetEntry> entries = Owners[o];
                for (int i = 0; i < entries.Count; i++)
                    Push(entries[i]);
            }
        }

        /// <summary>With no outline left in any owner, the host goes.</summary>
        private static void DestroyHostIfIdle()
        {
            for (int o = 0; o < Owners.Length; o++)
            {
                if (Owners[o].Count > 0)
                    return;
            }

            DestroyHost();
        }

        /// <summary>
        /// Forgotten first, so a request later this frame builds a new host; switched off next, so its
        /// lease and its volume end now; destroyed with everything it made at the end of the frame.
        /// </summary>
        private static void DestroyHost()
        {
            OutlineEffect effect = _effect;
            _pityAlphaPass = null;
            _effect = null;
            _camera = null;
            if (effect == null)
                return;

            GameObject host = effect.gameObject;
            host.SetActive(false);
            UnityEngine.Object.Destroy(host);
        }

        /// <summary>Requests one target for one owner; true when it is outlined for that owner afterwards.</summary>
        private static bool RequestTarget(ObjectiveOutlineOwner owner, Component target, int cullingMask, float now, float holdUntil)
        {
            List<TargetEntry> entries = Owners[(int)owner];
            int index = FindEntry(entries, target);
            if (index >= 0)
            {
                TargetEntry existing = entries[index];
                PruneDestroyed(existing);
                if (existing.Renderers.Count > 0)
                {
                    Refresh(existing, now, holdUntil);
                    return true;
                }

                RemoveEntryAt(entries, index);
            }

            TargetEntry entry = RentEntry();
            entry.Owner = owner;
            entry.Target = target;
            entry.Opacity = -1f;
            float adopted = OutlineTarget(entry, target, cullingMask);
            if (entry.Renderers.Count == 0)
            {
                ReturnEntry(entry);
                return false;
            }

            // Renderers taken over from another owner's target keep its level: the pop-in resumes there.
            entry.ShownAt = now - OutlineHaloStyle.InversePopIn(adopted);
            entry.HoldUntil = holdUntil;
            entries.Add(entry);
            Apply(entry, now);
            return true;
        }

        /// <summary>A new request on a target already up: a live hold only moves later; a fading target
        /// resumes the pop-in from its current level.</summary>
        private static void Refresh(TargetEntry entry, float now, float holdUntil)
        {
            if (now > entry.HoldUntil)
            {
                float current = OutlineHaloStyle.Opacity(now, entry.ShownAt, entry.HoldUntil);
                entry.ShownAt = now - OutlineHaloStyle.InversePopIn(current);
                entry.HoldUntil = holdUntil;
            }
            else if (holdUntil > entry.HoldUntil)
            {
                entry.HoldUntil = holdUntil;
            }

            Apply(entry, now);
        }

        private static void EndHold(TargetEntry entry, float now)
        {
            if (entry.HoldUntil > now)
                entry.HoldUntil = now;
            Apply(entry, now);
        }

        /// <summary>Writes <paramref name="entry"/>'s envelope for <paramref name="now"/>; pity requests pulse smoothly (#2226 D3).</summary>
        private static void Apply(TargetEntry entry, float now)
        {
            float envelope = OutlineHaloStyle.Opacity(now, entry.ShownAt, entry.HoldUntil);
            float opacity = entry.Owner == ObjectiveOutlineOwner.Pity
                ? envelope * ObjectivePityPulsePolicy.PulseWave(now - entry.ShownAt)
                : envelope;
            if (Mathf.Abs(opacity - entry.Opacity) < 0.004f && (opacity > 0f) == (entry.Opacity > 0f))
                return;

            entry.Opacity = opacity;
            Push(entry);
        }

        private static void EnsurePityHaloPass()
        {
            OutlineEffect effect = _effect;
            if (effect == null || _pityAlphaPass != null || Owners[(int)ObjectiveOutlineOwner.Pity].Count == 0)
                return;

            ResolveEffectFields();
            if (_customPassVolumeField == null || _haloMaterialField == null)
                return;

            var volume = _customPassVolumeField.GetValue(effect) as CustomPassVolume;
            if (volume == null || volume.customPasses == null || volume.customPasses.Count == 0)
                return;

            CustomPass added = volume.AddPassOfType(typeof(Y4NGZPityHaloAlphaPass));
            _pityAlphaPass = added as Y4NGZPityHaloAlphaPass;
            if (_pityAlphaPass == null)
                return;

            _pityAlphaPass.name = "Y4NGZ Objective Pity Halo Alpha";
            _pityAlphaPass.enabled = true;
            _pityAlphaPass.Effect = effect;
        }

        private static void ResolveEffectFields()
        {
            if (_effectFieldsResolved)
                return;

            _effectFieldsResolved = true;
            _customPassVolumeField = AccessTools.Field(typeof(OutlineEffect), "_customPassVolume");
            _haloMaterialField = AccessTools.Field(typeof(OutlineEffect), "_haloMaterial");
        }

        internal static bool HasLivePityOutlines => Owners[(int)ObjectiveOutlineOwner.Pity].Count > 0 && HostAlive();

        internal static Material TryGetHaloMaterial(OutlineEffect effect)
        {
            if (effect == null)
                return null;
            ResolveEffectFields();
            return _haloMaterialField != null ? _haloMaterialField.GetValue(effect) as Material : null;
        }

        public sealed class Y4NGZPityHaloAlphaPass : CustomPass
        {
            internal OutlineEffect Effect;

#if Y4NGZCOMPANY_CUSTOMPASS_PUBLIC
            public override void Execute(CustomPassContext ctx)
#else
            protected override void Execute(CustomPassContext ctx)
#endif
            {
                if (!HasLivePityOutlines || Effect == null)
                    return;

                Material halo = TryGetHaloMaterial(Effect);
                if (halo == null)
                    return;

                halo.SetVector(
                    HaloAlphasId,
                    new Vector4(
                        ObjectivePityPulsePolicy.PityNearAlpha,
                        ObjectivePityPulsePolicy.PityFarAlpha,
                        ObjectivePityPulsePolicy.PityHiddenAlphaFactor,
                        0f));
            }
        }

        /// <summary>Gives a live host each of <paramref name="entry"/>'s renderers at the entry's last opacity.</summary>
        private static void Push(TargetEntry entry)
        {
            OutlineEffect effect = _effect;
            if (effect == null)
                return;

            List<Renderer> renderers = entry.Renderers;
            for (int i = 0; i < renderers.Count; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer != null)
                    effect.SetTarget(renderer, ObjectiveOutlineOwners.HintChannel, entry.Opacity);
            }
        }

        /// <summary>Drops destroyed renderers from <paramref name="entry"/>'s list and from the map.</summary>
        private static void PruneDestroyed(TargetEntry entry)
        {
            List<Renderer> renderers = entry.Renderers;
            for (int i = renderers.Count - 1; i >= 0; i--)
            {
                Renderer renderer = renderers[i];
                if (renderer != null)
                    continue;

                renderers.RemoveAt(i);
                Outlined.Remove(renderer);
            }
        }

        private static int FindEntry(List<TargetEntry> entries, Component target)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (ReferenceEquals(entries[i].Target, target))
                    return i;
            }

            return -1;
        }

        private static bool ContainsTarget(List<Component> targets, Component target)
        {
            if (targets == null || target == null)
                return false;

            for (int i = 0; i < targets.Count; i++)
            {
                if (ReferenceEquals(targets[i], target))
                    return true;
            }

            return false;
        }

        /// <summary>Takes a target down: each of its renderers leaves the map, and the host when it is alive.</summary>
        private static void RemoveEntryAt(List<TargetEntry> entries, int index)
        {
            TargetEntry entry = entries[index];
            entries.RemoveAt(index);
            OutlineEffect effect = _effect;
            bool live = effect != null;
            List<Renderer> renderers = entry.Renderers;
            for (int i = 0; i < renderers.Count; i++)
            {
                Renderer renderer = renderers[i];
                Outlined.Remove(renderer);
                if (live)
                    effect.RemoveTarget(renderer);
            }

            ReturnEntry(entry);
        }

        private static TargetEntry RentEntry()
        {
            int last = FreeEntries.Count - 1;
            if (last < 0)
                return new TargetEntry();

            TargetEntry entry = FreeEntries[last];
            FreeEntries.RemoveAt(last);
            return entry;
        }

        private static void ReturnEntry(TargetEntry entry)
        {
            entry.Renderers.Clear();
            entry.Target = null;
            FreeEntries.Add(entry);
        }

        /// <summary>
        /// Outlines every eligible renderer under <paramref name="target"/> into <paramref name="entry"/>
        /// and the map. A renderer already in the map is skipped unless this owner takes it over
        /// (<see cref="ObjectiveOutlineOwners.TakesOver"/>). Returns the highest last opacity over the
        /// targets taken from, or 0.
        /// </summary>
        private static float OutlineTarget(TargetEntry entry, Component target, int cullingMask)
        {
            Transform root = target.transform;
            // The target's own item, if it is (or sits on) one: an LGU object's component need not be
            // the GrabbableObject itself, and its renderers must not read as a different item's.
            GrabbableObject targetItem = target.GetComponentInParent<GrabbableObject>();
            bool targetIsPlayer = target is PlayerControllerB;
            ObjectiveOutlineOwner owner = entry.Owner;
            float adopted = 0f;

            CollectPrimaryLodRenderers(root);
            root.GetComponentsInChildren(false, RendererBuffer);
            for (int i = 0; i < RendererBuffer.Count; i++)
            {
                Renderer renderer = RendererBuffer[i];
                if (!IsEligible(renderer, cullingMask, targetItem, targetIsPlayer))
                    continue;

                if (Outlined.TryGetValue(renderer, out TargetEntry holder))
                {
                    if (!ObjectiveOutlineOwners.TakesOver(owner, holder.Owner))
                        continue;

                    // Out of the other target's list first, so that target, emptied, comes down on the
                    // next tick without taking this renderer off the host.
                    holder.Renderers.Remove(renderer);
                    if (holder.Opacity > adopted)
                        adopted = holder.Opacity;
                }

                Outlined[renderer] = entry;
                entry.Renderers.Add(renderer);
            }

            RendererBuffer.Clear();
            LodManaged.Clear();
            LodPrimary.Clear();
            return adopted;
        }

        private static bool IsEligible(Renderer renderer, int cullingMask, GrabbableObject targetItem, bool targetIsPlayer)
        {
            if (renderer == null)
                return false;
            if (renderer is ParticleSystemRenderer || renderer is LineRenderer || renderer is TrailRenderer)
                return false;
            // A shadows-only renderer draws nothing a player sees but the mask still traces it.
            if (renderer.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly)
                return false;
            if ((cullingMask & (1 << renderer.gameObject.layer)) == 0)
                return false;
            if (LodManaged.Contains(renderer) && !LodPrimary.Contains(renderer))
                return false;
            if (renderer.GetComponentInParent<ScanNodeProperties>() != null)
                return false;
            if (!targetIsPlayer && renderer.GetComponentInParent<PlayerControllerB>() != null)
                return false;

            GrabbableObject item = renderer.GetComponentInParent<GrabbableObject>();
            return item == null || item == targetItem;
        }

        /// <summary>Every renderer an LOD group manages, and the ones in its first populated level.</summary>
        private static void CollectPrimaryLodRenderers(Transform root)
        {
            LodManaged.Clear();
            LodPrimary.Clear();
            root.GetComponentsInChildren(false, LodGroupBuffer);
            for (int g = 0; g < LodGroupBuffer.Count; g++)
            {
                LODGroup group = LodGroupBuffer[g];
                if (group == null || !group.enabled)
                    continue;

                LOD[] lods = group.GetLODs();
                bool primaryTaken = false;
                for (int l = 0; l < lods.Length; l++)
                {
                    Renderer[] lodRenderers = lods[l].renderers;
                    if (lodRenderers == null)
                        continue;

                    bool populated = false;
                    for (int r = 0; r < lodRenderers.Length; r++)
                    {
                        Renderer lodRenderer = lodRenderers[r];
                        if (lodRenderer == null)
                            continue;
                        LodManaged.Add(lodRenderer);
                        populated = true;
                        if (!primaryTaken)
                            LodPrimary.Add(lodRenderer);
                    }

                    primaryTaken |= populated;
                }
            }

            LodGroupBuffer.Clear();
        }
    }
}
