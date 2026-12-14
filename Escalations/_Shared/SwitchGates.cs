using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCompany.Escalations.BlacksiteRetrieval;
namespace Y4NGZCompany.Escalations._Shared
{
    /// <summary>An actor that may hold a claim on a control: a Blacksite soldier or the Stranger's door opener.</summary>
    internal interface ISwitchOperator
    {
        /// <summary>Whether the claim this actor made with <paramref name="token"/> still stands: it is alive and that task is still the one it runs.</summary>
        bool HoldsSwitchClaim(object token);
    }

    /// <summary>What a route probe met, read by the asking actor; the reader keeps what it accepted.</summary>
    internal interface IRouteGateReader
    {
        bool TryRead(Collider collider, int interactableLayer, Vector3 probePoint);
    }

    /// <summary>
    /// The gates a modded interior opens from a control beside them, for both actors that open them: the
    /// Blacksite soldiers and the Stranger. Generic Interiors' bunker blast doors, Wesley's sewer gate and
    /// Fractured Complex's sliding doors are vanilla parts: a player <c>InteractTrigger</c> whose
    /// <c>onInteract</c> persistent call is <c>AnimatedObjectTrigger.TriggerAnimation</c> on a trigger whose
    /// <c>triggerAnimator</c> is an ANCESTOR of the blocking leaf, while that trigger itself sits on the lever,
    /// the crank or a sibling door manager - never above the leaf - so the soldiers'
    /// <c>BlacksiteDoorInteraction.AnimatedOwnerOf</c> cannot find it. SubSystems' hallway lever door keeps its
    /// trigger above the leaves, but its control is a 3 s hold, which no actor operates on the spot. A collider
    /// is such a gate when, on the host:
    /// R1 a control - an active, interactable InteractTrigger that is not a touch trigger, a ladder, a
    ///    special character animation, one-shot (triggerOnce) or a chance roll (RandomChanceTrigger) -
    ///    persistently calls TriggerAnimation or TriggerAnimationNonPlayer on an AnimatedObjectTrigger
    ///    with an animator and no chance roll;
    /// R2 that trigger's animator is the collider or one of its ancestors;
    /// R3 the collider is not on the InteractableObject layer: a layer-9 leaf stays DoorLock-only
    ///    (the asylum door, the Rubber Rooms trap doors);
    /// R4 the leaf has a NavMeshObstacle on the collider's GameObject or under its parent, that parent at
    ///    or below the animator (Wesley's Moons ship, rail, boss and bridge animators carry none): a
    ///    carving one, or, when none there carves, one that does not, for a bool operation only (a trigger
    ///    operation reads shut only by a carving obstacle, R6) - SubSystems' lever door, whose navmesh is
    ///    baked before the gate spawns, so the route runs through the shut leaves and only the obstacle's
    ///    avoidance stops a body, and a path through those obstacles reaches no control (<see cref="Refusal"/>);
    /// R4b the leaf is body-tall, 1.5 m of world bounds or more: Wesley's Toystore chests pass R1-R4
    ///    with a lid under 1.2 m, and a partial route's tail looks for gates in every direction;
    /// R5 there is one opening: the controls grouped by leaf operation (animator, animationString,
    ///    isBool) are one group, or exactly one group has a control whose hoverTip says "open" and not
    ///    "close" or "shut"; anything else is ambiguous;
    /// R6 it is operable now (<see cref="IsOperableNow"/>, asked again right before the control is
    ///    operated): the control is still usable; a bool operation's bool is still false, and a trigger
    ///    operation's leaf still carves where the probe met it - one of its carving obstacles is on and
    ///    its own box, in its own axes and 0.5 m wider, holds that point; and the animator is neither in
    ///    transition nor part-way through its state;
    /// R7 one actor operates it: a control is claimed by the actor whose task operates it until that
    ///    task ends, and any other actor blocked by the same leaf, soldier or Stranger, waits.
    /// R8 it is not an opener left to players (<see cref="IsExcluded"/>): the Atlantic vault chamber, a
    ///    Wesley secondary objective, is still a leaf - a cart it stops waits - but no actor is handed
    ///    it, walks to its lever or fires it.
    /// The trigger that moves the leaf must be network-spawned, or its call would move the leaf on the
    /// host alone: an unspawned one is refused (notSpawned) and never fired. A leaf whose control task
    /// failed is refused by every actor for 30 s (backoff). The controls, inactive ones included, are
    /// indexed once a round, and the claims and backoffs go with them, all keyed like the soldiers' round
    /// doors (the RoundManager and <see cref="BlacksiteEntranceInteraction.GetRoundKey"/>). Wesley's own
    /// NetworkBehaviour openers (puzzles, keyed and progression doors) are not controls. An actor walks to
    /// its control's stand point and operates the control only standing there (<see cref="Operate"/>).
    /// </summary>
    internal static partial class SwitchGates
    {
        /// <summary>The one stand rule: an actor has arrived when its body is within this, horizontally, of the stand point.</summary>
        internal const float StandArrivalMetres = .6f;
        // Both actors' task clocks: the stand point is re-issued this often while the body walks to it, the
        // control must be reached inside this, and the leaf has this long to clear once it is operated.
        internal const float StandIssueSeconds = .22f;
        internal const float ApproachSeconds = 20f;
        internal const float ConfirmSeconds = 10f;
        // A press control is held this long, a hold control its own timeToHold up to this.
        private const float PressSeconds = .4f;
        private const float MaxHoldSeconds = 3f;
        // R4b: a door stops a standing body; a chest lid does not.
        private const float MinLeafHeight = 1.5f;
        // The stand point is the navmesh within this of the control.
        private const float StandSampleMetres = 1.5f;
        // Confirm: a leaf's obstacle this far from where it stood has left the route.
        private const float ObstacleMovedMetres = 1f;
        // R6: a trigger operation's leaf is shut while one of its carving obstacles' box, this many metres
        // wider in the obstacle's own axes, holds the probe point.
        private const float CarveBoundsSlack = .5f;
        // A leaf whose control task failed is left alone this long, by every actor.
        private const float BackoffSeconds = 30f;
        // R8: no actor ever operates an opener whose animator, or an ancestor of it, is named here - the
        // Atlantic vault chamber's root, a Wesley secondary objective players raise.
        private static readonly string[] ExcludedOpenerNames = { "VaultChamberContainer" };

