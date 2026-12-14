using System;
using System.Collections;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// Drives one assembled corral: drop/raise motion, rope follow, idle sway, physical sealing,
    /// and the lever's interact hookup.
    ///
    /// This is the SINGLE implementation of the trap's motion. Both the client-local debug
    /// preview and the networked <see cref="PestControlTrapController"/> attach one of these and
    /// call the same methods — the controller just decides WHEN, from replicated state, and owns
    /// the consequences. Nothing in here touches the network.
    /// </summary>
    internal sealed class PestControlTrapPreview : MonoBehaviour
    {
        internal enum TrapMotionState
        {
            Rest,
            Dropping,
            Dropped,
            Raising
        }

        /// <summary>
        /// Who started a lever throw, which decides which pull its <see cref="LeverContact"/> belongs to.
        /// </summary>
        internal enum LeverThrowOrigin
        {
            /// <summary>A pull this machine did not predict: another player's, or any unmatched server throw.</summary>
            Remote,

            /// <summary>This machine's own pull, started on the press before the server confirms it.</summary>
            LocalPrediction,

            /// <summary>The server's echo of this machine's predicted pull: the same pull, on the server's clock.</summary>
            LocalEcho
        }

        internal const float DropSeconds = 0.35f;

        /// <summary>Winch travel.</summary>
        internal const float RaiseSeconds = 2.0f;

        /// <summary>
        /// Length of one throw. This is the authored clip length, not a feel constant: all four
        /// <c>Y4NGZ_PestLever_*</c> clips run 0..0.5 s at 30 fps, and the animation pack's manifest
        /// declares the same 0.5 s as its interaction duration. Changing it desynchronises the arm
        /// from the body unless the clips are re-authored to match.
        /// </summary>
        internal const float LeverAnimationSeconds = 0.5f;

        /// <summary>
        /// Where in the throw the operator's hand reaches the handle and the lever bottoms out,
        /// as a fraction of <see cref="LeverAnimationSeconds"/>.
        ///
        /// Measured from the clips: the animated left-arm IK target in both third-person clips
        /// (<c>Y4NGZ_PestLever_TP_Push</c> and <c>_TP_Pull</c>) peaks at its furthest excursion from
        /// the rest pose at frame 10 of 15 — t = 0.333 s of 0.5 s — and travels back toward rest
        /// after it, so the handle bottoms out as the arm is fully extended.
        /// </summary>
        internal const float LeverContactNormalized = 0.667f;

        /// <summary>Seconds from the interact to the handle reaching full throw.</summary>
        internal const float LeverContactSeconds = LeverAnimationSeconds * LeverContactNormalized;

        private const float BounceHeight = 0.14f;
        private const float BounceUpSeconds = 0.10f;
        private const float BounceDownSeconds = 0.09f;

        private const float SwayDegrees = 0.45f;

        private Transform _fence;
        private LineRenderer[] _ropes;
        private Transform[] _ropeAnchors;
        private List<Collider> _sealColliders;
        private List<NavMeshObstacle> _sealObstacles;
        private InteractTrigger _trigger;

        /// <summary>The swinging arm only. Its parent holds the fulcrum; this rotates about local X.</summary>
        private Transform _externalFixtureRoot;
        private Transform _leverArm;

        private Coroutine _motion;
        private Coroutine _leverMotion;

        /// <summary>One pull's contact bookkeeping. A predicted throw and its echo share one.</summary>
        private sealed class LeverThrow
        {
            internal bool ContactDelivered;
        }

        /// <summary>
        /// This machine's predicted pull, held until the server's echo of it consumes it. Throws by
        /// other players never touch it, so one landing in between cannot speak for this pull.
        /// </summary>
        private LeverThrow _localThrow;
        private float _swaySeed;

        /// <summary>Rest height of the corral's bottom edge — adaptive, derived from the measured ceiling.</summary>
        private float _restBottom = 1.70f;

        /// <summary>The zap visuals, added on the first zap.</summary>
        private PestControlZapEffects _zapEffects;

        /// <summary>
        /// <c>Winch0</c>..<c>Winch3</c> by index, resolved once on the first zap; null when
        /// the build has fewer than four, and the arcs then start at the cage's top corners.
        /// </summary>
        private Transform[] _winchHeads;
        private bool _winchHeadsResolved;

        internal TrapMotionState State { get; private set; } = TrapMotionState.Rest;

        internal bool IsSealed { get; private set; }

        internal float FootprintMeters { get; set; }

        internal float CageHeightMeters { get; set; }

        internal float RestBottomMeters { get; set; }

        internal int PanelsPerSide { get; set; }

        internal Vector3 LeverPosition { get; set; }

        internal bool HasLeverTrigger => _trigger != null;

        /// <summary>Raised on the LOCAL machine the instant the corral reaches the platform.</summary>
        internal event Action FenceLanded;

        /// <summary>Raised on the LOCAL machine when the winch finishes returning the corral to rest.</summary>
        internal event Action FenceRaised;

        /// <summary>
        /// Raised on the LOCAL machine when the winch actually engages — after the lever's throw
        /// completes, not on the interact frame. Cues that belong to the motion hang off this
        /// rather than off the state change, the same way the slam hangs off <see cref="FenceLanded"/>.
        /// </summary>
        internal event Action FenceRaiseBegan;

        /// <summary>
        /// Raised on the LOCAL machine on the frame the lever arm bottoms out
        /// (<see cref="LeverContactSeconds"/> into the throw); the argument is the throw direction
        /// (true = pushing down to drop). The lever's clack hangs off this so it lands with the
        /// visible hit rather than on the press or the RPC. Never raised by <see cref="SnapTo"/> or a
        /// throw that is already over, and at most once per pull: the puller's machine restarts its
        /// predicted throw when the server's echo arrives (<see cref="LeverThrowOrigin.LocalEcho"/>),
        /// and that restart stays silent if the predicted throw already sounded.
        /// </summary>
        internal event Action<bool> LeverContact;

        /// <summary>
        /// Raised on the LOCAL machine when a pest zap starts drawing (<see cref="PlayZap"/>); the
        /// argument is the world-space centre of the zapped body. The zap crackle hangs off this.
        /// </summary>
        internal event Action<Vector3> ZapStarted;

        /// <summary>Raised on the machine of the player who pulled the lever. Route it to the server.</summary>
        internal Action<PlayerControllerB> LeverPulled;

        /// <summary>The moving corral; its origin is the centre of the fence's bottom edge.</summary>
        internal Transform Fence => _fence;

        /// <summary>The swinging lever arm; its origin is the pivot it rotates about. Null without a lever.</summary>
        internal Transform LeverArm => _leverArm;

        internal void Initialize(
            Transform fence,
            LineRenderer[] ropes,
            Transform[] ropeAnchors,
            List<Collider> sealColliders,
            List<NavMeshObstacle> sealObstacles,
            InteractTrigger trigger,
            float restBottom,
            Transform leverArm = null)
        {
            _restBottom = restBottom;
            _fence = fence;
            _ropes = ropes;
            _ropeAnchors = ropeAnchors;
            _sealColliders = sealColliders;
            _sealObstacles = sealObstacles;
            _trigger = trigger;
            _leverArm = leverArm;
            _swaySeed = UnityEngine.Random.value * 10f;
            State = TrapMotionState.Rest;
            SetLeverPull(0f);

            if (_trigger != null)
                _trigger.onInteract.AddListener(OnLeverInteract);
        }


        /// <summary>
        /// Registers the world-rooted lamp fixture. It deliberately does not inherit cage motion,
        /// but the preview owns its lifetime so a despawn cannot orphan ceiling fixtures.
        ///
        /// The lamps are room lighting and nothing else: no state drives their colour, and neither
        /// do the LED lenses (see <see cref="SetSealed"/>).
        /// </summary>
        internal void RegisterLighting(Transform externalFixtureRoot)
        {
            _externalFixtureRoot = externalFixtureRoot;
        }

        private void OnDestroy()
        {
            if (_trigger != null)
                _trigger.onInteract.RemoveListener(OnLeverInteract);
            if (_externalFixtureRoot != null)
                Destroy(_externalFixtureRoot.gameObject);
            _externalFixtureRoot = null;
            // The pooled arcs, impacts and ash piles are children of this root and go with it;
            // StopAll first gives every strobing creature its own materials back.
            if (_zapEffects != null)
                _zapEffects.StopAll();
            _zapEffects = null;
        }
        /// <summary>
        /// Poses the lever arm. 0 is armed (authored upright), 1 is fully thrown
        /// (<see cref="PestControlTrapAssembler.LeverPullDegrees"/> toward the player).
        ///
        /// This is deliberately a plain setter driven from OUTSIDE rather than its own tween:
        /// the arm has to track the player's pull animation frame for frame, so whoever owns that
        /// animation feeds its normalized time straight in. Nothing here assumes a duration.
        /// </summary>
        internal void SetLeverPull(float pull)
        {
            LeverPull = Mathf.Clamp01(pull);
            if (_leverArm != null)
            {
                _leverArm.localRotation = Quaternion.Euler(
                    PestControlTrapAssembler.LeverPullDegrees * LeverPull, 0f, 0f);
            }
        }

        /// <summary>Current lever throw, 0 armed .. 1 released.</summary>
        internal float LeverPull { get; private set; }

        /// <summary>World-space grip point used to correct small player/lever alignment errors.</summary>
        internal Vector3 LeverGripPosition =>
            _leverArm != null ? _leverArm.position + _leverArm.up * 0.28f : LeverPosition + Vector3.up * 1.2f;

        /// <summary>Where the operator is planted for the throw. Null on a collider-free preview.</summary>
        internal Transform LeverStandNode => _trigger != null ? _trigger.playerPositionNode : null;

        /// <param name="origin">
        /// <see cref="LeverThrowOrigin.Remote"/> starts a pull of its own.
        /// <see cref="LeverThrowOrigin.LocalPrediction"/> starts this machine's pull and holds it for
        /// its echo. <see cref="LeverThrowOrigin.LocalEcho"/> restarts that held pull on the server's
        /// clock and consumes it, so its <see cref="LeverContact"/> is raised at most once in total.
        /// </param>
        internal void BeginLeverVisual(bool pushingDown, float elapsedSeconds, LeverThrowOrigin origin = LeverThrowOrigin.Remote)
        {
            if (_leverMotion != null)
                StopCoroutine(_leverMotion);

            LeverThrow leverThrow;
            switch (origin)
            {
                case LeverThrowOrigin.LocalPrediction:
                    leverThrow = _localThrow = new LeverThrow();
                    break;
                case LeverThrowOrigin.LocalEcho:
                    leverThrow = _localThrow ?? new LeverThrow();
                    _localThrow = null;
                    break;
                default:
                    leverThrow = new LeverThrow();
                    break;
            }

            elapsedSeconds = Mathf.Max(0f, elapsedSeconds);
            if (elapsedSeconds >= LeverAnimationSeconds)
            {
                SetLeverPull(pushingDown ? 1f : 0f);
                _leverMotion = null;
                return;
            }

            _leverMotion = StartCoroutine(LeverVisualRoutine(pushingDown, elapsedSeconds, leverThrow));
        }

        private IEnumerator LeverVisualRoutine(bool pushingDown, float elapsedSeconds, LeverThrow leverThrow)
        {
            float from = pushingDown ? 0f : 1f;
            float to = pushingDown ? 1f : 0f;
            const float contact = LeverContactSeconds;
            while (elapsedSeconds < LeverAnimationSeconds)
            {
                float contactT = Mathf.Clamp01(elapsedSeconds / Mathf.Max(0.001f, contact));
                contactT = contactT * contactT * (3f - 2f * contactT);
                SetLeverPull(Mathf.Lerp(from, to, contactT));
                if (elapsedSeconds >= contact)
                    DeliverLeverContact(leverThrow, pushingDown);

                elapsedSeconds += Time.deltaTime;
                yield return null;
            }

            SetLeverPull(to);
            _leverMotion = null;
            // A hitch that jumped straight past the bottom-out still bottomed out on this frame.
            DeliverLeverContact(leverThrow, pushingDown);
        }

        private void DeliverLeverContact(LeverThrow leverThrow, bool pushingDown)
        {
            if (leverThrow.ContactDelivered)
                return;

            leverThrow.ContactDelivered = true;
            LeverContact?.Invoke(pushingDown);
        }

        private void OnLeverInteract(PlayerControllerB player)
        {
            LeverPulled?.Invoke(player);
        }

        /// <summary>Hover text while the authored art is still being instantiated.</summary>
        private const string AssemblingTip = "[ Assembling rig... ]";

        private bool _assemblyPending;
        private string _requestedTip = "Drop cage";
        private bool _requestedInteractable = true;

        /// <summary>
        /// The rig's shape is final the moment the build returns, but its meshes arrive over
        /// the next few frames. The lever is held shut for that window so nobody drops a cage whose
        /// panels are still appearing; the tip the controller asked for in the meantime is
        /// remembered and applied when the last part lands.
        /// </summary>
        internal void BeginDeferredAssembly()
        {
            _assemblyPending = true;
            ApplyLeverTrigger(AssemblingTip, false);
        }

        internal void CompleteDeferredAssembly()
        {
            if (!_assemblyPending)
                return;

            _assemblyPending = false;
            ApplyLeverTrigger(_requestedTip, _requestedInteractable);
        }

        internal void SetLeverHoverTip(string tip, bool interactable)
        {
            _requestedTip = tip;
            _requestedInteractable = interactable;
            if (_assemblyPending)
                return;

            ApplyLeverTrigger(tip, interactable);
        }

        private void ApplyLeverTrigger(string tip, bool interactable)
        {
            if (_trigger == null)
                return;

            _trigger.interactable = interactable;
            if (interactable)
                InteractPrompt.Set(_trigger, tip);
            else
                _trigger.hoverTip = _trigger.disabledHoverTip = tip;
            InteractTriggerSetup.ApplyInteractionIcons(_trigger);
        }

        internal bool TryDrop(out string reason)
        {
            if (_fence == null)
            {
                reason = "fence assembly missing";
                return false;
            }

            if (State == TrapMotionState.Dropped || State == TrapMotionState.Dropping)
            {
                reason = "already dropped";
                return false;
            }

            StartMotion(DropRoutine());
            reason = string.Empty;
            return true;
        }

        internal bool TryRaise(out string reason)
        {
            if (_fence == null)
            {
                reason = "fence assembly missing";
                return false;
            }

            if (State == TrapMotionState.Rest || State == TrapMotionState.Raising)
            {
                reason = "already raised";
                return false;
            }

            StartMotion(RaiseRoutine());
            reason = string.Empty;
            return true;
        }

        /// <summary>Instant, silent state application — for a client that joined after the trap already moved.</summary>
        internal void SnapTo(TrapMotionState state)
        {
            if (_fence == null)
                return;

            if (_motion != null)
            {
                StopCoroutine(_motion);
                _motion = null;
            }

            if (_leverMotion != null)
            {
                StopCoroutine(_leverMotion);
                _leverMotion = null;
            }

            bool down = state == TrapMotionState.Dropped || state == TrapMotionState.Dropping;
            SetFenceHeight(down ? PestControlTrapAssembler.FenceDroppedBottom : _restBottom);
            _fence.localRotation = Quaternion.identity;
            State = down ? TrapMotionState.Dropped : TrapMotionState.Rest;
            SetSealed(down);
            SetLeverPull(down ? 1f : 0f);
        }

        /// <summary>
        /// Arms or disarms the physical cage: solid side colliders plus carving NavMesh obstacles.
        ///
        /// The trap never changes colour with state: the four ceiling spots, the trap's only light
        /// source, keep their authored warm white, and the Trap_LED and Trap_StatusLight lenses
        /// keep the authored cold blue-white the art kit gives them.
        /// </summary>
        internal void SetSealed(bool value)
        {
            IsSealed = value;

            if (_sealColliders != null)
            {
                for (int i = 0; i < _sealColliders.Count; i++)
                {
                    if (_sealColliders[i] != null)
                        _sealColliders[i].enabled = value;
                }
            }

            if (_sealObstacles == null)
                return;

            for (int i = 0; i < _sealObstacles.Count; i++)
            {
                if (_sealObstacles[i] != null)
                    _sealObstacles[i].enabled = value;
            }
        }

        private void StartMotion(IEnumerator routine)
        {
            if (_motion != null)
                StopCoroutine(_motion);

            _motion = StartCoroutine(routine);
        }

        private IEnumerator DropRoutine()
        {
            State = TrapMotionState.Dropping;

            // The ropes let go when the handle bottoms out, not when the operator first touches it,
            // so the cage does not slam while the arm is still reaching. Capture resolves at the
            // landing, so this also gives the specimen the extra beat the throw visibly buys it.
            yield return new WaitForSeconds(LeverContactSeconds);

            float from = _fence.localPosition.y;
            float elapsed = 0f;
            while (elapsed < DropSeconds)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / DropSeconds);
                SetFenceHeight(Mathf.Lerp(from, PestControlTrapAssembler.FenceDroppedBottom, t * t));
                yield return null;
            }

            SetFenceHeight(PestControlTrapAssembler.FenceDroppedBottom);
            _fence.localRotation = Quaternion.identity;
            State = TrapMotionState.Dropped;

            // Seal and notify at the LANDING moment, before the cosmetic bounce — the capture
            // check and the slam both belong to the instant the cage meets the platform.
            SetSealed(true);
            FenceLanded?.Invoke();

            elapsed = 0f;
            while (elapsed < BounceUpSeconds)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / BounceUpSeconds);
                SetFenceHeight(PestControlTrapAssembler.FenceDroppedBottom + BounceHeight * Mathf.Sin(t * Mathf.PI * 0.5f));
                yield return null;
            }

            elapsed = 0f;
            while (elapsed < BounceDownSeconds)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / BounceDownSeconds);
                SetFenceHeight(Mathf.Lerp(PestControlTrapAssembler.FenceDroppedBottom + BounceHeight, PestControlTrapAssembler.FenceDroppedBottom, t * t));
                yield return null;
            }

            SetFenceHeight(PestControlTrapAssembler.FenceDroppedBottom);
            _motion = null;
        }

        private IEnumerator RaiseRoutine()
        {
            State = TrapMotionState.Raising;

            // Same linkage as the drop: the winch engages when the handle completes its travel.
            yield return new WaitForSeconds(LeverContactSeconds);

            FenceRaiseBegan?.Invoke();
            SetSealed(false);
            float from = _fence.localPosition.y;
            float elapsed = 0f;
            while (elapsed < RaiseSeconds)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / RaiseSeconds);

                // Continuous, eased at both ends: the drum spins up, pulls, and settles.
                SetFenceHeight(Mathf.Lerp(from, _restBottom, Mathf.SmoothStep(0f, 1f, t)));
                yield return null;
            }

            SetFenceHeight(_restBottom);
            State = TrapMotionState.Rest;
            _motion = null;
            FenceRaised?.Invoke();
        }

        private void SetFenceHeight(float height)
        {
            Vector3 local = _fence.localPosition;
            local.y = height;
            _fence.localPosition = local;
            UpdateRopes();
        }

        private void UpdateRopes()
        {
            if (_ropes == null || _ropeAnchors == null)
                return;

            for (int i = 0; i < _ropes.Length; i++)
            {
                LineRenderer rope = _ropes[i];
                if (rope == null || i >= _ropeAnchors.Length || _ropeAnchors[i] == null)
                    continue;

                rope.SetPosition(1, _ropeAnchors[i].position);
            }
        }

        // ------------------------------------------------------------------ zap

        /// <summary>
        /// Zaps <paramref name="body"/> on this machine: four authored arcs from the
        /// winch heads, a black-and-white strobe on the body, then the body shrinks to nothing while an
        /// ash pile grows where it stood, over <paramref name="durationSeconds"/>.
        /// Visual only; the host removes the creature. Takes a Transform rather than an enemy so a
        /// native fixture can drive it. Raises <see cref="ZapStarted"/> once the effect is drawing.
        /// </summary>
        internal void PlayZap(Transform body, float durationSeconds)
        {
            if (body == null)
                return;

            if (_zapEffects == null)
            {
                _zapEffects = gameObject.AddComponent<PestControlZapEffects>();
                _zapEffects.Initialize(this);
            }

            if (!_zapEffects.Play(body, durationSeconds, out Vector3 bodyCentre))
                return;

            ZapStarted?.Invoke(bodyCentre);
        }

        /// <summary>
        /// World-space start of each zap arc: <c>Winch&lt;i&gt;</c>'s pivot, the sheave's
        /// inner tangent where the hoist cable leaves (doc 35, "Socket convention"). A build without
        /// all four heads uses the cage's four top corners instead, in the same corner order.
        /// </summary>
        internal void GetZapBeamOrigins(Vector3[] origins)
        {
            ResolveWinchHeads();
            float half = FootprintMeters * 0.5f;
            float top = RestBottomMeters + CageHeightMeters;
            int count = Mathf.Min(origins.Length, PestControlZapTimeline.BeamsPerZap);
            for (int i = 0; i < count; i++)
            {
                Transform head = _winchHeads != null ? _winchHeads[i] : null;
                if (head != null)
                {
                    origins[i] = head.position;
                    continue;
                }

                // Same order as the assembler's corners: (+,+), (+,-), (-,+), (-,-).
                float x = i < 2 ? half : -half;
                float z = i % 2 == 0 ? half : -half;
                origins[i] = transform.TransformPoint(new Vector3(x, top, z));
            }
        }

        /// <summary>Exact-name lookup, the same rule as <c>PestControlTrapSoundRig.IsWinchHeadName</c>.</summary>
        private void ResolveWinchHeads()
        {
            if (_winchHeadsResolved)
                return;

            _winchHeadsResolved = true;
            var heads = new Transform[PestControlZapTimeline.BeamsPerZap];
            int found = 0;
            Transform[] descendants = GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < descendants.Length; i++)
            {
                int index = WinchHeadIndex(descendants[i].name);
                if (index < 0 || heads[index] != null)
                    continue;

                heads[index] = descendants[i];
                found++;
            }

            _winchHeads = found == heads.Length ? heads : null;
        }

        private static int WinchHeadIndex(string name)
        {
            switch (name)
            {
                case "Winch0":
                    return 0;
                case "Winch1":
                    return 1;
                case "Winch2":
                    return 2;
                case "Winch3":
                    return 3;
                default:
                    return -1;
            }
        }

        private void Update()
        {
            if (_fence == null)
                return;

            if (State == TrapMotionState.Rest)
            {
                float t = Time.time + _swaySeed;
                _fence.localRotation = Quaternion.Euler(
                    Mathf.Sin(t * 0.9f) * SwayDegrees,
                    0f,
                    Mathf.Cos(t * 0.7f) * SwayDegrees * 0.7f);
                UpdateRopes();
            }
        }

    }
}
