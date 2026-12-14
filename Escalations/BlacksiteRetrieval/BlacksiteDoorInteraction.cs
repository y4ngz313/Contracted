using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.ContainmentBreach;
using Y4NGZCompany.Escalations._Shared;
namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// #1233 S5 (rule 6): the hand. The navigator routes; this operates whatever gate stands on
    /// that route within reach, and never holds a destination, a lease or a clock of its own.
    /// When the BODY is held on its route (<see cref="BlacksiteSoldierAI.BlacksiteNavigator.BodyHeldOnRoute"/>)
    /// the navigator asks once per frame for an operable gate along the agent's own path or, on a
    /// partial route, beside its end in any direction (#1305 E3: a lock is not a wall); one found is
    /// operated through vanilla's own replicated API and the task ends on that tick. Whether the body
    /// then passes is the route's fact, re-read by the navigator. Soldiers may crowd one door: every
    /// held body operates the same gate, and vanilla's own state (unlocked, open, boolValue) makes the
    /// second and later operations no-ops.
    ///
    /// #1788 W4-S3: the exception is a modded interior's lever- or button-driven leaf
    /// (<see cref="SwitchGates"/>), whose control is a walk away. That task holds the
    /// control's stand point as its destination and two deadlines of its own (20 s to reach the
    /// control, 10 s for the leaf to clear): it walks to the control, holds it as a player would,
    /// replays the control's own AnimatedObjectTrigger calls through vanilla's replicated
    /// TriggerAnimationNonPlayer, waits for the leaf to leave the route, and its end hands the body
    /// back so the route is asked again. One member operates a control; the others it blocks wait.
    /// The leaf is asked again right before the control is operated, and a leaf whose task failed is
    /// left alone by every member for 30 s. An opener left to players (R8: the Atlantic vault chamber) is
    /// never handed to a soldier.
    /// </summary>
    internal sealed class BlacksiteDoorInteraction : IRouteGateReader
    {
        // #1305 E3: the probe reach past a partial route's end that the hand's reach budget adds:
        // one probe sphere plus one body. A locked door CARVES the navmesh (DoorLock.LockDoor arms
        // its NavMeshObstacle), so the route ends at the carve boundary beside the leaf.
        private const float PartialPathProbeExtension =
            SwitchGates.PathProbeRadius + BlacksiteArrivalPolicy.AgentRadius;
        private const int MaxPathCorners = 32;
        private static readonly Vector3[] PathCorners = new Vector3[MaxPathCorners];

        private static bool _compatibilityResolved;
        private static bool _loggedMissingDoorState;
        private static FieldInfo _doorOpenedField;
        private static PropertyInfo _doorOpenedProperty;
        // #1305 G1 (R14): the round's doors, found once a round for the route service's door legs. Keyed
        // like the entrance hand's round cache (the RoundManager and BlacksiteEntranceInteraction.GetRoundKey),
        // so a new round refreshes it on its first question.
        private static readonly List<DoorLock> RoundDoors = new List<DoorLock>();
        private static RoundManager _doorsRound;
        private static int _doorsRoundKey = int.MinValue;
        // A door leg's two sides: this far either side of the leaf, sampled within this radius at the frontier's height.
        private const float DoorSideMetres = 1.25f;
        private const float DoorSideSample = .75f;
        // The control task's approach stops the agent this short of its stand point, the objective
        // override's stop; the task's arrival rule and clocks are SwitchGates'.
        private const float StandStoppingDistance = .3f;

        private readonly BlacksiteSoldierAI _soldier;
        private readonly NavMeshAgent _agent;
        // The gate this hand operated on the held episode it is still in and that has not read open
        // since. Not a blacklist and not a clock: it is forgotten the frame the gate reads open (so a
        // gate a player closes again while the body is still held by the crowd is a gate again) and
        // the frame the body is no longer held on its route (BlacksiteInteractionCoordinator
        // .TickGateInReach), while a gate whose leaf never reads open - a non-bool trigger, a DoorLock
        // whose open flag this build cannot read - costs one vanilla operation per approach instead
        // of one per frame.
        // For a control-driven gate it is the leaf's animator, taken by a refusal that holds
        // for the episode (excluded, ambiguous, notSpawned, controlUnreachable) and by the task's end, so
        // each is asked and run once a held episode.
        private Component _gateInHand;
        // What the route probe last accepted (TryRead), reset before every probe: a DoorLock, a trigger above
        // the leaf, or a control-driven gate, which TryCreatePathTask's route precondition reads beside the
        // other two; default otherwise.
        private DoorLock _routeDoor;
        private AnimatedObjectTrigger _routeAnimated;
        private SwitchGates.Gate _routeControl;
        // The stand check's path, made on first use and reused.
        private NavMeshPath _standPath;
        private float _nextStandIssueAt;
        // #1788 W4-S3: the wait a member last printed for a control-driven gate this held episode. A claim
        // frees and a backoff lapses while the body waits, so controlBusy and backoff are asked again every
        // probe but printed once.
        private Animator _waitGate;
        private string _waitRefusal;
        // The last refusal that holds (excluded, ambiguous, notSpawned, controlUnreachable) a member printed and
        // its leaf's animator: printed once until the answer changes, however often the hand lets go between
        // asks. A control task clears it.
        private Animator _refusedGate;
        private string _refusal;

        private sealed class DoorContext
        {
            internal DoorLock Door;
            internal AnimatedObjectTrigger AnimatedTrigger;
            // #1179 P03: this member's task performed the vanilla no-key unlock on this door.
            internal bool Unlocked;
            // #1305 E3: why IssueOpen returned false - noTrigger, stillLocked or error:<Type>.
            internal string Failure;
            // #1788 W4-S3: a control-driven gate - the control's binding, the leaf it opens, where that
            // leaf stood, where the probe met it and the obstacles that shut it, and the
            // TriggerAnimationNonPlayer calls issued.
            internal SwitchGates.Binding Control;
            internal Collider Leaf;
            internal Animator LeafAnimator;
            internal Vector3 LeafAt;
            internal Vector3 ProbePoint;
            internal float ProbeRadius;
            internal SwitchGates.LeafObstacles Obstacles;
            internal int Calls;
        }

        internal BlacksiteDoorInteraction(BlacksiteSoldierAI soldier, NavMeshAgent agent)
        {
            _soldier = soldier;
            _agent = agent;
            EnsureCompatibilityResolved();
        }

        /// <summary>The body is no longer held on its route; whatever it operated is behind it.</summary>
        internal void ReleaseHand()
        {
            _gateInHand = null;
            _waitGate = null;
            _waitRefusal = null;
        }

        /// <summary>
        /// #1305 G1 (R14): the route service's door leg. The nearest door this hand can operate - locked with a
        /// trigger to unlock it, or unlocked and shut - within <paramref name="radius"/> of a route's frontier, and a
        /// standable point either side of it: <paramref name="near"/> on the frontier's side, <paramref name="far"/>
        /// straight through the leaf. A locked door carves the navmesh, so its frontier stands beside it.
        /// </summary>
        internal static bool TryGetOperableDoor(Vector3 frontier, float radius, out DoorLock door, out Vector3 near, out Vector3 far)
        {
            door = null;
            near = far = frontier;
            RoundManager round = RoundManager.Instance;
            int roundKey = BlacksiteEntranceInteraction.GetRoundKey();
            if (!ReferenceEquals(round, _doorsRound) || roundKey != _doorsRoundKey)
            {
                _doorsRound = round;
                _doorsRoundKey = roundKey;
                RoundDoors.Clear();
                RoundDoors.AddRange(UnityEngine.Object.FindObjectsOfType<DoorLock>());
            }
            // NEW-14a: evaluate all operable doors within radius in distance order (preferring
            // unlocked shut doors over locked ones when both have valid near/far NavMesh sides)
            // so a nearby locked decoy door never blocks a valid operable door beside it.
            float radiusSq = radius * radius;
            DoorLock bestLocked = null;
            Vector3 bestLockedNear = frontier, bestLockedFar = frontier;
            float bestLockedDistSq = float.PositiveInfinity;
            DoorLock bestUnlocked = null;
            Vector3 bestUnlockedNear = frontier, bestUnlockedFar = frontier;
            float bestUnlockedDistSq = float.PositiveInfinity;
            for (int i = 0; i < RoundDoors.Count; i++)
            {
                DoorLock candidate = RoundDoors[i];
                if (candidate == null) continue;
                float distSq = (candidate.transform.position - frontier).sqrMagnitude;
                if (distSq > radiusSq || !(candidate.isLocked ? CanUnlockDoor(candidate) : !DoorIsOpen(candidate))) continue;
                Vector3 centre = candidate.transform.position;
                Vector3 through = Vector3.ProjectOnPlane(centre - frontier, Vector3.up);
                if (through.sqrMagnitude < .01f) through = Vector3.ProjectOnPlane(candidate.transform.forward, Vector3.up);
                through.Normalize();
                if (!DoorSide(centre - through * DoorSideMetres, frontier.y, out Vector3 cNear)
                    || !DoorSide(centre + through * DoorSideMetres, frontier.y, out Vector3 cFar))
                    continue;
                if (!candidate.isLocked)
                {
                    if (distSq < bestUnlockedDistSq)
                    {
                        bestUnlockedDistSq = distSq; bestUnlocked = candidate; bestUnlockedNear = cNear; bestUnlockedFar = cFar;
                    }
                }
                else if (distSq < bestLockedDistSq)
                {
                    bestLockedDistSq = distSq; bestLocked = candidate; bestLockedNear = cNear; bestLockedFar = cFar;
                }
            }
            if (bestUnlocked != null)
            {
                door = bestUnlocked; near = bestUnlockedNear; far = bestUnlockedFar;
                return true;
            }
            if (bestLocked != null)
            {
                door = bestLocked; near = bestLockedNear; far = bestLockedFar;
                return true;
            }
            return false;
        }

        private static bool DoorSide(Vector3 point, float height, out Vector3 side)
        {
            point.y = height;
            bool found = NavMesh.SamplePosition(point, out NavMeshHit hit, DoorSideSample, NavMesh.AllAreas);
            side = hit.position;
            return found;
        }

        /// <summary>
        /// A closed, operable gate within reach, or false. Reach is the walked metres from the body:
        /// the stop it settles at short of its route's end (stoppingDistance plus the arrival table's
        /// settle slack) plus <see cref="PartialPathProbeExtension"/>. On the path the gate must stand
        /// across the route; past a partial route's end it may stand in any direction, because the
        /// door whose carve ended the route is beside that end, not necessarily toward the goal. A
        /// gate that reads open is walked through.
        /// </summary>
        internal bool TryCreatePathTask(Vector3 goal, out BlacksiteInteractionTask task)
        {
            task = null;
            if (_soldier == null || _agent == null || !_agent.enabled || !_agent.isOnNavMesh
                || !_agent.hasPath || _agent.pathPending)
            {
                return false;
            }

            float reach = _agent.stoppingDistance + BlacksiteArrivalPolicy.SettleSlack + PartialPathProbeExtension;
            if (!TryFindGateOnRoute(reach, out DoorLock door, out AnimatedObjectTrigger animated))
            {
                _gateInHand = null;
                return false;
            }

            // #1788 W4-S3: a control-driven gate is walked to, not operated from here.
            if (_routeControl.Leaf != null)
                return TryCreateControlTask(goal, out task);

            Component gate = (Component)door ?? animated;
            if (ReferenceEquals(gate, _gateInHand))
                return false;
            _gateInHand = null;

            string label = door != null
                ? $"door '{door.gameObject.name}'"
                : $"path gate '{animated.gameObject.name}'";
            task = new BlacksiteInteractionTask(
                BlacksiteInteractionKind.Door,
                gate,
                _soldier.transform.position,
                goal,
                label)
            {
                Context = new DoorContext
                {
                    Door = door,
                    AnimatedTrigger = animated ?? ResolveAnimatedTrigger(door)
                }
            };
            return true;
        }

        /// <summary>
        /// The task tail for a control-driven gate. The hand does not take it when it cannot
        /// be operated from here - it is left to players (R8, <see cref="SwitchGates.IsExcluded"/>:
        /// the Atlantic vault chamber), its opening is ambiguous (R5), the trigger that moves it is not
        /// network-spawned, a task for it failed less than 30 s ago (backoff), another actor's task (another
        /// member's or the Stranger's) holds a control of it (R7), or no control has a stand point this body
        /// reaches on a complete path that does not run through a shut leaf whose obstacles do not carve
        /// (controlUnreachable, <see cref="SwitchGates.Refusal"/>). A
        /// wait (controlBusy, backoff) is asked again every probe and printed once a held episode; any other
        /// refusal makes the leaf's animator the gate in hand until the body moves and is printed once until
        /// the leaf or the refusal changes or a control task is created. Otherwise the nearest usable control
        /// is claimed and the task walks to it.
        /// </summary>
        private bool TryCreateControlTask(Vector3 goal, out BlacksiteInteractionTask task)
        {
            task = null;
            SwitchGates.Gate gate = _routeControl;
            _routeControl = default;
            if (ReferenceEquals(gate.Animator, _gateInHand))
                return false;
            _gateInHand = null;

            string refusal = SwitchGates.Refusal(gate, _soldier, _agent, _standPath ?? (_standPath = new NavMeshPath()),
                out SwitchGates.Binding control, out Vector3 stand);
            if (refusal != null)
            {
                bool printed = false;
                if (refusal == "controlBusy" || refusal == "backoff")
                {
                    printed = ReferenceEquals(gate.Animator, _waitGate) && refusal == _waitRefusal;
                    _waitGate = gate.Animator;
                    _waitRefusal = refusal;
                }
                else
                {
                    printed = ReferenceEquals(gate.Animator, _refusedGate) && refusal == _refusal;
                    _refusedGate = gate.Animator;
                    _refusal = refusal;
                    _gateInHand = gate.Animator;
                }
                if (!printed && BlacksiteDiagnostics.Enabled)
                    BlacksiteDiagnostics.Log("Door",
                        DoorPrefix(gate.Leaf, gate.Leaf.transform.position, gate.Lead != null ? gate.Lead.Control : null)
                        + $", action=approach, result={refusal}");
                return false;
            }

            InteractTrigger trigger = control.Control;
            SwitchGates.LeafObstacles obstacles = SwitchGates.ObstaclesOf(gate.Leaf, control.Animator);
            task = new BlacksiteInteractionTask(
                BlacksiteInteractionKind.Door,
                trigger,
                stand,
                goal,
                $"gate control '{trigger.gameObject.name}'")
            {
                AlignPosition = trigger.transform.position,
                RequiredSeconds = SwitchGates.HoldSeconds(trigger),
                Context = new DoorContext
                {
                    Control = control,
                    Leaf = gate.Leaf,
                    LeafAnimator = control.Animator,
                    LeafAt = gate.Leaf.transform.position,
                    ProbePoint = gate.ProbePoint,
                    ProbeRadius = gate.ProbeRadius,
                    Obstacles = obstacles
                }
            };
            task.TransitionTo(BlacksiteInteractionPhase.Approach);
            SwitchGates.Claim(control, _soldier, task);
            _nextStandIssueAt = 0f;
            _waitGate = null;
            _waitRefusal = null;
            _refusedGate = null;
            _refusal = null;
            if (BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log("Door",
                    DoorPrefix(gate.Leaf, gate.Leaf.transform.position, trigger)
                    + $", stand={BlacksiteDiagnosticFormat.V(stand)}, action=approach, result=ok");
            return true;
        }

        /// <summary>
        /// The one act: unlock if locked, open if closed, through vanilla's own replicated calls.
        /// Complete on the tick the operation ran; Failed only when vanilla could not run it. No
        /// confirm wait and no re-issue: the route the navigator holds is what the body follows.
        /// </summary>
        internal BlacksiteInteractionTickResult Tick(
            BlacksiteInteractionTask task,
            out Vector3 issuedDestination)
        {
            issuedDestination = _soldier != null ? _soldier.transform.position : Vector3.zero;
            if (task == null || !(task.Context is DoorContext context))
                return BlacksiteInteractionTickResult.Failed;
            // #1788 W4-S3: a control-driven gate's task runs over several ticks.
            if (context.Control != null)
                return TickControl(task, context, out issuedDestination);

            Component gate = (Component)context.Door ?? context.AnimatedTrigger;
            bool wasLocked = context.Door != null && context.Door.isLocked;
            string result;
            // A dead or stunned host member can still be held on its route; the failure names itself.
            if (_soldier == null || _soldier.IsWorldInteractionInterrupted)
                result = "interrupted";
            else
            {
                task.TransitionTo(BlacksiteInteractionPhase.Perform);
                _gateInHand = gate;
                result = IssueOpen(context, task.Label) ? "ok" : context.Failure;
                // #1305 E3: one line per attempted use, whatever its outcome.
                if (BlacksiteDiagnostics.Enabled)
                    BlacksiteDiagnostics.Log("Door",
                        $"member={_soldier.MemberIndex}, door={gate.name}, at={BlacksiteDiagnosticFormat.V(gate.transform.position)}"
                        + $", locked={wasLocked}, action={(wasLocked ? "unlock" : "open")}, result={result}");
            }
            if (result != "ok")
            {
                task.FailureReason = result;
                task.TransitionTo(BlacksiteInteractionPhase.Failed);
                return BlacksiteInteractionTickResult.Failed;
            }

            task.OperationIssued = true;
            task.TransitionTo(BlacksiteInteractionPhase.Complete);
            return BlacksiteInteractionTickResult.Complete;
        }

        /// <summary>
        /// #1788 W4-S3: a control-driven gate, one phase a tick and Running until it ends. Approach walks
        /// to the stand point on the objective override's pattern (within 0.6 m horizontal, else
        /// controlNotReached after 20 s); Align faces the control as long as a player holds it; Perform
        /// asks the leaf again (<see cref="SwitchGates.IsOperableNow"/>) and operates it only while
        /// the control is usable and the leaf still shut and still; otherwise a leaf already off the route
        /// ends the task cleared and any other ends it leafChanged, both with nothing operated. Operating
        /// replays the control's own AnimatedObjectTrigger calls (<see cref="SwitchGates.Operate"/>) only
        /// while the body still stands at the stand point, else the task ends notAtStand; Confirm waits for
        /// the leaf to leave the route
        /// (<see cref="SwitchGates.LeafCleared"/>, else leafStillShut after 10 s). Complete hands
        /// the body back: the coordinator restores navigation
        /// and the route is asked again. Host only, behind the same interrupt gate as the one-tick act;
        /// every end releases the claim.
        /// </summary>
        private BlacksiteInteractionTickResult TickControl(
            BlacksiteInteractionTask task,
            DoorContext context,
            out Vector3 issuedDestination)
        {
            issuedDestination = _soldier != null ? _soldier.transform.position : Vector3.zero;
            // A dead or stunned member, or a peer that is not the host, operates nothing.
            if (_soldier == null || _soldier.IsWorldInteractionInterrupted)
                return EndControl(task, context, "operate", "interrupted");

            switch (task.Phase)
            {
                case BlacksiteInteractionPhase.Approach:
                    issuedDestination = task.ApproachPosition;
                    _soldier.OverrideWorldInteractionStoppingDistance(StandStoppingDistance);
                    if (!SwitchGates.HasArrived(_soldier.transform.position, task.ApproachPosition))
                    {
                        if (Time.time - task.PhaseStartedAt >= SwitchGates.ApproachSeconds)
                            return EndControl(task, context, "confirm", "controlNotReached");
                        if (Time.time >= _nextStandIssueAt)
                        {
                            _nextStandIssueAt = Time.time + SwitchGates.StandIssueSeconds;
                            _soldier.IssueRawAgentDestination(task.ApproachPosition);
                        }
                        return BlacksiteInteractionTickResult.Running;
                    }
                    _soldier.StopForWorldInteraction(task.RequiredSeconds);
                    _soldier.FaceWorldInteraction(task.AlignPosition);
                    task.TransitionTo(BlacksiteInteractionPhase.Align);
                    return BlacksiteInteractionTickResult.Running;

                case BlacksiteInteractionPhase.Align:
                    _soldier.StopForWorldInteraction(.15f);
                    _soldier.FaceWorldInteraction(task.AlignPosition);
                    if (Time.time - task.PhaseStartedAt < task.RequiredSeconds)
                        return BlacksiteInteractionTickResult.Running;
                    task.TransitionTo(BlacksiteInteractionPhase.Perform);
                    return BlacksiteInteractionTickResult.Running;

                case BlacksiteInteractionPhase.Perform:
                    _soldier.StopForWorldInteraction(.2f);
                    _soldier.FaceWorldInteraction(task.AlignPosition);
                    // The approach took seconds in which a player, another control or a level event may
                    // have moved the leaf or powered the control down: a toggle fired now would shut it.
                    // Operable is asked before cleared: a shut bool leaf whose obstacles are off (R4
                    // keeps those) also reads cleared, and ending it so would loop with no backoff.
                    if (!SwitchGates.IsOperableNow(context.Control, context.Leaf, context.ProbePoint))
                        return SwitchGates.LeafCleared(context.Leaf, context.LeafAnimator, context.ProbePoint,
                                context.ProbeRadius, context.Obstacles)
                            ? EndControl(task, context, "confirm", "cleared")
                            : EndControl(task, context, "operate", "leafChanged");
                    try
                    {
                        if (!SwitchGates.Operate(context.Control, _soldier.transform.position, task.ApproachPosition, ref context.Calls))
                            return EndControl(task, context, "operate", "notAtStand");
                    }
                    catch (Exception e)
                    {
                        return EndControl(task, context, "operate", "error:" + e.GetType().Name);
                    }
                    if (BlacksiteDiagnostics.Enabled)
                        BlacksiteDiagnostics.Log("Door",
                            DoorPrefix(context.Leaf, context.LeafAt, context.Control.Control)
                            + $", action=operate, calls={context.Calls}, distance={ControlMetres(context):F2}, result=ok");
                    task.OperationIssued = true;
                    task.TransitionTo(BlacksiteInteractionPhase.Confirm);
                    return BlacksiteInteractionTickResult.Running;

                case BlacksiteInteractionPhase.Confirm:
                    _soldier.StopForWorldInteraction(.1f);
                    if (SwitchGates.LeafCleared(context.Leaf, context.LeafAnimator, context.ProbePoint, context.ProbeRadius,
                            context.Obstacles))
                        return EndControl(task, context, "confirm", "cleared");
                    if (Time.time - task.PhaseStartedAt < SwitchGates.ConfirmSeconds)
                        return BlacksiteInteractionTickResult.Running;
                    return EndControl(task, context, "confirm", "leafStillShut");
            }
            return EndControl(task, context, null, "control task in phase " + task.Phase);
        }

        /// <summary>
        /// #1788 W4-S3: every end of a control task - its [UAT][Door] line (none when
        /// <paramref name="action"/> is null), the claim released, the leaf's animator in hand for the
        /// rest of this held episode, and every member's 30 s backoff from a leaf an end other than
        /// cleared or interrupted leaves where it was - and Complete only when the leaf cleared.
        /// </summary>
        private BlacksiteInteractionTickResult EndControl(
            BlacksiteInteractionTask task,
            DoorContext context,
            string action,
            string result)
        {
            SwitchGates.Release(context.Control, task);
            if (result != "cleared" && result != "interrupted")
                SwitchGates.BackOff(context.LeafAnimator);
            _gateInHand = context.LeafAnimator;
            if (action != null && _soldier != null && BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log("Door",
                    DoorPrefix(context.Leaf, context.LeafAt, context.Control.Control)
                    + (action == "operate"
                        ? $", action=operate, calls={context.Calls}"
                            + (result == "notAtStand" ? $", distance={ControlMetres(context):F2}" : null)
                            + $", result={result}"
                        : $", action=confirm, seconds={Time.time - task.PhaseStartedAt:0.0}, result={result}"));
            if (result == "cleared")
            {
                task.TransitionTo(BlacksiteInteractionPhase.Complete);
                return BlacksiteInteractionTickResult.Complete;
            }
            task.FailureReason = result;
            task.TransitionTo(BlacksiteInteractionPhase.Failed);
            return BlacksiteInteractionTickResult.Failed;
        }

        // #1788 W4-S3: the prefix a control gate's [UAT][Door] lines share with the one-tick door line.
        private string DoorPrefix(Collider leaf, Vector3 at, InteractTrigger control)
            => $"member={_soldier.MemberIndex}, door={(leaf != null ? leaf.name : BlacksiteDiagnosticFormat.None)}"
                + $", at={BlacksiteDiagnosticFormat.V(at)}, control={(control != null ? control.name : BlacksiteDiagnosticFormat.None)}";

        // The distance= of a control gate's operate line: horizontal metres from the body to the control.
        private float ControlMetres(DoorContext context) => SwitchGates.ControlMetres(context.Control.Control, _soldier.transform.position);

        /// <summary>
        /// The first operable gate along the agent's live path within <paramref name="reach"/>
        /// walked metres of the body or, on a partial path, the nearest one beside its end
        /// (<see cref="SwitchGates.TryFindGateOnRoute"/>, read by <see cref="TryRead"/>). A control-driven
        /// gate comes out in <c>_routeControl</c>, with both outs null.
        /// </summary>
        private bool TryFindGateOnRoute(float reach, out DoorLock door, out AnimatedObjectTrigger animated)
        {
            _routeDoor = null;
            _routeAnimated = null;
            _routeControl = default;
            int count = _agent.path.GetCornersNonAlloc(PathCorners);
            bool found = SwitchGates.TryFindGateOnRoute(PathCorners, count, _agent.pathStatus == NavMeshPathStatus.PathPartial, reach, this);
            door = _routeDoor;
            animated = _routeAnimated;
            return found;
        }

        /// <summary>
        /// The route probe's reader: the gate that owns a collider the probe met (<see cref="TryOwnGate"/>),
        /// kept while accepted. A control-driven leaf is blocked inside the probe's own radius of where the
        /// probe met it.
        /// </summary>
        public bool TryRead(Collider collider, int interactableLayer, Vector3 probePoint)
        {
            if (!TryOwnGate(collider, interactableLayer, probePoint, out DoorLock door, out AnimatedObjectTrigger animated,
                    out SwitchGates.Gate control))
                return false;
            _routeDoor = door;
            _routeAnimated = animated;
            control.ProbeRadius = SwitchGates.PathProbeRadius;
            _routeControl = control;
            return true;
        }

        /// <summary>
        /// #1233 S5 (rule 8): the gate that owns a collider the probe met, read off the collider
        /// whatever the leaf is named and however deep the prefab nests it. A DoorLock lives only on
        /// a door, so any DoorLock above the collider owns it, locked or not. A gate that already reads
        /// open is walked through, not a gate in the way. #874 (asylum door): on the InteractableObject
        /// layer only a DoorLock is a gate - the solid layer-9 things that are not doors (the Rubber
        /// Rooms trap triggers, TheDoorOfFUCK/Trigger1|2) are not ours to operate.
        /// #1788 W4-S3: then the trigger above the leaf (<see cref="AnimatedOwnerOf"/>), never one left to
        /// players (R8, <see cref="SwitchGates.IsExcluded"/>: the Atlantic vault chamber goes on to
        /// the last step, where the hand refuses it), operated on this tick as before only while it is its
        /// own InteractTrigger's call
        /// (<see cref="SwitchGates.IsOwnOpener"/>: that trigger, <see cref="OpenerTriggerOf"/>, calls
        /// nothing persistently or is a control that calls it - Fractured Complex's AutoOpen, Slam and touch
        /// triggers never are, whatever the prefab's component order). An owner that is not leaves the leaf to
        /// the controls that drive its animator (<see cref="SwitchGates.HasControls"/>), or to no one;
        /// and last a leaf a control beside it opens (<see cref="SwitchGates.TryClassify"/>, R1-R6,
        /// <paramref name="probePoint"/> where the probe met it), carried out as <paramref name="control"/>.
        /// </summary>
        private static bool TryOwnGate(
            Collider collider,
            int interactableLayer,
            Vector3 probePoint,
            out DoorLock door,
            out AnimatedObjectTrigger animated,
            out SwitchGates.Gate control)
        {
            control = default;
            door = collider.GetComponentInParent<DoorLock>();
            if (door != null)
            {
                animated = ResolveAnimatedTrigger(door);
                return door.isLocked || !DoorIsOpen(door);
            }
            animated = collider.gameObject.layer == interactableLayer ? null : AnimatedOwnerOf(collider);
            if (animated != null && !SwitchGates.IsExcluded(animated.triggerAnimator))
            {
                InteractTrigger opener = OpenerTriggerOf(animated);
                if (SwitchGates.IsOwnOpener(animated, opener))
                {
                    if (IsUsablePathGate(animated, opener, requireInteractable: true))
                    {
                        if (!animated.isBool || !animated.boolValue)
                            return true;
                        animated = null;
                        return false;
                    }
                }
                else if (!SwitchGates.HasControls(animated.triggerAnimator))
                {
                    animated = null;
                    return false;
                }
            }
            animated = null;
            return SwitchGates.TryClassify(collider, interactableLayer, probePoint, out control);
        }

        /// <summary>
        /// #874 S8.7 / #1233 S5: the trigger that owns a hit collider is the one whose ANIMATED
        /// BODY the collider belongs to - the nearest AnimatedObjectTrigger above it whose
        /// <c>triggerAnimator</c> transform is the collider's ancestor. A trigger further up the
        /// same scene branch that animates something else (the Experimentation exterior slab of the
        /// 2026-09-09 run, operated 22 times through a trigger above it) does not own the slab, and
        /// a trigger whose animator is a sibling (the Rubber Rooms trap) does not own its own solid
        /// body either. Depth is not the test; the physical link is.
        /// </summary>
        private static AnimatedObjectTrigger AnimatedOwnerOf(Collider collider)
        {
            Transform leaf = collider.transform;
            for (Transform t = leaf; t != null; t = t.parent)
            {
                AnimatedObjectTrigger candidate = t.GetComponent<AnimatedObjectTrigger>();
                if (candidate == null)
                    continue;
                Animator animator = candidate.triggerAnimator;
                return animator != null && leaf.IsChildOf(animator.transform) ? candidate : null;
            }
            return null;
        }

        /// <summary>
        /// #1305 K2 (R31): the one door-leaf classifier - a collider owned by something that opens, open or shut (a
        /// leaf is movable, so a cart it stops waits and is never declared immovable): a <see cref="DoorLock"/>, an
        /// animator-owned operable gate (<see cref="AnimatedOwnerOf"/>, <see cref="IsUsablePathGate"/>, interactable or
        /// not: a locked, unpowered or lockdown-disabled trigger is still a leaf), a Containment Lockdown gate (its
        /// <see cref="ContainmentLockdownPanel"/>, else that gate prefab's own names) or a vanilla big door the terminal
        /// opens.
        /// Or a leaf a control beside it opens (<see cref="SwitchGates.IsControlLeaf"/>:
        /// R1-R4b, open or shut, its control interactable or not).
        /// </summary>
        internal static bool IsDoorLeaf(Collider collider)
        {
            if (collider == null) return false;
            if (collider.GetComponentInParent<DoorLock>() != null || IsUsablePathGate(AnimatedOwnerOf(collider), requireInteractable: false)
                || collider.GetComponentInParent<ContainmentLockdownPanel>() != null)
                return true;
            TerminalAccessibleObject terminal = collider.GetComponentInParent<TerminalAccessibleObject>();
            if (terminal != null && terminal.isBigDoor) return true;
            for (Transform t = collider.transform; t != null; t = t.parent)
                if (t.name == "ContainmentLockdownDoors" || t.name == "ContainmentLockdownBars" || t.name == "LGU_ContainmentLockdownGate")
                    return true;
            return SwitchGates.IsControlLeaf(collider, SwitchGates.InteractableObjectLayer);
        }

        /// <summary>
        /// #1179 P03 (F03). The one authoritative gate operation: unlock a key-locked ordinary
        /// facility door, then open it. Authority belongs to the caller - <see cref="Tick"/> only
        /// reaches this while <c>BlacksiteSoldierAI.IsWorldInteractionInterrupted</c> is false,
        /// and that property's first clause is <c>!IsServerAuthority()</c>, so this is host-only.
        ///
        /// Every mutation below is a vanilla one that replicates itself to connected peers:
        ///   <c>DoorLock.UnlockDoorSyncWithServer</c> runs <c>UnlockDoor()</c> locally and sends
        ///     <c>UnlockDoorServerRpc</c>, which the host executes into <c>UnlockDoorClientRpc</c>
        ///     and therefore <c>UnlockDoor()</c> on every peer. It is the same sentence
        ///     <c>DoorLock.Update</c> runs when a lock-pick finishes.
        ///   <c>AnimatedObjectTrigger.TriggerAnimationNonPlayer</c> sends <c>UpdateAnimServerRpc</c>
        ///     -> <c>UpdateAnimClientRpc</c>, which moves the leaf on every peer.
        ///   <c>DoorLock.OpenDoorAsEnemyServerRpc</c> -> <c>OpenDoorAsEnemyClientRpc</c> ->
        ///     <c>OpenDoorAsEnemy()</c>, which sets the open state and the obstacle on every peer.
        /// No key item is consumed, nothing is faked, and no unlocked flag is written client-side.
        /// </summary>
        private static bool IssueOpen(DoorContext context, string label)
        {
            if (context == null)
                return false;

            try
            {
                if (context.Door != null && context.Door.isLocked)
                {
                    if (!CanUnlockDoor(context.Door))
                    {
                        context.Failure = "noTrigger";
                        return false;
                    }
                    context.Door.UnlockDoorSyncWithServer();
                    // The vanilla call clears isLocked itself. If something else on this
                    // installation kept it locked, the door was not opened and must not be claimed.
                    if (context.Door.isLocked)
                    {
                        context.Failure = "stillLocked";
                        return false;
                    }
                    context.Unlocked = true;
                }

                AnimatedObjectTrigger animated = context.AnimatedTrigger;
                if (animated != null && (!animated.isBool || !animated.boolValue))
                {
                    animated.TriggerAnimationNonPlayer(
                        playSecondaryAudios: false,
                        overrideBool: true,
                        setBoolFalse: false);
                }

                if (context.Door != null && !DoorIsOpen(context.Door))
                {
                    context.Door.OpenDoorAsEnemyServerRpc();
                    if (!DoorIsOpen(context.Door))
                        context.Door.OpenDoorAsEnemy();
                }
                return true;
            }
            catch (Exception e)
            {
                // Vanilla's own call decides what a door can take: UnlockDoor throws at
                // doorLockSFX.Stop() before it mutates anything, and the throw is reported.
                context.Failure = "error:" + e.GetType().Name;
                return false;
            }
        }

        /// <summary>
        /// #1305 E3: the one guard before vanilla's own <c>DoorLock.UnlockDoor</c>, which un-carves
        /// the obstacle before it writes <c>doorTrigger</c>, so a trigger-less door would be left
        /// half-unlocked. Every vanilla door has one; anything else vanilla's call decides.
        /// </summary>
        private static bool CanUnlockDoor(DoorLock door) => door != null && door.doorTrigger != null;

        private static AnimatedObjectTrigger ResolveAnimatedTrigger(DoorLock door)
        {
            return door != null
                ? door.GetComponent<AnimatedObjectTrigger>()
                    ?? door.GetComponentInParent<AnimatedObjectTrigger>()
                    ?? door.GetComponentInChildren<AnimatedObjectTrigger>(true)
                : null;
        }

        private static bool IsUsablePathGate(AnimatedObjectTrigger animated, bool requireInteractable = true)
            => IsUsablePathGate(animated, OpenerTriggerOf(animated), requireInteractable);

        private static bool IsUsablePathGate(AnimatedObjectTrigger animated, InteractTrigger trigger, bool requireInteractable)
        {
            if (animated == null || animated.triggerByChance || animated.triggerAnimator == null)
                return false;
            return trigger != null
                && (!requireInteractable || trigger.interactable)
                && !trigger.holdInteraction
                && !trigger.isLadder;
        }

        /// <summary>
        /// The InteractTrigger players use for <paramref name="animated"/>: on it, else above it, else the
        /// first below it, inactive or not.
        /// </summary>
        private static InteractTrigger OpenerTriggerOf(AnimatedObjectTrigger animated)
        {
            if (animated == null)
                return null;
            InteractTrigger trigger = animated.GetComponent<InteractTrigger>();
            if (trigger == null)
                trigger = animated.GetComponentInParent<InteractTrigger>();
            if (trigger == null)
                trigger = animated.GetComponentInChildren<InteractTrigger>(true);
            return trigger;
        }

        private static bool DoorIsOpen(DoorLock door)
        {
            if (door == null)
                return false;

            EnsureCompatibilityResolved();
            try
            {
                if (_doorOpenedField != null
                    && _doorOpenedField.GetValue(door) is bool fieldValue)
                {
                    return fieldValue;
                }
                if (_doorOpenedProperty != null
                    && _doorOpenedProperty.GetValue(door, null) is bool propertyValue)
                {
                    return propertyValue;
                }
            }
            catch (Exception e)
            {
                if (!_loggedMissingDoorState)
                {
                    _loggedMissingDoorState = true;
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blacksite] Door state adapter failed: {e.Message}");
                }
            }
            return false;
        }

        private static void EnsureCompatibilityResolved()
        {
            if (_compatibilityResolved)
                return;

            _compatibilityResolved = true;
            const BindingFlags flags = BindingFlags.Public
                | BindingFlags.NonPublic
                | BindingFlags.Instance;
            _doorOpenedField = typeof(DoorLock).GetField("isDoorOpened", flags)
                ?? typeof(DoorLock).GetField("isDoorOpen", flags);
            _doorOpenedProperty = typeof(DoorLock).GetProperty("isDoorOpened", flags)
                ?? typeof(DoorLock).GetProperty("isDoorOpen", flags);
            if (_doorOpenedField == null && _doorOpenedProperty == null)
            {
                _loggedMissingDoorState = true;
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts.Blacksite] Door interaction adapter disabled logical-state confirmation: " +
                    "DoorLock open state member is missing.");
            }
        }
    }
}
