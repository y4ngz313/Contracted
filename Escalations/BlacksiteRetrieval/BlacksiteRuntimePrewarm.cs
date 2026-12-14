using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// #1498 B7: the squad's first-use costs, paid ahead of the frames that used to pay them.
    ///
    /// Playtest 6 measured four Blacksite frames of 32-41 ms on the session's first raid - the first
    /// stow (L3406, 40.79 ms), the first release (L3524, 32.50 ms, DeployCue 12.16 ms), the first
    /// released member's Update (L3527, 39.31 ms) and the touchdown (L3516, 35.90 ms with no timed
    /// child over 0.5 ms) - and none of the four on the second raid of the same session (L4411-L4451).
    /// A cost that the second raid does not pay is a first use: the Mono JIT compiling each method
    /// the first time it is called, the soldier controller's clip-event injection, and the voice
    /// clips' first decode. This pays all three on frames with contract-runtime headroom, on every
    /// peer (clients run the same spawn, presentation and voice code), as soon as the escalation
    /// snapshot names Blacksite - the gate BlacksiteAudioPolicy.PrepareRuntimeAudio already uses.
    ///
    /// #1788 R5: every stage runs as units of the Prewarm owner in <see cref="BlacksitePreparationLane"/>,
    /// so no frame runs a prewarm unit and an audio preparation unit together, a frame's first unit
    /// waits for headroom, and later units run only while their measured cost fits the lane's slice:
    /// 0. the ship prefab's shader variants (#1702 S8), once per loaded prefab, before any peer renders
    ///    the ship: Collect units (a bounded batch of renderers each), then Warm units (one variant each);
    /// 1. the soldier controller's animation events (BlacksiteSoldierAI.PrepareControllerAnimationEvents);
    /// 2. the voice clips' audio data, then the vanilla ship clips' (arrival, departure, door, locker), one unloaded clip per unit, every round; the hull's own landing and thruster clips load once at plugin start (<see cref="LoadHullAudio"/>);
    /// 3. method compilation of this namespace's types, the spawn/release/update/touchdown owners
    ///    first, then every other type of the namespace in metadata order, compiling for one
    ///    <see cref="BlacksitePreparationLane.SliceMilliseconds"/> per unit. Compilation runs no code
    ///    (MethodHandle.GetFunctionPointer only compiles) and is once per process.
    ///
    /// Peer-local and free of replicated state: nothing here is read by gameplay, so a late joiner,
    /// a client and a host that skipped it behave exactly as before, only slower on first use. The one
    /// exception is read-only: the spawned ship asks <see cref="ShipMaterialsReady"/> and drives
    /// stage 0 itself through <see cref="AdvanceShipMaterialsForSpawn"/> until it is.
    /// </summary>
    internal static class BlacksiteRuntimePrewarm
    {
        private const string PrewarmNamespace = "Y4NGZCompany.Escalations.BlacksiteRetrieval";
        private const int TypeDefTable = 0x02000000;
        private const int MaxTypeRows = 0x00FFFFFF;
        private const BindingFlags DeclaredMethods = BindingFlags.Instance | BindingFlags.Static
            | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly long CompileSliceTicks = (long)(BlacksitePreparationLane.SliceMilliseconds * Stopwatch.Frequency / 1000.0);
        private const string ErrorShaderName = "Hidden/InternalErrorShader";

        private static readonly PrewarmWork AllStages = new PrewarmWork(shipOnly: false);
        private static readonly PrewarmWork ShipStage = new PrewarmWork(shipOnly: true);

        // Stage 0, once per loaded ship prefab: the staging keys on the prefab's identity, and these
        // are the Unity objects of the staging in progress (none outside Collect and Warm).
        private static readonly BlacksiteShipMaterialStaging ShipStaging = new BlacksiteShipMaterialStaging();
        private static GameObject _shipPrefab;
        private static Renderer[] _shipRenderers;
        private static HashSet<Material> _shipMaterials;
        private static ShaderVariantCollection _shipVariants;
        private static List<string> _shipUnusable;
        private static int _shipFailures;

        // Stage 1, once per controller (the injection is session lifetime).
        private static bool _controllerPrepared;

        // Stage 2, every round: the voice clips are the asset loader's and may be reloaded.
        private static BlacksiteVoiceEvent[] _voiceEvents;
        private static int _voiceEvent, _voiceClip;
        private static bool _voiceComplete;
        private static int _voiceLoaded;
        // The ship's vanilla audio clips (the controller's list), loaded after the voice clips in the same stage.
        private static List<AudioClip> _shipClips;
        private static int _shipClip;

        // Stage 3, once per process.
        private static bool _compileComplete;
        private static Queue<Type> _priorityTypes;
        private static HashSet<Type> _queuedTypes;
        private static int _nextTypeRow = 1;
        private static bool _typeRowsExhausted;
        private static MethodBase[] _methods = Array.Empty<MethodBase>();
        private static int _methodIndex;
        private static int _compiled, _compileFailures, _types, _frames;
        private static double _compileMilliseconds, _maxSliceMilliseconds;
        private static string _firstFailure;

        /// <summary>#1788 R5: true when the loaded ship prefab's shader variants are warmed, or there is no ship prefab to warm.</summary>
        internal static bool ShipMaterialsReady
        {
            get
            {
                GameObject prefab = ContractAssetLoader.BlacksiteShipPrefab;
                return prefab == null || ShipStaging.IsDone(prefab);
            }
        }

        /// <summary>#1788 R5: the spawned ship's call once per Update while not <see cref="ShipMaterialsReady"/>: claims the lane so each frame advances the ship's shader staging by at least one unit, never deferred and charged to the budget - it forces one itself unless this frame's runtime pass already ran ship units (then it adds only what fits the slice) or audio preparation already ran in this frame (then it runs from the next frame).</summary>
        internal static void AdvanceShipMaterialsForSpawn()
        {
            BlacksitePreparationLane.Shared.Advance(BlacksitePreparationOwner.Prewarm, ShipStage, Time.frameCount, claim: true);
        }

        /// <summary>
        /// Round reset: the voice stage runs again against the next round's clips, an incomplete ship
        /// staging starts over from its first unit (a warmed prefab stays warmed), and the lane's
        /// deferral and turns start over.
        /// </summary>
        internal static void ResetRunState()
        {
            _voiceEvent = _voiceClip = _voiceLoaded = _shipClip = 0;
            _shipClips = null;
            _voiceComplete = false;
            if (ShipStaging.ResetRound())
                DiscardShipMaterials();
            BlacksitePreparationLane.Shared.ResetRound();
        }

        internal static void Advance(bool blacksiteScheduled)
        {
            if (blacksiteScheduled)
                BlacksitePreparationLane.Shared.Advance(BlacksitePreparationOwner.Prewarm, AllStages, Time.frameCount);
        }

        /// <summary>The prewarm's units as the lane drives them; the ship-only queue is the spawned ship's.</summary>
        private sealed class PrewarmWork : IBlacksitePreparationWork
        {
            private readonly bool _shipOnly;
            private BlacksitePreparationUnit _next = BlacksitePreparationUnit.None;

            internal PrewarmWork(bool shipOnly)
            {
                _shipOnly = shipOnly;
            }

            public BlacksitePreparationUnit NextUnit() => _next = NextPrewarmUnit(_shipOnly);

            public double RunNextUnit() => RunPrewarmUnit(_next);
        }

        private static BlacksitePreparationUnit NextPrewarmUnit(bool shipOnly)
        {
            GameObject prefab = ContractAssetLoader.BlacksiteShipPrefab;
            if (prefab == null)
                prefab = null; // a destroyed prefab is no prefab: nothing to warm
            if (ShipStaging.Track(prefab))
            {
                // A different prefab (or the first one): the partial staging of the last one is dropped.
                DiscardShipMaterials();
                _shipPrefab = prefab;
            }
            if (ShipStaging.Stage == BlacksiteShipMaterialStage.Collect)
                return BlacksitePreparationUnit.ShipCollect;
            if (ShipStaging.Stage == BlacksiteShipMaterialStage.Warm)
                return BlacksitePreparationUnit.ShipWarm;
            if (shipOnly)
                return BlacksitePreparationUnit.None;
            if (!_controllerPrepared)
                return BlacksitePreparationUnit.Controller;
            if (!_voiceComplete)
                return BlacksitePreparationUnit.VoiceClip;
            return _compileComplete ? BlacksitePreparationUnit.None : BlacksitePreparationUnit.Compile;
        }

        private static double RunPrewarmUnit(BlacksitePreparationUnit unit)
        {
            long start = Stopwatch.GetTimestamp();
            switch (unit)
            {
                case BlacksitePreparationUnit.ShipCollect:
                case BlacksitePreparationUnit.ShipWarm:
                    RunShipUnit(unit == BlacksitePreparationUnit.ShipCollect, start);
                    break;
                case BlacksitePreparationUnit.Controller:
                    using (new MoonContractTimingScope("Blacksite.Prewarm.Controller"))
                        PrepareController();
                    break;
                case BlacksitePreparationUnit.VoiceClip:
                    using (new MoonContractTimingScope("Blacksite.Prewarm.Voice"))
                        PrepareNextVoiceClip();
                    break;
                case BlacksitePreparationUnit.Compile:
                    RunCompileUnit(start);
                    break;
            }
            return ContractRuntimeFrameBudget.ElapsedMilliseconds(start);
        }

        // ---- Stage 0 ----------------------------------------------------------------------------

        /// <summary>
        /// #1702 S8: the ship's shader variants, warmed before any peer renders the ship. This stage is
        /// first, so it starts on the first lane frame after the escalation snapshot names Blacksite,
        /// ahead of the host's landing steps 4-6 that end in the spawn; a client instantiates the same
        /// registered prefab only when that spawn arrives, and a ship spawned before the staging is
        /// done finishes it itself (AdvanceShipMaterialsForSpawn). One ShaderVariantCollection of the
        /// prefab's distinct (shader, keyword set) pairs; never Shader.WarmupAllShaders.
        ///
        /// #1788 R5: the 27.51 ms single frame (18 variants of 90 materials in one WarmUp, 26.38 ms)
        /// is now Collect units of <see cref="BlacksiteShipMaterialStaging.MaterialsPerCollectUnit"/>
        /// materials and Warm units of <see cref="BlacksiteShipMaterialStaging.VariantsPerWarmUnit"/>
        /// variant through WarmUpProgressively, each its own timed unit. A material whose shader is
        /// missing or unsupported draws Unity's error shader and is named in one warning when the
        /// collection ends: the signal that a ship bundle reintroduced one.
        /// </summary>
        private static void RunShipUnit(bool collect, long start)
        {
            using (new MoonContractTimingScope(collect ? "Blacksite.Prewarm.ShipMaterials.Collect" : "Blacksite.Prewarm.ShipMaterials.Warm"))
            {
                try
                {
                    if (collect)
                        CollectShipMaterials();
                    else
                        ShipStaging.Warmed(_shipVariants.WarmUpProgressively(BlacksiteShipMaterialStaging.VariantsPerWarmUnit));
                }
                catch (Exception e)
                {
                    ContractsBootstrap.Log?.LogWarning($"[Blacksite] Ship material prewarm failed: {e.GetType().Name}: {e.Message}");
                    ShipStaging.Abandon();
                    DiscardShipMaterials();
                    return;
                }
            }
            ShipStaging.RecordUnit(Time.frameCount, ContractRuntimeFrameBudget.ElapsedMilliseconds(start));
            if (ShipStaging.Stage == BlacksiteShipMaterialStage.Done)
                FinishShipMaterials();
        }

        private static void CollectShipMaterials()
        {
            if (_shipRenderers == null)
            {
                _shipRenderers = _shipPrefab.GetComponentsInChildren<Renderer>(true);
                _shipMaterials = new HashSet<Material>();
                _shipVariants = new ShaderVariantCollection();
            }
            int cursor = ShipStaging.Cursor, end = cursor, visited = 0;
            while (end < _shipRenderers.Length && visited < BlacksiteShipMaterialStaging.MaterialsPerCollectUnit)
            {
                Renderer renderer = _shipRenderers[end++];
                if (renderer == null)
                    continue;
                Material[] materials = renderer.sharedMaterials;
                visited += materials.Length;
                for (int i = 0; i < materials.Length; i++)
                {
                    Material material = materials[i];
                    if (material == null || !_shipMaterials.Add(material))
                        continue;
                    Shader shader = material.shader;
                    string problem = shader == null ? "no shader" : shader.name == ErrorShaderName ? ErrorShaderName
                        : !shader.isSupported ? "unsupported " + shader.name : null;
                    if (problem != null)
                    {
                        (_shipUnusable ??= new List<string>()).Add(material.name + " (" + problem + ")");
                        continue;
                    }
                    try
                    {
                        _shipVariants.Add(new ShaderVariantCollection.ShaderVariant(
                            shader, UnityEngine.Rendering.PassType.ScriptableRenderPipeline, material.shaderKeywords));
                    }
                    catch (Exception)
                    {
                        _shipFailures++; // a pair the shader rejects is not warmed; the material still draws
                    }
                }
            }
            ShipStaging.Collected(end - cursor, _shipRenderers.Length, _shipVariants.variantCount);
            if (ShipStaging.Stage != BlacksiteShipMaterialStage.Collect && _shipUnusable != null)
                ContractsBootstrap.Log?.LogWarning(
                    $"[Blacksite] Ship material(s) without a usable shader draw Unity's error shader: {string.Join(", ", _shipUnusable)}.");
        }

        private static void FinishShipMaterials()
        {
            if (_shipVariants != null)
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Timing] Blacksite prewarm warmed {_shipVariants.variantCount} ship shader variant(s) of {_shipMaterials.Count} material(s) " +
                    $"in {ShipStaging.TotalMilliseconds:0.00}ms over {ShipStaging.Units} unit(s) across {ShipStaging.Frames} frame(s), " +
                    $"maxUnit={ShipStaging.MaxUnitMilliseconds:0.00}ms, failures={_shipFailures}.");
            DiscardShipMaterials();
        }

        /// <summary>Drops the staging's Unity objects: on completion, failure, a prefab change, or a round reset of an incomplete staging.</summary>
        private static void DiscardShipMaterials()
        {
            if (_shipVariants != null)
                UnityEngine.Object.Destroy(_shipVariants);
            _shipVariants = null;
            _shipRenderers = null;
            _shipMaterials = null;
            _shipUnusable = null;
            _shipFailures = 0;
        }

        // ---- Stage 1 ----------------------------------------------------------------------------

        private static void PrepareController()
        {
            _controllerPrepared = true;
            // No prefab means no stow either (TryStart refuses a missing soldier prefab); a body
            // that does spawn still injects through its own EnsureRuntimeComponents, as before.
            GameObject prefab = ContractAssetLoader.BlacksiteSoldierPrefab;
            if (prefab == null)
                return;
            // The animator the rig binds (ContractAssetLoader writes rig.Animator here), so the
            // controller is exactly the one every stowed body's EnsureRuntimeComponents reads.
            var ai = prefab.GetComponent<BlacksiteSoldierAI>();
            Animator animator = ai != null ? ai.creatureAnimator : null;
            if (animator != null && animator.runtimeAnimatorController != null)
                BlacksiteSoldierAI.PrepareControllerAnimationEvents(animator.runtimeAnimatorController);
        }

        // ---- Stage 2 ----------------------------------------------------------------------------

        private static void PrepareNextVoiceClip()
        {
            if (_voiceEvents == null)
                _voiceEvents = (BlacksiteVoiceEvent[])Enum.GetValues(typeof(BlacksiteVoiceEvent));
            while (_voiceEvent < _voiceEvents.Length)
            {
                AudioClip[] clips = ContractAssetLoader.GetBlacksiteVoiceClips(_voiceEvents[_voiceEvent]);
                while (clips != null && _voiceClip < clips.Length)
                {
                    AudioClip clip = clips[_voiceClip++];
                    if (clip == null || clip.loadState != AudioDataLoadState.Unloaded)
                        continue;
                    // One decode per unit: a clip's decode is indivisible.
                    LoadClipData(clip, "voice");
                    _voiceLoaded++;
                    return;
                }
                _voiceEvent++;
                _voiceClip = 0;
            }
            if (_shipClips == null)
            {
                _shipClips = new List<AudioClip>();
                using (new MoonContractTimingScope("Blacksite.Prewarm.Voice.ShipClips"))
                    BlacksiteShipController.CollectVanillaAudioClips(_shipClips);
            }
            while (_shipClip < _shipClips.Count)
            {
                AudioClip clip = _shipClips[_shipClip++];
                if (clip == null || clip.loadState != AudioDataLoadState.Unloaded)
                    continue;
                LoadClipData(clip, "ship");
                _voiceLoaded++;
                return;
            }
            _voiceComplete = true;
        }

        /// <summary>
        /// The hull's landing and thruster clips, decoded once when the ship bundle loads at plugin
        /// start, where no frame is being played: their decode is the longest single unit of the
        /// stage and cannot be split.
        /// </summary>
        internal static void LoadHullAudio(GameObject hull)
        {
            if (hull == null)
                return;
            var clips = new List<AudioClip>();
            BlacksiteShipController.CollectHullAudioClips(hull, clips);
            foreach (AudioClip clip in clips)
                if (clip.loadState == AudioDataLoadState.Unloaded)
                    LoadClipData(clip, "startup");
        }

        /// <summary>One clip's decode. A decode over one unit slice names the clip and the stage that paid it.</summary>
        private static void LoadClipData(AudioClip clip, string stage)
        {
            long start = Stopwatch.GetTimestamp();
            clip.LoadAudioData();
            double milliseconds = ContractRuntimeFrameBudget.ElapsedMilliseconds(start);
            if (milliseconds > BlacksitePreparationLane.SliceMilliseconds)
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Timing] Blacksite audio clip '{clip.name}' decoded in {milliseconds:0.00}ms during {stage} " +
                    $"({clip.length:0.0}s, {clip.frequency}Hz, {clip.channels}ch, {clip.loadType}).");
        }

        // ---- Stage 3 ----------------------------------------------------------------------------

        private static void RunCompileUnit(long start)
        {
            using (new MoonContractTimingScope("Blacksite.Prewarm.Compile"))
                CompileSlice(start + CompileSliceTicks);
            double slice = ContractRuntimeFrameBudget.ElapsedMilliseconds(start);
            _frames++;
            _compileMilliseconds += slice;
            if (slice > _maxSliceMilliseconds)
                _maxSliceMilliseconds = slice;
            if (_compileComplete)
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Timing] Blacksite prewarm compiled {_compiled} method(s) of {_types} type(s) over {_frames} frame(s), " +
                    $"mainThreadCpu={_compileMilliseconds:0.00}ms, maxSlice={_maxSliceMilliseconds:0.00}ms, failures={_compileFailures}" +
                    (_firstFailure == null ? "." : $" (first: {_firstFailure})."));
        }

        private static void CompileSlice(long deadline)
        {
            do
            {
                if (_methodIndex < _methods.Length)
                {
                    Compile(_methods[_methodIndex++]);
                    continue;
                }
                Type next = NextType();
                if (next == null)
                {
                    _compileComplete = true;
                    _methods = Array.Empty<MethodBase>();
                    _priorityTypes = null;
                    _queuedTypes = null;
                    return;
                }
                _methods = MethodsOf(next);
                _methodIndex = 0;
                _types++;
            }
            while (Stopwatch.GetTimestamp() < deadline);
        }

        private static void Compile(MethodBase method)
        {
            try
            {
                method.MethodHandle.GetFunctionPointer();
                _compiled++;
            }
            catch (Exception e)
            {
                _compileFailures++;
                if (_firstFailure == null)
                    _firstFailure = method.DeclaringType?.Name + "." + method.Name + ": " + e.GetType().Name;
            }
        }

        private static MethodBase[] MethodsOf(Type type)
        {
            try
            {
                MethodInfo[] methods = type.GetMethods(DeclaredMethods);
                ConstructorInfo[] constructors = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                var compilable = new List<MethodBase>(methods.Length + constructors.Length);
                for (int i = 0; i < methods.Length; i++)
                    if (Compilable(methods[i])) compilable.Add(methods[i]);
                for (int i = 0; i < constructors.Length; i++)
                    if (Compilable(constructors[i])) compilable.Add(constructors[i]);
                return compilable.ToArray();
            }
            catch (Exception e)
            {
                _compileFailures++;
                if (_firstFailure == null)
                    _firstFailure = type.Name + ": " + e.GetType().Name;
                return Array.Empty<MethodBase>();
            }
        }

        private static bool Compilable(MethodBase method)
        {
            if (method.IsAbstract || method.ContainsGenericParameters)
                return false;
            if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                return false;
            MethodImplAttributes impl = method.MethodImplementationFlags;
            return (impl & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) == 0;
        }

        /// <summary>
        /// The owners of the four measured first-use frames first (with their nested types: the
        /// brain, the navigator, the planner), then the namespace's other types one metadata row
        /// at a time, so no slice pays for the whole assembly's type list at once.
        /// </summary>
        private static Type NextType()
        {
            if (_priorityTypes == null)
            {
                _priorityTypes = new Queue<Type>();
                _queuedTypes = new HashSet<Type>();
                Enqueue(typeof(BlacksiteSoldierAI));
                Enqueue(typeof(BlacksiteShipController));
                Enqueue(typeof(BlacksiteRetrievalMissionController));
                Enqueue(typeof(BlacksiteObjectiveManifestController));
                Enqueue(typeof(BlacksiteSquadDirector));
                Enqueue(typeof(BlacksiteSquadVoiceDirector));
                Enqueue(typeof(BlacksiteInteractionCoordinator));
                Enqueue(typeof(BlacksiteCombatController));
            }
            if (_priorityTypes.Count > 0)
                return _priorityTypes.Dequeue();

            Module module = typeof(BlacksiteRuntimePrewarm).Module;
            while (!_typeRowsExhausted && _nextTypeRow <= MaxTypeRows)
            {
                Type type;
                try
                {
                    type = module.ResolveType(TypeDefTable | _nextTypeRow++);
                }
                catch (ArgumentOutOfRangeException)
                {
                    _typeRowsExhausted = true;
                    break;
                }
                catch (Exception)
                {
                    continue; // a type that does not load is not prewarmed; it is not this namespace's concern
                }
                if (type == null || !string.Equals(type.Namespace, PrewarmNamespace, StringComparison.Ordinal)
                    || type.IsInterface || type.IsEnum || type.ContainsGenericParameters || !_queuedTypes.Add(type))
                    continue;
                return type;
            }
            return null;
        }

        private static void Enqueue(Type type)
        {
            if (type == null || type.IsInterface || type.IsEnum || type.ContainsGenericParameters || !_queuedTypes.Add(type))
                return;
            _priorityTypes.Enqueue(type);
            foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                Enqueue(nested);
        }
    }
}
