using UnityEngine;
using System.Collections.Generic;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        private readonly System.Collections.Generic.Queue<(float At, float Metres)> _movementSamples = new System.Collections.Generic.Queue<(float, float)>();
        private Vector3 _diagnosticPrevious;
        private float _diagnosticMetres, _diagnosticNextSample, _movedMetresLast5s;
        private bool _diagnosticPositionSet;
        // The five-second window smooths the Decision heartbeat but hides a stall: a member parked
        // for one second inside it still reports metres of movement. The one-second trailing
        // window is what stallOwner arbitrates against.
        private readonly System.Collections.Generic.Queue<(float At, float Metres)> _motionSamples1s = new System.Collections.Generic.Queue<(float, float)>();
        private float _speedLast1s;
        private float _lastMotionAt;
        private bool _lastMotionAtSet;
        private string _lastStallOwner;
        private BlacksiteStallOwner _lastStallOwnerKind;
        private string _lastStallDetail;
        // The pacing owner the last emitted line carried, for the change gate.
        private BlacksiteSpeedOwner _lastSpeedOwner = BlacksiteSpeedOwner.None;
        private bool _stallOwnerKnown;
        private float _nextMotionTraceAt;
        internal string LastStallOwner => _lastStallOwner ?? "none";

        /// <summary>
        /// The key every per-soldier diagnostic gate folds against. It is the soldier's
        /// NETWORK IDENTITY, not its squad ordinal: member indices run 0..3 WITHIN a squad, so on a
        /// moon carrying two squads every index is shared and one squad's stall would open, extend
        /// and cap the other squad's window. Identical by construction to
        /// <c>BlacksiteNavigator.MotionRequestKey</c>, which is keyed this way for the same reason,
        /// so a soldier folds against itself whichever gate is asking. <c>member=N</c> stays the
        /// printed label; the key is not the label.
        /// </summary>
        internal int DiagnosticIdentity
            => NetworkObject != null && NetworkObject.IsSpawned
                ? unchecked((int)NetworkObject.NetworkObjectId)
                : GetInstanceID();

        private void MeasureActualMovement()
        {
            if (!BlacksiteDiagnostics.Enabled) return;
            var position = transform.position;
            if (_diagnosticPositionSet) _diagnosticMetres += Vector3.Distance(position, _diagnosticPrevious);
            _diagnosticPositionSet = true; _diagnosticPrevious = position;
            if (Time.time >= _diagnosticNextSample)
            {
                _diagnosticNextSample = Time.time + .2f;
                _movementSamples.Enqueue((Time.time, _diagnosticMetres));
                while (_movementSamples.Count > 1 && _movementSamples.Peek().At < Time.time - 5f) _movementSamples.Dequeue();
                _movedMetresLast5s = _diagnosticMetres - _movementSamples.Peek().Metres;
                _motionSamples1s.Enqueue((Time.time, _diagnosticMetres));
                while (_motionSamples1s.Count > 1 && _motionSamples1s.Peek().At < Time.time - 1f) _motionSamples1s.Dequeue();
                var oldest = _motionSamples1s.Peek();
                float span = Time.time - oldest.At;
                _speedLast1s = span > .05f ? (_diagnosticMetres - oldest.Metres) / span : 0f;
            }
            // Owner arbitration runs every frame; the displacement windows above are resampled at
            // 5 Hz because that is what smooths them. A stallOwner change is therefore in the log
            // in the frame it happens, which is what makes an episode's start and end exact.
            TraceMotion();
        }

        // One line per second per alive server-authoritative member, plus one immediately on every
        // stallOwner change, so a stall's owner and its start are both in the log without any
        // cross-referencing. Everything below runs only under BlacksiteDiagnostics.Enabled, which
        // MeasureActualMovement has already established.
        private void TraceMotion()
        {
            // Windows are only ever opened on the host, so only the host retires them.
            if (!IsServerAuthority()) return;
            int captureKey = DiagnosticIdentity;
            // The expiry sweep runs BEFORE any open below, and it runs on the paths that
            // return early too. Before the open, because a re-open on the very frame the old
            // window expires would otherwise extend it and the close line would never print. On
            // the early-return paths, because a member that dies or is torn down mid-window still
            // has a window to retire, and Update keeps calling this pass for a dead member, so
            // this is where its close line comes from. A member DESPAWNED outright stops ticking
            // and its record is cleared by BlacksiteDiagnostics.Reset with the round.
            BlacksiteDiagnostics.CloseExpiredDetailWindow(captureKey, MemberIndex);
            if (!_initialized || isEnemyDead) return;
            var navigator = _navigator;
            if (navigator == null) return;
            BlacksiteMotionSample sample = navigator.BuildMotionSample(_speedLast1s);
            if (sample.Speed >= BlacksiteMotionPolicy.MovingSpeed || !_lastMotionAtSet)
            { _lastMotionAt = Time.time; _lastMotionAtSet = true; }
            // Compare the owner and its detail, not the printed token: composing the seven-owner token
            // once a frame per member for a whole mission is a string allocation the arbitration
            // does not need. The token is built only on the frame the line is actually emitted.
            BlacksiteStallOwner ownerKind = BlacksiteMotionPolicy.Classify(sample, out string detail);
            // The speed owner is part of the change test, so a member whose pacing
            // owner changes while it is still classified moving has that change in the log on the
            // frame it happens, exactly like stallOwner. The enum comparison costs nothing; the
            // token is built only on the frame the line is emitted.
            BlacksiteSpeedOwner speedOwner = BlacksiteMotionPolicy.ClassifySpeedOwner(sample);
            // The two owner transitions are split out of the change test. A transition
            // is ALWAYS logged, capture window or not, because it is the line that names when a
            // stall started and who owns it. Everything else - a change of the hold detail
            // alone - is detail, and detail is only logged inside a window.
            bool stallOwnerTransition = !_stallOwnerKnown || ownerKind != _lastStallOwnerKind;
            bool transition = stallOwnerTransition || speedOwner != _lastSpeedOwner;
            bool changed = transition
                || !string.Equals(detail, _lastStallDetail, System.StringComparison.Ordinal);
            _stallOwnerKnown = true;
            _lastStallOwnerKind = ownerKind;
            _lastStallDetail = detail;
            _lastSpeedOwner = speedOwner;

            // Open a detail capture window when the stall owner changes. The expiry sweep
            // above has already retired any window that ended this frame, so this either extends a
            // genuinely live window or opens a fresh one.
            if (stallOwnerTransition)
                BlacksiteDiagnostics.OpenDetailWindow(captureKey, MemberIndex, "stall");

            bool windowOpen = BlacksiteDiagnostics.IsDetailOpen(captureKey);
            bool heartbeatDue = Time.time >= _nextMotionTraceAt;

            // When the window is closed and nothing transitioned, silently advance
            // the heartbeat without emitting.
            if (!transition && !windowOpen)
            {
                if (heartbeatDue)
                    _nextMotionTraceAt = Time.time + 1f;
                return;
            }

            // `changed` subsumes `transition`, so a surviving frame here is either a detail
            // change or the heartbeat, and both have already been proven to be inside a window.
            if (!changed && !heartbeatDue) return;
            if (heartbeatDue)
                _nextMotionTraceAt = Time.time + 1f;
            // Nothing is built while output is muted; the line is counted in AllowLine.
            if (!BlacksiteDiagnostics.AllowLine()) return;
            // Refreshed on every change and on every heartbeat that prints, so the [UAT][Decision]
            // line that joins on it can never print a stale owner. While output is muted it is not
            // refreshed, and nothing that joins on it prints then.
            string owner = BlacksiteMotionPolicy.Describe(ownerKind, detail);
            _lastStallOwner = owner;
            BlacksiteDiagnostics.Log(
                "Motion",
                $"member={MemberIndex}, stallOwner={owner}, sinceMotion={Time.time - _lastMotionAt:0.00}"
                + $", speed={sample.Speed:0.00}, agentVelocity={navigator.AgentVelocity:0.00}, desiredSpeed={navigator.DesiredSpeed:0.00}, "
                + navigator.MotionDetails(sample, BehaviourGoal)
                // Appended LAST, after claimOffset=, so every key the score script
                // already parses keeps its position.
                + $", speedOwner={BlacksiteMotionPolicy.SpeedOwnerToken(speedOwner)}"
                // Appended after speedOwner=. A monotonic per-member count of the
                // identical-point re-issues the gate refused. It is deliberately NOT part of the
                // change test above: a counter that moves on its own would make every frame a
                // change and defeat the gate this line is folded by.
                + $", dropped={navigator.DroppedIssues}"
                // Appended after dropped=: who writes the body, and the seconds left on the dwell
                // ("-" when none).
                + $", writer={sample.BodyWriter}"
                + $", dwell={(sample.DwellUntil > sample.Now ? (sample.DwellUntil - sample.Now).ToString("0.0") : "-")}"
                // leg= and legRemaining=.
                + BlacksiteNavigator.MotionLegDetails(sample));
        }

        /// <summary>
        /// Whether the gait sample may run. While output is muted it never runs: the
        /// line it would print at its own 5 Hz, on the server only, is counted here instead for the
        /// [UAT][Cost] census. SampleGait's own first check (an animator with a controller) is
        /// required too, so muted and unmuted count the same members.
        /// </summary>
        private bool AllowGaitSample()
        {
            if (!BlacksiteDiagnostics.OutputMuted) return true;
            if (_animator != null && _animator.runtimeAnimatorController != null
                && Time.time >= _nextGaitSampleAt && IsServerAuthority())
            {
                _nextGaitSampleAt = Time.time + GaitSampleIntervalSeconds;
                BlacksiteHitchTracer.CountUatLine();
            }
            return false;
        }

        private float _lastBodyAimAngle, _lastRifleAimAngle;

        // The member's published intent, written only by CommitBehaviour and the
        // initializing and dead branches. Host only, never replicated.
        private BlacksiteMemberIntent _intent;
        internal BlacksiteMemberIntent Intent => _intent;

        // [UAT][Decision] prints that row when it changes, never as a heartbeat.
        private void PublishIntent(BlacksiteBehaviour intent, string reason)
        {
            if (intent == _intent.Intent && reason == _intent.Reason) return;
            _intent = new BlacksiteMemberIntent(intent, reason, Time.time);
            if (BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log("Decision", $"member={MemberIndex}, intent={intent}, reason={reason}, since={_intent.Since:0.00}");
        }

        internal string CombatDecisionDetails
        {
            get
            {
                bool bound = _agent != null && _agent.enabled && _agent.isOnNavMesh;
                return $"movedMetresLast5s={_movedMetresLast5s:0.00}, behaviour={SelectedBehaviour}, goal={BehaviourGoal?.ToString() ?? "none"}, issued={(Navigator.HasIssuedDestination ? Navigator.IssuedDestination.ToString("0.00") : "none")}, stallOwner={LastStallOwner}, branch={_intent.Reason ?? BlacksiteDiagnosticFormat.None}, motionHeld={_motionHeld}, navBound={bound}, path={(bound && _agent.hasPath)}, remaining={Navigator.RemainingDistance:0.00}, bodyAngle={_lastBodyAimAngle:0.0}, rifleAngle={_lastRifleAimAngle:0.0}, {_aimPose?.FireReadinessDetails ?? "pose=missing"}";
            }
        }

        // The close-in's own evidence: the melee branch reports the baton phase, the measured
        // geometry, the stop distance in force and who owns it, the navigation state and who owns
        // movement. The rifle fields (unseen, magazine, weapon state, an empty moveGoal) say
        // nothing about why an actor two metres from its target is standing still.
        /// <summary>
        /// The collider <see cref="MeasureBatonContact"/> actually took this engagement's
        /// geometry from, with the vertical span the gate is decided on and the body's own size.
        /// One token, no spaces, so the comma-separated melee line stays parseable by score.ps1.
        ///
        /// <c>none</c> means the measurement fell back to the contact's transform root - the
        /// contact has no non-trigger collider, or its bounds are degenerate - which is a different
        /// fact from a badly placed collider.
        /// </summary>
        private string BatonContactBodyDetails
        {
            get
            {
                var body = _batonContactBody;
                if (body == null) return BlacksiteDiagnosticFormat.None;
                Bounds bounds = body.bounds;
                return $"{body.name}|y={bounds.min.y:0.00}..{bounds.max.y:0.00}"
                    + $"|size={bounds.size.x:0.00}x{bounds.size.y:0.00}x{bounds.size.z:0.00}";
            }
        }

        internal string MeleeDecisionDetails
        {
            get
            {
                var navigator = Navigator;
                bool bound = _agent != null && _agent.enabled && _agent.isOnNavMesh;
                var state = _baton.Value;
                return $"baton={state.Phase}, batonElapsed={(float)(GetServerTime() - state.Started):0.00}s"
                    // The gap is signed, so a negative number is a contact BELOW rather
                    // than an unset field. `none` is the unset field, and it has to be a word
                    // because every number in the signed range is now a legitimate answer.
                    + $", range={_batonRange:0.00}, angle={_batonAngle:0.0}, verticalGap={(float.IsNaN(_batonVertical) ? BlacksiteDiagnosticFormat.None : _batonVertical.ToString("0.00"))}"
                    // WHICH collider the geometry above was measured against, and where
                    // that collider actually is: a contact whose root sits at the soldier's feet
                    // can own a body part authored metres off the pivot, and the gap belongs to
                    // that part. The name and the span show which collider the pick landed on.
                    + $", profile={_batonContactProfile}, collider={BatonContactBodyDetails}"
                    + $", reach={BlacksiteEngagementGeometry.MinReach(_batonContactProfile):0.00}-{BlacksiteEngagementGeometry.MaxReach(_batonContactProfile):0.00}, stop={navigator.EffectiveStoppingDistance:0.00}, stopOwner={navigator.StoppingDistanceOwner}"
                    + $", goal={(_hasBatonApproachGoal ? _batonApproachGoal.ToString("0.00") : "none")}, goalAge={navigator.CombatDestinationAge:0.00}s"
                    + $", pathPending={(bound && _agent.pathPending)}, pathStatus={(bound ? _agent.pathStatus.ToString() : "unbound")}"
                    + $", remaining={navigator.RemainingDistance:0.00}, velocity={(bound ? _agent.velocity.magnitude : 0f):0.00}"
                    + $", movementOwner={navigator.MovementOwner}, movedMetresLast5s={_movedMetresLast5s:0.00}"
                    + $", blocked={_batonBlocked}, behaviour={SelectedBehaviour}, branch={_intent.Reason ?? BlacksiteDiagnosticFormat.None}"
                    // Appended at the end of the line: the range the commit was
                    // actually taken on, the rate that range is changing (positive opens) and the
                    // lead it was projected over.
                    // Both [UAT][Melee] and [UAT][CombatDecision] weapon=Baton carry them, because
                    // both lines end with this one detail string.
                    + $", predictedRange={_batonPredictedRange:0.00}, radialSpeed={_batonRadialSpeed:0.00}"
                    + $", lead={_batonLead:0.00}";
            }
        }

        private static readonly System.Collections.Generic.List<Light> CensusLights = new System.Collections.Generic.List<Light>();
        private static readonly System.Collections.Generic.List<SkinnedMeshRenderer> CensusSkins = new System.Collections.Generic.List<SkinnedMeshRenderer>();

        /// <summary>
        /// This member's share of the [UAT][Cost] census: animator layers, shadow-casting
        /// lights and skinned renderers that are on, and whether its agent is enabled.
        /// </summary>
        internal void AddToCostCensus(BlacksiteHitchLedger ledger)
        {
            int layers = _animator != null && _animator.runtimeAnimatorController != null ? _animator.layerCount : 0;
            int shadowLights = 0;
            GetComponentsInChildren(false, CensusLights);
            for (int i = 0; i < CensusLights.Count; i++)
                if (CensusLights[i].enabled && CensusLights[i].shadows != LightShadows.None) shadowLights++;
            int skins = 0;
            GetComponentsInChildren(false, CensusSkins);
            for (int i = 0; i < CensusSkins.Count; i++)
                if (CensusSkins[i].enabled) skins++;
            CensusLights.Clear();
            CensusSkins.Clear();
            var agent = _agent;
            ledger.AddSoldierCensus(layers, shadowLights, agent != null && agent.enabled, skins);
        }

        private void ReportJumpPresentation(string state, bool present)
        {
            if (_jumpPresentationReported || !BlacksiteDiagnostics.Enabled)
                return;

            _jumpPresentationReported = true;
            string controller = _animator != null && _animator.runtimeAnimatorController != null
                ? _animator.runtimeAnimatorController.name
                : BlacksiteDiagnosticFormat.None;
            BlacksiteDiagnostics.Log(
                "Jump",
                $"event=presentation, member={MemberIndex}, controller={controller}, state={state}, "
                + $"jumpState={(present ? "present" : "absent")}, "
                + $"fallback={(present ? BlacksiteDiagnosticFormat.None : "slide")}");
        }


        /// <summary>
        /// Once per member per round, on the first ladder or climb leg it presents.
        ///
        /// The ABSENT half is not gated on diagnostics. A controller that cannot
        /// play the climb it has been asked for is a build defect - a stale sidecar or a stale
        /// contracts bundle - and the whole of its visible consequence is a member ascending a
        /// ladder in a walk cycle, which reads as working. Gated behind
        /// <c>BlacksiteDiagnostics.Enabled</c>, the one line that says so would be absent from exactly
        /// the runs nobody was watching. The warning names the state that is missing, so a reader
        /// knows which asset to rebuild; the [UAT] line keeps its shape and its field order for
        /// the score script, and is still diagnostics-gated on the PRESENT side.
        /// </summary>
        private void ReportLadderPresentation(bool present, string climbState)
        {
            if (_ladderPresentationReported)
                return;
            if (present && !BlacksiteDiagnostics.Enabled)
                return;

            _ladderPresentationReported = true;
            string controller = _animator != null && _animator.runtimeAnimatorController != null
                ? _animator.runtimeAnimatorController.name
                : BlacksiteDiagnosticFormat.None;
            if (!present)
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Blacksite] Soldier controller '{controller}' has no '{climbState}' state (member {MemberIndex});"
                    + $" the climb shows plain {BlacksiteTraversalPresentation.Fallback} and is NOT an authored climb. Rebuild the bundle that carries it.");
            if (BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log(
                    "WorldLadder",
                    $"event=presentation, member={MemberIndex}, controller={controller}, "
                    + $"ladderState={(present ? "present" : "absent")}, "
                    + $"fallback={(present ? BlacksiteDiagnosticFormat.None : BlacksiteTraversalPresentation.Fallback)}");
        }

        private void LogAnimatorStateOnce()
        {
            if (_animationLogged || _animator == null)
                return;

            _animationLogged = true;
            Avatar avatar = _animator.avatar;
            string controllerName = _animator.runtimeAnimatorController != null ? _animator.runtimeAnimatorController.name : "null";
            string avatarName = avatar != null ? avatar.name : "null";
            bool avatarHuman = avatar != null && avatar.isHuman;
            bool avatarValid = avatar != null && avatar.isValid;
            int aimLayer = BlacksiteSoldierAimPose.ResolveAimLayer(_animator);
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] Soldier animator controller={controllerName}, avatar={avatarName}, human={avatarHuman}, valid={avatarValid}, layers={_animator.layerCount}, params={_animator.parameterCount}, aimLayer={aimLayer}.");
            if (!HasAnimatorState(RifleLadderClimbStateHash))
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] Soldier controller has no LadderClimb state; a ladder climb shows plain {BlacksiteTraversalPresentation.Fallback}. Rebuild lgucontracts.bundle.");
            if (aimLayer < 0)
            {
                ContractsBootstrap.Log?.LogWarning(
                    "[MoonContracts.Blacksite] Soldier controller has no 'Aim' layer (#315); the upper-body aim overlay is off and only the look-at and torso pitch can run. Rebuild lgucontracts.bundle.");
            }
        }

        /// <summary>
        /// The gait sample.
        ///
        /// A "stable state hash" on its own is evidence of nothing. The
        /// shipped StandingPatrol and StandingAimed states are LOOPING MoveX/MoveZ blend trees
        /// (BlacksiteAimPosePolicy: twelve locomotion children each, differing
        /// only in their (0,0) centre), so their hash is identically stable for a member sprinting,
        /// strafing and standing still. What separates those three is never the state. It is
        ///
        ///  1. the blend the tree was actually given (moveX=, moveZ=, speed=, moveSpeed=),
        ///  2. the clips that blend actually selected and at what weight (clips=),
        ///  3. the rate the state's own clock is running at (animSpeed=, cycles=, clock=), and
        ///  4. whether an override layer took the body back off the tree afterwards (layers=).
        ///
        /// All four, per member, at a fixed rate, for as long as the run lasts - which is what
        /// "sampleable over sustained loops" means. Two frames cannot distinguish a stopped clock
        /// from a slow one.
        ///
        /// Every float prints as target/held: the value THIS frame asked for, and the value the
        /// animator is holding after <see cref="AnimationFloatDampTime"/> has had its say. A damp
        /// time that cannot keep up with its signal shows up as a held column that never reaches
        /// its target column, and nothing else in BlacksiteSoldierAI can see that.
        ///
        /// cycles= is the number the finding actually needs: the state's own normalised time,
        /// advanced per REAL second, across two consecutive samples of the same state. A looping
        /// locomotion state whose cycles= is zero has a stopped clock; one whose cycles= is healthy
        /// while the body slides has a blend, a mask or a layer problem instead. len= converts it
        /// to clip seconds.
        ///
        /// clock= names the owner of _animator.speed on the sampled frame, from the same four
        /// latches the writers arbitrate with. `clock=none` beside an animSpeed that is not 1 is
        /// exactly the "speed left where a previous owner set it" case, in one token.
        ///
        /// yawOffset= is the frame question. The blend is written in the AI ROOT's local frame
        /// (transform.InverseTransformDirection), while the clips play on the Animator, which is a
        /// descendant of the visual root (BlacksiteSoldierRigBinding: VisualRoot's child Animator)
        /// and carries its own rotation. A non-zero yawOffset means moveX/moveZ are being written
        /// in the wrong frame and the legs are walking a direction the body is not.
        /// </summary>
        internal const float GaitSampleIntervalSeconds = 0.2f;
        private float _nextGaitSampleAt;
        private float _lastGaitSampleAt;
        private int _gaitSampleIndex;
        private int _lastGaitStateHash;
        private float _lastGaitStateTime;
        private bool _hasGaitStateTime;
        // Main thread only, filled and drained inside one call, exactly like the baton scratch
        // collections BlacksiteSoldierAI.Equipment.cs keeps. Nothing here survives the method, and nothing here
        // is touched at all unless diagnostics are on.
        private static readonly List<AnimatorClipInfo> GaitClipScratch = new List<AnimatorClipInfo>(8);
        private static readonly System.Text.StringBuilder GaitLine = new System.Text.StringBuilder(768);

        private void SampleGait(
            float delta,
            Vector3 rawVelocity,
            Vector3 planarVelocity,
            Vector3 localPlanarVelocity,
            float moveX,
            float moveZ,
            float normalizedSpeed,
            float maxSpeed,
            float climbBlend,
            float normalizedTurnRate,
            float turnAngleValue,
            bool agentBound)
        {
            // BlacksiteDiagnostics.Enabled is the caller's guard and is not re-read here.
            if (_animator == null || _animator.runtimeAnimatorController == null)
                return;
            // Host-side. The host is the sole writer of every value below, so a host sample is the
            // writer's own record rather than a rendering of it. The blend normalization and
            // calibrated stride clock share the host-published role speed on every peer.
            // This diagnostic is host-only; connected-client presentation needs its own capture.
            if (!IsServerAuthority())
                return;

            float now = Time.time;
            if (now < _nextGaitSampleAt)
                return;
            _nextGaitSampleAt = now + GaitSampleIntervalSeconds;

            int layerCount;
            float animatorSpeed;
            int stateHash = 0;
            float stateTime = 0f;
            float stateLength = 0f;
            bool inTransition = false;
            int nextHash = 0;
            float nextTime = 0f;
            try
            {
                layerCount = _animator.layerCount;
                animatorSpeed = _animator.speed;
                if (layerCount > 0)
                {
                    AnimatorStateInfo current = _animator.GetCurrentAnimatorStateInfo(0);
                    stateHash = current.fullPathHash;
                    stateTime = current.normalizedTime;
                    stateLength = current.length;
                    inTransition = _animator.IsInTransition(0);
                    if (inTransition)
                    {
                        AnimatorStateInfo next = _animator.GetNextAnimatorStateInfo(0);
                        nextHash = next.fullPathHash;
                        nextTime = next.normalizedTime;
                    }
                    _animator.GetCurrentAnimatorClipInfo(0, GaitClipScratch);
                }
                else
                {
                    GaitClipScratch.Clear();
                }
            }
            catch
            {
                // An animator that has not bound yet answers nothing; the next sample will.
                GaitClipScratch.Clear();
                return;
            }

            // Cycles per real second of the SAME state. A state change makes the difference
            // meaningless, so it is reported as none rather than as a number nobody can use.
            float cycles = float.NaN;
            if (_hasGaitStateTime && stateHash == _lastGaitStateHash)
            {
                float span = now - _lastGaitSampleAt;
                if (span > 0.001f)
                    cycles = (stateTime - _lastGaitStateTime) / span;
            }
            _lastGaitStateHash = stateHash;
            _lastGaitStateTime = stateTime;
            _lastGaitSampleAt = now;
            _hasGaitStateTime = true;

            float yawOffset = 0f;
            Transform animatorTransform = _animator.transform;
            if (animatorTransform != null && animatorTransform != transform)
            {
                yawOffset = Vector3.SignedAngle(
                    Vector3.ProjectOnPlane(transform.forward, Vector3.up),
                    Vector3.ProjectOnPlane(animatorTransform.forward, Vector3.up),
                    Vector3.up);
            }

            string clockOwner = UsesBaton ? "baton"
                : _traversalSpeedHeld ? "traversal"
                : _guardTraversalActive ? "shared-traversal"
                : _strideCalibrated ? "calibrated"
                : "none";

            var line = GaitLine;
            line.Clear();
            line.Append("member=").Append(MemberIndex)
                .Append(", i=").Append(_gaitSampleIndex++)
                .Append(", dt=").Append(delta.ToString("0.0000"))
                .Append(", role=").Append(maxSpeed.ToString("0.00"))
                .Append(", damp=").Append(AnimationFloatDampTime.ToString("0.000"));
            // The measurement itself: what the body did, before any normalisation. vRaw is the
            // unsmoothed transform delta and v is what the writes were derived from; on the host
            // they are the same vector, and the pair is printed so a client capture taken with the
            // authority gate lifted shows what ClientVelocitySmoothingSeconds did to it.
            line.Append(", vRaw=").Append(Vector3.ProjectOnPlane(rawVelocity, Vector3.up).ToString("0.00"))
                .Append(", v=").Append(planarVelocity.ToString("0.00"))
                .Append(", speed=").Append(planarVelocity.magnitude.ToString("0.000"))
                .Append(", vLocal=(").Append(localPlanarVelocity.x.ToString("0.00"))
                .Append(", ").Append(localPlanarVelocity.z.ToString("0.00")).Append(')');

            GaitAppendFloat(line, "moveX", moveX, MoveXHash);
            GaitAppendFloat(
                line,
                "moveZ",
                float.IsNaN(climbBlend) ? moveZ : climbBlend,
                MoveZHash);
            GaitAppendFloat(line, "speedParam", float.IsNaN(climbBlend) ? normalizedSpeed : climbBlend, SpeedHash);
            GaitAppendFloat(line, "moveSpeed", normalizedSpeed, MoveSpeedHash);
            GaitAppendFloat(line, "pvX", moveX, PlanarVelocityXHash);
            GaitAppendFloat(line, "pvY", moveZ, PlanarVelocityYHash);
            GaitAppendFloat(line, "turnRate", normalizedTurnRate, TurnRateHash);
            GaitAppendFloat(line, "turnAngle", turnAngleValue, TurnAngleHash);
            line.Append(", climbBlend=")
                .Append(float.IsNaN(climbBlend) ? BlacksiteDiagnosticFormat.None : climbBlend.ToString("0.000"));

            line.Append(", animSpeed=").Append(animatorSpeed.ToString("0.000"))
                .Append(", clock=").Append(clockOwner)
                .Append(", updateMode=").Append(_animator.updateMode)
                .Append(", culling=").Append(_animator.cullingMode)
                .Append(", rootMotion=").Append(_animator.applyRootMotion)
                .Append(", animEnabled=").Append(_animator.enabled)
                .Append(", initialized=").Append(_animator.isInitialized);

            line.Append(", state=").Append(stateHash)
                .Append(", stateTime=").Append(stateTime.ToString("0.000"))
                .Append(", len=").Append(stateLength.ToString("0.000"))
                .Append(", cycles=")
                .Append(float.IsNaN(cycles) ? BlacksiteDiagnosticFormat.None : cycles.ToString("0.000"))
                .Append(", transition=").Append(inTransition)
                .Append(", next=").Append(inTransition ? nextHash.ToString() : BlacksiteDiagnosticFormat.None)
                .Append(", nextTime=")
                .Append(inTransition ? nextTime.ToString("0.000") : BlacksiteDiagnosticFormat.None);

            line.Append(", clips=[");
            for (int i = 0; i < GaitClipScratch.Count; i++)
            {
                AnimatorClipInfo info = GaitClipScratch[i];
                if (i > 0)
                    line.Append('|');
                line.Append(info.clip != null ? info.clip.name : BlacksiteDiagnosticFormat.None)
                    .Append(':').Append(info.weight.ToString("0.00"));
            }
            line.Append(']');
            GaitClipScratch.Clear();

            // Every layer, by authored name, every sample. A lower body suppressed by an override
            // layer is visible here and nowhere else: the base layer keeps its weight and its
            // clips, and the layer above it is the one holding the legs.
            line.Append(", layers=[");
            for (int i = 0; i < layerCount; i++)
            {
                if (i > 0)
                    line.Append('|');
                line.Append(i).Append(':').Append(_animator.GetLayerName(i)).Append('=')
                    .Append(_animator.GetLayerWeight(i).ToString("0.00"));
            }
            line.Append(']');

            GaitAppendBool(line, "grounded", GroundedHash);
            GaitAppendBool(line, "aiming", AimingHash);
            GaitAppendBool(line, "crouched", CrouchedHash);
            GaitAppendBool(line, "climbing", ClimbingHash);
            line.Append(", stance=")
                .Append(HasParameter(StanceHash, AnimatorControllerParameterType.Int)
                    ? _animator.GetInteger(StanceHash).ToString()
                    : BlacksiteDiagnosticFormat.None);
            line.Append(", agentBound=").Append(agentBound)
                .Append(", yawOffset=").Append(yawOffset.ToString("0.00"))
                .Append(", aimWeight=")
                .Append(_aimPose != null ? _aimPose.LayerWeight.ToString("0.00") : BlacksiteDiagnosticFormat.None)
                .Append(", carryWeight=")
                .Append(_aimPose != null ? _aimPose.CarryLayerWeight.ToString("0.00") : BlacksiteDiagnosticFormat.None)
                .Append(", ikPass=").Append(_aimPose != null && _aimPose.IkPassObserved);

            BlacksiteDiagnostics.Log("Gait", line.ToString());
            line.Clear();
        }

        // target/held for one float parameter. A parameter the bound controller does not carry
        // prints its target and "none", which is itself the answer to "is this write reaching
        // anything at all".
        private void GaitAppendFloat(System.Text.StringBuilder line, string key, float target, int parameterHash)
        {
            line.Append(", ").Append(key).Append('=').Append(target.ToString("0.000")).Append('/');
            if (HasParameter(parameterHash, AnimatorControllerParameterType.Float))
                line.Append(_animator.GetFloat(parameterHash).ToString("0.000"));
            else
                line.Append(BlacksiteDiagnosticFormat.None);
        }

        private void GaitAppendBool(System.Text.StringBuilder line, string key, int parameterHash)
        {
            line.Append(", ").Append(key).Append('=');
            if (HasParameter(parameterHash, AnimatorControllerParameterType.Bool))
                line.Append(_animator.GetBool(parameterHash));
            else
                line.Append(BlacksiteDiagnosticFormat.None);
        }
    }
}