        /// <summary>
        /// One control driving one animator: the call that drives it and, shared by every binding of
        /// that control, all of the control's AnimatedObjectTrigger calls in their authored order.
        /// </summary>
        internal sealed class Binding
        {
            internal InteractTrigger Control;
            internal Animator Animator;
            internal AnimatedObjectTrigger Trigger;
            internal AnimatedObjectTrigger[] Calls;
        }

        /// <summary>
        /// A control-driven leaf a probe met. <see cref="Lead"/> is a binding of its one opening, null
        /// when that opening is ambiguous (R5); <see cref="Animator"/> is the leaf's animator, the gate the
        /// actor holds. The probe point and radius are the sphere the leaf must leave to read cleared.
        /// </summary>
        internal struct Gate
        {
            internal Collider Leaf;
            internal Binding Lead;
            internal Animator Animator;
            internal Vector3 ProbePoint;
            internal float ProbeRadius;
        }

        /// <summary>
        /// The obstacles R4 found for a leaf when its task began (<see cref="ObstaclesOf"/>), where each
        /// stood and whether they carve, for Confirm (<see cref="LeafCleared"/>).
        /// </summary>
        internal struct LeafObstacles
        {
            internal NavMeshObstacle[] Obstacles;
            internal Vector3[] At;
            internal bool Carving;
        }

        private struct Operator
        {
            internal ISwitchOperator Actor;
            internal object Token;
        }

        private static readonly Dictionary<Transform, List<Binding>> ByAnimator = new Dictionary<Transform, List<Binding>>();
        private static readonly Dictionary<InteractTrigger, Operator> Operators = new Dictionary<InteractTrigger, Operator>();
        // Probes run every held frame: the per-query lists are reused, never allocated.
        private static readonly List<Binding> Candidates = new List<Binding>(8);
        private static readonly List<NavMeshObstacle> Obstacles = new List<NavMeshObstacle>(4);
        private static readonly List<AnimatedObjectTrigger> CallBuffer = new List<AnimatedObjectTrigger>(4);
        // The stand check's scratch: a non-carving leaf's obstacles, copied out of Obstacles (CarvesAt and
        // CollectBindings refill it), and the stand path's corners.
        private static readonly List<NavMeshObstacle> ShutObstacles = new List<NavMeshObstacle>(4);
        private static readonly Vector3[] StandCorners = new Vector3[64];
        private static RoundManager _indexRound;
        private static int _indexRoundKey = int.MinValue;
        // The leaves whose control task failed, by animator, and until when every actor leaves them alone.
        private static readonly Dictionary<Animator, float> BackoffUntil = new Dictionary<Animator, float>();
        // R8, per animator, walked once a round: whether it is or sits under an excluded opener.
        private static readonly Dictionary<Animator, bool> ExcludedAnimators = new Dictionary<Animator, bool>();

