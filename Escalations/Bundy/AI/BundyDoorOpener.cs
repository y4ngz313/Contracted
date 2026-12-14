using System;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZCompany.Escalations.Bundy.AI;

internal sealed partial class BundyDoorOpener : MonoBehaviour
{
    // The locked-door route gate (BundyLockedDoorPolicy), asked by the frontier scan every 0.25s for a door saw
    // run. A verdict is cached per door this long, so a door in the scan sphere is re-pathed every other pass.
    private const float LockedDoorVerdictCacheSeconds = 0.5f;
    private const float LockedDoorFrontierScanInterval = 0.25f;
    // Pursuit's own complete-path numbers (BundyAIBase.TryGetCompleteNavigationPath): the goal is sampled
    // this far onto the NavMesh, and a complete route's last corner lands within this slack of it.
    private const float LockedDoorGoalSampleRadius = 3.25f;
    private const float LockedDoorGoalArrivalSlack = 1.75f;
    private const int LockedDoorPathCornerCapacity = 64;
    // Blacksite's door leg (BlacksiteDoorInteraction.TryGetOperableDoor): a door's far side is this far past
    // the DoorLock's transform position along the frontier-to-door axis, sampled within this radius at the
    // frontier's height.
    private const float LockedDoorSideMetres = 1.25f;
    private const float LockedDoorSideSampleMetres = 0.75f;
    // The frontier sphere meets most of the room, so its buffer is large enough that walls and props do not
    // crowd the door out.
    private static readonly Collider[] LockedDoorHits = new Collider[96];
    // The nearest-door test runs while ScanForLockedRouteGate is still walking LockedDoorHits, so it has
    // its own buffer: sharing would overwrite the scan's hits under it.
    private static readonly Collider[] LockedDoorFrontierHits = new Collider[96];
    // The swing saw's stand point: this far out from the leaf along its normal, inside the blade's reach,
    // sampled onto the NavMesh within this radius at his feet's height, and re-issued this often while he
    // walks to it.
    private const float DoorSawStandOffMetres = 1.1f;
    private const float DoorSawStandSampleMetres = 1f;
    private const float DoorSawApproachRefreshSeconds = 0.3f;

    private BundyAIBase _bundy;
    // Per locked door (instance id): the route gate's cached verdict and the door saw's memory; then the route
    // probe's scratch.
    private readonly Dictionary<int, LockedDoorGate> _lockedDoorGates = new Dictionary<int, LockedDoorGate>();
    private readonly Vector3[] _lockedDoorPathCorners = new Vector3[LockedDoorPathCornerCapacity];
    private NavMeshPath _lockedDoorGoalPath;
    private NavMeshPath _lockedDoorFarSidePath;
    private float _nextLockedDoorScanTime;
    // The one door saw run (BundyDoorSawRules), host only: the door, its solid collider, the horizontal normal
    // toward the side he saws from, the cut's material, the run's goal for the log lines, the phase clock, the
    // next stand point refresh, whether the approach has had the door in reach and the cut at the saw's start;
    // then the saw the run chose, the hinge saw's plan, and whether its kick has released the door.
    private BundyDoorSawPhase _sawPhase;
    private DoorLock _sawDoor;
    private Collider _sawDoorSolid;
    private Vector3 _sawDoorNormal;
    private BundySawContactMaterial _sawMaterial;
    private string _sawGoalLabel;
    private float _sawFrontierMetres;
    private float _sawPhaseStartedAt;
    private float _nextSawApproachAt;
    private bool _sawReachedDoor;
    private Vector3 _sawCutPoint;
    private BundyDoorSawKind _sawKind;
    private BundyDoorHingePlan _sawPlan;
    private bool _sawReleased;
    private static readonly object[] OpenDoorAsEnemyLocalArgs = { true };
    private static MethodInfo _openDoorAsEnemy;
    private static MethodInfo _openDoorAsEnemyLocal;
    private static FieldInfo _doorOpenedField;
    private static PropertyInfo _doorOpenedProperty;
    private static bool _resolved;

    // One locked door: the route gate's cached verdict and the probe that answered it (the run's log lines
    // name its goal), and the door saw's memory, which outlives every verdict.
    private struct LockedDoorGate
    {
        internal BundyLockedDoorVerdict Verdict;
        internal float Until;
        internal LockedDoorRouteProbe Probe;
        internal BundyDoorSawMemory Saw;
    }

    // #1746: what the route probe measured for one locked door: the BundyLockedDoorPolicy.Decide inputs past
    // authority and the trigger, and whose goal it was for the unlock line. A rule the probe never reached
    // keeps its refusing default; the policy's order answers before reading it.
    private struct LockedDoorRouteProbe
    {
        internal bool HasGoal;
        internal bool GoalPathComplete;
        internal float FrontierToDoorMetres;
        internal bool IsNearestDoorToFrontier;
        // The far side's route, as BlacksiteRouteVerdict.Better weighs it against the frontier's: complete
        // (Reachable), else where its end and the frontier each stand from the goal. NaN = not measured.
        internal bool FarSideRouteComplete;
        internal float FarSideEndToGoalMetres;
        internal float FrontierToGoalMetres;
        internal PlayerControllerB GoalPlayer;
        internal Vector3 Goal;
    }

    // The door saw's approach owns his destination: BundyAIBase.DoAIInterval keeps the pursuit resolver off it.
    internal bool IsApproachingDoorSaw => _sawPhase == BundyDoorSawPhase.Approach;

    internal bool IsDoorSawActive => _sawPhase != BundyDoorSawPhase.Idle;

