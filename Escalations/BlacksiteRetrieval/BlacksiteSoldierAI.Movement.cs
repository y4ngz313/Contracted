using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        private float GetServerPlanarSpeed()
        {
            if (_agent != null && _agent.enabled && _agent.isOnNavMesh)
            {
                Vector3 velocity = _agent.velocity;
                velocity.y = 0f;
                return velocity.magnitude;
            }
            return Mathf.Max(0f, _currentMoveSpeed);
        }

        private void ApplyAgentMoveSpeed() => Navigator.ApplyAgentMoveSpeed();

        private bool IsActivelyMoving(float speed)
        {
            if (_agent != null && _agent.enabled && _agent.isOnNavMesh)
            {
                if (_agent.isStopped)
                    return false;
                if (!_agent.pathPending && _navigator != null && _navigator.RemainingDistance > Mathf.Max(_agent.stoppingDistance + 0.25f, 0.8f))
                    return true;
            }

            return speed > 0.18f;
        }

        internal void PauseForDoorInteraction(float seconds) => Navigator.PauseForDoorInteraction(seconds);

        internal void StopForWorldInteraction(float seconds)
        {
            PauseForDoorInteraction(seconds);
        }

        internal void PlayWorldInteractionGesture()
        {
            // Item interaction uses its carry/release pose, never the full-body Signal.
        }

        internal void OverrideWorldInteractionStoppingDistance(float distance) => Navigator.OverrideWorldInteractionStoppingDistance(distance);

        // An action's reach contract, applied and released by whoever issues the order.
        internal void ApplyApproachProfile(BlacksiteApproachProfile profile) => Navigator.ApplyApproachProfile(profile);
        internal void ReleaseApproachProfile() => Navigator.ReleaseApproachProfile();
        // Dwell may not accumulate while the actor is still travelling, nor before he is turned
        // toward the thing he is about to operate.
        internal bool IsSettledForInteraction => _agent == null || !_agent.enabled || !_agent.isOnNavMesh
            || _agent.velocity.magnitude <= .35f;

        // A dwell is in force (name kept for the native fixtures).
        internal bool IsWorldInteractionHoldActive => Navigator.IsWorldInteractionHoldActive;

        internal void RestoreWorldInteractionNavigation() => Navigator.RestoreWorldInteractionNavigation();

        internal void RequestImmediateDestinationRefresh() => Navigator.RequestImmediateDestinationRefresh();

        // The soldier-level shorthand passes the navigator's motion result straight
        // through; a caller may ignore it.
        private BlacksiteMotionVerdict SetDestinationThrottled(Vector3 destination, bool validatePath = true, string issuer = "order") => Navigator.SetDestinationThrottled(destination, validatePath: validatePath, issuer: issuer);


        // Every caller of this shim is an interaction step (door, entrance, elevator,
        // objective queue or approach), so the issuer tag is named once here rather than at
        // fifteen call sites. The signature is left at one parameter deliberately: native fixtures
        // resolve it by name with a single argument.
        internal void IssueRawAgentDestination(Vector3 resolved) => Navigator.IssueAgentDestination(resolved, "interaction");

        private float GetDeploymentStaggerSeconds()
        {
            return BlacksiteRetrievalTuning.GetDeploymentDelay(
                _tacticalRole,
                _index,
                _animationSeed);
        }

        // The replicated animation role speed (the NetVar UpdateAnimation writes). A
        // stroll is calibrated over the Normal role, so only Urgent raises it.
        private float GetRoleMoveSpeed() => BlacksitePatrolPolicy.RoleSpeed(CurrentPace);

        /// <summary>
        /// The pace this member walks now - Urgent under a named escalation, otherwise the
        /// order's declared pace while an order owns the body, and Normal under every other owner
        /// (a lost transport, any other selected behaviour).
        /// </summary>
        internal BlacksiteOrderPace CurrentPace
            => BlacksitePatrolPolicy.ResolvePace(_orderPace,
                !_transportLost
                && (SelectedBehaviour == BlacksiteBehaviour.SquadOrder || SelectedBehaviour == BlacksiteBehaviour.IdleWithGoal),
                UrgentEscalation);

        // The named escalations, the only things worth the urgent role speed. An alert
        // without contact is not one: the guard that heard it scans, and its next leg is Normal.
        // Running from a popped Jester - true while that is this member's evade (no window of
        // its own). A Jester winding up within its reaction radius
        // of any member; the squad keeps its objective and does it faster. The flag is the 0.2 s
        // host scan's own derived bool, so this is a field read on the quiet path.
        private bool UrgentEscalation
            => IsObjectiveCombatActive || IsRaidWithdrawing
               || IsFleeingPoppedJester || BlacksiteVanillaMonsters.CrankingJesterKnown;

        private void UpdateRoleCues()
        {
            // Role cues are voice only. The only gesture clips are aimed full-body strafes
            // and turns (Signal = QuickStrafe, Radio = RifleTurnIdle), so a rest-stance guard
            // snapped into an aimed strafe on every cue; there is no hand-signal clip yet.
            // The cadence roll is local Random, so only the server rolls it.
            if (!IsServerAuthority() || !_initialized || isEnemyDead || Time.time < _nextRoleCueTime)
                return;

            _nextRoleCueTime = Time.time + UnityEngine.Random.Range(28f, 45f);
            if (_tacticalRole == BlacksiteSoldierTacticalRole.Leader)
                RequestSquadVoice(BlacksiteVoiceEvent.TacticalAction, volume: 0.58f, ambient: true);
        }

        private void PlayDeployCue()
        {
            if (_deployCuePlayed)
                return;

            _deployCuePlayed = true;
            switch (_tacticalRole)
            {
                case BlacksiteSoldierTacticalRole.Pointman:
                    break;
                case BlacksiteSoldierTacticalRole.Leader:
                    // No Radio gesture on deploy (see UpdateRoleCues).
                    if (TryGetSquadDirector(out BlacksiteSquadDirector director))
                        director.ReportInitialEntry(this);
                    break;
            }
        }

        // The Unity reads stay here; the arbitration is
        // BlacksiteMotionPolicy.CommandedSpeed, which also names the term that bound the result so
        // the [UAT][Motion] line can print speedOwner= instead of leaving the number unattributed.
        private float GetAgentMoveSpeed() => GetAgentMoveSpeed(out _, out _);

        private float GetAgentMoveSpeed(out float roleSpeed, out BlacksiteSpeedOwner owner)
        {
            // The pace binds the role speed the rest of this arbitrates against: a Stroll
            // order walks StrollSpeed, a named escalation the urgent role speed (BlacksitePatrolPolicy.AgentSpeed).
            roleSpeed = BlacksitePatrolPolicy.AgentSpeed(CurrentPace);
            bool cargoCapped = IsPushingPayload;
            if (cargoCapped)
            {
                float cap = Y4NGZCompany.Contracts.Payload.PayloadCartController.NpcPushSpeed
                    * (Y4NGZCompany.Contracts.Payload.PayloadContract.ActiveCart?.NpcSlopeSpeedScale ?? 1f);
                // The cap binds the ROLE speed, so every term below arbitrates against the capped
                // value and no second Mathf.Min is needed.
                cargoCapped = cap < roleSpeed;
                roleSpeed = Mathf.Min(roleSpeed, cap);
            }
            // The pursuit floor. A Witness-RESERVED operator (the man walking the
            // target down, not the escort walking him out) that can see its target is commanded
            // above the target's own escape speed while that line of sight holds. It binds where
            // the caps bind - on the role speed, before the approach lerp and
            // the multipliers - and only upward, so a crouched, webbed or arriving pursuer is still
            // slowed by every term above it.
            //
            // The guard is what the member IS, not whether a cap happened to bind.
            // `cargoCapped` is false when a cap applies but is looser than the role speed, so it
            // would let a pushing member take the floor on exactly the frames the cap was not
            // the binding term. A reservation is not a carry, so in practice these are already
            // exclusive; the guard says so. An escort walks at his role speed - the
            // witness is attached - and takes no pursuit floor either.
            bool pursuing = !IsPushingPayload && !IsEscortingWitness && IsPursuingWitnessInSight;
            if (pursuing)
            {
                pursuing = BlacksiteMotionPolicy.WitnessPursuitSpeed > roleSpeed;
                roleSpeed = Mathf.Max(roleSpeed, BlacksiteMotionPolicy.WitnessPursuitSpeed);
            }
            return BlacksiteMotionPolicy.CommandedSpeed(
                roleSpeed,
                // The agent's remaining distance may only be read from an ACTIVE agent on a
                // NavMesh; a null check is not that check (GetRemainingDistance errors on an
                // inactive agent, during spawn before the warp onto the mesh and on every
                // death/capture). Navigator's RemainingDistance is the existing
                // AgentBound && hasPath guard and returns -1 when
                // it does not hold, which CommandedSpeed's approach lerp (remaining >= 0 and below
                // ApproachSlowdownDistance) never takes. It is finite on a path too.
                _navigator != null ? _navigator.RemainingDistance : -1f,
                IsServerAuthority() && ShouldUseApproachSlowdown(),
                _serverCrouched,
                Time.time < _webSlowUntil,
                cargoCapped,
                out owner,
                pursuing);
        }

        private bool ShouldUseApproachSlowdown()
        {
            if (_agent == null
                || !_agent.enabled
                || !_agent.isOnNavMesh
                || !_agent.hasPath
                || _agent.pathPending
                || Navigator.RemainingDistance >= ApproachSlowdownDistance
                || _extractingToShip)
            {
                return false;
            }

            // The lerp protects an ACTION's standing point, not a waypoint. A plain transit
            // goal - no reach contract, no ground-route corridor, no world interaction - is not
            // slowed toward WalkApproachSpeed over its last 1.4 m for nothing. A goal the member
            // is only passing through is walked at the role speed; the reach contract is the same
            // distinction BlacksiteNavigator.SetDestinationThrottled already makes for its re-issue threshold.
            if (Navigator.IsTransitGoal)
                return false;

            if (!TryGetSquadDirector(out BlacksiteSquadDirector director))
                return true;
            BlacksiteSquadOrderKind kind = director.CurrentOrderKind;
            return kind != BlacksiteSquadOrderKind.Contact
                && kind != BlacksiteSquadOrderKind.Extract
                && kind != BlacksiteSquadOrderKind.Board;
        }

        // An off-mesh agent is bound where the body stands or the member is stranded
        // (BlacksiteNavigator.BindInPlace); no body is moved to find navmesh. A ship passage and a
        // committed ride run the agent off the mesh by design and own it until they finish.

        private void SnapToNavMesh(Vector3 origin, float maxDistance) => Navigator.SnapToNavMesh(origin, maxDistance);

        private static Vector3 ResolveNavMeshPosition(Vector3 origin, float maxDistance)
        {
            if (NavMesh.SamplePosition(origin, out NavMeshHit hit, maxDistance, NavMesh.AllAreas))
                return hit.position;
            return origin;
        }
    }
}
