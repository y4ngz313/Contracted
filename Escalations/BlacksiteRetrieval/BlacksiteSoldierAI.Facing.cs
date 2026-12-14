using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        // Every caller of FacePoint keeps the 0.5 s
        // FacingRequestHoldSeconds. The overload below exists for the idle facing sweep, which is
        // the only caller that holds a look for longer than a think.
        private void FacePoint(Vector3 point) => FacePoint(point, FacingRequestHoldSeconds);

        private void FacePoint(Vector3 point, float holdSeconds)
        {
            Vector3 direction = point - transform.position;
            direction.y = 0f;
            if (direction.sqrMagnitude <= 0.0001f)
                return;

            // Facing is a request, not an assignment: UpdateFacing turns towards it at a
            // bounded rate so think-rate callers cannot snap the soldier around.
            _facingTarget = point;
            _hasFacingTarget = true;
            _facingTargetExpiry = Time.time + Mathf.Max(0.1f, holdSeconds);
            _facingHoldExtended = false;
        }

        private void UpdateFacing()
        {
            if ((_combatController != null && _combatController.HasCombatIntent) || WatchFaces)
            {
                // Combat aim owns rotation while engaged, and so does a watcher's Coil-Head
                // (WatchFaces); drop the stimulus request so a stale facing target
                // cannot resume once the engagement or the watch ends.
                _hasFacingTarget = false;
                // A combat intent is a real order. The sweep ends with it and never
                // resumes on its own; the duty board arms a new one if the member goes idle again.
                EndFacingSweep();
                return;
            }

            // The idle facing sweep. It turns the head only; a member at its
            // goal is arrived and nothing holds its body.
            if (_facingSweeping)
            {
                if (FacingSweepInterrupted())
                    EndFacingSweep();
                else if (!_hasFacingTarget || Time.time >= _facingTargetExpiry)
                    RequestFacingSweepTarget(_facingSweepIndex + _facingSweepStride);
            }

            if (!_hasFacingTarget)
                return;

            if (Time.time >= _facingTargetExpiry
                || IsActivelyMoving(_currentMoveSpeed))
            {
                _hasFacingTarget = false;
                return;
            }

            // BlacksiteStancePolicy.IdleFacingMode. A moving body - chiefly one the
            // rule above keeps because its agent is stopped while a crossing motor carries the transform (an
            // entrance member walks as an agent; arrival at the threshold point fires the paired teleport) - turns at once
            // at 240 deg/s; a standing one first settles for IdleTurnSettleSeconds (so the
            // damped Speed the rest turns are authored on is down too) and then turns at the stance's
            // idle rate, 68 deg/s on a lowered rifle.
            bool moving = _stationarySince < 0f;
            float stillSeconds = moving ? 0f : Time.time - _stationarySince;
            bool restClipSet = !UsesBaton && _restStanceAuthored && _hasStance
                && _stance.Reason == BlacksiteStanceReason.Rest && (_poseFlags.Value & CrouchedPoseFlag) == 0;
            BlacksiteIdleFacingMode mode = BlacksiteStancePolicy.IdleFacingMode(moving, stillSeconds, restClipSet, out float rate);
            // A one-shot request (the 0.5 s stimulus look) is kept alive until a settling or
            // rest-rate turn can finish (BlacksiteStancePolicy.FacingHoldFor). The extension is applied
            // ONCE per request, from the first evaluation: the yaw error only shrinks as the body turns,
            // so the first estimate covers the whole turn, and a finished look then expires on time.
            if (!_facingHoldExtended && (mode == BlacksiteIdleFacingMode.Settle || rate < FacingTurnDegreesPerSecond))
            {
                _facingHoldExtended = true;
                Vector3 flat = _facingTarget - transform.position;
                flat.y = 0f;
                float yawError = flat.sqrMagnitude > .01f
                    ? Vector3.SignedAngle(Vector3.ProjectOnPlane(transform.forward, Vector3.up), flat, Vector3.up)
                    : 0f;
                _facingTargetExpiry = Mathf.Max(_facingTargetExpiry, Time.time
                    + BlacksiteStancePolicy.FacingHoldFor(BlacksiteStancePolicy.IdleTurnSettleSeconds - stillSeconds, yawError, rate));
            }
            if (mode == BlacksiteIdleFacingMode.Settle)
                return;
            FaceCombatPoint(_facingTarget, rate);
        }

        /// <summary>
        /// Where a patrolling guard looks on arriving at
        /// <paramref name="waypoint"/>: the one turn <see cref="BlacksiteStancePolicy.PatrolLookYaw"/>
        /// sizes from the body's arrival heading and the outward (<paramref name="outwardPoint"/>),
        /// at the outward's own distance. Latched, so a think-rate caller does not turn again from
        /// the heading the turn produced; the squad-order arrival and the idle sweep both ask here.
        /// </summary>
        internal Vector3 PatrolLookPoint(Vector3 waypoint, Vector3 outwardPoint)
        {
            if (_hasPatrolLook
                && HorizontalDistance(_patrolLookFor, waypoint) <= BlacksiteArrivalPolicy.MinDestinationChange
                && HorizontalDistance(_patrolLookFrom, transform.position) <= BlacksiteArrivalPolicy.MinDestinationChange)
                return _patrolLookPoint;
            Vector3 outward = outwardPoint - waypoint; outward.y = 0f;
            Vector3 forward = transform.forward; forward.y = 0f;
            if (outward.sqrMagnitude < .0001f || forward.sqrMagnitude < .0001f)
                return outwardPoint;
            float yaw = BlacksiteStancePolicy.PatrolLookYaw(Vector3.SignedAngle(forward, outward, Vector3.up));
            _patrolLookPoint = transform.position + Quaternion.Euler(0f, yaw, 0f) * forward.normalized * outward.magnitude;
            _patrolLookFor = waypoint; _patrolLookFrom = transform.position;
            _hasPatrolLook = true;
            return _patrolLookPoint;
        }

        internal bool IsFacingSweeping => _facingSweeping;
        internal int FacingSweepIndex => _facingSweeping ? _facingSweepIndex : -1;
        internal int FacingSweepCount => _facingSweeping ? _facingSweepCount : 0;

        /// <summary>
        /// The closed value the duty board prints as <c>benefit=sweep:&lt;kind&gt;</c>.
        /// </summary>
        internal string FacingSweepTargetToken
        {
            get
            {
                if (!_facingSweeping || _facingSweepCount <= 0) return BlacksiteDiagnosticFormat.None;
                switch (_facingSweepKinds[_facingSweepIndex])
                {
                    case FacingSweepEntranceKind: return "entrance";
                    case FacingSweepCornerKind: return "corner";
                    default: return "doorway";
                }
            }
        }

        /// <summary>
        /// Arms (or keeps) the idle facing sweep over <paramref name="targets"/>. The duty board
        /// builds the list from the room graph; this owns the hold, the per-target clock and the
        /// seeded starting index.
        /// </summary>
        internal void BeginFacingSweep(IReadOnlyList<Vector3> targets, IReadOnlyList<byte> kinds)
        {
            int count = targets != null ? targets.Count : 0;
            if (count <= 0 || kinds == null || kinds.Count != count)
            {
                EndFacingSweep();
                return;
            }

            if (_facingSweeping && SameFacingSweepTargets(targets))
            {
                // The board reviews an idle choice every four seconds and the room has not
                // changed, so this is the same sweep. Restarting it here would re-arm the current
                // target and the member would never look anywhere else.
                return;
            }

            if (_facingSweepTargets.Length < count)
            {
                _facingSweepTargets = new Vector3[count];
                _facingSweepKinds = new byte[count];
                _facingSweepClear = new float[count];
            }
            for (int i = 0; i < count; i++)
            {
                _facingSweepTargets[i] = targets[i];
                _facingSweepKinds[i] = kinds[i];
                // The member stands for the sweep, which ends when it moves.
                _facingSweepClear[i] = LookClearance(targets[i] - transform.position);
            }
            _facingSweepCount = count;
            // The synchronisation guard: six members standing in one room start on six different
            // targets (the first clear look from there), so they do not stare at one doorway.
            _facingSweepIndex = ((MemberIndex % count) + count) % count;
            _facingSweepStride = BlacksiteRetrievalTuning.GetFacingSweepStride(AnimationSeed, count);
            _facingSweeping = true;
            _facingSweepHadIssue = Navigator.HasIssuedDestination;
            _facingSweepIssue = Navigator.IssuedDestination;
            RequestFacingSweepTarget(_facingSweepIndex);
        }

        /// <summary>
        /// Ends the sweep.
        /// </summary>
        internal void EndFacingSweep()
        {
            if (!_facingSweeping) return;
            _facingSweeping = false;
            _facingSweepCount = 0;
            _hasFacingTarget = false;
        }

        private bool SameFacingSweepTargets(IReadOnlyList<Vector3> targets)
        {
            if (targets.Count != _facingSweepCount) return false;
            for (int i = 0; i < _facingSweepCount; i++)
                if (Vector3.SqrMagnitude(targets[i] - _facingSweepTargets[i]) > 0.0025f)
                    return false;
            return true;
        }

        private bool FacingSweepInterrupted()
        {
            // Something is carrying this body: a recovery, a passage, an elevator or a real leg.
            if (IsActivelyMoving(_currentMoveSpeed)) return true;
            if (!Navigator.HasIssuedDestination) return false;
            if (!_facingSweepHadIssue) return true;
            // The issue gate drops anything inside BlacksiteArrivalPolicy.MinDestinationChange of
            // the point already issued, so this is exactly the set of destinations that reached
            // the agent since the sweep began.
            return Vector3.Distance(Navigator.IssuedDestination, _facingSweepIssue)
                > BlacksiteArrivalPolicy.MinDestinationChange;
        }

        private void RequestFacingSweepTarget(int index)
        {
            int at = BlacksiteIdlePolicy.FirstClearLook(_facingSweepClear, _facingSweepCount, index, _facingSweepStride);
            Vector3 look;
            if (at >= 0) look = _facingSweepTargets[at];
            else
            {
                // No target clears the eye ray, so the asked one's look turns to the room
                // side; a closet has none and the sweep ends.
                at = ((index % _facingSweepCount) + _facingSweepCount) % _facingSweepCount;
                if (!TryRoomSideLook(_facingSweepTargets[at], out look))
                {
                    EndFacingSweep();
                    return;
                }
            }
            _facingSweepIndex = at;
            FacePoint(look, BlacksiteRetrievalTuning.GetFacingSweepHoldSeconds(AnimationSeed, at));
        }

        // How far the eye ray (EyeMetres up, HasSight's mask) runs along a flat bearing
        // before a surface, capped at ClearLookMetres; a bearing the member stands on measures 0.
        private float LookClearance(Vector3 bearing)
        {
            bearing.y = 0f;
            if (bearing.sqrMagnitude <= 0.0001f) return 0f;
            int mask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
            BlacksiteHitchTracer.CountPhysicsQuery();
            return Physics.Raycast(transform.position + Vector3.up * BlacksiteIdlePolicy.EyeMetres, bearing.normalized, out RaycastHit hit,
                BlacksiteIdlePolicy.ClearLookMetres, mask, QueryTriggerInteraction.Ignore)
                ? hit.distance : BlacksiteIdlePolicy.ClearLookMetres;
        }

        // A refused look's room side: the reverse of its bearing, then the two
        // perpendiculars, the first that clears. False in a closet, where there is no look.
        private bool TryRoomSideLook(Vector3 point, out Vector3 look)
        {
            Vector3 flat = point - transform.position; flat.y = 0f;
            for (int side = 0; side < _roomSideClear.Length; side++) _roomSideClear[side] = LookClearance(RoomSide(flat, side));
            int at = BlacksiteIdlePolicy.FirstClearLook(_roomSideClear, _roomSideClear.Length, 0, 1);
            look = at >= 0 ? transform.position + RoomSide(flat, at) : point;
            return at >= 0;
        }

        private static Vector3 RoomSide(Vector3 flat, int side)
            => side == 0 ? -flat : side == 1 ? new Vector3(flat.z, 0f, -flat.x) : new Vector3(-flat.z, 0f, flat.x);

        // The facing error at the moment a turn is asked for, before this frame's step, is
        // what the in-place turn presents (PublishTurnAngleServer). The navigator's own traversal facing
        // (ladder, jump, passage) calls Navigator.FaceCombatPoint directly and never lands here.
        internal void FaceCombatPoint(Vector3 point, float degreesPerSecond)
        {
            Vector3 flat = point - transform.position;
            flat.y = 0f;
            if (flat.sqrMagnitude > .01f)
            {
                _facingYawError = Vector3.SignedAngle(Vector3.ProjectOnPlane(transform.forward, Vector3.up), flat, Vector3.up);
                _facingYawFrame = Time.frameCount;
            }
            Navigator.FaceCombatPoint(point, degreesPerSecond);
        }

        internal void FaceWorldInteraction(Vector3 point)
        {
            FacePoint(point);
        }

        internal bool IsFacing(Vector3 point, float degrees)
        {
            Vector3 flat = point - transform.position;
            flat.y = 0f;
            return flat.sqrMagnitude <= .0001f
                || Vector3.Angle(Vector3.ProjectOnPlane(transform.forward, Vector3.up), flat) <= degrees;
        }
    }
}
