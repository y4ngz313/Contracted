using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Escalations.Bundy.AI;

/// <summary>
/// The Stranger's switch task: a modded interior's lever- or button-driven leaf on his route, opened the
/// soldiers' way (<see cref="SwitchGates"/>). Host and owner only. With no door saw run in flight and his body
/// free, every 0.25 s he asks whether such a leaf stands on his route to his goal within the gate radius
/// (<see cref="BundyLockedDoorPolicy.GateFrontierMetres"/>). One he may take (<see cref="SwitchGates.Refusal"/>)
/// is claimed in the table the soldiers share, and he walks to its control's stand point (Approach), stands
/// there as long as a player holds the control (Hold), operates it only while the leaf is still shut and he
/// still stands there (<see cref="SwitchGates.Operate"/>), and waits for the leaf to leave the route (Confirm).
/// Every end releases the claim; an end that leaves the leaf where it was backs every actor off it for 30 s, and
/// him off it for the rest of his life (gaveUp) unless the leaf changed under him or the forced-critical finisher
/// window pulled him off the control (finisherWindow).
/// </summary>
internal sealed partial class BundyDoorOpener : ISwitchOperator, IRouteGateReader
{
    private enum SwitchPhase
    {
        Idle,
        Approach,
        Hold,
        Confirm
    }

    // The switch task: its phase and clock, the next stand point re-issue, the control it claimed and its stand
    // point, the gate the route probe met, where its leaf stood, the leaf's obstacles for Confirm and the
    // calls issued.
    private SwitchPhase _switchPhase;
    private float _switchPhaseStartedAt;
    private float _nextSwitchStandIssueAt;
    private SwitchGates.Binding _switchControl;
    private Vector3 _switchStand;
    private SwitchGates.Gate _switchGate;
    private Vector3 _switchLeafAt;
    private SwitchGates.LeafObstacles _switchObstacles;
    private int _switchCalls;
    // Whether the forced-critical finisher window was open at any time during the task.
    private bool _switchFinisherWindowSeen;
    // The route question: its clock, the gate the probe accepted (TryRead), the path the route question and
    // the stand check share, the route's corners, and the last refusal printed, so each is printed once.
    private float _nextSwitchScanTime;
    private SwitchGates.Gate _switchRouteGate;
    private NavMeshPath _switchPath;
    private readonly Vector3[] _switchPathCorners = new Vector3[LockedDoorPathCornerCapacity];
    private Animator _switchRefusedAnimator;
    private string _switchRefusal;
    // Gates where his own task ended without the leaf moving, the leaf unchanged and no finisher window to blame:
    // he does not claim them again for the rest of his life (one round); soldiers still can.
    private readonly HashSet<Animator> _switchGaveUp = new HashSet<Animator>();

    // From its claim to its end the switch task owns his destination: BundyAIBase.DoAIInterval keeps the
    // pursuit resolver off it.
    internal bool IsWorkingSwitch => _switchPhase != SwitchPhase.Idle;

    public bool HoldsSwitchClaim(object token)
        => _bundy != null && !_bundy.isEnemyDead && IsWorkingSwitch && ReferenceEquals(token, _switchControl);

    // The route probe's reader: a control-driven leaf (SwitchGates.TryClassify), blocked inside the probe's own
    // radius of where the probe met it.
    public bool TryRead(Collider collider, int interactableLayer, Vector3 probePoint)
    {
        if (!SwitchGates.TryClassify(collider, interactableLayer, probePoint, out SwitchGates.Gate found))
            return false;
        found.ProbeRadius = SwitchGates.PathProbeRadius;
        _switchRouteGate = found;
        return true;
    }

    /// <summary>A smart teleport moves his body off the task: a running task ends interrupted, naming why.</summary>
    internal void EndSwitchTaskForTeleport(string reason)
    {
        if (IsWorkingSwitch)
            EndSwitchTask("confirm", "interrupted", reason);
    }

