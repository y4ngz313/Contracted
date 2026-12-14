using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using System;
using System.Reflection;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        /// <summary>
        /// #1293 R1: this member's bit in the squad table's per-row sight and announce masks, 0..31.
        /// The squad director assigns a stable slot when the member registers and frees it with him;
        /// -1 is none. Host only.
        /// </summary>
        internal int PerceptionSlot { get; set; } = -1;

        // #1293 R1: the director that assigned PerceptionSlot - the squad whose table the slot
        // indexes. A member who has lost his transport keeps it: he reads that table through it,
        // and once the ship has taken the mission away he drives its pass (Survivor.cs).
        private BlacksiteSquadDirector _perceptionDirector;

        // The director's one write of both: its slot on register, (null, -1) on unregister and reset.
        internal void JoinPerception(BlacksiteSquadDirector director, int slot)
        {
            _perceptionDirector = director;
            PerceptionSlot = slot;
        }

        /// <summary>
        /// #1293 R1: the squad table. Host only: a client has no director and so no table. A
        /// stranded member - his transport lost, his mission resolved or gone with the ship - still
        /// sees, selects and fires through the table of the squad that registered him.
        /// </summary>
        internal bool TryGetWorld(out BlacksiteWorldModel world)
        {
            world = null;
            if (!IsServerAuthority()) return false;
            if (TryGetSquadDirector(out BlacksiteSquadDirector director)) world = director.World;
            else if (_transportLost && _perceptionDirector != null) world = _perceptionDirector.World;
            return world != null;
        }

        /// <summary>
        /// #1293 R1: the squad table holds a threat. What one member knows the squad knows; roles
        /// differ only in what they do with it.
        /// </summary>
        internal bool IsAware => TryGetWorld(out BlacksiteWorldModel world) && world.HasThreat;

        /// <summary>
        /// #1840: the courier drone's attack mark is on a living member of this squad, as the squad's
        /// last perception pass read it (BlacksiteSquadDirector.DroneAttackedSquad), through the same
        /// director <see cref="TryGetWorld"/> reads the table through. Host only.
        /// </summary>
        internal bool DroneAttackedSquad
        {
            get
            {
                if (!IsServerAuthority()) return false;
                if (TryGetSquadDirector(out BlacksiteSquadDirector director)) return director.DroneAttackedSquad;
                return _transportLost && _perceptionDirector != null && _perceptionDirector.DroneAttackedSquad;
            }
        }

        /// <summary>
        /// #1293 R1: this member's ONE look at the world per squad perception pass. The director
        /// calls it on every living member every <see cref="BlacksiteSightPolicy.VisualTickSeconds"/>.
        /// Every candidate - the players and the spawned enemies (the witness's Live row among them)
        /// - is tested once, and the answer is that
        /// candidate's row: Saw sets this member's sight bit, a player heard and not seen is Heard,
        /// and a row whose bit this pass did not refresh goes through Unseen, which keeps it
        /// for <see cref="BlacksiteSightPolicy.VisualGraceSeconds"/>. Nothing is remembered here: the
        /// table is the memory. No allocation outside diagnostics. #1293 R3: the pass ends with the
        /// member's combat acquisition, whose answer changing is its World event.
        /// </summary>
        internal void PerceiveServer(BlacksiteWorldModel world, float now)
        {
            int slot = PerceptionSlot;
            if (world == null || slot < 0) return;
            // A member that cannot look - not deployed, boarded, captured, consumed - sees nothing,
            // and its bits lapse through the same grace as any lost sighting.
            bool looking = _initialized && _spawnState.Value.IsConfigured && !HasBoardedShip && AllowsCombatLifecycle;
            if (looking)
            {
                // #314: the wide cone while the squad table holds a threat or this member is fighting.
                float threshold = world.HasThreat || (_combatController != null && _combatController.HasCombatIntent)
                    ? AlertedVisionDotThreshold : VisionDotThreshold;
                PerceivePlayers(world, slot, threshold, now);
                PerceiveEnemies(world, slot, threshold, now);
                PerceiveDrone(world, slot, threshold, now);
            }
            ReleaseUnseen(world, slot, now);
            if (!looking) return;
            NoteDroneAttackServer(world, now);
            ObserveHazardRowsServer(world, now);
            NoteCombatTargetServer();
        }

        // #1293 R3: whether this member's combat acquisition answered a target at the last pass; it
        // can change with no table change (a lease, reach, a capture), and either edge is World.
        private bool _passCombatTarget;

        private void NoteCombatTargetServer()
        {
            // #1840: the courier drone is the third kind of target, found apart from
            // TryFindCombatTarget; a member whose only target is the drone flips this edge as well.
            bool target = TryFindCombatTarget(out _, out _) || TryFindDroneTarget(out _);
            if (target == _passCombatTarget) return;
            _passCombatTarget = target;
            RequestDecision(BlacksiteDecisionCause.World);
        }

        // The eligibility and world gate (CanConsiderPlayer: the 12 m post is no part of it),
        // MaxAggroRange, then sight; a player not in sight may be heard.
        private void PerceivePlayers(BlacksiteWorldModel world, int slot, float threshold, float now)
        {
            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            if (players == null) return;
            Vector3 here = transform.position;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (!CanConsiderPlayer(player)) continue;
                float distance = Vector3.Distance(here, player.transform.position);
                if (distance > MaxAggroRange) continue;
                ulong key = player.NetworkObjectId;
                bool tracked = world.TryGet(key, out BlacksiteWorldRow row) && row.SeenByMember(slot);
                bool seen = EvaluatePlayerSight(player, distance, tracked, threshold, out float dot, out string rays);
                // #874 S10.2 P3: the consumer grace is the table's now; it is reported, not decided, here.
                bool grace = !seen && tracked && BlacksiteSightPolicy.HeldByGrace(false, row.MemberSawAt(slot), now);
                string target = null;
                if (BlacksiteDiagnostics.Enabled)
                {
                    target = BlacksiteDiagnosticFormat.Target(player);
                    if (float.IsNaN(dot)) dot = MeasureViewDot(GetPlayerAimPoint(player));
                    BlacksitePerceptionDiagnostics.NoteSighting(MemberIndex, NetworkObjectId, target, seen, distance, dot,
                        BlacksitePerceptionDiagnostics.SourceVisual, rays, grace);
                }
                if (seen)
                {
                    BlacksiteWorldChange change = world.Saw(key, player, BlacksiteWorldClass.Player,
                        player.transform.position, !player.isInsideFactory, NetworkObjectId, slot, now);
                    NoteWorldChange(world, key, change);
                    NoteOwnSight(key, tracked, change);
                    if (target != null)
                        BlacksitePerceptionDiagnostics.NoteContact(MemberIndex, NetworkObjectId, target,
                            BlacksitePerceptionDiagnostics.SourceVisual, distance, exact: true);
                }
                else if (!grace && now - _lastStimulusTime >= 0.8f && CanHearPlayer(player, distance))
                {
                    // #1293 R1: hearing rides the noise reaction's own clock. The row is written only
                    // when the reaction is taken, so an audible player is not tracked through walls
                    // at the pass rate.
                    float heardBefore = _lastStimulusTime;
                    ReactToStimulusServer(BlacksiteSoldierReactionKind.Noise, player.transform.position,
                        ulong.MaxValue, broadcastToSquad: true);
                    if (_lastStimulusTime != heardBefore)
                        NoteWorldChange(world, key, world.Heard(key, player, BlacksiteWorldClass.Player,
                            player.transform.position, !player.isInsideFactory, NetworkObjectId, now));
                }
            }
        }

        // The SIGHT gate (CanSightEnemy: the escort objective is seen though no weapon may touch
        // him), EnemyVisionRange, the view cone and the single root ray. A Live row keeps the class
        // its publisher gave it (the witness, a hazard); every other sighting is a Monster.
        private void PerceiveEnemies(BlacksiteWorldModel world, int slot, float threshold, float now)
        {
            List<EnemyAI> enemies = RoundManager.Instance != null ? RoundManager.Instance.SpawnedEnemies : null;
            if (enemies == null) return;
            Vector3 here = transform.position;
            Vector3 eye = GetEyePosition();
            for (int i = 0; i < enemies.Count; i++)
            {
                EnemyAI enemy = enemies[i];
                if (!CanSightEnemy(enemy)) continue;
                float distance = Vector3.Distance(here, enemy.transform.position);
                if (distance > EnemyVisionRange) continue;
                ulong key = enemy.NetworkObjectId;
                bool known = world.TryGet(key, out BlacksiteWorldRow row);
                BlacksiteWorldClass cls = known && row.Source == BlacksiteWorldSource.Live ? row.Class : BlacksiteWorldClass.Monster;
                // The escort objective is the manifest's Witness row; with none published (aboard,
                // delivered) he is nobody's contact.
                if (cls == BlacksiteWorldClass.Monster && BlacksiteThreatAdapterRegistry.IsEscortObjective(enemy)) continue;
                Vector3 direction = enemy.transform.position + Vector3.up - eye;
                if (direction.sqrMagnitude <= .01f) continue;
                float dot = Vector3.Dot(transform.forward, direction.normalized);
                bool seen = dot >= threshold && HasLineOfSight(enemy);
                string target = BlacksiteDiagnostics.Enabled ? BlacksiteDiagnosticFormat.Target(enemy) : null;
                if (target != null)
                    BlacksitePerceptionDiagnostics.NoteSighting(MemberIndex, NetworkObjectId, target, seen, distance, dot,
                        BlacksitePerceptionDiagnostics.SourceVisual);
                if (!seen) continue;
                bool hadSight = known && row.SeenByMember(slot);
                BlacksiteWorldChange change = world.Saw(key, enemy, cls, enemy.transform.position, enemy.isOutside,
                    NetworkObjectId, slot, now);
                NoteWorldChange(world, key, change);
                NoteOwnSight(key, hadSight, change);
                // #990: ONE call-out per witness contact, by the first member to see him; the manifest
                // re-arms it only by forgetting the row.
                if (cls == BlacksiteWorldClass.Witness && row.AnnouncedMask == 0)
                {
                    row.Announce(slot);
                    AnnounceWitnessSighted();
                }
                else if (cls == BlacksiteWorldClass.Monster && target != null)
                    BlacksitePerceptionDiagnostics.NoteContact(MemberIndex, NetworkObjectId, target,
                        BlacksitePerceptionDiagnostics.SourceVisual, distance, exact: true);
            }
        }

        // #1840: the Y4NGZ Upgrades courier drone (BlacksiteCourierDroneBridge, inert without that
        // pack). One per lobby, and the host's own copy of it is what a host soldier sees. The gates are
        // the monster sight's: this member's world or the 6 m reach (DronePassesReachGates), the
        // engage range, the view cone and one eye ray to the body centre on the world mask - the
        // hitbox is a MapRadar trigger, outside the mask and ignored as a trigger, so it never blocks
        // its own sighting. The row has no subject (BlacksiteWorldClass.Drone, DroneKey). Riflemen
        // only: Drone is a threat class, so a baton member who wrote the row would lose his squad alert
        // (TryGetAlert is false while any threat row is seen) for a drone he can never fight.
        private void PerceiveDrone(BlacksiteWorldModel world, int slot, float threshold, float now)
        {
            if (UsesBaton) return;
            if (!BlacksiteCourierDroneBridge.TryGetDrone(out Vector3 position, out bool inside, out _, out _)
                || !BlacksiteCourierDroneBridge.IsTargetable()
                || !DronePassesReachGates(position, inside))
                return;
            float distance = Vector3.Distance(transform.position, position);
            if (distance > MaxAggroRange || !BlacksiteCourierDroneBridge.TryGetAimPoint(out Vector3 aim))
                return;
            Vector3 direction = aim - GetEyePosition();
            if (direction.sqrMagnitude <= .01f) return;
            float dot = Vector3.Dot(transform.forward, direction.normalized);
            bool seen = dot >= threshold && HasDroneLineOfSight(aim);
            if (BlacksiteDiagnostics.Enabled)
                BlacksitePerceptionDiagnostics.NoteSighting(MemberIndex, NetworkObjectId, BlacksiteDiagnosticFormat.DroneTarget,
                    seen, distance, dot, BlacksitePerceptionDiagnostics.SourceVisual);
            if (!seen) return;
            ulong key = BlacksiteWorldModel.DroneKey;
            bool hadSight = world.TryGet(key, out BlacksiteWorldRow row) && row.SeenByMember(slot);
            BlacksiteWorldChange change = world.Saw(key, null, BlacksiteWorldClass.Drone, position, !inside,
                NetworkObjectId, slot, now);
            NoteWorldChange(world, key, change);
            NoteOwnSight(key, hadSight, change);
        }

        // #1840: whether the courier drone's attack mark was on this member at his last look.
        private bool _droneAttackMarked;

        // #1840: the courier drone shot or burned this member - its own attack mark on him rose (once
        // per mark, which the pack renews for as long as it keeps attacking). Like a monster's hit
        // (NotifyAttackedByEnemy) the attack is first-hand: the drone's row is Heard where it is,
        // sight or not, and it becomes this member's immediate attacker.
        private void NoteDroneAttackServer(BlacksiteWorldModel world, float now)
        {
            bool marked = BlacksiteCourierDroneBridge.HasRecentlyAttacked(this);
            bool rose = marked && !_droneAttackMarked;
            _droneAttackMarked = marked;
            if (!rose || !BlacksiteCourierDroneBridge.IsTargetable()
                || !BlacksiteCourierDroneBridge.TryGetDrone(out Vector3 position, out bool inside, out _, out _))
                return;
            ulong key = BlacksiteWorldModel.DroneKey;
            NoteWorldChange(world, key, world.Heard(key, null, BlacksiteWorldClass.Drone, position, !inside, NetworkObjectId, now));
            RequestDecision(BlacksiteDecisionCause.Stimulus);
            EnsureCombatController();
            _combatController.NotifyImmediateDroneAttacker();
        }

        // Every row this member's eyes held that this pass did not refresh. Unseen keeps the bit for
        // BlacksiteSightPolicy.VisualGraceSeconds, so one blocked ray is not a lost contact.
        private void ReleaseUnseen(BlacksiteWorldModel world, int slot, float now)
        {
            var rows = world.Rows;
            for (int i = 0; i < rows.Count; i++)
            {
                BlacksiteWorldRow row = rows[i];
                if (row.SeenByMember(slot) && row.MemberSawAt(slot) < now)
                    world.Unseen(row.Key, slot, now);
            }
        }

        // A first-hand sense that is not sight - a hit - writes the contact's row as Heard where it
        // stands: it never makes anybody fire-eligible, and the pass's eyes make it Saw.
        private void NoteHeardServer(ulong key, object subject, BlacksiteWorldClass cls, Vector3 position, bool outside)
        {
            if (TryGetWorld(out BlacksiteWorldModel world))
                NoteWorldChange(world, key, world.Heard(key, subject, cls, position, outside, NetworkObjectId, Time.time));
        }

        // What THIS member does with a transition its own senses or a report wrote: the [UAT][World]
        // line for a contact (player, monster, witness; hazard rows churn with no
        // reader of the line) and, for a sighting of a player or a monster, the squad's contact
        // bark (the director keeps its per-class cooldown). The squad-wide re-decision is the
        // director's, on BlacksiteWorldModel.ChangeCount.
        private void NoteWorldChange(BlacksiteWorldModel world, ulong key, BlacksiteWorldChange change)
        {
            if ((change != BlacksiteWorldChange.New && change != BlacksiteWorldChange.Reacquired)
                || !world.TryGet(key, out BlacksiteWorldRow row))
                return;
            bool contact = row.Class == BlacksiteWorldClass.Player || row.Class == BlacksiteWorldClass.Monster;
            // #1840: a drone row is logged as a contact is; it has no contact bark of its own.
            if (BlacksiteDiagnostics.Enabled && (contact || row.Class == BlacksiteWorldClass.Witness
                    || row.Class == BlacksiteWorldClass.Drone))
                BlacksiteDiagnostics.Log("World",
                    $"{(change == BlacksiteWorldChange.New ? "new" : "reacquired")} entity={key} class={row.Class} source={row.Source} by={MemberIndex}");
            if (contact && row.Source == BlacksiteWorldSource.Saw && TryGetSquadDirector(out BlacksiteSquadDirector director))
                director.AnnounceContactServer(this, row);
        }

        // #1293 R3: own eyes retaking the engaged contact a squadmate still held is only Refreshed
        // (no fan-out), so it is this member's own World event.
        private void NoteOwnSight(ulong key, bool hadSight, BlacksiteWorldChange change)
        {
            if (!hadSight && change == BlacksiteWorldChange.Refreshed
                && _combatController != null && _combatController.IsEngagedRow(key))
                RequestDecision(BlacksiteDecisionCause.World);
        }

        private bool CanConsiderPlayer(PlayerControllerB player)
        {
            if (!IsPlayerCombatEligible(player))
                return false;
            // The world term is BlacksiteWorld's; the 6 m horizontal close-acquire
            // tolerance is this perception gate's own term.
            return BlacksiteWorld.Same(player, this)
                || HorizontalDistance(player.transform.position, transform.position) <= 6f;
        }

        // NaN means "this branch never needed the view dot"; the diagnostic wrapper measures it.
        // `rays` is the first body sample that cleared, or `none`. `tracked` is this
        // member's own sight bit on the player's row and `threshold` is the pass's view cone.
        private bool EvaluatePlayerSight(PlayerControllerB player, float distance, bool tracked, float threshold,
            out float dot, out string rays)
        {
            dot = float.NaN;
            rays = BlacksiteSightPolicy.RayNone;
            // Release hysteresis. A contact is still ACQUIRED at VisionRange; the
            // extra metre is only spent on a player this member already has in sight, so nothing
            // is acquired further out.
            if (!BlacksiteSightPolicy.InRange(distance, tracked))
                return false;

            if (!HasLineOfSight(player, out rays))
                return false;
            if (distance <= ProximitySenseRange)
                return true;

            Vector3 toPlayer = GetPlayerAimPoint(player) - GetEyePosition();
            dot = Vector3.Dot(transform.forward, toPlayer.normalized);
            return dot >= threshold;
        }

        private float MeasureViewDot(Vector3 point)
        {
            Vector3 toPoint = point - GetEyePosition();
            return toPoint.sqrMagnitude > .0001f ? Vector3.Dot(transform.forward, toPoint.normalized) : 1f;
        }

        private bool CanHearPlayer(PlayerControllerB player, float distance)
        {
            float range = EstimatePlayerNoiseRange(player, distance);
            if (range <= 0f || distance > range)
                return false;

            return true;
        }

        private float EstimatePlayerNoiseRange(PlayerControllerB player, float distance)
        {
            float speed = GetPlayerHorizontalSpeed(player);
            float range = 0f;
            if (distance <= VoiceNoiseRange && PlayerIsSpeaking(player))
                range = Mathf.Max(range, VoiceNoiseRange);

            if (speed < 0.55f)
                return range;

            if (player.isCrouching)
                return Mathf.Max(range, CrouchNoiseRange);
            if (player.isSprinting || speed > 4.8f)
                return Mathf.Max(range, SprintNoiseRange);
            return Mathf.Max(range, WalkNoiseRange);
        }

        private static float GetPlayerHorizontalSpeed(PlayerControllerB player)
        {
            if (player == null)
                return 0f;

            if (player.thisController != null)
            {
                Vector3 velocity = player.thisController.velocity;
                velocity.y = 0f;
                return velocity.magnitude;
            }

            ulong id = player.actualClientId;
            Vector3 current = player.transform.position;
            if (!LastPlayerPositions.TryGetValue(id, out Vector3 previous))
            {
                LastPlayerPositions[id] = current;
                return 0f;
            }

            LastPlayerPositions[id] = current;
            Vector3 delta = current - previous;
            delta.y = 0f;
            return delta.magnitude / Mathf.Max(Time.deltaTime, 0.001f);
        }

        private static bool PlayerIsSpeaking(PlayerControllerB player)
        {
            if (player == null)
                return false;

            try
            {
                if (!_voicePlayerStateFieldResolved)
                {
                    _voicePlayerStateField = typeof(PlayerControllerB).GetField(
                        "voicePlayerState",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    _voicePlayerStateFieldResolved = true;
                }
                object state = _voicePlayerStateField?.GetValue(player);
                if (state == null)
                    return false;

                Type type = state.GetType();
                if (_voiceSpeakingStateType != type)
                    ResolveVoiceSpeakingAccessor(type);
                if (_voiceSpeakingAccessor != null)
                    return _voiceSpeakingAccessor(state);
                if (_voiceSpeakingProperty != null)
                    return (bool)_voiceSpeakingProperty.GetValue(state);
                if (_voiceSpeakingField != null)
                    return (bool)_voiceSpeakingField.GetValue(state);
                return false;
            }
            catch
            {
                return false;
            }
        }

        // The WEAPONS gate. Its readers are combat target selection (TryFindCombatTarget), the
        // collision handler and the rescue captor - the three places a contact becomes something this member
        // acts on. Whether it may be FOUGHT is the engagement gate, ContactEngageable.
        // It asks the attackable-contact definition: null, dead, weapons-excluded, plus the classes the
        // squad's weapons cannot hurt. The sight
        // gate below does not, so an Old Bird is refused here and still seen there. It is asked
        // for THIS member, so a rifle with warning fire left at an Old Bird may acquire it.
        private bool CanConsiderEnemy(EnemyAI enemy)
        {
            if (!BlacksiteThreatAdapterRegistry.IsAttackableBy(enemy, this))
                return false;
            return EnemyPassesReachGates(enemy);
        }

        // The SIGHT gate. Same tests, one term different: an excluded contact is still unseen
        // unless it is the contract's escort objective, which is the whole of
        // BlacksiteSightPolicy.BlindedByWeaponExclusion and the reason is written there. Its one
        // reader is the perception pass (PerceiveServer), so the witness's row and the
        // [UAT][Sighting] line can report a man the squad may not shoot.
        // The weapons predicate is evaluated exactly once here, as it is in the gate above.
        private bool CanSightEnemy(EnemyAI enemy)
        {
            if (enemy == null || enemy.isEnemyDead)
                return false;
            if (BlacksiteSightPolicy.BlindedByWeaponExclusion(
                    BlacksiteHazardAwareness.ExcludeFromRifleTargets(enemy),
                    BlacksiteThreatAdapterRegistry.IsEscortObjective(enemy)))
                return false;
            return EnemyPassesReachGates(enemy);
        }

        // Everything the two gates above share, held in one place so they cannot drift -
        // "not us and not a squadmate", and the world test with its 6 m close-acquire tolerance.
        // The ship guard's 12 m leash is not one of them. Callers have already
        // rejected null.
        private bool EnemyPassesReachGates(EnemyAI enemy)
        {
            if (enemy == this || enemy is BlacksiteSoldierAI)
                return false;
            // The world term is BlacksiteWorld's; the 6 m close-acquire tolerance stays.
            return BlacksiteWorld.Same(enemy, this)
                || HorizontalDistance(enemy.transform.position, transform.position) <= 6f;
        }

        // EnemyPassesReachGates for the courier drone, which is no EnemyAI: the pack's own
        // inside flag against this member's world, with the same 6 m close-acquire tolerance.
        private bool DronePassesReachGates(Vector3 dronePosition, bool droneInside)
            => droneInside != BlacksiteWorld.Outside(this)
                || HorizontalDistance(dronePosition, transform.position) <= 6f;

        // Three samples on the body, not one on the camera. A single camera ray runs from the
        // eye to a ~2.3 m camera, i.e. level at lintel, ceiling-beam and pipe height for its
        // whole length, and any non-player first hit would be a total sight loss. The samples are
        // ordered camera, chest, shins and the first that clears wins, so the common visible case
        // still costs exactly one linecast and only a blocked one pays for three. Each sample
        // keeps the "the first thing hit must be this player" rule, so this is the real
        // target volume rather than a widened radius: nothing is seen that a body does not occupy.
        private bool HasLineOfSight(PlayerControllerB player, out string rays)
        {
            rays = BlacksiteSightPolicy.RayNone;
            if (player == null)
                return false;

            Vector3 origin = GetEyePosition();
            Vector3 root = player.transform.position;
            // A12-F3: include layer 9 (InteractableObject) so closed interior doors block line of sight.
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault | (1 << 9)
                : ~0;

            if (PlayerSampleClear(origin, GetPlayerAimPoint(player), player, mask))
            {
                rays = BlacksiteSightPolicy.RayCamera;
                return true;
            }
            if (PlayerSampleClear(origin, root + Vector3.up * BlacksiteSightPolicy.ChestSampleHeight, player, mask))
            {
                rays = BlacksiteSightPolicy.RayChest;
                return true;
            }
            if (PlayerSampleClear(origin, root + Vector3.up * BlacksiteSightPolicy.ShinSampleHeight, player, mask))
            {
                rays = BlacksiteSightPolicy.RayShins;
                return true;
            }
            return false;
        }

        private static bool PlayerSampleClear(Vector3 origin, Vector3 target, PlayerControllerB player, int mask)
        {
            BlacksiteHitchTracer.CountPhysicsQuery();
            if (!Physics.Linecast(origin, target, out RaycastHit hit, mask, QueryTriggerInteraction.Ignore))
                return true;
            var hitPlayer = hit.collider != null ? hit.collider.GetComponentInParent<PlayerControllerB>() : null;
            return hitPlayer == player;
        }

        private bool HasEnemyLineOfSight(Vector3 aimPoint, EnemyAI enemy, out Vector3 sightPoint)
        {
            sightPoint = Vector3.zero;
            if (enemy == null)
                return false;

            Vector3 origin = GetEyePosition();
            Vector3 root = enemy.transform.position;
            // A12-F3: include layer 9 (InteractableObject) so closed interior doors block line of sight.
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault | (1 << 9)
                : ~0;
            // The VICTIM's own body is not cover for the thing riding it. A snare
            // flea is posed on the carrier's head socket, so every sample of it starts by passing
            // through the carrier's capsule and EnemySampleClear would reject the hit for not being
            // the flea. The exemption is exactly one
            // body wide and exists only while the capture does: outside a live capture
            // CaptureVictim answers null and this is the plain two-parameter test.
            //
            // And only while the captor RIDES the victim. A Giant, a Dog or a Bracken poses the
            // SOLDIER onto a socket on the monster and leaves the monster's own body standing where
            // a rescuer can already see it, so exempting the victim there would erase real cover a
            // held squadmate provides. TryGetCaptureAnchor is the one place RidesVictim is encoded
            // (it answers false for every hold that is not a ride), so the exemption asks it rather
            // than asking the registry whether a capture exists at all. The rifle hold
            // (IsAllyAttachedTarget) is untouched and still covers every capture kind.
            EnemyAI carrier = BlacksiteVanillaMonsters.TryGetCaptureAnchor(enemy, out _)
                ? BlacksiteVanillaMonsters.CaptureVictim(enemy)
                : null;
            if (ReferenceEquals(carrier, this)) carrier = null;

            if (aimPoint != Vector3.zero && EnemySampleClear(origin, aimPoint, enemy, mask, carrier))
            {
                sightPoint = aimPoint;
                return true;
            }
            Vector3 torso = root + Vector3.up * EnemyTorsoSampleHeight;
            if (EnemySampleClear(origin, torso, enemy, mask, carrier))
            {
                sightPoint = torso;
                return true;
            }
            Vector3 shin = root + Vector3.up * BlacksiteSightPolicy.ShinSampleHeight;
            if (EnemySampleClear(origin, shin, enemy, mask, carrier))
            {
                sightPoint = shin;
                return true;
            }
            return false;
        }

        // The enemy twin of PlayerSampleClear. A vanilla enemy's own body collider usually sits on
        // a layer outside collidersAndRoomMaskAndDefault, so the common clear case is "nothing was
        // hit at all"; when the mask does contain it, the hit is accepted through the same two
        // routes the shot trace uses (BlacksiteCombatController.ResolveEnemy): the collider's own
        // EnemyAICollisionDetect, or an EnemyAI parent.
        // `exempt` is the one other body a sample may pass through and still count as
        // clear - the squadmate this enemy is riding, and nothing else. Null for every caller and
        // every contact that is not a live captor.
        private static bool EnemySampleClear(Vector3 origin, Vector3 target, EnemyAI enemy, int mask,
            EnemyAI exempt = null)
        {
            BlacksiteHitchTracer.CountPhysicsQuery();
            if (!Physics.Linecast(origin, target, out RaycastHit hit, mask, QueryTriggerInteraction.Ignore))
                return true;
            if (hit.collider == null)
                return false;
            EnemyAICollisionDetect detect = hit.collider.GetComponent<EnemyAICollisionDetect>();
            EnemyAI hitEnemy = detect != null && detect.mainScript != null
                ? detect.mainScript
                : hit.collider.GetComponentInParent<EnemyAI>();
            return hitEnemy == enemy || (exempt != null && hitEnemy == exempt);
        }

        // The one NON-COMBAT enemy sight caller, which asks "can this
        // member see that creature at all" and has no aim point to be handed: the perception pass
        // (PerceiveServer, the squad table's sight bit and the [UAT][Sighting] line). It measures
        // from the root; only the combat test, which decides
        // where a round goes, is body-sampled. It stays on one ray deliberately: a body-sampled
        // scan would widen what the squad ACQUIRES.
        private bool HasLineOfSight(EnemyAI enemy)
        {
            if (enemy == null)
                return false;

            Vector3 origin = GetEyePosition();
            Vector3 target = enemy.transform.position + Vector3.up * 1.1f;
            // A12-F3: include layer 9 (InteractableObject) so closed interior doors block line of sight.
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault | (1 << 9)
                : ~0;

            BlacksiteHitchTracer.CountPhysicsQuery();
            if (Physics.Linecast(origin, target, out RaycastHit hit, mask, QueryTriggerInteraction.Ignore))
            {
                EnemyAI hitEnemy = hit.collider != null ? hit.collider.GetComponentInParent<EnemyAI>() : null;
                return hitEnemy == enemy;
            }

            return true;
        }

        // The courier drone's one sight ray, eye to body centre on the world mask, shared by the
        // perception pass and the combat sight test. Its hitbox is a MapRadar trigger, outside the
        // mask and ignored as a trigger, so the ray is never stopped by the thing it looks for.
        private bool HasDroneLineOfSight(Vector3 aimPoint)
        {
            // A12-F3: include layer 9 (InteractableObject) so closed interior doors block line of sight.
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault | (1 << 9)
                : ~0;
            BlacksiteHitchTracer.CountPhysicsQuery();
            return !Physics.Linecast(GetEyePosition(), aimPoint, mask, QueryTriggerInteraction.Ignore);
        }

        // Eye level inside the soldier's own body, derived from the body constants (see
        // BlacksiteBodyCollision: CenterY + Height/2) rather than restated. There is no forward
        // push: the origin sits inside a capsule whose layer
        // (EnemiesNotRendered) is deliberately absent from collidersAndRoomMaskAndDefault, so
        // nothing self-occludes and an offset would only skew the view cone off the body centre.
        private static readonly float EyeHeight =
            BlacksiteSightPolicy.EyeHeight(BlacksiteBodyCollision.CenterY, BlacksiteBodyCollision.Height);

        private Vector3 GetEyePosition()
        {
            return transform.position + Vector3.up * EyeHeight;
        }

        private static Vector3 GetPlayerAimPoint(PlayerControllerB player)
        {
            if (player?.gameplayCamera != null)
                return player.gameplayCamera.transform.position;
            return player != null ? player.transform.position + Vector3.up * 1.5f : Vector3.zero;
        }

        internal static float GetPlanarSpeed(PlayerControllerB player)
        {
            return GetPlayerHorizontalSpeed(player);
        }

        private static void ResolveVoiceSpeakingAccessor(Type stateType)
        {
            _voiceSpeakingStateType = stateType;
            _voiceSpeakingAccessor = null;
            _voiceSpeakingProperty = null;
            _voiceSpeakingField = null;
            if (stateType == null)
                return;

            const BindingFlags flags = BindingFlags.Instance
                | BindingFlags.Public
                | BindingFlags.NonPublic;
            try
            {
                var state = System.Linq.Expressions.Expression.Parameter(
                    typeof(object),
                    "state");
                var typedState = System.Linq.Expressions.Expression.Convert(state, stateType);
                for (int i = 0; i < VoiceSpeakingMemberNames.Length; i++)
                {
                    string memberName = VoiceSpeakingMemberNames[i];
                    PropertyInfo property = stateType.GetProperty(memberName, flags);
                    if (property != null
                        && property.PropertyType == typeof(bool)
                        && property.GetIndexParameters().Length == 0)
                    {
                        _voiceSpeakingProperty = property;
                        var read = System.Linq.Expressions.Expression.Property(typedState, property);
                        _voiceSpeakingAccessor = System.Linq.Expressions.Expression
                            .Lambda<Func<object, bool>>(read, state)
                            .Compile();
                        return;
                    }

                    FieldInfo field = stateType.GetField(memberName, flags);
                    if (field != null && field.FieldType == typeof(bool))
                    {
                        _voiceSpeakingField = field;
                        var read = System.Linq.Expressions.Expression.Field(typedState, field);
                        _voiceSpeakingAccessor = System.Linq.Expressions.Expression
                            .Lambda<Func<object, bool>>(read, state)
                            .Compile();
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogDebug(
                    $"[MoonContracts.Blacksite] Voice speaking accessor unavailable for {stateType.FullName}: {e.Message}");
            }
        }
    }
}
