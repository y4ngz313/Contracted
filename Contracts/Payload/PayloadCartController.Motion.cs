using System.Text;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
using Y4NGZCore.Bindings;

namespace Y4NGZCompany.Contracts.Payload
{
    public partial class PayloadCartController
    {
        // One motor owns all ordinary movement. Explicit portal/elevator transfers and docking are
        // the only discontinuities. V2 bounds (#1718/#1702) cover the cabinet and magnet plate,
        // leaving the handle overhang and casters outside the motion box.
        // Internal for PayloadCartRoute (#1219 D1): the route proof sweeps this same box with the
        // same skin, so the route and the motor can never disagree about the cart's volume.
        internal static readonly Vector3 MotionHalfExtents = new Vector3(0.41f, 0.625f, 0.69f);
        internal static readonly Vector3 MotionCenter = new Vector3(0f, 0.745f, 0f);
        internal const float MotionSkin = 0.025f;
        // SweepMotion takes no move shorter than this.
        private const float SweepMinimumMetres = 0.001f;
        // The most drive speed a held cart carries out of a step the sweep dropped: enough for the
        // slide along a glancing contact to clear SweepMinimumMetres, too little to lurch off a wall
        // pushed square into.
        private const float DriveCarrySpeed = 0.15f;
        /// <summary>The root's height over the wheels' support, as the motor grounds it.</summary>
        internal const float GroundedRootHeight = FollowHeight;
        private const float InputTimeout = 0.35f;
        private readonly RaycastHit[] _motionHits = new RaycastHit[64];
        private readonly Collider[] _motionOverlaps = new Collider[64];
        private Vector3 _motionVelocity;
        private bool _motionGrounded;
        private bool _motionInitialized;
        private static InputAction s_sprintAction;
        private bool _sprintRequested;
        private bool _localSprintIntent;
        private bool _sprintToggled;
        private readonly NetworkVariable<bool> _sprintActive = new NetworkVariable<bool>(false);
        private float _driveForward;
        private float _driveSteer;
        private float _driveReceivedAt = -10f;
        private float _nextDriveSendAt;
        private static InputAction s_moveAction;
        private static InputAction MoveAction => s_moveAction ??= BindingLabel.Vanilla("Move");
        private float _driveTargetSpeed;
        private float _driveTargetYaw;
        private float _driveTurnRate;
        private bool _driveRequested;
        // The ship magnet's pull on an unheld cart this step (MagnetRule): the unit direction
        // toward the dock, zero when nothing pulls, and the flat metres left to the dock radius.
        private Vector3 _magnetPull;
        private float _magnetPullRemaining;
        // The pull's last commanded speed, which it carries while its steps are too short for the
        // sweep to take.
        private float _magnetPullSpeed;
        // A held drive's speed along the chassis axis on a step the sweep dropped, at most
        // DriveCarrySpeed, which the next step starts from instead of the measured stop; zero once a
        // step moves.
        private float _driveCarrySpeed;
        private float _nextRollingNoiseAt;
        private bool _motionLandingContact;
        // 2026-09-16 (WP2 step 4): the collider that refused the last overlap or stopped the last
        // sweep, named for the release and brake lines. Written on the same terms _motionLandingContact
        // is - a field set inside the shared geometry rather than a return value - because
        // MotionPoseClear and SweepMotion are called from five sites and two external fixtures
        // reflect on their signatures.
        // v2: a Collider REFERENCE, not its name. SweepMotion blocks on the ordinary path every time
        // the cart slides along a wall, and marshalling Collider.name there would allocate a string
        // per fixed step for a line nobody asked for. The name is resolved in
        // NpcPoseRefusalDetail, which only a diagnostic line calls.
        private Collider _motionBlocker;
        private float _driverLostHandleAt = -1f;
        private float _nextLedgeHoldLogAt = -10f;
        // The unstick nudge (TickUnstickServer), server-only and counted in motor time: how long the
        // held cart has been driven without moving, the wait until its next attempt, and the
        // colliders a depenetration separates the motion box from.
        private Pose _trailHead, _backOutPose;
        private float _trailHeadTime = -1f, _backOutTime = -1f;
        private PlayerControllerB _drivePlayer;
        private float _unstickStalledFor;
        private float _unstickCooldown;
        private readonly Collider[] _unstickContacts = new Collider[16];
        // What the last refused nudge saw, for the one diagnostic line a stuck cart logs until it
        // moves again: why the overlap's push and back-out were refused, and the drive's reach from
        // the stalled pose against the furthest reach a stall candidate offered.
        private string _unstickPushRefusal;
        private string _unstickBackOutRefusal;
        private float _unstickStalledReach;
        private float _unstickBestReach;
        private bool _unstickRefusalLogged;
        private static BoxCollider s_motionProbe;
        // #1422 / #1702: the pusher's jump, carried by the cart. The server launches no arc of its
        // own: its motor follows the pusher's replicated height (PayloadCartMotionMath has the
        // follow and its numbers). Server-only, and counted in motor time. A hop is Armed from an
        // accepted request until the pusher's rise lifts the cart off its seat, Following while he
        // stays above his takeoff height, Falling under ordinary gravity once he is back down or is
        // no longer sampled, and Idle again on a landing, at its grace or on any drive reset.
        internal const float HopGraceSeconds = PayloadCartMotionMath.HopGraceSeconds;
        internal const float HopLiftOffHeight = PayloadCartMotionMath.HopLiftOffHeight;
        private enum CartHopPhase { Idle, Armed, Following, Falling }
        private CartHopPhase _hopPhase;
        // The phase clock: Armed's wait for lift-off, then the airtime from lift-off to landing.
        private float _hopSeconds;
        private bool _hopTakeoffCaptured;
        private float _hopRootTakeoffY;
        private float _hopPusherTakeoffY;
        // The pusher's feet height as the server replicates it, written by UpdatePlayerDriveServer;
        // the flag is cleared with the rest of the step command, so a stale height is never followed.
        private float _hopPusherY;
        private bool _hopPusherSampled;
        private float _hopPeakRise;
        private bool _hopOverheadLogged;
        // #1422, owner-side: whether the local pusher was jumping last frame, for the rising edge.
        private bool _localPusherWasJumping;
        // #1702, owner-side and cosmetic only: the local pusher's own jump, shown on the cart's
        // visual child (PayloadCartVisualJuice) before the replicated root arrives. Never run on
        // the server, whose motor moves the root with no network delay. Null while idle.
        private PlayerControllerB _ownerHopPlayer;
        private float _ownerHopRootTakeoffY;
        private float _ownerHopPusherTakeoffY;
        private float _ownerHopStartedAt;
        private bool _ownerHopRose;

        internal Vector3 DriverHandlePosition => transform.position
            + Quaternion.Euler(0f, transform.eulerAngles.y, 0f) * Vector3.forward * FollowDistance
            - Vector3.up * FollowHeight;