    internal void Init(BundyAIBase bundy)
    {
        _bundy = bundy;
        int phase = _bundy != null ? (_bundy.GetInstanceID() & 7) : 0;
        _nextLockedDoorScanTime = Time.time + phase * (LockedDoorFrontierScanInterval / 8f);
        _nextSwitchScanTime = _nextLockedDoorScanTime;
        ResolveOpenDoor();
    }

    internal bool TryBeginPossessedDoorSaw(DoorLock door)
    {
        if (!CanOpenDoors() || !_bundy.IsServer || !IsSawableDoor(door))
            return false;
        if (_sawPhase != BundyDoorSawPhase.Idle || !_bundy.IsFreeForDoorSaw())
            return false;

        if (_lockedDoorGates.TryGetValue(door.GetInstanceID(), out LockedDoorGate gate) && gate.Saw.UnlockFailed)
            return false;

        var probe = new LockedDoorRouteProbe
        {
            FrontierToDoorMetres = HorizontalDistance(_bundy.transform.position, door.transform.position),
            Goal = door.transform.position,
        };
        BeginDoorSaw(door, probe);
        return true;
    }

    internal bool TryOpenDoorDirect(DoorLock door) => TryOpenDoor(door);

    internal void CancelAutonomousSwitchTaskForPossession()
    {
        if (IsWorkingSwitch)
            EndSwitchTask("confirm", "interrupted", "afterlife possession");
    }

    private void Update()
    {
        UpdateDoorSaw();
        if (_bundy != null && _bundy.IsAfterlifePossessed)
            return;

        ScanForLockedRouteGate();
        UpdateSwitchGate();
    }

    /// <summary>
    /// A locked door carves the NavMesh, so the route to a goal behind it ends at the carve boundary beside
    /// the leaf, where Bundy may stand side-on to it. Host only, every 0.25s and only with no door saw run or
    /// switch task in flight: the first locked door within the gate radius of his body on which a run may
    /// start (<see cref="BundyDoorSawRules.MayStart"/>: the route gate's Unlock verdict, the door's saw memory
    /// and a free body) starts one. Unlocked doors are vanilla's: its enemy door meter opens them.
    /// </summary>
    private void ScanForLockedRouteGate()
    {
        if (!BundyDoorSawRules.AsksVerdict(_sawPhase) || Time.time < _nextLockedDoorScanTime || !CanOpenDoors() || !_bundy.IsServer)
            return;
        if (IsWorkingSwitch)
            return;

        _nextLockedDoorScanTime = Time.time + LockedDoorFrontierScanInterval;
        bool bodyFree = _bundy.IsFreeForDoorSaw();
        int hitCount = Physics.OverlapSphereNonAlloc(
            _bundy.transform.position,
            BundyLockedDoorPolicy.GateFrontierMetres,
            LockedDoorHits,
            ~0,
            QueryTriggerInteraction.Collide);
        for (int i = 0; i < hitCount; i++)
        {
            DoorLock door = ResolveDoor(LockedDoorHits[i]);
            if (!IsSawableDoor(door))
                continue;

            LockedDoorGate gate = GetLockedDoorGate(door);
            if (!BundyDoorSawRules.MayStart(gate.Verdict, gate.Saw, bodyFree, Time.time))
                continue;

            BeginDoorSaw(door, gate.Probe);
            return;
        }
    }