    // Host and owner, every frame: the route question while idle, else one phase of the task a tick. A task
    // whose actor lost authority or died ends interrupted, and so does one whose body something else took (the
    // door saw's free-body rule: a stun, knockdown, rig capture, attack, sprint or lunge).
    private void UpdateSwitchGate()
    {
        if (_switchPhase == SwitchPhase.Idle)
        {
            ScanForSwitchGate();
            return;
        }
        if (!CanOpenDoors() || !_bundy.IsServer)
        {
            EndSwitchTask("confirm", "interrupted", _bundy != null && _bundy.isEnemyDead ? "death" : "lost authority");
            return;
        }
        if (!_bundy.IsFreeForDoorSaw())
        {
            EndSwitchTask("confirm", "interrupted", _bundy.DoorSawInterruption);
            return;
        }

        _switchFinisherWindowSeen |= _bundy.IsForcedCriticalFinisherWindowActive;
        Vector3 body = _bundy.transform.position;
        float now = Time.time;
        switch (_switchPhase)
        {
            case SwitchPhase.Approach:
                if (!SwitchGates.HasArrived(body, _switchStand))
                {
                    // No goal left (his hunt target died or left, he no longer knows where it is, or with none the
                    // pursuit stopped his path): nothing left to open the gate for.
                    NavMeshAgent agent = _bundy.agent;
                    if (!TryGetRouteGoal(agent, out _, out _))
                        EndSwitchTask("confirm", "interrupted", "no goal");
                    else if (now - _switchPhaseStartedAt >= SwitchGates.ApproachSeconds)
                        EndSwitchTask("confirm", "controlNotReached");
                    else if (now >= _nextSwitchStandIssueAt)
                    {
                        _nextSwitchStandIssueAt = now + SwitchGates.StandIssueSeconds;
                        _bundy.DriveStandApproach(_switchStand);
                        // Vanilla's DoAIInterval drops a re-issued destination it already has, so a pathless agent is
                        // pathed here.
                        if (agent.isOnNavMesh && !agent.pathPending && !agent.hasPath
                            && agent.CalculatePath(_switchStand, _switchPath) && _switchPath.status == NavMeshPathStatus.PathComplete)
                            agent.SetPath(_switchPath);
                    }
                    return;
                }
                _bundy.PauseForSmartInteraction(.15f);
                _switchPhase = SwitchPhase.Hold;
                _switchPhaseStartedAt = now;
                return;

            case SwitchPhase.Hold:
                _bundy.PauseForSmartInteraction(.15f);
                if (now - _switchPhaseStartedAt >= SwitchGates.HoldSeconds(_switchControl.Control))
                    OperateSwitch(body, now);
                return;

            case SwitchPhase.Confirm:
                if (SwitchLeafCleared())
                    EndSwitchTask("confirm", "cleared");
                else if (now - _switchPhaseStartedAt >= SwitchGates.ConfirmSeconds)
                    EndSwitchTask("confirm", "leafStillShut");
                return;
        }
    }

    // Idle, every 0.25 s while no door saw run is in flight and his body is free: his route to his goal (the
    // saw's own, TryGetRouteGoal) asked for a control-driven leaf within the gate radius. A leaf he may take is
    // claimed and walked to; a refusal is printed once until the answer changes.
    private void ScanForSwitchGate()
    {
        if (!BundyDoorSawRules.AsksVerdict(_sawPhase) || Time.time < _nextSwitchScanTime || !CanOpenDoors()
            || !_bundy.IsServer || !_bundy.IsFreeForDoorSaw())
            return;

        _nextSwitchScanTime = Time.time + LockedDoorFrontierScanInterval;
        NavMeshAgent agent = _bundy.agent;
        if (!TryGetRouteGoal(agent, out PlayerControllerB goalPlayer, out Vector3 goal)
            || !NavMesh.SamplePosition(goal, out NavMeshHit goalHit, LockedDoorGoalSampleRadius, agent.areaMask))
            return;

        if (_switchPath == null)
            _switchPath = new NavMeshPath();
        int count = agent.CalculatePath(goalHit.position, _switchPath) ? _switchPath.GetCornersNonAlloc(_switchPathCorners) : 0;
        _switchRouteGate = default;
        // The agent's own destination on a partial route reads as that route's end; its status says the route was cut short.
        bool partial = _switchPath.status == NavMeshPathStatus.PathPartial
            || (goalPlayer == null && agent.pathStatus == NavMeshPathStatus.PathPartial);
        if (!SwitchGates.TryFindGateOnRoute(_switchPathCorners, count, partial, BundyLockedDoorPolicy.GateFrontierMetres, this))
            return;

        SwitchGates.Gate gate = _switchRouteGate;
        SwitchGates.Binding control = null;
        Vector3 stand = default;
        string refusal = _switchGaveUp.Contains(gate.Animator)
            ? "gaveUp"
            : SwitchGates.Refusal(gate, this, agent, _switchPath, out control, out stand);
        if (refusal != null)
        {
            if (ReferenceEquals(gate.Animator, _switchRefusedAnimator) && refusal == _switchRefusal)
                return;
            _switchRefusedAnimator = gate.Animator;
            _switchRefusal = refusal;
            Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
                SwitchPrefix(gate.Leaf, gate.Leaf.transform.position, gate.Lead != null ? gate.Lead.Control : null)
                + $", action=approach, result={refusal}");
            return;
        }

