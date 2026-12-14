using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        /// <summary>
        /// The one place the hands arbitration is decided, host-side, for the rifle and
        /// the baton alike. Two facts; either one disables the weapon:
        ///
        /// 1. <c>bodyUnavailable</c> - something other than this member's own steering owns the
        ///    body or the lifecycle forbids combat outright: nothing about an intent can shoot
        ///    from inside an elevator cabin or an entrance teleport.
        /// 2. the hand owner. Anything but <c>Weapon</c> takes the hands; <c>Traversal</c> means a
        ///    leg that needs both hands OR the replicated <c>_climbingPose</c>.
        /// </summary>
        private bool ResolveCombatDisabledServer()
        {
            BlacksiteHandOwner handOwner = CurrentHandOwner;
            bool bodyUnavailable = !_initialized
                || !AllowsCombatLifecycle
                || IsEntranceTransitionActive()
                || (_interactionCoordinator != null && _interactionCoordinator.IsCommittedTraversal)
                || _spawnState.Value.IsStunned
                || stunNormalizedTimer > 0f;
            return bodyUnavailable || handOwner != BlacksiteHandOwner.Weapon;
        }

        private void EngagePlayerTarget(PlayerControllerB target)
        {
            if (target == null || target.isPlayerDead || !target.isPlayerControlled)
                return;
            EnsureCombatController();
            _combatController.EngagePlayer(target);
        }

        private void EngageEnemyTarget(EnemyAI target)
        {
            if (target == null || target.isEnemyDead)
                return;
            EnsureCombatController();
            _combatController.EngageEnemy(target);
        }

        // The courier drone as this member's target (TryFindDroneTarget found it).
        private void EngageDroneTarget()
        {
            EnsureCombatController();
            _combatController.EngageDrone();
        }

        // Whether the courier drone strictly outranks the contact TryFindCombatTarget chose,
        // both scored by the controller's one GetTargetPriority.
        private bool DroneOutranks(PlayerControllerB playerTarget, EnemyAI enemyTarget)
        {
            EnsureCombatController();
            return _combatController.DroneOutranks(playerTarget, enemyTarget);
        }

        internal void HoldForCombatAction(float seconds) => Navigator.HoldForCombatAction(seconds);

        internal void SetCombatDestination(Vector3 destination) => Navigator.SetCombatDestination(destination);

        internal void ReleaseCombatApproach() => _navigator?.ReleaseCombatApproachProfile();

        // Refresh on burst/TooClose cap edges, without recreating a disposed navigator.
        internal void RefreshAgentMoveSpeed() => _navigator?.ApplyAgentMoveSpeed();
        internal float CombatPlanarSpeed => GetServerPlanarSpeed();

        // Combat positioning is bound to the member order the awareness gate
        // produced -- never the raw squad order -- so an unaware member fighting alone keeps his
        // objective slot while aware members cluster around the Contact formation.
        private void PublishCombatFormationSlot()
        {
            if (TryGetSquadDirector(out BlacksiteSquadDirector director)
                && director.TryGetMemberOrder(this, out BlacksiteMemberOrder order)
                && (order.SquadOrder.Kind == BlacksiteSquadOrderKind.Contact
                    || order.SquadOrder.Kind == BlacksiteSquadOrderKind.SearchLastKnown))
            {
                _combatController.SetFormationSlot(order.Destination);
                return;
            }

            _combatController.ClearFormationSlot();
        }

        // The last acquisition, for the per-frame cargo-threat test; re-run only
        // when the squad table's ChangeCount moved (-1: no table; int.MinValue: never).
        private int _acquiredChangeCount = int.MinValue;
        private PlayerControllerB _acquiredPlayer;
        private EnemyAI _acquiredEnemy;

        /// <summary>
        /// Combat target selection reads the squad table and nothing else. A candidate is
        /// a row some member's EYES wrote (<see cref="BlacksiteWorldSource.Saw"/>): a Heard or Told
        /// row never makes a member fire-eligible. It must be an eligible player or an
        /// attackable, engageable monster in this member's world (or within 6 m), inside his engage
        /// range: <see cref="MaxAggroRange"/>, and for a ship guard his rifle's
        /// <see cref="BlacksiteCombatController.MaximumShotRange"/> from where he stands - the 12 m
        /// post bounds where he walks, never what he may shoot. Priority: the rescue
        /// captor, then a confirmed drive carrier, then the nearest player unless a lethal monster is
        /// inside <see cref="BlacksiteCombatPolicy.MonsterPriorityRange"/>, and an Old Bird under
        /// open warning fire only when nothing attackable is held. At equal distance a row this
        /// member sees himself wins.
        /// </summary>
        private bool TryFindCombatTarget(out PlayerControllerB playerTarget, out EnemyAI enemyTarget)
        {
            playerTarget = null;
            enemyTarget = null;
            // The rescue is decided ahead of the table. A flea riding a squadmate's
            // head is the one contact the ray to it - through the carrier - never clears, and the
            // capture registry already names it.
            if (TryGetRescueContact(out _, out EnemyAI rescueCaptor))
                enemyTarget = rescueCaptor;
            else if (TryGetWorld(out BlacksiteWorldModel world))
            {
                Vector3 here = transform.position;
                int slot = PerceptionSlot;
                float range = IsShipGuard ? BlacksiteCombatController.MaximumShotRange : MaxAggroRange;
                PlayerControllerB bestPlayer = null;
                EnemyAI bestEnemy = null, warning = null;
                float playerDistance = range, enemyDistance = range, warningDistance = range;
                bool playerOwn = false, enemyOwn = false, warningOwn = false;
                var rows = world.Rows;
                for (int i = 0; i < rows.Count; i++)
                {
                    BlacksiteWorldRow row = rows[i];
                    if (row.Source != BlacksiteWorldSource.Saw) continue;
                    float distance = Vector3.Distance(here, row.Position);
                    if (distance > range) continue;
                    bool own = row.SeenByMember(slot);
                    if (row.Class == BlacksiteWorldClass.Player)
                    {
                        if (row.Subject is PlayerControllerB player && Nearer(distance, own, playerDistance, playerOwn)
                            && CanConsiderPlayer(player))
                        { bestPlayer = player; playerDistance = distance; playerOwn = own; }
                    }
                    else if (row.Class == BlacksiteWorldClass.Monster && row.Subject is EnemyAI enemy && CanConsiderEnemy(enemy))
                    {
                        // A class the squad's weapons cannot hurt passes the weapons gate only
                        // under this rifle's open warning fire, and is taken only when nothing
                        // attackable is held. An attackable contact must also pass
                        // the engagement gate.
                        if (BlacksiteThreatAdapterRegistry.EngagementRefusedFor(enemy))
                        {
                            if (Nearer(distance, own, warningDistance, warningOwn))
                            { warning = enemy; warningDistance = distance; warningOwn = own; }
                        }
                        else if (Nearer(distance, own, enemyDistance, enemyOwn) && ContactEngageable(enemy))
                        { bestEnemy = enemy; enemyDistance = distance; enemyOwn = own; }
                    }
                }
                if (bestEnemy == null) bestEnemy = warning;
                bool confirmedDriveCarrier = bestPlayer != null && IsConfirmedDriveCarrier(bestPlayer);
                // An Old Bird taken only for warning fire is never the close lethal monster
                // that outranks a player.
                bool closeLethalMonster = bestEnemy != null
                    && !BlacksiteThreatAdapterRegistry.EngagementRefusedFor(bestEnemy)
                    && Vector3.Distance(here, bestEnemy.transform.position) <= BlacksiteCombatPolicy.MonsterPriorityRange;
                if (confirmedDriveCarrier || bestPlayer != null && !closeLethalMonster)
                    playerTarget = bestPlayer;
                else
                    enemyTarget = bestEnemy;
            }
            _acquiredChangeCount = WorldChangeCount;
            _acquiredPlayer = playerTarget;
            _acquiredEnemy = enemyTarget;
            return playerTarget != null || enemyTarget != null;
        }

        // Nearer, or as near and seen by this member's own eyes when the best so far is not.
        private static bool Nearer(float distance, bool own, float best, bool bestOwn)
            => distance < best || (distance == best && own && !bestOwn);

        /// <summary>
        /// The Y4NGZ Upgrades courier drone as a combat target - the third kind, kept apart from
        /// <see cref="TryFindCombatTarget"/>, whose two outs the native fixtures reflect on. A rifle
        /// only: a baton cannot reach a flying body. The same rules as a monster otherwise: a row some
        /// member's EYES wrote (<see cref="BlacksiteWorldSource.Saw"/>), the same engage range,
        /// this member's world or the 6 m reach, and the drone still targetable. Host only, like the
        /// table it reads; inert (false) without Y4NGZ Upgrades.
        /// </summary>
        private bool TryFindDroneTarget(out Vector3 aimPoint)
        {
            aimPoint = Vector3.zero;
            if (UsesBaton || !TryGetWorld(out BlacksiteWorldModel world)
                || !world.TryGet(BlacksiteWorldModel.DroneKey, out BlacksiteWorldRow row)
                || row.Class != BlacksiteWorldClass.Drone || row.Source != BlacksiteWorldSource.Saw)
                return false;
            float range = IsShipGuard ? BlacksiteCombatController.MaximumShotRange : MaxAggroRange;
            if (Vector3.Distance(transform.position, row.Position) > range
                || !BlacksiteCourierDroneBridge.IsTargetable()
                || !BlacksiteCourierDroneBridge.TryGetDrone(out Vector3 position, out bool inside, out _, out _)
                || !DronePassesReachGates(position, inside))
                return false;
            return BlacksiteCourierDroneBridge.TryGetAimPoint(out aimPoint);
        }

        // The squad table's ChangeCount, or -1 for a member with no table.
        private int WorldChangeCount => TryGetWorld(out BlacksiteWorldModel world) ? world.ChangeCount : -1;

        /// <summary>
        /// A protected carrier's threat sensing and cargo-threat latch (normally its only
        /// acquisition). Re-run only on a squad-table change; the distance to the held threat
        /// is per frame. Only an engageable contact arms it, never knowledge alone.
        /// </summary>
        private void TickCargoThreatServer()
        {
            if (!IsObjectiveCarrier) return;
            float now = Time.time;
            if (WorldChangeCount != _acquiredChangeCount)
                TryFindCombatTarget(out _, out _);
            if (!HasRetainedCargoThreat(now)) return;
            ArmCargoThreatServer(now, "immediate threat; free hands before combat");
        }

        // A threat or a hit arms the latch and frees a carrier's hands for defence. A
        // witness escort keeps his hold: custody is not in his hands, and only his death or a stun
        // ends it.
        private void ArmCargoThreatServer(float now, string reason)
        {
            _cargoThreatUntil = now + BlacksiteObjectivePolicy.CargoThreatLatchSeconds;
            if (!IsEscortingWitness)
                DropCarriedDriveServer(BlacksiteReleaseCause.Threat, reason);
        }

        // The held acquisition stands until the table changes; eligibility and distance are per frame.
        private bool HasRetainedCargoThreat(float now)
        {
            Vector3 here = transform.position;
            return RetainedPlayerArmsCargo(_acquiredPlayer, here, now, now)
                || RetainedEnemyArmsCargo(_acquiredEnemy, here, now, now)
                || RetainedEnemyArmsCargo(_combatController?.CurrentEnemyTarget, here, now, now);
        }

        private static bool RetainedPlayerArmsCargo(PlayerControllerB player, Vector3 here, float retainedUntil, float now)
            => PlayerKnowledgeIneligibility(player) == null
                && BlacksiteObjectivePolicy.RetainedThreatArmsCargo(Vector3.Distance(here, player.transform.position), retainedUntil, now);

        private bool RetainedEnemyArmsCargo(EnemyAI enemy, Vector3 here, float retainedUntil, float now)
            => ContactEngageable(enemy)
                && BlacksiteObjectivePolicy.RetainedThreatArmsCargo(Vector3.Distance(here, enemy.transform.position), retainedUntil, now);

        internal bool IsPlayerKnowledgeEligible(PlayerControllerB player)
        {
            return PlayerKnowledgeIneligibility(player) == null;
        }
        internal static string PlayerKnowledgeIneligibility(PlayerControllerB player)
        {
            if (player == null) return "destroyed or disconnected";
            if (player.isPlayerDead) return "dead";
            if (!player.isPlayerControlled) return "not controlled/disconnected";
            if (!player.isActiveAndEnabled) return "inactive";
            if (MobIgnoreBridge.IsIgnored(player)) return "debug ignore enabled";
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening && !player.IsSpawned) return "network despawned";
            return null;
        }

        // The 12 m leash is no target gate: a ship guard sees and shoots past it, and only
        // his movement keeps the post (AllowsPlayerResponse, the planner, the controller's OffGuardPost).
        internal bool IsPlayerCombatEligible(PlayerControllerB player)
        {
            return IsPlayerKnowledgeEligible(player) && PlayerIsTargetable(player);
        }

        // The ship guard's POST: where he may walk to answer a player.
        internal bool AllowsPlayerResponse(Vector3 observedPosition, bool outside) => !IsShipGuard
            || (TryGetMission(out var mission) && BlacksiteDeploymentPolicy.CanGuardPursue(outside,
                Vector3.Distance(observedPosition, mission.Objectives.Ship.RendezvousPosition)));

        // "Decide now", raised by every event source on a TRANSITION of its fact:
        // marks the brain dirty and (planner causes) the planner's set. Server, live, configured only.
        internal void RequestDecision(BlacksiteDecisionCause cause)
        {
            if (!IsServerAuthority()
                || isEnemyDead
                || !_spawnState.Value.IsConfigured
                || _spawnState.Value.IsDead)
            {
                return;
            }
            Brain.Invalidate(cause);
            MarkPlannerFor(cause);
        }

        // The planner's half of a decision event, also raised by the brain for the premises
        // it observes itself: every cause but Wake, Exclusive, Order and None marks this member.
        internal void MarkPlannerFor(BlacksiteDecisionCause cause)
        {
            if (cause != BlacksiteDecisionCause.Wake && cause != BlacksiteDecisionCause.Exclusive
                && cause != BlacksiteDecisionCause.Order && cause != BlacksiteDecisionCause.None
                && TryGetMission(out BlacksiteRetrievalMissionController mission) && mission.Objectives != null)
                mission.Objectives.Planner.MarkDirty(NetworkObjectId);
        }

        // The pre-visual monster alert. BlacksiteMonsterCombatAdapterRegistry and
        // BlacksiteVanillaMonsters.Acquire acquire only with a line of effect, so a passive acquire is itself evidence
        // the monster can reach this member; waiting for the member's own exact monster visual
        // would put the alert after the first bite.
        //
        // An adapter acquire is not a sighting anybody made, so it writes a Told row of the
        // squad table, never Saw: the squad knows where the monster is and nobody becomes
        // fire-eligible on it. What it buys is a turn, a drawn baton and a decision on this frame
        // instead of the next one.
        // `distance` is the registry's measured acquire distance, kept on the signature so the hook
        // can grow a range term without the registry changing again.
        internal void NoteAdapterAcquireServer(EnemyAI enemy, float distance)
        {
            if (!IsServerAuthority()
                || enemy == null
                || enemy == this
                || enemy is BlacksiteSoldierAI
                || enemy.isEnemyDead
                || isEnemyDead
                || !_spawnState.Value.IsConfigured)
            {
                return;
            }

            Vector3 acquirePoint = enemy.transform.position;
            if (TryGetWorld(out BlacksiteWorldModel world))
                NoteWorldChange(world, enemy.NetworkObjectId, world.Told(enemy.NetworkObjectId, enemy,
                    BlacksiteWorldClass.Monster, acquirePoint, enemy.isOutside, NetworkObjectId, Time.time));
            // Same guard InterruptForStimulusServer uses: a committed traversal keeps its facing.
            // No PauseForStimulus either - this warns the member, it does not stop it.
            if (_interactionCoordinator == null || !_interactionCoordinator.IsCommittedTraversal)
                FacePoint(acquirePoint);
            // ReadyBaton's only effects are the draw itself and the contact stamp that keeps the
            // baton out for four seconds; it needs no combat target and no lifecycle flag. A rifle
            // guard is not a passive-acquire soldier, and its Ready
            // state already exists, so there is no rifle branch here.
            // Only for a contact this member's baton can stop.
            if (UsesBaton && !HandsUnavailable && BlacksiteThreatAdapterRegistry.IsAttackableBy(enemy, this))
                ReadyBaton();
            RequestDecision(BlacksiteDecisionCause.Stimulus);
        }


        // Cadence is a commitment, not a per-trigger coin flip. He picks burst or single for
        // a two-to-three second window so the fire pattern reads as a decision he is holding.
        internal bool ShouldFireBurst(float distance)
        {
            if (distance < 5.5f)
                return false;

            if (Time.time >= _burstCadenceCommittedUntil)
            {
                float chance = _tacticalRole == BlacksiteSoldierTacticalRole.Support
                    ? SupportBurstFireChance
                    : _tacticalRole == BlacksiteSoldierTacticalRole.Rifleman
                        ? BurstFireChance + 0.08f
                        : BurstFireChance;
                _burstCadenceCommitment = UnityEngine.Random.value < chance;
                _burstCadenceCommittedUntil = Time.time
                    + BlacksiteRetrievalTuning.GetBurstCadenceWindowSeconds(_animationSeed);
            }

            return _burstCadenceCommitment;
        }

        internal void SetWeaponSnapshotServer(BlacksiteWeaponSnapshot snapshot)
        {
            if (!IsServerAuthority()
                || !_initialized
                || NetworkObject == null
                || !NetworkObject.IsSpawned)
            {
                return;
            }
            _weaponState.Value = snapshot;
        }

        internal Vector3 GetCombatAimPoint(PlayerControllerB player)
        {
            return GetPlayerAimPoint(player);
        }

        // `point` is the point the rifle aims at (BlacksiteCombatController.GetCurrentAimPoint),
        // and the enemy branch samples the body starting AT it: sampling elsewhere (such as
        // transform.position + up * 1.1) goes wrong where aim and body centre are far apart. On a
        // Giant Sapsucker they are 4 m apart: legs clear, head behind a rock, visible=true,
        // every round into the rock.
        internal bool HasCombatLineOfSight(
            Vector3 point,
            PlayerControllerB playerTarget,
            EnemyAI enemyTarget)
        {
            if (playerTarget != null)
            {
                // The sample that cleared is recorded.
                bool seenPlayer = HasLineOfSight(playerTarget, out string rays);
                LastCombatSightPoint = seenPlayer ? PlayerSamplePoint(playerTarget, rays) : Vector3.zero;
                return seenPlayer;
            }
            if (enemyTarget != null)
            {
                bool seenEnemy = HasEnemyLineOfSight(point, enemyTarget, out Vector3 enemySightPoint);
                LastCombatSightPoint = seenEnemy ? enemySightPoint : Vector3.zero;
                return seenEnemy;
            }
            // The courier drone (BlacksiteCombatController.HasLiveDroneTarget): the perception
            // pass's own eye ray to the aim point it is handed, the drone's body centre.
            if (_combatController != null && _combatController.HasLiveDroneTarget)
            {
                bool seenDrone = HasDroneLineOfSight(point);
                LastCombatSightPoint = seenDrone ? point : Vector3.zero;
                return seenDrone;
            }

            Vector3 origin = CombatMuzzlePosition;
            Vector3 delta = point - origin;
            if (delta.sqrMagnitude <= 0.01f)
            {
                LastCombatSightPoint = point;
                return true;
            }
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : ~0;
            BlacksiteHitchTracer.CountPhysicsQuery();
            bool clear = !Physics.Raycast(
                origin,
                delta.normalized,
                delta.magnitude,
                mask,
                QueryTriggerInteraction.Ignore);
            LastCombatSightPoint = clear ? point : Vector3.zero;
            return clear;
        }

        // The point behind a player `rays=` answer, for sightPoint= only. No ray is cast here: the
        // three sample heights are the constants HasLineOfSight samples.
        private static Vector3 PlayerSamplePoint(PlayerControllerB player, string rays)
        {
            if (player == null)
                return Vector3.zero;
            Vector3 root = player.transform.position;
            if (rays == BlacksiteSightPolicy.RayChest)
                return root + Vector3.up * BlacksiteSightPolicy.ChestSampleHeight;
            if (rays == BlacksiteSightPolicy.RayShins)
                return root + Vector3.up * BlacksiteSightPolicy.ShinSampleHeight;
            return GetPlayerAimPoint(player);
        }

        internal bool IsConfirmedDriveCarrier(PlayerControllerB player)
        {
            if (player == null
                || !TryGetMission(out BlacksiteRetrievalMissionController mission)
                || mission.DriveState != BlacksiteHardDriveState.PlayerHeld
                || !BlacksiteHardDriveObjectiveService.TryGetDrive(mission, out BreachHardDriveItem drive))
            {
                return false;
            }
            PhysicsProp prop = drive.PhysicsProp;
            return prop != null && prop.playerHeldBy == player;
        }

        internal float GetActionMarkerDelay(string standingClip, string crouchClip, string eventName, float fallback)
        {
            if (_animator == null || _animator.runtimeAnimatorController == null) return fallback;
            string name = (_poseFlags.Value & CrouchedPoseFlag) != 0 ? crouchClip : standingClip;
            foreach (AnimationClip clip in _animator.runtimeAnimatorController.animationClips)
            {
                if (clip == null || clip.name != name) continue;
                foreach (AnimationEvent marker in clip.events)
                    if (marker.functionName == eventName) return Mathf.Max(.05f, marker.time);
            }
            return fallback;
        }

        internal float GetFireEventDelay()
        {
            if (_animator == null || _animator.runtimeAnimatorController == null) return .2f;
            bool crouched = (_poseFlags.Value & CrouchedPoseFlag) != 0;
            string name = crouched ? "CrouchRapidFire" : "StandingFire";
            foreach (AnimationClip clip in _animator.runtimeAnimatorController.animationClips)
            {
                if (clip == null || clip.name != name) continue;
                foreach (AnimationEvent marker in clip.events)
                    if (marker.functionName == "OnBlacksiteFire")
                        return Mathf.Clamp(marker.time, .09f, 1.5f);
                return Mathf.Clamp(clip.length * .32f, .09f, 1.5f);
            }
            return .2f;
        }

        internal bool HasCombatAimAlignment(Vector3 point)
            => GetCombatAimReadiness(point, out _, out _) == BlacksiteFireReadiness.Ready;

        // The retreat can slow once the pose is ready, before the body/bore align.
        internal bool IsAimPoseReady => _aimPose != null && _aimPose.IsReadyToFire;

        internal BlacksiteFireReadiness GetCombatAimReadiness(Vector3 point, out float bodyAngle, out float rifleAngle)
        {
            // Each angle is read from the frame that aims it. The body turns about its root
            // (FaceCombatPoint), so the body angle is the root's yaw error to the point. The rifle solve lays
            // the bore on the line from the grip to the point (CombatBoreOrigin), so the rifle angle is the
            // bore's error against that line, and a point that is not ahead of the grip along the bore is
            // 180. The muzzle TIP is not used: at 1.8-3 m it sits within decimetres of a
            // head-height point, so its angle would swing with the tip's lateral offset even with the
            // bore on the target.
            ResolveAttachmentAnchors();
            Vector3 flat = Vector3.ProjectOnPlane(point - transform.position, Vector3.up);
            bodyAngle = flat.sqrMagnitude > 0.001f ? Vector3.Angle(transform.forward, flat) : 180f;
            if (_weaponVisual != null && _weaponVisual.HasModel)
            {
                Vector3 bore = point - CombatBoreOrigin;
                rifleAngle = _muzzleAnchor != null && Vector3.Dot(_muzzleAnchor.forward, bore) > 0f
                    ? Vector3.Angle(_muzzleAnchor.forward, bore)
                    : 180f;
            }
            else
            {
                rifleAngle = bodyAngle; // The legacy audio/flash fallback has no visible rifle to solve.
            }
            _lastBodyAimAngle = bodyAngle;
            _lastRifleAimAngle = rifleAngle;
            if (_aimPose == null) return BlacksiteFireReadiness.PoseMissing;
            var pose = _aimPose.FireReadiness;
            if (pose != BlacksiteFireReadiness.Ready) return pose;
            // The alignment band is read at the width a MOVING body can hold, because a
            // member reaching this gate is often walking. The readiness steps raise no combat dwell,
            // so a rifleman on a committed combat step reaches this gate at
            // his walking speed (FiringWalkSpeed while a burst fires) and only the movement decision
            // holds a member with nowhere to go. The base layer keeps the locomotion clip and the
            // masked Aim layer drives the upper body, so the torso and the muzzle ride the stride;
            // holding those frames to the standing 18/10 degrees would leave the member misaligned
            // between bursts. A stationary member uses the standing band.
            bool moving = BlacksiteCombatPolicy.IsMovingShot(GetServerPlanarSpeed());
            if (!BlacksiteCombatPolicy.CanReleaseShot(true, true, false, bodyAngle, 0f, moving))
                return BlacksiteFireReadiness.BodyMisaligned;
            if (!BlacksiteCombatPolicy.CanReleaseShot(true, true, false, 0f, rifleAngle, moving))
                return BlacksiteFireReadiness.RifleMisaligned;
            return BlacksiteFireReadiness.Ready;
        }

        internal void TriggerCombatFireAnimation()
        {
            TriggerAnimationNetworked(FireParameter);
        }

        internal void TriggerCombatReloadAnimation()
        {
            TriggerAnimationNetworked(ReloadParameter);
        }



        internal void OnBlacksiteFireEvent()
        {
            if (!IsServerAuthority() || UsesBaton || HasOccupiedCargoHands || _climbingPose)
                return;
            EnsureCombatController();
            _combatController.NotifyShotAnimationEvent();
        }



        internal void OnBlacksiteMagazineRelease()
        {
            SetMagazinePresentation(visible: false);
            if (!IsServerAuthority())
                return;
            EnsureCombatController();
            _combatController.NotifyMagazineReleaseAnimationEvent();
        }

        internal void OnBlacksiteMagazineInsert()
        {
            SetMagazinePresentation(visible: true);
            if (!IsServerAuthority())
                return;
            EnsureCombatController();
            _combatController.NotifyMagazineInsertAnimationEvent();
        }

        internal void OnBlacksiteActionComplete()
        {
            if (!IsServerAuthority())
                return;
            EnsureCombatController();
            _combatController.NotifyActionCompleteAnimationEvent();
        }

        // Only the Support gunner suppresses, and the Leader inherits it when Support is
        // dead, so the squad never devolves into six soldiers hosing a remembered point.
        internal bool IsSuppressionFireRole
        {
            get
            {
                if (_tacticalRole == BlacksiteSoldierTacticalRole.Support)
                    return true;
                return _tacticalRole == BlacksiteSoldierTacticalRole.Leader
                    && TryGetSquadDirector(out BlacksiteSquadDirector director)
                    && !director.HasLivingMemberWithRole(BlacksiteSoldierTacticalRole.Support);
            }
        }
    }
}
