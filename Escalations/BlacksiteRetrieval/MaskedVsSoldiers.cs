using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// #1702 S9, #1788 S3: vanilla Masked targets and grabs Blacksite soldiers and, at vanilla's kill moment, turns
    /// the held soldier in place: he never falls - no death clip, no death sound, no corpse - and one vanilla Masked
    /// of the grabber's own type stands where he stood and walks off (<see cref="TryConvert"/>). The decisions are
    /// <see cref="MaskedVsSoldiersPolicy"/>'s.
    ///
    /// <para><b>Authority.</b> The host decides everything: the lease (BlacksiteVanillaMonsters, gated here by the
    /// Masked's own sight rule and free hands), the grab (the Masked contact row, through
    /// <see cref="BlacksiteMonsterPrey.TryBeginCapture"/>), the turn at vanilla's timing and every release. Every
    /// peer, late joiners included, presents the kill pose from the soldier's replicated predator hold, and the turn
    /// from his replicated spawn state (IsConverted, ConvertedIntoId): his lifecycle resolves Converted and hides his
    /// whole body for good. No new NetworkVariable and no new RPC. Vanilla's player RPCs index allPlayerScripts and
    /// are never called.</para>
    ///
    /// <para><b>Test seams.</b> <see cref="MayAcquire"/>, <see cref="Sees"/>, <see cref="MayHunt"/>, <see cref="MayGrab"/>,
    /// <see cref="Grab"/>, <see cref="TickServer"/>, <see cref="TryConvert"/>, <see cref="AfterInterval"/>,
    /// <see cref="AfterUpdate"/>, <see cref="IsHolding"/>, <see cref="IsPresenting"/>, <see cref="RouteSuppressed"/>,
    /// <see cref="SpawnedForSoldier"/> and <see cref="Reset"/> are internal so a native fixture can drive them on a
    /// scene it built.</para>
    /// </summary>
    internal static class MaskedVsSoldiers
    {
        // Vanilla private state OnCollideWithPlayer reads (MaskedPlayerEnemy.cs:94,118,126).
        private static readonly AccessTools.FieldRef<MaskedPlayerEnemy, bool> InKillAnimation = AccessTools.FieldRefAccess<MaskedPlayerEnemy, bool>("inKillAnimation");
        private static readonly AccessTools.FieldRef<MaskedPlayerEnemy, bool> EnemyEnabled = AccessTools.FieldRefAccess<MaskedPlayerEnemy, bool>("enemyEnabled");
        private static readonly AccessTools.FieldRef<MaskedPlayerEnemy, float> TimeAtLastUsingEntrance = AccessTools.FieldRefAccess<MaskedPlayerEnemy, float>("timeAtLastUsingEntrance");

        // Host only: each Masked's one grab, the members a Masked already turned, and the Masked whose
        // interval another prefix suppressed last (the battery route), by when.
        private sealed class GrabRecord
        {
            internal BlacksiteSoldierAI Soldier;
            internal ulong CaptorId;
            internal float StartedAt;
        }
        private static readonly Dictionary<MaskedPlayerEnemy, GrabRecord> Grabs = new Dictionary<MaskedPlayerEnemy, GrabRecord>();
        private static readonly HashSet<BlacksiteSoldierAI> SpawnedFor = new HashSet<BlacksiteSoldierAI>();
        private static readonly Dictionary<MaskedPlayerEnemy, float> RouteSuppressedAt = new Dictionary<MaskedPlayerEnemy, float>();
        private static bool _capLogged;

        // Every peer: the kill pose this peer shows, and the members a predator holds this frame (refilled once a frame).
        private struct Presentation
        {
            internal BlacksiteSoldierAI Soldier;
            internal float StartedAt;
            internal int Stage;
        }
        private static readonly Dictionary<MaskedPlayerEnemy, Presentation> Presenting = new Dictionary<MaskedPlayerEnemy, Presentation>();
        private static readonly List<BlacksiteSoldierAI> HeldThisFrame = new List<BlacksiteSoldierAI>();
        private static int _heldFrame = -1;
        // Every peer: whether a living soldier is on this peer, refreshed once a frame (AnyLivingSoldier).
        private static int _livingFrame = -1;
        private static bool _anyLiving;
        // The keys a walk ends, so nothing is removed inside the walk over a dictionary: the host's grabs, its route
        // marks and this peer's poses each have their own. Main thread only.
        private static readonly List<MaskedPlayerEnemy> Ending = new List<MaskedPlayerEnemy>();
        private static readonly List<MaskedPlayerEnemy> EndingRoutes = new List<MaskedPlayerEnemy>();
        private static readonly List<MaskedPlayerEnemy> EndingPoses = new List<MaskedPlayerEnemy>();

        internal static bool IsHolding(MaskedPlayerEnemy masked) => !ReferenceEquals(masked, null) && Grabs.ContainsKey(masked);
        internal static bool IsPresenting(MaskedPlayerEnemy masked) => !ReferenceEquals(masked, null) && Presenting.ContainsKey(masked);
        internal static bool SpawnedForSoldier(BlacksiteSoldierAI soldier) => !ReferenceEquals(soldier, null) && SpawnedFor.Contains(soldier);

        internal static bool RouteSuppressed(MaskedPlayerEnemy masked)
            => RouteSuppressedAt.TryGetValue(masked, out float at) && MaskedVsSoldiersPolicy.RouteSuppressed(Time.time - at);

        // ---- C2: targeting (host) ----

        /// <summary>Host: the Masked may hold a soldier lease now (<see cref="MaskedVsSoldiersPolicy.MayHunt"/>).</summary>
        internal static bool MayHunt(MaskedPlayerEnemy masked)
            => masked != null && MaskedVsSoldiersPolicy.MayHunt(
                MaskedVsSoldiersPolicy.ChasingPlayer(masked.currentBehaviourStateIndex, masked.targetPlayer != null),
                InKillAnimation(masked), IsHolding(masked), RouteSuppressed(masked));

        /// <summary>Host: the Masked sees this member by its own state-0 player rule (MaskedPlayerEnemy.cs:515), aimed at his head.</summary>
        internal static bool Sees(MaskedPlayerEnemy masked, BlacksiteSoldierAI soldier)
        {
            if (masked == null || soldier == null) return false;
            var look = soldier.GetThreatLookTransform();
            return look != null && masked.CheckLineOfSightForPosition(look.position, MaskedVsSoldiersPolicy.SightWidth,
                MaskedVsSoldiersPolicy.SightRange, MaskedVsSoldiersPolicy.SightProximity);
        }

        /// <summary>
        /// Host, the Masked half of BlacksiteVanillaMonsters' acquisition (its scan and Acquire, which ForceAggro also
        /// reaches): free to hunt and the member in its sight. The lease's own gates, player priority among them, still apply.
        /// </summary>
        internal static bool MayAcquire(MaskedPlayerEnemy masked, BlacksiteSoldierAI soldier) => MayHunt(masked) && Sees(masked, soldier);

        /// <summary>
        /// Host, after every DoAIInterval of a Masked it owns. Another prefix skipping the interval (the ship battery
        /// route) wins: the soldier lease is released and <see cref="MayHunt"/> refuses a new one while the skips go on.
        /// </summary>
        internal static void AfterInterval(MaskedPlayerEnemy masked, bool ranOriginal)
        {
            if (ranOriginal)
            {
                if (RouteSuppressedAt.Count != 0) RouteSuppressedAt.Remove(masked);
                return;
            }
            // Recorded with or without a living soldier: a squad still stowed or unconfigured must find the route standing.
            if (masked == null || !BlacksiteVanillaMonsters.Authority()) return;
            if (!RouteSuppressedAt.ContainsKey(masked)) ForgetEndedRoutes();
            RouteSuppressedAt[masked] = Time.time;
            if (BlacksiteVanillaMonsters.ReleaseLease(masked) && BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log("Monster", $"masked lease released id={masked.NetworkObjectId}: its interval was suppressed by another prefix (route precedence).");
        }

        // Host: a destroyed or dead Masked runs no interval to clear its mark, so its mark goes before a new one is made.
        private static void ForgetEndedRoutes()
        {
            if (RouteSuppressedAt.Count == 0) return;
            EndingRoutes.Clear();
            foreach (var routed in RouteSuppressedAt.Keys) if (routed == null || routed.isEnemyDead) EndingRoutes.Add(routed);
            foreach (var routed in EndingRoutes) RouteSuppressedAt.Remove(routed);
            EndingRoutes.Clear();
        }

        // ---- C3: grab and kill ----

        /// <summary>Host, the Masked contact row's gate (<see cref="MaskedVsSoldiersPolicy.MayGrab"/>).</summary>
        internal static bool MayGrab(MaskedPlayerEnemy masked)
            => masked != null && MaskedVsSoldiersPolicy.MayGrab(IsHolding(masked),
                InKillAnimation(masked) || masked.startingKillAnimationLocalClient, masked.inSpecialAnimation,
                EnemyEnabled(masked), Time.realtimeSinceStartup - TimeAtLastUsingEntrance(masked));

        /// <summary>
        /// Host, the Masked contact row's act: the member goes into the Masked's hands through the prey seam. Any
        /// lease the Masked held ends (its hands are full), and the host shows the kill pose at once, so a player's
        /// grab request that lands before the next Update is refused by vanilla's own inKillAnimation test
        /// (MaskedPlayerEnemy.cs:1569). True when the grab began.
        /// </summary>
        internal static bool Grab(MaskedPlayerEnemy masked, BlacksiteSoldierAI soldier)
        {
            // A12-F4: check Masked conversion cap before grabbing so a Masked at MaxCount does not
            // loop grab -> abort-cap -> re-grab on living soldiers.
            RoundManager round = RoundManager.Instance;
            EnemyType type = masked != null ? masked.enemyType : null;
            if (round != null && type != null
                && !MaskedVsSoldiersPolicy.SpawnAllowed(SpawnedFor.Contains(soldier), CountLive(round, type), type.MaxCount))
            {
                return false;
            }
            if (!BlacksiteMonsterPrey.TryBeginCapture(masked, soldier)) return false;
            BlacksiteVanillaMonsters.ReleaseLease(masked);
            Grabs[masked] = new GrabRecord { Soldier = soldier, CaptorId = masked.NetworkObjectId, StartedAt = Time.time };
            Present(masked, soldier);
            if (BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log("Monster", $"masked grab id={masked.NetworkObjectId}, member={soldier.MemberIndex}, turn in {MaskedVsSoldiersPolicy.KillDelaySeconds:0.0}s.");
            return true;
        }

        /// <summary>
        /// Host, every frame beside the prey seam's safety net (BlacksiteVanillaMonsters.UpdateRuntime): steps each
        /// grab through <see cref="MaskedVsSoldiersPolicy.NextStep"/>. #1788 S3: the turn is attempted once, at
        /// vanilla's kill moment, and that attempt ends the grab whether the soldier turns or it aborts.
        /// </summary>
        internal static void TickServer()
        {
            if (Grabs.Count == 0) return;
            Ending.Clear(); Ending.AddRange(Grabs.Keys);
            foreach (var masked in Ending) Step(masked);
            Ending.Clear();
        }

        private static void Step(MaskedPlayerEnemy masked)
        {
            if (!Grabs.TryGetValue(masked, out var grab)) return;
            var soldier = grab.Soldier;
            bool soldierGone = soldier == null || !soldier.IsSpawned;
            bool captorAlive = masked != null && !masked.isEnemyDead && masked.NetworkObject != null && masked.NetworkObject.IsSpawned;
            bool holdStands = !soldierGone && soldier.PredatorHeldBy(grab.CaptorId);
            bool stunned = captorAlive && masked.stunNormalizedTimer >= 0f;
            bool soldierDead = !soldierGone && (soldier.isEnemyDead || soldier.ReplicatedDead);
            switch (MaskedVsSoldiersPolicy.NextStep(soldierGone, holdStands, captorAlive, stunned, soldierDead, Time.time - grab.StartedAt))
            {
                case MaskedGrabStep.Hold:
                    return;
                case MaskedGrabStep.Convert:
                    TryConvert(masked, soldier);
                    return;
                case MaskedGrabStep.Release:
                    // A member who died of something else keeps his ordinary death; only the hold ends.
                    End(masked, soldier, !captorAlive ? "captor-lost" : stunned ? "stunned" : "member-dead");
                    return;
                default:
                    Grabs.Remove(masked);
                    return;
            }
        }

        // The hold ends through the prey seam (a living member back to his squad; a turned member stays where he
        // stood, hidden by his Converted lifecycle; one who died of something else is dropped and left visible)
        // and the Masked waits out the vanilla captures' re-arm before its next grab.
        private static void End(MaskedPlayerEnemy masked, BlacksiteSoldierAI soldier, string reason)
        {
            Grabs.Remove(masked);
            BlacksiteMonsterPrey.Release(masked, soldier);
            BlacksiteVanillaMonsters.RearmContact(masked);
            if (BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log("Monster", $"masked release member={(soldier != null ? soldier.MemberIndex : -1)}, reason={reason}.");
        }

        // ---- C3: every peer presents ----

        /// <summary>
        /// Every peer, after MaskedPlayerEnemy.Update: while the soldier's replicated hold names this Masked, it shows
        /// vanilla's kill pose (killing, inKillAnimation, inSpecialAnimation, agent off - what
        /// KillPlayerAnimationClientRpc sets, MaskedPlayerEnemy.cs:1649-1652) with the member posed in its hands; when
        /// the hold ends, vanilla's FinishKillAnimation puts it back (state 0, the owner's agent on). inSpecialAnimation
        /// also stops the owner's DoAIInterval (EnemyAI.cs:1767-1770), so nothing chases or grabs meanwhile. #1788 W4-S1:
        /// the member stands still in its hands, as vanilla's victim does until it turns (<see cref="BlacksiteSoldierAI.PresentHeldStill"/>).
        /// </summary>
        internal static void AfterUpdate(MaskedPlayerEnemy masked)
        {
            // Quiet path: no living soldier on this peer and no pose left to end. A pose on a member who has just
            // died still runs until its hold is released, so no client is left frozen in it.
            if (Presenting.Count == 0 && !AnyLivingSoldier()) return;
            if (masked == null) return;
            ClearStalePlayerGrab(masked);
            bool shown = Presenting.TryGetValue(masked, out var pose);
            var held = shown && BlacksiteMonsterPrey.IsHeldBy(masked, pose.Soldier) ? pose.Soldier : FindHeld(masked);
            if (held == null || !MaskedVsSoldiersPolicy.Presents(true, masked.isEnemyDead, masked.stunNormalizedTimer >= 0f,
                    masked.inSpecialAnimationWithPlayer != null))
            {
                if (shown) EndPresentation(masked, pose);
                return;
            }
            if (!shown || !ReferenceEquals(pose.Soldier, held)) Present(masked, held);
            else TickPresentation(masked, pose);
        }

        // Every peer, once a frame: BlacksiteVanillaMonsters.HasLivingParticipant reads replicated state only.
        private static bool AnyLivingSoldier()
        {
            if (_livingFrame != Time.frameCount)
            {
                _livingFrame = Time.frameCount;
                _anyLiving = BlacksiteVanillaMonsters.HasLivingParticipant();
            }
            return _anyLiving;
        }

        /// <summary>
        /// Every peer, after vanilla's own teardown: vanilla FinishKillAnimation (MaskedPlayerEnemy.cs:1798-1838) clears
        /// the kill flags but leaves inSpecialAnimationWithPlayer naming the player after a kill (:1732) or a stun-broken
        /// grab (:1315-1318), which the shared lease and contact gates would read as a player in its hands for good. It
        /// is cleared only when no kill or special animation runs - a live grab sets the reference and the flags together
        /// (:1569-1574, :1634-1650) - and the player is dead or no longer in this Masked's animation. Its other readers,
        /// FinishKillAnimation (:1812-1819) and CancelSpecialAnimationWithPlayer (EnemyAI.cs:2061-2066), then have nothing
        /// left to undo for that player.
        /// </summary>
        internal static void ClearStalePlayerGrab(MaskedPlayerEnemy masked)
        {
            var player = masked.inSpecialAnimationWithPlayer;
            if (player == null || masked.inSpecialAnimation || InKillAnimation(masked)) return;
            if (player.isPlayerDead || !ReferenceEquals(player.inAnimationWithEnemy, masked)) masked.inSpecialAnimationWithPlayer = null;
        }

        // The member this Masked's replicated hold names, from this frame's held members.
        private static BlacksiteSoldierAI FindHeld(MaskedPlayerEnemy masked)
        {
            if (_heldFrame != Time.frameCount)
            {
                _heldFrame = Time.frameCount;
                BlacksiteVanillaMonsters.CollectPredatorHeld(HeldThisFrame);
                ForgetDestroyedPresentations();
            }
            if (HeldThisFrame.Count == 0) return null;
            ulong id = masked.NetworkObjectId;
            foreach (var soldier in HeldThisFrame)
                if (soldier != null && soldier.PredatorHeldBy(id)) return soldier;
            return null;
        }

        // A Masked destroyed mid-pose never runs its Update again; its record goes here.
        private static void ForgetDestroyedPresentations()
        {
            if (Presenting.Count == 0) return;
            EndingPoses.Clear();
            foreach (var masked in Presenting.Keys) if (masked == null) EndingPoses.Add(masked);
            foreach (var masked in EndingPoses) Presenting.Remove(masked);
            EndingPoses.Clear();
        }

        // Every peer: KillPlayerAnimationClientRpc's pose (MaskedPlayerEnemy.cs:1630-1652) without its player half:
        // searches stop, the Masked turns to the member, plays the grab clip and freezes in the kill pose. #1788 W4-S1:
        // the member stands still in the Masked's hands like vanilla's victim (PresentHeldStill: one settle, no animator writer).
        private static void Present(MaskedPlayerEnemy masked, BlacksiteSoldierAI soldier)
        {
            if (Presenting.TryGetValue(masked, out var previous) && !ReferenceEquals(previous.Soldier, soldier))
                EndPresentation(masked, previous);
            if (masked.searchForPlayers != null && masked.searchForPlayers.inProgress) masked.StopSearch(masked.searchForPlayers);
            masked.movingTowardsTargetPlayer = false;
            Vector3 toward = soldier.transform.position - masked.transform.position;
            toward.y = 0f;
            if (toward.sqrMagnitude > .0001f) masked.transform.rotation = Quaternion.LookRotation(toward);
            HoldKillPose(masked);
            PlayClip(masked, 0);
            var pose = new Presentation { Soldier = soldier, StartedAt = Time.time };
            Presenting[masked] = pose;
            TickPresentation(masked, pose);
            soldier.PresentHeldStill(); // #1788 W4-S1: after PoseHeld, so the settle's reseat sees the pinned position.
        }

        private static void TickPresentation(MaskedPlayerEnemy masked, Presentation pose)
        {
            // Anything else that cleared the pose while the hold stands is overruled: vanilla's player grab must stay refused.
            if (!masked.inSpecialAnimation || !InKillAnimation(masked)) HoldKillPose(masked);
            Vector3 forward = masked.transform.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < .0001f) forward = Vector3.forward;
            forward.Normalize();
            BlacksiteMonsterPrey.PoseHeld(masked, pose.Soldier, masked.transform.position + forward * MaskedVsSoldiersPolicy.HoldDistance,
                Quaternion.LookRotation(-forward));
            if (pose.Soldier != null) pose.Soldier.PresentHeldStill(); // #1788 W4-S1: idempotent; settles him once, then nothing writes his animator.
            int due = MaskedVsSoldiersPolicy.PresentationStage(Time.time - pose.StartedAt);
            if (due <= pose.Stage) return;
            // killAnimation()'s presentation, on this peer's clock (MaskedPlayerEnemy.cs:1701-1706).
            if (pose.Stage < 1) masked.SetMaskGlow(enable: true);
            if (due >= 2)
            {
                if (masked.maskFloodParticle != null) masked.maskFloodParticle.Play();
                PlayClip(masked, 2);
            }
            pose.Stage = due;
            Presenting[masked] = pose;
        }

        private static void HoldKillPose(MaskedPlayerEnemy masked)
        {
            InKillAnimation(masked) = true;
            masked.inSpecialAnimation = true;
            if (masked.creatureAnimator != null) masked.creatureAnimator.SetBool("killing", value: true);
            if (masked.agent != null) masked.agent.enabled = false;
        }

        private static void PlayClip(MaskedPlayerEnemy masked, int index)
        {
            var clips = masked.enemyType != null ? masked.enemyType.audioClips : null;
            if (masked.creatureSFX == null || clips == null || clips.Length <= index || clips[index] == null) return;
            masked.creatureSFX.PlayOneShot(clips[index]);
            WalkieTalkie.TransmitOneShotAudio(masked.creatureSFX, clips[index]);
        }

        // Every peer: vanilla's FinishKillAnimation (MaskedPlayerEnemy.cs:1798-1838) ends the pose - flags, killing,
        // glow and flood off, the owner's agent back on the ground, state 0 - and skips its player half, as
        // inSpecialAnimationWithPlayer is null. Not called again when vanilla already ran it (a stun or the
        // Masked's death ends its own special animation, MaskedPlayerEnemy.cs:1288-1291,1315-1318) or a player
        // kill now owns the Masked. A completed kill keeps its clip playing, as vanilla's does. #1788 W4-S1: his stillness
        // outlasts the pose while the replicated hold still names this Masked (a stun ends the pose first): he stays rigid
        // until the host frees him and EndMonsterCapture ends the hold.
        private static void EndPresentation(MaskedPlayerEnemy masked, Presentation pose)
        {
            if (pose.Soldier != null && (masked == null || !pose.Soldier.PredatorHeldBy(masked.NetworkObjectId)))
                pose.Soldier.ReleaseHeldStill("presentation-end"); // first, before any early return below.
            Presenting.Remove(masked);
            if (masked == null || masked.inSpecialAnimationWithPlayer != null || (!masked.inSpecialAnimation && !InKillAnimation(masked))) return;
            if (RoundManager.Instance == null || masked.NetworkObject == null || !masked.NetworkObject.IsSpawned) return;
            bool killed = pose.Soldier != null && (pose.Soldier.isEnemyDead || pose.Soldier.ReplicatedDead);
            masked.FinishKillAnimation(killedPlayer: killed);
        }

        // ---- C4: the turn (host) ----

        /// <summary>
        /// #1788 S3, host, at vanilla's kill moment: the held soldier turns into one vanilla Masked of the grabber's
        /// own type, where he stands. The soldier is touched only at the last step, once all the others stood:
        /// (a) the network - RoundManager, the grabber's EnemyType, a prefab with a NetworkObject and a
        /// MaskedPlayerEnemy, a listening server; (b) the cap - never two for one member, none while the live Masked
        /// of that type reach its MaxCount (logged once a round); (c) the NavMesh - the Masked stands on his exact
        /// spot and faces his way when the NavMesh lies within 0.5 m of it, else on <see cref="TryProjectCorpse"/>'s
        /// projection; (d) the spawn, which must resolve to a spawned Masked; (e) in the same host frame, the latches
        /// and <see cref="BlacksiteSoldierAI.ConvertToMaskedServer"/>, and only then the hold is released - his
        /// Converted lifecycle keeps him hidden. An abort changes nothing on him, kills nothing, and releases a living
        /// soldier back to his squad. Either way the grab ends. True when he turned.
        ///
        /// <para>Like vanilla's own conversion (MaskedPlayerEnemy.cs:1717) it bypasses numberSpawned and the power
        /// budget. Mask and visibility are the prefab's: HeadMaskComedy is authored active with maskTypeIndex 0, and
        /// nothing calls SetMaskType, as vanilla's own strangle conversion (MaskedPlayerEnemy.cs:1719-1723) never
        /// does. LOD1-3 are authored enabled on layer 19, so the Masked is visible from its first frame; vanilla Start
        /// then takes the no-player path - no SetSuit, no mimickingPlayer, so as the server owner it sends
        /// SetEnemyAsHavingNoPlayerServerRpc (MaskedPlayerEnemy.cs:253-256) -> allowSpawningWithoutPlayer ->
        /// EnableEnemyMesh(true). Start also derives isOutside from the spawn height on every peer, late joiners
        /// included (MaskedPlayerEnemy.cs:217), so the soldier's world is the Masked's world with no extra message.
        /// Round teardown still registers it (MoonEscalationState.RegisterSpawnedObject).</para>
        /// </summary>
        internal static bool TryConvert(MaskedPlayerEnemy killer, BlacksiteSoldierAI soldier)
        {
            if (soldier == null) return false;
            // (a) The network: a spawn a listening server can make and resolve to a Masked.
            var round = RoundManager.Instance;
            var type = killer != null ? killer.enemyType : null;
            var network = NetworkManager.Singleton;
            if (round == null || type == null || type.enemyPrefab == null || type.enemyPrefab.GetComponent<NetworkObject>() == null
                || type.enemyPrefab.GetComponent<MaskedPlayerEnemy>() == null || network == null || !network.IsServer || !network.IsListening)
                return Abort(killer, soldier, "network", "abort-network");
            // (b) The cap: one Masked per member, and the vanilla limit of the type.
            bool already = SpawnedFor.Contains(soldier);
            int live = CountLive(round, type);
            if (!MaskedVsSoldiersPolicy.SpawnAllowed(already, live, type.MaxCount))
            {
                if (!already && !_capLogged)
                {
                    _capLogged = true;
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Blacksite] #1702 Masked conversion skipped for member {soldier.MemberIndex}: "
                        + $"{live} live {type.enemyName} at MaxCount {type.MaxCount}. Further skips this round are not logged.");
                }
                return Abort(killer, soldier, "cap", "abort-cap");
            }
            // (c) The NavMesh: his exact spot when it is on the mesh (not the sampled point), else the projection.
            Vector3 exact = soldier.transform.position;
            float yaw = soldier.transform.eulerAngles.y;
            Vector3 position = exact;
            round.GetNavMeshPosition(exact, default, .5f);
            bool projected = !round.GotNavMeshPositionResult;
            if (projected)
            {
                if (!TryProjectCorpse(round, exact, out position))
                {
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] #1702 Masked conversion skipped for member {soldier.MemberIndex}: no NavMesh under the soldier at {exact}.");
                    return Abort(killer, soldier, "navmesh", "abort-navmesh");
                }
                if (BlacksiteDiagnostics.AllowLine())
                    BlacksiteDiagnostics.Log("Masked", $"event=project member={soldier.MemberIndex} from={exact} to={position} distance={Vector3.Distance(exact, position):0.00}");
            }
            // (d) The spawn: it must resolve to a spawned Masked; anything else it made does not stay.
            var reference = round.SpawnEnemyGameObject(position, yaw, -1, type);
            MaskedPlayerEnemy risen = null;
            if (reference.TryGet(out var spawned) && spawned != null && spawned.IsSpawned) risen = spawned.GetComponent<MaskedPlayerEnemy>();
            if (risen == null)
            {
                if (spawned != null && spawned.IsSpawned) spawned.Despawn(true);
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Blacksite] #1702 Masked conversion for member {soldier.MemberIndex} did not resolve to a spawned Masked.");
                return Abort(killer, soldier, "network", "abort-network");
            }
            // (e) The turn, in this host frame. Vanilla's conversion latches removedPowerLevel through
            // mimickingPlayer at KillEnemy (MaskedPlayerEnemy.cs:1507-1510): no power was added for it, so its
            // death must not take any back.
            risen.removedPowerLevel = true;
            MoonEscalationState.RegisterSpawnedObject(spawned.gameObject);
            SpawnedFor.Add(soldier);
            // NextStep issued the turn for a living, configured, held member, so the host accepts it here.
            bool turned = soldier.ConvertToMaskedServer(risen.NetworkObjectId);
            if (turned && BlacksiteDiagnostics.AllowLine())
                BlacksiteDiagnostics.Log("Masked", $"event=convert member={soldier.MemberIndex} id={risen.NetworkObjectId} position={position} "
                    + $"yaw={yaw:0.0} projected={projected} live={live + 1}/{type.MaxCount}");
            // Only after the turn: the release finds him Converted - hidden for good, not a body to drop.
            End(killer, soldier, "converted");
            return turned;
        }

        // An abort touches nothing on the soldier: the grab ends, and a living soldier goes back to his squad.
        private static bool Abort(MaskedPlayerEnemy killer, BlacksiteSoldierAI soldier, string reason, string endReason)
        {
            if (BlacksiteDiagnostics.AllowLine())
                BlacksiteDiagnostics.Log("Masked", $"event=abort reason={reason} member={soldier.MemberIndex}");
            End(killer, soldier, endReason);
            return false;
        }

        // Vanilla GetGroundPosition's projection (MaskedPlayerEnemy.cs:1840-1849) without its random-AI-node last
        // resort, which could raise the Masked anywhere, even in the other world.
        private static bool TryProjectCorpse(RoundManager round, Vector3 corpse, out Vector3 position)
        {
            position = round.GetNavMeshPosition(corpse, default, 3f);
            if (round.GotNavMeshPositionResult) return true;
            if (StartOfRound.Instance == null || !Physics.Raycast(corpse + Vector3.up * .15f, Vector3.down, out var hit, 50f,
                    StartOfRound.Instance.collidersAndRoomMaskAndDefault, QueryTriggerInteraction.Ignore)) return false;
            position = round.GetNavMeshPosition(hit.point, default, 10f);
            return round.GotNavMeshPositionResult;
        }

        private static int CountLive(RoundManager round, EnemyType type)
        {
            int count = 0;
            if (round.SpawnedEnemies == null) return 0;
            foreach (var enemy in round.SpawnedEnemies)
                if (enemy != null && !enemy.isEnemyDead && enemy.enemyType == type) count++;
            return count;
        }

        // ---- C5: round reset ----

        /// <summary>
        /// Every peer, from BlacksiteVanillaMonsters.Reset after the prey seam released every hold: each kill pose this
        /// peer shows ends (a Masked left in its special animation would never think again), then the host's grabs,
        /// per-member spawn latches, route marks and the once-a-round cap line are forgotten.
        /// </summary>
        internal static void Reset()
        {
            if (Presenting.Count != 0)
            {
                EndingPoses.Clear(); EndingPoses.AddRange(Presenting.Keys);
                foreach (var masked in EndingPoses)
                    if (Presenting.TryGetValue(masked, out var pose)) EndPresentation(masked, pose);
                EndingPoses.Clear();
            }
            Presenting.Clear(); HeldThisFrame.Clear(); _heldFrame = -1; _livingFrame = -1;
            Grabs.Clear(); SpawnedFor.Clear(); RouteSuppressedAt.Clear();
            _capLogged = false;
            // #1788 S3: every soldier look leaves its Masked on this peer.
            MaskedSoldierLook.Reset();
        }
    }

    internal static partial class BlacksiteVanillaMonsters
    {
        // #1702 S9: MaskedVsSoldiers' window on this class's private ledgers; the ledgers stay private.

        /// <summary>
        /// Every peer, allocation-free: a registered soldier is alive by state every peer has - active and enabled (as
        /// <see cref="Living"/>; a held member stays so), configured and not dead by his replicated spawn state, not dead
        /// locally, not boarded by the replicated pose flag. The Masked patches' quiet-path test;
        /// MoonEscalationState.HasLivingBlacksiteSoldiers reads the host-only release list.
        /// </summary>
        internal static bool HasLivingParticipant()
        {
            foreach (var soldier in Participants)
                if (soldier != null && soldier.isActiveAndEnabled && soldier.HasReplicatedIdentity && !soldier.isEnemyDead
                    && !soldier.ReplicatedDead && !soldier.ReplicatedBoarded)
                    return true;
            return false;
        }

        /// <summary>Host: ends this monster's pursuit lease the way every lease ends; false when it held none.</summary>
        internal static bool ReleaseLease(EnemyAI enemy)
        {
            if (ReferenceEquals(enemy, null) || !Pursuits.ContainsKey(enemy)) return false;
            Release(enemy);
            return true;
        }

        /// <summary>Host: a grab ended; the captor waits out the vanilla captures' re-arm (EndCapture's NextHit hold).</summary>
        internal static void RearmContact(EnemyAI enemy)
        {
            if (enemy != null) NextHit[enemy] = Time.time + BlacksiteCombatPolicy.MonsterCaptureRearmSeconds;
        }

        /// <summary>Every peer: refills <paramref name="buffer"/> with every registered soldier a predator hold names now, without allocating.</summary>
        internal static void CollectPredatorHeld(List<BlacksiteSoldierAI> buffer)
        {
            buffer.Clear();
            foreach (var soldier in Participants) if (soldier != null && soldier.PredatorHeld) buffer.Add(soldier);
        }
    }
}
