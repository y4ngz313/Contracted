using UnityEngine;
using Y4NGZCompany.Contracts.ShadowRaid;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        /// <summary>
        /// #1019 S5: the per-soldier description cache the threat registry keys on the contact
        /// reference. It lives HERE, on the member, and not in a static dictionary keyed on
        /// <c>EnemyAI</c>: a static map keyed on a Unity object boxes its key under Mono and holds
        /// a destroyed enemy alive until something sweeps it, while this dies with the soldier
        /// (design note G10.7).
        /// </summary>
        private BlacksiteThreatDescriptionCache _threatDescriptionCache;

        /// <summary>
        /// #1019 S5: what <see cref="ResolveThreatIntent"/> last decided, and what it last measured
        /// the contact as. The diagnostic REPORTS these; it does not describe the contact again.
        /// An earlier form had <c>TraceDecision</c> ask the table itself against a neutral squad
        /// context, which could only ever answer Engage or Ignore - so <c>intent=Rescue</c> was
        /// unreachable on the line and score.ps1's rescue pairing was dead on arrival.
        /// </summary>
        internal BlacksiteThreatIntent LastThreatIntent { get; private set; } = BlacksiteThreatIntent.Engage;
        internal string LastThreatProfile { get; private set; } = BlacksiteDiagnosticFormat.None;

        /// <summary>
        /// #1233 S6 (rule 5): the ONE engagement gate. A monster contact is something this member
        /// may FIGHT - close on, swing at, shoot at, drop its cargo for, break custody for - only
        /// when both halves hold on this frame:
        /// <list type="bullet">
        /// <item>F1's resolver names a body this member's weapon can hit NOW
        /// (<see cref="ThreatContactCollider"/>: an enabled collider on a shovel-mask layer that
        /// vanilla's own hit contract maps back to this contact). A camouflaged Dreadweaver with its
        /// colliders switched off, or a modded creature with no <c>EnemyAICollisionDetect</c> at
        /// all, has none - every swing and every round would pass through it.</item>
        /// <item>there is evidence of threat: it hurt or touched this member
        /// (<see cref="BlacksiteCombatController.IsImmediateAttacker"/>), it is hunting a squadmate
        /// (a pursuit lease or capture in <see cref="BlacksiteVanillaMonsters"/>, or a target in
        /// <see cref="BlacksiteMonsterCombatAdapterRegistry"/>), or its native attack can reach this
        /// member from where it stands (<see cref="BlacksiteVanillaMonsters.NativeAttackReaches"/>).</item>
        /// </list>
        /// Everything short of that is KNOWLEDGE: the sighting is still reported, tracked, barked and
        /// shared exactly as before, and the member goes on with its work. Round 3 of the
        /// 2026-09-27 run is the case: member 1 saw a camouflaged Dreadweaver at 6.8 m, the escort's
        /// cargo latch armed on that sighting alone and broke custody (<c>cause=escortCombat</c>,
        /// t=1158.72) in the same tick the baton said <c>NoTarget ... blocked=not hittable</c>.
        ///
        /// Unknown modded enemies are neither safe nor engaged by class: the class row answers
        /// nothing here. One that stands in reach, or that the pursuit bridge has leased onto a
        /// member, is fought if it has a body; one seen across a room is remembered.
        ///
        /// Players are not gated here: the crew is the faction the contract is fought against, and
        /// a visible player has always been a target on sight. Host state throughout - every input
        /// is written only by the authority. Evaluated in cost order and short-circuited: the body
        /// walk runs once per ask, and the reach linecast only for a body nothing cheaper admits.
        /// </summary>
        internal bool ContactEngageable(EnemyAI enemy)
        {
            if (enemy == null || enemy.isEnemyDead || !enemy.isActiveAndEnabled) return false;
            if (ThreatContactCollider(enemy) == null) return false;
            return (_combatController != null && _combatController.IsImmediateAttacker(enemy))
                || BlacksiteVanillaMonsters.Hunts(enemy)
                || BlacksiteMonsterCombatAdapterRegistry.Hunts(enemy)
                || BlacksiteVanillaMonsters.NativeAttackReaches(enemy, this);
        }

        /// <summary>
        /// #1019 S5: the ONE intent producer. #1020 S6: and the one decision core reads it.
        ///
        /// It replaces the <c>bool rescue</c> that the deleted legacy perception block produced.
        /// #1305 H (C2): the brain samples it once per decision, whatever the traversal state, and
        /// reads it as <c>inBand</c> (Engage or Rescue at a contact in band) and <c>attacker</c>.
        /// A target that died on this think, a butler that has left state 2 and a withdrawing
        /// member's contact outside its band all answer Ignore or Withdraw through the table's own
        /// rows (#1019 S5, design note F.4), so none of them enters Combat.
        /// #1233 S6: the bounded blocked-approach hold (the old arm 2, <c>HoldPosition</c>) is
        /// deleted. A contact the weapon cannot reach this think is refused by the Combat executor
        /// itself (<see cref="TryExecuteSelectedCombat"/>, an OutOfBand readiness yields the think),
        /// and a contact that fails <see cref="ContactEngageable"/> is no
        /// contact at all here: the table is never asked about a body the weapon cannot hit.
        /// </summary>
        internal BlacksiteThreatIntent ResolveThreatIntent()
        {
            // The profile is the one measured on THIS think, or none. Arms (1) and (2) return
            // before the contact is described, and a stale profile from a contact that has since
            // died would otherwise be printed beside intent=Rescue.
            LastThreatProfile = BlacksiteDiagnosticFormat.None;

            // (1) #1011 A3: this member is the committed rescuer of a held squadmate (#874 Plan F).
            // #1305 H (C2): no hazard outranks it any more - a live disc constrains the rescuer's
            // route, it does not take the decision.
            if (TryGetRescueContact(out _, out _))
                return Record(BlacksiteThreatIntent.Rescue);

            // (2) #874 Plan F: one committed rescuer per held squadmate. A baton member whose
            // contact is the captor of a squadmate ANOTHER member is committed to rescuing leaves
            // that captor to the rescuer: Ignore, so it covers or goes back to its work.
            // The contact is the one the controller holds or, with none, the one
            // TryConvergeOnOrderedContact would walk to - an order on it or a fresh hit from it -
            // which arm (4) would otherwise answer as Engage. A capture with no rescuer yet is left
            // to the table, so a member outside RescueRadius still closes on it and becomes
            // eligible. The election has just run in arm (1). Riflemen are untouched: the
            // controller already holds their fire on this captor.
            EnemyAI contact = _combatController?.CurrentEnemyTarget;
            if (UsesBaton)
            {
                EnemyAI engaged = contact != null ? contact
                    : HasMonsterAlertOrder || HasRecentDamage ? CombatEnemyTarget : null;
                if (engaged != null && BlacksiteVanillaMonsters.RescuedByAnother(engaged, this))
                    return Record(BlacksiteThreatIntent.Ignore);
            }

            // (3) The table, over the contact the combat controller has actually acquired - and
            // only while that contact still passes the gate. The contact is described with its
            // MEASURED body - the collider the melee path has already resolved through
            // BatonContactBody's own one-slot cache, on this member's own floor - so the profile
            // the diagnostic prints is the measured one and MeasureBody has a production caller.
            // The measurement is cached with the class, keyed on the contact reference plus the
            // three class-changing facts, so it costs one collider read and one ground ray per
            // contact rather than per think.
            if (contact != null
                && ContactEngageable(contact)
                && BlacksiteThreatAdapterRegistry.Cached(ref _threatDescriptionCache, contact, this,
                    ThreatContactCollider(contact), transform.position.y,
                    out var threatClass, out var state))
            {
                // Arm (1) answered every rescue, so no captured-ally row is offered here.
                var context = new BlacksiteSquadContext(
                    allyCaptured: false,
                    contactIsCaptor: false,
                    // Vision for the reaction rows is the monster reaction's, never this path's:
                    // rows 4 and 5 belong to TickMonsterReaction and are unreachable from here (a class
                    // the weapon cannot stop is answered by the reaction's own sighting, not this path's).
                    isObserverOfContact: false,
                    contactInReactionRange: false,
                    withdrawing: _transportLost || IsRaidWithdrawing || Time.time < _raidRegroupUntil,
                    // #874 N8: a rifle's open warning fire at an Old Bird is what lets that one
                    // contact be engaged; spent, it is Ignore and the member goes back to work.
                    warningFireOpen: BlacksiteThreatAdapterRegistry.WarningFireOpen(contact, this));
                LastThreatProfile = threatClass.Profile.ToString();
                return Record(BlacksiteThreatResponsePolicy.Decide(
                    in threatClass, state,
                    UsesBaton ? BlacksiteEngagementRole.Melee : BlacksiteEngagementRole.Rifle,
                    ThreatProximity(), in context).Intent);
            }

            // (4) No engageable contact acquired: the PROBE answer, which is what `rescue = false`
            // has always produced. It is not an engagement - it is what lets the Combat executor
            // run its acquisition on this think, and that acquisition admits only a contact that
            // passes the gate; with none it refuses the think and the duty board takes it. Nothing
            // was described, so the profile is named as absent.
            LastThreatProfile = BlacksiteDiagnosticFormat.None;
            return Record(BlacksiteThreatIntent.Engage);
        }

        private BlacksiteThreatIntent Record(BlacksiteThreatIntent intent)
        {
            LastThreatIntent = intent;
            return intent;
        }

        internal void NotifyAttackedByEnemy(EnemyAI enemy)
        {
            if (!IsServerAuthority()
                || enemy == null
                || enemy == this
                || enemy is BlacksiteSoldierAI
                || enemy.isEnemyDead
                || isEnemyDead)
                return;

            // Latch source 2. A sapsucker that has hit one of ours is a threat to
            // fight, not a hazard to walk around, and this runs for every monster hit already. It
            // is deliberately the FIRST thing after the guards: a member that is being killed must
            // never be route-refused away from the bird that is killing it.
            BlacksiteKiwiThreatState.NotifyAttacked(enemy);

            // The hit is first-hand: the attacker's row is Heard where it stands, sight or
            // not; the perception pass's eyes make it Saw.
            NoteHeardServer(enemy.NetworkObjectId, enemy, BlacksiteWorldClass.Monster, enemy.transform.position, enemy.isOutside);

            // A class the squad's weapons cannot hurt is a THREAT, not a target. The hit
            // is still known - its row is written above and the brain re-decides - but it does not
            // become the rifle's immediate attacker, because that would hand it to the converge
            // order, the draw and the withdrawal's "still fighting" gate (TryGetLiveMonsterContact)
            // as a fight to finish.
            // It also CLOSES the squad's warning fire at it - every rifle of
            // this squad evades it as the batons do - with this member's reaction recomputed at
            // once, so the member that was hit starts walking away on its next frame.
            if (BlacksiteThreatAdapterRegistry.EngagementRefusedFor(enemy))
            {
                BlacksiteThreatAdapterRegistry.NoteRefusedContactAttack(enemy, this);
                ObserveMonsterReactionServer();
                RequestDecision(BlacksiteDecisionCause.Stimulus);
                return;
            }

            RequestDecision(BlacksiteDecisionCause.Stimulus);
            EnsureCombatController();
            _combatController.NotifyImmediateAttacker(enemy);
        }

        // How close a known threat is, and the only perception input the behaviour
        // selector gets. Deliberately NOT TryFindCombatTarget, which stamps the carrier's
        // acquisition latch. Read from the squad table - the nearest player row and the
        // row of the monster contact this member holds, each only while some member's eyes have it
        // now (row.InSight): a point a contact left seconds ago is not a threat at hand.
        // That monster counts only while the contact (live or ordered) passes
        // ContactEngageable. A sighting of a body the weapon cannot hit, or of a creature that
        // shows no threat, is knowledge: it scores nothing here.
        internal BlacksiteThreatProximity ThreatProximity()
        {
            if (!TryGetWorld(out BlacksiteWorldModel world))
                return BlacksiteThreatProximity.None;
            Vector3 here = transform.position;
            float nearest = float.MaxValue;
            var rows = world.Rows;
            for (int i = 0; i < rows.Count; i++)
            {
                BlacksiteWorldRow row = rows[i];
                if (row.Class == BlacksiteWorldClass.Player && row.InSight)
                    nearest = Mathf.Min(nearest, Vector3.Distance(here, row.Position));
            }
            EnemyAI contact = CombatEnemyTarget;
            if (contact != null && world.TryGet(contact.NetworkObjectId, out BlacksiteWorldRow held)
                && held.InSight && ContactEngageable(contact))
                nearest = Mathf.Min(nearest, Vector3.Distance(here, held.Position));
            // The courier drone, for a rifle (a baton cannot reach a flying body), while some
            // member's eyes have it and it can still be hit - the enemy contact's own levels.
            if (!UsesBaton && world.TryGet(BlacksiteWorldModel.DroneKey, out BlacksiteWorldRow drone)
                && drone.Class == BlacksiteWorldClass.Drone && drone.InSight && BlacksiteCourierDroneBridge.IsTargetable())
                nearest = Mathf.Min(nearest, Vector3.Distance(here, drone.Position));
            // A protected carrier fighting a contact keeps it at melee reach out to
            // CarrierHoldReach, so a contact standing on the gate neither flips him between Combat and
            // his job nor flickers the Frame band event; the state is his own selection.
            if (nearest <= BlacksiteCombatPolicy.BatonAttackRange
                || (nearest <= BlacksiteCombatPolicy.CarrierHoldReach
                    && _behaviourSelector.Current == BlacksiteBehaviour.Combat && IsObjectiveCarrier))
                return BlacksiteThreatProximity.MeleeReach;
            return nearest <= BlacksiteCombatPolicy.ThreatRadius
                ? BlacksiteThreatProximity.ThreatRadius
                : BlacksiteThreatProximity.None;
        }

        internal bool YieldedMonsterOrder(EnemyAI enemy) => ReferenceEquals(enemy, _yieldedMonsterOrder);
        internal bool HasRecentDamage => Time.time - _lastDamageTakenAt < BlacksiteCombatPolicy.DamageCombatLockSeconds;
        // Is this member already under an order about THIS contact? A refresh of a
        // held order is free and must not be throttled; only reconsidering one is.
        internal bool HasMonsterAlertOrderFor(EnemyAI enemy)
            => enemy != null && HasMonsterAlertOrder && ReferenceEquals(enemy, _monsterOrderEnemy);
        internal bool HasMonsterAlertOrder => _monsterOrderEnemy != null
            && !_monsterOrderEnemy.isEnemyDead
            && _monsterOrderEnemy.isActiveAndEnabled
            && Time.time <= _monsterOrderUntil;
        // The contact this member is actually fighting, live target first and its squad
        // order second. The baton sweep prefers it when several candidates share one swept
        // capsule.
        private EnemyAI CombatEnemyTarget
        {
            get
            {
                var live = _combatController?.CurrentEnemyTarget;
                if (live != null && !live.isEnemyDead) return live;
                return HasMonsterAlertOrder ? _monsterOrderEnemy : null;
            }
        }

        /// <summary>
        /// A monster alert inside <see cref="BlacksiteCombatPolicy.ThreatRadius"/> is an
        /// ORDER. The squad director raises it on every living member inside
        /// <see cref="BlacksiteCombatPolicy.MonsterAlertOrderRadius"/> of the contact; this is what
        /// a member does with it. The contact is already a row of the squad table - a
        /// member's eyes raised the order - so the order adds the identity the behaviour selector's
        /// threat input and the baton's draw-on-alert read, and asks for an immediate decision.
        ///
        /// It deliberately does NOT force a behaviour. The brain's rule still owns the outcome,
        /// which is how the carrier rule survives: a protected carrier's ObjectiveJob precedes
        /// Combat under a ThreatRadius contact, so an ordered carrier keeps walking the cargo out
        /// and only fights when the contact reaches melee reach.
        /// </summary>
        internal void ReceiveMonsterAlertOrder(EnemyAI enemy)
        {
            if (!IsServerAuthority() || isEnemyDead || enemy == null || enemy.isEnemyDead) return;
            if (enemy is BlacksiteSoldierAI || !AllowsCombatLifecycle) return;
            // An order is an instruction to CLOSE, so it is refused for a contact
            // THIS member's weapon cannot stop (a baton member is never ordered onto a keeper). The
            // knowledge half is not lost: the contact's row stays in the squad table.
            if (!BlacksiteThreatAdapterRegistry.IsAttackableBy(enemy, this)) return;
            if (ReferenceEquals(enemy, _yieldedMonsterOrder)) return;
            // An order ARBITRATES rather than overwriting. Two reporters
            // fighting two monsters would otherwise make a third raider walk X, Y, X on consecutive thinks,
            // because the last writer would win every time. A held order keeps the member unless the new
            // contact is meaningfully closer, or the held one is dead, gone or has lapsed - the same
            // shape as the target commitment combat selection uses, measured against the
            // member's own body because that is what it is being ordered to walk to.
            if (!ReferenceEquals(enemy, _monsterOrderEnemy) && HasMonsterAlertOrder
                && !BlacksiteCombatPolicy.MonsterAlertOrderReplaces(
                    Vector3.Distance(transform.position, _monsterOrderEnemy.transform.position),
                    Vector3.Distance(transform.position, enemy.transform.position)))
            {
                // The held order is refreshed by a report about the SAME contact only; a refused
                // rival must not extend it.
                return;
            }
            bool fresh = !HasMonsterAlertOrder;
            _monsterOrderEnemy = enemy;
            _monsterOrderUntil = Time.time + BlacksiteCombatPolicy.MonsterAlertOrderSeconds;
            EnsureCombatController();
            if (fresh) RequestDecision(BlacksiteDecisionCause.Stimulus);
        }

        // The order's one approach ended without sight; the member goes back to its job.
        private void YieldMonsterAlertOrder(BlacksiteFireReadiness readiness, bool arrived)
        {
            _yieldedMonsterOrder = _monsterOrderEnemy; _monsterOrderEnemy = null; _monsterOrderUntil = 0f;
            ReleaseBatonApproach();
            if (BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log("Alert", $"monster order yielded member={MemberIndex}, "
                    + $"target={BlacksiteDiagnosticFormat.Target(_yieldedMonsterOrder)}, readiness={readiness}, arrived={arrived}.");
        }

        // The live monster this member is fighting or has been ordered onto, and how far
        // away it is. One accessor, so the withdrawal gate and the converge order ask one question.
        internal bool TryGetLiveMonsterContact(out EnemyAI enemy, out float distance)
        {
            enemy = CombatEnemyTarget;
            if (enemy == null || enemy.isEnemyDead || !enemy.isActiveAndEnabled)
            { enemy = null; distance = float.PositiveInfinity; return false; }
            distance = Vector3.Distance(transform.position, enemy.transform.position);
            return true;
        }

        /// <summary>
        /// The monster holding a squadmate within
        /// <see cref="BlacksiteCombatPolicy.RescueRadius"/>, for a member carrying the tool that
        /// ends a capture. One connected baton hit stuns the captor and
        /// <c>BlacksiteVanillaMonsterPatches</c> ends the capture on the hurt reaction, so the
        /// baton is a full rescue and the rifle - which is why this is baton-only - is not.
        /// True only for the ONE member elected as that capture's committed rescuer
        /// (<see cref="BlacksiteVanillaMonsters.TryGetRescueAssignment"/>), so the Rescue intent,
        /// the captor acquisition and the rescue target priority all name the same member.
        /// </summary>
        internal bool TryGetRescueContact(out BlacksiteSoldierAI victim, out EnemyAI captor)
        {
            victim = null; captor = null;
            return UsesBaton && BlacksiteVanillaMonsters.TryGetRescueAssignment(
                this, BlacksiteCombatPolicy.RescueRadius, out victim, out captor);
        }

        // The rescuer election's question about a candidate. The weapons gate stays
        // private under its own name (fixtures reflect on it); this is its one outside door.
        // And the engagement gate - a captor with no body this member's baton
        // can hit is no rescue for this member. A capture is evidence by itself (Hunts), so the
        // second half is never what refuses a rescuer here.
        internal bool CanConsiderRescueCaptor(EnemyAI captor) => CanConsiderEnemy(captor) && ContactEngageable(captor);

        // Whether this enemy is holding a squadmate of this member's - the question the
        // rifle asks before it fires, and the one the baton close-in asks for its ring. It is
        // NOT gated on the baton: a rifleman never fires at a monster attached to a squadmate
        // whatever he is carrying.
        internal bool IsAllyAttachedContact(EnemyAI enemy)
        {
            if (enemy == null) return false;
            BlacksiteSoldierAI victim = BlacksiteVanillaMonsters.CaptureVictim(enemy);
            return victim != null && !ReferenceEquals(victim, this);
        }

        // Whether this enemy is THE rescue contact this baton member has chosen, which is
        // the narrower question the target priority asks.
        internal bool IsRescueTarget(EnemyAI enemy)
            => enemy != null && TryGetRescueContact(out _, out EnemyAI captor) && ReferenceEquals(captor, enemy);

        public ThreatType type => BlacksiteMonsterCapabilities.SoldierThreatType;

        public int GetThreatLevel(Vector3 seenByPosition)
        {
            // GetInterestLevel and GetVisibility answer 0 for a corpse, and so does this, so no
            // native consumer that ranks by threat level alone keeps scoring the body.
            if (isEnemyDead || ReplicatedDead) return 0;
            float distance = Vector3.Distance(seenByPosition, transform.position);
            int weaponThreat = _weaponState.Value.State == BlacksiteWeaponState.FiringBurst ? 3 : 2;
            return Mathf.Clamp(weaponThreat + (distance < 6f ? 1 : 0), 1, 4);
        }

        public int GetInterestLevel()
        {
            return isEnemyDead || ReplicatedDead ? 0 : 2;
        }

        public Transform GetThreatLookTransform()
        {
            ResolveAttachmentAnchors();
            return _headAnchor != null ? _headAnchor : transform;
        }

        public Transform GetThreatTransform()
        {
            return transform;
        }

        public Vector3 GetThreatVelocity()
        {
            return _agent != null && _agent.enabled && _agent.isOnNavMesh
                ? _agent.velocity
                : Vector3.zero;
        }

        public float GetVisibility()
        {
            return isEnemyDead || ReplicatedDead || !gameObject.activeInHierarchy ? 0f : 1f;
        }

        public int SendSpecialBehaviour(int id)
        {
            if (IsServerAuthority() && id > 0)
            {
                ReactToStimulusServer(
                    BlacksiteSoldierReactionKind.LoudNoise,
                    transform.position - transform.forward * 2f,
                    ulong.MaxValue,
                    broadcastToSquad: false);
            }
            return 0;
        }

        public GrabbableObject GetHeldObject()
        {
            return BlacksiteHardDriveObjectiveService.TryGetDriveForCarrier(this, out BreachHardDriveItem drive)
                ? drive.PhysicsProp
                : null;
        }

        public bool IsThreatDead()
        {
            return isEnemyDead || ReplicatedDead;
        }
    }
}