        private void ResetDriveInput()
        {
            _driveForward = _driveSteer = 0f;
            _sprintRequested = false;
            _drivePlayer = null;
            _trailHeadTime = _backOutTime = -1f;
            _unstickCooldown = 0f;
            if (IsServer && IsSpawned) _sprintActive.Value = false;
            _driveReceivedAt = -10f;
            _nextDriveSendAt = 0f;
            _driverLostHandleAt = -1f;
            // #1422: a hop is the pusher's command too, so it ends wherever his drive does: on
            // detach, on attach and with the motor's own reset. #1702: a cart cut off mid-follow
            // keeps none of the follow's climb, so it falls from where it is rather than carrying
            // on upward without the pusher it was following.
            if (_hopPhase != CartHopPhase.Idle)
            {
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: ended by a drive reset in phase {_hopPhase} after {_hopSeconds:0.##}s.");
                if (_hopPhase == CartHopPhase.Following) _motionVelocity.y = Mathf.Min(_motionVelocity.y, 0f);
            }
            _hopPhase = CartHopPhase.Idle;
            _hopTakeoffCaptured = _hopPusherSampled = false;
            _unstickStalledFor = 0f;
            _unstickRefusalLogged = false;
        }

        private void ResetCartMotion()
        {
            _motionVelocity = Vector3.zero;
            ClearFieldPull();
            _nextIdlePhysicsStepAt = 0f;
            _driveCarrySpeed = 0f;
            _motionGrounded = false;
            _motionInitialized = false;
            ResetDriveInput();
        }

        private bool CanGrabMotionServer()
        {
            return _motionVelocity.magnitude < 2.5f
                && PayloadCartGroundSampler.TrySampleCartGround(transform, _groundSampleState, out var ground)
                && PayloadCartMotionMath.CanGround(ground.FreshMask, transform.position.y, ground.SupportY + FollowHeight, true);
        }

        private void UpdateLocalCartInput(PlayerControllerB player)
        {
            InputAction sprint = s_sprintAction ??= BindingLabel.Vanilla("Sprint");
            bool toggleMode = IngamePlayerSettings.Instance != null && IngamePlayerSettings.Instance.settings.toggleSprint;
            if (toggleMode && sprint != null && sprint.WasPressedThisFrame()) _sprintToggled = !_sprintToggled;
            if (Time.unscaledTime < _nextDriveSendAt)
                return;
            _nextDriveSendAt = Time.unscaledTime + 0.05f;
            bool blocked = player.isPlayerDead || player.inSpecialMenu || player.disableMoveInput || player.isTypingChat || player.inTerminalMenu
                || player.inSpecialInteractAnimation || player.isClimbingLadder
                || (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen);
            // Vanilla moves the player from InputSystem.actions "Move", which carries rebinds; playerActions is a separate copy that does not.
            InputAction move = MoveAction;
            Vector2 input = blocked || move == null ? Vector2.zero : move.ReadValue<Vector2>();
            if (!toggleMode || blocked || input.y <= .05f || player.sprintMeter <= .1f) _sprintToggled = false;
            bool wantsSprint = toggleMode ? _sprintToggled : sprint != null && sprint.ReadValue<float>() > .3f;
            _localSprintIntent = wantsSprint && !player.criticallyInjured && player.isMovementHindered <= 0
                && !player.isCrouching && PayloadCartMotionMath.CanSprint(player.sprintMeter, _localSprintIntent,
                    player.isExhausted, input.y, input.x);
            SubmitCartDriveServerRpc(input.y, input.x, _localSprintIntent);
        }

        internal static bool SpendingSprint(PlayerControllerB player)
        {
            var cart = LocalAttachedCart;
            return cart != null && cart._localSprintIntent && cart._sprintActive.Value
                && IsLocalPlayerPushingPayload(player) && player.sprintMeter > .1f;
        }

        private bool _driverCanSprint;
        private const float IdlePusherTimeoutSeconds = 30f;
        private float _lastActiveDriveInputAt;

        [ServerRpc(RequireOwnership = false)]
        private void SubmitCartDriveServerRpc(float forward, float steer, bool sprint, ServerRpcParams rpcParams = default)
        {
            if (!IsServer || !IsAttached || rpcParams.Receive.SenderClientId != AttachedClientId
                || !PayloadCartMotionMath.IsFinite(forward) || !PayloadCartMotionMath.IsFinite(steer))
                return;
            _driveForward = Mathf.Clamp(forward, -1f, 1f);
            _driveSteer = Mathf.Clamp(steer, -1f, 1f);
            _sprintRequested = sprint;
            _driveReceivedAt = Time.unscaledTime;
            if (Mathf.Abs(_driveForward) > 0.05f || Mathf.Abs(_driveSteer) > 0.05f)
                _lastActiveDriveInputAt = Time.unscaledTime;
        }

        /// <summary>
        /// #1422: the local pusher's jump carries the cart. Vanilla raises isJumping in
        /// Jump_performed, behind its own grounded, crouch and exhaustion gates, and lowers it
        /// 0.25 s later, so a rising edge is one accepted jump. Polled rather than patched so the
        /// cart adds no hook to the jump path; the server decides whether the cart goes, and its
        /// motor follows his replicated height. #1702: a client pusher also sees the cart's visual
        /// rise with his own jump at once (<see cref="TryGetOwnerHopLift"/>); the host needs no
        /// such prediction, its motor moves the root with no network delay.
        /// </summary>
        private void UpdateLocalCartHop(PlayerControllerB player)
        {
            bool jumping = player.isJumping;
            if (jumping && !_localPusherWasJumping)
            {
                // A vanilla jump needs a grounded player, so a new edge means the previous jump is over:
                // the prediction restarts from this takeoff even while an earlier one is still set.
                bool predict = !IsServer;
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: requesting a hop (client={AttachedClientId}, predict={predict}).");
                RequestCartHopServerRpc();
                if (predict)
                {
                    _ownerHopPlayer = player;
                    _ownerHopRootTakeoffY = transform.position.y;
                    _ownerHopPusherTakeoffY = player.transform.position.y;
                    _ownerHopStartedAt = Time.unscaledTime;
                    _ownerHopRose = false;
                }
            }
            _localPusherWasJumping = jumping;
            TickOwnerHopPrediction(player);
        }

        /// <summary>
        /// #1702: ends the owner's cosmetic lift when it is another player's or a dead one's, when
        /// the hop's grace has passed, once his feet have risen past <see cref="HopLiftOffHeight"/>
        /// over his takeoff and come back within it, or once they have risen past it and his
        /// character controller reports grounded again (a landing on a higher surface). Each
        /// jump's rising edge restarts the prediction from a fresh takeoff, so a second jump
        /// after an elevated landing is measured from where it began.
        /// </summary>
        private void TickOwnerHopPrediction(PlayerControllerB player)
        {
            if (_ownerHopPlayer == null)
                return;
            if (_ownerHopPlayer != player || player.isPlayerDead || Time.unscaledTime - _ownerHopStartedAt > HopGraceSeconds)
            {
                ClearOwnerHopPrediction();
                return;
            }
            if (player.transform.position.y - _ownerHopPusherTakeoffY > HopLiftOffHeight)
                _ownerHopRose = true;
            else if (_ownerHopRose)
                ClearOwnerHopPrediction();
            if (_ownerHopRose && player.thisController != null && player.thisController.enabled && player.thisController.isGrounded)
                ClearOwnerHopPrediction();
        }

        /// <summary>
        /// #1702: how far above the replicated root the owner's own jump puts the cart, for
        /// PayloadCartVisualJuice to add to the visual child. It is the server's follow, run on the
        /// local pusher's height and never below the replicated root, so it shrinks to nothing as
        /// the root catches up; capped at the 3 m vertical detach, and swept like the root so a
        /// ceiling stops it too. False and 0 while no prediction runs.
        /// </summary>
        internal bool TryGetOwnerHopLift(out float lift)
        {
            lift = 0f;
            if (_ownerHopPlayer == null)
                return false;
            Vector3 root = transform.position;
            lift = Mathf.Min(PayloadCartMotionMath.HopFollowRootY(_ownerHopRootTakeoffY, _ownerHopPusherTakeoffY,
                _ownerHopPlayer.transform.position.y, root.y) - root.y, 3f);
            if (lift > 0f)
                lift = Mathf.Max(0f, SweepMotion(root, Vector3.up * lift, transform.rotation).y - root.y);
            return true;
        }

        /// <summary>#1702: stops the owner's cosmetic lift; the visual then eases back onto the replicated root.</summary>
        internal void ClearOwnerHopPrediction()
        {
            _ownerHopPlayer = null;
            _ownerHopRose = false;
        }

        [ServerRpc(RequireOwnership = false)]
        private void RequestCartHopServerRpc(ServerRpcParams rpcParams = default)
        {
            if (!IsServer)
                return;
            ulong sender = rpcParams.Receive.SenderClientId;
            string refusal = !IsAttached ? "no pusher is attached"
                : sender != AttachedClientId ? $"the sender is not the attached pusher (attached={AttachedClientId})"
                : !_motionGrounded ? "the cart is not on its wheels"
                : _hopPhase != CartHopPhase.Idle ? $"a hop is already in progress (phase={_hopPhase})"
                : null;
            if (refusal != null)
            {
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: refused for client={sender}: {refusal}.");
                return;
            }
            _hopPhase = CartHopPhase.Armed;
            _hopSeconds = 0f;
            _hopTakeoffCaptured = false;
            _hopPeakRise = 0f;
            _hopOverheadLogged = false;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: accepted for client={sender}; armed until the pusher lifts off (window={HopGraceSeconds}s).");
        }

        /// <summary>
        /// #1702: the hop's share of one motor step, run once on the step's ground sample.
        /// Armed takes the takeoff heights on its first step and lifts off once the pusher's rise
        /// asks the root for more than <see cref="HopLiftOffHeight"/> over its seat
        /// (<paramref name="seatY"/>: the wheels' support plus the grounded height). Following
        /// returns the root height the follow asks for (<paramref name="followY"/>), and falls once
        /// the pusher is back within lift-off height of his takeoff or was not sampled this step.
        /// The airtime runs from lift-off; at its grace the hop ends (<paramref name="graceExpired"/>)
        /// and the ordinary release decides a cart still off the floor. A landing ends it in
        /// StepCartMotion. True while the hop is in the air (Following or Falling).
        /// </summary>
        private bool StepCartHopPhase(float dt, float rootY, bool sampled, float seatY, out float followY, out bool graceExpired)
        {
            followY = float.NegativeInfinity;
            graceExpired = false;
            switch (_hopPhase)
            {
                case CartHopPhase.Armed:
                    if (!_hopTakeoffCaptured)
                    {
                        if (!_hopPusherSampled)
                        {
                            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: ended before takeoff; the pusher was not sampled (client={AttachedClientId}).");
                            _hopPhase = CartHopPhase.Idle;
                            return false;
                        }
                        _hopRootTakeoffY = rootY;
                        _hopPusherTakeoffY = _hopPusherY;
                        _hopTakeoffCaptured = true;
                    }
                    if (_hopPusherSampled && sampled)
                    {
                        followY = PayloadCartMotionMath.HopFollowRootY(_hopRootTakeoffY, _hopPusherTakeoffY, _hopPusherY, float.NegativeInfinity);
                        if (followY > seatY + HopLiftOffHeight)
                        {
                            _hopPhase = CartHopPhase.Following;
                            _hopSeconds = 0f;
                            return true;
                        }
                    }
                    _hopSeconds += dt;
                    if (_hopSeconds >= HopGraceSeconds)
                    {
                        ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: armed for {HopGraceSeconds}s without the pusher lifting off; the hop ends (client={AttachedClientId}).");
                        _hopPhase = CartHopPhase.Idle;
                    }
                    return false;
                case CartHopPhase.Following:
                    if (!_hopPusherSampled || _hopPusherY - _hopPusherTakeoffY <= HopLiftOffHeight)
                    {
                        _hopPhase = CartHopPhase.Falling;
                        _motionVelocity.y = Mathf.Min(_motionVelocity.y, 0f);
                    }
                    else
                        followY = PayloadCartMotionMath.HopFollowRootY(_hopRootTakeoffY, _hopPusherTakeoffY, _hopPusherY, float.NegativeInfinity);
                    break;
                case CartHopPhase.Falling:
                    break;
                default:
                    return false;
            }
            _hopSeconds += dt;
            if (_hopSeconds < HopGraceSeconds)
                return true;
            // As at a reset: the released cart falls from where the grace left it.
            _hopPhase = CartHopPhase.Idle;
            _motionVelocity.y = Mathf.Min(_motionVelocity.y, 0f);
            graceExpired = true;
            return false;
        }

        /// <summary>
        /// #1702: whether the hop lets a pose whose wheels would seat the root at
        /// <paramref name="seatY"/> count as supported. Following, only while the follow asks for
        /// no more than <see cref="HopLiftOffHeight"/> over that seat: a rising follow is in the
        /// air, and a downward one may touch down, never asked below its wheels. Falling, never
        /// while the cart still rises - the snap band would re-seat it. Idle and Armed leave the
        /// ordinary rule alone.
        /// </summary>
        private bool HopAllowsSupport(float followY, float seatY)
            => _hopPhase == CartHopPhase.Following ? followY <= seatY + HopLiftOffHeight
                : _hopPhase != CartHopPhase.Falling || _motionVelocity.y <= 0f;

        /// <summary>
        /// The flat offset from the pusher to the driver handle, and whether a follow step can close
        /// it. False while they are further apart than that: the server releases a separated
        /// driver, and an entrance crossing moves the cart only after the server re-places it.
        /// </summary>
        internal bool TryGetDriverHandleOffset(PlayerControllerB player, out Vector3 offset)
        {
            offset = DriverHandlePosition - player.transform.position;
            offset.y = 0f;
            return offset.sqrMagnitude <= 9f;
        }

        private void FollowCartHandleLocal(PlayerControllerB player)
        {
            // Correct only horizontal position through CharacterController so a wall never teleports the
            // pusher through it. The server releases a separated driver; an entrance crossing re-places the
            // cart at his handle first (CrossPortalWithPlayerServer).
            if (player.thisController == null || !player.thisController.enabled || player.isPlayerDead
                || !TryGetDriverHandleOffset(player, out Vector3 error))
                return;
            // #1422: and a millimetre down, so the controller touches the floor every frame and
            // isGrounded holds for the next Jump_performed; a horizontal-only Move can clear it.
            // Live-unverified.
            player.thisController.Move(Vector3.ClampMagnitude(error, 6f * Time.deltaTime) + Vector3.down * 0.001f);
        }

        private void UpdatePlayerDriveServer(PlayerControllerB pusher)
        {
            Vector3 handleError = pusher.transform.position - DriverHandlePosition;
            float separation = Vector3.ProjectOnPlane(handleError, Vector3.up).magnitude;
            if (separation > 2.5f || Mathf.Abs(handleError.y) > 3f || pusher.isClimbingLadder)
            {
                DetachServer(pusher.isClimbingLadder ? "pusher on a ladder"
                    : $"pusher {separation:0.00}m across and {handleError.y:0.00}m up from the handle");
                return;
            }
            // #1702: the height a hop follows, sampled before the lost-handle and stale-input
            // returns below so a pusher who stops steering mid-jump still carries the cart.
            _hopPusherY = pusher.transform.position.y;
            _hopPusherSampled = true;
            // Do not drag the cart away from a player blocked by a jamb during a turn, while
            // scaling the allowance for remote-client network latency at S4's higher push speed.
            float speed = new Vector2(_motionVelocity.x, _motionVelocity.z).magnitude;
            bool isRemoteClient = !pusher.IsOwner;
            float maxSeparation = PayloadCartMotionMath.PlayerHandleSeparationThreshold(speed, isRemoteClient);
            if (separation > maxSeparation)
            {
                if (_driverLostHandleAt < 0f) _driverLostHandleAt = Time.unscaledTime;
                if (Time.unscaledTime - _driverLostHandleAt > LostHandleGraceSeconds)
                    DetachServer($"lost handle {separation:0.00}m for {Time.unscaledTime - _driverLostHandleAt:0.00}s");
                return;
            }
            _driverLostHandleAt = -1f;
            if (Time.unscaledTime - _driveReceivedAt > InputTimeout)
                return;
            _driveRequested = true;
            _drivePlayer = pusher;
            // Only the owner has a live sprint meter. Exhaustion is replicated.
            _driverCanSprint = _sprintRequested && !pusher.criticallyInjured && !pusher.isCrouching
                && pusher.isMovementHindered <= 0 && PayloadCartMotionMath.CanSprint(
                    pusher.IsOwner ? pusher.sprintMeter : 1f, _sprintActive.Value, pusher.isExhausted, _driveForward, _driveSteer);
            _driveTargetSpeed = PayloadCartMotionMath.PlayerTargetSpeed(_driveForward,
                RiskSettings.PushSpeedMultiplier.Value, RiskSettings.ReverseInputMultiplier.Value);
            _driveTurnRate = Mathf.Lerp(30f, 55f, Mathf.Clamp01(speed / 1.5f));
            _driveTargetYaw = transform.eulerAngles.y + _driveSteer * _driveTurnRate * Time.fixedDeltaTime;
        }

        /// <summary>
        /// The step command FixedUpdate rebuilds before the hauls write it: no drive, the default
        /// turn rate and no pusher height for a hop until this step samples one.
        /// </summary>
        private void ResetMotorStepCommand()
        {
            _driveRequested = false;
            _driverCanSprint = false;
            _driveTargetSpeed = 0f;
            _driveTargetYaw = transform.eulerAngles.y;
            _driveTurnRate = 55f;
            _hopPusherSampled = false;
        }

        /// <summary>
        /// The server's step. The magnet pull is rebuilt every step, so it holds only while a powered
        /// magnet pulls the cart this step.
        /// </summary>
        private void FixedUpdate()
        {
            if (!IsServer || !IsSpawned) return;
            _magnetPull = Vector3.zero;
            StepServerMotion();
        }

        private float _nextIdlePhysicsStepAt;

        private void StepServerMotion()
        {
            if (TickBlacksiteMagnet()) return;
            // A started dock finishes even when the contract fails mid-dock (a failed Blacksite cart is let go above).
            if (_magnetAttachHost != null) { DockOntoMagnetServer(); return; }
            if (_deliveryStarted || IsDelivered || IsFailed || PayloadContract.IsFailed)
            {
                if (IsNpcAttached) ReleaseNpcPusherServer(IsDelivered ? BlacksiteReleaseCause.Delivered : BlacksiteReleaseCause.HolderLost);
                _motionVelocity = Vector3.zero;
                return;
            }
            if (IsNpcAttached && Time.frameCount - _npcElevatorFrame <= 1) return;
            // A15-F7: throttle 50 Hz Physics.SyncTransforms + ground raycasts to 4 Hz while the cart is
            // completely parked, grounded, unheld, and idle; any attach, velocity, hop, or magnet wakes immediately.
            bool idleParked = !IsAttached && !IsNpcAttached && _motionInitialized && _motionGrounded
                && _hopPhase == CartHopPhase.Idle && _motionVelocity.sqrMagnitude < 0.0001f
                && _magnetPullSpeed <= 0.0001f && _driveCarrySpeed <= 0.0001f;
            if (idleParked && Time.fixedTime < _nextIdlePhysicsStepAt
                && !PayloadCartMotionMath.RetryDue(Time.fixedTime, _magnetDockRetryAt))
                return;
            _nextIdlePhysicsStepAt = idleParked ? Time.fixedTime + 0.25f : 0f;

            Physics.SyncTransforms();
            ResetMotorStepCommand();
            UpdateServerHaul();
            UpdateNpcHaul();
            if (TickShipMagnetServer()) return;
            if (_magnetPull.sqrMagnitude == 0f && (_fieldHost != null || _magnetPullSpeed > 0f))
                ClearFieldPull();
            StepCartMotion(Time.fixedDeltaTime);
            // #874: the coupling's second half runs on the step the motor just integrated, not on
            // the one it was commanded. The operator is carried to the handle the cart's own
            // collision sweep, wheel-support and ledge tests left behind, so legal cart motion is
            // what determines his progress and a refused cart moves neither body.
            StepNpcOperatorServer();
        }

        private void StepCartMotion(float dt)
        {
            Vector3 position = transform.position;
            bool sampled = PayloadCartGroundSampler.TrySampleCartGround(transform, _groundSampleState, out var ground);
            // #1422 / #1702: the hop steps inside the motor that moves it, on this step's sample.
            // While it is in the air its pusher is not released for leaving the floor (the grace
            // bounds that), and HopAllowsSupport keeps a cart the follow is lifting, or one still
            // rising as it falls, out of the snap band that would re-seat it.
            bool hopping = StepCartHopPhase(dt, position.y, sampled, ground.SupportY + FollowHeight,
                out float hopFollowY, out bool hopGraceExpired);
            bool supported = sampled && HopAllowsSupport(hopFollowY, ground.SupportY + FollowHeight) && PayloadCartMotionMath.CanGround(ground.FreshMask,
                position.y, ground.SupportY + FollowHeight, _motionGrounded || !_motionInitialized);
            _motionInitialized = true;
            bool wasGrounded = _motionGrounded;
            _motionGrounded = supported;
            if (!supported && !hopping && (IsAttached || IsNpcAttached))
            {
                // #1422: named only where the release really happens. A cart the grace leaves
                // seated without having passed the landing test is supported here and keeps its
                // pusher, and the Airborne line below never fires for a cart that left on a hop.
                if (hopGraceExpired)
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: grace expired after {HopGraceSeconds}s without a landing; the airborne release now applies.");
                DetachServer("unsupported"); ReleaseNpcPusherServer(BlacksiteReleaseCause.NoProgress); _driveRequested = false;
            }
            else if (hopGraceExpired && supported)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: grace expired after {HopGraceSeconds}s with the cart back on its wheels; the hop ends (client={AttachedClientId}).");
            if (wasGrounded && !supported && !hopping)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Airborne: contacts={(sampled ? ground.FreshHitCount : 0)}, velocity={_motionVelocity}.");

            Vector3 flatVelocity = Vector3.ProjectOnPlane(_motionVelocity, Vector3.up);
            Quaternion yaw = Quaternion.Euler(0f, transform.eulerAngles.y, 0f);
            Quaternion rotation = transform.rotation;
            bool sprinting = false;
            float driveTarget = 0f;
            float driveAlong = 0f;
            if (supported)
            {
                float grade = ground.VerticalGradeAlong(-(yaw * Vector3.forward));
                bool held = IsAttached || IsNpcAttached;
                if (held && _driveRequested && ContractsBootstrap.PayloadBalance.RunawayEnabled.Value
                    && ground.SlopeAngleDegrees >= RunawaySlopeAngle && grade * Mathf.Sign(_driveTargetSpeed) < -0.12f
                    && flatVelocity.magnitude > 0.5f)
                {
                    DetachServer("runaway"); ReleaseNpcPusherServer(BlacksiteReleaseCause.NoProgress); _driveRequested = false; held = false;
                    PlayPayloadRunawayClientRpc(position);
                }
                if (held)
                {
                    float targetYaw = _driveRequested ? _driveTargetYaw : yaw.eulerAngles.y;
                    Quaternion wantedYaw = Quaternion.RotateTowards(yaw, Quaternion.Euler(0f, targetYaw, 0f), _driveTurnRate * dt);
                    Quaternion wantedRotation = GroundRotation(wantedYaw, ground);
                    // 2026-09-16 (E1): an NPC-pushed cart turns about the HANDLE, so the handle
                    // stays in the pusher's hands and the body swings round him. A centre pivot
                    // swept the handle 2 * FollowDistance * sin(turn / 2) away from him - past the
                    // 2.5 m leash at 126.5 degrees - and released him as separated on every one of
                    // the 2026-09-16 run's nine attempts. The player path keeps the centre pivot:
                    // FollowCartHandleLocal drags the driver onto the handle every frame, so there
                    // is no arc for him to lose. `position` moves with the swing, which is why the
                    // velocity below is measured from the pivoted pose and not the original one.
                    // 2026-09-16 (WP2 step 1): the sub-step stays the authored 2 degrees. The finer
                    // quarter-step retry lives inside ResolveNpcPivotRotation, reached only from a
                    // swing that was refused outright, so a clear turn still costs one pose sweep
                    // per fixed step instead of four.
                    if (IsNpcAttached)
                        rotation = ResolveNpcPivotRotation(ref position, rotation, wantedRotation, NpcPivotStepDegrees);
                    else
                        rotation = ResolveMotionRotation(position, rotation, wantedRotation);
                    yaw = Quaternion.Euler(0f, rotation.eulerAngles.y, 0f);
                    Vector3 forward = -(yaw * Vector3.forward);
                    float target = _driveRequested ? _driveTargetSpeed : 0f;
                    if (IsAttached && _driverCanSprint && _driveRequested && _hopPhase == CartHopPhase.Idle)
                    {
                        float boosted = PayloadCartMotionMath.SprintTarget(target, _driveSteer,
                            ground.SlopeAngleDegrees, ground.FreshHitCount == 4);
                        sprinting = boosted > target;
                        target = boosted;
                    }
                    float uphill = ground.VerticalGradeAlong(forward * Mathf.Sign(target));
                    if (uphill > 0f)
                        target *= Mathf.Lerp(1f, IsNpcAttached ? NpcUphillMinimumSpeedMultiplier : RiskSettings.UphillMinimumSpeedMultiplier.Value,
                            Mathf.Clamp01(uphill / 0.7f));
                    driveTarget = target;
                    if (IsNpcAttached)
                        flatVelocity = forward * PayloadCartMotionMath.DriveSpeed(Vector3.Dot(flatVelocity, forward), target, dt);
                    else
                    {
                        // A player's cart keeps its speed through a turn: the velocity is carried onto
                        // the chassis axis with bounded grip, then coasts, brakes or accelerates along it.
                        PayloadCartMotionMath.CarryAlongAxis(flatVelocity.x, flatVelocity.z, forward.x, forward.z, dt,
                            out float along, out float lateral);
                        if (_driveCarrySpeed * target > 0f && Mathf.Abs(along) < Mathf.Abs(_driveCarrySpeed))
                            along = _driveCarrySpeed;
                        driveAlong = PayloadCartMotionMath.PlayerDriveSpeed(along, target, dt);
                        flatVelocity = forward * driveAlong + new Vector3(forward.z, 0f, -forward.x) * lateral;
                    }
                }
                else if (_magnetPull.sqrMagnitude > 0f)
                {
                    // A magnet-pulled cart rolls toward the dock in its own yaw, with no slope
                    // gravity, easing in from its speed along the pull and out onto the dock radius. The
                    // sweep drops a step under SweepMinimumMetres, so easing in from rest carries its own
                    // speed until its steps are long enough to measure.
                    float along = Vector3.Dot(flatVelocity, _magnetPull);
                    if (_magnetPullSpeed * dt <= SweepMinimumMetres) along = Mathf.Max(along, _magnetPullSpeed);
                    _magnetPullSpeed = PayloadCartMotionMath.EasedSpeed(along, _magnetPullRemaining, PayloadCartMotionMath.MagnetPullSpeed,
                        PayloadCartMotionMath.MagnetPullAcceleration, PayloadCartMotionMath.MagnetPullArrivalSpeed, dt);
                    flatVelocity = _magnetPull * _magnetPullSpeed;
                    rotation = ResolveMotionRotation(position, rotation, GroundRotation(yaw, ground));
                }
                else
                {
                    // Continuous gravity along the slope and rolling resistance: no timeout freezes.
                    Vector3 acceleration = ground.DownhillDirection * (PayloadCartMotionMath.Gravity
                        * Mathf.Sin(ground.SlopeAngleDegrees * Mathf.Deg2Rad));
                    if (ContractsBootstrap.PayloadBalance.RunawayEnabled.Value)
                        flatVelocity += acceleration * dt;
                    flatVelocity = Vector3.MoveTowards(flatVelocity, Vector3.zero, PayloadCartMotionMath.RollingDrag * dt);
                    flatVelocity = Vector3.ClampMagnitude(flatVelocity, RunawayMaxSpeed);
                    rotation = ResolveMotionRotation(position, rotation, GroundRotation(yaw, ground));
                }
                _motionVelocity = flatVelocity;
            }
            else
            {
                if (sampled && !ground.HasStableSupport)
                {
                    // With an upright assisted chassis, its underside can catch a cliff lip even
                    // after the centre leaves the wheel support polygon. Slide toward the unsupported
                    // side, preserving existing momentum, so the lip cannot become an invisible shelf.
                    int mask = ground.FreshMask;
                    float front = ((mask & 1) != 0 ? 1f : 0f) + ((mask & 2) != 0 ? 1f : 0f);
                    float rear = ((mask & 4) != 0 ? 1f : 0f) + ((mask & 8) != 0 ? 1f : 0f);
                    float left = ((mask & 1) != 0 ? 1f : 0f) + ((mask & 4) != 0 ? 1f : 0f);
                    float right = ((mask & 2) != 0 ? 1f : 0f) + ((mask & 8) != 0 ? 1f : 0f);
                    Vector3 unsupported = ground.Forward * (rear - front) + ground.Right * (left - right);
                    flatVelocity += unsupported.normalized * (3f * dt);
                    flatVelocity = Vector3.ClampMagnitude(flatVelocity, RunawayMaxSpeed);
                }
                // #1702: a following cart's height is the follow's, not gravity's. It moves to the
                // root height its pusher's rise asks for, never below wheel support within a step
                // of it, so the follow never asks it under its wheels; a ceiling is the sweep's.
                float verticalSpeed = PayloadCartMotionMath.FallSpeed(_motionVelocity.y, dt);
                if (_hopPhase == CartHopPhase.Following)
                {
                    float seat = ground.SupportY + FollowHeight;
                    float target = PayloadCartMotionMath.HopFollowRootY(_hopRootTakeoffY, _hopPusherTakeoffY, _hopPusherY,
                        sampled && ground.HasStableSupport && seat <= position.y + PayloadCartMotionMath.StepHeight ? seat : float.NegativeInfinity);
                    verticalSpeed = Mathf.Clamp((target - position.y) / Mathf.Max(0.001f, dt),
                        -PayloadCartMotionMath.TerminalSpeed, PayloadCartMotionMath.TerminalSpeed);
                }
                _motionVelocity = new Vector3(flatVelocity.x, verticalSpeed, flatVelocity.z);
            }

            Vector3 next = position + _motionVelocity * dt;
            bool nextSampled = PayloadCartGroundSampler.TrySampleCartGround(transform, next, rotation, _groundSampleState, out var nextGround);
            bool nextSupported = nextSampled && HopAllowsSupport(hopFollowY, nextGround.SupportY + FollowHeight) && PayloadCartMotionMath.CanGround(
                nextGround.FreshMask, next.y, nextGround.SupportY + FollowHeight, supported);
            // #1003: lock the wheels rather than roll off a drop. Support loss is only measured
            // after the step that caused it, so a held cart walked at a pit lip used to be released
            // in mid-air with reason=unsupported and fall wherever the pit took it. Refusing the
            // step that costs a wheel keeps the handle, and the cart, on the floor it is standing
            // on, while leaving every step that keeps or regains floor available. #1305 H1: a
            // magnet-pulled cart stops at a drop the same way, silently.
            bool pulled = _magnetPull.sqrMagnitude > 0f;
            // #1422: the drop rule is measured over this step's flat run, so a fast cart on a
            // steep ramp is allowed the fall the slope itself accounts for.
            bool heldAtLedge = supported && (IsAttached || IsNpcAttached || pulled)
                && Vector3.ProjectOnPlane(_motionVelocity, Vector3.up).sqrMagnitude > 0f
                && PayloadCartMotionMath.IsLedgeAhead(ground.Wheels, nextSampled, nextGround.Wheels,
                    Vector3.ProjectOnPlane(next - position, Vector3.up).magnitude);
            if (heldAtLedge)
            {
                _trailHeadTime = _backOutTime = -1f;
                _unstickStalledFor = 0f;
                int ledgeMask = nextSampled ? nextGround.FreshMask : 0;
                _motionVelocity.x = 0f; _motionVelocity.z = 0f;
                flatVelocity = Vector3.zero;
                next = position;
                nextSampled = PayloadCartGroundSampler.TrySampleCartGround(transform, next, rotation, _groundSampleState, out nextGround);
                nextSupported = nextSampled && PayloadCartMotionMath.CanGround(nextGround.FreshMask, next.y,
                    nextGround.SupportY + FollowHeight, supported);
                if (!pulled && Time.unscaledTime >= _nextLedgeHoldLogAt)
                {
                    _nextLedgeHoldLogAt = Time.unscaledTime + 2f;
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Ledge hold: wheels locked at a drop (nextMask={ledgeMask}, held={(IsAttached ? "player" : "npc")}).");
                }
            }
            if (nextSupported && _motionVelocity.y <= 0f)
            {
                next.y = nextGround.SupportY + FollowHeight;
                rotation = ResolveMotionRotation(position, rotation, GroundRotation(yaw, nextGround));
            }
            _motionLandingContact = false;
            Vector3 start = position;
            // Lift before a small step, but sweep the lift too so low ceilings remain solid.
            if (supported && nextSupported && next.y > position.y + MotionSkin)
                start = SweepMotion(position, Vector3.up * (next.y - position.y), rotation);
            Vector3 resolved = SweepMotion(start, next - start, rotation);
            bool stepped = false;
            if (IsAttached && supported && !heldAtLedge && _hopPhase == CartHopPhase.Idle
                && driveTarget > UnstickDriveSpeed && _unstickCooldown <= dt
                && Vector3.ProjectOnPlane(next - resolved, Vector3.up).sqrMagnitude > .000001f
                && Vector3.ProjectOnPlane(resolved - position, Vector3.up).sqrMagnitude < .0225f * dt * dt
                && (TryClimbRiser(position, rotation, ground, .10f, out Vector3 tread, out Quaternion tipped)
                    || TryClimbRiser(position, rotation, ground, .20f, out tread, out tipped)))
            {
                stepped = true;
                next = resolved = tread;
                rotation = tipped;
                nextSupported = true;
                _motionLandingContact = false;
            }
            // A chassis sweep can touch down slightly before/after the wheel plane. Establish
            // support from fresh wheel contacts at the resolved pose, then seat the wheels safely.
            if (_motionLandingContact && PayloadCartGroundSampler.TrySampleCartGround(transform, resolved, rotation,
                _groundSampleState, out var landing) && PayloadCartMotionMath.CanGround(landing.FreshMask,
                    resolved.y, landing.SupportY + FollowHeight, true))
            {
                Vector3 seated = new Vector3(resolved.x, landing.SupportY + FollowHeight, resolved.z);
                if (MotionPoseClear(seated, rotation))
                { resolved = seated; next = seated; nextSupported = true; }
            }
            transform.SetPositionAndRotation(resolved, rotation);
            Vector3 actual = (resolved - position) / Mathf.Max(0.001f, dt);
            _motionVelocity.x = actual.x; _motionVelocity.z = actual.z;
            // Do not turn the short wheel clearance correction into launch velocity.
            if (stepped) { _motionVelocity.x = flatVelocity.x; _motionVelocity.z = flatVelocity.z; }
            bool spending = IsAttached && sprinting && (actual.x * actual.x + actual.z * actual.z) > .04f;
            if (_sprintActive.Value != spending) _sprintActive.Value = spending;
            // From rest a held drive's first steps are about a millimetre; a glancing contact's slide
            // shortens them under SweepMinimumMetres and the measured stop above would hold them there.
            _driveCarrySpeed = driveAlong != 0f
                && Vector3.ProjectOnPlane(resolved - position, Vector3.up).sqrMagnitude < SweepMinimumMetres * SweepMinimumMetres
                ? Mathf.Clamp(driveAlong, -DriveCarrySpeed, DriveCarrySpeed) : 0f;
            if (!supported && actual.y > _motionVelocity.y + 0.05f) _motionVelocity.y = 0f;
            if (_hopPhase == CartHopPhase.Following || _hopPhase == CartHopPhase.Falling)
            {
                // #1702: a ceiling refuses the follow's climb. The cart holds at the height the sweep
                // reached while the follow carries on, and comes down with its pusher.
                if (_hopPhase == CartHopPhase.Following && _motionVelocity.y > 0f && resolved.y < next.y - MotionSkin)
                {
                    _motionVelocity.y = 0f;
                    if (!_hopOverheadLogged)
                    {
                        _hopOverheadLogged = true;
                        ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: the follow is held under '{(_motionBlocker != null ? _motionBlocker.name : "unknown")}' at a rise of {resolved.y - _hopRootTakeoffY:0.##}m (client={AttachedClientId}).");
                    }
                }
                _hopPeakRise = Mathf.Max(_hopPeakRise, resolved.y - _hopRootTakeoffY);
            }
            if (nextSupported && Mathf.Abs(resolved.y - next.y) < 0.04f)
            {
                if (!wasGrounded && !supported)
                    PlayPayloadJoltClientRpc(resolved, Mathf.Clamp01(Mathf.Abs(_motionVelocity.y) / 12f));
                _motionVelocity.y = 0f;
                _motionGrounded = true;
                // #1422 / #1702: a real touchdown ends a hop in the air. Armed is still on its
                // wheels and keeps waiting for its pusher to lift off.
                if (_hopPhase == CartHopPhase.Following || _hopPhase == CartHopPhase.Falling)
                {
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Hop: landed after {_hopSeconds:0.##}s in the air, peak rise {_hopPeakRise:0.##}m (client={AttachedClientId}, from={_hopPhase}).");
                    _hopPhase = CartHopPhase.Idle;
                }
            }
            else _motionGrounded = false;
            if (_motionGrounded && _motionVelocity.magnitude > 1.5f && !IsAttached && !IsNpcAttached
                && Time.time >= _nextRollingNoiseAt && RoundManager.Instance != null)
            {
                _nextRollingNoiseAt = Time.time + 0.35f;
                RoundManager.Instance.PlayAudibleNoise(resolved, 18f, 0.65f);
            }
            if (!supported || _hopPhase != CartHopPhase.Idle) _trailHeadTime = _backOutTime = -1f;
            if (IsAttached && supported && _hopPhase == CartHopPhase.Idle)
                TickUnstickServer(driveTarget, Vector3.ProjectOnPlane(resolved - position, Vector3.up).magnitude, dt);
        }

        internal static Quaternion GroundRotation(Quaternion yaw, PayloadCartGroundSampler.GroundSample ground)
        {
            return yaw * Quaternion.Euler(-Mathf.Clamp(ground.SignedPitchDegrees, -40f, 40f), 0f,
                Mathf.Clamp(ground.SignedRollDegrees, -30f, 30f));
        }

        // Ordinary rolling ignores actors. A discrete relocation has to leave
        // the other crew members room around both the cabinet and the handle.
        private static bool CrewClearOfCart(Vector3 position, Quaternion rotation, PlayerControllerB driver)
        {
            var players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null) return true;
            var inverse = Quaternion.Inverse(rotation);
            Vector3 handle = position + Quaternion.Euler(0f, rotation.eulerAngles.y, 0f) * Vector3.forward * FollowDistance;
            foreach (var other in players)
            {
                if (other == null || other == driver || !other.isPlayerControlled || other.isPlayerDead) continue;
                Vector3 point = other.transform.position;
                Vector3 local = inverse * (point + Vector3.up * .85f - position) - MotionCenter;
                if (Mathf.Abs(local.y) > 1.65f) continue;
                if (Mathf.Abs(local.x) < MotionHalfExtents.x + .35f && Mathf.Abs(local.z) < MotionHalfExtents.z + .35f)
                    return false;
                if (Vector3.ProjectOnPlane(point - handle, Vector3.up).sqrMagnitude < .49f) return false;
            }
            return true;
        }

        private bool HandlePathClear(Vector3 from, Vector3 to)
        {
            Vector3 delta = to - from;
            if (delta.sqrMagnitude < 1e-6f) return true;
            int count = Physics.CapsuleCastNonAlloc(from + Vector3.up * .42f, from + Vector3.up * 1.55f,
                .29f, delta.normalized, _motionHits, delta.magnitude, MotionMask, QueryTriggerInteraction.Ignore);
            if (count == _motionHits.Length) return false;
            for (int i = 0; i < count; i++)
                if (!IgnoreMotionCollider(_motionHits[i].collider)) return false;
            return true;
        }

        private bool IgnoreMotionCollider(Collider hit)
        {
            return hit == null || hit.transform == transform || hit.transform.IsChildOf(transform)
                || hit.GetComponentInParent<PlayerControllerB>() != null || hit.GetComponentInParent<EnemyAI>() != null;
        }

        private int MotionMask => PayloadCartGroundSampler.SurfaceMask;

        /// <summary>Extra clearance the spawn gate demands around the motion box, so "clear" means not touching.</summary>
        private const float SpawnClearancePadding = 0.05f;
        private static readonly Collider[] SpawnOverlaps = new Collider[32];

        /// <summary>Full width, height and length of the volume the spawn gate sweeps (motion box plus padding).</summary>
        internal static Vector3 SpawnClearanceSize => (MotionHalfExtents + Vector3.one * SpawnClearancePadding) * 2f;

        /// <summary>
        /// Spawn-time gate (#877): true when nothing but players and enemies intersects the cart's
        /// padded motion box at the given pose. This is the exact volume the motor sweeps from, so
        /// a pose that passes here is one the cart can move out of; a pose that fails starts the cart
        /// inside geometry, where every sweep and rotation test refuses and only a held cart's bounded
        /// unstick nudge can work it out. <paramref name="ignore"/> excludes an already-spawned cart's own
        /// colliders when re-checking its live pose. <paramref name="margin"/> (#1271 D1) widens the
        /// box by that much on its four sides and its top, never its bottom, so a caller can demand
        /// clear space around the cart without the floor under the wheels counting against it.
        /// </summary>
        internal static bool IsSpawnPoseClear(Vector3 position, Quaternion rotation, out string blocker, Transform ignore = null, float margin = 0f)
        {
            blocker = null;
            int mask = PayloadCartGroundSampler.SurfaceMask;
            Vector3 halfExtents = MotionHalfExtents + Vector3.one * SpawnClearancePadding + new Vector3(margin, margin * 0.5f, margin);
            Vector3 center = MotionCenter + Vector3.up * (margin * 0.5f);
            int count = Physics.OverlapBoxNonAlloc(position + rotation * center,
                halfExtents, SpawnOverlaps, rotation, mask, QueryTriggerInteraction.Ignore);
            if (count == SpawnOverlaps.Length) { blocker = "<too many colliders>"; return false; }
            for (int i = 0; i < count; i++)
            {
                Collider hit = SpawnOverlaps[i];
                SpawnOverlaps[i] = null;
                if (hit == null) continue;
                if (ignore != null && (hit.transform == ignore || hit.transform.IsChildOf(ignore))) continue;
                if (hit.GetComponentInParent<PlayerControllerB>() != null || hit.GetComponentInParent<EnemyAI>() != null) continue;
                if (blocker == null) blocker = hit.name;
            }
            return blocker == null;
        }

        private bool MotionPoseClear(Vector3 position, Quaternion rotation)
        {
            int count = Physics.OverlapBoxNonAlloc(position + rotation * MotionCenter,
                MotionHalfExtents, _motionOverlaps, rotation, MotionMask, QueryTriggerInteraction.Ignore);
            if (count == _motionOverlaps.Length) { _motionBlocker = null; return false; }
            for (int i = 0; i < count; i++)
                if (!IgnoreMotionCollider(_motionOverlaps[i]))
                { _motionBlocker = _motionOverlaps[i]; return false; }
            return true;
        }

        private Quaternion ResolveMotionRotation(Vector3 position, Quaternion from, Quaternion to)
        {
            int steps = Mathf.Max(1, Mathf.CeilToInt(Quaternion.Angle(from, to) / 2f));
            Quaternion accepted = from;
            for (int i = 1; i <= steps; i++)
            {
                Quaternion candidate = Quaternion.Slerp(from, to, i / (float)steps);
                if (!MotionPoseClear(position, candidate)) break;
                accepted = candidate;
            }
            return accepted;
        }

        private Vector3 SweepMotion(Vector3 position, Vector3 movement, Quaternion rotation)
        {
            for (int pass = 0; pass < 3 && movement.sqrMagnitude > SweepMinimumMetres * SweepMinimumMetres; pass++)
            {
                float distance = movement.magnitude;
                Vector3 direction = movement / distance;
                int count = Physics.BoxCastNonAlloc(position + rotation * MotionCenter, MotionHalfExtents,
                    direction, _motionHits, rotation, distance + MotionSkin, MotionMask, QueryTriggerInteraction.Ignore);
                if (count == _motionHits.Length) break;
                float closest = distance + MotionSkin;
                Vector3 normal = Vector3.zero;
                Collider blocker = null;
                bool blocked = false;
                for (int i = 0; i < count; i++)
                {
                    if (IgnoreMotionCollider(_motionHits[i].collider)) continue;
                    if (_motionHits[i].distance < closest)
                    { closest = _motionHits[i].distance; normal = _motionHits[i].normal; blocker = _motionHits[i].collider; blocked = true; }
                }
                if (!blocked) return position + movement;
                // 2026-09-16 (WP2 step 4): the reference only. Ordinary wall-sliding reaches this
                // line every fixed step, so nothing here may allocate.
                _motionBlocker = blocker;
                if (direction.y < 0f && normal.y > 0.5f) _motionLandingContact = true;
                float travel = Mathf.Clamp(closest - MotionSkin, 0f, distance);
                position += direction * travel;
                movement = Vector3.ProjectOnPlane(direction * (distance - travel), normal);
                if (normal.sqrMagnitude < 0.1f) break;
            }
            return position;
        }

        // The unstick nudge's bounds: one attempt per interval of motor time, a move of at most
        // UnstickShiftMetres and a turn of at most UnstickYawDegrees. A stall nudge is taken only when
        // the drive's swept reach over UnstickProbeMetres gains UnstickMinimumGain. A drive slower than
        // UnstickDriveSpeed is not asking to move; a step slower than UnstickStallSpeed made no progress.
        private const float UnstickInterval = .25f;
        private const float UnstickShiftMetres = .12f;
        private const float UnstickYawDegrees = 4f;
        private const float UnstickProbeMetres = .4f;
        private const float UnstickMinimumGain = .05f;
        private const float UnstickDriveSpeed = .25f;
        private const float UnstickStallSpeed = .05f;

        // The cabinet can meet a riser a few centimetres before the front wheels
        // reach its tread. Require a real step under both leading wheels and sweep
        // the lift, short advance and turn. A wall, rail or low ceiling vetoes it.
        private bool TryClimbRiser(Vector3 origin, Quaternion facing, PayloadCartGroundSampler.GroundSample here,
            float probe, out Vector3 tread, out Quaternion tipped)
        {
            var yaw = Quaternion.Euler(0f, facing.eulerAngles.y, 0f);
            // The shipped front axle is 0.5635 m ahead of centre, the box is
            // 0.69 m. Include skin and a small allowance for a pitched chassis.
            tread = origin - yaw * Vector3.forward * probe;
            tipped = facing;
            if (here.FreshHitCount != 4
                || !PayloadCartGroundSampler.TrySampleCartGround(transform, tread, facing, _groundSampleState, out var there)
                || there.FreshHitCount != 4 || PayloadCartMotionMath.IsLedgeAhead(here.Wheels, true, there.Wheels, probe))
                return false;
            float rise = there.SupportY + FollowHeight - origin.y;
            float front = there.FrontLeftY - here.FrontLeftY;
            float rear = there.RearLeftY - here.RearLeftY;
            if (rise < .035f || rise > PayloadCartMotionMath.StepHeight
                || !PayloadCartMotionMath.StepPair(front, there.FrontRightY - here.FrontRightY)
                    && !PayloadCartMotionMath.StepPair(rear, there.RearRightY - here.RearRightY))
                return false;
            tread.y += rise;
            tipped = GroundRotation(yaw, there);
            Vector3 up = origin + Vector3.up * rise;
            // At a flush tread, PhysX can report a zero-distance hit in every
            // direction even though both end poses pass OverlapBox. Sweep back
            // down from the clear upper pose to prove the same lift corridor.
            if (!MotionPoseClear(origin, facing) || !MotionPoseClear(up, facing)) return false;
            int hits = Physics.BoxCastNonAlloc(up + facing * MotionCenter, MotionHalfExtents, Vector3.down,
                _motionHits, facing, rise, MotionMask, QueryTriggerInteraction.Ignore);
            if (hits == _motionHits.Length) return false;
            for (int i = 0; i < hits; i++)
                if (_motionHits[i].distance < rise - .002f && !IgnoreMotionCollider(_motionHits[i].collider)) return false;
            return Quaternion.Angle(ResolveMotionRotation(up, facing, tipped), tipped) < .1f
                && (SweepMotion(up, tread - up, tipped) - tread).sqrMagnitude <= .000004f
                && MotionPoseClear(tread, tipped) && CrewClearOfCart(tread, tipped, _drivePlayer)
                && HandlePathClear(DriverHandlePosition, HandleFeet(tread, tipped));
        }

        // Retry only the short track just driven. Recheck the entire swept lane,
        // since a door or a teammate may now occupy it. No remembered pose survives
        // a handle change, hop, portal crossing or reset.
        private bool TryBackOut(PayloadCartGroundSampler.GroundSample here, Vector3 origin, Quaternion facing,
            float driveTarget, out Vector3 position, out Quaternion rotation)
        {
            position = origin;
            rotation = facing;
            Vector3 delta = Vector3.ProjectOnPlane(_backOutPose.position - origin, Vector3.up);
            Vector3 reverse = Quaternion.Euler(0f, facing.eulerAngles.y, 0f) * Vector3.forward * Mathf.Sign(driveTarget);
            if (!PayloadCartMotionMath.CanBackOut(_unstickStalledFor, Time.fixedTime - _backOutTime,
                delta.magnitude, Vector3.Dot(delta, reverse), Mathf.DeltaAngle(facing.eulerAngles.y, _backOutPose.rotation.eulerAngles.y)))
                return false;
            int steps = Mathf.CeilToInt(Mathf.Max(delta.magnitude / .075f,
                Quaternion.Angle(facing, _backOutPose.rotation) / 3f));
            for (int i = 1; i <= steps; i++)
            {
                float t = i / (float)steps;
                var next = origin + delta * t;
                next.y = position.y;
                var turn = Quaternion.Slerp(facing, _backOutPose.rotation, t);
                if (!PayloadCartGroundSampler.TrySampleCartGround(transform, next, turn, _groundSampleState, out var support)
                    || support.FreshHitCount < 4
                    || PayloadCartMotionMath.IsLedgeAhead(here.Wheels, true, support.Wheels, (next - position).magnitude))
                    return false;
                next.y = support.SupportY + FollowHeight;
                turn = GroundRotation(Quaternion.Euler(0f, turn.eulerAngles.y, 0f), support);
                if (Mathf.Abs(next.y - position.y) > .12f || !MotionPoseClear(position, turn) || !MotionPoseClear(next, turn)
                    || !CrewClearOfCart(next, turn, _drivePlayer)
                    || (SweepMotion(position, next - position, turn) - next).sqrMagnitude > .000004f)
                    return false;
                Vector3 grip = HandleFeet(next, turn);
                if (!HandlePathClear(HandleFeet(position, rotation), grip)
                    || !Physics.Raycast(grip + Vector3.up * .35f, Vector3.down, .7f, MotionMask, QueryTriggerInteraction.Ignore))
                    return false;
                position = next;
                rotation = turn;
                here = support;
            }
            return true;
        }

        private static Vector3 HandleFeet(Vector3 position, Quaternion rotation)
            => position + Quaternion.Euler(0f, rotation.eulerAngles.y, 0f) * Vector3.forward * FollowDistance - Vector3.up * FollowHeight;

        /// <summary>
        /// The unstick nudge for a player-held cart, run after its motor step. A cart driven for
        /// <see cref="UnstickInterval"/> without moving, or whose pose overlaps geometry, gets at most
        /// one bounded nudge per interval: an overlapping cart is moved out (<see cref="TryLeaveOverlap"/>),
        /// a stalled one takes the first candidate that lets its drive reach further
        /// (<see cref="TryFreeDrive"/>). Every move is a swept box cast, every turn goes through
        /// <see cref="ResolveMotionRotation"/>, and a pose that loses a wheel or drops past the ledge
        /// rule is refused. A cart no nudge frees says why once (<see cref="LogUnstickRefusal"/>)
        /// until it moves again.
        /// </summary>
        private void TickUnstickServer(float driveTarget, float travelled, float dt)
        {
            _unstickCooldown -= dt;
            bool driving = _driveRequested && Mathf.Abs(driveTarget) >= UnstickDriveSpeed;
            bool moved = travelled >= UnstickStallSpeed * dt;
            _unstickStalledFor = driving && !moved ? _unstickStalledFor + dt : 0f;
            if (moved)
            {
                _unstickRefusalLogged = false;
                if (_motionGrounded && (_trailHeadTime < 0f || (transform.position - _trailHead.position).sqrMagnitude >= .04f))
                {
                    _backOutPose = _trailHead;
                    _backOutTime = _trailHeadTime;
                    _trailHead = new Pose(transform.position, transform.rotation);
                    _trailHeadTime = Time.fixedTime;
                }
            }
            if (_unstickCooldown > 0f)
                return;
            _unstickCooldown = UnstickInterval;
            Vector3 position = transform.position;
            Quaternion rotation = transform.rotation;
            bool overlapping = !MotionPoseClear(position, rotation);
            Collider blocker = _motionBlocker;
            if ((!overlapping && _unstickStalledFor < UnstickInterval)
                || !PayloadCartGroundSampler.TrySampleCartGround(transform, _groundSampleState, out var here))
                return;
            Vector3 freed = position;
            Quaternion turned = rotation;
            string nudge = overlapping
                ? TryLeaveOverlap(here, position, rotation, out freed)
                : TryFreeDrive(here, position, rotation, Mathf.Sign(driveTarget), out freed, out turned);
            if (nudge == null && !overlapping && _backOutTime >= 0f
                && TryBackOut(here, position, rotation, driveTarget, out freed, out turned))
            {
                nudge = "reverse to last clear approach";
                _motionVelocity = Vector3.zero;
                _driveCarrySpeed = 0f;
                _trailHeadTime = _backOutTime = -1f;
            }
            if (nudge == null)
            {
                if (BlacksiteDiagnostics.Enabled && !_unstickRefusalLogged)
                    LogUnstickRefusal(position, rotation, overlapping, blocker);
                return;
            }
            transform.SetPositionAndRotation(freed, turned);
            _unstickStalledFor = 0f;
            _unstickRefusalLogged = false;
            if (BlacksiteDiagnostics.Enabled)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Payload.Motion] Unstick: {nudge} by {Vector3.Distance(position, freed):0.000}m and {Quaternion.Angle(rotation, turned):0.0}deg against '{(blocker != null ? blocker.name : "unknown")}' (client={AttachedClientId}).");
        }

        /// <summary>
        /// The diagnostic line for a held cart no nudge could free: whether its box overlaps
        /// geometry, each collider it overlaps with the separating push and why the push and the
        /// back-out were refused, or, for a stall, the last collider a sweep met and how far the
        /// best candidate let the drive reach against the reach it needed.
        /// </summary>
        private void LogUnstickRefusal(Vector3 position, Quaternion rotation, bool overlapping, Collider blocker)
        {
            _unstickRefusalLogged = true;
            var line = new StringBuilder("[MoonContracts.Payload.Motion] Unstick: refused, overlap=").Append(overlapping ? "yes" : "no");
            if (overlapping)
            {
                int contacts = CollectUnstickContacts(position, rotation);
                line.Append(", contacts=").Append(contacts < 0 ? "more than the buffer holds" : string.Empty);
                for (int i = 0; i < contacts; i++)
                    line.Append(i > 0 ? "; " : string.Empty).Append(UnstickColliderLabel(_unstickContacts[i]));
                float depth = ContactPenetration(position, rotation, Mathf.Max(contacts, 0), out Vector3 push);
                line.Append($", depth={depth:0.000}m, push={push.ToString("0.000")}, depenetrate: {_unstickPushRefusal}, back-out: {_unstickBackOutRefusal ?? "not tried"}");
            }
            else
            {
                float needed = _unstickStalledReach + UnstickMinimumGain;
                line.Append($", blocker={UnstickColliderLabel(blocker)}, drive reach {_unstickStalledReach:0.000}m, best candidate {_unstickBestReach:0.000}m of {needed:0.000}m needed")
                    .Append(_unstickBestReach > needed ? ", the further-reaching candidate loses wheel support" : string.Empty);
            }
            ContractsBootstrap.Log?.LogInfo(line.Append($" (client={AttachedClientId}).").ToString());
        }

        private static string UnstickColliderLabel(Collider collider) => collider == null ? "unknown"
            : $"'{collider.name}' layer {collider.gameObject.layer} {BlacksiteDiagnosticFormat.Path(collider.transform)}";

        /// <summary>
        /// The stall candidates in order, the first that lets the drive reach further wins: a yaw
        /// toward the steer input, a sideways shift to whichever side reaches further, and a back-off
        /// with that yaw. Reach is measured along the drive from the stalled pose with the sweep that
        /// moves the cart, so a flat wall, which no candidate gets past, is never nudged along.
        /// </summary>
        private string TryFreeDrive(in PayloadCartGroundSampler.GroundSample here, Vector3 position, Quaternion rotation,
            float direction, out Vector3 freed, out Quaternion turned)
        {
            freed = position;
            turned = rotation;
            Vector3 forward = -(Quaternion.Euler(0f, rotation.eulerAngles.y, 0f) * Vector3.forward);
            Vector3 travel = forward * direction;
            _unstickStalledReach = DriveReach(position, position, rotation, travel);
            _unstickBestReach = _unstickStalledReach;
            float best = _unstickStalledReach + UnstickMinimumGain;
            Quaternion steered = Quaternion.Euler(0f, Mathf.Sign(_driveSteer) * UnstickYawDegrees, 0f) * rotation;
            if (_driveSteer != 0f && TakeIfFreer(here, position, position, ResolveMotionRotation(position, rotation, steered),
                    travel, ref best, ref freed, ref turned))
                return "yaw";
            Vector3 shift = new Vector3(forward.z, 0f, -forward.x) * UnstickShiftMetres;
            bool shifted = TakeIfFreer(here, position, SweepMotion(position, shift, rotation), rotation, travel, ref best, ref freed, ref turned);
            shifted |= TakeIfFreer(here, position, SweepMotion(position, -shift, rotation), rotation, travel, ref best, ref freed, ref turned);
            if (shifted)
                return "shift";
            if (_driveSteer == 0f)
                return null;
            Vector3 backed = SweepMotion(position, -travel * UnstickShiftMetres, rotation);
            return TakeIfFreer(here, position, backed, ResolveMotionRotation(backed, rotation, steered), travel, ref best, ref freed, ref turned)
                ? "back-off and yaw" : null;
        }

        /// <summary>
        /// Keeps a candidate pose when the drive reaches further from it than <paramref name="best"/>
        /// and it stands on wheels the ledge rule accepts, and records the furthest reach offered.
        /// </summary>
        private bool TakeIfFreer(in PayloadCartGroundSampler.GroundSample here, Vector3 origin, Vector3 candidate,
            Quaternion candidateRotation, Vector3 travel, ref float best, ref Vector3 freed, ref Quaternion turned)
        {
            float reach = DriveReach(origin, candidate, candidateRotation, travel);
            _unstickBestReach = Mathf.Max(_unstickBestReach, reach);
            if (reach <= best || !UnstickPoseSupported(here, candidate, candidateRotation)
                || !CrewClearOfCart(candidate, candidateRotation, _drivePlayer)
                || !HandlePathClear(DriverHandlePosition, HandleFeet(candidate, candidateRotation)))
                return false;
            best = reach;
            freed = candidate;
            turned = candidateRotation;
            return true;
        }

        /// <summary>How far along <paramref name="travel"/>, measured from <paramref name="origin"/>, the drive's sweep reaches from a pose.</summary>
        private float DriveReach(Vector3 origin, Vector3 position, Quaternion rotation, Vector3 travel)
            => Vector3.Dot(SweepMotion(position, travel * UnstickProbeMetres, rotation) - origin, travel);

        /// <summary>Whether a nudged pose stands on its wheels without losing one the ledge rule keeps, measured from the current pose.</summary>
        private bool UnstickPoseSupported(in PayloadCartGroundSampler.GroundSample here, Vector3 position, Quaternion rotation)
            => PayloadCartGroundSampler.TrySampleCartGround(transform, position, rotation, _groundSampleState, out var there)
                && PayloadCartMotionMath.CanGround(there.FreshMask, position.y, there.SupportY + FollowHeight, true)
                && !PayloadCartMotionMath.IsLedgeAhead(here.Wheels, true, there.Wheels,
                    Vector3.ProjectOnPlane(position - transform.position, Vector3.up).magnitude);

        /// <summary>
        /// Moves an overlapping cart out by the first of two moves whose end it may take
        /// (<see cref="OverlapMoveRefusal"/>): the summed minimum translation that separates its
        /// motion box from each collider it overlaps (<see cref="Physics.ComputePenetration"/>), never
        /// downward, by that depth plus the sweep skin and at most <see cref="UnstickShiftMetres"/>;
        /// then, for a box wedged under something that push cannot lift it from, a back-out of
        /// <see cref="UnstickShiftMetres"/> along the cart's own reverse axis, re-seated on its
        /// wheels' support there. Each move is one box cast that passes only the colliders the box
        /// starts inside, so it never enters another. Null when both are refused, with the reasons
        /// kept for <see cref="LogUnstickRefusal"/>.
        /// </summary>
        private string TryLeaveOverlap(in PayloadCartGroundSampler.GroundSample here, Vector3 position, Quaternion rotation, out Vector3 freed)
        {
            freed = position;
            _unstickBackOutRefusal = null;
            int contacts = CollectUnstickContacts(position, rotation);
            if (contacts <= 0)
            {
                _unstickPushRefusal = contacts == 0 ? "no overlapped collider" : "too many colliders";
                return null;
            }
            float depth = ContactPenetration(position, rotation, contacts, out Vector3 push, out bool hasNonConvexContact);
            push.y = Mathf.Max(0f, push.y);
            if (!(depth > 0f))
                _unstickPushRefusal = hasNonConvexContact ? "non-convex contact" : "no penetration depth";
            else if (push.sqrMagnitude < 1e-8f)
                _unstickPushRefusal = "the push points down";
            else
            {
                freed = SweepOutOfContacts(position,
                    push.normalized * Mathf.Min(push.magnitude + MotionSkin, UnstickShiftMetres), rotation, contacts);
                _unstickPushRefusal = OverlapMoveRefusal(here, position, freed, rotation, contacts, depth, hasNonConvexContact, isBackOut: false);
                if (_unstickPushRefusal == null)
                    return "depenetrate";
            }
            Vector3 backOut = position + Quaternion.Euler(0f, rotation.eulerAngles.y, 0f) * Vector3.forward * UnstickShiftMetres;
            if (!PayloadCartGroundSampler.TrySampleCartGround(transform, backOut, rotation, _groundSampleState, out var behind))
                _unstickBackOutRefusal = "no ground behind";
            else
            {
                backOut.y = behind.SupportY + FollowHeight;
                freed = SweepOutOfContacts(position, backOut - position, rotation, contacts);
                _unstickBackOutRefusal = OverlapMoveRefusal(here, position, freed, rotation, contacts, depth, hasNonConvexContact, isBackOut: true);
                if (_unstickBackOutRefusal == null)
                    return "back-out";
            }
            freed = position;
            return null;
        }

        /// <summary>
        /// Why an overlapping cart may not take a moved pose, or null when it may: the move must be
        /// real, the pose must stand on wheels the ledge rule keeps, and it must be clear, or overlap
        /// nothing new with strictly less total penetration than <paramref name="depth"/>. When the
        /// overlap includes a non-convex <see cref="MeshCollider"/> (whose penetration PhysX cannot
        /// measure), a real back-out step that enters no new colliders is accepted so multi-step
        /// escape nudges can pull free.
        /// </summary>
        private string OverlapMoveRefusal(in PayloadCartGroundSampler.GroundSample here, Vector3 position, Vector3 candidate,
            Quaternion rotation, int contacts, float depth, bool hasNonConvexContact, bool isBackOut)
        {
            if ((candidate - position).sqrMagnitude < 1e-8f)
                return "no room";
            if (!UnstickPoseSupported(here, candidate, rotation))
                return "it loses wheel support";
            if (MotionPoseClear(candidate, rotation))
                return null;
            if (!OverlapsOnlyContacts(candidate, rotation, contacts))
                return "it ends no clearer";
            if (ContactPenetration(candidate, rotation, contacts, out _, out _) < depth - .001f)
                return null;
            if (hasNonConvexContact && depth <= 0f && isBackOut)
                return null;
            return "it ends no clearer";
        }

        /// <summary>The colliders the motion box overlaps at a pose, written to _unstickContacts; -1 when a buffer is full.</summary>
        private int CollectUnstickContacts(Vector3 position, Quaternion rotation)
        {
            int count = Physics.OverlapBoxNonAlloc(position + rotation * MotionCenter, MotionHalfExtents, _motionOverlaps,
                rotation, MotionMask, QueryTriggerInteraction.Ignore);
            if (count == _motionOverlaps.Length)
                return -1;
            int contacts = 0;
            for (int i = 0; i < count; i++)
            {
                if (IgnoreMotionCollider(_motionOverlaps[i]))
                    continue;
                if (contacts == _unstickContacts.Length)
                    return -1;
                _unstickContacts[contacts++] = _motionOverlaps[i];
            }
            return contacts;
        }

        /// <summary>Whether everything the motion box overlaps at a pose is one of the first <paramref name="contacts"/> collected colliders.</summary>
        private bool OverlapsOnlyContacts(Vector3 position, Quaternion rotation, int contacts)
        {
            int count = Physics.OverlapBoxNonAlloc(position + rotation * MotionCenter, MotionHalfExtents, _motionOverlaps,
                rotation, MotionMask, QueryTriggerInteraction.Ignore);
            if (count == _motionOverlaps.Length)
                return false;
            for (int i = 0; i < count; i++)
                if (!IgnoreMotionCollider(_motionOverlaps[i]) && !IsUnstickContact(_motionOverlaps[i], contacts))
                    return false;
            return true;
        }

        private bool IsUnstickContact(Collider collider, int contacts)
        {
            for (int i = 0; i < contacts; i++)
                if (ReferenceEquals(_unstickContacts[i], collider))
                    return true;
            return false;
        }

        private float ContactPenetration(Vector3 position, Quaternion rotation, int contacts, out Vector3 push)
            => ContactPenetration(position, rotation, contacts, out push, out _);

        /// <summary>The motion box's total penetration into the collected colliders at a pose, and the summed push that separates it.</summary>
        private float ContactPenetration(Vector3 position, Quaternion rotation, int contacts, out Vector3 push, out bool hasNonConvexContact)
        {
            push = Vector3.zero;
            hasNonConvexContact = false;
            float depth = 0f;
            BoxCollider probe = MotionProbe;
            for (int i = 0; i < contacts; i++)
            {
                Collider contact = _unstickContacts[i];
                if (contact == null)
                    continue;
                // NEW-07: PhysX ComputePenetration does not support non-convex MeshColliders
                // (terrain/ship/props) and returns false with a runtime warning.
                if (contact is MeshCollider mesh && !mesh.convex)
                {
                    hasNonConvexContact = true;
                    continue;
                }
                if (Physics.ComputePenetration(probe, position, rotation, contact,
                        contact.transform.position, contact.transform.rotation, out Vector3 direction, out float distance))
                {
                    push += direction * distance;
                    depth += distance;
                }
            }
            return depth;
        }

        /// <summary>
        /// One straight box cast, short of anything it meets by the sweep skin, that passes the
        /// collected colliders the box starts inside: the only translation an overlapping cart's nudge makes.
        /// </summary>
        private Vector3 SweepOutOfContacts(Vector3 position, Vector3 movement, Quaternion rotation, int contacts)
        {
            float distance = movement.magnitude;
            Vector3 direction = movement / distance;
            int count = Physics.BoxCastNonAlloc(position + rotation * MotionCenter, MotionHalfExtents, direction, _motionHits,
                rotation, distance + MotionSkin, MotionMask, QueryTriggerInteraction.Ignore);
            if (count == _motionHits.Length)
                return position;
            float closest = distance + MotionSkin;
            for (int i = 0; i < count; i++)
            {
                Collider hit = _motionHits[i].collider;
                if (IgnoreMotionCollider(hit) || (_motionHits[i].distance <= 0f && IsUnstickContact(hit, contacts)))
                    continue;
                closest = Mathf.Min(closest, _motionHits[i].distance);
            }
            return position + direction * Mathf.Clamp(closest - MotionSkin, 0f, distance);
        }

        /// <summary>
        /// The motion box as a collider for <see cref="Physics.ComputePenetration"/>: a hidden trigger
        /// on Ignore Raycast, parked far below the world, so no query or contact meets it.
        /// </summary>
        private static BoxCollider MotionProbe
        {
            get
            {
                if (s_motionProbe != null)
                    return s_motionProbe;
                var probe = new GameObject("PayloadCartMotionProbe") { hideFlags = HideFlags.HideAndDontSave };
                probe.layer = 2;
                probe.transform.position = new Vector3(0f, -100000f, 0f);
                s_motionProbe = probe.AddComponent<BoxCollider>();
                s_motionProbe.center = MotionCenter;
                s_motionProbe.size = MotionHalfExtents * 2f;
                s_motionProbe.isTrigger = true;
                return s_motionProbe;
            }
        }
    }
}
