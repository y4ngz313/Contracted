using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// Y4NGZMonsters#346: the public seam a modded predator uses to hunt, take and devour Blacksite
    /// soldiers the way it takes a player. The Crooked Choir binds it by reflection, so the names,
    /// parameter order and return types are frozen and only BCL, Unity and vanilla types appear in
    /// them; no Company code references a predator.
    ///
    /// <para><b>Authority.</b> <see cref="TryBeginCapture"/>, <see cref="Kill"/>, <see cref="Consume"/> and
    /// <see cref="Release"/> run on the host only and answer false on a client. The hold they write is a
    /// server-written soldier NetworkVariable (captor NetworkObjectId and stage None/Held/Consumed) that
    /// every peer presents on change and on spawn, so a late joiner sees a held soldier captured and an
    /// eaten one hidden. <see cref="IsHeldBy"/> and <see cref="PoseHeld"/> read that replicated hold on
    /// every peer. <see cref="CollectPrey"/>, <see cref="IsPrey"/> and <see cref="GetLookTransform"/>
    /// answer on every peer from that peer's state; only the host's answer is authoritative.</para>
    ///
    /// <para><b>Exclusivity.</b> A soldier has at most one captor across the vanilla monster captures
    /// (<c>BlacksiteVanillaMonsters.Captures</c>) and predator holds: a held soldier is captured for every
    /// vanilla contact, capture and acquisition, and a soldier in a vanilla capture is not prey. A captor
    /// holds at most one soldier. The hold is not a vanilla capture record, so the squad's rescue,
    /// capture-victim and hunting reads treat the predator exactly as any unknown monster.</para>
    /// </summary>
    public static class BlacksiteMonsterPrey
    {
        /// <summary>The API shape version a predator checks before binding. Bump only for a breaking change to a member below.</summary>
        public const int ProtocolVersion = 1;

        // Host only: each predator's one held soldier, and the captor id its hold was written with, so
        // a hold is checked and ended without touching a captor that may already be destroyed.
        private struct Hold
        {
            internal BlacksiteSoldierAI Soldier;
            internal ulong CaptorId;
        }
        private static readonly Dictionary<EnemyAI, Hold> Holds = new Dictionary<EnemyAI, Hold>();
        // TickHoldsServer's and ReleaseHoldsServer's captors to end, so no hold ends inside the walk over Holds.
        private static readonly List<EnemyAI> Ending = new List<EnemyAI>();

        /// <summary>
        /// Any peer, once at plugin load: lists <paramref name="predatorType"/> in the Blacksite capability
        /// matrix as a modded predator that owns its own capture. The squad treats it as an unknown monster,
        /// except that Company's generic contact fallback never damages a soldier it touches. Idempotent;
        /// false for a null or abstract type, a type that is not an EnemyAI subclass, or a vanilla class
        /// the matrix already names.
        /// </summary>
        public static bool RegisterPredator(Type predatorType, string displayName)
            => BlacksiteMonsterCapabilities.RegisterPredator(predatorType, displayName);

        /// <summary>
        /// Clears <paramref name="buffer"/>, then adds every soldier that is prey now (see <see cref="IsPrey"/>)
        /// and returns the count; 0 for a null buffer. Allocates nothing beyond the buffer's own growth.
        /// Host-authoritative: a client answers from its replicated copy, which may be stale. A soldier's
        /// <c>EnemyAI.isOutside</c> is host-authoritative (host-local, not replicated), so only the host may
        /// trust it for the facility test.
        /// </summary>
        public static int CollectPrey(List<EnemyAI> buffer)
            => buffer == null ? 0 : BlacksiteVanillaMonsters.CollectPredatorPrey(buffer);

        /// <summary>
        /// Any peer, host-authoritative: <paramref name="enemy"/> is a Blacksite soldier that is enabled and
        /// active, has its configured (replicated) identity, is alive (not dead locally or replicated), is
        /// not boarded or extracted, is held by no monster (vanilla capture or predator hold), and whose
        /// NetworkObject is spawned. False for anything that is not a soldier. <c>EnemyAI.isOutside</c> is
        /// host-authoritative for soldiers.
        /// </summary>
        public static bool IsPrey(EnemyAI enemy)
            => enemy is BlacksiteSoldierAI soldier && BlacksiteVanillaMonsters.IsPredatorPrey(soldier);

        /// <summary>
        /// Any peer: the soldier's eye (head) transform, his IVisibleThreat look transform, for line of
        /// sight; null when <paramref name="enemy"/> is not a Blacksite soldier or is destroyed.
        /// </summary>
        public static Transform GetLookTransform(EnemyAI enemy)
            => enemy is BlacksiteSoldierAI soldier && soldier != null ? soldier.GetThreatLookTransform() : null;

        /// <summary>
        /// Every peer, from replicated state: the soldier's hold names <paramref name="captor"/> by
        /// NetworkObjectId and is not consumed.
        /// </summary>
        public static bool IsHeldBy(EnemyAI captor, EnemyAI soldier)
            => captor != null && soldier is BlacksiteSoldierAI held && held != null && held.PredatorHeldBy(captor.NetworkObjectId);

        /// <summary>
        /// Host only (false on a client). Takes <paramref name="soldier"/> into <paramref name="captor"/>'s
        /// hold; (captor, soldier) is the handle the other calls take. Refused when the captor is null, dead
        /// or not spawned, the soldier is not prey (<see cref="IsPrey"/>: dead, boarded, already held by
        /// anyone), or the captor already holds a soldier. On success the soldier is captured exactly as a
        /// vanilla monster captures him - he stops shooting and moving, the squad sees him captured, he
        /// drops his cargo, his navigator is seated - on every peer including late joiners, through the
        /// replicated hold.
        /// </summary>
        public static bool TryBeginCapture(EnemyAI captor, EnemyAI soldier)
        {
            if (!BlacksiteVanillaMonsters.Authority() || !CaptorLive(captor) || captor is BlacksiteSoldierAI
                || !(soldier is BlacksiteSoldierAI prey) || !BlacksiteVanillaMonsters.IsPredatorPrey(prey)
                || Holds.ContainsKey(captor) || BlacksiteVanillaMonsters.IsCapturing(captor)) return false;
            ulong captorId = captor.NetworkObjectId;
            Holds[captor] = new Hold { Soldier = prey, CaptorId = captorId };
            prey.SetPredatorHoldServer(captorId, BlacksitePredatorHoldStage.Held);
            // Every monster lease and passive-ledger target on him goes; nothing takes him again while held.
            BlacksiteMonsterTargeting.NotifySoldierHeld(prey);
            Log(prey, captor, "capture");
            return true;
        }

        /// <summary>
        /// Host only. Requires <paramref name="captor"/>'s active hold on <paramref name="soldier"/>. Kills
        /// him through his own damage and death path, once: <c>ApplyVanillaMonsterDamage(captor,
        /// CaptureKillRawDamage)</c>, then HitEnemy, ApplyDamageServer and KillEnemy - replicated death,
        /// weapon drop, squad casualty. A soldier already dead takes no second hit. The hold stays, so the
        /// body remains posable by <see cref="PoseHeld"/>. True when the soldier is dead afterwards.
        /// </summary>
        public static bool Kill(EnemyAI captor, EnemyAI soldier)
            => TryGetHold(captor, soldier, out var held) && KillHeld(captor, held);

        /// <summary>
        /// Host only. Requires <paramref name="captor"/>'s active hold on <paramref name="soldier"/>. Kills
        /// him if he is still alive (as <see cref="Kill"/>), then hides the body for good on every peer,
        /// late joiners included, through the replicated hold - which stays Consumed until the soldier
        /// despawns - and ends the hold. True on success; false, with the hold kept, if he could not be killed.
        /// </summary>
        public static bool Consume(EnemyAI captor, EnemyAI soldier)
        {
            if (!TryGetHold(captor, soldier, out var held) || !KillHeld(captor, held)) return false;
            ulong captorId = Holds[captor].CaptorId;
            Holds.Remove(captor);
            held.SetPredatorHoldServer(captorId, BlacksitePredatorHoldStage.Consumed);
            Log(held, captor, "consume");
            return true;
        }

        /// <summary>
        /// Host only. Ends <paramref name="captor"/>'s hold on <paramref name="soldier"/> (the captor stunned,
        /// killed or cancelled, a round reset, an aborted strike). A living soldier returns to his squad -
        /// back on the floor and the navmesh, his position synced; a dead body is dropped and stays visible,
        /// dead but not consumed. Accepts a captor that is already destroyed. True if that hold existed.
        /// </summary>
        public static bool Release(EnemyAI captor, EnemyAI soldier)
        {
            if (!BlacksiteVanillaMonsters.Authority() || ReferenceEquals(captor, null)
                || !Holds.TryGetValue(captor, out var hold) || !ReferenceEquals(hold.Soldier, soldier)) return false;
            EndHold(captor, hold, "release");
            return true;
        }

        /// <summary>
        /// Every peer, every frame the soldier is held: places his root at <paramref name="position"/> and
        /// <paramref name="rotation"/> (the vanilla captures' seat placement, head not aligned). Ignored
        /// (false) unless the replicated hold names <paramref name="captor"/> and is not consumed. The
        /// soldier re-places the last pose in his own frame, so it wins over every other per-frame writer
        /// of a held body, alive or dead, on host and clients.
        /// </summary>
        public static bool PoseHeld(EnemyAI captor, EnemyAI soldier, Vector3 position, Quaternion rotation)
        {
            if (!IsHeldBy(captor, soldier)) return false;
            ((BlacksiteSoldierAI)soldier).PosePredatorHold(position, rotation);
            return true;
        }

        /// <summary>
        /// Host, every frame beside the vanilla captures' tick (BlacksiteVanillaMonsters.UpdateRuntime): the
        /// safety net. A hold whose captor is destroyed, despawned or dead without a Release is released;
        /// one whose soldier is gone or no longer held by it is forgotten.
        /// </summary>
        internal static void TickHoldsServer()
        {
            if (Holds.Count == 0) return;
            Ending.Clear();
            foreach (var pair in Holds)
            {
                var soldier = pair.Value.Soldier;
                if (!CaptorLive(pair.Key) || soldier == null || !soldier.PredatorHeldBy(pair.Value.CaptorId)) Ending.Add(pair.Key);
            }
            foreach (var captor in Ending)
                if (Holds.TryGetValue(captor, out var hold)) EndHold(captor, hold, "captor-lost");
            Ending.Clear();
        }

        /// <summary>Round reset (BlacksiteVanillaMonsters.Reset): the host releases every hold. Holds is host-only, so a client has none.</summary>
        internal static void ReleaseHoldsServer()
        {
            if (Holds.Count == 0) return;
            Ending.Clear(); Ending.AddRange(Holds.Keys);
            foreach (var captor in Ending)
                if (Holds.TryGetValue(captor, out var hold)) EndHold(captor, hold, "round-reset");
            Holds.Clear(); Ending.Clear();
        }

        /// <summary>A soldier despawned (BlacksiteVanillaMonsters.Unregister): his hold record goes; his own state goes with him.</summary>
        internal static void ForgetSoldier(BlacksiteSoldierAI soldier)
        {
            if (Holds.Count == 0) return;
            EnemyAI captor = null;
            bool found = false;
            foreach (var pair in Holds)
                if (ReferenceEquals(pair.Value.Soldier, soldier)) { captor = pair.Key; found = true; break; }
            if (found) Holds.Remove(captor);
        }

        private static bool CaptorLive(EnemyAI captor)
            => captor != null && !captor.isEnemyDead && captor.NetworkObject != null && captor.NetworkObject.IsSpawned;

        // The host's record of this exact hold, confirmed by the soldier's replicated one. A destroyed
        // captor has none here: its hold is the safety net's, or Release's, to end.
        private static bool TryGetHold(EnemyAI captor, EnemyAI soldier, out BlacksiteSoldierAI held)
        {
            held = null;
            if (!BlacksiteVanillaMonsters.Authority() || captor == null || !Holds.TryGetValue(captor, out var hold)
                || !ReferenceEquals(hold.Soldier, soldier) || hold.Soldier == null || !hold.Soldier.PredatorHeldBy(hold.CaptorId)) return false;
            held = hold.Soldier;
            return true;
        }

        private static bool KillHeld(EnemyAI captor, BlacksiteSoldierAI held)
        {
            if (!held.isEnemyDead && !held.ReplicatedDead)
                held.ApplyVanillaMonsterDamage(captor, BlacksiteCombatPolicy.CaptureKillRawDamage);
            return held.isEnemyDead || held.ReplicatedDead;
        }

        private static void EndHold(EnemyAI captor, Hold hold, string reason)
        {
            Holds.Remove(captor);
            var soldier = hold.Soldier;
            if (soldier == null) return;
            if (soldier.PredatorHeldBy(hold.CaptorId))
                soldier.SetPredatorHoldServer(0UL, BlacksitePredatorHoldStage.None);
            Log(soldier, captor, reason);
        }

        private static void Log(BlacksiteSoldierAI soldier, EnemyAI captor, string what)
        {
            if (BlacksiteDiagnostics.Enabled)
                BlacksiteDiagnostics.Log("Monster", $"predator {what} member={soldier.MemberIndex}, captor={(captor != null ? captor.GetType().Name : "destroyed")}, "
                    + $"dead={soldier.isEnemyDead || soldier.ReplicatedDead}.");
        }
    }
}
