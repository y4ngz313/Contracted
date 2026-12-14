using System;
using System.Collections;
using System.Collections.Generic;
using DunGen;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Interior.Placement.Authored;

namespace Y4NGZCompany.Contracts.PestControl
{
    internal static partial class PestControlTrapPlacer
    {
        private const float LampMinimumClearanceMeters = 2.20f;

        /// <summary>Lift and length of the downward ray that names the tile under a point.</summary>
        private const float FloorTileProbeLiftMeters = 0.5f;
        private const float FloorTileProbeLengthMeters = 1.5f;

        /// <summary>
        /// The authored poses resolved on the dungeon generation frame, which already stalls, so the
        /// landed build does not pay the store's pack-folder rescan. A prepared flow with no pest
        /// records holds null poses.
        /// </summary>
        private static readonly PestControlPreparedPoses<Dungeon, List<AuthoredInteriorPlacementPose>> PreparedPoses =
            new PestControlPreparedPoses<Dungeon, List<AuthoredInteriorPlacementPose>>();

        internal static void ClearPreparedPoses()
        {
            PreparedPoses.Clear();
        }

        private static Dungeon CurrentDungeon()
        {
            return RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
        }

        private static List<AuthoredInteriorPlacementPose> ResolveAuthoredPoses()
        {
            return AuthoredInteriorPlacementStore.TryResolvePoses(
                AuthoredInteriorPlacementKinds.PestTrap,
                out List<AuthoredInteriorPlacementPose> poses)
                ? poses
                : null;
        }

