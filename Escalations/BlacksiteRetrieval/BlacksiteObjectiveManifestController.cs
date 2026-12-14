using System;
using System.Linq;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Contracts.Survey;
using Y4NGZCompany.Contracts.Payload;
using Y4NGZCompany.Contracts.Whistleblower;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    // One authoritative manifest owns existing object identities. Loaded cargo is still contestable.
    internal sealed partial class BlacksiteObjectiveManifestController
    {
        internal const ulong NoCarrier = ulong.MaxValue;
        private readonly BlacksiteRetrievalMissionController _mission;
        private readonly List<BlacksiteSoldierAI> _members = new List<BlacksiteSoldierAI>();
        private readonly List<BlacksiteSoldierAI> _freeOperators = new List<BlacksiteSoldierAI>();
        private readonly Dictionary<ulong, BlacksiteObjectivePhase> _applied = new Dictionary<ulong, BlacksiteObjectivePhase>();
        // What the last EnableItemMeshes call on this record actually said, which
        // anchor it was bound to at the time, and when the record is next reconciled anyway; it
        // keeps the vanilla mesh toggle off the per-frame path for every Carried/Loaded record.
        // It is one dictionary rather than three parallel ones because the three facts are read and
        // written together on exactly one code path. Cleared wherever _applied is cleared, which is
        // nowhere: both live for the life of the mission controller.
        private readonly struct MeshApplication
        {
            internal MeshApplication(bool enabled, int anchor, float reconcileAt)
            { Enabled = enabled; Anchor = anchor; ReconcileAt = reconcileAt; }
            internal bool Enabled { get; }
            internal int Anchor { get; }
            internal float ReconcileAt { get; }
        }
        private readonly Dictionary<ulong, MeshApplication> _meshApplied = new Dictionary<ulong, MeshApplication>();
        // The vanilla radar icon (GrabbableObject.radarIcon) of each record this replica hid because it
        // rides a hidden hull, by object. Only an icon in this map is ever shown again (ApplyRadarIcon,
        // ShowHiddenRadarIcons), so an icon something else hid stays hidden.
        private readonly Dictionary<ulong, Transform> _radarIconsHidden = new Dictionary<ulong, Transform>();
        /// <summary>
        /// How many times the replica has actually called the vanilla mesh toggle
        /// since the process started, counted only while diagnostics are on. Nothing reads it to
        /// make a decision; it exists so a scored run and the native fixture can report the same
        /// number.
        /// </summary>
        internal static int MeshToggleCallsForDiagnostics;
        /// <summary>
        /// How long a record may go without the toggle being re-asserted.
        ///
        /// Derivation: the vanilla toggle is idempotent (it writes `enabled` on every child
        /// renderer and nothing else), and the only external writer this replica competes with is a
        /// player grab, which the PlayerHeld guard above already skips entirely. So the gate needs
        /// no reconcile for correctness; one second bounds the damage of an external flip nobody
        /// has predicted to a single second, at a cost of one call per record per second instead of
        /// one per record per frame.
        /// </summary>
        private const float MeshReconcileSeconds = 1f;
        // The dwell belongs to the PAIR, not to the record. It is keyed by the object but carries
        // the operator whose continuous contact it is measuring, so a reservation that changes
        // hands starts its 1.1 s again instead of inheriting the last man's.
        private readonly Dictionary<ulong, (ulong Carrier, float Ready)> _pickupAt = new Dictionary<ulong, (ulong, float)>();
        private readonly Dictionary<ulong, float> _retryAt = new Dictionary<ulong, float>();
        private float _nextDiscovery, _startedAt = -1f;
        // The mission's first Discover runs at InitializeServer, while the aircraft is
        // still inbound and no member exists to say ObjectiveSighted, so the call is owed until the
        // raid is under way (UpdateServer, the Infiltrating gate).
        private bool _objectiveCallOwed;
        private bool _departureConfirmed;
        // Storage loot is spawned one prop per objectives tick; the choices are read once.
        private const int StorageLootCount = 4;
        private int _lootSpawned;
        private global::Item[] _lootChoices;
        internal BlacksiteObjectiveManifestController(BlacksiteRetrievalMissionController mission)
        {
            _mission = mission;
            // The list is the mission's own and lives as long as this board: never unsubscribed.
            if (mission != null && mission.ObjectiveSnapshots != null)
                mission.ObjectiveSnapshots.OnListChanged += NoteRecordChanged;
        }

        /// <summary>The host's record-change choke point: a new record, or a world change,
        /// marks every duty; a phase or holder change is also a Phase decision for both holders; a
        /// move raises nothing.</summary>
        private void NoteRecordChanged(NetworkListEvent<BlacksiteObjectiveSnapshot> change)
        {
            if (_mission == null || !_mission.IsServer)
                return;
            if (change.Type == NetworkListEvent<BlacksiteObjectiveSnapshot>.EventType.Add)
            {
                Planner.MarkAllDirty();
                return;
            }
            if (change.Type != NetworkListEvent<BlacksiteObjectiveSnapshot>.EventType.Value)
                return;
            BlacksiteObjectiveSnapshot was = change.PreviousValue, now = change.Value;
            bool held = now.Phase != was.Phase || now.CarrierId != was.CarrierId;
            if (!held && now.Outside == was.Outside)
                return;
            if (held)
            {
                RequestPhaseDecision(was.CarrierId);
                if (now.CarrierId != was.CarrierId)
                    RequestPhaseDecision(now.CarrierId);
            }
            Planner.MarkAllDirty();
        }

        private void RequestPhaseDecision(ulong carrierId)
        {
            if (carrierId == NoCarrier) return;
            BlacksiteSoldierAI member = Soldier(carrierId);
            if (member != null) member.RequestDecision(BlacksiteDecisionCause.Phase);
        }

        /// <summary>
        /// The mission's one squad planner - the ONE writer of a member's assignment.
        /// Lazy on the same terms every other host-side service on this type is, and the property
        /// the native fixtures reach the planner's state through (design note F.3.2).
        /// </summary>
        private BlacksiteSquadPlanner _planner;
        internal BlacksiteSquadPlanner Planner => _planner ?? (_planner = new BlacksiteSquadPlanner(this));
        private NetworkList<BlacksiteObjectiveSnapshot> Records => _mission.ObjectiveSnapshots;
        internal BlacksiteShipController Ship => _mission.GetComponent<BlacksiteShipController>();
        /// <summary>The mission's one claim ledger, or null off the server.</summary>
        private BlacksiteResourceBroker Broker
            => _mission != null && _mission.IsServer ? _mission.Blackboard.Broker : null;
        internal bool Returning { get; private set; }
        internal int LoadedCount => Count(BlacksiteObjectivePhase.Loaded);
        internal int ExtractedCount => Count(BlacksiteObjectivePhase.Extracted);
        private int Count(BlacksiteObjectivePhase phase) { int n = 0; foreach (var r in Records) if (r.Kind != BlacksiteObjectiveKind.Loot && r.Phase == phase) n++; return n; }
        internal bool ContainsObject(ulong id) => Existing(id);
        /// <summary>
        /// The manifest's ShadowDrive record is the one custody truth for the drive, and
        /// this is the ONLY writer of the mission's (drive state, carrier) pair for it while it is
        /// SoldierHeld: Carried is SoldierHeld with the record's carrier, and a record that is no
        /// longer Carried while the mission still reads SoldierHeld is Loose with no carrier. So
        /// <c>[Drive] state ... carrier=</c> goes A -> 0 with the Drop's <c>[Objective] ... dropped:</c>
        /// line and 0 -> B on the next acquisition; it never jumps A -> B. The other drive states
        /// (AtExpectedTarget, PlayerHeld, InShip, Extracted, Missing) keep their existing owners.
        /// </summary>
        private void ReconcileDriveCarriers()
        {
            for (int i = 0; i < Records.Count; i++)
            {
                var record = Records[i];
                if (record.Kind != BlacksiteObjectiveKind.ShadowDrive) continue;
                bool carried = record.Phase == BlacksiteObjectivePhase.Carried;
                ulong carrier = carried ? record.CarrierId : 0UL;
                var drive = Resolve(record.ObjectId)?.GetComponent<BreachHardDriveItem>();
                drive?.ReconcileManifestCarrierServer(carrier);
                if (carried)
                {
                    if (_mission.DriveState != BlacksiteHardDriveState.SoldierHeld || _mission.CarrierNetworkId != carrier)
                        _mission.SetDriveStateServer(BlacksiteHardDriveState.SoldierHeld, carrier);
                }
                else
                {
                    // A13-F5: keep the live drive belt state current when a player picks up or
                    // brings the drive aboard the ship instead of leaving stale belt copy behind.
                    GrabbableObject driveProp = drive != null ? drive.PhysicsProp : null;
                    if (PlayerHeld(driveProp))
                    {
                        if (_mission.DriveState != BlacksiteHardDriveState.PlayerHeld)
                            _mission.SetDriveStateServer(BlacksiteHardDriveState.PlayerHeld, 0UL);
                    }
                    else if (CrewSecured(driveProp))
                    {
                        if (_mission.DriveState != BlacksiteHardDriveState.InShip)
                            _mission.SetDriveStateServer(BlacksiteHardDriveState.InShip, 0UL);
                    }
                    else if (_mission.DriveState == BlacksiteHardDriveState.SoldierHeld)
                    {
                        _mission.SetDriveStateServer(BlacksiteHardDriveState.Loose, 0UL);
                    }
                }
            }
        }
        internal GrabbableObject CarriedItem(ulong id)
        { int index = FindCarrier(id); return index >= 0 ? Resolve(Records[index].ObjectId)?.GetComponent<GrabbableObject>() : null; }
        internal bool IsCarrier(ulong id) => FindCarrier(id) >= 0;
        /// <summary>
        /// Whether this member's HANDS are full of mission cargo, which is a
        /// different question from whether he holds an objective.
        ///
        /// <see cref="IsCarrier"/> is custody and duty: the board's protected carrier, the
        /// navigator's priority lane, the routing that sends a holder to the ship. A witness
        /// escort is all of those. He is NOT carrying anything in his hands: he walks a live man
        /// out at gunpoint, so the two questions must not share one property: were he a hands-full
        /// carrier, Equipment would resolve CurrentHandOwner=Cargo for him, his rifle would leave his
        /// hands and UpdateCarryAnimation would drive a two-handed carry over an empty pair of them.
        ///
        /// Every Carried kind but Witness occupies hands: a drive, an apparatus, a survey drone
        /// and a cart handle are all held. Witness is the one agent in the manifest.
        /// </summary>
        internal bool OccupiesHands(ulong id)
        { int i = FindCarrier(id); return i >= 0 && Records[i].Kind != BlacksiteObjectiveKind.Witness; }
        /// <summary>
        /// A Witness, a Payload or a ShadowDrive is the round's reason for the
        /// raid; Loot, Salvage, Survey and Apparatus are work the squad does while it is here.
        /// </summary>
        internal static bool IsPrimaryObjective(BlacksiteObjectiveKind kind)
            => kind == BlacksiteObjectiveKind.Witness
               || kind == BlacksiteObjectiveKind.Payload
               || kind == BlacksiteObjectiveKind.ShadowDrive;
        /// <summary>
        /// The round's primary objective is physically on the transport.
        /// Extracted counts as well as Loaded so the answer cannot flicker on the one tick
        /// ConfirmDepartureServer rewrites the phase.
        /// </summary>
        internal bool PrimarySecured
        {
            get
            {
                foreach (var r in Records)
                    if (IsPrimaryObjective(r.Kind)
                        && (r.Phase == BlacksiteObjectivePhase.Loaded || r.Phase == BlacksiteObjectivePhase.Extracted))
                        return true;
                return false;
            }
        }
        internal BlacksiteSoldierAI ReservedOperator
        {
            get { foreach (var r in Records) if (r.Kind == BlacksiteObjectiveKind.ShadowDrive && r.Phase == BlacksiteObjectivePhase.Reserved) return Soldier(r.CarrierId); return null; }
        }
        internal bool IsPushing(ulong id) { int i = FindCarrier(id); return i >= 0 && Records[i].Kind == BlacksiteObjectiveKind.Payload; }
        /// <summary>
        /// This member is marching the witness. The board's answer, from the record,
        /// beside IsPushing and asked the same way; the entrance, the internal teleport, the ship
        /// passage, the elevator and the speed clamp read it, so those five
        /// seams all ask ONE question instead of each resolving the witness themselves.
        /// It is deliberately the record and not WhistleblowerEnemyAI.IsEscortedBy: custody is the
        /// witness's truth and the record is the board's, and a seam that refuses a crossing has
        /// to refuse it for the board's reason or the two can disagree for a tick.
        /// </summary>
        internal bool IsEscortingWitness(ulong id) { int i = FindCarrier(id); return i >= 0 && Records[i].Kind == BlacksiteObjectiveKind.Witness; }
        /// <summary>
        /// The member the board has put on this witness, or null.
        ///
        /// The witness's own recognition walks to THIS man rather than to whichever soldier
        /// happens to be nearest, and that is what makes "two soldiers do not alternate custody"
        /// a fact rather than a hope: the reservation is the only thing that can take him -
        /// Acquire only ever offers TryBeginCustodyServer the record's own carrier - so a witness
        /// walking to anyone else is a witness walking to a man who will refuse him. The board is
        /// the existing authority for who owns an objective and it stays the only one; this is a
        /// read of its answer, beside IsEscortingWitness which reads the same record for the
        /// carry.
        ///
        /// Reserved and Carried both answer, so a prisoner whose custody slipped for a tick keeps
        /// walking to the same man instead of re-choosing one.
        /// </summary>
        internal BlacksiteSoldierAI OperatorForWitness(ulong witnessObjectId)
        {
            for (int i = 0; i < Records.Count; i++)
            {
                BlacksiteObjectiveSnapshot r = Records[i];
                if (r.Kind != BlacksiteObjectiveKind.Witness || r.ObjectId != witnessObjectId) continue;
                return r.Phase == BlacksiteObjectivePhase.Reserved || r.Phase == BlacksiteObjectivePhase.Carried
                    ? Soldier(r.CarrierId)
                    : null;
            }
            return null;
        }
        /// <summary>The witness behind a record, or null.</summary>
        private static WhistleblowerEnemyAI WitnessOf(BlacksiteObjectiveSnapshot r)
            => r.Kind == BlacksiteObjectiveKind.Witness ? Resolve(r.ObjectId)?.GetComponent<WhistleblowerEnemyAI>() : null;
        private int FindCarrier(ulong id) { for (int i = 0; i < Records.Count; i++) if (Records[i].CarrierId == id && Records[i].Phase == BlacksiteObjectivePhase.Carried) return i; return -1; }
        private static Dictionary<ulong, NetworkObject> SpawnRegistry() => NetworkManager.Singleton?.SpawnManager?.SpawnedObjects;
        internal static NetworkObject Resolve(ulong id) => SpawnRegistry()?.TryGetValue(id, out var obj) == true ? obj : null;
        private BlacksiteSoldierAI Soldier(ulong id) => Resolve(id)?.GetComponent<BlacksiteSoldierAI>();
        private static bool PlayerHeld(GrabbableObject prop) => prop != null && (prop.playerHeldBy != null || prop.heldByPlayerOnServer || prop.isHeld || prop.isPocketed);
        private static bool CrewSecured(GrabbableObject prop) => prop != null && (prop.isInShipRoom || prop.isInElevator);
        private bool Existing(ulong id) { for (int i = 0; i < Records.Count; i++) if (Records[i].ObjectId == id) return true; return false; }
        private bool HasRecordOf(BlacksiteObjectiveKind kind) { for (int i = 0; i < Records.Count; i++) if (Records[i].Kind == kind) return true; return false; }
        // The record's first world is the object's own, through the one world function.
        private void Add(NetworkObject obj, BlacksiteObjectiveKind kind)
        {
            if (obj == null || !obj.IsSpawned || Existing(obj.NetworkObjectId)) return;
            Records.Add(new BlacksiteObjectiveSnapshot { ObjectId = obj.NetworkObjectId, CarrierId = NoCarrier, Kind = kind, Phase = BlacksiteObjectivePhase.Available, Slot = kind == BlacksiteObjectiveKind.ShadowDrive ? 4 : Records.Count, Position = obj.transform.position, Outside = BlacksiteWorld.Outside(obj, false) });
            // round= is appended last, so a log can say which round an objective
            // identity belongs to without correlating spawn lines by timestamp.
            BlacksiteDiagnostics.Log("Objective", $"registered {kind} object={obj.NetworkObjectId}; existing identity retained, round={ShadowRaidRoundRegistry.CurrentRound}");
            // Once per objective (the Existing test above). Any living member asks; the
            // voice director gives the call to the Leader. Salvage speaks once per registering pass
            // (DiscoverFallbackObjectives), the witness at his first sighting.
            if (kind == BlacksiteObjectiveKind.ShadowDrive || kind == BlacksiteObjectiveKind.Payload || kind == BlacksiteObjectiveKind.Apparatus)
            {
                BlacksiteSoldierAI caller = _members.FirstOrDefault(s => s != null);
                if (caller != null) caller.AnnounceObjectiveSighted();
                else _objectiveCallOwed = true;
            }
        }
        private bool _contractAbortHandled;

        internal void UpdateServer()
        {
            if (!_mission.IsServer || !_mission.IsInitialized || _departureConfirmed) return;
            // Same rule as the drive service's mismatch abort - a contract reading is only
            // evidence of a CHANGE once it is resolved. None is a real contract (the salvage
            // round), so an unresolved None must not be mistaken for one and abort a running raid.
            // A13-F2: handle the abort once and advance extraction to PersonnelClimb so the squad
            // boards and departs cleanly instead of returning every tick and stranding the ship.
            if (!_contractAbortHandled && ContractChangedServer())
            {
                _contractAbortHandled = true;
                CleanupServer();
                _mission.ResolveServer(BlacksiteRetrievalOutcome.Aborted);
                Returning = true;
                Ship?.EnterExtractionStepServer(BlacksiteExtractionStep.PersonnelClimb);
            }
            using (new MoonContractTimingScope("Blacksite.Mission.Objectives.Members"))
            {
                _mission.SquadDirector.CollectLivingMembers(_members);
                TickGuardBackup();
            }
            // Blacksite.Mission.Objectives.* name this tick's two heavy parts in the mission's slow-Update line.
            if (!_contractAbortHandled && Time.time >= _nextDiscovery)
            {
                _nextDiscovery = Time.time + 3f;
                using (new MoonContractTimingScope("Blacksite.Mission.Objectives.Discover"))
                    Discover();
            }
            if (Ship != null && Ship.IsGrounded && _lootSpawned < StorageLootCount)
                using (new MoonContractTimingScope("Blacksite.Mission.Objectives.StorageLoot")) SpawnNextStorageLoot();
            // The mission runs once the touchdown seal has put the squad on the moon.
            if (Ship == null || !Ship.SquadOnMoon) return;
            // The board's hold on a boarded body runs BEFORE the containment
            // refresh, not after it. Refresh asks a Loaded record whether its object is still
            // inside the hold; the hold is what puts it there, and running the question first
            // would decide every frame of the ascent against a body the hull had already
            // moved away from: the record would leave Loaded early in the departure, the witness
            // would be handed back to the world, and his custody would break against an escort
            // the departure had already despawned.
            //
            // A record invalidated this tick is still never boarded: the boarding transition
            // itself refuses a dead, neutralized or uncustodied witness, which is a fact about
            // HIM rather than an ordering between two calls.
            using (new MoonContractTimingScope("Blacksite.Mission.Objectives.Records"))
            {
                TickWitnessBoardingServer();
                for (int i = 0; i < Records.Count; i++) Refresh(i);
                ReconcileDriveCarriers();
                TickRendezvousLoading();
            }
            if (_mission.MissionState < BlacksiteRetrievalMissionState.Infiltrating)
            {
                using (new MoonContractTimingScope("Blacksite.Mission.Objectives.Planner"))
                    Planner.Tick(Time.time);
                return;
            }
            if (_startedAt < 0) _startedAt = Time.time;
            if (_objectiveCallOwed)
            {
                BlacksiteSoldierAI owedCaller = _members.FirstOrDefault(s => s != null);
                if (owedCaller != null) { _objectiveCallOwed = false; owedCaller.AnnounceObjectiveSighted(); }
            }
            int raiders = AliveRaiders;
            bool outstanding = false;
            bool discoveredObjective = BlacksiteContractModes.Mode(_mission.Contract) == BlacksiteContractMode.PayloadCart; // raided only once its cart exists
            foreach (var r in Records) if (r.Kind != BlacksiteObjectiveKind.Loot) discoveredObjective = true;
            // `outstanding` is held by the live RECORD. Every writer that takes a
            // Payload record out of Available/Reserved/Carried is a fact about the cart or the world:
            //   Refresh                  - the object gone, the cart delivered or failed; Staged within the lift
            //                              reach; a latched stuck memory (AnswerStuckCartAgain);
            //   Release                  - Unavailable only through the holder's own Unsupported route at the
            //                              second failure, six failures without haul progress,
            //                              or CartImmovable, all written off as lost (event=lost);
            //   AbandonCargo (Cargo.cs)  - the stuck memory (NoCartRoute), and after
            //                              the recall owed cargo no living member can load or be reserved
            //                              to haul (a held lease ends on its own progress fact);
            //   TickRendezvousLoading    - Loaded, which is the cart aboard the ship.
            // Boarding is deliberately NOT blocked on a cart: the Clock and the return rule are the
            // backstop, and a raid that cannot reach its cart must still leave.
            foreach (var r in Records)
                if (BlacksiteObjectivePolicy.RecordOutstanding(r.Kind != BlacksiteObjectiveKind.Loot,
                    r.Phase == BlacksiteObjectivePhase.Available, r.Phase == BlacksiteObjectivePhase.Reserved,
                    r.Phase == BlacksiteObjectivePhase.Carried))
                { outstanding = true; break; }
            // Return empty if no retrieval members remain, the real object is absent, or the raid times out.
            using (new MoonContractTimingScope("Blacksite.Mission.Objectives.RaidState"))
                UpdateRaidState(raiders);
            // Name the rule that ordered the extraction: outstanding=False alone is a symptom, not a cause.
            // The branch names objectivesDone only with mission
            // cargo Loaded (the line's loaded=) or Extracted aboard - salvage hauled after a written-off
            // apparatus included - and objectivesLost with nothing aboard: lost is never done, and a
            // write-off (event=lost) never outranks cargo the squad brought home.
            // A squad the deploy slice is still spawning is not "raiders gone".
            var returnRule = BlacksiteObjectivePolicy.ReturnRule(raiders, outstanding, Time.time - _startedAt, discoveredObjective, _withdrawalCommitted, PrimarySecured, PrimaryAwaitingPickup, _mission.SoldierDeploymentPending, LoadedCount + ExtractedCount > 0);
            if (returnRule != BlacksiteReturnRule.None)
            {
                // AnnouncePickup() lives here rather than in the ship's recall branch, which is reachable only from Offsite: a ground ship that holds station never leaves, so it would otherwise never announce the pickup it is committing to.
                if (!Returning) { BlacksiteDiagnostics.Log("Extraction", $"Boarding ordered: raiders={raiders}, outstanding={outstanding}, discovered={discoveredObjective}, elapsed={Time.time - _startedAt:0}s, loaded={LoadedCount}, rule={BlacksiteObjectivePolicy.ReturnRuleToken(returnRule)}."); _members.FirstOrDefault(s => s != null)?.AnnouncePickup(); }
                Returning = true; Ship.BeginBoardingServer(); _mission.MarkExtractingServer();
            }
            // There is no un-committing arm: once the recall is ordered the squad comes
            // home with its owed cargo. After it the board reserves owed cargo that is not staged
            // (to a withdrawing member too), and owed cargo nobody can haul is written off.
            using (new MoonContractTimingScope("Blacksite.Mission.Objectives.Reservations"))
            {
                AssignReservations();
                if (Returning) WriteOffUnhauledCargo();
            }
            using (new MoonContractTimingScope("Blacksite.Mission.Objectives.Planner"))
                Planner.Tick(Time.time);
        }

        /// <summary>The last planner pass reached its slice with members still due.</summary>
        internal bool PlannerPassDeferred => _planner != null && _planner.PassDeferred;

        /// <summary>
        /// The resolved contract is no longer the mission's. UpdateServer aborts on
        /// it; the planner continuation refuses on it, so both read the one comparison.
        /// </summary>
        private bool ContractChangedServer()
            => MoonContractState.IsCurrentContractResolved() && MoonContractState.GetCurrentContract() != _mission.Contract;

        /// <summary>
        /// One planner-only pass, on a frame between objectives ticks, for the members the
        /// last pass's slice left marked (BlacksiteSquadPlanner.Tick). It is the same pass the tick
        /// runs - the lease sweep, the route tick, the membership sweep, then the selected members -
        /// under UpdateServer's own gates; the records, the return rule and the reservations keep
        /// their tick, which comes a quarter second later. A changed contract or a
        /// resolved mission plans nothing here: the abort is the tick's (CleanupServer clears the
        /// planner's deferral with it). False when a gate refused, so the mission drops the
        /// continuation and the marked members wait for the next tick's own pass.
        /// </summary>
        internal bool ContinuePlannerServer()
        {
            if (!_mission.IsServer || !_mission.IsInitialized || _departureConfirmed) return false;
            if (_mission.IsTerminal || ContractChangedServer()) return false;
            if (Ship == null || !Ship.SquadOnMoon) return false;
            _mission.SquadDirector.CollectLivingMembers(_members);
            using (new MoonContractTimingScope("Blacksite.Mission.Objectives.Planner"))
                Planner.Tick(Time.time);
            return true;
        }

        /// <summary>
        /// A witness is a game fact, not a sighting. Step 1 of the squad director's
        /// perception pass: every witness whose record is still in play (not Extracted, Unavailable or
        /// Loaded), alive and not held aboard, is a Live Witness row at his own transform; any other
        /// witness has no row. The pass sets the row's sight bits and announces the first sighting.
        /// The boarding invariant (a witness stowed aboard is not "seen" by the men on the deck) is
        /// asked of the witness himself, which is stronger than an ordering between two calls.
        /// </summary>
        internal void PublishWitnessRowsServer(BlacksiteWorldModel world, float now)
        {
            for (int i = 0; i < Records.Count; i++)
            {
                BlacksiteObjectiveSnapshot record = Records[i];
                if (record.Kind != BlacksiteObjectiveKind.Witness) continue;
                WhistleblowerEnemyAI witness = record.Phase == BlacksiteObjectivePhase.Extracted
                    || record.Phase == BlacksiteObjectivePhase.Unavailable
                    || record.Phase == BlacksiteObjectivePhase.Loaded
                        ? null : Resolve(record.ObjectId)?.GetComponent<WhistleblowerEnemyAI>();
                if (witness == null || witness.Neutralized || witness.IsHeldAboard) world.Forget(record.ObjectId);
                else world.Live(record.ObjectId, witness, BlacksiteWorldClass.Witness, witness.transform.position,
                    BlacksiteWorld.Outside(witness), now);
            }
        }
        /// <summary>
        /// The cart is a game fact too, beside the witness and in the same pass: every
        /// Payload record still in play (not Extracted, Unavailable or Loaded) whose cart exists is a
        /// Live Objective row at the cart's transform; any other has no row. Read by Refresh's
        /// lift-reach measurement (Staged) and, as presence only, by TryPickupApproach. Host only.
        /// </summary>
        internal void PublishCargoRowsServer(BlacksiteWorldModel world, float now)
        {
            for (int i = 0; i < Records.Count; i++)
            {
                BlacksiteObjectiveSnapshot record = Records[i];
                if (record.Kind != BlacksiteObjectiveKind.Payload) continue;
                PayloadCartController cart = record.Phase == BlacksiteObjectivePhase.Extracted
                    || record.Phase == BlacksiteObjectivePhase.Unavailable
                    || record.Phase == BlacksiteObjectivePhase.Loaded
                        ? null : Resolve(record.ObjectId)?.GetComponent<PayloadCartController>();
                if (cart == null) world.Forget(record.ObjectId);
                else world.Live(record.ObjectId, cart, BlacksiteWorldClass.Objective, cart.transform.position,
                    BlacksiteWorld.Outside(cart), now);
            }
        }
        /// <summary>
        /// This member holds the Witness reservation and the squad has him in sight: his Live
        /// row's <c>InSight</c>, the pass's own sight bits. The pursuit floor is asked exactly
        /// this question and nothing else, so an escort walking a witness OUT (a Carried record) never
        /// qualifies: he walks at his role speed with the witness attached.
        /// </summary>
        internal bool IsPursuingWitnessInSight(ulong id)
        {
            foreach (var record in Records)
            {
                if (record.Kind != BlacksiteObjectiveKind.Witness
                    || record.Phase != BlacksiteObjectivePhase.Reserved
                    || record.CarrierId != id) continue;
                return TryLiveRow(record.ObjectId, out var row) && row.InSight;
            }
            return false;
        }
        // The object's Live row in the squad's world model (a witness's: PublishWitnessRowsServer).
        // Host only: a client has no squad director, so no row.
        private bool TryLiveRow(ulong objectId, out BlacksiteWorldRow row)
        {
            row = null;
            var world = _mission.SquadDirector?.World;
            return world != null && world.TryGet(objectId, out row) && row.Source == BlacksiteWorldSource.Live;
        }
        /// <summary>
        /// Has the round itself ended under the mission. The same signal every contract in
        /// this repo tests (<c>StartOfRound.inShipPhase</c> / <c>shipIsLeaving</c>), read here so a
        /// record whose object was destroyed by the round-end purge can be named RoundEnded rather
        /// than sharing Invalidated with a mid-raid theft or despawn.
        /// </summary>
        private static bool RoundHasEnded()
        {
            var start = StartOfRound.Instance;
            return start == null || start.inShipPhase || start.shipIsLeaving;
        }
        /// <summary>
        /// An objective disappeared. This ALWAYS writes its [Objective] line: CloseAttempt alone
        /// is silent when no attempt happened to be open. Loot is excluded from the squad's call: a loot
        /// record going away is routine and is not what "the raid's objective was taken" means.
        /// </summary>
        private void NoteObjectiveLost(BlacksiteObjectiveSnapshot record, BlacksiteObjectiveCloseCause cause)
        {
            BlacksiteDiagnostics.Log("Objective",
                $"event=lost, object={record.ObjectId}, kind={record.Kind}, "
                + $"cause={cause}, "
                + $"phase=Unavailable, round={ShadowRaidRoundRegistry.CurrentRound}");
            // The round-end purge is not the squad losing anything, and loot is routine.
            if (record.Kind != BlacksiteObjectiveKind.Loot && cause != BlacksiteObjectiveCloseCause.RoundEnded)
            {
                // One Info line per write-off, whatever the UAT mute.
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] OBJECTIVE_WRITEOFF kind={record.Kind} object={record.ObjectId} cause={cause}"
                    + $" pose={record.Position.x:0.0},{record.Position.y:0.0},{record.Position.z:0.0}");
                BlacksiteSoldierAI caller = _members.FirstOrDefault(s => s != null);
                if (caller != null) caller.AnnounceObjectiveLost();
            }
        }
        // The adapter is chosen by the contract mode table, not by the contract, so
        // BlacksiteContractModes.Mode is the single source for both this branch and the scheduling
        // gate. Excluded contracts never reach here (BlacksiteRetrievalRules.IsContractEligible
        // stops the mission being initialized), and the arm exists only so an excluded contract
        // that somehow arrives discovers nothing rather than raiding.
        private void Discover()
        {
            switch (BlacksiteContractModes.Mode(_mission.Contract))
            {
                case BlacksiteContractMode.HardDrive:
                    // The target, the drive's objective configuration and the mission's
                    // drive id are set by the FIRST discovery only. Re-running them every 3 s would print
                    // the [Mission] target / [Drive] network object lines each time and rewrite the
                    // drive's _extracted flag under a live raid (ConfigureObjectiveServer).
                    if (HasRecordOf(BlacksiteObjectiveKind.ShadowDrive)) break;
                    if (ShadowRaidContract.TryGetBlacksiteRetrievalTarget(out var target))
                    {
                        _mission.SetTargetServer(target);
                        var drive = target.Drive != null ? target.Drive.GetComponent<BreachHardDriveItem>() : null;
                        if (drive != null) { if (_mission.DriveState == BlacksiteHardDriveState.Missing) _mission.SetDriveStateServer(BlacksiteHardDriveState.AtExpectedTarget, 0); drive.ConfigureObjectiveServer(_mission.Contract, _mission.MissionNetworkId); _mission.SetDriveServer(drive); Add(drive.NetworkObject, BlacksiteObjectiveKind.ShadowDrive); }
                    }
                    break;
                case BlacksiteContractMode.PayloadCart:
                    var cart = PayloadContract.ActiveCart; if (cart != null && !cart.IsDelivered && !cart.IsFailed) Add(cart.NetworkObject, BlacksiteObjectiveKind.Payload);
                    break;
                // The witness escort adapter. The witness is the objective while he is alive and the escort is
                // switched on; he stays the contract's objective after that too - a dead or Unavailable witness
                // gives the squad no substitute work. Only with the escort switched off does the
                // fallback raid run (DiscoverFallbackObjectives' own primary test decides).
                case BlacksiteContractMode.WitnessEscort:
                    if (!DiscoverWitnessObjective()) DiscoverFallbackObjectives();
                    break;
                case BlacksiteContractMode.Default:
                    DiscoverFallbackObjectives();
                    break;
                case BlacksiteContractMode.Excluded:
                    break;
            }
            if (PrimaryHeld && !Returning) DiscoverSalvage(); // work while held, not a substitute mission.
        }
        /// <summary>
        /// Registers the live witness as the round's objective, once. Idempotent the
        /// way the drive's arm is: Add refuses an identity the board already holds, so the 3 s
        /// discovery tick re-enters this without producing a second record, and Refresh is what
        /// keeps his position current.
        ///
        /// Returns false when there is nothing to escort - the setting is off, no witness has
        /// spawned yet, or the crew has already neutralized him. The caller then asks the fallback,
        /// which runs only when the setting is off. Once a record exists it is the
        /// record's own phase, not this test, that decides what the squad does: a dead witness is
        /// closed Completed by Refresh and stays Unavailable, and this returns false from then on.
        /// </summary>
        private bool DiscoverWitnessObjective()
        {
            if (!BlacksiteCustodySettings.EscortEnabled) return false;
            var witness = MoonContractState.ActiveWhistleblower;
            if (witness == null || witness.NetworkObject == null || !witness.NetworkObject.IsSpawned) return false;
            if (Existing(witness.NetworkObjectId))
            {
                foreach (var r in Records)
                    if (r.ObjectId == witness.NetworkObjectId)
                        return r.Phase != BlacksiteObjectivePhase.Unavailable;
                return false;
            }
            // Neutralized covers both the kill and the Neutralized behaviour state, which is the
            // same test GetWhistleblowerObjectives completes the contract row on.
            if (witness.isEnemyDead || witness.Neutralized) return false;
            Add(witness.NetworkObject, BlacksiteObjectiveKind.Witness);
            return true;
        }
        private void Refresh(int index)
        {
            var r = Records[index]; if (r.Phase == BlacksiteObjectivePhase.Extracted || r.Phase == BlacksiteObjectivePhase.Unavailable) return;
            // Every direct close names its cause, so an [UAT][Objective] grep can pair a reservation with
            // something. The object is GONE: name the cause, always write the line, and remember that this
            // objective was LOST so the return rule cannot report a purge (the round-end ShadowRaid purge
            // destroys the drive) as a completed raid.
            var obj = Resolve(r.ObjectId);
            if (obj == null)
            {
                var lostCause = RoundHasEnded()
                    ? BlacksiteObjectiveCloseCause.RoundEnded
                    : BlacksiteObjectiveCloseCause.Invalidated;
                CloseAttempt(r, BlacksiteAttemptOutcome.Interrupted, lostCause);
                r.Phase = BlacksiteObjectivePhase.Unavailable; r.CarrierId = NoCarrier; Records[index] = r;
                NoteObjectiveLost(r, lostCause);
                return;
            }
            var prop = obj.GetComponent<GrabbableObject>(); var cart = obj.GetComponent<PayloadCartController>();
            if (cart != null && (cart.IsDelivered || cart.IsFailed)) { if (cart.IsDelivered) CompleteHaul(r); else CloseAttempt(r, BlacksiteAttemptOutcome.Interrupted, BlacksiteObjectiveCloseCause.Invalidated); r.Phase = BlacksiteObjectivePhase.Unavailable; r.CarrierId = NoCarrier; Records[index] = r; if (!cart.IsDelivered) NoteObjectiveLost(r, BlacksiteObjectiveCloseCause.Invalidated); return; }
            // Both crew outcomes retire an outstanding reservation, even if
            // custody changed in the same tick as the terminal transition.
            var witness = WitnessOf(r);
            if (witness != null && (witness.isEnemyDead || witness.Neutralized))
            {
                CompleteHaul(r);
                r.Phase = BlacksiteObjectivePhase.Unavailable; r.CarrierId = NoCarrier;
                r.Position = obj.transform.position; Records[index] = r; return;
            }
            // Staged is measured every tick, not remembered (WithinLiftReach): within the
            // ship's lift reach it stays Staged whoever moves it - a player on the handle or in whose
            // hands it is included - and out of reach it is Available, still owed. The ship's
            // own device holding a cart (the magnet's rise and dock, the cable trip) lifts it out of reach.
            if (r.Phase == BlacksiteObjectivePhase.Staged)
            {
                if (cart != null && cart.IsUsingBlacksiteMagnet(Ship.NetworkObjectId)) return;
                if (!WithinLiftReach(r, obj, out Vector3 at))
                {
                    r.Phase = BlacksiteObjectivePhase.Available; r.CarrierId = NoCarrier; r.ContainerCargo = false; r.Position = at; Records[index] = r;
                    BlacksiteDiagnostics.Log("Cargo", $"unstaged {r.Kind} object={r.ObjectId}: out of the ship's lift reach at {at}.");
                }
                else if (Vector3.Distance(r.Position, at) > BlacksiteArrivalPolicy.MinDestinationChange)
                { r.Position = at; Records[index] = r; }
                return;
            }
            if (r.Phase == BlacksiteObjectivePhase.Loaded)
            {
                // The departure is a CUTOFF. While the transport is still on
                // the ground a loaded objective stays contestable - a player may take it out of
                // the hold, and the cart may be re-attached - but from the frame the hull commits
                // to leaving, "is it still inside the hold" is a question about a volume that is
                // climbing, and the only honest answer is the one the board already has. Asking it
                // anyway would drop the witness out of Loaded early in the departure, hand him back to
                // the world in mid-air, and break custody against an escort that no longer exists.
                if (Ship.IsDeparting) return;
                // A release that is still IN FLIGHT is not an object out
                // of the hold. The hold test measures the object's live transform, and between the
                // frame a carrier is granted the load and the frame the authored release reaches
                // the slot the object is in his hands, up to the gate's own 1.5 m plus the 1.25 m
                // loading reach away from the box. Reading that gap as contestation would close the
                // attempt and hand the record straight back - and the retained-crate delivery,
                // whose loader releases beside a box on the deck, would loop on it. The
                // release is host-authored, its target IS the slot, it is bounded by the
                // presentation's own 6 m/s and it ends the moment its carrier dies or is stunned,
                // after which this asks again. A player grab still wins immediately, on the term
                // that measures the player rather than the object.
                if (PlayerHeld(prop) || (cart != null && cart.IsAttached)
                    || (!BlacksiteCarryPresentation.IsReleasing(prop) && !CargoContains(r, obj.transform.position)))
                { CloseAttempt(r, BlacksiteAttemptOutcome.Interrupted, BlacksiteObjectiveCloseCause.Interrupted); r.Phase = BlacksiteObjectivePhase.Available; r.CarrierId = NoCarrier; r.Position = obj.transform.position; Records[index] = r; }
                return;
            }
            if (r.Phase == BlacksiteObjectivePhase.Carried)
            {
                var carrier = Soldier(r.CarrierId);
                // The witness's per-kind interruption term. The manifest OBSERVES
                // custody, it never decides it: the witness has already released him on a real
                // event (the knockdown, the stun, the escort's death) with a named cause on the
                // [UAT][Custody] line, so the board's only job is to notice that this member no
                // longer holds him and hand the record back. The cargo-threat term is the
                // Payload's alone; an escort in combat keeps his hold.
                bool custodyLost = witness != null && (carrier == null || !witness.IsEscortedBy(carrier));
                bool cargoThreat = carrier != null && carrier.HasImmediateCargoThreat
                    && r.Kind == BlacksiteObjectiveKind.Payload;
                if (custodyLost || BlacksiteObjectivePolicy.CarrierInterrupted(carrier != null, carrier != null && carrier.isEnemyDead, carrier != null && carrier.ReplicatedStunned, cargoThreat, PlayerHeld(prop)))
                {
                    Release(index, custodyLost || carrier == null || carrier.isEnemyDead ? BlacksiteReleaseCause.HolderLost
                        : carrier.ReplicatedStunned ? BlacksiteReleaseCause.Stunned : cargoThreat ? BlacksiteReleaseCause.Threat : BlacksiteReleaseCause.PlayerTook,
                        $"carrier interrupted (dead={carrier == null || carrier.isEnemyDead}, stunned={carrier != null && carrier.ReplicatedStunned}, combat={carrier != null && carrier.IsObjectiveCombatActive}, playerHeld={PlayerHeld(prop)}, custodyLost={custodyLost})");
                    return;
                }
                if (carrier.isOutside && TryStageOrLoad(index, r, carrier, prop, cart)) return;
                // A carried record's world IS its carrier's world, for every kind. The
                // record republishes the carrier's world and the object's point whenever the world
                // flips or the point has moved past BlacksiteArrivalPolicy.MinDestinationChange
                // 1.45 m - the navigator's own re-issue distance, so a carry costs the replication
                // traffic an Available record does. Republishing only for a witness would leave a
                // drive carried out of the facility reading "inside" for the whole carry, and the
                // escorts would alternate Infiltrate/Escort on that frozen world.
                bool carrierOutside = BlacksiteWorld.Outside(carrier);
                if (r.Outside != carrierOutside
                    || Vector3.Distance(r.Position, obj.transform.position) > BlacksiteArrivalPolicy.MinDestinationChange)
                { r.Outside = carrierOutside; r.Position = obj.transform.position; Records[index] = r; }
                // A witness is walked INSIDE the ship, never to the cargo loading
                // position, because there is nothing to load him into: the Carried-to-Loaded
                // transition is his escort's completed board crossing, not a staging
                // release at the container. Everything else on the carry leg is shared: the same
                // watermark, the same goal-identity restart at the world boundary.
                Vector3 carryTarget = r.Kind == BlacksiteObjectiveKind.Witness ? Ship.BoardingPosition : CargoDeliveryPoint(r);
                var carryPhase = carrier.IsWaitingForTraversal ? BlacksiteJobPhase.Waiting : carrier.isOutside && Vector3.Distance(carrier.transform.position, carryTarget) < 5f ? BlacksiteJobPhase.Load : BlacksiteJobPhase.Carry;
                // A cart stages on the ground beyond the drop; it stays Carried until it loads.
                // A coupled cart's carry goal is its leg's (the inside entrance approach, then the dock); a prop's
                // (or a cart with no leg) swaps outright at the world boundary, the inside entrance to the target. A
                // cart that let go publishes no leg: it is released below.
                bool coupled = cart != null && cart.TryFollowNpcServer(carrier);
                PayloadCartLeg leg = coupled ? CartLeg(r, cart) : default;
                Vector3 carryGoal = leg.Exists ? leg.Goal : !carrier.isOutside ? _mission.SquadDirector.InsideMainEntrance : carryTarget;
                // The cart's plan verdict is the carry lease's progress fact. A cart that
                // reports no plan lets its holder go this tick (no push pose without a plan); a pair
                // with a plan that does not move is the Push ledger's (AnswerStalledRecord).
                string refusal = coupled ? cart.NpcPlanRefusal : null;
                if (refusal != null) { Release(index, BlacksiteReleaseCause.PlanRefused, "cart has no plan, planRefusal=" + refusal); return; }
                bool observed = ObserveNow(r.ObjectId);
                if (observed) ObserveCarryJob(r, carrier, carryPhase, carryGoal);
                // A pair arrived at its crossing leg's approach whose crossing never starts is the carry job's to answer.
                if (observed && coupled && leg.Crosses && EndStalledApproach(index, r, carrier, cart, leg)) return;
                // The manifest observes the coupling; TryFollowNpcServer is false
                // only once the cart has actually let the pusher go, and the release names why.
                // This ship's magnet taking the cart off its carrier is no failed haul.
                if (cart != null && !coupled)
                    Release(index, cart.IsUsingBlacksiteMagnet(Ship.NetworkObjectId) ? BlacksiteReleaseCause.Delivered : cart.LastNpcReleaseCause,
                        "cart released this carrier", cart.LastNpcReleaseProven, blocker: cart.LastNpcReleaseBlocker);
                return;
            }
            // The other half of the measurement - an owed record no NPC hauler holds that
            // stands within the lift reach is Staged, whoever pushed it there.
            if (r.Phase == BlacksiteObjectivePhase.Available && WithinLiftReach(r, obj, out Vector3 reached))
            {
                r.Phase = BlacksiteObjectivePhase.Staged; r.CarrierId = NoCarrier; r.ContainerCargo = false;
                r.Position = reached; r.Outside = BlacksiteWorld.Outside(obj, r.Outside); Records[index] = r;
                BlacksiteDiagnostics.Log("Cargo", $"staged {r.Kind} object={r.ObjectId} within the ship's lift reach at {reached}.");
                return;
            }
            if (PlayerHeld(prop) || CrewSecured(prop) || (cart != null && cart.IsAttached))
            { if (r.Phase == BlacksiteObjectivePhase.Reserved) Release(index, BlacksiteReleaseCause.PlayerTook, "player or crew took it"); return; }
            // An unheld object's world is its own, through the one world function (the
            // cart's replicated flag, the witness's own isOutside, a prop's isInFactory).
            r.Position = obj.transform.position; r.Outside = BlacksiteWorld.Outside(obj, r.Outside);
            // A stuck record is never offered to a soldier again (SelectOperator), so one left
            // Available - a player moved it out of the lift reach (or back inside) and let go - is written off where it stands.
            if (r.Phase == BlacksiteObjectivePhase.Available && AnswerStuckCartAgain(index, r, cart)) return;
            if (r.Phase == BlacksiteObjectivePhase.Reserved)
            {
                var carrier = Soldier(r.CarrierId);
                // A guard - posted or called in to a report - cannot hold a reservation. Nor can
                // a witness whose agent went unbound after the board reserved him: one Interrupted close.
                if (carrier == null || carrier.isEnemyDead || ((carrier.IsShipGuard || GuardCalledIn(r.CarrierId)) && !r.ContainerCargo)
                    || (witness != null && witness.IsAgentUnbound)) { Records[index] = r; Release(index, BlacksiteReleaseCause.HolderLost, "holder lost"); return; }
                else if (HasPlayerResponse(carrier))
                {
                    _pickupAt.Remove(r.ObjectId);
                    return;
                }
                else if (ShouldTransfer(r, carrier)) { Records[index] = r; Release(index, BlacksiteReleaseCause.HolderLost, "reachable operator already in target world"); return; }
                else
                {
                    Vector3 approach;
                    HandleApproach handle = HandleApproach.Pose; bool approachValid;
                    if (cart != null) approachValid = (handle = TryHandleApproach(r, cart, carrier, out approach)) == HandleApproach.Pose;
                    else approachValid = TryPickupApproach(r, carrier, out approach);
                    if (!approachValid && carrier.isOutside == ObjectiveWorld(r) && Vector3.Distance(carrier.transform.position, r.Position) < 6f
                        && _pickupProbeFailures.TryGetValue(r.ObjectId, out int failedProbes) && failedProbes >= 3)
                    // A prop resolver refusing every ring is a placement fact: Interrupted, no mission
                    // withdrawal (WithdrawalCause has no probe arm). A cart charges no probe (EndStalledCartLease).
                    { Records[index] = r; Release(index, BlacksiteReleaseCause.ApproachRefused, "no reachable standing point after three bounded probes", localFailure: true); return; }
                    bool atAccess = TryAcquireOnDwellServer(ref r, carrier, obj, prop, cart, approach, approachValid);
                    // A lease's own progress fact ends it - a cart's anywhere on its walk, a prop's
                    // only once its holder has arrived and the pickup gate still refuses him (EndRefusedPickupLease).
                    if (r.Phase == BlacksiteObjectivePhase.Reserved && ObserveJob(r, carrier, approach, atAccess))
                    {
                        if (cart != null) EndStalledCartLease(index, ref r, handle);
                        else EndRefusedPickupLease(index, ref r, carrier, approach, approachValid, atAccess);
                    }
                }
            }
            Records[index] = r;
        }
        /// <summary>
        /// The dwell gate on the action's own access, and the acquisition that gate admits.
        ///
        /// A method of its own for the reason <c>TickWitnessRecordServer</c> is one: a non-empty
        /// NetworkList cannot be enumerated headlessly, so a fixture that wants to drive the REAL
        /// capture - rather than seed a captured state and call that proof - has to be able to
        /// hand this a record of its own. Returns whether the operator stands in the action's
        /// access this tick, which is what the job observer reports; <paramref name="record"/>
        /// becomes Carried only once the sustained dwell has run AND the real acquisition
        /// succeeded.
        ///
        /// The gate is the action's own, measured from the action's anchor - the
        /// cart's production attach test, not a nearby destination. Dwell may not accumulate
        /// while the operator is still travelling or turned away from it.
        ///
        /// The witness's gate is the ACTION's own, exactly as the cart's is:
        /// BlacksiteCustodyPolicy.CanBegin measures body to body against the fixed
        /// CustodyTakeDistance 1.2, so the board's dwell has to be measured against the same
        /// thing and not against the 0.80 m item reach it would otherwise use. The measurement is
        /// to his live transform, never to the published approach point, because he walks: an
        /// approach point a second old is a place he has left. Facing is not part of it - a man
        /// is taken from behind as readily as from in front.
        ///
        /// Neither is the operator's own GROUND SPEED, which is
        /// the term that would make a moving witness uncapturable. IsSettledForInteraction asks "is
        /// this body still travelling toward the thing it is about to operate", and it answers
        /// that by reading the agent's absolute velocity against 0.35 m/s. For a prop, a cart or
        /// a crate - things that do not move - absolute velocity IS the velocity relative to the
        /// thing, so the term is exactly right and every one of those kinds keeps it unchanged.
        /// For a man walking at about 1.7 m/s it is a contradiction: the only escort who can be
        /// inside a 1.2 m body gate on him is one matching his pace, and that escort's agent is
        /// never under 0.35.
        ///
        /// What replaces it for a witness is not nothing; it is the DWELL, which is the same
        /// question asked about the pair instead of about one body. The 1.1 s clock below is
        /// removed on any tick the gate fails, so it only ever completes when the escort has held
        /// himself inside the 1.2 m body gate, in the same world, out of combat, with an
        /// unobstructed line to the body, continuously, for 1.1 s. An escort sprinting past a
        /// standing witness holds that for 0.34 s and is refused; an escort who lets a walking
        /// witness open the gap resets it on the tick the gap opens; an escort who paces him is
        /// doing precisely the thing the escort is for. Nothing else is relaxed: the range, the
        /// world, the combat term, the real line of sight in HasPhysicalAccess and the custody
        /// policy's own re-check inside TryBeginCustodyServer all still have to pass, so capture
        /// stays neither remote nor instantaneous.
        /// </summary>
        private bool TryAcquireOnDwellServer(ref BlacksiteObjectiveSnapshot record, BlacksiteSoldierAI carrier,
            NetworkObject obj, GrabbableObject prop, PayloadCartController cart, Vector3 approach, bool approachValid)
        {
            bool witnessTake = record.Kind == BlacksiteObjectiveKind.Witness;
            bool atAccess = !carrier.IsObjectiveCombatActive && approachValid && carrier.isOutside == ObjectiveWorld(record)
                && (cart != null
                    ? cart.IsWithinNpcAttachDistance(carrier.transform.position) && carrier.IsFacing(cart.transform.position, 45f)
                    : witnessTake
                    ? Vector3.Distance(carrier.transform.position, obj.transform.position) <= BlacksiteCustodySettings.CustodyTakeDistance
                    : Vector3.Distance(carrier.transform.position, approach) < PickupReachDistance)
                && (witnessTake || carrier.IsSettledForInteraction)
                && HasPhysicalAccess(record, prop, carrier);
            if (!atAccess) { _pickupAt.Remove(record.ObjectId); return false; }
            if (!_pickupAt.TryGetValue(record.ObjectId, out var dwell) || dwell.Carrier != carrier.NetworkObjectId)
            { _pickupAt[record.ObjectId] = (carrier.NetworkObjectId, Time.time + 1.1f); return true; }
            if (Time.time < dwell.Ready || !Acquire(record, carrier, prop, cart)) return true;
            // Acquisition completes the pickup attempt. It does not clear the
            // objective's failure history - only haul progress does (ObserveCarryJob, CompleteHaul).
            // The carry to the rendezvous is a different goal, so it opens its own attempt for
            // the same member rather than reusing the pickup clock.
            CloseAttempt(record, BlacksiteAttemptOutcome.Completed, BlacksiteObjectiveCloseCause.Completed);
            BeginAttempt(record, carrier.NetworkObjectId);
            BlacksiteDiagnostics.Log("Objective", $"acquired {record.Kind} object={record.ObjectId}, member={carrier.MemberIndex}.");
            // The taker reports it. The drive already speaks DriveAcquired from
            // BlacksiteSquadDirector.UpdateVoiceDriveState.
            if (record.Kind == BlacksiteObjectiveKind.Witness) carrier.AnnounceWitnessTaken();
            else if (record.Kind != BlacksiteObjectiveKind.ShadowDrive) carrier.AnnounceObjectiveTaken();
            record.Phase = BlacksiteObjectivePhase.Carried; record.Acquired = true;
            _pickupAt.Remove(record.ObjectId);
            return true;
        }
        private bool HasPhysicalAccess(BlacksiteObjectiveSnapshot r, GrabbableObject prop, BlacksiteSoldierAI carrier)
        {
            if (carrier.isOutside != ObjectiveWorld(r)) return PickupRejected(r, "different world space", carrier);
            // An egg is never picked up, whatever put it in the manifest.
            if (ProtectedEggPickup(r, prop, carrier)) return false;
            var target = Resolve(r.ObjectId);
            if (target == null) return PickupRejected(r, "object missing", carrier);
            ShadowRaidCargoCrate cache = null;
            if (r.Kind == BlacksiteObjectiveKind.ShadowDrive)
            {
                var container = BreachContainerController.FindByNetworkId(_mission.ExpectedTargetNetworkId);
                cache = Resolve(_mission.SecondaryTargetNetworkId)?.GetComponent<ShadowRaidCargoCrate>();
                if ((container != null && !container.IsOpen) || (cache != null && !cache.Opened))
                    return PickupRejected(r, "container or cache closed", carrier);
            }
            // The reach and sightline are the one pickup line the open ring also measures its
            // candidates with, so the ring publishes only points this gate can admit.
            int mask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
            string line = BlacksiteObjectiveApproach.PickupLineRefusal(carrier.transform.position, target.transform, carrier.transform,
                cache != null && cache.Opened ? cache.transform : null, mask);
            if (line != null) return PickupRejected(r, line, carrier);
            // Witness is admitted EXPLICITLY rather than by the prop == null accident.
            // A witness would pass the first term because he carries no GrabbableObject, and a
            // rule that only works because a component happens to be missing is one component away
            // from breaking. Everything above this line still applies to him unchanged, and it is
            // the part that matters: the same-world test, the 2.2 m reach and the line of sight
            // from the escort's chest to his body are exactly the checks "can this man be taken"
            // needs, and a wall between the two bodies refuses custody the same way it refuses a
            // pickup.
            return prop == null || prop.grabbable
                || r.Kind == BlacksiteObjectiveKind.Witness
                || PickupRejected(r, "item not grabbable", carrier);
        }
        private bool Acquire(BlacksiteObjectiveSnapshot r, BlacksiteSoldierAI carrier, GrabbableObject prop, PayloadCartController cart)
        {
            // A witness is taken into CUSTODY, not into a pair of hands.
            // TryBeginCustodyServer is the whole acquisition and it re-checks its own gate (the
            // take distance, both bodies alive and standing, the 15 s re-take backoff), so a
            // refusal here is a refusal the custody policy made and the board simply keeps the
            // reservation and tries again on the next dwell.
            //
            // It deliberately sits BEFORE PrepareHandsForCargo. That call exists to empty a
            // carrier's hands for a prop, and there is no prop: an escort marching a prisoner out
            // of a facility the crew is in keeps his weapon (and his hold while he uses it).
            if (r.Kind == BlacksiteObjectiveKind.Witness)
            {
                var witness = WitnessOf(r);
                return witness != null && witness.TryBeginCustodyServer(carrier);
            }
            if (!carrier.PrepareHandsForCargo()) return false;
            if (cart != null) { CartLeg(r, cart); return cart.TryAttachNpcServer(carrier); } // the attach pre-aims along the leg
            if (prop == null || PlayerHeld(prop) || CrewSecured(prop)) return false;
            if (r.Kind == BlacksiteObjectiveKind.ShadowDrive) return prop.GetComponent<BreachHardDriveItem>().SetSoldierCarrierServer(carrier, "objective reservation acquired");
            if (r.Kind == BlacksiteObjectiveKind.Apparatus) _mission.DisconnectApparatusServer(r.ObjectId);
            carrier.PlayWorldInteractionGesture(); return true;
        }
        /// <summary>
        /// A member who is fighting for his own footing is not a candidate for an attempt.
        ///
        /// The reservation filter excludes the ship guard, a called-in guard, a withdrawing
        /// member, an objective fight, a stun, a boarded member and a player response; this adds the
        /// two states in which the member's own body is not his to command:
        /// Hazard (he is walking out of a slime footprint) and capture (a vanilla monster has him
        /// in a special animation). Reserving to one of those spends an attempt and its whole travel
        /// budget on a member who cannot start walking until the state ends. The member is not
        /// blacklisted: he is simply not free THIS dwell, exactly like the other terms.
        /// </summary>
        private static bool IsOccupiedByOwnSurvival(BlacksiteSoldierAI soldier)
            => soldier == null
                || soldier.SelectedBehaviour == BlacksiteBehaviour.Evade
                || BlacksiteVanillaMonsters.VictimCaptured(soldier);

        private void AssignReservations()
        {
            // A stranded member is handed no work. After the recall a withdrawing one hauls owed cargo.
            var free = _freeOperators;
            free.Clear();
            foreach (var member in _members)
                if (!member.IsShipGuard && !GuardCalledIn(member.NetworkObjectId) && (Returning || !member.IsRaidWithdrawing)
                    && !member.IsObjectiveCombatActive && !member.ReplicatedStunned && !member.HasBoardedShip
                    && !HasPlayerResponse(member) && !IsOccupiedByOwnSurvival(member) && !member.Navigator.IsStranded)
                    free.Add(member);
            for (int i = 0; i < Records.Count; i++)
            {
                ulong carrier = Records[i].CarrierId;
                if (carrier == NoCarrier) continue;
                for (int j = free.Count - 1; j >= 0; j--)
                    if (free[j].NetworkObjectId == carrier) free.RemoveAt(j);
            }
            // The board holds the primary's holder only. While it is held the one escort
            // (!Sweeps) takes no salvage and every other free raider reserves his own in the same pass.
            BlacksiteResourceBroker broker = Broker;
            bool primaryHeld = PrimaryHeld, primaryWaits = false;
            if (primaryHeld)
            {
                for (int i = free.Count - 1; i >= 0; i--)
                    if (!Sweeps(free[i])) free.RemoveAt(i);
            }
            else if (!Returning) for (int i = 0; i < Records.Count; i++) primaryWaits |= ReArms(Records[i].Kind) && Records[i].Phase == BlacksiteObjectivePhase.Available;
            for (int i = 0; i < Records.Count && free.Count > 0; i++)
            {
                var r = Records[i]; if (r.Kind == BlacksiteObjectiveKind.Loot || r.Phase != BlacksiteObjectivePhase.Available) continue;
                if (primaryHeld && ReArms(r.Kind)) continue; // capacity one: no second mission objective while one is held
                if (primaryWaits && r.Kind == BlacksiteObjectiveKind.Salvage) continue; // a released primary keeps its holder and escort free for its retry
                // After the recall the board reserves only owed cargo (outside, not aboard);
                // a staged record is never Available, so it is the lift's, not a hauler's.
                if (Returning && !CargoOwed(r)) continue;
                if (_retryAt.TryGetValue(r.ObjectId, out float retry) && Time.time < retry) continue;
                var obj = Resolve(r.ObjectId); var prop = obj != null ? obj.GetComponent<GrabbableObject>() : null;
                // An unbound witness (no navmesh at his release) is offered to nobody, silently,
                // until his own retry binds him (event=bound, bound=True).
                if (obj != null && r.Kind == BlacksiteObjectiveKind.Witness && (obj.GetComponent<WhistleblowerEnemyAI>()?.IsAgentUnbound ?? false)) continue;
                if (!BlacksiteObjectivePolicy.CanReserve(r.Phase == BlacksiteObjectivePhase.Available, obj != null, PlayerHeld(prop), CrewSecured(prop), obj != null && (obj.GetComponent<PayloadCartController>()?.IsAttached ?? false), true)) continue;
                var s = SelectOperator(r, free);
                if (s == null) continue;
                free.Remove(s);
                // The RECORD stays the claim and stays on the wire -
                // CarrierId and Phase are serialized fields of a NetworkList, and moving them off
                // it is forbidden. The broker lease is a host-side shadow granted in the same
                // statement, so the two can never be created apart. The board is taken by the
                // SELECTED operator, which is why it is requested here and not before the loop:
                // before the loop there is no holder to name.
                r.CarrierId = s.NetworkObjectId; r.Phase = BlacksiteObjectivePhase.Reserved; Records[i] = r;
                BlacksiteBrokerVerdict claim = broker != null
                    ? broker.Request(BlacksiteResourceKey.Objective(r.ObjectId), s.NetworkObjectId, Time.time, "carrier")
                    : default;
                if (broker != null && ReArms(r.Kind))
                    broker.Request(BlacksiteResourceKey.ObjectiveBoard(), s.NetworkObjectId, Time.time, "carrier of " + r.Kind);
                BeginAttempt(r, s.NetworkObjectId);
                BlacksiteDiagnostics.Log("Objective", $"reserved {r.Kind} object={r.ObjectId}, member={s.MemberIndex}, attempt={_jobs[r.ObjectId].Generation}, outside={r.Outside}, point={r.Position}"
                    // Appended at the END, so every key score.ps1
                    // already parses keeps its name and its position.
                    + $", expiresIn={claim.Lease.ExpiresIn(Time.time):0.00}"
                    // And WHERE the operator was standing when the board picked him, on the
                    // same line and last, so "the ring was never resolved from the ship" is one
                    // grep against the reservation rather than an inference from missing lines.
                    + $", operatorOutside={s.isOutside}.");
                if (ReArms(r.Kind)) break;
            }
            free.Clear();
        }
        /// <summary>A mission objective (ReArms) is Reserved or Carried.</summary>
        internal bool PrimaryHeld
        {
            get
            {
                for (int i = 0; i < Records.Count; i++)
                    if (ReArms(Records[i].Kind) && (Records[i].Phase == BlacksiteObjectivePhase.Reserved || Records[i].Phase == BlacksiteObjectivePhase.Carried)) return true;
                return false;
            }
        }
        private bool EscortCandidate(BlacksiteSoldierAI s)
            => s != null && !s.isEnemyDead && !s.IsRifleGuard && !s.IsRaidWithdrawing
                && !s.HasBoardedShip && !s.Navigator.IsStranded && !HoldsAnyRecord(s.NetworkObjectId);
        /// <summary>A record-less member sweeps while a primary is held unless he is its one escort, the first eligible record-less raider by (MemberIndex, NetworkObjectId), read live.</summary>
        internal bool Sweeps(BlacksiteSoldierAI soldier)
        {
            if (!PrimaryHeld || HoldsAnyRecord(soldier.NetworkObjectId)) return false;
            for (int i = 0; i < _members.Count; i++)
            {
                var other = _members[i];
                if (other == soldier || !EscortCandidate(other)) continue;
                if (other.MemberIndex < soldier.MemberIndex || other.MemberIndex == soldier.MemberIndex && other.NetworkObjectId < soldier.NetworkObjectId) return true;
            }
            return false;
        }
        /// <summary>A record holder or the one escort while a primary is held.</summary>
        internal bool HasOwnJob(BlacksiteSoldierAI s) => PrimaryHeld && !Sweeps(s);
        /// <summary>
        /// Which world the objective behind this record is in, on the host. A Carried
        /// record with a live carrier is in its carrier's world (the record republishes it, but only
        /// on the next Refresh); every other record is in the world it last published
        /// (<see cref="BlacksiteMissionWorld.ObjectiveOutside"/>). The one answer every host reader
        /// asking "which world is the objective in" uses.
        /// </summary>
        internal bool ObjectiveWorld(in BlacksiteObjectiveSnapshot record)
        {
            var carrier = record.Phase == BlacksiteObjectivePhase.Carried ? Soldier(record.CarrierId) : null;
            bool live = carrier != null && !carrier.isEnemyDead;
            return BlacksiteMissionWorld.ObjectiveOutside(record.Phase, live, live && BlacksiteWorld.Outside(carrier), record.Outside);
        }
        /// <summary>
        /// The ONE answer to "does this member intend to be inside the facility".
        /// The entrance gate (<c>BlacksiteSquadPlanner.AdmitsWorldCrossing</c>), <c>ResolveIntent</c>,
        /// <c>PlanDutyOrder</c> and <c>MemberRequiresInteriorTraversal</c> all read it. Duty facts
        /// first: the recall and a withdrawal go out, a carrier takes its load to the ship, a
        /// called-in guard goes to the report's world, a ship guard stays out, and a holder goes to its
        /// record. Every other member works in the mission world, which is the primary focus
        /// objective's world (<c>TryFocusRecord</c>, <see cref="ObjectiveWorld"/>) and, with no
        /// objective, the baton raiders' inside clear.
        /// </summary>
        internal bool RequiresInterior(BlacksiteSoldierAI soldier)
        {
            if (Returning || soldier.IsRaidWithdrawing || IsCarrier(soldier.NetworkObjectId)) return false;
            // _backupOutside is the REPORT's world (a memo), which is where a called-in guard goes.
            if (GuardCalledIn(soldier.NetworkObjectId)) return !_backupOutside;
            if (soldier.IsShipGuard) return false;
            for (int i = 0; i < Records.Count; i++) if (Records[i].CarrierId == soldier.NetworkObjectId) return !ObjectiveWorld(Records[i]);
            bool hasFocus = TryFocusRecord(out var focus, out _);
            return BlacksiteMissionWorld.Interior(hasFocus, hasFocus && ObjectiveWorld(focus), soldier.UsesBaton);
        }
        // External interruptions only: a casualty, a stun, a cargo threat or a departing transport, never a squad failure.
        // The two production callers are BlacksiteSoldierAI (its own casualty, stun or threat)
        // and MoonEscalationState (a transport departing without its carrier). Each names its cause.
        internal void DropCarrier(BlacksiteSoldierAI soldier, BlacksiteReleaseCause cause, string reason)
        { int i = FindCarrier(soldier.NetworkObjectId); if (i >= 0) Release(i, cause, reason); }
        /// <summary>
        /// The manifest's reason for letting go of a witness, in the custody vocabulary.
        /// Only the two facts about the escort that custody itself names are mapped; anything
        /// else is the BOARD deciding, which is what Cleanup is for. alreadyReleased is the case
        /// where the witness let go first (a knockdown, his own death): the cause is
        /// already on the [UAT][Custody] line the witness wrote, and Release's guard means nothing is passed on
        /// at all, so the value is only a placeholder.
        /// </summary>
        private static BlacksiteCustodyBreak CustodyCauseFor(BlacksiteSoldierAI carrier, bool alreadyReleased)
        {
            if (alreadyReleased) return BlacksiteCustodyBreak.Cleanup;
            if (carrier == null || carrier.isEnemyDead) return BlacksiteCustodyBreak.EscortDead;
            if (carrier.ReplicatedStunned) return BlacksiteCustodyBreak.EscortStunned;
            return BlacksiteCustodyBreak.Cleanup;
        }
        /// <summary>
        /// THE door out of a hold - every exit from a Reserved or Carried record (and a Loaded one at mission
        /// cleanup) names its <see cref="BlacksiteReleaseCause"/> here, once. <see cref="BlacksiteObjectivePolicy.DecideRelease"/>
        /// decides and this applies: the custody or the carry ends (a witness is released, a cart lets its pusher go, a prop
        /// is put down at <paramref name="dropAt"/> or the reachable point at the holder's feet), the attempt closes, the
        /// record is written, and one PAYLOAD_RELEASE Info line names a cart's release whatever the UAT mute.
        /// <paramref name="routeProven"/>: a cart proof the caller already has, and <paramref name="blocker"/> what refused it.
        /// <paramref name="localFailure"/>: the Reserved close charges the local approach attempt.
        /// <paramref name="settled"/>: Delivered's result, Staged or Loaded; Available while a ship device holds the cart.
        /// Callers holding a changed copy write it back first.
        /// </summary>
        private void Release(int index, BlacksiteReleaseCause cause, string detail, bool? routeProven = null, bool localFailure = false,
            Vector3? dropAt = null, BlacksiteObjectivePhase settled = BlacksiteObjectivePhase.Available, PayloadCartBlocker blocker = default)
        {
            var r = Records[index]; var obj = Resolve(r.ObjectId);
            bool reserved = r.Phase == BlacksiteObjectivePhase.Reserved;
            var holder = Soldier(r.CarrierId); var witness = WitnessOf(r);
            var cart = obj != null ? obj.GetComponent<PayloadCartController>() : null;
            _jobs.TryGetValue(r.ObjectId, out var job);
            int generation = job != null ? job.Generation : 0;
            bool wasOpen = job != null && job.AttemptOpen;
            Vector3 point = obj != null ? obj.transform.position : r.Position;
            // Read while the record is still held. A holder in the other world never reached the objective,
            // so his close says nothing about it.
            bool holderInWorld = holder != null && !holder.isEnemyDead && holder.isOutside == ObjectiveWorld(r);
            int attempts = 0; BlacksiteRouteVerdict holderRoute = default; Vector3? standing = null, failedStand = null;
            if (reserved)
            {
                attempts = _pickupFailures.TryGetValue(r.ObjectId, out int previous) ? previous : 0;
                if (localFailure) attempts++;
                if (_pickupProbeFailures.TryGetValue(r.ObjectId, out int probes) && probes >= 3) attempts = 3;
                _pickupFailures[r.ObjectId] = attempts;
                // The unreachable rule asks the traveller's own route, before the
                // close so its verdict can charge it. Loot and container cargo are excluded: nothing re-arms for loot, and a
                // container record's closes are the loading attempt's.
                if (holderInWorld && BlacksiteObjectivePolicy.JudgesHolderReach(cause) && r.Kind != BlacksiteObjectiveKind.Loot && !r.ContainerCargo)
                    holderRoute = HolderReach(r, holder, out standing);
                // A holder released NoProgress while his job last observed him local to the published point (Approach or
                // Interact; a stall in Travel is a verdict on the route, not the point) failed AT it, and the round's
                // history keeps it so both rings avoid it while any other admissible candidate exists (FailedStandMetres);
                // it is re-published only as the ring's last admissible point, and a stall there again closes Failed, so
                // the six-failure history bounds it. The one writer, before ClearAttemptState drops the point:
                // EndRefusedPickupLease's release passes here too. A cart's handle and a witness's body are not standing points.
                if (cause == BlacksiteReleaseCause.NoProgress && wasOpen && r.Kind != BlacksiteObjectiveKind.Payload && r.Kind != BlacksiteObjectiveKind.Witness
                    && (job.Phase == BlacksiteJobPhase.Approach || job.Phase == BlacksiteJobPhase.Interact)
                    && _pickupApproaches.TryGetValue(r.ObjectId, out Vector3 stand))
                { Attempts(r.ObjectId).NoteFailedStand(stand.x, stand.y, stand.z); failedStand = stand; }
            }
            else if (witness != null)
            {
                // An escorted man is RELEASED, not dropped: custody ends with a cause on the witness's own [UAT][Custody]
                // line. IsInCustody is the recursion guard - a break the witness originated has already been logged.
                if (witness.IsInCustody)
                    witness.ReleaseCustodyServer(CustodyCauseFor(holder, holder == null || !witness.IsEscortedBy(holder)), generation);
            }
            else
            {
                // The caller's blocker goes to the cart too, so its `cart released` line names what this one does.
                if (cart != null && cart.ReleaseNpcPusherServer(cause, blocker) is bool proof) { routeProven = proof; blocker = cart.LastNpcReleaseBlocker; }
                point = dropAt ?? BlacksiteDriveCarrier.ResolveReachableDropPoint(holder != null ? holder.transform.position : point);
                var drive = obj != null ? obj.GetComponent<BreachHardDriveItem>() : null;
                if (drive != null) drive.DropFromSoldierServer(point, detail);
                BlacksiteCarryPresentation.BeginRelease(obj != null ? obj.GetComponent<GrabbableObject>() : null, point);
            }
            Vector3 pose = cart != null ? cart.transform.position : point;
            var history = Attempts(r.ObjectId);
            bool lift = ShipCanLift(cart, out bool outside);
            var d = BlacksiteObjectivePolicy.DecideRelease(cause, history, Time.time, reserved, wasOpen, ReArms(r.Kind), routeProven, blocker.Kind,
                pose.x, pose.y, pose.z, PayloadCartController.NpcStuckSamePoseMetres, outside, lift, holderInWorld, holderRoute.Reach,
                attempts, cause == BlacksiteReleaseCause.ApproachRefused ? ProbeBackoff(r.ObjectId) : null);
            // The decision closed the history; the attempt is finished and cleared before the record is assignable again.
            if (wasOpen) job.Finish(d.Outcome == BlacksiteAttemptOutcome.Completed);
            ClearAttemptState(r.ObjectId);
            r.Phase = BlacksiteObjectivePolicy.AvailabilityAfter(d.Withdrawal) == BlacksiteObjectiveAvailability.Unavailable
                ? BlacksiteObjectivePhase.Unavailable : cause == BlacksiteReleaseCause.Delivered ? settled : BlacksiteObjectivePhase.Available;
            r.CarrierId = NoCarrier;
            // A released witness's world is his own; every other kind lands in its former carrier's
            // world, and a record with no carrier (a Loaded one at cleanup) keeps its own.
            if (!reserved)
            {
                r.Position = point;
                r.Outside = witness != null ? BlacksiteWorld.Outside(witness) : holder != null ? BlacksiteWorld.Outside(holder) : r.Outside;
            }
            Records[index] = r;
            if (float.IsNaN(d.RetryAt)) _retryAt.Remove(r.ObjectId); else _retryAt[r.ObjectId] = d.RetryAt;
            string member = holder != null ? holder.MemberIndex.ToString() : BlacksiteDiagnosticFormat.None;
            BlacksiteDiagnostics.Log("Job", $"object={r.ObjectId}, owner={member}, reason={detail}, cause={cause}, attempt={generation}"
                + $", outcome={d.Outcome}, terminal={(job != null ? job.Result : BlacksiteJobResult.Invalidated)}, localAttempts={attempts}"
                + $", objectiveFailures={history.Failures}/{BlacksiteObjectiveAttempts.MaxFailures}, result={r.Phase}"
                + $", withdrawal={BlacksiteObjectivePolicy.WithdrawalToken(d.Withdrawal)}, stuck={history.StuckToken}"
                + $", failedStand={(failedStand.HasValue ? BlacksiteDiagnosticFormat.V(failedStand.Value) : BlacksiteDiagnosticFormat.None)}"
                + (history.Exhausted ? $"; attempt budget exhausted after {history.Failures} failed attempts, record now {r.Phase}." : "."));
            if (wasOpen || reserved) LogObjectiveClosed(r, holder, job, generation, d.Outcome, d.CloseCause, history, holderRoute, d.Withdrawal);
            if (r.Kind == BlacksiteObjectiveKind.Payload)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] PAYLOAD_RELEASE cart={r.ObjectId} holder={member} cause={cause} -> {r.Phase}"
                    + $" pose={pose.x:0.0},{pose.y:0.0},{pose.z:0.0} carried={(job != null ? Time.time - job.AssignedAt : 0f):0.0} blocker={blocker}");
            if (cart != null) LogStuckCartAnswer(r, cart, d.Stuck);
            if (!reserved) ReconcileDriveCarriers();
            WriteOffWithdrawn(r, d.Withdrawal);
            // The escalation runs after the line that explains it, so the log reads close then escalation.
            if (holderRoute.Reach != BlacksiteRouteReach.Reachable) EscalateUnreachable(r, job, holder, holderRoute, standing);
        }
        internal void LateUpdateReplica()
        {
            if (Ship == null) return;
            // The hull's own rule, read once per frame from its replicated phase and hide instant and the
            // crate's replicated cable phase - never the hull's applied flag - so this pass does not wait on the hull's
            // Update, and a late joiner's first pass already hides cargo riding a hull that spawned hidden.
            var crate = Ship.CargoContainer;
            bool hullHidden = Ship.HullHidden, crateOpen = crate != null && crate.Opened;
            bool crateRidesHull = crate != null && !BlacksiteCablePhase.OnMoon(Ship.CargoMotion);
            foreach (var r in Records)
            {
                // The replica has nothing to do for a witness, and the skip is
                // explicit rather than left to the prop == null continue below. He is an AGENT:
                // he holds his own transform, his pose comes from the replicated
                // currentBehaviourStateIndex, and there is no mesh to toggle, no anchor to parent
                // to and no cargo slot to place him in. Ship.CargoAnchor(slot, kind) has no name
                // for Witness and must never be reached for one; this line is why it cannot be.
                //
                // He IS a passenger while his record is Loaded, and that is
                // owned entirely by the transport - the seat is authored by the host into the
                // ship's replicated passenger list and applied on every peer by
                // BlacksiteShipController.ApplyPassengers. Nothing about it belongs here: a
                // client deriving his seat from the phase and his own interpolated position is
                // exactly the error an authored seat exists to remove.
                if (r.Kind == BlacksiteObjectiveKind.Witness) continue;
                var obj = Resolve(r.ObjectId); if (obj == null) continue;
                var cart = obj.GetComponent<PayloadCartController>();
                if (cart != null && r.Phase == BlacksiteObjectivePhase.Loaded && !cart.IsAttached && !cart.IsNpcAttached)
                { if (_mission.IsServer && !cart.IsOnBlacksiteMagnet(Ship.NetworkObjectId)) cart.transform.SetPositionAndRotation(Ship.transform.TransformPoint(r.CargoLocalPosition), Ship.transform.rotation * Quaternion.Euler(0, r.CargoLocalYaw, 0)); continue; }
                var prop = obj.GetComponent<GrabbableObject>(); if (prop == null) continue;
                // The vanilla radar icon rides the hidden hull with the meshes below; a closed crate on the moon does not.
                ApplyRadarIcon(r.ObjectId, prop, BlacksiteObjectivePolicy.CargoRidesHiddenHull(r.Phase == BlacksiteObjectivePhase.Loaded,
                    r.ContainerCargo, crateRidesHull, hullHidden) && !PlayerHeld(prop));
                if(r.Acquired && prop is LungProp apparatus) apparatus.isLungDocked=false;
                bool changed = !_applied.TryGetValue(r.ObjectId, out var previous) || previous != r.Phase;
                if (r.Phase == BlacksiteObjectivePhase.Carried || r.Phase == BlacksiteObjectivePhase.Loaded)
                {
                    if (PlayerHeld(prop)) continue;
                    var carrier = Soldier(r.CarrierId); Transform anchor = r.Phase == BlacksiteObjectivePhase.Loaded ? (r.ContainerCargo ? Ship.ContainerSlot(r.Slot) : Ship.CargoAnchor(r.Slot, r.Kind)) : carrier?.ItemCarryHolder;
                    if (anchor == null) continue;
                    if (changed) { prop.EnablePhysics(r.Phase == BlacksiteObjectivePhase.Loaded); if (prop.propBody != null) prop.propBody.isKinematic = true; }
                    prop.parentObject = anchor; prop.isHeldByEnemy = r.Phase == BlacksiteObjectivePhase.Carried; prop.grabbable = r.Phase == BlacksiteObjectivePhase.Loaded && (!r.ContainerCargo || (Ship.CargoContainer != null && Ship.CargoContainer.Opened));
                    // The desired mesh state is computed every frame, the vanilla
                    // toggle is called only when the answer is not already applied: on a phase
                    // change, on a carrier or anchor change (the anchor's instance id covers both,
                    // because a Carried record's anchor IS its carrier's hand), when the answer
                    // itself flips, and on the MeshReconcileSeconds sweep.
                    // Also while the record rides a hidden hull (its rack, or a crate on its deck or rope).
                    bool meshEnabled = BlacksiteObjectivePolicy.CargoMeshDrawn(r.Phase == BlacksiteObjectivePhase.Loaded, r.ContainerCargo,
                        crateOpen, crateRidesHull, hullHidden);
                    int meshAnchor = anchor.GetInstanceID();
                    if (changed || !_meshApplied.TryGetValue(r.ObjectId, out var meshState)
                        || meshState.Enabled != meshEnabled || meshState.Anchor != meshAnchor || Time.time >= meshState.ReconcileAt)
                    {
                        prop.EnableItemMeshes(meshEnabled);
                        _meshApplied[r.ObjectId] = new MeshApplication(meshEnabled, meshAnchor, Time.time + MeshReconcileSeconds);
                        if (BlacksiteDiagnostics.Enabled) MeshToggleCallsForDiagnostics++;
                    }
                    // The replicated record's world, never the carrier's isOutside, which is
                    // host-local and reads its default on every client. A carried record republishes
                    // its carrier's world, and a loaded one is aboard (outside).
                    prop.isInShipRoom = false; prop.isInElevator = false; prop.isInFactory = !r.Outside;
                    if (r.Phase == BlacksiteObjectivePhase.Carried) BlacksiteCarryPresentation.Bind(prop, anchor);
                    else
                    {
                        if (changed && previous == BlacksiteObjectivePhase.Carried) BlacksiteCarryPresentation.BeginRelease(prop, anchor.position);
                        if (!BlacksiteCarryPresentation.IsReleasing(prop)) prop.transform.SetPositionAndRotation(anchor.position, anchor.rotation);
                    }
                    prop.hasHitGround = true; prop.reachedFloorTarget = true;
                }
                else if (changed && (r.Phase == BlacksiteObjectivePhase.Staged || previous == BlacksiteObjectivePhase.Carried || previous == BlacksiteObjectivePhase.Loaded) && !PlayerHeld(prop))
                {
                    // The release keeps its unconditional call, which is already
                    // inside `changed`; the record is written so the map never claims a state the
                    // meshes are not in.
                    prop.parentObject = null; prop.isHeldByEnemy = false; prop.grabbable = true; prop.EnableItemMeshes(true); prop.EnablePhysics(true); prop.transform.position = r.Position;
                    _meshApplied[r.ObjectId] = new MeshApplication(true, 0, Time.time + MeshReconcileSeconds);
                    if (BlacksiteDiagnostics.Enabled) MeshToggleCallsForDiagnostics++;
                    prop.isInFactory = !r.Outside; prop.hasHitGround = false; prop.reachedFloorTarget = false; prop.fallTime = 0;
                    var parent = prop.transform.parent; prop.startFallingPosition = parent != null ? parent.InverseTransformPoint(r.Position) : r.Position; prop.targetFloorPosition = prop.startFallingPosition;
                    BlacksiteCarryPresentation.BeginRelease(prop, r.Position);
                }
                _applied[r.ObjectId] = r.Phase;
            }
        }
        /// <summary>
        /// Hides the vanilla radar icon of an item riding a hidden hull on this peer (every input is
        /// replicated, so a late joiner hides it on its first pass after vanilla Start made it), and shows the icon this
        /// pass hid again when the hull shows, the record leaves its rack or the hull, or a player holds it. Vanilla
        /// makes the icon in GrabbableObject.Start, moves it in LateUpdate and destroys it, and never deactivates it,
        /// so an icon that is already inactive is someone else's and is left alone. One SetActive per transition.
        /// </summary>
        private void ApplyRadarIcon(ulong objectId, GrabbableObject prop, bool hide)
        {
            if (!hide && _radarIconsHidden.Count == 0) return;
            Transform icon = prop.radarIcon;
            if (_radarIconsHidden.TryGetValue(objectId, out Transform hidden))
            {
                if (hide && ReferenceEquals(hidden, icon)) return;
                if (hidden != null) hidden.gameObject.SetActive(true);
                _radarIconsHidden.Remove(objectId);
            }
            if (!hide || icon == null || !icon.gameObject.activeSelf) return;
            icon.gameObject.SetActive(false);
            _radarIconsHidden[objectId] = icon;
        }
        /// <summary>The mission is going away (despawn or teardown, every peer): every icon this replica hid
        /// is shown again, and only those.</summary>
        internal void ShowHiddenRadarIcons()
        {
            foreach (var icon in _radarIconsHidden.Values) if (icon != null) icon.gameObject.SetActive(true);
            _radarIconsHidden.Clear();
        }
        internal void ConfirmDepartureServer()
        {
            if (!_mission.IsServer || _departureConfirmed) return; _departureConfirmed = true;
            // Departure is terminal for every open attempt; loaded and staged cargo closes as done.
            foreach (var r in Snapshots)
            {
                bool done = r.Phase == BlacksiteObjectivePhase.Loaded || r.Phase == BlacksiteObjectivePhase.Staged;
                if (done) CompleteHaul(r);
                else CloseAttempt(r, BlacksiteAttemptOutcome.Interrupted, BlacksiteObjectiveCloseCause.Interrupted);
            }
            ClearDutyJobs(); int extracted = 0;
            // Everything the ship carries departs with it. A Loaded record IS in its
            // slot - LateUpdateReplica pins it there every frame and Refresh's Loaded arm has
            // already handed back anything a player took out while the ship was grounded - so the
            // departure asks no bounds question at the instant: on a hull already climbing, a
            // CargoContains test would fail the rack items and leave them hanging at ship altitude
            // after the ship had gone. Only a player's hands (the item or the cart handle) keep a
            // Loaded record behind.
            for (int i = 0; i < Records.Count; i++)
            {
                var r = Records[i];
                if (r.Phase == BlacksiteObjectivePhase.Extracted || r.Phase == BlacksiteObjectivePhase.Unavailable) continue;
                var obj = Resolve(r.ObjectId); var prop = obj != null ? obj.GetComponent<GrabbableObject>() : null;
                var cart = obj != null ? obj.GetComponent<PayloadCartController>() : null;
                bool playerHeld = PlayerHeld(prop), cartAttached = cart != null && cart.IsAttached;
                if (!BlacksiteObjectivePolicy.CanExtract(r.Phase == BlacksiteObjectivePhase.Loaded, obj != null, playerHeld, cartAttached, _departureConfirmed))
                {
                    NoteLeftBehind(r, obj, obj == null ? "objectMissing" : playerHeld ? "playerHeld" : cartAttached ? "cartPlayerAttached" : "phase=" + r.Phase);
                    continue;
                }
                if (cart != null && !cart.MarkBlacksiteExtractedServer()) { NoteLeftBehind(r, obj, "cartRefusedExtraction"); continue; }
                // The witness's terminal, beside the cart's and for the same reason. The cart calls
                // PayloadContract.NotifyFailed here; the Whistleblower contract has no contract class
                // and no NotifyFailed, so the equivalent is one latch. WhistleblowerObjectiveLines
                // turns it into failed rows, and the round-end capture counts a contract with an
                // incomplete row as not completed.
                if (r.Kind == BlacksiteObjectiveKind.Witness)
                {
                    var witness = WitnessOf(r);
                    if (witness != null && witness.Neutralized)
                    {
                        NoteLeftBehind(r, obj, "witnessResolved");
                        continue;
                    }
                    MoonContractState.NotifyWhistleblowerExtractedServer(witness);
                }
                // The replicated half of the same terminal, for all three contracts. NOTHING
                // on an object may carry it: the Extracted phase written on the next line, the
                // cart's _failed above and any NetworkVariable on this mission all die unsent,
                // because this whole departure is one synchronous chain that ends in
                // MoonEscalationState.NotifyBlacksiteShipDeparted -> TryDespawnObject on the ship -
                // and the mission is a component of that same ship object. It goes on the
                // progression channel instead, which is a named message with a round-keyed replay
                // ledger and no object behind it.
                MoonContractState.NotifyBlacksiteObjectiveDepartedServer(r.Kind);
                r.Phase = BlacksiteObjectivePhase.Extracted; Records[i] = r; if (r.Kind != BlacksiteObjectiveKind.Loot) extracted++;
                BlacksiteDiagnostics.Log("Extraction", $"departed object={r.ObjectId} kind={r.Kind} slot={r.Slot}");
                obj.Despawn(true);
            }
            _mission.ResolveServer(extracted > 0 ? BlacksiteRetrievalOutcome.Recovered : BlacksiteRetrievalOutcome.Denied);
            BlacksiteDiagnostics.Log("Extraction", $"Departure confirmed: {extracted} actual objectives extracted; bomb and earned Survey progress remain independent.");
        }
        // The one line for a record the ship leaves behind, written once because the
        // departure is latched by _departureConfirmed.
        private static void NoteLeftBehind(BlacksiteObjectiveSnapshot r, NetworkObject obj, string reason)
            => BlacksiteDiagnostics.Log("Extraction", $"notDeparted object={r.ObjectId} kind={r.Kind} phase={r.Phase} slot={r.Slot}, "
                + $"position={(obj != null ? BlacksiteDiagnosticFormat.V(obj.transform.position) : "none")}, reason={reason}");
        internal void CleanupServer()
        {
            if (!_mission.IsServer) return;
            for (int i = 0; i < Records.Count; i++)
            { var r = Records[i]; if ((r.Phase == BlacksiteObjectivePhase.Carried || r.Phase == BlacksiteObjectivePhase.Loaded) && Resolve(r.ObjectId) != null) Release(i, BlacksiteReleaseCause.HolderLost, "mission cleanup"); }
            // A cleanup ends every ride. The release above already put each
            // record back, and this is the body half of it: the transport stops writing his
            // transform and his own agent takes it again.
            ReleaseWitnessHoldsServer();
            ClearDutyJobs();
            ReconcileDriveCarriers();
            LateUpdateReplica();
        }
        /// <summary>
        /// One storage prop per objectives tick, four ticks in a row from the first grounded
        /// one, so no single tick pays for spawning all four in one frame. The props, anchors,
        /// values and records are the same, a quarter second apart.
        /// </summary>
        private void SpawnNextStorageLoot()
        {
            // Existing vanilla scrap prefabs, already network-registered by the game. No loot boxes.
            if (_lootChoices == null)
                _lootChoices = StartOfRound.Instance?.allItemsList?.itemsList?.Where(i => i != null && i.isScrap && i.spawnPrefab != null && !i.twoHanded && i.spawnPrefab.GetComponent<LungProp>() == null && i.spawnPrefab.GetComponent<SurveyDroneItem>() == null && i.spawnPrefab.GetComponent<BreachHardDriveItem>() == null).ToArray()
                    ?? Array.Empty<global::Item>();
            if (_lootChoices.Length == 0) { _lootSpawned = StorageLootCount; return; }
            int slot = _lootSpawned++;
            var item = _lootChoices[UnityEngine.Random.Range(0, _lootChoices.Length)]; var anchor = Ship.CargoAnchor(slot, BlacksiteObjectiveKind.Loot);
            var go = UnityEngine.Object.Instantiate(item.spawnPrefab, anchor.position, anchor.rotation); var obj = go.GetComponent<NetworkObject>(); var prop = go.GetComponent<GrabbableObject>();
            if (obj == null || prop == null) { UnityEngine.Object.Destroy(go); return; }
            prop.itemProperties = item;
            obj.Spawn();
            ContractScrapValueSync.PublishServer(prop, Mathf.Max(1, UnityEngine.Random.Range(item.minValue, item.maxValue + 1)), false);
            // The hold is outside, so the prop says so before its record reads it
            // (a freshly spawned GrabbableObject carries vanilla's isInFactory default).
            prop.isInFactory = false;
            Add(obj, BlacksiteObjectiveKind.Loot); int n = Records.Count - 1; var record = Records[n]; record.Phase = BlacksiteObjectivePhase.Loaded; record.Slot = slot; Records[n] = record;
        }
    }
}
