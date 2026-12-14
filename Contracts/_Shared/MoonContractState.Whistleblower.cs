using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.Whistleblower;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private const float WhistleblowerGuardSweepIntervalSeconds = 2f;
        private static float _nextWhistleblowerGuardSweepAt;
        private static readonly List<EnemyAI> WhistleblowerEnemySweepBuffer = new List<EnemyAI>();
        private static WhistleblowerEnemyAI _whistleblowerEnemy;
        private static int _whistleblowerEscapeCount;
        private static bool _whistleblowerNeutralized;

        internal static bool IsOpenWitness(WhistleblowerEnemyAI enemy) =>
            !_whistleblowerExtracted && !_whistleblowerNeutralized && _whistleblowerEnemy == enemy
            && GetCurrentContract() == MoonContractType.Whistleblower;

        /// <summary>
        /// The live witness, or null. BlacksiteObjectiveManifestController.Discover
        /// needs him to register the escort objective at all; the field
        /// is private and every other reader is inside this class.
        /// </summary>
        internal static WhistleblowerEnemyAI ActiveWhistleblower => _whistleblowerEnemy;
        // The spawned-enemy scan only has to notice a spawn, so it runs on a 0.5 s window
        // and remembers the enemies it has already rejected.
        private const float WhistleblowerEnemyScanIntervalSeconds = 0.5f;
        private static float _nextWhistleblowerEnemyScanAt;
        private static readonly HashSet<int> WhistleblowerScanRejectedEnemies = new HashSet<int>();

        private static bool ShouldRunWhistleblowerGuardSweep(MoonContractType currentContract, bool runtimeContractChanged)
        {
            if (currentContract == MoonContractType.Whistleblower)
                return false;

            float now = Time.unscaledTime;
            if (!runtimeContractChanged && now < _nextWhistleblowerGuardSweepAt)
                return false;

            _nextWhistleblowerGuardSweepAt = now + WhistleblowerGuardSweepIntervalSeconds;
            return true;
        }

        private static void ClearWhistleblowerEnemyReference()
        {
            _whistleblowerEnemy = null;
        }

        private static void UpdateWhistleblowerContract()
        {
            EnsureWhistleblowerTarget();
        }

        internal static void EnsureWhistleblowerTarget()
        {
            if (GetCurrentContract() != MoonContractType.Whistleblower)
                return;
            if (_whistleblowerNeutralized || _whistleblowerExtracted)
                return;
            // Nothing below is meaningful before the ship is down, and the placement search
            // underneath hits GameObject.FindGameObjectsWithTag("AINode").
            var start = StartOfRound.Instance;
            if (start == null || !start.shipHasLanded || start.inShipPhase)
                return;

            var round = RoundManager.Instance;
            bool canPlace = round != null
                && round.IsServer
                && WhistleblowerEnemyRegistry.Registered
                && WhistleblowerEnemyRegistry.EnemyType != null;

            // The sliced placement scan has to advance on its own clock. Everything below this
            // point is behind the 0.5 s enemy-scan window, so leaving the pump down there would
            // hand it one 1.5 ms slice per half second — minutes to resolve a few hundred AI
            // nodes. The pump only measures and latches; it never spawns, so it cannot race the
            // spawn decision below, which still requires a fresh "no whistleblower exists"
            // verdict from the throttled scan. Once latched, the call below is a lookup.
            if (canPlace)
                TryGetWhistleblowerSpawnPlacement(out _, out _);

            if (TryCacheActiveWhistleblowerEnemy(out bool scanned))
                return;
            // The scan is throttled; without fresh evidence that no whistleblower exists,
            // spawning would risk a duplicate on the frames between scan windows.
            if (!scanned)
                return;

            if (!canPlace)
                return;
            if (!TryGetWhistleblowerSpawnPlacement(out Vector3 position, out Quaternion rotation))
                return;

            var spawned = round.SpawnEnemyGameObject(position, rotation.eulerAngles.y, -1, WhistleblowerEnemyRegistry.EnemyType);
            if (spawned.TryGet(out NetworkObject networkObject))
                _whistleblowerEnemy = networkObject.GetComponent<WhistleblowerEnemyAI>()
                    ?? networkObject.GetComponentInChildren<WhistleblowerEnemyAI>();

            if (_whistleblowerEnemy != null)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Whistleblower enemy spawned at {FormatVector(position)}.");
            else
                ContractsBootstrap.Log?.LogWarning("[MoonContracts] Whistleblower spawn returned no WhistleblowerEnemyAI component.");
        }

        internal static bool ShouldAllowWhistleblowerSpawn(EnemyType enemyType)
        {
            if (!IsWhistleblowerEnemyType(enemyType))
                return true;

            bool allowed = GetCurrentContract() == MoonContractType.Whistleblower;
            if (!allowed)
            {
                ClearWhistleblowerEnemyReference();
                RemoveWhistleblowerFromLevelSpawnPools($"blocked spawn while current contract is {GetCurrentContract()}");
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Blocked Whistleblower spawn while current contract is {GetCurrentContract()}.");
            }

            return allowed;
        }

        private static bool IsWhistleblowerEnemyType(EnemyType enemyType)
        {
            if (enemyType == null)
                return false;
            if (WhistleblowerEnemyRegistry.EnemyType != null && enemyType == WhistleblowerEnemyRegistry.EnemyType)
                return true;
            return string.Equals(enemyType.enemyName, WhistleblowerEnemyRegistry.EnemyName, StringComparison.OrdinalIgnoreCase);
        }

        private static void RemoveWhistleblowerFromLevelSpawnPools(
            string reason,
            MoonContractType activeContract,
            bool useActiveContractReason)
        {
            SelectableLevel level = RoundManager.Instance?.currentLevel ?? StartOfRound.Instance?.currentLevel;
            if (level?.Enemies == null || level.Enemies.Count == 0)
                return;

            int removed = level.Enemies.RemoveAll(entry => entry != null && IsWhistleblowerEnemyType(entry.enemyType));
            if (removed > 0)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts] Removed {removed} Whistleblower entr{(removed == 1 ? "y" : "ies")} from indoor spawn pool ({FormatWhistleblowerGuardReason(reason, activeContract, useActiveContractReason)}).");
            }
        }

        private static void RemoveWhistleblowerFromLevelSpawnPools(MoonContractType activeContract)
        {
            RemoveWhistleblowerFromLevelSpawnPools(null, activeContract, useActiveContractReason: true);
        }

        private static void RemoveWhistleblowerFromLevelSpawnPools(string reason)
        {
            RemoveWhistleblowerFromLevelSpawnPools(reason, MoonContractType.None, useActiveContractReason: false);
        }

        private static void RemoveNonContractWhistleblowers(
            string reason,
            MoonContractType activeContract,
            bool useActiveContractReason)
        {
            var round = RoundManager.Instance;
            if (round == null || !round.IsServer || round.SpawnedEnemies == null)
                return;

            WhistleblowerEnemySweepBuffer.Clear();
            WhistleblowerEnemySweepBuffer.AddRange(round.SpawnedEnemies);
            string formattedReason = null;

            try
            {
                for (int i = 0; i < WhistleblowerEnemySweepBuffer.Count; i++)
                {
                    EnemyAI enemy = WhistleblowerEnemySweepBuffer[i];
                    if (enemy == null)
                        continue;

                    EnemyType enemyType = enemy.enemyType;
                    if (enemyType != null && !IsWhistleblowerEnemyType(enemyType))
                        continue;

                    var whistleblower = enemy as WhistleblowerEnemyAI
                        ?? enemy.GetComponent<WhistleblowerEnemyAI>()
                        ?? enemy.GetComponentInChildren<WhistleblowerEnemyAI>();
                    if (whistleblower == null)
                        continue;

                    if (!IsWhistleblowerEnemyType(whistleblower.enemyType))
                        continue;

                    NetworkObject networkObject = whistleblower.NetworkObject;
                    if (networkObject != null && networkObject.IsSpawned)
                        networkObject.Despawn(destroy: true);
                    else
                        UnityEngine.Object.Destroy(whistleblower.gameObject);

                    if (_whistleblowerEnemy == whistleblower)
                        ClearWhistleblowerEnemyReference();

                    formattedReason ??= FormatWhistleblowerGuardReason(reason, activeContract, useActiveContractReason);
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Removed non-contract Whistleblower ({formattedReason}).");
                }
            }
            finally
            {
                WhistleblowerEnemySweepBuffer.Clear();
            }
        }

        private static void RemoveNonContractWhistleblowers(MoonContractType activeContract)
        {
            RemoveNonContractWhistleblowers(null, activeContract, useActiveContractReason: true);
        }

        private static string FormatWhistleblowerGuardReason(
            string reason,
            MoonContractType activeContract,
            bool useActiveContractReason)
        {
            if (!string.IsNullOrWhiteSpace(reason))
                return reason;
            return useActiveContractReason ? $"active contract is {activeContract}" : "unspecified reason";
        }

        /// <param name="scanned">True when the spawned-enemy list was actually walked on
        /// this call. False means the 0.5 s scan window has not reopened, so a false return
        /// is "unknown", not "no whistleblower exists".</param>
        private static bool TryCacheActiveWhistleblowerEnemy(out bool scanned)
        {
            scanned = false;
            if (_whistleblowerEnemy != null && !_whistleblowerEnemy.isEnemyDead)
            {
                _whistleblowerEscapeCount = Mathf.Max(_whistleblowerEscapeCount, _whistleblowerEnemy.EscapeCount);
                return true;
            }

            if (_whistleblowerEnemy != null && _whistleblowerEnemy.Neutralized)
            {
                NotifyWhistleblowerNeutralized(_whistleblowerEnemy);
                return true;
            }

            _whistleblowerEnemy = null;

            // Two callers per frame each walk every spawned enemy. Only a newly spawned enemy can
            // change the answer, so the walk runs on a window and skips the enemies a
            // previous window already ruled out.
            float now = Time.time;
            if (now < _nextWhistleblowerEnemyScanAt)
                return false;
            _nextWhistleblowerEnemyScanAt = now + WhistleblowerEnemyScanIntervalSeconds;
            scanned = true;

            var spawned = RoundManager.Instance?.SpawnedEnemies;
            if (spawned == null)
                return false;

            foreach (EnemyAI enemy in spawned)
            {
                if (enemy == null)
                    continue;
                int enemyId = enemy.GetInstanceID();
                if (WhistleblowerScanRejectedEnemies.Contains(enemyId))
                    continue;

                var whistleblower = enemy as WhistleblowerEnemyAI
                    ?? enemy.GetComponent<WhistleblowerEnemyAI>()
                    ?? enemy.GetComponentInChildren<WhistleblowerEnemyAI>();
                if (whistleblower == null)
                {
                    // A plain enemy never grows a WhistleblowerEnemyAI later, so this is
                    // a permanent rejection. A dead one is not cached: it can still be the
                    // whistleblower and the escape/neutralised bookkeeping below needs it.
                    WhistleblowerScanRejectedEnemies.Add(enemyId);
                    continue;
                }

                if (whistleblower.isEnemyDead)
                    continue;

                if (WhistleblowerEnemyRegistry.EnemyType != null && whistleblower.enemyType != WhistleblowerEnemyRegistry.EnemyType)
                    continue;

                _whistleblowerEnemy = whistleblower;
                _whistleblowerEscapeCount = Mathf.Max(_whistleblowerEscapeCount, whistleblower.EscapeCount);
                if (whistleblower.Neutralized) NotifyWhistleblowerNeutralized(whistleblower);
                return true;
            }

            return false;
        }

        internal static void NotifyWhistleblowerEscaped(WhistleblowerEnemyAI enemy, int escapeCount)
        {
            if (enemy == null || GetCurrentContract() != MoonContractType.Whistleblower)
                return;
            if (_whistleblowerEnemy != null && _whistleblowerEnemy != enemy)
                return;

            _whistleblowerEnemy = enemy;
            int previous = _whistleblowerEscapeCount;
            _whistleblowerEscapeCount = Mathf.Clamp(Mathf.Max(_whistleblowerEscapeCount, escapeCount), 0, WhistleblowerEnemyAI.MaxEscapes);
            if (_whistleblowerEscapeCount != previous)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Whistleblower escape {_whistleblowerEscapeCount}/{WhistleblowerEnemyAI.MaxEscapes} confirmed.");
        }

        internal static void NotifyWhistleblowerNeutralized(WhistleblowerEnemyAI enemy)
        {
            if (enemy == null || GetCurrentContract() != MoonContractType.Whistleblower)
                return;
            if (_whistleblowerEnemy != null && _whistleblowerEnemy != enemy)
                return;

            _whistleblowerEnemy = enemy;
            _whistleblowerEscapeCount = Mathf.Max(_whistleblowerEscapeCount, enemy.EscapeCount);
            if (_whistleblowerExtracted || _whistleblowerNeutralized)
                return;
            _whistleblowerNeutralized = true;
            if (enemy.IsServer)
            {
                ulong creditClientId = enemy.CompletionClientId;
                if (creditClientId == ulong.MaxValue)
                    ContractProgressionEvents.PublishWhistleblowerNeutralizedToAll(enemy.NetworkObjectId);
                else
                    ContractProgressionEvents.PublishWhistleblowerNeutralized(creditClientId, enemy.NetworkObjectId);

                ContractsBootstrap.Log?.LogInfo(enemy.Secured
                    ? "[MoonContracts] Witness secured."
                    : "[MoonContracts] Whistleblower neutralized.");
            }
        }

        private static List<MoonContractObjective> GetWhistleblowerObjectives()
        {
            EnsureWhistleblowerTarget();
            if (_whistleblowerEnemy != null)
            {
                _whistleblowerEscapeCount = Mathf.Max(_whistleblowerEscapeCount, _whistleblowerEnemy.EscapeCount);
                if (_whistleblowerEnemy.Neutralized) NotifyWhistleblowerNeutralized(_whistleblowerEnemy);
            }

            // The action can stay available after sight fades. The alert belt
            // carries the escort's position while the witness is in custody.
            bool inSight = _whistleblowerEnemy != null && _whistleblowerEnemy.IsObservedRecently;
            bool inCustody = _whistleblowerEnemy != null && _whistleblowerEnemy.IsInCustody;
            // Outside and still held is the failure clock running. The belt calls it EXTRACTING
            // WITNESS; on the card it only turns the action row lethal.
            bool beingExtracted = inCustody && !_whistleblowerEnemy.IsInsideFacility;
            // Aboard-their-ship comes from the replicated manifest snapshots, so it reads
            // the same on host and clients and reverts if the crew takes him back. Departure does
            // NOT come from there - the latch is raised by the progression channel, because every
            // object that could carry the fact is despawned in the departure's own call stack.
            bool aboard = !_whistleblowerExtracted
                && Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksitePossessionReader
                    .Read(Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteObjectiveKind.Witness).IsAboard;
            return WhistleblowerObjectiveLines.Build(
                inSight, inCustody, beingExtracted, _whistleblowerNeutralized, _whistleblowerExtracted, aboard,
                _whistleblowerEnemy != null && _whistleblowerEnemy.CanSecure,
                _whistleblowerEnemy != null && _whistleblowerEnemy.Secured);
        }

        private static string FormatVector(Vector3 value)
        {
            return $"{value.x:0.0},{value.y:0.0},{value.z:0.0}";
        }
    }
}
