using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts.Payload
{
    /// <summary>
    /// Soft-dependency bridge that draws a Model Replacement API (MRAPI) suit body in the cart's third
    /// person. MRAPI keeps the local player in its first-person state while the cart orbits the gameplay
    /// camera behind the body: the replacement body sits on a layer that camera skips, the replacement
    /// hands on the arms layer it draws, a shadow-only clone casts the body's shadow, and the vanilla body
    /// renderers are switched off every Update. While the gameplay camera culls, the replacement body
    /// moves to MRAPI's visible layer with shadows on and the hands and shadow clone to MRAPI's invisible
    /// layer; the cull's end puts back every value it changed, so MRAPI's state outside that cull and
    /// every other camera are untouched.
    ///
    /// MRAPI's component lives on the player GameObject. <see cref="Refresh"/> runs each LateUpdate of the
    /// cart view and rescans the player only when the tracked component is gone or retired (MRAPI clears
    /// IsActive before destroying a replaced suit's component) or one of its roots changed; renderers are
    /// gathered only then. The members are public MRAPI fields resolved by name once, read through
    /// field-ref delegates so a bool read does not box. MRAPI absent: nothing; a member missing: one
    /// warning, then nothing.
    /// </summary>
    internal sealed class PayloadModelReplacementCompat
    {
        internal const string PluginGuid = "meow.ModelReplacementAPI";

        private const string BodyTypeName = "ModelReplacement.BodyReplacementBase";

        // MRAPI's ViewStateManager layers: the third-person body layer, the one for suits drawn without
        // post-processing, and the layer no camera draws.
        private const int VisibleLayer = 0;
        private const int NoPostVisibleLayer = 27;
        private const int InvisibleLayer = 31;

        private static bool s_resolveAttempted;
        private static bool s_available;
        private static Type s_bodyType;
        private static AccessTools.FieldRef<object, GameObject> s_model;
        private static AccessTools.FieldRef<object, GameObject> s_viewModel;
        private static AccessTools.FieldRef<object, GameObject> s_shadow;
        private static AccessTools.FieldRef<object, bool> s_isActive;
        private static AccessTools.FieldRef<object, bool> s_noPostProcessing;

        // Reused buffers: a rescan or a renderer gather allocates only when one of them grows.
        private readonly List<Component> _components = new List<Component>();
        private readonly List<Renderer> _scan = new List<Renderer>();
        private readonly HashSet<GameObject> _seen = new HashSet<GameObject>();

        private Component _replacement;
        private GameObject _model;
        private GameObject _viewModel;
        private GameObject _shadow;
        private int _bodyLayer;

        // One slot per GameObject (the body's first, then the hands' and the shadow clone's) and one per
        // body renderer. The saved values and changed flags belong to the one cull override that can be live.
        private GameObject[] _objects = Array.Empty<GameObject>();
        private int[] _savedLayers = Array.Empty<int>();
        private bool[] _layerChanged = Array.Empty<bool>();
        private int _objectCount;
        private int _bodyObjectCount;
        private Renderer[] _bodyRenderers = Array.Empty<Renderer>();
        private ShadowCastingMode[] _savedShadows = Array.Empty<ShadowCastingMode>();
        private bool[] _shadowChanged = Array.Empty<bool>();
        private int _bodyRendererCount;
        // NEW-27d: avoid scanning GetComponents every LateUpdate on vanilla suits when MRAPI is installed.
        private PlayerControllerB _cachedNoReplacementPlayer;
        private int _cachedNoReplacementSuitId = int.MinValue;
        private float _nextNoReplacementCheckAt;

        /// <summary>Whether the last <see cref="Refresh"/> found an active replacement on the player.</summary>
        internal bool Active { get; private set; }

        /// <summary>
        /// Tracks the player's active replacement and returns whether there is one. While the tracked
        /// component lives and stays active with the same roots, this is one liveness check and four
        /// field reads; otherwise it rescans the player and, for a new replacement, gathers its renderers.
        /// </summary>
        internal bool Refresh(PlayerControllerB player)
        {
            if (!Resolve())
                return false;

            Component tracked = _replacement;
            if (tracked != null && s_isActive(tracked)
                && ReferenceEquals(s_model(tracked), _model)
                && ReferenceEquals(s_viewModel(tracked), _viewModel)
                && ReferenceEquals(s_shadow(tracked), _shadow))
            {
                return true;
            }

            if (!Active && player != null
                && ReferenceEquals(player, _cachedNoReplacementPlayer)
                && player.currentSuitID == _cachedNoReplacementSuitId
                && Time.unscaledTime < _nextNoReplacementCheckAt)
            {
                return false;
            }

            Component found = FindActive(player);
            if (found == null)
            {
                if (Active)
                {
                    Clear();
                    ContractsBootstrap.Log?.LogInfo("[MoonContracts.Payload.Camera] Third-person camera: the suit body replacement is gone; the vanilla body is drawn again.");
                }
                _cachedNoReplacementPlayer = player;
                _cachedNoReplacementSuitId = player != null ? player.currentSuitID : int.MinValue;
                _nextNoReplacementCheckAt = Time.unscaledTime + 0.5f;
                return false;
            }

            _cachedNoReplacementPlayer = null;
            _cachedNoReplacementSuitId = int.MinValue;
            Track(found);
            return true;
        }

        /// <summary>Forgets the tracked replacement.</summary>
        internal void Clear()
        {
            Array.Clear(_objects, 0, _objectCount);
            Array.Clear(_bodyRenderers, 0, _bodyRendererCount);
            _objectCount = 0;
            _bodyObjectCount = 0;
            _bodyRendererCount = 0;
            _replacement = null;
            _model = null;
            _viewModel = null;
            _shadow = null;
            Active = false;
        }

        /// <summary>
        /// Applies the gameplay camera's override and returns whether it changed anything: the
        /// replacement body to MRAPI's visible layer with shadows on (skipped when
        /// <paramref name="showBody"/> is false), its hands and shadow clone to the invisible layer.
        /// </summary>
        internal bool BeginCullOverride(bool showBody)
        {
            bool changed = false;
            for (int i = showBody ? 0 : _bodyObjectCount; i < _objectCount; i++)
            {
                GameObject owner = _objects[i];
                if (owner == null)
                    continue;

                int layer = owner.layer;
                int target = TargetLayer(i);
                if (layer == target)
                    continue;

                _savedLayers[i] = layer;
                _layerChanged[i] = true;
                owner.layer = target;
                changed = true;
            }

            if (!showBody)
                return changed;

            for (int i = 0; i < _bodyRendererCount; i++)
            {
                Renderer renderer = _bodyRenderers[i];
                if (renderer == null)
                    continue;

                ShadowCastingMode mode = renderer.shadowCastingMode;
                if (mode == ShadowCastingMode.On)
                    continue;

                _savedShadows[i] = mode;
                _shadowChanged[i] = true;
                renderer.shadowCastingMode = ShadowCastingMode.On;
                changed = true;
            }

            return changed;
        }

        /// <summary>Writes the live override's values (on) or the originals (off), only where it changed one.</summary>
        internal void WriteCullOverride(bool on)
        {
            for (int i = 0; i < _objectCount; i++)
            {
                if (!_layerChanged[i])
                    continue;

                GameObject owner = _objects[i];
                int layer = on ? TargetLayer(i) : _savedLayers[i];
                if (owner != null && owner.layer != layer)
                    owner.layer = layer;
            }

            for (int i = 0; i < _bodyRendererCount; i++)
            {
                if (!_shadowChanged[i])
                    continue;

                Renderer renderer = _bodyRenderers[i];
                ShadowCastingMode mode = on ? ShadowCastingMode.On : _savedShadows[i];
                if (renderer != null && renderer.shadowCastingMode != mode)
                    renderer.shadowCastingMode = mode;
            }
        }

        /// <summary>Puts back each value <see cref="BeginCullOverride"/> changed that still holds the override's value.</summary>
        internal void EndCullOverride()
        {
            for (int i = 0; i < _objectCount; i++)
            {
                if (!_layerChanged[i])
                    continue;

                _layerChanged[i] = false;
                GameObject owner = _objects[i];
                if (owner != null && owner.layer == TargetLayer(i))
                    owner.layer = _savedLayers[i];
            }

            for (int i = 0; i < _bodyRendererCount; i++)
            {
                if (!_shadowChanged[i])
                    continue;

                _shadowChanged[i] = false;
                Renderer renderer = _bodyRenderers[i];
                if (renderer != null && renderer.shadowCastingMode == ShadowCastingMode.On)
                    renderer.shadowCastingMode = _savedShadows[i];
            }
        }

        private int TargetLayer(int slot)
        {
            return slot < _bodyObjectCount ? _bodyLayer : InvisibleLayer;
        }

        private Component FindActive(PlayerControllerB player)
        {
            player.gameObject.GetComponents(s_bodyType, _components);
            // A suit change leaves the retired component (IsActive false) beside its successor until the
            // frame ends; the last active one is the one MRAPI's view state follows.
            Component found = null;
            for (int i = 0; i < _components.Count; i++)
            {
                Component candidate = _components[i];
                if (candidate != null && s_isActive(candidate))
                    found = candidate;
            }

            _components.Clear();
            return found;
        }

        private void Track(Component replacement)
        {
            Clear();
            _replacement = replacement;
            _model = s_model(replacement);
            _viewModel = s_viewModel(replacement);
            _shadow = s_shadow(replacement);
            _bodyLayer = s_noPostProcessing(replacement) ? NoPostVisibleLayer : VisibleLayer;
            Gather(_model, body: true);
            _bodyObjectCount = _objectCount;
            Gather(_viewModel, body: false);
            Gather(_shadow, body: false);
            _seen.Clear();
            Active = true;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Payload.Camera] Third-person camera draws the {replacement.GetType().Name} suit body: " +
                $"{_bodyRendererCount} body renderer(s) on layer {_bodyLayer} and {_objectCount - _bodyObjectCount} hand and shadow-clone object(s) " +
                $"on layer {InvisibleLayer} while that camera culls.");
        }

        private void Gather(GameObject root, bool body)
        {
            if (root == null)
                return;

            root.GetComponentsInChildren(true, _scan);
            int count = _scan.Count;
            Grow(ref _objects, _objectCount + count);
            Grow(ref _savedLayers, _objectCount + count);
            Grow(ref _layerChanged, _objectCount + count);
            if (body)
            {
                Grow(ref _bodyRenderers, _bodyRendererCount + count);
                Grow(ref _savedShadows, _bodyRendererCount + count);
                Grow(ref _shadowChanged, _bodyRendererCount + count);
            }

            for (int i = 0; i < count; i++)
            {
                Renderer renderer = _scan[i];
                if (body)
                    _bodyRenderers[_bodyRendererCount++] = renderer;
                // Several renderers can share a GameObject; its layer has one saved value.
                GameObject owner = renderer.gameObject;
                if (_seen.Add(owner))
                    _objects[_objectCount++] = owner;
            }

            _scan.Clear();
        }

        private static void Grow<T>(ref T[] array, int size)
        {
            if (array.Length < size)
                Array.Resize(ref array, size);
        }

        private static bool Resolve()
        {
            if (s_resolveAttempted)
                return s_available;
            s_resolveAttempted = true;

            try
            {
                if (!Chainloader.PluginInfos.TryGetValue(PluginGuid, out PluginInfo info))
                    return false;

                Type body = info.Instance != null ? info.Instance.GetType().Assembly.GetType(BodyTypeName, throwOnError: false) : null;
                string missing = body == null
                    ? BodyTypeName
                    : MissingField(body, "replacementModel", typeof(GameObject))
                      ?? MissingField(body, "replacementViewModel", typeof(GameObject))
                      ?? MissingField(body, "replacementModelShadow", typeof(GameObject))
                      ?? MissingField(body, "IsActive", typeof(bool))
                      ?? MissingField(body, "UseNoPostProcessing", typeof(bool));
                if (missing != null)
                {
                    LogUnavailable(missing + " was not found");
                    return false;
                }

                s_model = AccessTools.FieldRefAccess<GameObject>(body, "replacementModel");
                s_viewModel = AccessTools.FieldRefAccess<GameObject>(body, "replacementViewModel");
                s_shadow = AccessTools.FieldRefAccess<GameObject>(body, "replacementModelShadow");
                s_isActive = AccessTools.FieldRefAccess<bool>(body, "IsActive");
                s_noPostProcessing = AccessTools.FieldRefAccess<bool>(body, "UseNoPostProcessing");
                s_bodyType = body;
                s_available = true;
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Payload.ModelReplacement] Model Replacement API {info.Metadata.Version}: the cart's third-person camera draws replacement suit bodies.");
            }
            catch (Exception ex)
            {
                LogUnavailable($"lookup failed: {ex.GetType().Name}: {ex.Message}");
            }

            return s_available;
        }

        private static string MissingField(Type type, string name, Type fieldType)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            return field != null && field.FieldType == fieldType ? null : BodyTypeName + "." + name;
        }

        private static void LogUnavailable(string reason)
        {
            ContractsBootstrap.Log?.LogWarning(
                "[MoonContracts.Payload.ModelReplacement] Model Replacement API suit body unavailable in the cart's third person: " + reason +
                ". That camera shows the vanilla body and the replacement's first-person hands instead.");
        }
    }
}
