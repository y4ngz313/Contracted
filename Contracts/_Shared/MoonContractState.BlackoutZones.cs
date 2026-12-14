using System;
using System.Collections.Generic;
using System.Linq;
using Y4NGZCompany.Facility.Interior.Placement;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCore.Moons;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static bool _blackoutInitialized;

        private static BreakerBox _blackoutBreaker;

        private static bool _blackoutCompleted;
        private static bool _blackoutUnsupportedThisRound;

        private static readonly List<BlackoutBreakerZone> BlackoutBreakerZones = new List<BlackoutBreakerZone>();

        private static void ResetBlackoutRuntimeState(string reason)
        {
            bool hadBlackoutRuntimeState = _blackoutPowerForced
                || _blackoutInitialized
                || _blackoutBreaker != null
                || BlackoutBreakerZones.Count > 0
                || BlackoutPoweredFixtures.Count > 0
                || BlackoutSuppressedNightVision.Count > 0
                || _blackoutFallbackInit != null
                || _blackoutAwaitingHostBreakers;

            if (_blackoutPowerForced || _blackoutInitialized || _blackoutBreaker != null)
            {
                RestoreBlackoutPower();
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout Audit restored facility power during {reason}.");
            }
            else
            {
                RestoreBlackoutPlayerNightVision();
            }

            // The pending fallback breakers are not in the zone list yet; they go first.
            AbandonBlackoutInit(reason);
            BlackoutInitMeter.Reset();
            ClearBlackoutZoneState(destroySpawnedBreakers: true);
            // A sliced build or a parked client rebuild must not survive the round.
            ResetBlackoutFixtureBuild();
            ClearBlackoutSnapshotRebuild();
            _blackoutBreaker = null;
            _blackoutInitialized = false;
            _poweredLightAnimatorsAbsentThisRound = false;
            _blackoutCompleted = false;
            _blackoutUnresolvedSince = -1f;
            _blackoutUnsupportedThisRound = false;
            _blackoutPowerForced = false;
            _blackoutForceInProgress = false;
            _blackoutNextPowerForceTime = 0f;
            _blackoutNightVisionSweepCursor = 0;
            _blackoutZoneEnforceUntil = 0f;
            // The surge timer resets with the rest, so a client rebuild does not start with a
            // stale deadline and fire its first pulse immediately.
            _blackoutNextAmbientPulseTime = 0f;
            _blackoutAmbientPulseStartTime = 0f;
            _blackoutAmbientPulseEndTime = 0f;
            _blackoutAmbientPulseZoneIndex = -1;
            _blackoutBreakerMapObjectMarkerCount = -1;
            _blackoutBreakerSyncedSourceCount = -1;
            RestoreBlackoutVanillaBreakerSpawnCurves(RoundManager.Instance);

            if (hadBlackoutRuntimeState)
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts] Blackout Audit runtime state cleared ({reason}).");
        }

        private static bool HasInactiveBlackoutState()
        {
            return _blackoutPowerForced
                || _blackoutInitialized
                || _blackoutBreaker != null
                || BlackoutSuppressedNightVision.Count > 0
                // A pending fallback placement that already spawned or claimed something
                // must be cleaned on a contract transition even before power was forced.
                || (_blackoutFallbackInit != null && _blackoutFallbackInit.OwnsWorldObjects);
        }

        private static void ClearInactiveBlackoutState(string reason)
        {
            if (!HasInactiveBlackoutState())
                return;

            ResetBlackoutRuntimeState(reason);
        }

        private static List<MoonContractObjective> GetBlackoutAuditObjectives()
        {
            if (_blackoutUnsupportedThisRound)
            {
                return new List<MoonContractObjective>
                {
                    // Total 1, never 0. A zero total reads as "already complete" to the
                    // card. "Scrap" is the word the rest of the card uses; the shared closing
                    // objective covers the extraction.
                    new MoonContractObjective("Collect the scrap", 0, 1, key: "blackout.fallback")
                };
            }

            if (!IsBlackoutRuntimeSupported())
            {
                DisableBlackoutForCurrentRound("generated interior has no switchable powered lights");
                return new List<MoonContractObjective>
                {
                    new MoonContractObjective("Collect the scrap", 0, 1, key: "blackout.fallback")
                };
            }

            if (IsContractRuntimeActive())
                EnsureBlackoutAudit();
            bool complete = IsBlackoutAuditComplete();
            int breakerTotal = BlackoutBreakerZones.Count;
            // Locate and Reset share the card once the first breaker is found.
            int found = GetBlackoutFoundBreakerCount();
            int restored = complete ? Mathf.Max(1, breakerTotal) : GetBlackoutRestoredBreakerCount();
            var objectives = new List<MoonContractObjective>();
            if (breakerTotal > 1)
            {
                objectives.Add(new MoonContractObjective("Locate the breaker boxes", found, breakerTotal, key: BlackoutLocateKey));
                objectives.Add(new MoonContractObjective("Reset the breaker boxes", restored, breakerTotal, key: "blackout.breakers"));
            }
            else
            {
                objectives.Add(new MoonContractObjective("Locate the breaker box", found > 0 ? 1 : 0, 1, key: BlackoutLocateKey));
                objectives.Add(new MoonContractObjective("Reset the breaker box", complete ? 1 : 0, 1, key: "blackout.breakers"));
            }

            return objectives;
        }

        private static void EnsureBlackoutAudit()
        {
            if (_blackoutCompleted || _blackoutUnsupportedThisRound || !IsContractRuntimeActive())
                return;

            if (!IsBlackoutRuntimeSupported())
            {
                DisableBlackoutForCurrentRound("generated interior has no switchable powered lights");
                return;
            }

            if (_blackoutInitialized && (BlackoutBreakerZones.Count > 0 || _blackoutBreaker != null))
                return;

            if (RoundManager.Instance == null)
                return;

            // Every caller in a frame charges the same init slice, so the HUD and CCTV
            // reads that also pump the init cannot open a second budget on top of the tick's.
            BlackoutInitMeter.OpenCall(Time.frameCount);
            switch (TryInitializeBlackoutZones(out string reason))
            {
                case BlackoutFixtureBuildResult.Pending:
                    // The fixture sweep or the host's fallback placement is still being metered
                    // out; nothing to disable and nothing to announce until it lands.
                    BlackoutInitMeter.CloseCall();
                    return;
                case BlackoutFixtureBuildResult.Ready:
                    _blackoutInitialized = true;
                    BlackoutInitTiming.Mark powerStep = BlackoutInitTiming.Now();
                    // ForceBlackoutPowerOff already applies zone power state; defer cosmetic distress-rig
                    // raycasts/particle attachment to PumpPendingBlackoutDistressEffects (1 breaker/frame)
                    // so the commit frame stays within the 3ms slice budget while sending the identical snapshot.
                    ForceBlackoutPowerOff(playEffects: false, syncBreaker: true, allowImmediateDistressAttach: false);
                    MarkBlackoutZoneStateDirty();
                    SendBlackoutZoneSnapshot();
                    BlackoutInitMeter.Step(BlackoutInitTiming.Phase.Power, "commit.power", -1, powerStep);
                    BlackoutInitMeter.CloseCall();
                    ContractsBootstrap.Log?.LogInfo("[MoonContracts] Blackout Audit initialized breaker zones and forced facility power offline.");
                    LogBlackoutInitTiming("ready");
                    return;
                default:
                    BlackoutInitMeter.CloseCall();
                    LogBlackoutInitTiming("failed");
                    DisableBlackoutForCurrentRound(reason);
                    return;
            }
        }

        private static BlackoutFixtureBuildResult TryInitializeBlackoutZones(out string reason)
        {
            reason = string.Empty;
            if (BlackoutBreakerZones.Count > 0 && BlackoutPoweredFixtures.Count > 0)
                return BlackoutFixtureBuildResult.Ready;

            var round = RoundManager.Instance;
            if (round == null)
            {
                reason = "round manager unavailable";
                return BlackoutFixtureBuildResult.Failed;
            }

            // A client whose fixture sweep has landed waits for the host's zone snapshot;
            // the snapshot rebuild owns the zones from here.
            if (_blackoutAwaitingHostBreakers)
                return BlackoutFixtureBuildResult.Pending;

            if (_blackoutFallbackInit == null)
            {
                if (!_blackoutFixturesSwept)
                {
                    // Only the opening pass clears; later passes are resuming a build that
                    // already owns the (empty) zone list.
                    bool opening = !IsBlackoutFixtureBuildInProgress;
                    if (opening)
                        BlackoutInitMeter.Begin(Time.frameCount);
                    BlackoutInitTiming.Mark fixtureStep = BlackoutInitTiming.Now();
                    if (opening)
                    {
                        ClearBlackoutZoneState(destroySpawnedBreakers: false);
                        EnsurePoweredLightListsRefreshed(round);
                        BlackoutBreakerDistressEffect.Prewarm();
                    }

                    BlackoutFixtureBuildResult fixtureBuild = PumpBlackoutPoweredFixtureBuild();
                    BlackoutInitMeter.Step(
                        BlackoutInitTiming.Phase.Fixtures,
                        opening ? "fixtures.begin" : "fixtures.sweep",
                        -1,
                        fixtureStep);
                    switch (fixtureBuild)
                    {
                        case BlackoutFixtureBuildResult.Pending:
                            return BlackoutFixtureBuildResult.Pending;
                        case BlackoutFixtureBuildResult.Failed:
                            reason = "no powered-light fixtures could be grouped";
                            return BlackoutFixtureBuildResult.Failed;
                    }

                    // The host owns the breaker set, and it may still be staging fallback spawns
                    // over several ticks, so whatever this client can see now - none, some, or even the
                    // target count - may not be the host's final ordered set. A client never commits from
                    // its own discovery: it keeps its swept fixtures and waits for the host's zone
                    // snapshot, which the snapshot rebuild applies (the 5 s resend retries unresolved IDs).
                    if (!round.IsServer)
                    {
                        _blackoutAwaitingHostBreakers = true;
                        ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout Audit client swept {BlackoutPoweredFixtures.Count} powered fixture(s); waiting for the host's zone snapshot.");
                        LogBlackoutInitTiming("awaiting host snapshot");
                        return BlackoutFixtureBuildResult.Pending;
                    }

                    _blackoutFixturesSwept = true;
                    if (!BlackoutInitMeter.HasSliceBudget)
                        return BlackoutFixtureBuildResult.Pending;
                }

                _blackoutFixturesSwept = false;
                BlackoutInitTiming.Mark discoverStep = BlackoutInitTiming.Now();
                int targetCount = Mathf.Clamp(GetBlackoutBreakerCountForCurrentMoon(), 1, 3);
                Vector3 entrance = GetMainEntranceReferencePosition() ?? RoundManager.FindMainEntrancePosition();
                var existingBreakers = UnityEngine.Object.FindObjectsOfType<BreakerBox>()
                    .Where(breaker => breaker != null && breaker.gameObject != null && breaker.gameObject.scene.IsValid())
                    .OrderByDescending(breaker => (breaker.transform.position - entrance).sqrMagnitude)
                    .ThenBy(breaker => breaker.name, StringComparer.Ordinal)
                    .ToList();
                BlackoutInitMeter.Step(BlackoutInitTiming.Phase.Discover, "breakers.discover", -1, discoverStep);

                // Modded interiors (e.g. flows without the vanilla breaker markers) can generate
                // zero breaker boxes. That must not sink the contract: the fallback placer can
                // spawn every breaker from the prefab, so only fail after it has had its chance.
                if (existingBreakers.Count >= targetCount)
                {
                    if (BlackoutInitMeter.HasSliceBudget)
                        return CommitBlackoutBreakerZones(existingBreakers, targetCount, existingBreakers.Count, 0, out reason);

                    // Discovery consumed this frame's slice budget: stage the direct commit for the next fresh slice.
                    _blackoutFallbackInit = new BlackoutFallbackInit(existingBreakers, targetCount)
                    {
                        Next = BlackoutFallbackInit.Step.Commit
                    };
                    return BlackoutFixtureBuildResult.Pending;
                }

                _blackoutFallbackInit = new BlackoutFallbackInit(existingBreakers, targetCount);
            }

            // The fallback placement spawns network objects, so it only advances while the
            // round's contract runtime does; a HUD read outside it must not place breakers.
            if (!IsContractRuntimeActive() || !PumpBlackoutFallbackInit())
                return BlackoutFixtureBuildResult.Pending;

            // The placement is finished; the commit takes its breakers over in this one pass, and
            // whatever it did not register is destroyed rather than left behind.
            BlackoutFallbackInit init = _blackoutFallbackInit;
            _blackoutFallbackInit = null;
            try
            {
                return CommitBlackoutBreakerZones(init.Breakers, init.TargetCount, init.VanillaBreakerCount, init.Spawned, out reason);
            }
            finally
            {
                ReleaseUnregisteredBlackoutFallbackBreakers(init);
            }
        }

        /// <summary>The one-shot zone commit. Registration, the tile-graph BFS, fixture
        /// assignment and the donor rebalance run back to back in one pass,
        /// and EnsureBlackoutAudit follows them with the
        /// first power writes and snapshot in the same pass, so the zone list is never seen
        /// half-built and no snapshot ever carries a partial one.</summary>
        private static BlackoutFixtureBuildResult CommitBlackoutBreakerZones(
            List<BreakerBox> existingBreakers,
            int targetCount,
            int vanillaBreakerCount,
            int fallbackSpawned,
            out string reason)
        {
            reason = string.Empty;
            BlackoutInitTiming.Mark auditStep = BlackoutInitTiming.Now();
            int effectiveTargetCount = Mathf.Min(targetCount, existingBreakers.Count);
            LogBlackoutBreakerCapabilityAudit(targetCount, vanillaBreakerCount, existingBreakers.Count, effectiveTargetCount, fallbackSpawned, existingBreakers);
            BlackoutInitTiming.Mark commitStep = BlackoutInitMeter.Step(BlackoutInitTiming.Phase.Discover, "breakers.audit", -1, auditStep);
            if (existingBreakers.Count == 0)
            {
                reason = $"vanilla spawned 0/{targetCount} breaker boxes and fallback placement spawned none";
                return BlackoutFixtureBuildResult.Failed;
            }
            if (effectiveTargetCount < targetCount)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Blackout Audit clamped breaker zones to {effectiveTargetCount}/{targetCount}; vanilla/authored generation did not provide more valid breaker boxes.");
            }

            try
            {
                // A zone with zero fixtures makes its breaker a no-op restore. With fewer
                // fixtures than zones that is unavoidable, so merge down: fewer zones,
                // every one guaranteed at least one fixture by the rebalance pass.
                if (BlackoutPoweredFixtures.Count < effectiveTargetCount)
                {
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Blackout Audit merged breaker zones {effectiveTargetCount} -> {BlackoutPoweredFixtures.Count}; only {BlackoutPoweredFixtures.Count} powered fixture(s) exist to assign.");
                    effectiveTargetCount = BlackoutPoweredFixtures.Count;
                }

                for (int i = 0; i < effectiveTargetCount; i++)
                {
                    BreakerBox breaker = existingBreakers[i];
                    if (breaker == null)
                        continue;

                    RegisterBlackoutBreakerZone(breaker, i, spawnedByBlackout: i >= vanillaBreakerCount);
                }

                if (BlackoutBreakerZones.Count == 0)
                {
                    reason = "no breaker boxes could be registered";
                    return BlackoutFixtureBuildResult.Failed;
                }

                AssignBlackoutFixturesToZones();
                if (BlackoutBreakerZones.All(zone => zone.Fixtures.Count == 0))
                {
                    reason = "no powered-light fixtures could be assigned";
                    return BlackoutFixtureBuildResult.Failed;
                }

                _blackoutBreaker = BlackoutBreakerZones[0].Breaker;
                ScheduleNextBlackoutAmbientFlicker();
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout Audit initialized {BlackoutBreakerZones.Count} breaker zone(s) for {BlackoutPoweredFixtures.Count} powered fixture(s).");
                return BlackoutFixtureBuildResult.Ready;
            }
            finally
            {
                BlackoutInitMeter.Step(BlackoutInitTiming.Phase.GraphAssign, "commit.graphAssign", -1, commitStep);
            }
        }

        private static void UpdateBlackoutAudit()
        {
            if (_blackoutCompleted || _blackoutUnsupportedThisRound)
                return;

            if (!IsBlackoutRuntimeSupported())
            {
                DisableBlackoutForCurrentRound("generated interior has no switchable powered lights");
                return;
            }

            // A parked client rebuild owns the sliced fixture build while it runs;
            // the normal init pass must not start a second one over the same state.
            if (PumpBlackoutSnapshotRebuild())
                return;

            // The init's BlackoutAudit.Init.* phases join the contract runtime pass's sub-step
            // line, so they print only when and where that pass reports.
            using (new MoonContractTimingScope.Collection(MoonContractRuntimePatch.SubStepRecorder))
                EnsureBlackoutAudit();
            if (_blackoutCompleted || _blackoutUnsupportedThisRound)
                return;

            MaintainBlackoutPowerOff();
            PumpPendingBlackoutDistressEffects();
            MaintainBlackoutPlayerNightVisionOff();
            PumpBlackoutRestoreFlicker();
            UpdateBlackoutAmbientFlicker();
        }

        private static bool IsBlackoutAuditComplete()
        {
            if (_blackoutUnsupportedThisRound)
                return false;
            if (_blackoutCompleted)
                return true;

            if (BlackoutBreakerZones.Count > 0)
            {
                SynchronizeBlackoutBreakerZonesFromBreakers();
                if (AllBlackoutBreakerZonesRestored())
                {
                    CompleteBlackoutAudit("breaker boxes");
                    return true;
                }

                return false;
            }

            // The lone-breaker shortcut below is for an init that settled on no zones, not for one
            // still sweeping fixtures or placing breakers.
            if (IsBlackoutInitPending)
                return false;

            if (_blackoutBreaker != null && (_blackoutBreaker.isPowerOn || _blackoutBreaker.leversSwitchedOff <= 0))
            {
                CompleteBlackoutAudit("breaker box");
                return true;
            }

            return false;
        }

        /// <summary>
        /// Every completion path resolves its actor the same way - through the breaker
        /// trigger latch, which is the only blackout actor that reaches the host when the player
        /// responsible is a remote client. Per-player credit for this contract is therefore
        /// guaranteed on the breaker paths only; every other path falls back to the crew-wide
        /// fan-out.
        /// </summary>
        internal static void CompleteBlackoutAudit(string source)
        {
            CompleteBlackoutAudit(source, BlackoutBreakerActorLatch.ResolveActorClientId());
        }

        internal static void CompleteBlackoutAudit(string source, ulong actorClientId)
        {
            if (GetCurrentContract() != MoonContractType.BlackoutAudit || _blackoutCompleted || _blackoutUnsupportedThisRound)
                return;

            _blackoutCompleted = true;
            // Drop any in-flight sliced sweep: the audit is over, so a partial pass has
            // nothing left to report.
            _blackoutNightVisionSweepCursor = 0;
            RestoreBlackoutPower(source);
            SendBlackoutZoneSnapshot();
            ContractProgressionEvents.PublishBlackoutAuditRestored(source, actorClientId);
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Blackout Audit completed by {source} "
                + (ContractProgressionEventIds.IsAttributable(actorClientId)
                    ? $"(credited to client {actorClientId})."
                    : "(no identifiable actor; credited crew-wide)."));
        }

        internal static void NotifyBreakerPowerRestored(BreakerBox breaker)
        {
            if (breaker == null || _blackoutUnsupportedThisRound || GetCurrentContract() != MoonContractType.BlackoutAudit)
                return;
            if (BlackoutBreakerZones.Count > 0)
            {
                MarkBlackoutBreakerZoneRestored(breaker);
                return;
            }

            // No zones yet because the init is still sweeping fixtures or placing fallback
            // breakers: the box just flipped is not a lone breaker, and the zone commit forces every
            // registered box back off.
            if (IsBlackoutInitPending)
                return;

            if (breaker.leversSwitchedOff > 0 && !breaker.isPowerOn)
                return;

            _blackoutBreaker = breaker;
            // The lone breaker is zone 1/1 for the report's per-breaker line.
            ContractProgressionEvents.PublishBlackoutBreakerRestored(0, 1, 1, BlackoutBreakerActorLatch.ResolveActorClientId());
            CompleteBlackoutAudit("single breaker box");
        }

        private static BlackoutBreakerZone FindBlackoutBreakerZone(BreakerBox breaker)
        {
            if (breaker == null)
                return null;

            return BlackoutBreakerZones.FirstOrDefault(zone => zone.Breaker == breaker);
        }

        private static void SynchronizeBlackoutBreakerZonesFromBreakers()
        {
            foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
            {
                if (zone?.Breaker == null || zone.Restored)
                    continue;
                if (zone.Breaker.leversSwitchedOff <= 0)
                    zone.Restored = true;
            }
        }

        private static bool AllBlackoutBreakerZonesRestored()
        {
            return BlackoutBreakerZones.Count > 0 && BlackoutBreakerZones.All(zone => zone.Restored);
        }

        private static void MarkBlackoutBreakerZoneRestored(BreakerBox breaker)
        {
            BlackoutBreakerZone zone = FindBlackoutBreakerZone(breaker);
            if (zone == null)
                return;
            if (breaker.leversSwitchedOff > 0)
            {
                // This silent return is the "I flipped it and nothing happened" case.
                // Every lever on the box must be up; say so in the log so a report can be
                // told apart from a zone that restored nothing.
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout breaker zone {zone.Index + 1}/{BlackoutBreakerZones.Count} switched on with {breaker.leversSwitchedOff} lever(s) still down; waiting for the rest.");
                return;
            }
            if (zone.Restored)
            {
                ApplyBlackoutZonePowerState();
                return;
            }

            zone.Restored = true;
            int restoredZones = BlackoutBreakerZones.Count(z => z != null && z.Restored);
            MoonContractRoundStats.RecordBlackoutBreakerRestored(restoredZones, BlackoutBreakerZones.Count);
            // Per-zone credit to whoever flipped this box, so a partial restore on a
            // failed round still reads back on the report and can be paid. Resolved from the
            // same latch the completion publish below reads for the final zone.
            ContractProgressionEvents.PublishBlackoutBreakerRestored(
                zone.Index,
                BlackoutBreakerZones.Count,
                restoredZones,
                BlackoutBreakerActorLatch.ResolveActorClientId());
            zone.Breaker.isPowerOn = true;
            if (zone.Breaker.breakerBoxHum != null && !zone.Breaker.breakerBoxHum.isPlaying)
                zone.Breaker.breakerBoxHum.Play();

            if (AllBlackoutBreakerZonesRestored())
            {
                _blackoutCompleted = true;
                RestoreBlackoutPower("breaker boxes");
                SendBlackoutZoneSnapshot();
                // The actor is the player who just flipped this final breaker; the latch was
                // set from the switch trigger on the way in, on the host even for a remote flip.
                ulong finalBreakerActor = BlackoutBreakerActorLatch.ResolveActorClientId();
                ContractProgressionEvents.PublishBlackoutAuditRestored("breaker boxes", finalBreakerActor);
                ContractsBootstrap.Log?.LogInfo(
                    "[MoonContracts] Blackout Audit completed by restoring all breaker boxes "
                    + (ContractProgressionEventIds.IsAttributable(finalBreakerActor)
                        ? $"(credited to client {finalBreakerActor})."
                        : "(no identifiable actor; credited crew-wide)."));
                return;
            }

            ApplyBlackoutZonePowerState();
            BeginBlackoutRestoreFlicker(zone);
            MarkBlackoutZoneStateDirty(1.25f);
            ScheduleNextBlackoutAmbientFlicker();
            SendBlackoutZoneSnapshot();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout breaker zone {zone.Index + 1}/{BlackoutBreakerZones.Count} restored; powered {zone.Fixtures.Count} fixture(s).");
        }

        private static int GetBlackoutFoundBreakerCount()
        {
            if (BlackoutBreakerZones.Count == 0)
                return 0;

            for (int i = 0; i < BlackoutBreakerZones.Count; i++)
            {
                BlackoutBreakerZone zone = BlackoutBreakerZones[i];
                if (zone == null)
                    continue;

                int slot = zone.Index >= 0 ? zone.Index : i;
                if (zone.Restored)
                {
                    zone.Found = true;
                    ReportContractSlotLocated(MoonContractType.BlackoutAudit, slot, confirmedByProgress: true);
                    continue;
                }

                if (IsContractSlotLocated(MoonContractType.BlackoutAudit, slot))
                {
                    zone.Found = true;
                    continue;
                }

                if (zone.Found)
                {
                    ReportContractSlotLocated(MoonContractType.BlackoutAudit, slot);
                    continue;
                }

                if (zone.Breaker != null && ContractObjectiveLocateSight.CheckComponent(zone.Breaker))
                {
                    zone.Found = true;
                    ReportContractSlotLocated(MoonContractType.BlackoutAudit, slot);
                }
            }

            return BlackoutBreakerZones.Count(zone => zone != null && (zone.Found || zone.Restored));
        }

        private static int GetBlackoutRestoredBreakerCount()
        {
            SynchronizeBlackoutBreakerZonesFromBreakers();
            return BlackoutBreakerZones.Count(zone => zone.Restored);
        }

        private static Vector3? GetMainEntranceReferencePosition()
        {
            EntranceTeleport[] entrances = RoundEntranceCache.TryGet(out EntranceTeleport[] cached)
                ? cached
                : RoundEntranceCache.Rescan();
            if (entrances.Length == 0)
                return null;

            EntranceTeleport mainEntrance = entrances
                .Where(entrance => entrance != null && entrance.entranceId == 0 && !entrance.isEntranceToBuilding)
                .OrderBy(entrance => entrance.transform.position.sqrMagnitude)
                .FirstOrDefault();

            if (mainEntrance == null)
            {
                mainEntrance = entrances
                    .Where(entrance => entrance != null && entrance.entranceId == 0)
                    .OrderBy(entrance => entrance.transform.position.sqrMagnitude)
                    .FirstOrDefault();
            }

            if (mainEntrance == null)
                return null;

            return mainEntrance.entrancePoint != null
                ? mainEntrance.entrancePoint.position
                : mainEntrance.transform.position;
        }

        private static bool IsBlackoutRuntimeSupported()
        {
            var round = RoundManager.Instance;
            if (round == null)
                return false;

            EnsurePoweredLightListsRefreshed(round);

            // This runs every UpdateBlackoutAudit pass. Only "is there at least
            // one live entry" matters, so stop at the first hit instead of counting the
            // whole list twice (each element costs a native Unity liveness check).
            if (HasLive(round.allPoweredLightsAnimators) || HasLive(round.allPoweredLights))
                return true;

            return false;
        }

        private static bool HasLive<T>(IEnumerable<T> objects) where T : UnityEngine.Object
        {
            if (objects == null)
                return false;

            foreach (var obj in objects)
            {
                if (obj != null)
                    return true;
            }

            return false;
        }

        private static void DisableBlackoutForCurrentRound(string reason)
        {
            if (_blackoutUnsupportedThisRound)
                return;

            _blackoutUnsupportedThisRound = true;
            _blackoutCompleted = false;
            _blackoutPowerForced = false;
            _blackoutNightVisionSweepCursor = 0;
            RestoreBlackoutPower();
            AbandonBlackoutInit("blackout disabled");
            ClearBlackoutZoneState(destroySpawnedBreakers: true);
            ResetBlackoutFixtureBuild();
            ClearBlackoutSnapshotRebuild();
            _blackoutBreaker = null;

            ClearCurrentAssignmentForRound(StartOfRound.Instance?.currentLevel);

            MoonContractRoundEndState.ClearRoundStartContractSnapshot("blackout unsupported");
            ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Blackout Audit disabled for this round: {reason}.");
        }

        private static void ClearBlackoutZoneState(bool destroySpawnedBreakers)
        {
            foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
            {
                if (zone?.DistressEffect == null)
                    continue;

                UnityEngine.Object.Destroy(zone.DistressEffect.gameObject);
                zone.DistressEffect = null;
            }

            foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
            {
                if (zone == null || zone.Breaker == null)
                    continue;

                if (destroySpawnedBreakers && zone.SpawnedByBlackout)
                {
                    FixtureReservationRegistry.Release(BlackoutFallbackReservationKey(zone.Index));
                    UnityEngine.Object.Destroy(zone.Breaker.gameObject);
                }
                else
                {
                    // A breaker that outlives its zone keeps no BREAKER BOX label.
                    BlackoutBreakerScanNode.Remove(zone.Breaker.transform);
                }
            }

            BlackoutBreakerZones.Clear();
            BlackoutPoweredFixtures.Clear();
            _blackoutZoneEnforceUntil = 0f;
            _blackoutNextAmbientPulseTime = 0f;
            _blackoutAmbientPulseEndTime = 0f;
            _blackoutAmbientPulseZoneIndex = -1;
            ClearBlackoutRestoreFlicker();
        }
    }
}
