using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.ContainmentBreach;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Facility.Lockdown;
using Y4NGZCore.Modules.Net;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static bool _containmentStarted;
        private static bool _containmentCompleted;
        private static bool _containmentFailed;
        private static float _containmentInsideSeconds;
        private static float _containmentNextUpdateTime;
        private static float _containmentLastUpdateTime;
        private static float _containmentLockdownStartTime;
        private static float _containmentNextPowerRestoreTime;
        private static BreakerBox _containmentBreakerBox;
        private static float _containmentNextBreakerSearch;
        // Fixed length of the wave-start alarm pulse (blackout + fixture/lens
        // strobe); presentation only, never detection-driven.
        private const float ContainmentWaveAlarmPulseSeconds = 7f;
        private const float ContainmentInteriorWipeDebounceSeconds = 1.5f;
        private const float ContainmentActiveSnapshotIntervalSeconds = 1.0f;
        private static int _containmentWave;
        // A wave's enemies spawn one per containment tick instead of all in the
        // wave-start frame: SpawnEnemyGameObject on a modded enemy prefab can stall
        // the ContractBranch for 20-60 ms.
        private static int _containmentPendingWaveSpawns;
        private static int _containmentPendingWave;
        private static float _containmentSpawnDeadline;
        private static float _containmentPoolRetryAt;
        private static ContainmentApproach _containmentApproach;
        private static bool _containmentWithdrawn;
        private static int _containmentWarningStage;
        private static Vector3 _containmentLastVent;
        // Highest wave already credited as survived, so a wave pays exactly once.
        private static int _containmentCreditedWave;
        private static System.Random _containmentRandom;
        private static List<ContainmentEnemyCandidate> _containmentEnemyPool;
        private static bool _containmentLockedDown;
        // Host-replicated wave config and phase state so clients stay locked to the host's
        // clock during prediction and when joining a round.
        private static int _containmentHostWaveCount;
        private static int _containmentHostWaveDurationSeconds;
        private static bool _containmentClientSynced;
        private static ContainmentBreachPhase _containmentClientPhase;
        private static float _containmentNextSnapshotAt;
        private static float _containmentEmptyInsideSince = -1f;
        // True while the Containment Breach contract itself is holding the
        // lockdown gates closed. Other lockdown users (protocol drill, CCTV
        // alarm) must not release the shared gates while this holds.
        internal static bool ContainmentLockdownHeld => _containmentLockedDown && !_containmentCompleted && !_containmentFailed;
        private static bool _containmentPowerRestored;

        internal static int GetContainmentWaveCountForCurrentMoon()
        {
            if (_containmentHostWaveCount > 0)
                return Mathf.Clamp(_containmentHostWaveCount, 1, 8);

            return Mathf.Clamp(ContractsBootstrap.ContainmentBalance.ForRisk(GetCurrentRiskTier()).WaveCount.Value, 1, 8);
        }

        internal static int GetContainmentWaveDurationSecondsForCurrentMoon()
        {
            if (_containmentHostWaveDurationSeconds > 0)
                return Mathf.Clamp(_containmentHostWaveDurationSeconds, 15, 300);

            return Mathf.Clamp(ContractsBootstrap.ContainmentBalance.ForRisk(GetCurrentRiskTier()).WaveDurationSeconds.Value, 15, 300);
        }

        /// <summary>Round-lifetime BreakerBox cache for the Containment power keep-alive.
        /// Unity's overloaded null check covers destruction, so a destroyed
        /// breaker falls back to one fresh scan.</summary>
        private static BreakerBox ResolveContainmentBreakerBox()
        {
            if (_containmentBreakerBox == null && Time.time >= _containmentNextBreakerSearch)
            {
                _containmentBreakerBox = UnityEngine.Object.FindObjectOfType<BreakerBox>();
                // Interiors without a breaker must not pay for a scene search on every power check.
                _containmentNextBreakerSearch = _containmentBreakerBox == null ? Time.time + 5f : 0f;
            }
            return _containmentBreakerBox;
        }

        private static void EnsureContainmentInteriorPowerOn(string reason)
        {
            if (GetCurrentContract() != MoonContractType.ContainmentBreach)
                return;

            // While the CCTV security alarm (or a protocol drill) blackout holds the
            // interior lights off, this 1 Hz restore loop would fight it: snapping every
            // powered light back on while the blackout slams it off again reads as facility-wide
            // flicker with the vanilla zap SFX on the alarm beat. The blackout restores power
            // itself when it ends, so stand down while it is holding the lights. Both sides run
            // locally on every machine off the replicated alarm state, so no extra sync is needed.
            if (LethalCctvCompat.SecurityLightPulseActive)
                return;

            float now = Time.time;
            if (now < _containmentNextPowerRestoreTime)
                return;

            _containmentNextPowerRestoreTime = now + 1f;

            var round = RoundManager.Instance;
            if (round == null)
                return;

            EnsurePoweredLightListsRefreshed(round);

            int poweredLights = round.allPoweredLights != null ? round.allPoweredLights.Count : 0;
            int enabledLights = 0;
            if (round.allPoweredLights != null)
            {
                for (int i = 0; i < round.allPoweredLights.Count; i++)
                {
                    Light light = round.allPoweredLights[i];
                    if (light != null && light.enabled)
                        enabledLights++;
                }
            }

            // There is one breaker per interior and it lives as long as the round,
            // so it is resolved once and re-resolved only if it is destroyed.
            BreakerBox breaker = ResolveContainmentBreakerBox();
            bool breakerOff = breaker != null && (!breaker.isPowerOn || breaker.leversSwitchedOff > 0);
            bool lightsOff = poweredLights > 0 && enabledLights < poweredLights;

            // The animator sweep only decides whether to act; if the breaker or the light
            // list already says power is off, the answer is settled and the sweep is skipped.
            bool hasAnimatorOff = false;
            if (!breakerOff && !lightsOff && round.allPoweredLightsAnimators != null)
            {
                for (int i = 0; i < round.allPoweredLightsAnimators.Count; i++)
                {
                    Animator animator = round.allPoweredLightsAnimators[i];
                    if (animator != null && !animator.GetBool(BlackoutFixturePoweredParameter))
                    {
                        hasAnimatorOff = true;
                        break;
                    }
                }
            }

            if (!breakerOff && !lightsOff && !hasAnimatorOff)
                return;

            if (breaker != null)
            {
                breaker.leversSwitchedOff = 0;
                breaker.isPowerOn = true;
                if (breaker.breakerBoxHum != null && !breaker.breakerBoxHum.isPlaying)
                    breaker.breakerBoxHum.Play();
            }

            if (round.IsServer)
                round.SwitchPower(on: true);
            else
                round.TurnOnAllLights(on: true);

            SetPoweredLightAnimators(on: true);
            SetPoweredLights(on: true);

            string message =
                $"[MoonContracts] Containment power restored ({reason}): lights={enabledLights}/{poweredLights}, breakerOff={breakerOff}, animatorOff={hasAnimatorOff}.";
            if (_containmentPowerRestored)
                ContractsBootstrap.Log?.LogDebug(message);
            else
                ContractsBootstrap.Log?.LogInfo(message);
            _containmentPowerRestored = true;
        }

        private static List<MoonContractObjective> GetContainmentBreachObjectives()
        {
            int required = GetContainmentRequiredSeconds();
            int interval = GetContainmentWaveDurationSecondsForCurrentMoon();
            int totalWaves = GetContainmentTotalWaves();
            var objectives = new List<MoonContractObjective>();
            if (_containmentFailed)
            {
                objectives.Add(new MoonContractObjective(
                    "CONTAINMENT BREACH FAILED",
                    0, 1, failed: true, kind: MoonContractObjectiveKind.Status, key: "containment.failed", lost: true));
            }
            for (int wave = 1; wave <= totalWaves; wave++)
            {
                int target = Mathf.Min(required, wave * interval);
                bool complete = !_containmentFailed && (_containmentCompleted || _containmentInsideSeconds >= target);
                int remaining = Mathf.Max(0, Mathf.CeilToInt(target - _containmentInsideSeconds));
                if (wave == 1 && !_containmentLockedDown && !complete && !_containmentFailed)
                {
                    string prompt = ContractActionText.BeforeLockdown(_containmentStarted);
                    int seconds = Mathf.CeilToInt(_containmentLockdownStartTime - Time.time);
                    if (_containmentStarted && seconds > 0)
                        prompt = $"Lockdown in {FormatCountdown(seconds)} \u00B7 Stay inside";
                    objectives.Add(new MoonContractObjective(prompt, 0, 1, key: "containment.wave.1",
                        wakeOnTextChange: !_containmentStarted || seconds <= 0));
                    continue;
                }
                if (_containmentLockedDown && wave == _containmentWave + 1 && _containmentInsideSeconds >= target - interval)
                {
                    objectives.Add(new MoonContractObjective("Stay inside for the next wave", 0, 1,
                        key: $"containment.wave.{wave}", wakeOnTextChange: true));
                    continue;
                }
                string text = $"Survive wave {wave}";
                if (!complete && !_containmentFailed) text += $" \u00B7 {FormatCountdown(remaining)}";
                objectives.Add(new MoonContractObjective(text, complete ? 1 : 0, 1,
                    failed: _containmentFailed && !complete,
                    key: $"containment.wave.{wave}"));
            }
            return objectives;
        }

        private static void UpdateContainmentBreach()
        {
            if (_containmentCompleted || _containmentFailed || _containmentWithdrawn) return;
            float now = Time.time;
            if (now < _containmentNextUpdateTime) return;
            _containmentNextUpdateTime = now + 0.25f;
            float elapsed = _containmentLastUpdateTime > 0f ? Mathf.Max(0f, now - _containmentLastUpdateTime) : 0f;
            _containmentLastUpdateTime = now;

            LockdownGates.EnsurePrepared();
            EnsureContainmentInteriorPowerOn("containment update");
            bool playerInside = AnyPlayerInsideFactory();
            if (!NetworkRole.IsServerOrNotListening())
            {
                if (_containmentLockedDown && playerInside)
                    _containmentInsideSeconds = ContainmentBreachRules.Advance(_containmentInsideSeconds,
                        elapsed, _containmentWave, _containmentHostWaveDurationSeconds, predicting: true);
                else if (_containmentStarted && !_containmentLockedDown)
                    TickContainmentWarning(now);
                return;
            }

            if (!_containmentStarted)
            {
                if (!playerInside) return;
                _containmentHostWaveCount = GetContainmentWaveCountForCurrentMoon();
                _containmentHostWaveDurationSeconds = GetContainmentWaveDurationSecondsForCurrentMoon();
                _containmentStarted = true;
                _containmentRandom = new System.Random((StartOfRound.Instance?.randomMapSeed ?? 0) ^ 918273);
                _containmentApproach = new ContainmentApproach(_containmentRandom.Next());
                _containmentLockdownStartTime = now + ContainmentBreachRules.WarningSeconds;
                LockdownGates.Prepare();
                SendContainmentStateSnapshot();
            }

            if (!_containmentLockedDown)
            {
                TickContainmentWarning(now);
                if (now < _containmentLockdownStartTime || !playerInside) return;
            }
            else
            {
                if (ContainmentBreachRules.ShouldFailOnInteriorWipe(true, _containmentCompleted, _containmentFailed, playerInside))
                {
                    if (_containmentEmptyInsideSince < 0f) _containmentEmptyInsideSince = now;
                    else if (now - _containmentEmptyInsideSince >= ContainmentInteriorWipeDebounceSeconds)
                        EndContainment(ContainmentBreachPhase.Failed);
                    return;
                }
                _containmentEmptyInsideSince = -1f;
                try
                {
                    ContainmentWaveHunter.Tick();
                }
                catch (System.Exception e)
                {
                    // An enemy mod can reject a location hint. Never let that hold the doors shut.
                    if (Y4NGZCore.Diagnostics.LogGate.Once("Contracted.Containment.hunt"))
                        ContractsBootstrap.Log?.LogWarning($"[Containment] Location pulse failed: {e.Message}");
                }
                _containmentInsideSeconds = ContainmentBreachRules.Advance(_containmentInsideSeconds,
                    elapsed, _containmentWave, _containmentHostWaveDurationSeconds);
                if (_containmentInsideSeconds >= GetContainmentRequiredSeconds())
                {
                    EndContainment(ContainmentBreachPhase.Completed);
                    return;
                }
            }

            int target = ContainmentBreachRules.TargetWaveForInsideProgress(
                _containmentInsideSeconds, _containmentHostWaveDurationSeconds, _containmentHostWaveCount);
            // If a long frame spans both the retry deadline and a wave boundary,
            // discard the old wave's unfilled slots before beginning the new one.
            if (target > _containmentWave && (_containmentPendingWaveSpawns == 0
                || _containmentPendingWave != target))
            {
                _containmentPendingWave = target;
                CreditContainmentWavesUpTo(_containmentWave);
                _containmentPendingWaveSpawns = Mathf.Clamp(
                    ContractsBootstrap.ContainmentBalance.ForRisk(GetCurrentRiskTier()).EnemiesPerWave.Value, 1, 8);
                _containmentSpawnDeadline = now + ContainmentBreachRules.SpawnWindowSeconds;
                _containmentEnemyPool = null;
            }
            if (_containmentPendingWaveSpawns > 0)
            {
                bool spawned = TrySpawnContainmentEnemy(target, out Vector3 vent);
                if (spawned) _containmentPendingWaveSpawns--;
                if (target > _containmentWave)
                {
                    switch (ContainmentBreachRules.StartDecision(playerInside, spawned, now, _containmentSpawnDeadline))
                    {
                        case WaveStart.Withdraw:
                            EndContainment(ContainmentBreachPhase.Withdrawn);
                            return;
                        case WaveStart.Begin:
                            _containmentWave = target;
                            _containmentLastVent = vent;
                            if (!_containmentLockedDown)
                            {
                                _containmentLockedDown = true;
                                LockdownGates.Begin();
                            }
                            _containmentNextSnapshotAt = now;
                            TriggerContainmentWavePresentation(vent);
                            break;
                    }
                }
                if (now >= _containmentSpawnDeadline) _containmentPendingWaveSpawns = 0;
            }

            if (now >= _containmentNextSnapshotAt)
            {
                _containmentNextSnapshotAt = now + ContainmentActiveSnapshotIntervalSeconds;
                SendContainmentStateSnapshot();
            }
        }

        private static void TickContainmentWarning(float now)
        {
            float remaining = _containmentLockdownStartTime - now;
            int stage = ContainmentBreachRules.WarningStage(remaining);
            if (stage <= _containmentWarningStage) return;
            _containmentWarningStage = stage;
            if (remaining > 0f) ContainmentBreachDirector.Warn();
        }

        private static void ReleaseInterruptedContainment()
        {
            if (!_containmentStarted || _containmentCompleted || _containmentFailed || _containmentWithdrawn) return;
            _containmentWithdrawn = true;
            ReleaseContainment();
        }

        private static void ReleaseContainment()
        {
            _containmentLockedDown = false;
            _containmentPendingWaveSpawns = 0;
            _containmentEmptyInsideSince = -1f;
            ContainmentWaveHunter.Release();
            LockdownGates.End();
        }

        private static void EndContainment(ContainmentBreachPhase phase)
        {
            _containmentFailed = phase == ContainmentBreachPhase.Failed;
            _containmentCompleted = phase == ContainmentBreachPhase.Completed;
            _containmentWithdrawn = phase == ContainmentBreachPhase.Withdrawn;
            ReleaseContainment();
            if (_containmentCompleted) CreditContainmentWavesUpTo(_containmentWave);
            // Send before replacing the assignment. The assignment transition is a second
            // release path for a peer which missed the terminal snapshot.
            SendContainmentStateSnapshot();
            if (_containmentWithdrawn)
                DisableCurrentContractForRound(MoonContractType.ContainmentBreach,
                    $"no viable spawn for wave {_containmentWave + 1} within {ContainmentBreachRules.SpawnWindowSeconds}s");
            ShowContainmentResult(phase);
            ContractsBootstrap.Log?.LogInfo($"[Containment] {phase} after {_containmentWave} confirmed wave(s).");
        }

        private static void ShowContainmentResult(ContainmentBreachPhase phase)
        {
            if (phase == ContainmentBreachPhase.Failed)
                HUDManager.Instance?.DisplayTip("Containment Breach failed", "No survivors remain inside. Lockdown released.", true);
            else if (phase == ContainmentBreachPhase.Withdrawn)
                HUDManager.Instance?.DisplayTip("Containment canceled", "No breach detected. Resume salvage.");
        }

        /// <summary>
        /// Publishes one ContainmentBreachWaveSurvived per wave that has closed and not yet been
        /// credited. Server-authoritative through <c>BroadcastServer</c>; a client's copy of this
        /// tick publishes nothing and receives the host's mirror instead.
        /// </summary>
        private static void CreditContainmentWavesUpTo(int lastClosedWave)
        {
            int total = GetContainmentTotalWaves();
            for (int wave = _containmentCreditedWave + 1; wave <= Mathf.Min(lastClosedWave, total); wave++)
                ContractProgressionEvents.PublishContainmentBreachWaveSurvived(wave, total);

            if (lastClosedWave > _containmentCreditedWave)
                _containmentCreditedWave = Mathf.Min(lastClosedWave, total);
        }

        private static ContainmentBreachPhase ResolveHostContainmentPhase()
        {
            if (_containmentWithdrawn) return ContainmentBreachPhase.Withdrawn;
            if (_containmentCompleted) return ContainmentBreachPhase.Completed;
            if (_containmentFailed) return ContainmentBreachPhase.Failed;
            if (_containmentLockedDown) return ContainmentBreachPhase.LockedDown;
            if (_containmentStarted) return ContainmentBreachPhase.Countdown;
            return ContainmentBreachPhase.Idle;
        }

        private static void SendContainmentStateSnapshot()
        {
            CustomMessagingManager manager = NetworkManager.Singleton?.CustomMessagingManager;
            if (manager == null || NetworkManager.Singleton?.IsServer != true)
                return;
            if (GetCurrentContract() != MoonContractType.ContainmentBreach)
                return;

            GetLguTrailerRound(out int roundSeed, out int roundLevelId);
            ContainmentBreachPhase phase = ResolveHostContainmentPhase();
            byte totalWaves = (byte)Mathf.Clamp(
                _containmentHostWaveCount > 0 ? _containmentHostWaveCount : GetContainmentWaveCountForCurrentMoon(),
                1, 8);
            short waveDuration = (short)Mathf.Clamp(
                _containmentHostWaveDurationSeconds > 0 ? _containmentHostWaveDurationSeconds : GetContainmentWaveDurationSecondsForCurrentMoon(),
                15, 300);
            byte currentWave = (byte)Mathf.Clamp(_containmentWave, 0, totalWaves);

            using (var writer = new FastBufferWriter(sizeof(int) * 2 + sizeof(byte) * 3 + sizeof(short) + sizeof(float) * 5, Allocator.Temp))
            {
                writer.WriteValueSafe(roundSeed);
                writer.WriteValueSafe(roundLevelId);
                writer.WriteValueSafe((byte)phase);
                writer.WriteValueSafe(totalWaves);
                writer.WriteValueSafe(waveDuration);
                writer.WriteValueSafe(currentWave);
                writer.WriteValueSafe(_containmentInsideSeconds);
                // Append to the v1 prefix. A receiver without the trailer still knows the phase.
                writer.WriteValueSafe(Mathf.Clamp(_containmentLockdownStartTime - Time.time, 0f, ContainmentBreachRules.WarningSeconds));
                writer.WriteValueSafe(_containmentLastVent.x);
                writer.WriteValueSafe(_containmentLastVent.y);
                writer.WriteValueSafe(_containmentLastVent.z);
                manager.SendNamedMessageToAll(ContainmentStateSnapshotMessage, writer, NetworkDelivery.ReliableSequenced);
            }
        }

        private static void OnContainmentStateSnapshot(ulong senderClientId, FastBufferReader reader)
        {
            if (senderClientId != NetworkManager.ServerClientId || NetworkManager.Singleton?.IsServer == true)
                return;
            if (reader.Length - reader.Position < sizeof(int) * 2 + sizeof(byte) * 3 + sizeof(short) + sizeof(float))
                return;

            reader.ReadValueSafe(out int roundSeed);
            reader.ReadValueSafe(out int roundLevelId);
            reader.ReadValueSafe(out byte phaseByte);
            reader.ReadValueSafe(out byte totalWaves);
            reader.ReadValueSafe(out short waveDuration);
            reader.ReadValueSafe(out byte currentWave);
            reader.ReadValueSafe(out float insideSeconds);

            GetLguTrailerRound(out int currentSeed, out int currentLevelId);
            if (roundSeed != currentSeed || roundLevelId != currentLevelId)
                return;
            var phase = (ContainmentBreachPhase)phaseByte;
            var previous = _containmentClientPhase;
            if (_containmentWithdrawn || !IsContractRuntimeActive() || GetCurrentContract() != MoonContractType.ContainmentBreach
                || !ContainmentBreachRules.AcceptSnapshot(previous, _containmentWave,
                phase, currentWave, totalWaves, waveDuration, insideSeconds)) return;

            float warning = 0f;
            Vector3? vent = null;
            if (reader.Length - reader.Position >= sizeof(float) * 4)
            {
                reader.ReadValueSafe(out warning);
                reader.ReadValueSafe(out float x);
                reader.ReadValueSafe(out float y);
                reader.ReadValueSafe(out float z);
                if (float.IsNaN(warning) || warning < 0 || warning > ContainmentBreachRules.WarningSeconds
                    || float.IsNaN(x + y + z) || float.IsInfinity(x + y + z)) return;
                vent = new Vector3(x, y, z);
            }
            bool quiet = ContainmentBreachRules.ShouldSuppressLateJoinReplay(_containmentClientSynced, phase);
            int previousWave = _containmentWave;
            _containmentClientSynced = true;
            _containmentClientPhase = phase;
            _containmentHostWaveCount = totalWaves;
            _containmentHostWaveDurationSeconds = waveDuration;
            _containmentInsideSeconds = Mathf.Min(insideSeconds, totalWaves * waveDuration);
            _containmentWave = currentWave;
            _containmentLastUpdateTime = Time.time;
            _containmentStarted = phase != ContainmentBreachPhase.Idle;

            if (phase == ContainmentBreachPhase.Countdown)
            {
                _containmentLockdownStartTime = Time.time + warning;
                if (previous == ContainmentBreachPhase.Idle) LockdownGates.Prepare();
                TickContainmentWarning(Time.time);
            }
            else if (phase == ContainmentBreachPhase.LockedDown)
            {
                if (!_containmentLockedDown)
                {
                    _containmentLockedDown = true;
                    if (quiet) ContainmentBreachDirector.ResumeLockdown();
                    else LockdownGates.Begin();
                }
                if (!quiet && currentWave > previousWave)
                    TriggerContainmentWavePresentation(vent);
            }
            else if (phase >= ContainmentBreachPhase.Completed && previous != phase)
            {
                _containmentCompleted = phase == ContainmentBreachPhase.Completed;
                _containmentFailed = phase == ContainmentBreachPhase.Failed;
                _containmentWithdrawn = phase == ContainmentBreachPhase.Withdrawn;
                // A terminal snapshot can be a joiner's first sight of this contract. That
                // client has no Containment gate to release and another event may own one.
                if (previous == ContainmentBreachPhase.Countdown || previous == ContainmentBreachPhase.LockedDown)
                    ReleaseContainment();
                if (!quiet) ShowContainmentResult(phase);
            }
        }

        private static void TriggerContainmentWavePresentation(Vector3? vent)
        {
            try
            {
                if (vent.HasValue) ContainmentBreachDirector.AnnounceVent(vent.Value);
                LethalCctvCompat.BeginContainmentWavePulse(ContainmentWaveAlarmPulseSeconds);
            }
            catch (System.Exception e)
            {
                if (Y4NGZCore.Diagnostics.LogGate.Once("Contracted.Containment.waveCue"))
                    ContractsBootstrap.Log?.LogWarning($"[Containment] Wave cue failed: {e.Message}");
            }
        }

        private static int GetContainmentTotalWaves()
        {
            return GetContainmentWaveCountForCurrentMoon();
        }

        private static int GetContainmentRequiredSeconds()
        {
            return Mathf.Max(1, GetContainmentTotalWaves() * GetContainmentWaveDurationSecondsForCurrentMoon());
        }

        private static bool TrySpawnContainmentEnemy(int wave, out Vector3 position)
        {
            position = default;
            var round = RoundManager.Instance;
            if (round == null || !round.IsServer || round.currentLevel?.Enemies == null) return false;
            EnemyVent vent;
            try
            {
                if (_containmentEnemyPool == null || (_containmentEnemyPool.Count == 0 && Time.time >= _containmentPoolRetryAt))
                {
                    _containmentEnemyPool = ResolveContainmentEnemyPool(round);
                    _containmentPoolRetryAt = Time.time + 1f;
                }
                if (_containmentEnemyPool.Count == 0) return false;
                var candidate = PickContainmentEnemy();
                int index = candidate.EnemyIndex;
                var entries = round.currentLevel.Enemies;
                if (index < 0 || index >= entries.Count || candidate.Type == null || entries[index]?.enemyType != candidate.Type
                    || entries[index].rarity <= 0 || candidate.Type.spawningDisabled || candidate.Type.enemyPrefab == null)
                {
                    _containmentEnemyPool = null;
                    return false;
                }
                // Match EnemyAI.GetAINodes, including the size limits vanilla applies in Start.
                var agent = candidate.Type.enemyPrefab.GetComponent<NavMeshAgent>();
                var filter = new NavMeshQueryFilter
                {
                    agentTypeID = agent.agentTypeID,
                    areaMask = round.GetLayermaskForEnemySizeLimit(candidate.Type, true, agent.areaMask)
                };
                if (!_containmentApproach.TryFind(round.allEnemyVents, _containmentHostWaveDurationSeconds,
                    filter, out vent, out var destination)) return false;
                position = vent.floorNode.position;
                var spawned = round.SpawnEnemyGameObject(position, vent.floorNode.eulerAngles.y, index);
                if (!ContainmentWaveHunter.Register(spawned, wave, destination)) return false;
            }
            catch (System.Exception e)
            {
                if (Y4NGZCore.Diagnostics.LogGate.Once("Contracted.Containment.spawn"))
                    ContractsBootstrap.Log?.LogWarning($"[Containment] Wave {wave} spawn failed: {e.Message}");
                return false;
            }

            // A presentation failure cannot turn an existing member into a retry.
            try
            {
                if (!vent.occupied) vent.OpenVentClientRpc();
                round.PlayAudibleNoise(position, 22f, 0.7f);
            }
            catch (System.Exception e)
            {
                if (Y4NGZCore.Diagnostics.LogGate.Once("Contracted.Containment.vent"))
                    ContractsBootstrap.Log?.LogWarning($"[Containment] Vent cue failed: {e.Message}");
            }
            ContractsBootstrap.Log?.LogInfo($"[Containment] Wave {wave} confirmed a routed spawn at {position}.");
            return true;
        }

        private static List<ContainmentEnemyCandidate> ResolveContainmentEnemyPool(RoundManager round)
        {
            string excludedConfig = ContractsBootstrap.ContainmentBalance?.ExcludedWaveEnemies?.Value
                ?? ContainmentBreachRules.DefaultExcludedWaveEnemies;
            var filteredPool = new List<ContainmentEnemyCandidate>();
            var entries = round.currentLevel.Enemies;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var enemy = entry?.enemyType;
                if (enemy == null || entry.rarity <= 0 || enemy.spawningDisabled || enemy.enemyPrefab == null
                    || enemy.isOutsideEnemy || enemy.isDaytimeEnemy
                    || ContainmentBreachRules.IsEnemyExcluded(enemy.enemyName, enemy.enemyPrefab.name, excludedConfig)
                    || enemy.enemyPrefab.GetComponent<EnemyAI>() == null
                    || enemy.enemyPrefab.GetComponent<NavMeshAgent>() == null
                    || enemy.enemyPrefab.GetComponent<NetworkObject>() == null)
                    continue;
                filteredPool.Add(new ContainmentEnemyCandidate(i, entry.rarity, enemy));
            }
            return filteredPool;
        }

        private static ContainmentEnemyCandidate PickContainmentEnemy()
        {
            long total = 0;
            foreach (var candidate in _containmentEnemyPool) total += candidate.Rarity;
            long roll = (long)(_containmentRandom.NextDouble() * total);
            foreach (var candidate in _containmentEnemyPool)
            {
                if (roll < candidate.Rarity) return candidate;
                roll -= candidate.Rarity;
            }
            return _containmentEnemyPool[_containmentEnemyPool.Count - 1];
        }

        private readonly struct ContainmentEnemyCandidate
        {
            internal readonly int EnemyIndex;
            internal readonly int Rarity;
            internal readonly EnemyType Type;

            internal ContainmentEnemyCandidate(int enemyIndex, int rarity, EnemyType type)
            {
                Type = type;
                EnemyIndex = enemyIndex;
                Rarity = rarity;
            }
        }

        private static bool AnyPlayerInsideFactory()
        {
            var players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null || players.Length == 0)
                return false;

            foreach (var player in players)
            {
                if (player != null && player.isPlayerControlled && !player.isPlayerDead && player.isInsideFactory)
                    return true;
            }
            return false;
        }
    }
}