        SwitchGates.Claim(control, this, control);
        _switchControl = control;
        _switchStand = stand;
        _switchGate = gate;
        _switchLeafAt = gate.Leaf.transform.position;
        _switchObstacles = SwitchGates.ObstaclesOf(gate.Leaf, control.Animator);
        _switchCalls = 0;
        _switchFinisherWindowSeen = false;
        _nextSwitchStandIssueAt = 0f;
        _switchRefusedAnimator = null;
        _switchRefusal = null;
        Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(
            SwitchPrefix(gate.Leaf, _switchLeafAt, control.Control) + $", stand={stand.ToString("F2")}, action=approach, result=ok");
        _switchPhase = SwitchPhase.Approach;
        _switchPhaseStartedAt = Time.time;
    }

    // The hold has run its length. The approach took seconds in which a player, another control or a level
    // event may have moved the leaf or powered the control down, so the leaf is asked again first; operable is
    // asked before cleared, because a shut bool leaf whose obstacles are off also reads cleared and ending it
    // so would loop with no backoff. Then the control is operated, from the stand point only.
    private void OperateSwitch(Vector3 body, float now)
    {
        if (!SwitchGates.IsOperableNow(_switchControl, _switchGate.Leaf, _switchGate.ProbePoint))
        {
            if (SwitchLeafCleared())
                EndSwitchTask("confirm", "cleared");
            else
                EndSwitchTask("operate", "leafChanged");
            return;
        }
        try
        {
            if (!SwitchGates.Operate(_switchControl, body, _switchStand, ref _switchCalls))
            {
                EndSwitchTask("operate", "notAtStand");
                return;
            }
        }
        catch (Exception e)
        {
            EndSwitchTask("operate", "error:" + e.GetType().Name);
            return;
        }
        Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(SwitchOperateLine("ok"));
        _switchPhase = SwitchPhase.Confirm;
        _switchPhaseStartedAt = now;
    }

    private bool SwitchLeafCleared()
        => SwitchGates.LeafCleared(_switchGate.Leaf, _switchGate.Animator, _switchGate.ProbePoint, _switchGate.ProbeRadius, _switchObstacles);

    // Every end of the switch task: the claim released; every actor's 30 s backoff from a leaf an end other than
    // cleared or interrupted leaves where it was, and his own give-up unless the leaf changed under him or the
    // finisher window pulled him off (a stand never reached or left reads finisherWindow then); the pursuit's
    // agent stop handed back, and its line.
    private void EndSwitchTask(string action, string result, string reason = null)
    {
        SwitchGates.Release(_switchControl, _switchControl);
        if (_switchFinisherWindowSeen && (result == "notAtStand" || result == "controlNotReached"))
            result = "finisherWindow";
        if (result != "cleared" && result != "interrupted")
        {
            SwitchGates.BackOff(_switchGate.Animator);
            if (_switchGate.Animator != null && result != "leafChanged" && result != "finisherWindow")
                _switchGaveUp.Add(_switchGate.Animator);
        }
        if (_bundy != null)
            _bundy.RestoreStopDistance();
        Y4NGZCompany.Bootstrap.BundyPlugin.Log?.LogInfo(action == "operate"
            ? SwitchOperateLine(result)
            : SwitchPrefix(_switchGate.Leaf, _switchLeafAt, _switchControl.Control)
                + $", action=confirm, seconds={Time.time - _switchPhaseStartedAt:F1}"
                + (reason != null ? ", reason=" + reason : null) + $", result={result}");
        _switchPhase = SwitchPhase.Idle;
        _switchControl = null;
        _switchGate = default;
        _switchObstacles = default;
    }

    private string SwitchOperateLine(string result)
        => SwitchPrefix(_switchGate.Leaf, _switchLeafAt, _switchControl.Control)
            + $", action=operate, calls={_switchCalls}"
            + $", distance={SwitchGates.ControlMetres(_switchControl.Control, _bundy.transform.position):F2}, result={result}";

    private static string SwitchPrefix(Collider leaf, Vector3 at, InteractTrigger control)
        => $"[Bundy] Switch gate: door={(leaf != null ? leaf.name : "<none>")}, at={at.ToString("F1")}"
            + $", control={(control != null ? control.name : "<none>")}";
}
