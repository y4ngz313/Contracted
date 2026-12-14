using System;
using System.Collections.Generic;
using DunGen;
using Y4NGZCompany.Facility.Interior.Placement;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        /// <summary>Advances the host's fallback placement by as many steps as this frame's
        /// init slice allows. Returns true once the placement is
        /// finished and the zone commit may run in this pass. The prefab scan, the marker claims,
        /// each spawn, the opening of each planner attempt (the planner prepares its plan before it
        /// can yield) and the commit start only on a slice that has done nothing else; the other
        /// steps start while the slice is under budget.</summary>
        private static bool PumpBlackoutFallbackInit()
        {
            BlackoutFallbackInit init = _blackoutFallbackInit;
            while (true)
            {
                bool freshSlice = !BlackoutInitMeter.HasWorkInFrame(Time.frameCount);
                switch (init.Next)
                {
                    case BlackoutFallbackInit.Step.Prefab:
                        if (!freshSlice)
                            return false;
                        RunBlackoutFallbackPrefabStep(init);
                        break;
                    case BlackoutFallbackInit.Step.Markers:
                        if (!freshSlice)
                            return false;
                        RunBlackoutFallbackMarkerStep(init);
                        break;
                    case BlackoutFallbackInit.Step.Setup:
                        if (!BlackoutInitMeter.HasSliceBudget)
                            return false;
                        RunBlackoutFallbackSetupStep(init);
                        break;
                    case BlackoutFallbackInit.Step.Plan:
                        if (init.Planner == null ? !freshSlice : !BlackoutInitMeter.HasSliceBudget)
                            return false;
                        RunBlackoutFallbackPlannerStep(init);
                        break;
                    case BlackoutFallbackInit.Step.Mount:
                        if (!BlackoutInitMeter.HasSliceBudget)
                            return false;
                        RunBlackoutFallbackMountStep(init);
                        break;
                    case BlackoutFallbackInit.Step.Spawn:
                        if (!freshSlice)
                            return false;
                        RunBlackoutFallbackSpawnStep(init);
                        break;
                    default:
                        return freshSlice;
                }
            }
        }

        private static void RunBlackoutFallbackPrefabStep(BlackoutFallbackInit init)
        {
            BlackoutInitTiming.Mark step = BlackoutInitTiming.Now();
            init.Prefab = FindBlackoutFallbackBreakerPrefab(init.Breakers);
            BlackoutInitMeter.Step(BlackoutInitTiming.Phase.Discover, "fallback.prefab", -1, step);
            if (init.Prefab == null)
            {
                ContractsBootstrap.Log?.LogWarning("[MoonContracts] Blackout breaker fallback placement skipped: no vanilla breaker prefab/template available.");
                init.Next = BlackoutFallbackInit.Step.Commit;
                return;
            }

            init.Next = BlackoutFallbackInit.Step.Markers;
        }

        private static void RunBlackoutFallbackMarkerStep(BlackoutFallbackInit init)
        {
            // Authored vanilla spawn markers beat anything the procedural placer can
            // synthesise, so harvest any marker the vanilla pass left unused before falling
            // back to generated poses. On every flow captured so far each marker already
            // carries its own breaker (markers and spawned boxes run 1:1), which makes this a
            // no-op — but when a marker does go unused it is a free, guaranteed-valid mount.
            BlackoutInitTiming.Mark step = BlackoutInitTiming.Now();
            int claimed = TrySpawnBlackoutBreakersAtUnusedVanillaMarkers(init.Breakers, init.TargetCount);
            init.Spawned += claimed;
            BlackoutInitMeter.NoteFallbackSpawns(claimed);
            BlackoutInitMeter.Step(BlackoutInitTiming.Phase.MountSpawn, "fallback.markers", -1, step);
            init.Next = BlackoutFallbackInit.Step.Setup;
        }

        private static void RunBlackoutFallbackSetupStep(BlackoutFallbackInit init)
        {
            BlackoutInitTiming.Mark step = BlackoutInitTiming.Now();
            init.MountTemplate = SelectBlackoutFallbackMountTemplate(init.Breakers);
            init.ExcludedTiles = new HashSet<Tile>();
            foreach (BreakerBox breaker in init.Breakers)
            {
                // The list outlives a frame, so a box destroyed since it was frozen is skipped.
                if (breaker == null)
                    continue;

                Tile tile = FindBlackoutTileForPosition(breaker.transform.position);
                if (tile != null)
                    init.ExcludedTiles.Add(tile);
            }

            init.Attempts = Mathf.Clamp((init.TargetCount - init.Breakers.Count) * 6, 6, 18);
            init.Attempt = 0;
            BlackoutInitMeter.Step(BlackoutInitTiming.Phase.Discover, "fallback.setup", -1, step);
            if (init.Breakers.Count < init.TargetCount)
                init.Next = BlackoutFallbackInit.Step.Plan;
            else
                FinishBlackoutFallbackPlacement(init);
        }

        /// <summary>Resumes the current attempt's planner, or opens the next attempt's. The planner
        /// is the same budgeted scan as the synchronous TryBuildPlan, stopped whenever this frame's
        /// slice is spent and resumed on the next tick.</summary>
        private static void RunBlackoutFallbackPlannerStep(BlackoutFallbackInit init)
        {
            if (init.Planner == null)
            {
                var request = new InteriorPlacementRequest
                {
                    Role = InteriorPlacementRole.GenericWallFixture,
                    Footprint = CreateBlackoutBreakerFootprint(),
                    ExcludedTiles = init.ExcludedTiles,
                    MinEntranceDistance = 12f,
                    AllowEntranceRoom = false,
                    RequireWallContact = true,
                    RequireStructuralWallPatch = true,
                    RequireFloorContact = false,
                    RequireBodyClearance = true,
                    RequireReachableInteractionPoint = true,
                    // The breaker mount check walks from the main entrance.
                    EntranceReachabilityOnly = true,
                    DisallowHallway = true,
                    HardDisallowHallway = true,
                    VariantIndex = init.Attempt + init.Breakers.Count * 3,
                    DebugLabel = $"Blackout breaker fallback {init.Breakers.Count + 1}/{init.TargetCount}"
                };

                init.BeginPlan(InteriorPlacementService.TryBuildPlanBudgeted(request, init.CompletePlan, BlackoutFallbackPlannerShouldYield));
                BlackoutInitMeter.NotePlanAttempt();
            }

            init.PlannerUnitStart = BlackoutInitTiming.Now();
            if (init.Planner.MoveNext())
                return;

            // The tail after the last yield check: the winning candidate's promotion and the plan log.
            RecordBlackoutPlannerUnit(init);
            (init.Planner as IDisposable)?.Dispose();
            init.Planner = null;
            InteriorPlacementPlan plan = init.PlanOk ? init.Plan : null;
            if (plan?.Pose.Tile == null)
            {
                // No plan ends the attempts, as the synchronous loop's break did.
                FinishBlackoutFallbackPlacement(init);
                return;
            }

            init.Next = BlackoutFallbackInit.Step.Mount;
        }

        private static bool ShouldYieldBlackoutFallbackPlanner()
        {
            BlackoutFallbackInit init = _blackoutFallbackInit;
            if (init != null)
                RecordBlackoutPlannerUnit(init);
            return !BlackoutInitMeter.HasSliceBudget;
        }

        /// <summary>Charges the planner work since the last boundary. Core calls the yield check after
        /// every scored tile (strict, relaxed and recovery tiers alike) and after every final
        /// candidate that fails, and exposes nothing that says which, so only an attempt's first
        /// unit is told apart: plannerPrepare is the plan preparation plus the first scored tile
        /// (Core makes no call between them), and every later unit - tile scans of any tier,
        /// candidate selection, the recovery passes and the tail after the last check - goes to
        /// one planner bucket.</summary>
        private static void RecordBlackoutPlannerUnit(BlackoutFallbackInit init)
        {
            bool first = init.PlannerUnit++ == 0;
            init.PlannerUnitStart = BlackoutInitMeter.Step(
                first ? BlackoutInitTiming.Phase.PlannerPrepare : BlackoutInitTiming.Phase.Planner,
                first ? "planner.prepare" : "planner",
                init.Attempt,
                init.PlannerUnitStart);
        }

        private static void RunBlackoutFallbackMountStep(BlackoutFallbackInit init)
        {
            BlackoutInitTiming.Mark step = BlackoutInitTiming.Now();
            int index = init.Breakers.Count;
            bool mounted = TryReserveBlackoutFallbackMount(
                init.Prefab,
                init.MountTemplate,
                init.Plan.Pose,
                index,
                out BlackoutBreakerRuntimeMountPose mountPose,
                out string rejectReason);
            BlackoutInitMeter.Step(BlackoutInitTiming.Phase.MountSpawn, "fallback.mount", init.Attempt, step);
            if (!mounted)
            {
                RejectBlackoutFallbackPose(init, rejectReason);
                return;
            }

            init.ReservationKeys.Add(BlackoutFallbackReservationKey(index));
            init.MountPose = mountPose;
            init.Next = BlackoutFallbackInit.Step.Spawn;
        }

        private static void RunBlackoutFallbackSpawnStep(BlackoutFallbackInit init)
        {
            BlackoutInitTiming.Mark step = BlackoutInitTiming.Now();
            int index = init.Breakers.Count;
            BlackoutBreakerRuntimeMountPose mountPose = init.MountPose;
            BreakerBox breaker = InstantiateBlackoutBreaker(init.Prefab, mountPose.Position, mountPose.Rotation, index, mountPose.Forward);
            BlackoutInitMeter.Step(BlackoutInitTiming.Phase.MountSpawn, "fallback.spawn", init.Attempt, step);
            if (breaker == null)
            {
                string key = BlackoutFallbackReservationKey(index);
                FixtureReservationRegistry.Release(key);
                init.ReservationKeys.Remove(key);
                RejectBlackoutFallbackPose(init, "instantiate-failed");
                return;
            }

            InteriorPlacementPlan plan = init.Plan;
            init.Breakers.Add(breaker);
            init.ExcludedTiles.Add(plan.Pose.Tile);
            init.Spawned++;
            BlackoutInitMeter.NoteFallbackSpawns(1);
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Blackout breaker fallback placement spawned {init.Spawned}/{init.TargetCount} at tile='{plan.Pose.TileName}' source={plan.Pose.Source} mountSource={mountPose.Source} tier={plan.FallbackTier} pos=({mountPose.Position.x:0.00},{mountPose.Position.y:0.00},{mountPose.Position.z:0.00}) euler=({mountPose.Rotation.eulerAngles.x:0.0},{mountPose.Rotation.eulerAngles.y:0.0},{mountPose.Rotation.eulerAngles.z:0.0}) forward=({mountPose.Forward.x:0.00},{mountPose.Forward.y:0.00},{mountPose.Forward.z:0.00}) height={mountPose.MountHeight:0.00} inset={mountPose.WallInset:0.00}.");
            AdvanceBlackoutFallbackAttempt(init);
        }

        private static void RejectBlackoutFallbackPose(BlackoutFallbackInit init, string rejectReason)
        {
            // The plan pose passed the placement service but the real mount pose did
            // not survive its own re-validation. Retire the tile and try another one
            // rather than mounting a breaker the player can never reach.
            InteriorPlacementPlan plan = init.Plan;
            init.ExcludedTiles.Add(plan.Pose.Tile);
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts] Blackout breaker fallback pose rejected on tile='{plan.Pose.TileName}' source={plan.Pose.Source} tier={plan.FallbackTier} planPos=({plan.Pose.Position.x:0.00},{plan.Pose.Position.y:0.00},{plan.Pose.Position.z:0.00}): {rejectReason}.");
            AdvanceBlackoutFallbackAttempt(init);
        }

        private static void AdvanceBlackoutFallbackAttempt(BlackoutFallbackInit init)
        {
            init.Plan = null;
            init.Attempt++;
            if (init.Attempt < init.Attempts && init.Breakers.Count < init.TargetCount)
                init.Next = BlackoutFallbackInit.Step.Plan;
            else
                FinishBlackoutFallbackPlacement(init);
        }

        private static void FinishBlackoutFallbackPlacement(BlackoutFallbackInit init)
        {
            init.Plan = null;
            if (init.Breakers.Count < init.TargetCount)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Blackout breaker fallback placement found {init.Breakers.Count}/{init.TargetCount} total breaker boxes after {init.Spawned} fallback spawn(s).");
            }

            init.Next = BlackoutFallbackInit.Step.Commit;
        }

        /// <summary>After the commit every breaker the fallback spawned either belongs to a
        /// zone (ClearBlackoutZoneState destroys it and releases its claim) or to nothing. A box the
        /// commit did not register - merged away because the interior has fewer powered fixtures
        /// than zones, or left over by a failed commit - is destroyed with its claim here instead
        /// of outliving the round.</summary>
        private static void ReleaseUnregisteredBlackoutFallbackBreakers(BlackoutFallbackInit init)
        {
            for (int i = init.VanillaBreakerCount; i < init.Breakers.Count; i++)
            {
                BreakerBox breaker = init.Breakers[i];
                if (breaker != null && FindBlackoutBreakerZone(breaker) != null)
                    continue;

                string key = BlackoutFallbackReservationKey(i);
                if (init.ReservationKeys.Remove(key))
                    FixtureReservationRegistry.Release(key);
                DestroyBlackoutFallbackBreaker(breaker);
            }
        }

        /// <summary>Drops an unfinished fallback placement on cancellation, failure, contract
        /// transition or round reset. Nothing else knows its breakers or claims before the commit
        /// (they are not in the zone list yet), so every box it spawned is destroyed and every
        /// volume it holds is released here.</summary>
        private static void CancelBlackoutFallbackInit(string reason)
        {
            BlackoutFallbackInit init = _blackoutFallbackInit;
            if (init == null)
                return;

            _blackoutFallbackInit = null;
            (init.Planner as IDisposable)?.Dispose();
            init.Planner = null;

            int released = init.ReservationKeys.Count;
            foreach (string key in init.ReservationKeys)
                FixtureReservationRegistry.Release(key);
            init.ReservationKeys.Clear();

            int destroyed = 0;
            for (int i = init.VanillaBreakerCount; i < init.Breakers.Count; i++)
            {
                if (DestroyBlackoutFallbackBreaker(init.Breakers[i]))
                    destroyed++;
            }

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Blackout breaker fallback placement cancelled ({reason}) at step {init.Next}, attempt {init.Attempt + 1}/{Mathf.Max(init.Attempts, 1)}: destroyed {destroyed} pending breaker(s), released {released} reservation(s).");
        }

        private static bool DestroyBlackoutFallbackBreaker(BreakerBox breaker)
        {
            if (breaker == null)
                return false;

            UnityEngine.Object.Destroy(breaker.gameObject);
            return true;
        }

        /// <summary>Ends any pending init - the host's fallback placement, a client's wait
        /// for the host snapshot - and reports its timing.</summary>
        private static void AbandonBlackoutInit(string reason)
        {
            CancelBlackoutFallbackInit(reason);
            _blackoutFixturesSwept = false;
            _blackoutAwaitingHostBreakers = false;
            LogBlackoutInitTiming($"abandoned ({reason})");
        }

        // The over-budget init Warning's own rate limit. The contract runtime pass's Slow line
        // keeps its deadline to itself; within budget the init's cost rides that line instead.
        private const float BlackoutInitWarningIntervalSeconds = 5f;
        private static float _nextInitWarningAt;

        private static void LogBlackoutInitTiming(string outcome)
        {
            NetworkManager network = NetworkManager.Singleton;
            string line = BlackoutInitMeter.End(outcome, network != null && network.IsServer ? "host" : "client");
            if (line == null || Time.unscaledTime < _nextInitWarningAt)
                return;

            _nextInitWarningAt = Time.unscaledTime + BlackoutInitWarningIntervalSeconds;
            ContractsBootstrap.Log?.LogWarning(line);
        }

        private static string BlackoutFallbackReservationKey(int index)
        {
            return $"blackout-breaker-{index + 1}";
        }

        // The host's fallback breaker placement while it is metered out over Blackout ticks,
        // a client's wait for the host snapshot once its fixture sweep has landed, and the slice
        // meter every init step charges.
        private static BlackoutFallbackInit _blackoutFallbackInit;
        private static bool _blackoutAwaitingHostBreakers;
        private static readonly BlackoutInitTiming BlackoutInitMeter = new BlackoutInitTiming();
        private static readonly Func<bool> BlackoutFallbackPlannerShouldYield = ShouldYieldBlackoutFallbackPlanner;

        /// <summary>True while the zone init has not settled: fixtures still being swept, the
        /// host's fallback breakers still being placed, or a client waiting for the host's
        /// snapshot. The zone list is empty throughout, and that emptiness is not a lone-breaker
        /// interior.</summary>
        private static bool IsBlackoutInitPending =>
            IsBlackoutFixtureBuildInProgress || _blackoutFixturesSwept || _blackoutFallbackInit != null || _blackoutAwaitingHostBreakers;
    }
}