        /// <summary>
        /// Host only, in a Pest Control round: resolves the authored poses for the generated dungeon
        /// right after the level finishes generating. A failure leaves nothing prepared and the landed
        /// build resolves them itself.
        /// </summary>
        internal static void PrepareAuthoredPoses()
        {
            if (MoonContractState.GetCurrentContract() != MoonContractType.PestControl || !PestControlContract.IsServerRuntime())
                return;

            try
            {
                long started = MoonContractStepRecorder.Timestamp();
                Dungeon dungeon = CurrentDungeon();
                if (dungeon == null)
                {
                    ContractsBootstrap.Log?.LogWarning("[MoonContracts.Timing] PestControl poses not prepared: no generated dungeon.");
                    return;
                }

                List<AuthoredInteriorPlacementPose> poses = ResolveAuthoredPoses();
                PreparedPoses.Prepare(dungeon, poses);
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Timing] PestControl poses prepared on the generation frame in " +
                    $"{MoonContractStepRecorder.ElapsedMilliseconds(started):0.00}ms (poses={(poses != null ? poses.Count : 0)}).");
            }
            catch (Exception exception)
            {
                PreparedPoses.Clear();
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Timing] PestControl poses not prepared: {exception.Message}");
            }
        }

        /// <summary>
        /// Production resolver used by the eventual contract lifecycle. It waits for Mainframe,
        /// Stash, and CCTV placement, prefers a valid authored pose, then falls back to the
        /// time-sliced open-area probe. Diagnostic best-effort results are never returned here.
        /// </summary>
        internal static IEnumerator ResolveProductionBudgeted(
            Action<PestControlTrapPlacement> onComplete,
            bool reserveOnSuccess = true)
        {
            float waitStartedAt = Time.realtimeSinceStartup;
            float nextProgressLogSeconds = 0f;
            bool degradedReadiness = false;
            HostFacilityPlacementReadiness readiness = AuthoredPlacementRoundReport.HostFacilityPlacementState;

            while (true)
            {
                readiness = AuthoredPlacementRoundReport.HostFacilityPlacementState;
                StartOfRound start = StartOfRound.Instance;
                if (start == null || start.inShipPhase || start.shipIsLeaving)
                {
                    onComplete?.Invoke(null);
                    yield break;
                }

                float elapsedSeconds = Mathf.Max(0f, Time.realtimeSinceStartup - waitStartedAt);
                AuthoredPlacementReadinessDisposition disposition =
                    AuthoredPlacementReadinessPolicy.Evaluate(
                        readiness,
                        elapsedSeconds,
                        nextProgressLogSeconds);

                if (disposition == AuthoredPlacementReadinessDisposition.Ready)
                    break;

                if (disposition == AuthoredPlacementReadinessDisposition.ProceedDegraded)
                {
                    degradedReadiness = true;
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.PestControl] PEST_READINESS_TIMEOUT elapsed={elapsedSeconds:0.0}s " +
                        $"{readiness.ToDiagnosticString()} recovery=reservation-protected-degraded-placement.");
                    break;
                }

                if (disposition == AuthoredPlacementReadinessDisposition.LogAndWait)
                {
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts.PestControl] PEST_READINESS_WAIT elapsed={elapsedSeconds:0.0}s " +
                        $"{readiness.ToDiagnosticString()} timeout={AuthoredPlacementReadinessPolicy.TimeoutSeconds:0}s.");
                    nextProgressLogSeconds =
                        elapsedSeconds + AuthoredPlacementReadinessPolicy.ProgressLogIntervalSeconds;
                }

                yield return null;
            }

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] PEST_PLACEMENT_BEGIN readinessMode=" +
                $"{(degradedReadiness ? "degraded-timeout" : "ready")} {readiness.ToDiagnosticString()}.");

            // #1702 S16: authored poses in order, then the probe's ranked sites; the first whose
            // cage volume is clear, whose lever side is reachable, and whose accessories and
            // compound claim hold is the site. Only the winner used to be finalized, and nothing
            // tested its finished volume, so a staircase through the cage was spawned rather than
            // skipped. The decision lives in PestControlSiteResolver, which the regression drives.
            var source = new ProductionSiteSource(readiness, degradedReadiness);

            // The source's entrance and pose lookups fill this frame; the first candidate validates in the next.
            yield return null;

            PestControlTrapPlacement selected = null;
            bool selectedAuthored = false;
            int selectedIndex = -1;
            IEnumerator resolve = PestControlSiteResolver.Resolve(
                source,
                PestControlPlacementMath.MaxSiteCandidates,
                reserveOnSuccess,
                (site, authored, index) =>
                {
                    selected = site;
                    selectedAuthored = authored;
                    selectedIndex = index;
                });
            while (resolve.MoveNext())
                yield return resolve.Current;

            if (selected == null)
            {
                PestControlTrapPlacement procedural = source.Procedural;
                int rankedCount = source.RankedCount;
                int tried = Math.Min(rankedCount, PestControlPlacementMath.MaxSiteCandidates);
                List<string> reasons;
                if (tried > 0)
                    reasons = new List<string> { $"site-candidates-rejected {tried}/{rankedCount}", source.LastRejection };
                else if (procedural != null)
                    reasons = procedural.GetProductionRejectionReasons(reserveOnSuccess);
                else
                    reasons = new List<string> { "no-placement-result" };
                string rejection = reasons.Count > 0
                    ? string.Join("; ", reasons)
                    : "production-validation-failed";

                // The summary reads the last candidate's own state, so it goes before the status
                // below folds the whole rejection into it.
                LogResult(
                    procedural ?? new PestControlTrapPlacement(),
                    source.Site.Decision("none/" + (source.AuthoredCount + rankedCount)),
                    reserveOnSuccess);

                if (procedural != null)
                    procedural.ReservationStatus = "production-rejected " + rejection;

                string placementSource = procedural != null ? procedural.PlacementSource : "<none>";
                string tile = procedural != null ? procedural.TileName : "<none>";
                string coordinates = procedural != null && procedural.HasResult
                    ? $"({procedural.Center.x:0.00},{procedural.Center.y:0.00},{procedural.Center.z:0.00})"
                    : "<none>";
                string footprint = procedural != null && procedural.HasResult
                    ? procedural.FootprintMeters.ToString("0.00") + "m"
                    : "<none>";
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.PestControl] PEST_PLACEMENT_REJECTED source='{placementSource}' tile='{tile}' " +
                    $"center={coordinates} footprint={footprint} readiness='{(procedural != null ? procedural.ReadinessStatus : readiness.ToDiagnosticString())}' " +
                    $"reasons=[{rejection}].");
                LastResult = procedural;
                onComplete?.Invoke(null);
                yield break;
            }

            string candidate = selectedAuthored
                ? FormatCandidate("authored", selectedIndex, source.AuthoredCount)
                : FormatCandidate("procedural", selectedIndex, source.RankedCount);
            if (!selectedAuthored)
                selected.PlacementSource = "procedural-open-area";
            LastResult = selected;
            LogResult(selected, source.Site.Decision(candidate), reserveOnSuccess);
            LogProductionSelection(selected);
            onComplete?.Invoke(selected);
        }

        private static bool TryValidateAuthoredPose(
            AuthoredInteriorPlacementPose pose,
            out PestControlTrapPlacement placement,
            out string failure)
        {
            failure = string.Empty;
            placement = new PestControlTrapPlacement
            {
                PlacementSource = string.IsNullOrWhiteSpace(pose.Source) ? "authored" : pose.Source,
                AuthoredRecord = pose.Record,
                Tile = pose.Tile,
                TileName = pose.Tile != null ? pose.Tile.name : "<null>",
                Center = pose.WorldPosition,
                Yaw = pose.WorldRotation.eulerAngles.y,
                FootprintMeters = MinFootprintMeters,
                Score = float.MaxValue,
                MeetsMinimumFootprint = true,
                IsBestEffort = false
            };

            if (pose.Tile == null)
            {
                failure = "resolved-tile-null";
                return false;
            }

            int cells = Mathf.CeilToInt(MinFootprintMeters / CellSizeMeters);
            Quaternion rotation = Quaternion.Euler(0f, placement.Yaw, 0f);
            Vector3 right = rotation * Vector3.right;
            Vector3 forward = rotation * Vector3.forward;
            Bounds bounds = pose.Tile.Bounds;
            StartOfRound start = StartOfRound.Instance;
            int mask = start != null ? start.collidersAndRoomMaskAndDefault : ~0;
            var floors = new List<Vector3>(cells * cells);
            var floorColliders = new List<Collider>(cells * cells);
            var ceilings = new List<float>(cells * cells);

            for (int z = 0; z < cells; z++)
            {
                for (int x = 0; x < cells; x++)
                {
                    float localX = (x + 0.5f) * CellSizeMeters - MinFootprintMeters * 0.5f;
                    float localZ = (z + 0.5f) * CellSizeMeters - MinFootprintMeters * 0.5f;
                    Vector3 probe = pose.WorldPosition + right * localX + forward * localZ;
                    placement.CellsSampled++;

                    if (probe.x < bounds.min.x || probe.x > bounds.max.x || probe.z < bounds.min.z || probe.z > bounds.max.z)
                    {
                        placement.Rejections.Add(PestControlCellRejection.OutsideTile);
                        failure = "footprint-outside-tile";
                        return false;
                    }

                    InteriorAnchorService.RecordPhysicsQuery();
                    if (!Physics.Raycast(probe + Vector3.up * 5f, Vector3.down, out RaycastHit floorHit, 12f, mask, QueryTriggerInteraction.Ignore))
                    {
                        placement.Rejections.Add(PestControlCellRejection.NoFloor);
                        failure = "missing-floor";
                        return false;
                    }

                    floors.Add(floorHit.point);
                    floorColliders.Add(floorHit.collider);
                }
            }

            floors.Sort((a, b) => a.y.CompareTo(b.y));
            float floorY = floors[floors.Count / 2].y;
            placement.Center = new Vector3(pose.WorldPosition.x, floorY, pose.WorldPosition.z);
            for (int i = 0; i < floors.Count; i++)
            {
                Vector3 floor = floors[i];
                if (Mathf.Abs(floor.y - floorY) > FloorPlaneToleranceMeters)
                {
                    placement.Rejections.Add(PestControlCellRejection.FloorPlane);
                    failure = "uneven-floor-plane";
                    return false;
                }

                InteriorAnchorService.RecordPhysicsQuery();
                float clearance = CeilingProbeMeters;
                if (Physics.Raycast(floor + Vector3.up * 0.1f, Vector3.up, out RaycastHit ceilingHit, CeilingProbeMeters, mask, QueryTriggerInteraction.Ignore))
                    clearance = ceilingHit.distance + 0.1f;
                if (clearance < MinCeilingMeters)
                {
                    placement.Rejections.Add(PestControlCellRejection.Ceiling);
                    failure = $"ceiling-below-{MinCeilingMeters:0.00}m";
                    return false;
                }

                if (HasClutter(floor, rotation, floorColliders[i], mask))
                {
                    placement.Rejections.Add(PestControlCellRejection.Clutter);
                    failure = "footprint-cluttered";
                    return false;
                }

                if (!NavMesh.SamplePosition(floor + Vector3.up * 0.1f, out _, NavSampleRadiusMeters, NavMesh.AllAreas))
                {
                    placement.Rejections.Add(PestControlCellRejection.NavMesh);
                    failure = "footprint-off-navmesh";
                    return false;
                }

                ceilings.Add(clearance);
                placement.CellsClear++;
            }

            ceilings.Sort();
            placement.CeilingClearanceMeters = ceilings[0];
            placement.MedianCeilingMeters = ceilings[ceilings.Count / 2];
            placement.HasResult = true;
            return true;
        }

        private static bool TryFinalizePlacementAccessories(PestControlTrapPlacement placement, out string failure)
        {
            failure = string.Empty;
            if (placement != null)
                placement.AccessoryValidationFailure = string.Empty;

            if (placement == null || !placement.HasResult)
            {
                failure = "placement-missing";
                if (placement != null)
                    placement.AccessoryValidationFailure = failure;
                return false;
            }

            // The static +Z solver with the same room bounds the site check used. On the production
            // path the site check has already turned the yaw, so this lands on the very slot it
            // validated; the cage volume is not tested again.
            if (!TryResolveCageRoom(placement, out Bounds roomBounds, out _))
            {
                placement.LeverValidated = false;
                failure = "room-unknown";
                placement.AccessoryValidationFailure = failure;
                return false;
            }

            placement.LeverValidated = PestControlCageSite.TryResolveLeverPose(
                placement.Center,
                placement.Yaw,
                CageSideMeters(placement),
                null,
                out placement.LeverPosition,
                out placement.LeverRotation,
                out _,
                roomBounds);
            if (!placement.LeverValidated)
            {
                failure = "lever-floor-unavailable";
                placement.AccessoryValidationFailure = failure;
                return false;
            }

            placement.CeilingLampPositions.Clear();
            Quaternion rotation = Quaternion.Euler(0f, placement.Yaw, 0f);
            Vector3 right = rotation * Vector3.right;
            Vector3 forward = rotation * Vector3.forward;
            Vector3[] axes = { forward, -forward, right, -right };
            StartOfRound start = StartOfRound.Instance;
            int mask = start != null ? start.collidersAndRoomMaskAndDefault : ~0;

            // Lamps are a lighting accessory, not a requirement: they are reserved so nothing else
            // claims the volume, but no lamp geometry is built from these points. A single
            // unmountable lamp used to reject the whole placement and cancel the contract, which
            // is what kept the trap out of every corridor tile. Mount what the room allows and
            // carry on; the count travels in the diagnostics.
            for (int i = 0; i < axes.Length; i++)
            {
                if (TryResolveCeilingLampMount(placement, axes[i], mask, out Vector3 lampPoint))
                    placement.CeilingLampPositions.Add(lampPoint);
            }

            List<FixtureReservationRequest> requests = BuildReservationRequests(placement);
            if (FixtureReservationRegistry.TryGetConflict(requests, out int requestIndex, out FixtureReservationConflict conflict))
            {
                failure = $"compound-volume-{requestIndex} {conflict.ToDiagnosticString()}";
                placement.AccessoryValidationFailure = failure;
                return false;
            }

            placement.AccessoryValidationFailure = string.Empty;
            return true;
        }

        /// <summary>
        /// Ceiling-lamp ring distances, tried outermost first. The outermost rung is the authored
        /// look; the inner rungs pull the ring back over the cage so a corridor whose walls sit
        /// closer than the authored outset still mounts its lamps instead of losing the contract.
        /// </summary>
        private static readonly float[] CeilingLampOutsetLadderMeters =
        {
            PestControlTrapAssembler.CeilingLampOutsetMeters,
            0.45f,
            0f,
            -0.45f
        };

        private static bool TryResolveCeilingLampMount(
            PestControlTrapPlacement placement,
            Vector3 axis,
            int mask,
            out Vector3 mountPoint)
        {
            mountPoint = Vector3.zero;
            float halfSide = placement.FootprintMeters * 0.5f;
            for (int i = 0; i < CeilingLampOutsetLadderMeters.Length; i++)
            {
                float ring = Mathf.Max(0f, halfSide + CeilingLampOutsetLadderMeters[i]);
                Vector3 floor = placement.Center + axis * ring;
                InteriorAnchorService.RecordPhysicsQuery();
                if (!Physics.Raycast(floor + Vector3.up * 0.1f, Vector3.up, out RaycastHit hit, CeilingProbeMeters, mask, QueryTriggerInteraction.Ignore))
                    continue;
                if (hit.distance + 0.1f < LampMinimumClearanceMeters)
                    continue;

                mountPoint = hit.point;
                return true;
            }

            return false;
        }

        private static List<FixtureReservationRequest> BuildReservationRequests(PestControlTrapPlacement placement)
        {
            Quaternion rotation = Quaternion.Euler(0f, placement.Yaw, 0f);
            var requests = new List<FixtureReservationRequest>(2 + PestControlTrapAssembler.CeilingLampCount)
            {
                new FixtureReservationRequest(
                    ReservationLabel + ":cage",
                    placement.PlacementSource,
                    CreateTrapFootprint(placement.FootprintMeters, placement.CeilingClearanceMeters),
                    placement.Center,
                    rotation),
                new FixtureReservationRequest(
                    ReservationLabel + ":lever",
                    placement.PlacementSource,
                    new FixtureFootprint(
                        Vector3.forward, Vector3.back, Vector3.up,
                        new Vector3(
                            PestControlTrapAssembler.LeverReservationSideMeters,
                            PestControlTrapAssembler.LeverReservationHeightMeters,
                            PestControlTrapAssembler.LeverReservationSideMeters),
                        0f, 0f, 0.8f, 1.0f),
                    placement.LeverPosition,
                    placement.LeverRotation)
            };

            for (int i = 0; i < placement.CeilingLampPositions.Count; i++)
            {
                requests.Add(new FixtureReservationRequest(
                    ReservationLabel + ":lamp-" + i,
                    placement.PlacementSource,
                    new FixtureFootprint(
                        Vector3.forward, Vector3.back, Vector3.up,
                        new Vector3(
                            PestControlTrapAssembler.CeilingLampReservationSideMeters,
                            PestControlTrapAssembler.CeilingLampReservationHeightMeters,
                            PestControlTrapAssembler.CeilingLampReservationSideMeters),
                        0f,
                        -PestControlTrapAssembler.CeilingLampReservationHeightMeters,
                        0.2f,
                        0.2f),
                    placement.CeilingLampPositions[i],
                    rotation));
            }

            return requests;
        }

        private static void LogProductionSelection(PestControlTrapPlacement placement)
        {
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] Production placement selected source='{placement.PlacementSource}' " +
                $"tile='{placement.TileName}' center=({placement.Center.x:0.00},{placement.Center.y:0.00},{placement.Center.z:0.00}) " +
                $"footprint={placement.FootprintMeters:0.00}m yaw={placement.Yaw:0.0} " +
                $"ceiling={placement.CeilingClearanceMeters:0.00}m readiness='{placement.ReadinessStatus}' " +
                $"lamps={placement.CeilingLampPositions?.Count ?? 0}/{PestControlTrapAssembler.CeilingLampCount} " +
                $"compoundReservations={(placement.IsReserved ? placement.ReservationGroup.Count : 0)}.");
        }

        private static void StampReadiness(
            PestControlTrapPlacement placement,
            HostFacilityPlacementReadiness readiness,
            bool degraded)
        {
            if (placement == null)
                return;

            placement.UsedDegradedReadiness = degraded;
            placement.ReadinessStatus =
                (degraded ? "degraded-timeout " : "ready ") + readiness.ToDiagnosticString();
        }

        /// <summary>
        /// #1702 S16, host only, once per candidate. The finished cage volume must hold no
        /// facility geometry.
        /// </summary>
        private static bool TryCheckCageVolume(
            PestControlTrapPlacement placement,
            SiteCheckReport site,
            out string rejection)
        {
            PestControlTrapAssembler.DeriveCageMetrics(
                placement.CeilingClearanceMeters,
                out float cageHeight,
                out float restBottom,
                out float postHeight);
            float top = CageTopMeters(cageHeight, restBottom, postHeight);
            site.TopMeters = top;

            if (!PestControlCageSite.IsCageVolumeClear(placement.Center, placement.Yaw, CageSideMeters(placement), top, out Collider blocker))
            {
                site.VolumeToken = "fail(" + DescribeBlocker(blocker) + ")";
                rejection = "cage-volume-blocked";
                return false;
            }

            site.VolumeToken = "pass";
            rejection = string.Empty;
            return true;
        }

        /// <summary>
        /// #1702 S16, host only, after the volume check. One side must give the lever level floor,
        /// a clear operator stand and a complete NavMesh path from the nearest entrance, and the
        /// lever and the stand must lie inside the tile the cage stands in with no wall between
        /// them and the cage. On a pass the cage yaw is turned so that side is local +Z and the lever
        /// pose is stamped before accessory finalization, the claim and the spawn read it; the trap
        /// replicates that pose and every peer builds its lever there.
        /// </summary>
        private static bool TryCheckLeverSide(
            PestControlTrapPlacement placement,
            List<Vector3> entrances,
            SiteCheckReport site,
            out string rejection)
        {
            if (!TryResolveCageRoom(placement, out Bounds roomBounds, out Tile cageTile))
            {
                site.LeverToken = "fail(room-unknown)";
                rejection = "room-unknown";
                return false;
            }

            Vector3 entrance = InteriorAnchorService.GetNearestEntrancePoint(entrances, placement.Center);
            if (!PestControlCageSite.TrySelectLeverYaw(
                    placement.Center,
                    placement.Yaw,
                    CageSideMeters(placement),
                    entrance,
                    out float leverYaw,
                    out Vector3 leverPosition,
                    out Quaternion leverRotation,
                    out Vector3 standPoint,
                    out int sideRank,
                    out string leverFailure,
                    roomBounds))
            {
                site.LeverToken = "fail(" + leverFailure + ")";
                rejection = "lever-side-unreachable";
                return false;
            }

            site.LeverToken =
                $"pass(side={sideRank},yaw={leverYaw:0.0}," +
                $"pos=({leverPosition.x:0.0},{leverPosition.y:0.0},{leverPosition.z:0.0})," +
                $"stand=({standPoint.x:0.0},{standPoint.y:0.0},{standPoint.z:0.0})," +
                $"leverTile='{DescribeTileUnder(leverPosition)}',cageTile='{cageTile.name}')";
            placement.Yaw = leverYaw;
            placement.LeverPosition = leverPosition;
            placement.LeverRotation = leverRotation;
            placement.LeverValidated = true;
            rejection = string.Empty;
            return true;
        }

        /// <summary>
        /// The room the lever must stay in: the placement's tile, else the tile owning the floor
        /// collider under the cage centre. False when neither names a tile.
        /// </summary>
        private static bool TryResolveCageRoom(PestControlTrapPlacement placement, out Bounds bounds, out Tile tile)
        {
            tile = placement.Tile != null ? placement.Tile : FindTileUnder(placement.Center);
            bounds = tile != null ? tile.Bounds : default;
            return tile != null;
        }

        private static Tile FindTileUnder(Vector3 point)
        {
            InteriorAnchorService.RecordPhysicsQuery();
            return Physics.Raycast(
                    point + Vector3.up * FloorTileProbeLiftMeters,
                    Vector3.down,
                    out RaycastHit hit,
                    FloorTileProbeLengthMeters,
                    PestControlCageSite.FacilityMask,
                    QueryTriggerInteraction.Ignore)
                ? hit.collider.GetComponentInParent<Tile>()
                : null;
        }

        private static string DescribeTileUnder(Vector3 point)
        {
            Tile tile = FindTileUnder(point);
            return tile != null ? tile.name : "none";
        }

        /// <summary>The side PestControlTrapAssembler.Build clamps the replicated footprint to.</summary>
        private static float CageSideMeters(PestControlTrapPlacement placement)
        {
            return Mathf.Clamp(placement.FootprintMeters, MinFootprintMeters * 0.5f, MaxFootprintMeters);
        }

        /// <summary>Top of the built rig above its floor: the winch heads or the raised cage top, whichever is higher.</summary>
        private static float CageTopMeters(float cageHeight, float restBottom, float postHeight)
        {
            return Mathf.Max(postHeight + PestControlTrapAssembler.WinchHeadMeters, restBottom + cageHeight);
        }

        /// <summary>Names the collider in the cage volume, its layer and its root object (and its tile, when it has one).</summary>
        private static string DescribeBlocker(Collider blocker)
        {
            if (blocker == null)
                return "unknown";

            int layer = blocker.gameObject.layer;
            string layerName = LayerMask.LayerToName(layer);
            Tile tile = blocker.GetComponentInParent<Tile>();
            return $"'{blocker.name}' layer={(string.IsNullOrEmpty(layerName) ? layer.ToString() : $"{layerName}({layer})")} " +
                   $"root='{blocker.transform.root.name}'" +
                   (tile != null ? $" tile='{tile.name}'" : string.Empty);
        }

        private static string FormatCandidate(string source, int index, int count)
        {
            return $"{source}#{index + 1}/{count}";
        }

        private static void LogSiteReject(
            string candidate,
            PestControlTrapPlacement placement,
            SiteCheckReport site,
            string reason)
        {
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] PEST_PLACEMENT_SITE_REJECT candidate={candidate} " +
                $"source='{placement.PlacementSource}' tile='{placement.TileName}' " +
                $"center=({placement.Center.x:0.0},{placement.Center.y:0.0},{placement.Center.z:0.0}) " +
                $"footprint={placement.FootprintMeters:0.00}m yaw={placement.Yaw:0.0} top={site.TopText} " +
                $"volumeCheck={site.VolumeToken} lever={site.LeverToken} reason='{reason}'.");
        }

        /// <summary>
        /// #1702 S16. What the site check found for the candidate it ran on last; the rejection
        /// lines and the one production summary read it. One per resolve.
        /// </summary>
        private sealed class SiteCheckReport
        {
            private const string NotRun = "fail(not-run)";

            internal float TopMeters = float.NaN;
            internal string VolumeToken = NotRun;
            internal string LeverToken = NotRun;

            internal string TopText => float.IsNaN(TopMeters) ? "none" : $"{TopMeters:0.00}m";

            internal void Reset()
            {
                TopMeters = float.NaN;
                VolumeToken = NotRun;
                LeverToken = NotRun;
            }

            internal string Decision(string candidate)
            {
                return $"candidate={candidate} volumeCheck={VolumeToken} lever={LeverToken}";
            }
        }

        /// <summary>
        /// #1702 S16. The production side of <see cref="PestControlSiteResolver"/>: authored poses
        /// from the store, the budgeted probe's ranked tiles and the physics site checks. One per
        /// resolve; it carries the site report the rejection lines and the one summary read.
        /// </summary>
        private sealed class ProductionSiteSource : IPestControlSiteSource<PestControlTrapPlacement>
        {
            internal readonly SiteCheckReport Site = new SiteCheckReport();

            // Fetched once per resolve: the entrance list is a fresh copy per call, and every
            // candidate's lever side is pathed from whichever member is nearest to it. The poses are
            // the ones prepared on the generation frame when they are ready.
            private readonly List<Vector3> _entrances;
            private readonly List<AuthoredInteriorPlacementPose> _poses;
            private readonly List<TileScan> _ranked = new List<TileScan>();
            private readonly HostFacilityPlacementReadiness _readiness;
            private readonly bool _degradedReadiness;

            internal ProductionSiteSource(HostFacilityPlacementReadiness readiness, bool degradedReadiness)
            {
                _readiness = readiness;
                _degradedReadiness = degradedReadiness;
                using (new MoonContractTimingScope("PestControl.Source.Entrances"))
                    _entrances = InteriorAnchorService.GetInteriorEntrancePositions();
                bool prepared;
                using (new MoonContractTimingScope("PestControl.Source.Poses"))
                    _poses = PreparedPoses.TakeOrResolve(CurrentDungeon(), ResolveAuthoredPoses, out prepared);
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.PestControl] PEST_POSES source={(prepared ? "prepared" : "resolved-now")} count={AuthoredCount}.");
            }

            /// <summary>The probe's result; each ranked candidate is applied to it in turn.</summary>
            internal PestControlTrapPlacement Procedural { get; private set; }

            /// <summary>Why the most recently rejected candidate failed.</summary>
            internal string LastRejection { get; private set; } = string.Empty;

            public int AuthoredCount => _poses != null ? _poses.Count : 0;

            public int RankedCount => Procedural != null ? _ranked.Count : 0;

            public IEnumerator ScanRanked()
            {
                // The procedural tokens must not describe the last authored pose.
                Site.Reset();
                IEnumerator probe = RunProbe(true, reserveOnSuccess: false, result => Procedural = result, _ranked);
                while (probe.MoveNext())
                    yield return probe.Current;

                StampReadiness(Procedural, _readiness, _degradedReadiness);
            }

            public bool TryLoad(bool authored, int index, out PestControlTrapPlacement site, out string failure)
            {
                Site.Reset();
                if (authored)
                {
                    using (new MoonContractTimingScope("PestControl.Resolve.Pose"))
                    {
                        if (!TryValidateAuthoredPose(_poses[index], out site, out failure))
                            return false;
                    }

                    StampReadiness(site, _readiness, _degradedReadiness);
                    return true;
                }

                site = Procedural;
                Apply(site, _ranked[index], meetsMinimum: true);
                // Nothing an earlier candidate left behind may describe this one.
                site.LeverValidated = false;
                site.AccessoryValidationFailure = string.Empty;
                site.ReservationStatus = "not-reserved";
                failure = string.Empty;
                return true;
            }

            public bool CheckVolume(PestControlTrapPlacement site, out string failure)
            {
                using (new MoonContractTimingScope("PestControl.Resolve.Volume"))
                    return TryCheckCageVolume(site, Site, out failure);
            }

            public bool CheckLever(PestControlTrapPlacement site, out string failure)
            {
                using (new MoonContractTimingScope("PestControl.Resolve.Lever"))
                    return TryCheckLeverSide(site, _entrances, Site, out failure);
            }

            public bool FinalizeAccessories(PestControlTrapPlacement site, out string failure)
            {
                using (new MoonContractTimingScope("PestControl.Resolve.Accessories"))
                    return TryFinalizePlacementAccessories(site, out failure);
            }

            public bool Reserve(PestControlTrapPlacement site, out string failure)
            {
                bool reserved;
                using (new MoonContractTimingScope("PestControl.Resolve.Reserve"))
                    reserved = TryReservePlacement(site);
                if (reserved)
                {
                    failure = string.Empty;
                    return true;
                }

                failure = "reservation " + site.ReservationStatus;
                return false;
            }

            public void Rejected(
                PestControlTrapPlacement site,
                bool authored,
                int index,
                int count,
                PestControlSiteStage stage,
                string failure)
            {
                LastRejection = failure;
                // A pose that fails a check is a failed authored placement. A lost claim is not the
                // pose's fault, and TryReservePlacement has already warned about it.
                if (authored && stage != PestControlSiteStage.Reservation)
                {
                    AuthoredInteriorPlacementPose pose = _poses[index];
                    AuthoredPlacementRoundReport.RecordValidationFailed(pose.Record, new[] { failure });
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.PestControl] Authored pest-trap id='{pose.Record?.objectId ?? "<unknown>"}' " +
                        $"rejected: {failure}. Falling back.");
                }

                LogSiteReject(FormatCandidate(authored ? "authored" : "procedural", index, count), site, Site, failure);
            }
        }
    }
}