        /// <summary>
        /// Step 2 of the soldiers' gate test: whether <paramref name="owner"/> - the trigger
        /// <c>AnimatedOwnerOf</c> found above a leaf - is the call of <paramref name="trigger"/>, the
        /// InteractTrigger the hand's usable-gate test reads for it, so the hand may operate it on the tick
        /// it meets the leaf: <paramref name="trigger"/> has no persistent <c>onInteract</c> call (a gate a
        /// fixture builds or code wires), or it passes R1's authored half - not a touch trigger, a ladder or a
        /// special character animation - and persistently calls TriggerAnimation or TriggerAnimationNonPlayer
        /// on <paramref name="owner"/>. Fractured Complex's <c>SlidingDoorAnimContainer</c> carries
        /// <c>AutoOpen</c>, <c>Open</c> and <c>Slam</c> on the leaves' animator root and its touch triggers
        /// <c>Cube</c> and <c>Cube (1)</c> call <c>Slam</c>; which trigger and which InteractTrigger answer is
        /// the prefab's component and child order. AutoOpen, Slam and a touch trigger never pass, so that door
        /// goes to its controls (<see cref="HasControls"/>) whatever the order. Authored data only, no allocation.
        /// </summary>
        internal static bool IsOwnOpener(AnimatedObjectTrigger owner, InteractTrigger trigger)
        {
            if (owner == null || trigger == null)
                return false;
            int count = trigger.onInteract == null ? 0 : trigger.onInteract.GetPersistentEventCount();
            if (count == 0)
                return true;
            if (trigger.touchTrigger || trigger.isLadder || trigger.specialCharacterAnimation)
                return false;
            for (int i = 0; i < count; i++)
            {
                if (trigger.onInteract.GetPersistentTarget(i) == owner
                    && IsTriggerAnimation(trigger.onInteract.GetPersistentMethodName(i)))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Step 2's other half: whether an indexed control (R1's authored half: a control that is not
        /// interactable right now still decides who opens its door) drives <paramref name="animator"/>. A
        /// leaf whose owner trigger is not its own opener's call (<see cref="IsOwnOpener"/>) is a control
        /// gate when one does (step 3, <see cref="TryClassify"/>) and no gate at all when none does.
        /// </summary>
        internal static bool HasControls(Animator animator)
        {
            if (animator == null)
                return false;
            EnsureIndex();
            if (!ByAnimator.TryGetValue(animator.transform, out List<Binding> bindings))
                return false;
            for (int i = 0; i < bindings.Count; i++)
            {
                if (bindings[i].Control != null && bindings[i].Trigger != null)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The control-driven gate <paramref name="collider"/> is a leaf of (R1-R6), or false, met by a
        /// probe at <paramref name="probePoint"/>. True with a null <see cref="Gate.Lead"/> when the leaf
        /// has no one opening (R5), which <see cref="Refusal"/> refuses as ambiguous. R6 failing is no gate
        /// at all: a leaf that reads open is walked through and one in motion is waited out. The lead is a
        /// binding whose trigger is spawned when one is; an unspawned lead is <see cref="Refusal"/>'s to
        /// refuse. The caller fills in the probe radius.
        /// </summary>
        internal static bool TryClassify(Collider collider, int interactableLayer, Vector3 probePoint, out Gate gate)
        {
            gate = default;
            if (!IsLeafShape(collider, interactableLayer))
                return false;
            EnsureIndex();
            if (ByAnimator.Count == 0 || !CollectBindings(collider, usableOnly: true))
                return false;

            Binding opening = null;
            int operations = 0;
            for (int i = 0; i < Candidates.Count; i++)
            {
                if (!FirstOfOperation(i))
                    continue;
                operations++;
                opening = Candidates[i];
            }
            if (operations > 1)
            {
                opening = null;
                int openings = 0;
                for (int i = 0; i < Candidates.Count; i++)
                {
                    if (!FirstOfOperation(i) || !OperationOpens(Candidates[i]))
                        continue;
                    openings++;
                    opening = Candidates[i];
                }
                if (openings != 1)
                {
                    gate = new Gate { Leaf = collider, Animator = Candidates[0].Animator, ProbePoint = probePoint };
                    return true;
                }
            }

            Binding lead = null;
            for (int i = 0; i < Candidates.Count; i++)
            {
                Binding candidate = Candidates[i];
                if (!SameOperation(candidate, opening) || !IsShut(candidate.Trigger))
                    continue;
                if (lead == null)
                    lead = candidate;
                if (IsSpawned(candidate.Trigger))
                {
                    lead = candidate;
                    break;
                }
            }
            if (lead == null || !IsOperableNow(lead, collider, probePoint))
                return false;
            gate = new Gate { Leaf = collider, Lead = lead, Animator = lead.Animator, ProbePoint = probePoint };
            return true;
        }

        /// <summary>
        /// R6, asked when the probe classifies the leaf and again right before the control is operated,
        /// because in the up to 23 s of the approach a player, another control or a level event can move
        /// the leaf or power the control down: the control is still usable (R1's live half), its operation
        /// still shut - a bool still false; a trigger, which toggles, only while the leaf still carves where
        /// the probe met it (<see cref="CarvesAt"/>) - and the leaf's animator is still. Allocation-free: the
        /// probe asks it every held frame.
        /// </summary>
        internal static bool IsOperableNow(Binding binding, Collider leaf, Vector3 probePoint)
            => binding != null && binding.Trigger != null && binding.Animator != null
                && IsUsable(binding.Control)
                && (binding.Trigger.isBool ? !binding.Trigger.boolValue : CarvesAt(leaf, binding.Animator, probePoint))
                && IsStill(binding.Animator);

        /// <summary>
        /// Whether a <c>TriggerAnimationNonPlayer</c> on <paramref name="trigger"/> reaches every peer: its
        /// NetworkBehaviour is spawned (<c>NetworkBehaviour.IsSpawned</c>). An unspawned trigger moves the
        /// host's animator before its RPC fails, so an actor would walk through a leaf clients still see
        /// shut: <see cref="Refusal"/> refuses it (notSpawned) and <see cref="Operate"/> never fires it.
        /// </summary>
        internal static bool IsSpawned(AnimatedObjectTrigger trigger) => trigger != null && trigger.IsSpawned;

        /// <summary>
        /// A control task for the leaf <paramref name="animator"/> moves ended without clearing it (the
        /// control was not reached, the leaf stayed shut or changed, the actor left the stand point, the
        /// operation threw): every actor leaves that leaf alone for 30 s, so a leaf that never clears does
        /// not loop lever, leaf, lever with a replicated operation and its audio on every pass. The round key
        /// resets it.
        /// </summary>
        internal static void BackOff(Animator animator)
        {
            if (animator != null)
                BackoffUntil[animator] = Time.time + BackoffSeconds;
        }

        internal static bool IsBackedOff(Animator animator)
            => animator != null && BackoffUntil.TryGetValue(animator, out float until) && Time.time < until;

        /// <summary>
        /// R8: whether <paramref name="animator"/> - a binding's or an AnimatedObjectTrigger's
        /// <c>triggerAnimator</c> - is, or sits under, an opener no actor operates
        /// (<see cref="ExcludedOpenerNames"/>, an ordinal name match: the Atlantic vault chamber). Its leaf
        /// is still a leaf (<see cref="TryClassify"/>, <see cref="IsControlLeaf"/>), but <see cref="Refusal"/>
        /// refuses it (excluded), the soldiers never operate its owner trigger on the spot,
        /// <see cref="TryPickControl"/> never picks its controls and <see cref="Operate"/> never fires it. A
        /// Transform's name is a new string on every read, so each animator is walked once a round and its
        /// answer kept with the index: the probe's later questions allocate nothing.
        /// </summary>
        internal static bool IsExcluded(Animator animator)
        {
            if (animator == null)
                return false;
            EnsureIndex();
            if (ExcludedAnimators.TryGetValue(animator, out bool excluded))
                return excluded;
            for (Transform t = animator.transform; t != null && !excluded; t = t.parent)
            {
                string name = t.name;
                for (int i = 0; i < ExcludedOpenerNames.Length && !excluded; i++)
                    excluded = string.Equals(name, ExcludedOpenerNames[i], StringComparison.Ordinal);
            }
            ExcludedAnimators[animator] = excluded;
            return excluded;
        }

        /// <summary>
        /// <c>BlacksiteDoorInteraction.IsDoorLeaf</c>'s half: a leaf a control opens (R1-R4b), open or
        /// shut, its control interactable or not.
        /// </summary>
        internal static bool IsControlLeaf(Collider collider, int interactableLayer)
        {
            if (!IsLeafShape(collider, interactableLayer))
                return false;
            EnsureIndex();
            return ByAnimator.Count > 0 && CollectBindings(collider, usableOnly: false);
        }

        /// <summary>
        /// Why <paramref name="asker"/> does not take <paramref name="gate"/>, asked in this order: it is left
        /// to players (excluded, R8), its opening is ambiguous (R5), the trigger that moves it is not
        /// network-spawned (notSpawned), a task for it failed less than 30 s ago (backoff), another actor's
        /// task holds a control of it (controlBusy, R7), or no control has a stand point
        /// <paramref name="agent"/> reaches on a complete path that, for a leaf whose obstacles do not carve,
        /// crosses none of them (controlUnreachable; <paramref name="path"/> is the scratch). Null otherwise,
        /// with the nearest usable control and its stand point.
        /// </summary>
        internal static string Refusal(in Gate gate, ISwitchOperator asker, NavMeshAgent agent, NavMeshPath path, out Binding control, out Vector3 stand)
        {
            control = null;
            stand = default;
            return IsExcluded(gate.Animator) ? "excluded"
                : gate.Lead == null ? "ambiguous"
                : !IsSpawned(gate.Lead.Trigger) ? "notSpawned"
                : IsBackedOff(gate.Animator) ? "backoff"
                : IsBusy(gate.Lead, asker) ? "controlBusy"
                : !TryPickControl(gate, agent, path, out control, out stand) ? "controlUnreachable"
                : null;
        }

        /// <summary>
        /// R7: <paramref name="actor"/> claims <paramref name="binding"/>'s control for the task it names with
        /// <paramref name="token"/>. Soldiers and the Stranger share the table, so they never work one control
        /// at once.
        /// </summary>
        internal static void Claim(Binding binding, ISwitchOperator actor, object token)
        {
            if (binding != null && binding.Control != null)
                Operators[binding.Control] = new Operator { Actor = actor, Token = token };
        }

        internal static void Release(Binding binding, object token)
        {
            if (binding != null && binding.Control != null
                && Operators.TryGetValue(binding.Control, out Operator held) && ReferenceEquals(held.Token, token))
                Operators.Remove(binding.Control);
        }

        /// <summary>How long an actor holds <paramref name="control"/> before operating it: a press 0.4 s, a hold control its own timeToHold up to 3 s.</summary>
        internal static float HoldSeconds(InteractTrigger control)
            => control.holdInteraction ? Mathf.Clamp(control.timeToHold, 0f, MaxHoldSeconds) : PressSeconds;

        /// <summary>Where <paramref name="control"/> is: its own collider's centre while that collider is enabled, else its transform.</summary>
        internal static Vector3 ControlPoint(InteractTrigger control)
        {
            Collider trigger = control.GetComponent<Collider>();
            return trigger != null && trigger.enabled ? trigger.bounds.center : control.transform.position;
        }

        /// <summary>Both actors' operate lines' distance: horizontal metres from <paramref name="body"/> to <paramref name="control"/> (<see cref="ControlPoint"/>); NaN once the control is gone.</summary>
        internal static float ControlMetres(InteractTrigger control, Vector3 body)
        {
            if (control == null)
                return float.NaN;
            Vector3 offset = ControlPoint(control) - body;
            offset.y = 0f;
            return offset.magnitude;
        }

        /// <summary>The one stand rule: <paramref name="body"/> within <see cref="StandArrivalMetres"/> of <paramref name="stand"/>, horizontally.</summary>
        internal static bool HasArrived(Vector3 body, Vector3 stand)
        {
            float dx = body.x - stand.x;
            float dz = body.z - stand.z;
            return dx * dx + dz * dz <= StandArrivalMetres * StandArrivalMetres;
        }

        /// <summary>
        /// R7: another living actor's task, not yet ended and still the one it runs, holds a control of this
        /// opening. No clock: a claim whose task ended, whose actor died or was destroyed, or whose task its
        /// actor dropped (an interrupt) is free.
        /// </summary>
        private static bool IsBusy(Binding lead, ISwitchOperator asker)
        {
            if (lead == null || lead.Animator == null
                || !ByAnimator.TryGetValue(lead.Animator.transform, out List<Binding> bindings))
                return false;
            for (int i = 0; i < bindings.Count; i++)
            {
                Binding binding = bindings[i];
                if (binding.Control == null || binding.Trigger == null || !SameOperation(binding, lead))
                    continue;
                if (Operators.TryGetValue(binding.Control, out Operator held) && !ReferenceEquals(held.Actor, asker) && Holds(held))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The control of this opening the body walks to: the nearest usable one whose trigger is spawned
        /// and not excluded (R8), and whose stand point - the navmesh within 1.5 m of the control
        /// (<see cref="ControlPoint"/>), sampled first at the body's own height because a lever or valve
        /// hangs 1.5-2.2 m above its floor, then at the control itself - is reached from the body on a
        /// COMPLETE path. The navmesh of a leaf whose obstacles do not carve runs through the shut leaf, so
        /// there a complete path from its far side reaches the control too: a path that crosses one of those
        /// obstacles (<see cref="CrossesShutLeaf"/>) does not count. False when none is.
        /// </summary>
        private static bool TryPickControl(in Gate gate, NavMeshAgent agent, NavMeshPath path, out Binding chosen, out Vector3 stand)
        {
            chosen = null;
            stand = default;
            Binding lead = gate.Lead;
            if (lead == null || lead.Animator == null || agent == null
                || !ByAnimator.TryGetValue(lead.Animator.transform, out List<Binding> bindings))
                return false;
            ShutObstacles.Clear();
            if (gate.Leaf != null && !CollectObstacles(gate.Leaf, lead.Animator.transform))
                ShutObstacles.AddRange(Obstacles);
            Obstacles.Clear();
            Vector3 body = agent.nextPosition;
            var filter = new NavMeshQueryFilter { agentTypeID = agent.agentTypeID, areaMask = agent.areaMask };
            float best = float.PositiveInfinity;
            for (int i = 0; i < bindings.Count; i++)
            {
                Binding binding = bindings[i];
                if (binding.Trigger == null || !IsUsable(binding.Control) || !SameOperation(binding, lead) || !IsShut(binding.Trigger)
                    || !IsSpawned(binding.Trigger) || IsExcluded(binding.Animator))
                    continue;
                float metres = (binding.Control.transform.position - body).sqrMagnitude;
                if (metres >= best || !TryFindStand(binding.Control, body, filter, path, out Vector3 point))
                    continue;
                best = metres;
                chosen = binding;
                stand = point;
            }
            ShutObstacles.Clear();
            return chosen != null;
        }

        /// <summary>
        /// The operation, only from the stand point: an actor whose <paramref name="body"/> has not arrived
        /// at <paramref name="stand"/> (<see cref="HasArrived"/>) operates nothing and gets false. Then
        /// every AnimatedObjectTrigger call the control's <c>onInteract</c> authors, in order, through
        /// vanilla's own <c>TriggerAnimationNonPlayer(playSecondaryAudios: false, overrideBool: true,
        /// setBoolFalse: false)</c>. A bool already true is skipped, so a lever that is already over is not
        /// thrown back. So is a call whose trigger has no animator, because the non-player path would throw
        /// on it where the player's path does nothing; a chance-roll trigger, whose roll vanilla seeds
        /// through a players manager it never assigns; an unspawned trigger (<see cref="IsSpawned"/>), whose
        /// call would move the host's animator alone; and an excluded one (<see cref="IsExcluded"/>, R8),
        /// which no actor ever fires.
        ///
        /// Why this call and nothing else. <c>TriggerAnimationNonPlayer</c> is the replicated one: it
        /// moves the host's animator, then sends <c>UpdateAnimServerRpc</c> (a bool) or
        /// <c>UpdateAnimTriggerServerRpc</c> (a trigger), both <c>RequireOwnership = false</c>, which the
        /// host runs into <c>UpdateAnimClientRpc</c> / <c>UpdateAnimTriggerClientRpc</c> and so moves the
        /// leaf on every peer. For a trigger it sets <c>localPlayerTriggered</c> first, so the host's own
        /// ClientRpc returns without firing the animation a second time. A bool's ServerRpc names no player
        /// (-1), so the host runs its own ClientRpc too: the same SetBool again, which changes nothing, and
        /// the clip's audio (and any audible noise) a second time on the host alone; clients apply it once.
        /// That is vanilla's non-player call, shared by the soldiers' one-tick opening. Poking
        /// <c>triggerAnimator</c> directly would move the leaf on the host alone. The control's other
        /// listeners are never invoked, and neither are <c>InteractTrigger.Interact</c> or
        /// <c>onInteract.Invoke</c>: they are written for the player who pressed the control (JLL's
        /// <c>JClientSync</c>, <c>FluctuateCompanyBuyingRate</c>, AudioSource plays, <c>KillLocalPlayer</c>
        /// - which would kill the host's own player) and their
        /// <c>PlayerControllerB</c> argument, its hold timer and its cooldown.
        ///
        /// <paramref name="calls"/> counts the calls issued, so a throw part-way still reports them.
        /// </summary>
        internal static bool Operate(Binding binding, Vector3 body, Vector3 stand, ref int calls)
        {
            if (!HasArrived(body, stand)) return false;
            AnimatedObjectTrigger[] triggers = binding.Calls;
            for (int i = 0; i < triggers.Length; i++)
            {
                AnimatedObjectTrigger aot = triggers[i];
                if (aot == null || aot.triggerAnimator == null || aot.triggerByChance || !IsSpawned(aot) || IsExcluded(aot.triggerAnimator)
                    || aot.isBool && aot.boolValue)
                    continue;
                aot.TriggerAnimationNonPlayer(playSecondaryAudios: false, overrideBool: true, setBoolFalse: false);
                calls++;
            }
            return true;
        }

        /// <summary>
        /// The obstacles R4 finds for <paramref name="leaf"/> (<see cref="CollectObstacles"/>) and where each
        /// stood, for Confirm. Once a task.
        /// </summary>
        internal static LeafObstacles ObstaclesOf(Collider leaf, Animator animator)
        {
            Obstacles.Clear();
            bool carving = leaf != null && CollectObstacles(leaf, animator != null ? animator.transform : null);
            var found = new LeafObstacles { Obstacles = Obstacles.ToArray(), Carving = carving };
            Obstacles.Clear();
            found.At = new Vector3[found.Obstacles.Length];
            for (int i = 0; i < found.Obstacles.Length; i++)
                found.At[i] = found.Obstacles[i].transform.position;
            return found;
        }

        /// <summary>
        /// Confirm: the leaf is off the route - its collider gone, disabled or out of the sphere where the
        /// probe met it, or every obstacle R4 found for it (<see cref="ObstaclesOf"/>) gone: destroyed, off,
        /// 1 m from where it stood or, for a carving one, no longer carving - and its animator is not in a
        /// transition. The obstacle half covers a probe that met a static part of the leaf's prefab: Wesley's
        /// sewer gate frame (<c>SmallGateFrame</c>) shares the gate's parent and so its carving obstacle, and
        /// its bounds, which enclose the gate's, never move while the gate itself is set inactive.
        /// </summary>
        internal static bool LeafCleared(
            Collider leaf,
            Animator animator,
            Vector3 probePoint,
            float probeRadius,
            in LeafObstacles obstacles)
        {
            bool off = leaf == null || !leaf.enabled || !leaf.gameObject.activeInHierarchy
                || leaf.bounds.SqrDistance(probePoint) > probeRadius * probeRadius
                || ObstaclesGone(obstacles);
            return off && (!IsPlaying(animator) || !animator.IsInTransition(0));
        }

        private static bool ObstaclesGone(in LeafObstacles found)
        {
            if (found.Obstacles == null || found.Obstacles.Length == 0)
                return false;
            for (int i = 0; i < found.Obstacles.Length; i++)
            {
                NavMeshObstacle obstacle = found.Obstacles[i];
                if (obstacle != null && obstacle.isActiveAndEnabled && (obstacle.carving || !found.Carving)
                    && (obstacle.transform.position - found.At[i]).sqrMagnitude <= ObstacleMovedMetres * ObstacleMovedMetres)
                    return false;
            }
            return true;
        }

        private static void EnsureIndex()
        {
            RoundManager round = RoundManager.Instance;
            int roundKey = BlacksiteEntranceInteraction.GetRoundKey();
            if (ReferenceEquals(round, _indexRound) && roundKey == _indexRoundKey)
                return;
            _indexRound = round;
            _indexRoundKey = roundKey;
            ByAnimator.Clear();
            Operators.Clear();
            BackoffUntil.Clear();
            ExcludedAnimators.Clear();
            InteractTrigger[] controls = UnityEngine.Object.FindObjectsOfType<InteractTrigger>(true);
            for (int i = 0; i < controls.Length; i++)
                Index(controls[i]);
        }

        // R1's authored half: the control's flags and its persistent AnimatedObjectTrigger calls.
        private static void Index(InteractTrigger control)
        {
            if (control == null || control.onInteract == null
                || control.touchTrigger || control.isLadder || control.specialCharacterAnimation
                || control.triggerOnce || control.RandomChanceTrigger)
                return;
            CallBuffer.Clear();
            int count = control.onInteract.GetPersistentEventCount();
            for (int i = 0; i < count; i++)
            {
                if (control.onInteract.GetPersistentTarget(i) is AnimatedObjectTrigger call && call != null
                    && IsTriggerAnimation(control.onInteract.GetPersistentMethodName(i)))
                    CallBuffer.Add(call);
            }
            if (CallBuffer.Count == 0)
                return;
            AnimatedObjectTrigger[] calls = CallBuffer.ToArray();
            for (int i = 0; i < calls.Length; i++)
            {
                AnimatedObjectTrigger call = calls[i];
                if (call.triggerAnimator == null || call.triggerByChance || Array.IndexOf(calls, call) < i)
                    continue;
                Transform key = call.triggerAnimator.transform;
                if (!ByAnimator.TryGetValue(key, out List<Binding> bindings))
                    ByAnimator[key] = bindings = new List<Binding>(2);
                bindings.Add(new Binding { Control = control, Animator = call.triggerAnimator, Trigger = call, Calls = calls });
            }
        }

        private static bool IsTriggerAnimation(string method)
            => method == nameof(AnimatedObjectTrigger.TriggerAnimation)
                || method == nameof(AnimatedObjectTrigger.TriggerAnimationNonPlayer);

        // R3 and R4b.
        private static bool IsLeafShape(Collider collider, int interactableLayer)
            => collider != null && collider.gameObject.layer != interactableLayer
                && collider.bounds.size.y >= MinLeafHeight;

        // R2 with R4 per animator, and R1's live half when asked: every binding whose animator is the
        // collider or above it, into Candidates; over a leaf whose obstacles do not carve, bool operations only.
        private static bool CollectBindings(Collider collider, bool usableOnly)
        {
            Candidates.Clear();
            for (Transform t = collider.transform; t != null; t = t.parent)
            {
                if (!ByAnimator.TryGetValue(t, out List<Binding> bindings))
                    continue;
                int obstacles = -1;
                bool carves = false;
                for (int i = 0; i < bindings.Count; i++)
                {
                    Binding binding = bindings[i];
                    if (binding.Trigger == null || binding.Animator == null
                        || (usableOnly ? !IsUsable(binding.Control) : binding.Control == null))
                        continue;
                    if (obstacles < 0)
                    {
                        carves = CollectObstacles(collider, t);
                        obstacles = Obstacles.Count;
                        Obstacles.Clear();
                    }
                    if (obstacles == 0)
                        break;
                    if (carves || binding.Trigger.isBool)
                        Candidates.Add(binding);
                }
            }
            return Candidates.Count > 0;
        }

        // R4: the obstacles of a leaf, into Obstacles - a carving one on the leaf itself, else those on it or
        // under its parent while that parent is at or below the animator: the carving ones when any there
        // carves, else the ones that do not. Inactive obstacles count: a leaf whose animation hides its
        // obstacle is a leaf. True when they carve. No allocation.
        private static bool CollectObstacles(Collider leaf, Transform animator)
        {
            Obstacles.Clear();
            NavMeshObstacle own = leaf.GetComponent<NavMeshObstacle>();
            if (own != null && own.carving)
            {
                Obstacles.Add(own);
                return true;
            }
            Transform parent = leaf.transform.parent;
            if (animator != null && parent != null && parent.IsChildOf(animator))
                parent.GetComponentsInChildren(true, Obstacles);
            else if (own != null)
                Obstacles.Add(own);
            bool carving = false;
            for (int i = 0; i < Obstacles.Count && !carving; i++)
                carving = Obstacles[i].carving;
            for (int i = Obstacles.Count - 1; i >= 0; i--)
            {
                if (Obstacles[i].carving != carving)
                    Obstacles.RemoveAt(i);
            }
            return carving;
        }

        // R1's live half.
        private static bool IsUsable(InteractTrigger control)
            => control != null && control.interactable && control.gameObject.activeInHierarchy;

        // R6's bool half, per trigger: a bool operates while it is false. A trigger toggles, so whether
        // its leaf is shut is the leaf's own (CarvesAt).
        private static bool IsShut(AnimatedObjectTrigger trigger) => !trigger.isBool || !trigger.boolValue;

        // R6's trigger half: one of the carving obstacles R4 finds for the leaf is on, carving and holds the
        // probe point in its own box 0.5 m wider (Covers). A leaf whose obstacle went off or moved away, and a
        // static frame sharing the obstacle of a gate that rose, are not shut. No allocation.
        private static bool CarvesAt(Collider leaf, Animator animator, Vector3 point)
        {
            if (leaf == null)
                return false;
            NavMeshObstacle own = leaf.GetComponent<NavMeshObstacle>();
            if (own != null && own.carving)
                return Covers(own, point);
            Transform parent = leaf.transform.parent;
            if (animator == null || parent == null || !parent.IsChildOf(animator.transform))
                return false;
            parent.GetComponentsInChildren(true, Obstacles);
            bool covers = false;
            for (int i = 0; i < Obstacles.Count && !covers; i++)
                covers = Obstacles[i] != null && Covers(Obstacles[i], point);
            Obstacles.Clear();
            return covers;
        }

        // An obstacle that is on and carving, whose shape in its own axes - a box's size, a capsule's
        // radius across and height along its local Y, the axis NavMeshObstacle stands a capsule on - 0.5 m
        // wider on every side, holds the point. Tested in local space so a rotated obstacle (Generic's
        // Checkpoint Diagonal doors at 45 degrees) is no looser than an aligned one; the slack is metres,
        // so it is divided by the scale on each axis. A collapsed scale carves nothing.
        private static bool Covers(NavMeshObstacle obstacle, Vector3 point)
        {
            if (!obstacle.isActiveAndEnabled || !obstacle.carving)
                return false;
            Transform transform = obstacle.transform;
            Vector3 scale = transform.lossyScale;
            float sx = Mathf.Abs(scale.x), sy = Mathf.Abs(scale.y), sz = Mathf.Abs(scale.z);
            if (sx < 1e-4f || sy < 1e-4f || sz < 1e-4f)
                return false;
            Vector3 half = obstacle.shape == NavMeshObstacleShape.Box
                ? obstacle.size * .5f
                : new Vector3(obstacle.radius, obstacle.height * .5f, obstacle.radius);
            Vector3 l = transform.InverseTransformPoint(point) - obstacle.center;
            return Mathf.Abs(l.x) <= Mathf.Abs(half.x) + CarveBoundsSlack / sx
                && Mathf.Abs(l.y) <= Mathf.Abs(half.y) + CarveBoundsSlack / sy
                && Mathf.Abs(l.z) <= Mathf.Abs(half.z) + CarveBoundsSlack / sz;
        }

        // R6's second half: neither in a transition nor part-way through its state. An animator that is
        // not playing a controller cannot be moving.
        private static bool IsStill(Animator animator)
            => !IsPlaying(animator)
                || (!animator.IsInTransition(0) && animator.GetCurrentAnimatorStateInfo(0).normalizedTime >= 1f);

        private static bool IsPlaying(Animator animator)
            => animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null;

        private static bool FirstOfOperation(int index)
        {
            for (int i = 0; i < index; i++)
            {
                if (SameOperation(Candidates[i], Candidates[index]))
                    return false;
            }
            return true;
        }

        // R5: one leaf operation is one animator, one animationString and one isBool.
        private static bool SameOperation(Binding a, Binding b)
            => a.Animator == b.Animator
                && a.Trigger.isBool == b.Trigger.isBool
                && string.Equals(a.Trigger.animationString, b.Trigger.animationString, StringComparison.Ordinal);

        private static bool OperationOpens(Binding operation)
        {
            for (int i = 0; i < Candidates.Count; i++)
            {
                if (SameOperation(Candidates[i], operation) && Opens(Candidates[i].Control.hoverTip))
                    return true;
            }
            return false;
        }

        private static bool Opens(string hoverTip)
            => hoverTip != null
                && hoverTip.IndexOf("open", StringComparison.OrdinalIgnoreCase) >= 0
                && hoverTip.IndexOf("close", StringComparison.OrdinalIgnoreCase) < 0
                && hoverTip.IndexOf("shut", StringComparison.OrdinalIgnoreCase) < 0;

        // A claim holds while its actor is alive - a destroyed Unity object is not - and still runs the task
        // the claim names.
        private static bool Holds(in Operator held)
            => (held.Actor is UnityEngine.Object o ? o != null : held.Actor != null)
                && held.Actor.HoldsSwitchClaim(held.Token);

        private static bool TryFindStand(InteractTrigger control, Vector3 body, NavMeshQueryFilter filter, NavMeshPath path, out Vector3 stand)
        {
            Vector3 centre = ControlPoint(control);
            return TryStandAt(new Vector3(centre.x, body.y, centre.z), body, filter, path, out stand)
                || TryStandAt(centre, body, filter, path, out stand);
        }

        private static bool TryStandAt(Vector3 near, Vector3 body, NavMeshQueryFilter filter, NavMeshPath path, out Vector3 stand)
        {
            stand = near;
            if (!NavMesh.SamplePosition(near, out NavMeshHit hit, StandSampleMetres, filter))
                return false;
            stand = hit.position;
            return NavMesh.CalculatePath(body, stand, filter, path) && path.status == NavMeshPathStatus.PathComplete
                && !CrossesShutLeaf(path);
        }

        // Whether the stand path crosses one of a non-carving leaf's obstacles (ShutObstacles) in that obstacle's
        // own XZ plane (PlanGeometry.SegmentCrossesBox), a capsule as its bounding box. An obstacle that is off,
        // or whose scale collapsed, blocks nothing. No allocation.
        private static bool CrossesShutLeaf(NavMeshPath path)
        {
            if (ShutObstacles.Count == 0)
                return false;
            int count = path.GetCornersNonAlloc(StandCorners);
            for (int o = 0; o < ShutObstacles.Count; o++)
            {
                NavMeshObstacle obstacle = ShutObstacles[o];
                if (obstacle == null || !obstacle.isActiveAndEnabled)
                    continue;
                Transform transform = obstacle.transform;
                Vector3 scale = transform.lossyScale;
                if (Mathf.Abs(scale.x) < 1e-4f || Mathf.Abs(scale.y) < 1e-4f || Mathf.Abs(scale.z) < 1e-4f)
                    continue;
                Vector3 half = obstacle.shape == NavMeshObstacleShape.Box
                    ? obstacle.size * .5f
                    : new Vector3(obstacle.radius, obstacle.height * .5f, obstacle.radius);
                for (int i = 1; i < count; i++)
                {
                    if (PlanGeometry.SegmentCrossesBox(transform.InverseTransformPoint(StandCorners[i - 1]) - obstacle.center,
                            transform.InverseTransformPoint(StandCorners[i]) - obstacle.center, half))
                        return true;
                }
            }
            return false;
        }
    }
}