    // Starts a run on the locked door the route gate chose: he walks to it first. The saw (BundyDoorSawRules.Choose),
    // the door's solid collider, the side he saws from and the cut's material are read once here.
    private void BeginDoorSaw(DoorLock door, LockedDoorRouteProbe probe)
    {
        Vector3 body = _bundy.transform.position;
        _sawPhase = BundyDoorSawPhase.Approach;
        _sawDoor = door;
        _sawDoorSolid = FindDoorSawSolid(door);
        BundyDoorSawSurvey survey = BundyDoorLeaf.Survey(
            door, _bundy.transform, _bundy.agent != null ? _bundy.agent.areaMask : NavMesh.AllAreas, out _sawPlan);
        BundyDoorSawChoice choice = BundyDoorSawRules.Choose(survey);
        _sawKind = choice.Kind;
        _sawReleased = false;
        _sawDoorNormal = _sawKind == BundyDoorSawKind.Hinge ? _sawPlan.Normal : DoorSawNormalToward(body);
        _sawMaterial = BundyDoorSawRules.MaterialForDoor(GetTransformNameChain(door.transform).ToLowerInvariant());
        _sawGoalLabel = probe.GoalPlayer != null
            ? $"hunt target '{probe.GoalPlayer.playerUsername}' believed at {probe.Goal.ToString("F1")}"
            : $"agent destination {probe.Goal.ToString("F1")}";
        _sawFrontierMetres = probe.FrontierToDoorMetres;
        _sawPhaseStartedAt = Time.time;
        _nextSawApproachAt = 0f;
        _sawReachedDoor = false;
        Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
            $"[Bundy] Bundy door saw approach: locked door '{door.gameObject.name}' at {door.transform.position.ToString("F1")}, " +
            $"{HorizontalDistance(body, DoorSawSolidPoint(body)):F2} m away, solid={(_sawDoorSolid != null ? _sawDoorSolid.name : "<none>")}.");
        Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
            $"[Bundy] Bundy door saw choice on '{door.gameObject.name}': " + (_sawKind == BundyDoorSawKind.Hinge
                ? $"hinge saw (hinges on his {(_sawPlan.HingesOnLeft ? "left" : "right")}, {(_sawPlan.PushFace ? "push" : "pull")} face)"
                : "swing saw (" + (choice.Reason == BundyDoorSawReason.LeafNotHinged
                    ? $"{choice.Reason}: {BundyDoorSawRules.LeafVerdictText(survey)}"
                    : choice.Reason.ToString()) + ")"));
    }

    // Host, every frame while a run is in flight: its approach or its saw, and every way it ends early. A door the
    // hinge saw has released stays released: only the saw's end is left.
    private void UpdateDoorSaw()
    {
        if (_sawPhase == BundyDoorSawPhase.Idle)
            return;

        float now = Time.time;
        if (_sawReleased)
        {
            UpdateDoorSawCut(now);
            return;
        }
        if (!CanOpenDoors() || !_bundy.IsServer)
        {
            EndDoorSawRun(_bundy != null && _bundy.isEnemyDead ? "death" : "lost authority");
            return;
        }
        if (_sawDoor == null)
        {
            EndDoorSawRun("the door is gone");
            return;
        }
        if (!_sawDoor.isLocked)
        {
            // Another Stranger's saw or a key got there first: open it if it is still shut, never unlock it again.
            DoorLock door = _sawDoor;
            EndDoorSawRun("the door was unlocked by something else");
            if (!DoorIsOpen(door))
                TryOpenDoor(door);
            return;
        }

        if (_sawPhase == BundyDoorSawPhase.Approach)
            UpdateDoorSawApproach(now);
        else
            UpdateDoorSawCut(now);
    }

    // He walks to the leaf until it is inside the blade's reach (the hinge saw: onto its stand point), waits there
    // for his body to be free, then the saw starts. The approach clock runs while an action owns his body; only the
    // steering waits for it.
    private void UpdateDoorSawApproach(float now)
    {
        Vector3 body = _bundy.transform.position;
        bool hinge = _sawKind == BundyDoorSawKind.Hinge;
        Vector3 nearest = DoorSawSolidPoint(body);
        float distance = HorizontalDistance(body, hinge ? _sawPlan.Stand : nearest);
        bool inReach = distance <= (hinge ? BundyDoorSawRules.HingeSawStartToleranceMetres : _bundy.DoorSawReachMetres);
        _sawReachedDoor |= inReach;
        bool bodyFree = _bundy.IsFreeForDoorSaw();
        switch (BundyDoorSawRules.Approach(now, _sawPhaseStartedAt, inReach, bodyFree))
        {
            case BundyDoorSawStep.StartSaw:
                float facingError = Vector3.Angle(Vector3.ProjectOnPlane(_bundy.transform.forward, Vector3.up), -_sawPlan.Normal);
                if (!_bundy.TryBeginDoorSaw(_sawKind, hinge ? _sawPlan.Contact : nearest, _sawPlan.Stand))
                    return;

                _sawPhase = BundyDoorSawPhase.Sawing;
                _sawPhaseStartedAt = now;
                _sawCutPoint = hinge ? _sawPlan.Contact : DoorSawSolidPoint(_bundy.DoorSawContactCenter);
                Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
                    $"[Bundy] Bundy door saw start on locked door '{_sawDoor.gameObject.name}' at {_sawDoor.transform.position.ToString("F1")}: " +
                    $"{(hinge ? "hinge" : "swing")} saw, material={_sawMaterial}, length={_bundy.DoorSawSeconds(_sawKind):F2}s" +
                    (hinge ? $", {distance:F2} m and {facingError:F1} deg off his stand point before the alignment" : string.Empty) +
                    $", for {_sawGoalLabel}; route frontier {_sawFrontierMetres:F1} m from the door.");
                return;
            case BundyDoorSawStep.ApproachTimedOut:
                EndDoorSawRun(
                    $"the approach timed out {distance:F2} m from the {(hinge ? "stand point" : "leaf")}, bodyFree={bodyFree}, reachedDoor={_sawReachedDoor}",
                    approachTimedOut: true);
                return;
        }

        if (inReach || now < _nextSawApproachAt)
            return;

        _nextSawApproachAt = now + DoorSawApproachRefreshSeconds;
        if (hinge)
        {
            _bundy.DriveStandApproach(_sawPlan.Stand);
            return;
        }
        Vector3 stand = nearest + _sawDoorNormal * DoorSawStandOffMetres;
        stand.y = body.y;
        if (_bundy.agent != null && NavMesh.SamplePosition(stand, out NavMeshHit standHit, DoorSawStandSampleMetres, _bundy.agent.areaMask))
            _bundy.DriveStandApproach(standHit.position);
    }

    // The swing saw runs its full length unless something replaces it; the hinge saw runs to its kick, which
    // releases the door, and then to its action's end. From the first blade contact to the contact end the cut
    // follows the blade's tip over the leaf.
    private void UpdateDoorSawCut(float now)
    {
        bool hinge = _sawKind == BundyDoorSawKind.Hinge;
        bool running = _bundy.IsDoorSawRunning;
        switch (hinge
            ? BundyDoorSawRules.HingeSaw(now, _sawPhaseStartedAt, running, _sawReleased)
            : BundyDoorSawRules.Saw(now, _sawPhaseStartedAt, _bundy.DoorSawSeconds(_sawKind), running))
        {
            case BundyDoorSawStep.Interrupted:
                EndDoorSawRun("interrupted by " + _bundy.DoorSawInterruption);
                return;
            case BundyDoorSawStep.Release:
                ReleaseDoor(now);
                return;
            case BundyDoorSawStep.Complete:
                CompleteDoorSaw(now);
                return;
        }

        float contactEnd = hinge ? BundyDoorSawRules.HingeSawContactEndSeconds : float.PositiveInfinity;
        if (!BundyDoorSawRules.ContactActive(now, _sawPhaseStartedAt, _bundy.DoorSawContactStartSeconds(_sawKind), contactEnd))
        {
            if (now - _sawPhaseStartedAt >= contactEnd)
                _bundy.EndSawContact("the blade left the hinges");
            return;
        }

        Vector3 cut = _bundy.TryGetDoorSawBladeTip(out Vector3 tip) ? DoorSawSolidPoint(tip) : _sawCutPoint;
        _bundy.BeginOrMoveSawContact(cut, _sawDoorNormal, _sawMaterial);
    }

    // The hinge saw's kick: the door unlocks (vanilla's click), every peer switches the leaf off and launches its copy,
    // and the door is marked open on every peer with no vanilla open sound or swing; he plays the kick and the
    // breakaway at the door, and the copy's first hard impact plays his landing. A leaf that did not come off on the
    // host is not released anywhere: the door opens the vanilla way, with no door sounds. A door the unlock left
    // locked is not released and the run ends there, the door marked failed.
    private void ReleaseDoor(float now)
    {
        DoorLock door = _sawDoor;
        if (!TryUnlockRouteGate(door))
        {
            _bundy.EndDoorSaw("door unlock failed");
            Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
                $"[Bundy] Bundy door saw on '{door.gameObject.name}' ended at the kick after {now - _sawPhaseStartedAt:F2}s: the door stayed locked.");
            ClearDoorSaw();
            return;
        }

        BundyDoorLeaf.Launch(_sawPlan, out Vector3 velocity, out Vector3 angularVelocity);
        BundyDoorLeafCopy copy = BundyDoorBreakaway.ReleaseOnHost(door, _sawPlan.Contact, velocity, angularVelocity);
        _sawReleased = true;
        if (copy == null)
        {
            Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
                $"[Bundy] Bundy door saw on '{door.gameObject.name}': no leaf came off at the kick; the door opens the vanilla way.");
            TryOpenDoor(door);
            return;
        }

        MarkDoorOpen(door, out _, out _);
        copy.Kicker = _bundy;
        _bundy.PlayDoorReleaseSounds(door.gameObject.name, now - _sawPhaseStartedAt);
    }

    // The run's end: a swing saw that ran its full length, or a hinge saw's action end after its kick. The action
    // ends, and with it the contact on every peer; the swing saw's door then unlocks and opens the ordinary enemy
    // way, the hinge saw's door was released at its kick.
    private void CompleteDoorSaw(float now)
    {
        DoorLock door = _sawDoor;
        bool swing = _sawKind == BundyDoorSawKind.Swing;
        _bundy.EndDoorSaw(swing ? "door sawn through" : "door kicked off");
        Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
            $"[Bundy] Bundy door saw complete on '{(door != null ? door.gameObject.name : "<destroyed>")}' after {now - _sawPhaseStartedAt:F2}s.");
        bool unlocked = swing && TryUnlockRouteGate(door);
        ClearDoorSaw();
        if (unlocked)
            TryOpenDoor(door);
    }

    // Ends a run before its kick or its full length. A door still locked stays locked and is never marked failed;
    // it may be sawn again after the run's retry wait (BundyDoorSawRules.RetrySeconds).
    private void EndDoorSawRun(string cause, bool approachTimedOut = false)
    {
        float now = Time.time;
        string phase = _sawPhase == BundyDoorSawPhase.Sawing ? "saw" : "approach";
        if (_bundy != null)
            _bundy.EndDoorSaw(cause);

        string doorName = "<destroyed>";
        string retry = string.Empty;
        if (_sawDoor != null)
        {
            doorName = _sawDoor.gameObject.name;
            int id = _sawDoor.GetInstanceID();
            _lockedDoorGates.TryGetValue(id, out LockedDoorGate gate);
            gate.Saw = BundyDoorSawRules.AfterInterrupt(gate.Saw, now, BundyDoorSawRules.RetrySeconds(approachTimedOut, _sawReachedDoor));
            _lockedDoorGates[id] = gate;
            if (_sawDoor.isLocked)
                retry = $"; the door stays locked, retry from {gate.Saw.RetryAt:F1}";
        }

        Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
            $"[Bundy] Bundy door saw {phase} on '{doorName}' ended after {now - _sawPhaseStartedAt:F2}s: {cause}{retry}.");
        ClearDoorSaw();
    }

    private void ClearDoorSaw()
    {
        _sawPhase = BundyDoorSawPhase.Idle;
        _sawDoor = null;
        _sawDoorSolid = null;
        _sawGoalLabel = null;
        _sawPlan = default;
        _sawReleased = false;
    }

    // The door's solid collider, read once per run: its first enabled non-trigger collider.
    private static Collider FindDoorSawSolid(DoorLock door)
    {
        Collider[] colliders = door.GetComponentsInChildren<Collider>();
        for (int i = 0; i < colliders.Length; i++)
        {
            if (colliders[i].enabled && !colliders[i].isTrigger)
                return colliders[i];
        }

        return null;
    }

    // The run's door point nearest `point`: on its solid collider's bounds (doors stand on the dungeon grid, so
    // a closed leaf's bounds are the leaf), else the door's position at that point's height.
    private Vector3 DoorSawSolidPoint(Vector3 point)
    {
        if (_sawDoorSolid != null)
            return _sawDoorSolid.bounds.ClosestPoint(point);

        Vector3 doorPoint = _sawDoor.transform.position;
        doorPoint.y = point.y;
        return doorPoint;
    }

    // The door's horizontal face normal on the side of `body`: the thinner horizontal side of its solid
    // collider's bounds, else the flat direction from the door to him.
    private Vector3 DoorSawNormalToward(Vector3 body)
    {
        Vector3 center;
        Vector3 normal;
        if (_sawDoorSolid != null)
        {
            Bounds bounds = _sawDoorSolid.bounds;
            center = bounds.center;
            normal = bounds.size.x < bounds.size.z ? Vector3.right : Vector3.forward;
        }
        else
        {
            center = _sawDoor.transform.position;
            normal = Vector3.ProjectOnPlane(body - center, Vector3.up).normalized;
        }

        return Vector3.Dot(body - center, normal) < 0f ? -normal : normal;
    }

    private bool TryOpenDoor(DoorLock door)
    {
        if (!CanOpenDoors())
            return false;
        if (!IsUsableDoor(door))
            return false;

        ResolveOpenDoor();
        // #271: OpenDoorAsEnemyServerRpc only flips isDoorOpened and the NavMeshObstacle — the leaf
        // itself moves in AnimatedObjectTrigger.TriggerAnimationNonPlayer, which vanilla pairs with the
        // RPC in DoorLock.OnTriggerStay. A state-only open left the door visually shut and self-latched:
        // IsUsableDoor then rejected the "open" door forever.
        AnimatedObjectTrigger animated = BundyDoorLeaf.FindAnimatedTrigger(door);
        if (_openDoorAsEnemy == null && animated == null)
        {
            Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo($"[Bundy] Door open skipped for '{door.gameObject.name}': no AnimatedObjectTrigger and DoorLock.OpenDoorAsEnemyServerRpc reflection member missing.");
            return false;
        }

        // TriggerAnimationNonPlayer is an unconditional TOGGLE (boolValue = !boolValue when isBool;
        // overrideBool does not force open). boolValue true means the leaf is already open/opening —
        // e.g. vanilla's own enemy-door meter fired a frame ago while isDoorOpened still lags its RPC —
        // and toggling again would slam it shut. Skip the toggle then and only latch the door state.
        bool toggledAnimation = false;
        if (animated != null && !(animated.isBool && animated.boolValue))
        {
            try
            {
                animated.TriggerAnimationNonPlayer(playSecondaryAudios: false, overrideBool: true, setBoolFalse: false);
                toggledAnimation = true;
            }
            catch (Exception e)
            {
                Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo($"[Bundy] Door open animation skipped: {e.Message}");
            }
        }

        MarkDoorOpen(door, out bool rpcInvoked, out bool latched);
        bool attempted = toggledAnimation || rpcInvoked || latched;
        if (attempted)
            Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo($"[Bundy] Bundy opened door '{door.gameObject.name}'. animated={toggledAnimation}, rpc={rpcInvoked}, latched={latched}.");
        return attempted;
    }

    // Marks the door open without moving its leaf: OpenDoorAsEnemyServerRpc (isDoorOpened and the obstacle on every
    // peer through vanilla's ClientRpc), then the local latch while the host's own state still lags the RPC. The RPC
    // gets its own try so a throw cannot skip the latch or leave a toggled leaf without a matching isDoorOpened flip
    // (which would re-toggle it shut on the next retry).
    private static void MarkDoorOpen(DoorLock door, out bool rpcInvoked, out bool latched)
    {
        ResolveOpenDoor();
        rpcInvoked = false;
        if (_openDoorAsEnemy != null)
        {
            try
            {
                _openDoorAsEnemy.Invoke(door, null);
                rpcInvoked = true;
            }
            catch (TargetInvocationException e)
            {
                Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo($"[Bundy] Door open RPC threw: {e.InnerException?.Message ?? e.Message}");
            }
            catch (Exception e)
            {
                Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo($"[Bundy] Door open RPC skipped: {e.Message}");
            }
        }

        latched = false;
        try
        {
            if (!DoorIsOpen(door) && _openDoorAsEnemyLocal != null)
                _openDoorAsEnemyLocal.Invoke(door, OpenDoorAsEnemyLocalArgs);
            latched = DoorIsOpen(door);
        }
        catch (Exception e)
        {
            Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo($"[Bundy] Door open state latch skipped: {e.Message}");
        }
    }

    /// <summary>
    /// The host-only unlock, the Blacksite pattern (<c>BlacksiteDoorInteraction.IssueOpen</c>), reached only
    /// from a swing saw that ran its full length (<see cref="CompleteDoorSaw"/>) or a hinge saw's kick
    /// (<see cref="ReleaseDoor"/>). The run asked the route gate once, when it started, and only the host starts
    /// runs. Replication is vanilla's:
    /// <c>UnlockDoorSyncWithServer</c> runs <c>UnlockDoor</c> locally and sends <c>UnlockDoorServerRpc</c>,
    /// which the host turns into <c>UnlockDoorClientRpc</c> and so <c>UnlockDoor</c> on every peer; the open
    /// that follows (<c>OpenDoorAsEnemyServerRpc</c> -> ClientRpc -> <c>OpenDoorAsEnemy</c>) replicates the
    /// same way. Vanilla refuses joins once a round has started and regenerates interior doors every
    /// landing, so there is no late joiner to replay the unlock to, the same as a vanilla key.
    /// </summary>
    private bool TryUnlockRouteGate(DoorLock door)
    {
        try
        {
            door.UnlockDoorSyncWithServer();
        }
        catch (Exception e)
        {
            // Vanilla's UnlockDoor throws at doorLockSFX.Stop() before it mutates anything.
            MarkLockedDoorUnlockFailed(door);
            Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo($"[Bundy] Host unlock of locked door '{door.gameObject.name}' threw {e.GetType().Name}: {e.Message}");
            return false;
        }

        // The vanilla call clears isLocked itself. A door something else kept locked is not opened.
        if (door.isLocked)
        {
            MarkLockedDoorUnlockFailed(door);
            return false;
        }

        Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
            $"[Bundy] Host unlocked locked door '{door.gameObject.name}' at {door.transform.position.ToString("F1")} for {_sawGoalLabel}; " +
            $"route frontier {_sawFrontierMetres:F1} m from the door.");
        return true;
    }

    /// <summary>
    /// One locked door's gate: the route gate's verdict, cached for <see cref="LockedDoorVerdictCacheSeconds"/>
    /// (a door whose unlock failed keeps its last one, since no run starts on it again), with its saw memory.
    /// </summary>
    private LockedDoorGate GetLockedDoorGate(DoorLock door)
    {
        if (_lockedDoorGates.TryGetValue(door.GetInstanceID(), out LockedDoorGate gate) &&
            (gate.Saw.UnlockFailed || Time.time < gate.Until))
            return gate;

        return DecideLockedDoor(door);
    }

    /// <summary>
    /// Asks <see cref="BundyLockedDoorPolicy.Decide"/> about one locked door now and caches the verdict and
    /// its probe beside the door's saw memory. The route is probed only on the host and only for a door with
    /// a trigger, so a client never paths for a door.
    /// </summary>
    private LockedDoorGate DecideLockedDoor(DoorLock door)
    {
        bool isServer = _bundy != null && _bundy.IsServer;
        bool hasDoorTrigger = door.doorTrigger != null;
        LockedDoorRouteProbe probe = new LockedDoorRouteProbe
        {
            FrontierToDoorMetres = float.NaN,
            FarSideEndToGoalMetres = float.NaN,
            FrontierToGoalMetres = float.NaN
        };
        if (isServer && hasDoorTrigger)
            ProbeGoalRoute(door, ref probe);

        BundyLockedDoorVerdict verdict = BundyLockedDoorPolicy.Decide(
            isServer,
            hasDoorTrigger,
            probe.HasGoal,
            probe.GoalPathComplete,
            probe.FrontierToDoorMetres,
            probe.IsNearestDoorToFrontier,
            probe.FarSideRouteComplete,
            probe.FarSideEndToGoalMetres,
            probe.FrontierToGoalMetres);
        int id = door.GetInstanceID();
        _lockedDoorGates.TryGetValue(id, out LockedDoorGate gate);
        gate.Verdict = verdict;
        gate.Until = Time.time + LockedDoorVerdictCacheSeconds;
        gate.Probe = probe;
        _lockedDoorGates[id] = gate;
        return gate;
    }

    /// <summary>
    /// #1746: the route question, with pursuit's own numbers (BundyAIBase.TryGetCompleteNavigationPath):
    /// the goal sampled within <see cref="LockedDoorGoalSampleRadius"/> on the agent's areas, complete =
    /// PathComplete with the last corner within <see cref="LockedDoorGoalArrivalSlack"/> of it. Otherwise
    /// the frontier is the route's last corner, measured to the door's transform position as
    /// <c>BlacksiteDoorInteraction.TryGetOperableDoor</c> does. No path or no corners leaves the frontier
    /// unmeasured (NaN): no route, no gate (Blacksite's Walk answers NoPath). Then, in the policy's
    /// order and only while every earlier rule passes: is this the nearest usable locked door to the
    /// frontier, and where does the route from its far side end (<see cref="ProbeFarSide"/>).
    /// </summary>
    private void ProbeGoalRoute(DoorLock door, ref LockedDoorRouteProbe probe)
    {
        NavMeshAgent agent = _bundy.agent;
        if (!TryGetRouteGoal(agent, out probe.GoalPlayer, out probe.Goal))
            return;
        if (!NavMesh.SamplePosition(probe.Goal, out NavMeshHit goalHit, LockedDoorGoalSampleRadius, agent.areaMask))
            return;

        probe.HasGoal = true;
        Vector3 goal = goalHit.position;
        if (_lockedDoorGoalPath == null)
            _lockedDoorGoalPath = new NavMeshPath();

        int cornerCount;
        try
        {
            cornerCount = agent.CalculatePath(goal, _lockedDoorGoalPath)
                ? _lockedDoorGoalPath.GetCornersNonAlloc(_lockedDoorPathCorners)
                : 0;
        }
        catch
        {
            return;
        }

        // No corners is no route; a route longer than the buffer hides its true last corner. Either way
        // the frontier stays unmeasured (NaN), which the gate never reads as a gate.
        if (cornerCount <= 0 || cornerCount >= _lockedDoorPathCorners.Length)
            return;

        Vector3 frontier = _lockedDoorPathCorners[cornerCount - 1];
        if (_lockedDoorGoalPath.status == NavMeshPathStatus.PathComplete &&
            Vector3.Distance(frontier, goal) <= LockedDoorGoalArrivalSlack)
        {
            probe.GoalPathComplete = true;
            return;
        }

        probe.FrontierToDoorMetres = Vector3.Distance(frontier, door.transform.position);
        probe.FrontierToGoalMetres = Vector3.Distance(frontier, goal);
        // The policy refuses a frontier outside the gate radius before it reads the two rules below, so
        // their physics and pathing are skipped for every door that is not a candidate.
        if (!(probe.FrontierToDoorMetres <= BundyLockedDoorPolicy.GateFrontierMetres))
            return;

        probe.IsNearestDoorToFrontier = IsNearestBetterLockedDoorToFrontier(door, frontier, goal, agent.areaMask, probe.FrontierToGoalMetres);
        if (probe.IsNearestDoorToFrontier)
            ProbeFarSide(door, frontier, goal, agent.areaMask, ref probe);
    }

    /// <summary>
    /// #1746 / A11-F6: a nearer locked door takes precedence over <paramref name="door"/> only if
    /// that nearer door is sawable AND its far side actually improves the route toward the goal.
    /// Otherwise a locked decoy/closet door near a junction could veto the real locked gate door.
    /// </summary>
    private bool IsNearestBetterLockedDoorToFrontier(DoorLock door, Vector3 frontier, Vector3 goal, int areaMask, float frontierToGoalMetres)
    {
        float doorSqrMetres = (door.transform.position - frontier).sqrMagnitude;
        int hitCount = Physics.OverlapSphereNonAlloc(
            frontier,
            BundyLockedDoorPolicy.GateFrontierMetres,
            LockedDoorFrontierHits,
            ~0,
            QueryTriggerInteraction.Collide);
        for (int i = 0; i < hitCount; i++)
        {
            DoorLock other = ResolveDoor(LockedDoorFrontierHits[i]);
            if (other == null || other == door || !other.isLocked)
                continue;
            if ((other.transform.position - frontier).sqrMagnitude < doorSqrMetres && IsSawableDoor(other))
            {
                LockedDoorRouteProbe otherProbe = new LockedDoorRouteProbe
                {
                    FrontierToDoorMetres = Vector3.Distance(frontier, other.transform.position),
                    FrontierToGoalMetres = frontierToGoalMetres,
                    FarSideEndToGoalMetres = float.NaN
                };
                ProbeFarSide(other, frontier, goal, areaMask, ref otherProbe);
                if (BundyLockedDoorPolicy.FarSideIsBetter(
                        otherProbe.FarSideRouteComplete,
                        otherProbe.FarSideEndToGoalMetres,
                        frontierToGoalMetres))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// #1746: Blacksite's door leg (<c>BlacksiteReachability.SameWorld</c> :174-183 with
    /// <c>TryGetOperableDoor</c>'s far side). As there, the axis runs flat from the frontier through the
    /// DoorLock's transform position (its own forward, flattened, when the frontier stands on it), and
    /// the far side is <see cref="LockedDoorSideMetres"/> past that position, sampled within
    /// <see cref="LockedDoorSideSampleMetres"/> at the frontier's height. Blacksite samples on
    /// <c>NavMesh.AllAreas</c>; this samples on the agent's own areas, the mask the route from there is
    /// asked on. The route from the far side to the goal is then measured for
    /// <see cref="BundyLockedDoorPolicy"/>, which applies Blacksite's <c>Better</c>: complete under
    /// pursuit's end rule (PathComplete with the last corner within <see cref="LockedDoorGoalArrivalSlack"/>
    /// of the goal), else its last corner's straight metres to the goal, the partial route's EndToGoal.
    /// No sample, no path, PathInvalid or no corners (Blacksite's Unsupported) leaves the distance NaN; so
    /// does a route longer than the corner buffer, which is refused rather than judged at a corner short
    /// of its end.
    /// </summary>
    private void ProbeFarSide(DoorLock door, Vector3 frontier, Vector3 goal, int areaMask, ref LockedDoorRouteProbe probe)
    {
        Vector3 doorPosition = door.transform.position;
        Vector3 through = Vector3.ProjectOnPlane(doorPosition - frontier, Vector3.up);
        if (through.sqrMagnitude < 0.01f)
            through = Vector3.ProjectOnPlane(door.transform.forward, Vector3.up);
        through.Normalize();
        Vector3 farSide = doorPosition + through * LockedDoorSideMetres;
        farSide.y = frontier.y;
        if (!NavMesh.SamplePosition(farSide, out NavMeshHit farHit, LockedDoorSideSampleMetres, areaMask))
            return;

        if (_lockedDoorFarSidePath == null)
            _lockedDoorFarSidePath = new NavMeshPath();

        int cornerCount;
        try
        {
            if (!NavMesh.CalculatePath(farHit.position, goal, areaMask, _lockedDoorFarSidePath) ||
                _lockedDoorFarSidePath.status == NavMeshPathStatus.PathInvalid)
                return;
            cornerCount = _lockedDoorFarSidePath.GetCornersNonAlloc(_lockedDoorPathCorners);
        }
        catch
        {
            return;
        }

        if (cornerCount <= 0 || cornerCount >= _lockedDoorPathCorners.Length)
            return;

        probe.FarSideEndToGoalMetres = Vector3.Distance(_lockedDoorPathCorners[cornerCount - 1], goal);
        probe.FarSideRouteComplete = _lockedDoorFarSidePath.status == NavMeshPathStatus.PathComplete &&
            probe.FarSideEndToGoalMetres <= LockedDoorGoalArrivalSlack;
    }

    /// <summary>
    /// #1746: where Bundy is actually trying to get. Outside there is no door to unlock: Blacksite's
    /// SameWorld never takes a door leg for an outside traveller, so outside is no goal. Inside, first
    /// the player (or DebugTools dummy) he hunts: the pursuit loop writes it to
    /// <c>EnemyAI.targetPlayer</c> every AI interval (<c>BundyAIBase.Core</c>,
    /// <c>targetPlayer = huntTarget</c>), so a dead or released target is skipped here. A living target
    /// outside the facility (the target's <c>isInsideFactory</c>, Blacksite's SameWorld rule) is no goal
    /// at all: that route needs an entrance, not a door, and the destination fallback is not used. The
    /// goal is where pursuit BELIEVES the target is (<c>BundyAIBase.TryGetBelievedHuntTargetPosition</c>:
    /// live only while he tracks it live, else his last-known or its prediction), because exact
    /// positions reach Bundy only through sight or hearing; with no belief there is no goal. With no
    /// living target, the agent's own destination while it has a path. Never the pursuit fallback
    /// destination: that is reachable by construction and would always read as "goal reachable".
    /// </summary>
    private bool TryGetRouteGoal(NavMeshAgent agent, out PlayerControllerB goalPlayer, out Vector3 goal)
    {
        goalPlayer = null;
        goal = Vector3.zero;
        if (agent == null || !agent.enabled || !agent.isOnNavMesh || _bundy.isOutside)
            return false;

        PlayerControllerB target = _bundy.targetPlayer;
        if (target != null && target.isPlayerControlled && !target.isPlayerDead && target.gameObject.activeInHierarchy)
        {
            if (!target.isInsideFactory || !_bundy.TryGetBelievedHuntTargetPosition(target, out goal))
                return false;

            goalPlayer = target;
            return true;
        }

        if (!agent.hasPath)
            return false;

        goal = agent.destination;
        return true;
    }

    // Vanilla's UnlockDoor throws before it mutates anything (a missing doorLockSFX), and a door something
    // else keeps locked stays locked, so a failed unlock is final for the door's lifetime: another saw would
    // only fail again.
    private void MarkLockedDoorUnlockFailed(DoorLock door)
    {
        int id = door.GetInstanceID();
        _lockedDoorGates.TryGetValue(id, out LockedDoorGate gate);
        gate.Saw = BundyDoorSawRules.AfterUnlockFailed(gate.Saw);
        _lockedDoorGates[id] = gate;
    }

    private bool CanOpenDoors()
    {
        return _bundy != null && _bundy.IsOwner && !_bundy.isEnemyDead;
    }

    private static DoorLock ResolveDoor(Collider other)
    {
        return other != null ? other.GetComponentInParent<DoorLock>() : null;
    }

    // A door the enemy open path opens: closed and unlocked; a locked door is the saw's (IsSawableDoor). The
    // enemy open (TriggerAnimationNonPlayer + OpenDoorAsEnemyServerRpc) never goes through the player-side
    // InteractTriggers, so their interactable flag says nothing about whether he can open the door.
    private static bool IsUsableDoor(DoorLock door)
    {
        return door != null && !door.isLocked && !DoorIsOpen(door);
    }

    // A locked door the saw may cut: closed, with a doorTrigger. Vanilla UnlockDoor un-carves before it
    // touches doorTrigger, so a trigger-less door would be left half-unlocked (Blacksite's CanUnlockDoor rule).
    private static bool IsSawableDoor(DoorLock door)
    {
        return door != null && door.isLocked && door.doorTrigger != null && !DoorIsOpen(door);
    }

    internal static bool DoorIsOpen(DoorLock door)
    {
        if (door == null)
            return false;

        ResolveOpenDoor();
        try
        {
            if (_doorOpenedField != null && _doorOpenedField.GetValue(door) is bool fieldValue)
                return fieldValue;
            if (_doorOpenedProperty != null && _doorOpenedProperty.GetValue(door, null) is bool propertyValue)
                return propertyValue;
        }
        catch (Exception e)
        {
            Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo($"[Bundy] Door open-state check skipped: {e.Message}");
        }

        return false;
    }

    private static string GetTransformNameChain(Transform transform)
    {
        string names = string.Empty;
        Transform current = transform;
        for (int i = 0; i < 4 && current != null; i++)
        {
            names += " " + current.name;
            current = current.parent;
        }
        return names;
    }

    internal static float HorizontalDistance(Vector3 a, Vector3 b)
    {
        float dx = a.x - b.x;
        float dz = a.z - b.z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    private static void ResolveOpenDoor()
    {
        if (_resolved)
            return;

        _resolved = true;
        try
        {
            _openDoorAsEnemy = typeof(DoorLock).GetMethod(
                "OpenDoorAsEnemyServerRpc",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _openDoorAsEnemyLocal = typeof(DoorLock).GetMethod(
                "OpenDoorAsEnemy",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            const BindingFlags doorStateFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _doorOpenedField = typeof(DoorLock).GetField("isDoorOpened", doorStateFlags)
                ?? typeof(DoorLock).GetField("isDoorOpen", doorStateFlags);
            _doorOpenedProperty = typeof(DoorLock).GetProperty("isDoorOpened", doorStateFlags)
                ?? typeof(DoorLock).GetProperty("isDoorOpen", doorStateFlags);
            if (_openDoorAsEnemy == null)
                Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo("[Bundy] Door opener reflection member missing: DoorLock.OpenDoorAsEnemyServerRpc.");
            if (_doorOpenedField == null && _doorOpenedProperty == null)
                Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo("[Bundy] Door opener reflection member missing: DoorLock open-state field/property.");
        }
        catch (Exception e)
        {
            Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogWarning($"[Bundy] Door opener reflection failed: {e.Message}");
        }
    }
}
