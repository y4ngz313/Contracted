using System;
using UnityEngine;

using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        // The facing the executed order asks for and when; the brain's SquadOrder
        // continuation re-asks it every frame, since a single ask lapses on a body still settling.
        private enum OrderFacing : byte { None, Dwell, Response, Arrival }
        private OrderFacing _orderFacing;
        private BlacksiteMemberOrder _orderFacingOrder;

        /// <summary>
        /// True when this order left the member under way - it produced a movement
        /// request that was Issued or Unchanged (the goal it asked for is the one the legs already
        /// have), or it handed motion to a traversal motor. False on every other path: a dropped
        /// request, a refused route, and the paths that deliberately make no request at
        /// all (the deployment or stimulus hold, a boarded member).
        ///
        /// It is the order's MOTION verdict, not "did this behaviour consume the decision"; the two
        /// are not the same question and the behaviour loop's `handled` is not gated on it.
        /// See the note at BlacksiteSoldierAI.Behaviour.cs for why.
        /// </summary>
        private bool ExecuteSquadOrder(
            BlacksiteSquadDirector director,
            BlacksiteMemberOrder memberOrder)
        {
            // The idle state is cleared by an order that actually moved the legs, and by nothing
            // else: clearing it on every execution would reset _holdingSince on every think, so the
            // hold-without-order four-second re-site could never arm.
            var motion = Navigator.Motion;
            long verdictsBefore = motion.VerdictSeq;
            bool handled = ExecuteSquadOrderCore(director, memberOrder);
            if (motion.VerdictSeq != verdictsBefore
                && (motion.LastOutcome == BlacksiteMotionOutcome.Moving
                    || motion.LastOutcome == BlacksiteMotionOutcome.Arrived))
                ClearIdleAction();
            return handled;
        }

        private bool ExecuteSquadOrderCore(
            BlacksiteSquadDirector director,
            BlacksiteMemberOrder memberOrder)
        {
            // One owner of movement. The order's reach contract is (re-)applied here on
            // every execution and released the moment an order without one is issued, so no
            // interaction, hold or cancellation can leave a stale approach behind. The frame stamp
            // tells CommitBehaviour that this decision did execute an order.
            _approachOrderFrame = Time.frameCount;
            _orderFacing = OrderFacing.None;
            // The squad's chosen door, cached for the survivor exit and the jester flight.
            SyncEntranceFromDirector(director);
            if (!memberOrder.HasDutyKind || memberOrder.DutyKind != BlacksiteJobKind.Guard)
                Navigator.EndPatrolAlert();
            // The executed order's declared pace is what the speed reads (CurrentPace).
            if (_orderPace != memberOrder.Pace)
            {
                _orderPace = memberOrder.Pace;
                if (BlacksiteDiagnostics.Enabled)
                    BlacksiteDiagnostics.Log("Member",
                        $"member={_index}, pace={_orderPace}, current={CurrentPace}, speed={BlacksitePatrolPolicy.AgentSpeed(CurrentPace):0.00}.");
            }
            // The order's own tolerance is the third value of the navigator's arrival
            // contract. Recording it here, beside the approach profile, keeps one owner for all
            // three: the duty board, the stall classifier and the motion monitor read the navigator.
            Navigator.RecordOrderArrivalTolerance(memberOrder.ArrivalTolerance);
            if (memberOrder.Approach.HasValue) Navigator.ApplyApproachProfile(memberOrder.Approach);
            else Navigator.ReleaseApproachProfile();
            if (memberOrder.IsPlayerResponse && !_playerResponseInterrupt)
                _interactionCoordinator?.Interrupt("reported player contact");
            _playerResponseInterrupt = memberOrder.IsPlayerResponse;
            BlacksiteSquadOrderKind kind = memberOrder.SquadOrder.Kind;
            if (BlacksiteDiagnostics.Enabled
                && (!_diagnosticOrderInitialized
                    || _lastDiagnosticOrderKind != kind
                    || _lastDiagnosticFormation != memberOrder.SquadOrder.Formation
                    || _lastDiagnosticInteractionOperator != memberOrder.IsInteractionOperator))
            {
                _diagnosticOrderInitialized = true;
                _lastDiagnosticOrderKind = kind;
                _lastDiagnosticFormation = memberOrder.SquadOrder.Formation;
                _lastDiagnosticInteractionOperator = memberOrder.IsInteractionOperator;
                BlacksiteDiagnostics.Log(
                    "Member",
                    $"member={_index}, role={_tacticalRole}, slot={FormationSlot}, order={kind}, formation={memberOrder.SquadOrder.Formation}, operator={memberOrder.IsInteractionOperator}, destination={memberOrder.Destination}.");
            }
            if (memberOrder.IsPlayerResponse)
            {
                // Toward the observed player; a contact in the other world is a goal
                // there, walked from outside along the landing corridor to its end, and the route
                // crosses. This must not set the extraction/boarding latch or sample a hidden player.
                _extractingToShip = false;
                bool across = memberOrder.TargetOutside != isOutside;
                var response = isOutside && across
                    ? Navigator.SetCrossingDestination(memberOrder.Destination, memberOrder.IssuerTag)
                    : SetDestinationThrottled(memberOrder.Destination, issuer: memberOrder.IssuerTag);
                if (!across) SetOrderFacing(OrderFacing.Response, memberOrder);
                return response.MotionUnderway();
            }
            if (kind == BlacksiteSquadOrderKind.Extract
                || kind == BlacksiteSquadOrderKind.Board)
            {
                // -> the extraction route reports its own verdict, path by path.
                return UpdateExtractionRoute(director, memberOrder);
            }

            _extractingToShip = false;
            // A dwell (the deployment stagger, a stimulus flinch, a door pause, a combat
            // action or a ladder queue) holds the member; the order faces and waits it out.
            if (Navigator.InDwell)
            {
                SetOrderFacing(OrderFacing.Dwell, memberOrder);
                // `handled` means "this behaviour owns this tick", not "the
                // legs moved". The order IS holding this member, on purpose; reporting false would
                // drop it into HoldWithoutOrder, which is the opposite of what the hold asked for.
                return true;
            }

            // A Follow is walked by the navigator's Follow request, whose goal is
            // re-derived from the live anchor on every path refresh. An anchor in the
            // other world ends the follow at a plain goal there, and the route crosses.
            if (TryGetMission(out BlacksiteRetrievalMissionController followMission)
                && followMission.Objectives != null
                && followMission.Objectives.Planner.TryGetFollowOrder(NetworkObjectId, out var follow))
                return Navigator.RequestFollow(follow.Follow, memberOrder.IssuerTag).MotionUnderway();

            // Heading into the facility the order walks the corridor; a goal inside
            // (BlacksiteSquadPlanner.GoalOutside) walks it to its end and the route takes the doorway.
            if (director.MemberRequiresInteriorTraversal(this))
            {
                bool goalOutside = BlacksiteObjectiveManifestController.BlacksiteSquadPlanner.GoalOutside(memberOrder, out bool known);
                return (known && goalOutside != isOutside
                    ? Navigator.SetCrossingDestination(memberOrder.Destination, memberOrder.IssuerTag)
                    : Navigator.SetDestinationThrottled(memberOrder.Destination, groundRouteOutbound: true,
                        issuer: memberOrder.IssuerTag)).MotionUnderway();
            }

            if ((kind == BlacksiteSquadOrderKind.OverrideObjective
                    || kind == BlacksiteSquadOrderKind.InspectObjective
                    || kind == BlacksiteSquadOrderKind.ApproachObjective)
                && memberOrder.IsInteractionOperator
                && TryGetMission(out BlacksiteRetrievalMissionController mission)
                && _interactionCoordinator != null
                && _interactionCoordinator.TryGetMissionObjectiveDestination(
                    mission,
                    out Vector3 objectiveDestination))
            {
                var objective = SetDestinationThrottled(objectiveDestination, issuer: memberOrder.IssuerTag);
                return objective.MotionUnderway();
            }

            var ordered = SetDestinationThrottled(memberOrder.Destination, issuer: memberOrder.IssuerTag);
            SetOrderFacing(OrderFacing.Arrival, memberOrder);
            return ordered.MotionUnderway();
        }

        private void SetOrderFacing(OrderFacing facing, in BlacksiteMemberOrder order)
        {
            _orderFacing = facing;
            _orderFacingOrder = order;
            ContinueOrderFacing();
        }

        // The committed order's facing, on its decision and every frame after it.
        internal void ContinueOrderFacing()
        {
            switch (_orderFacing)
            {
                case OrderFacing.Dwell:
                    if (Navigator.InDwell) FaceHoldPoint(_orderFacingOrder.PreferredFacing);
                    break;
                case OrderFacing.Response:
                    if (HorizontalDistance(transform.position, _orderFacingOrder.Destination) <= _orderFacingOrder.ArrivalTolerance)
                        FaceHoldPoint(_orderFacingOrder.PreferredFacing);
                    break;
                case OrderFacing.Arrival:
                    if (HorizontalDistance(transform.position, _orderFacingOrder.Destination) > _orderFacingOrder.ArrivalTolerance)
                    {
                        _hasPatrolLook = false;
                        break;
                    }
                    // A patrol leg's arrival look is the one deliberate turn
                    // (PatrolLookPoint), not a snap to the outward the order carries.
                    // A device's facing (RequiresFacing) is an interaction, not a hold.
                    if (_orderFacingOrder.Approach.RequiresFacing)
                        FacePoint(_orderFacingOrder.Approach.FacingPoint);
                    else
                        FaceHoldPoint(_orderFacingOrder.HasDutyKind && _orderFacingOrder.DutyKind == BlacksiteJobKind.Guard && IsShipGuard && isOutside
                            ? PatrolLookPoint(_orderFacingOrder.Destination, _orderFacingOrder.PreferredFacing)
                            : _orderFacingOrder.PreferredFacing);
                    break;
            }
        }

        // A held look faces the room, never a surface within ClearLookMetres. Asked every
        // frame, so it is resolved once per asked point and stance (PatrolLookPoint's latch tolerance).
        private bool _holdLookClear;
        private Vector3 _holdLookFor = Vector3.positiveInfinity, _holdLookFrom, _holdLook;

        private void FaceHoldPoint(Vector3 point)
        {
            if (HorizontalDistance(_holdLookFor, point) > BlacksiteArrivalPolicy.MinDestinationChange
                || HorizontalDistance(_holdLookFrom, transform.position) > BlacksiteArrivalPolicy.MinDestinationChange)
            {
                _holdLookFor = _holdLook = point; _holdLookFrom = transform.position;
                _holdLookClear = BlacksiteIdlePolicy.IsClearLook(LookClearance(point - transform.position))
                    || TryRoomSideLook(point, out _holdLook);
            }
            if (_holdLookClear) FacePoint(_holdLook);
        }

        /// <summary>
        /// The same motion verdict as <see cref="ExecuteSquadOrder"/>, which returns this
        /// value unchanged for an Extract or Board order.
        /// </summary>
        private bool UpdateExtractionRoute(
            BlacksiteSquadDirector director,
            BlacksiteMemberOrder memberOrder)
        {
            // Aboard already. There is nothing to walk, and a boarded member
            // that reported false would fall through to HoldWithoutOrder and walk back off the ship.
            if (_boardedShip)
                return true;

            _extractingToShip = true;
            // The executor walks the PLANNER's goal in both worlds and never a point of its
            // own: the Board order's passage link start or an Extract order's delivery
            // point. From inside, the route crosses on the way; the corridor below is
            // an outside walk only.
            Vector3 destination = memberOrder.Destination;
            var walk = Navigator.SetDestinationThrottled(destination, groundRouteOutbound: false, issuer: memberOrder.IssuerTag);
            // An Extract order outside is a delivery walk (the witness escort's deck point,
            // a carrier's delivery point); it boards nobody. A Board order boards by the board
            // crossing from the link start: arrived is path-true and on the link start's storey,
            // so a member on the deck above the rope foot or the ladder mount is not there.
            if (memberOrder.SquadOrder.Kind != BlacksiteSquadOrderKind.Board
                || !Navigator.HasArrived(destination)
                || Mathf.Abs(transform.position.y - destination.y) > BlacksiteNavigator.VerticalReboundMetres)
            {
                _boardingRefusal = _boardingRefusalReported = null;
                return walk.MotionUnderway();
            }

            // -> the director refused the boarding this tick; the walk above still stands.
            if (!director.NotifyMemberBoarded(this, out string refusal))
            {
                NoteBoardingRefusal(refusal);
                return walk.MotionUnderway(); // ends on every living member aboard or on every unboarded member stranded (no route, no session)
            }

            _boardingRefusal = _boardingRefusalReported = null;
            // -> the board crossing is asked for: the motor tick begins it (or it waits its FIFO turn
            // in the ship-queue dwell here); its completion is the boarding (CompleteBoardCrossingServer).
            if (TryGetMission(out var mission) && mission.Objectives != null)
                Navigator.TryBoardShip(mission.Objectives.Ship);
            return true;
        }

        /// <summary>
        /// Host-only. The completed board crossing - the one place a member boards. First
        /// the custody event (the manifest loads what this member carries up: his witness, his
        /// prop), then the boarding gate; accepted, he is aboard on his reserved seat, refused, he
        /// stands on the deck unboarded and his Board goal walks him off and back up.
        /// <see cref="CancelExtractionToRecoverDrive"/> stays the un-board.
        /// </summary>
        internal void CompleteBoardCrossingServer()
        {
            if (!IsServerAuthority() || isEnemyDead || _boardedShip || !TryGetMission(out var mission)) return;
            mission.Objectives?.LoadCarriedByBoardCrossingServer(this);
            var director = mission.SquadDirector;
            if (director == null) return;
            if (!director.NotifyMemberBoarded(this, out string refusal))
            {
                NoteBoardingRefusal(refusal);
                return;
            }
            _boardingRefusal = _boardingRefusalReported = null;
            _boardedShip = true;
            // A plain request, so the lock and cap let one or two of six boardings speak.
            AnnounceBoarded();
            Navigator.ClearPath();
            // The retained contact goes with the body. A boarded actor that kept one
            // reported Ready combat over a target its aim layer was forbidden to face.
            _combatController?.HoldFireForTravel();
            // Boarding is only tracked server-side, so the replicated pose flags carry it to
            // every peer; the local apply keeps the host frame-accurate.
            if (_poseFlags.Value != (byte)(_poseFlags.Value | BoardedPoseFlag))
                _poseFlags.Value |= BoardedPoseFlag;
            ApplyBoardedVisualState(true);
        }

        // One line per change of reason, rate-limited per member on the squad-motion
        // cadence; a change caught by the limit is printed on the next refused tick past it.
        private void NoteBoardingRefusal(string refusal)
        {
            _boardingRefusal = refusal;
            _boardingRefusalDecision = Brain.Decisions;
            if (refusal == _boardingRefusalReported || Time.time < _nextBoardingRefusalLog) return;
            _boardingRefusalReported = refusal;
            _nextBoardingRefusalLog = Time.time + BlacksiteObjectivePolicy.SquadMoveSampleSeconds;
            BlacksiteDiagnostics.Log("Extraction", $"member={MemberIndex}, boarding refused, reason={refusal}");
        }

        private bool IsEntranceTransitionActive()
        {
            return (_interactionCoordinator != null
                    && _interactionCoordinator.ActiveKind == BlacksiteInteractionKind.Entrance)
                || (_entranceSettleLogPending && Time.time < _entranceSettleUntil);
        }

        /// <summary>
        /// Members keep their start-of-mission copies of the door and compare the
        /// director's generation counter on every order they execute, so the director's republished
        /// door moves the whole squad without turning every field read into a director lookup.
        /// </summary>
        private void SyncEntranceFromDirector(BlacksiteSquadDirector director)
        {
            if (director == null || _entranceGeneration == director.EntranceGeneration)
                return;
            _entranceGeneration = director.EntranceGeneration;
            _outsideMainEntrance = director.OutsideMainEntrance;
            _insideMainEntrance = director.InsideMainEntrance;
            _chosenEntranceId = director.ChosenEntranceId;
        }

        private void BeginEntranceSettlePause(string reason)
        {
            PauseForDoorInteraction(EntrancePostTeleportSettleSeconds);
            _entranceSettleUntil = Time.time + EntrancePostTeleportSettleSeconds;
            _entranceSettleLogPending = true;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Soldier {_index} entrance settle start. reason={reason}, hold={EntrancePostTeleportSettleSeconds:0.00}s, position={transform.position}.");
        }

        private void MaybeLogEntranceSettleComplete()
        {
            if (!_entranceSettleLogPending || Time.time < _entranceSettleUntil)
                return;

            _entranceSettleLogPending = false;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Soldier {_index} entrance settle end. position={transform.position}.");
        }

        private void BeginInteriorSweepAfterEntrance(string reason)
        {
            // Clearing the facility threshold is one of the two facts that can never
            // happen to a squad that is going nowhere, so it is what re-earns the right to claim the
            // sector is secure. Idempotent by the flag below - this only runs on the transition.
            if (!HasEnteredFacility)
                _squadDirector?.NoteSquadProgress();
            HasEnteredFacility = true;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Soldier {_index} joined the squad interior route after entrance use. reason={reason}, position={transform.position}.");
        }

        internal void NotifyTeleported()
        {
            Navigator.NotifyTeleported();
            _strollRawMoveX = _strollRawMoveZ = 0f;
            _hasFacingTarget = false;
            _lastPosition = transform.position;
            _lastAnimationSampleTime = Time.time;
            _unpresentedAnimationSeconds = 0f;
            _lastAnimationYaw = transform.eulerAngles.y;
            _smoothedPlanarVelocity = Vector3.zero;
            _currentMoveSpeed = 0f;
            TrySetFloat(MoveSpeedHash, 0f);
            TrySetFloat(SpeedHash, 0f);
            TrySetFloat(PlanarVelocityXHash, 0f);
            TrySetFloat(PlanarVelocityYHash, 0f);
            TrySetFloat(MoveXHash, 0f);
            TrySetFloat(MoveZHash, 0f);
            TrySetFloat(TurnRateHash, 0f);
            TrySetFloat(TurnAngleHash, 0f);
        }

        /// <summary>
        /// A completed world transfer is ONE lifecycle event, and this is it.
        ///
        /// <see cref="NotifyTeleported"/> and the navigator's half of it already settle the BODY -
        /// the motion sample, the leases a motor held, the ground route and the no-route run. What
        /// they do not settle is everything that was DECIDED for the body while it stood in the
        /// other world: left alone, a member that crossed into the facility would execute an
        /// assignment planned outside, reserve the same doorway outward and come straight back in.
        ///
        /// The four owners are settled here, before anything can make the next movement request,
        /// and each keeps its own existing invalidation - there is no new planner, no new cache and
        /// no goal invented for the new world:
        /// <list type="number">
        /// <item>everything the navigator decided in the old world, in one call
        /// (<c>BlacksiteNavigator.NoteWorldChanged</c>): its last destination, the motion owner's
        /// live goal, and the destination the agent is still carrying. It runs FIRST, before
        /// <c>BeginEntranceSettlePause</c> below raises its 0.2 s interaction dwell, and a lease suspends
        /// whatever goal it finds;</item>
        /// <item>the interaction coordinator's standing request, which its own task completion,
        /// interrupt and restarts would otherwise re-aim the smart path at, together
        /// with the smart-path TASK itself, whose ready result was planned from the other world
        /// and answers the same requested destination
        /// (<c>BlacksiteInteractionCoordinator.NoteWorldTransferred</c>);</item>
        /// <item>the planner's APPROACH, dropped while its INTENT is kept
        /// (<c>BlacksiteSquadPlanner.NoteMemberCrossedWorld</c>), so <c>TryGetOrder</c> answers no
        /// order until the next plan;</item>
        /// <item>the brain's cached duty resolve and executor verdicts, through the existing
        /// "decide now" - a request, never an interrupt, so a committed traversal may take one.</item>
        /// </list>
        ///
        /// <paramref name="worldChanged"/> is false for an authored internal teleport, which moves
        /// the body a long way inside ONE world: the request and the approach it is carrying are
        /// still for the world it is in, and dropping them would abandon a goal the smart path
        /// chose that very teleport to reach. Its body half is identical, which is why both
        /// transfers end here.
        /// </summary>
        private void CompleteWorldTransferServer(string reason, bool worldChanged)
        {
            Navigator.InvalidateDestination(clearPosition: true);
            if (worldChanged)
            {
                // The navigator's decisions go first - the settle pause at the bottom of
                // this method takes a lease, and a lease suspends whatever goal it finds.
                Navigator.NoteWorldChanged();
                _interactionCoordinator?.NoteWorldTransferred();
                // A stranded member is deliberately not reached: TryGetMission refuses while the
                // transport is lost, and the planner has already retired its duty.
                if (TryGetMission(out BlacksiteRetrievalMissionController transferMission)
                    && transferMission.Objectives != null)
                {
                    transferMission.Objectives.Planner.NoteMemberCrossedWorld(this, reason);
                }
            }
            RequestDecision(BlacksiteDecisionCause.Transfer);
            BeginEntranceSettlePause(reason);
        }

        private bool TryUseBestEntranceTeleport(Vector3 reference, bool isEntranceToBuilding, int entranceId, string reason)
        {
            EntranceTeleport best = BlacksiteEntranceInteraction.FindBestEntrance(
                reference,
                isEntranceToBuilding,
                entranceId,
                allowAnyId: entranceId >= 0);
            return TryUseSmartEntranceTeleport(best, reason);
        }

        internal bool TryUseSmartEntranceTeleport(EntranceTeleport entrance, string reason)
        {
            if (entrance == null || _interactionCoordinator == null)
                return false;
            Vector3 finalDestination = entrance.isEntranceToBuilding
                ? _insideMainEntrance
                : _outsideFireExit;
            return _interactionCoordinator.TryBeginEntrance(
                entrance,
                finalDestination,
                reason);
        }

        // No silent false. Every refusal names itself in <paramref name="refusal"/>, and the
        // entrance interaction puts it on the task so the [UAT][Interaction] reason= line carries it.
        // A coupled cart and its pusher cross as one transaction, and the world is
        // published only after both bodies moved. An escort crosses like any member; the
        // witness rides on his transform.
        internal bool TransferThroughEntranceServer(EntranceTeleport entrance, string reason, out string refusal)
        {
            if (!IsServerAuthority()) { refusal = "not the server authority"; return false; }
            if (entrance == null) { refusal = "entrance is null"; return false; }

            try
            {
                if (!BlacksiteEntranceInteraction.TryResolveExitEndpoint(entrance, out EntranceTeleport exit, out Vector3 target, out refusal))
                    return false;
                Vector3 exitPosition = GetEntrancePoint(exit);
                Vector3 forward = BlacksiteEntranceInteraction.ExitForward(exit);
                var payload = Y4NGZCompany.Contracts.Payload.PayloadContract.ActiveCart;
                bool pushing = payload != null && payload.IsPushedBy(this);
                Quaternion exitFacing = Quaternion.LookRotation(Vector3.ProjectOnPlane(forward, Vector3.up).normalized);
                // The one rule for which world a doorway leads to. Read BEFORE the
                // flip; a member already on the far side re-using a paired doorway changes no world.
                bool outsideAfterUse = BlacksiteWorld.AfterUsing(entrance);
                bool worldChanged = outsideAfterUse != isOutside;
                // A pair lands two bodies at this doorway, so it takes the wider endpoint sample.
                if (pushing) target = ResolveNavMeshPosition(exitPosition + forward * .8f, 1f);
                if (pushing)
                {
                    // The coupling moves both bodies or neither (PayloadCartController.TryCrossPortalServer).
                    if (!payload.TryCrossPortalServer(this, entrance.entranceId, outsideAfterUse, target, exitFacing, out refusal))
                        return false;
                }
                // The agent binds at the exit endpoint or nothing moves; the refusal is the
                // entrance task's own failure.
                else if (!Navigator.TryTransferTo(target))
                {
                    refusal = $"the agent cannot bind at the exit endpoint {target:F2}";
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts.Blacksite] Soldier {_index} refused paired entrance " +
                        $"{entrance.entranceId} for {reason}: {refusal}.");
                    return false;
                }
                SetOutsideState(outsideAfterUse);
                Navigator.SetRotation(exitFacing);
                // The door this member cleared into the other world, read by whoever is
                // following it (never the objective's origin). Only a real world change counts.
                if (worldChanged && TryGetMission(out BlacksiteRetrievalMissionController crossingMission)
                    && crossingMission.Objectives != null)
                    crossingMission.Objectives.Planner.NoteMemberCrossing(this, GetEntrancePoint(entrance),
                        entrance.entranceId, fromOutside: !outsideAfterUse);
                CompleteWorldTransferServer(reason, worldChanged);
                if (!outsideAfterUse)
                {
                    BeginInteriorSweepAfterEntrance(reason);
                }
                else
                {
                    RequestSquadVoice(BlacksiteVoiceEvent.TacticalAction, volume: 0.7f);
                }
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Blacksite] Soldier {_index} traversed paired entrance " +
                    $"{entrance.entranceId} one-at-a-time for {reason}; " +
                    $"outside={outsideAfterUse}, endpoint={target}.");
                if (_agent != null && _agent.enabled && _agent.isOnNavMesh)
                    return true;
                refusal = $"crossed, but the agent did not bind to the NavMesh at {target:F2}";
                return false;
            }
            catch (Exception e)
            {
                refusal = "exception: " + e.Message;
                if (LogGate.Once("Contracted.Blacksite.entranceTransfer"))
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blacksite] Paired entrance traversal failed for {reason}: {e.GetType().Name}: {e.Message}; soldier {_index} stays on its side and the entrance task fails; later failures this round are not logged.");
                return false;
            }
        }

        private void SetOutsideState(bool outside)
        {
            try
            {
                SetEnemyOutside(outside);
            }
            catch
            {
                isOutside = outside;
            }

            isOutside = outside;
            if (IsServerAuthority())
            {
                byte flags = _poseFlags.Value;
                byte nextFlags = outside ? (byte)(flags | OutsidePoseFlag) : (byte)(flags & ~OutsidePoseFlag);
                if (nextFlags != flags)
                    _poseFlags.Value = nextFlags;
            }
            if (RoundManager.Instance != null)
            {
                GameObject[] nodes = outside ? RoundManager.Instance.outsideAINodes : RoundManager.Instance.insideAINodes;
                if (nodes != null && nodes.Length > 0)
                    allAINodes = nodes;
            }
        }

        private static Vector3 GetEntrancePoint(EntranceTeleport entrance)
        {
            if (entrance == null)
                return Vector3.zero;
            return entrance.entrancePoint != null ? entrance.entrancePoint.position : entrance.transform.position;
        }

        // Roles are re-derived over the survivors on every casualty, so the
        // squad always has a Leader. Formation offsets follow through BuildMemberOrder.
        // Returns whether the soldier is authoritatively in that role afterwards, so the director's
        // MemberRecord is never left claiming a role the soldier refused to take.
        internal bool ApplyReassignedTacticalRoleServer(BlacksiteSoldierTacticalRole role)
        {
            if (!IsServerAuthority()
                || isEnemyDead
                || !_spawnState.Value.IsConfigured
                || _spawnState.Value.IsDead)
            {
                return false;
            }

            // Already there: only the caller's record disagreed, so let it sync.
            if (_tacticalRole == role)
                return true;

            BlacksiteSoldierSpawnState state = _spawnState.Value;
            state.TacticalRoleValue = (byte)role;
            _spawnState.Value = state;
            _tacticalRole = role;
            gameObject.name = $"BlacksiteRetrieval_{_tacticalRole}_{_index + 1}";
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Blacksite] Soldier {_index} reassigned to {role} after a squad casualty.");
            return true;
        }
    }
}
