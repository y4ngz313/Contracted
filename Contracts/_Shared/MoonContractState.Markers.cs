using System.Collections.Generic;
using DunGen;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
using Y4NGZCompany.Contracts.Survey;
using Y4NGZCompany.Contracts.Whistleblower;
using Y4NGZCompany.Contracts.Payload;
using Y4NGZCompany.Contracts.WasteDisposal;
using Y4NGZCompany.Contracts.PestControl;
using Y4NGZCompany.Contracts.Lgu;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Escalations._Shared;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        // Refilled on every call. Every reader (LethalCCTV's radar, target cache and
        // fixture placement through MoonContractObjectiveMarkerApi, the pilot section) walks the
        // list inside its own call and keeps nothing, so one buffer replaces a new list per call.
        private static readonly List<MoonContractObjectiveMarker> CctvObjectiveMarkerBuffer = new List<MoonContractObjectiveMarker>(8);

        private static void UpdateShadowRaidMarkerState()
        {
            if (ContractsBootstrap.PerformanceTimingLogging?.Value != true)
            {
                ShadowRaidContract.UpdateObjectiveMarkerState();
                return;
            }
            _markerTimingCount = 0;
            long branchStart = System.Diagnostics.Stopwatch.GetTimestamp();
            using var collection = new MoonContractTimingScope.Collection(MarkerTimingRecorder);
            using (new MoonContractTimingScope("ShadowRaid.Markers.Prepare"))
                ShadowRaidContract.UpdateObjectiveMarkerState();
            ReportMarkerTiming(ContractRuntimeFrameBudget.ElapsedMilliseconds(branchStart));
        }

        internal static IReadOnlyList<MoonContractObjectiveMarker> GetCctvObjectiveMarkers()
        {
            if (ContractsBootstrap.PerformanceTimingLogging?.Value != true)
                return CollectCctvObjectiveMarkers();
            _markerTimingCount = 0;
            long readStart = System.Diagnostics.Stopwatch.GetTimestamp();
            using var collection = new MoonContractTimingScope.Collection(MarkerTimingRecorder);
            try
            {
                using (new MoonContractTimingScope("GetCctvObjectiveMarkers"))
                    return CollectCctvObjectiveMarkers();
            }
            finally
            {
                // The radar read is measured like the marker branch: 2 ms throttled, 10 ms always.
                ReportMarkerTiming(ContractRuntimeFrameBudget.ElapsedMilliseconds(readStart));
            }
        }

        private static IReadOnlyList<MoonContractObjectiveMarker> CollectCctvObjectiveMarkers()
        {
            List<MoonContractObjectiveMarker> markers = CctvObjectiveMarkerBuffer;
            markers.Clear();
            // Escalation cargo is relevant even alongside a different contract. The
            // live-crate list avoids a scene-wide FindObjectsOfType on every call (4 Hz while
            // the CCTV radar is up).
            long cratesStart = MoonContractTimingScope.Timestamp();
            IReadOnlyList<ShadowRaidCargoCrate> crates = ShadowRaidCargoCrate.Live;
            for (int i = 0; i < crates.Count; i++)
            {
                ShadowRaidCargoCrate crate = crates[i];
                if (IsSealedObjectiveCache(crate))
                    AddCctvMarker(markers, "BLACKSITE CRATE", crate.InteractionPosition, 0.8f, 0, target: crate);
            }
            MoonContractTimingScope.Record("GetCctvObjectiveMarkers.CargoCrates", cratesStart);
            MoonContractType currentContract = GetCurrentContract();
            bool allowPreRuntime = currentContract == MoonContractType.ShadowRaid;
            if (!allowPreRuntime && !IsContractRuntimeActive())
                return markers;

            switch (currentContract)
            {
                case MoonContractType.Whistleblower:
                    using (new MoonContractTimingScope("GetCctvObjectiveMarkers.Whistleblower"))
                        AddWhistleblowerCctvMarkers(markers);
                    break;
                case MoonContractType.BlackoutAudit:
                    using (new MoonContractTimingScope("GetCctvObjectiveMarkers.BlackoutAudit"))
                        AddBlackoutCctvMarkers(markers);
                    break;
                case MoonContractType.ContainmentBreach:
                    // Deliberately emits nothing. Every other contract in
                    // this switch has a physical thing to walk to: a breaker, a
                    // bomb, a cart, an incinerator. ContainmentBreach has none.
                    // Its objectives are timed survival waves (see
                    // GetContainmentBreachObjectives), scored on how long the crew
                    // stays inside a sealed facility, and the lockdown gates that
                    // Core's LockdownGates builds are the boundary of the
                    // fight rather than a destination in it. A blip here would
                    // have to be invented, and an invented objective marker is
                    // worse than none. This case exists so the absence reads as a
                    // decision instead of an oversight; if the contract ever gains
                    // a real target object, add AddContainmentBreachCctvMarkers
                    // here alongside the others.
                    break;
                case MoonContractType.ShadowRaid:
                    using (new MoonContractTimingScope("GetCctvObjectiveMarkers.ShadowRaid"))
                        AddShadowRaidCctvMarkers(markers);
                    break;
                case MoonContractType.Survey:
                    using (new MoonContractTimingScope("GetCctvObjectiveMarkers.Survey"))
                        AddSurveyCctvMarkers(markers);
                    break;
                case MoonContractType.Payload:
                    using (new MoonContractTimingScope("GetCctvObjectiveMarkers.Payload"))
                        AddPayloadCctvMarkers(markers);
                    break;
                case MoonContractType.WasteDisposal:
                    using (new MoonContractTimingScope("GetCctvObjectiveMarkers.WasteDisposal"))
                        AddWasteDisposalCctvMarkers(markers);
                    break;
                case MoonContractType.PestControl:
                    using (new MoonContractTimingScope("GetCctvObjectiveMarkers.PestControl"))
                        AddPestControlCctvMarkers(markers);
                    break;
                // One blip per LGU-backed directive, on the object LGU spawned - the
                // laptop, the nest, the scavenger, the pentagram, the device.
                case MoonContractType.LguDataRetrieval:
                case MoonContractType.LguExtermination:
                case MoonContractType.LguExtraction:
                case MoonContractType.LguExorcism:
                case MoonContractType.LguDefusal:
                    using (new MoonContractTimingScope("GetCctvObjectiveMarkers.Lgu"))
                        AddLguCctvMarkers(markers, currentContract);
                    break;
            }

            return markers;
        }

        /// <summary>
        /// A military cache that is still an objective: live this round, sealed and drawn (the marker and the
        /// reveal hide with the crate's renderers, a hidden hull's ride included), and either escalation
        /// cargo or a Shadow Raid crate during Shadow Raid.
        /// </summary>
        private static bool IsSealedObjectiveCache(ShadowRaidCargoCrate crate)
        {
            return crate != null && crate.IsLiveThisRound && !crate.Opened && !crate.VisualRenderersSuppressed
                && (crate.IsRetrievalCargo || GetCurrentContract() == MoonContractType.ShadowRaid);
        }

        /// <summary>Adds every sealed military cache (<see cref="IsSealedObjectiveCache"/>) for the scan reveal. Allocates nothing.</summary>
        internal static void CopyObjectiveCaches(List<Component> into)
        {
            IReadOnlyList<ShadowRaidCargoCrate> crates = ShadowRaidCargoCrate.Live;
            for (int i = 0; i < crates.Count; i++)
            {
                ShadowRaidCargoCrate crate = crates[i];
                if (IsSealedObjectiveCache(crate))
                    into.Add(crate);
            }
        }

        private const string BlackoutLocateKey = "blackout.locate";

        /// <summary>DunGen tile bounds for the pity timer's inside test. Filled by
        /// <see cref="PrepareLocateTileBounds"/> once per generated dungeon, outside the collector, into
        /// a buffer kept across rounds; only a dungeon larger than any before it grows the buffer.</summary>
        private static Bounds[] _locateTileBounds = new Bounds[256];
        private static int _locateTileBoundsCount;
        private static Dungeon _locateTileBoundsDungeon;

        /// <summary>
        /// Snapshots the current dungeon's tile bounds for <see cref="CollectLocateTargets"/>
        /// when the dungeon changed since the last snapshot; otherwise a reference compare. The
        /// objective hint calls it before each sample, outside the collector, so the collector itself
        /// never allocates; the only allocation is a buffer growth for a dungeon with more than 256
        /// tiles (or more than any before it this session), once per such dungeon.
        /// </summary>
        internal static void PrepareLocateTileBounds()
        {
            Dungeon dungeon = ResolveCurrentDungeon();
            if (dungeon == null || dungeon == _locateTileBoundsDungeon)
                return;

            _locateTileBoundsDungeon = dungeon;
            _locateTileBoundsCount = 0;
            var tiles = dungeon.AllTiles;
            if (tiles == null)
                return;

            int count = tiles.Count;
            if (_locateTileBounds.Length < count)
                _locateTileBounds = new Bounds[Mathf.NextPowerOfTwo(count)];
            for (int i = 0; i < count; i++)
            {
                Tile tile = tiles[i];
                if (tile != null)
                    _locateTileBounds[_locateTileBoundsCount++] = tile.Bounds;
            }
        }

        private static Dungeon ResolveCurrentDungeon()
        {
            RoundManager round = RoundManager.Instance;
            RuntimeDungeon generator = round != null ? round.dungeonGenerator : null;
            return generator != null && generator.Generator != null ? generator.Generator.CurrentDungeon : null;
        }


        /// <summary>
        /// The current contract's locate/hint target set, for the objective pity timer and HUD scan-pin
        /// chevron (#1197, extended in #2226 D3 to cover Shadow Raid and Survey indoor targets).
        /// Allocates nothing, runs no scene search and calls no Ensure* entry point. Wesley side
        /// objectives and outdoor props are never included here.
        /// </summary>
        internal static bool CollectLocateTargets(List<Component> insideTargets, out string rowKey, out bool rowFound, out int foundCount)
            => CollectLocateTargets(insideTargets, null, out rowKey, out rowFound, out foundCount);

        internal static bool CollectLocateTargets(
            List<Component> insideTargets,
            List<Vector3> insidePositions,
            out string rowKey,
            out bool rowFound,
            out int foundCount)
        {
            rowKey = null;
            rowFound = false;
            foundCount = 0;
            if (insideTargets == null)
                return false;
            insideTargets.Clear();
            insidePositions?.Clear();
            if (!IsContractRuntimeActive())
                return false;

            MoonContractType contract = GetCurrentContract();
            switch (contract)
            {
                case MoonContractType.WasteDisposal:
                {
                    WasteDisposalIncineratorController incinerator = WasteDisposalContract.ActiveIncinerator;
                    if (incinerator == null || incinerator.IsComplete)
                        return false;
                    rowKey = WasteDisposalContract.LocateKey;
                    rowFound = WasteDisposalContract.Located;
                    AddTileInsideTarget(insideTargets, insidePositions, incinerator, rowFound);
                    break;
                }
                case MoonContractType.PestControl:
                {
                    PestControlTrapController trap = PestControlContract.ActiveTrap;
                    if (trap == null || trap.FootprintMeters <= 0f
                        || PestControlCaptureProgress.IsSatisfied(trap.CapturedTotal, PestControlContract.GetCapturesRequired()))
                        return false;
                    rowKey = PestControlObjectiveLines.LocateKey;
                    rowFound = PestControlContract.Located;
                    AddTileInsideTarget(insideTargets, insidePositions, trap, rowFound);
                    break;
                }
                case MoonContractType.Payload:
                {
                    PayloadCartController cart = PayloadContract.ActiveCart;
                    if (cart == null || cart.IsDelivered || cart.IsFailed)
                        return false;
                    rowKey = PayloadContract.LocateKey;
                    // The row's own term: the replicated one-way located flag, or already out. The
                    // cart's own two-way side flag moves only when the cart crosses an entrance, so an
                    // unfound cart is still tested against the tiles before it counts as inside.
                    rowFound = cart.IsLocated || cart.IsOutside;
                    AddTileInsideTarget(insideTargets, insidePositions, cart, rowFound);
                    break;
                }
                case MoonContractType.BlackoutAudit:
                    if (!CollectBlackoutLocateTargets(insideTargets, insidePositions, out foundCount))
                        return false;
                    rowKey = BlackoutLocateKey;
                    rowFound = foundCount >= BlackoutBreakerZones.Count;
                    return true;
                case MoonContractType.Whistleblower:
                {
                    WhistleblowerEnemyAI witness = _whistleblowerEnemy;
                    if (witness == null || witness.Neutralized || _whistleblowerNeutralized || _whistleblowerExtracted)
                        return false;
                    rowKey = WhistleblowerObjectiveLines.LocateKey;
                    // A stationary witness can still need a hint when the crew
                    // loses sight of him around a corner.
                    rowFound = witness.IsObservedRecently || witness.IsInCustody;
                    if (!rowFound && witness.IsInsideFacility)
                    {
                        insideTargets.Add(witness);
                        insidePositions?.Add(ContractObjectiveLocateSight.ResolveHintWorldPosition(witness));
                    }
                    break;
                }
                case MoonContractType.LguDataRetrieval:
                case MoonContractType.LguExtermination:
                case MoonContractType.LguExtraction:
                case MoonContractType.LguExorcism:
                case MoonContractType.LguDefusal:
                {
                    if (!LguContractRuntime.TryGetLocateState(contract, out rowKey, out rowFound, out Component target))
                        return false;
                    if (target != null && target.gameObject.activeInHierarchy)
                        AddTileInsideTarget(insideTargets, insidePositions, target, rowFound);
                    break;
                }
                case MoonContractType.ShadowRaid:
                    return CollectShadowRaidLocateTargets(insideTargets, insidePositions, out rowKey, out rowFound, out foundCount);
                case MoonContractType.Survey:
                    return CollectSurveyLocateTargets(insidePositions, out rowKey, out rowFound, out foundCount);
                default:
                    // Containment Breach and Salvage carry no locate row.
                    return false;
            }

            foundCount = rowFound ? 1 : 0;
            return true;
        }

        /// <summary>Every unrestored, unfound breaker inside the facility. Reads the zone latches
        /// the card's Blackout poll maintains; it never advances them.</summary>
        private static bool CollectBlackoutLocateTargets(List<Component> insideTargets, List<Vector3> insidePositions, out int foundCount)
        {
            foundCount = 0;
            if (_blackoutUnsupportedThisRound || _blackoutCompleted || BlackoutBreakerZones.Count == 0)
                return false;

            for (int i = 0; i < BlackoutBreakerZones.Count; i++)
            {
                BlackoutBreakerZone zone = BlackoutBreakerZones[i];
                if (zone == null)
                    continue;
                if (zone.Found || zone.Restored)
                {
                    foundCount++;
                    continue;
                }
                if (zone.Breaker != null && IsInsideFacilityTiles(zone.Breaker.transform.position))
                {
                    insideTargets.Add(zone.Breaker);
                    insidePositions?.Add(ContractObjectiveLocateSight.ResolveHintWorldPosition(zone.Breaker));
                }
            }

            return true;
        }

        private static bool CollectShadowRaidLocateTargets(
            List<Component> insideTargets,
            List<Vector3> insidePositions,
            out string rowKey,
            out bool rowFound,
            out int foundCount)
        {
            rowKey = "shadow.drill.mount";
            rowFound = false;
            foundCount = 0;
            if (ShadowRaidContract.HardDriveFound
                || ShadowRaidContract.DriveExtracted
                || (ShadowRaidContract.DrillLostShortfall && !ShadowRaidContract.DrillCompleted))
            {
                return false;
            }

            var container = BreachContainerController.FindObjective();
            if (container == null) return false;

            if (container.HasDrillActivity)
                ReportContractSlotLocated(MoonContractType.ShadowRaid, 0, confirmedByProgress: true);
            else if (!IsContractSlotLocated(MoonContractType.ShadowRaid, 0)
                && ContractObjectiveLocateSight.CheckComponent(container))
                ReportContractSlotLocated(MoonContractType.ShadowRaid, 0);

            rowFound = container.HasDrillActivity || IsContractSlotLocated(MoonContractType.ShadowRaid, 0);
            foundCount = rowFound ? 1 : 0;
            if (!rowFound && IsInsideFacilityTiles(container.transform.position))
            {
                insideTargets.Add(container);
                insidePositions?.Add(ContractObjectiveLocateSight.ResolveHintWorldPosition(container));
            }
            return true;
        }

        private static bool CollectSurveyLocateTargets(
            List<Vector3> insidePositions,
            out string rowKey,
            out bool rowFound,
            out int foundCount)
        {
            rowKey = "survey.plant";
            rowFound = false;
            foundCount = 0;
            if (!_surveyTargetsInitialized || _surveyTargets == null || _surveyTargets.Count == 0)
                return false;

            int total = _surveyTargets.Count;
            int placedCount = 0;
            for (int i = 0; i < total; i++)
            {
                if (_surveyTargets[i].Placed)
                    placedCount++;
            }

            if (placedCount >= total || (_surveyBeaconsLostShortfall && placedCount < total))
                return false;

            for (int i = 0; i < total; i++)
            {
                SurveyTarget site = _surveyTargets[i];
                if (site.Placed)
                {
                    ReportContractSlotLocated(MoonContractType.Survey, i, confirmedByProgress: true);
                    foundCount++;
                    continue;
                }

                if (IsContractSlotLocated(MoonContractType.Survey, i))
                {
                    foundCount++;
                    continue;
                }

                if (ContractObjectiveLocateSight.CheckSurveySite(site.Position, site.Radius, site.FloorY))
                {
                    ReportContractSlotLocated(MoonContractType.Survey, i);
                    foundCount++;
                    continue;
                }

                if (IsInsideFacilityTiles(site.Position))
                    insidePositions?.Add(new Vector3(site.Position.x, site.FloorY + 0.85f, site.Position.z));
            }

            rowFound = foundCount >= total;
            return true;
        }

        private static void AddTileInsideTarget(List<Component> insideTargets, List<Vector3> insidePositions, Component target, bool rowFound)
        {
            if (!rowFound && target != null && IsInsideFacilityTiles(target.transform.position))
            {
                insideTargets.Add(target);
                insidePositions?.Add(ContractObjectiveLocateSight.ResolveHintWorldPosition(target));
            }
        }

        /// <summary>Inside the generated dungeon's tile bounds, XYZ with the Blackout helpers'
        /// 0.4 m slack. The facility sits far below the moon surface, so the height test is what
        /// keeps an outdoor object over the facility's footprint outside. Reads the snapshot only:
        /// one taken for another dungeon, or none, reads as outside.</summary>
        private static bool IsInsideFacilityTiles(Vector3 position)
        {
            Dungeon dungeon = ResolveCurrentDungeon();
            if (dungeon == null || dungeon != _locateTileBoundsDungeon)
                return false;

            for (int i = 0; i < _locateTileBoundsCount; i++)
            {
                Bounds bounds = _locateTileBounds[i];
                if (position.x >= bounds.min.x - 0.4f && position.x <= bounds.max.x + 0.4f
                    && position.z >= bounds.min.z - 0.4f && position.z <= bounds.max.z + 0.4f
                    && position.y >= bounds.min.y - 0.4f && position.y <= bounds.max.y + 0.4f)
                {
                    return true;
                }
            }

            return false;
        }

        private static void AddWhistleblowerCctvMarkers(List<MoonContractObjectiveMarker> markers)
        {
            EnsureWhistleblowerTarget();
            if (_whistleblowerEnemy == null || _whistleblowerNeutralized)
                return;

            // colorKind 0 while a Blacksite escort has him, 1 otherwise. Zero is the
            // hostile tier the attached payload cart already uses (AddPayloadCctvMarkers passes
            // `cart.IsAttached ? 0 : 1`), so a witness being marched out reads on the monitor the
            // same way a cart under a soldier's hands does. There is no MarkerPriority symbol: the
            // marker priority is this argument.
            AddCctvMarker(
                markers,
                "WITNESS",
                _whistleblowerEnemy.MarkerPosition,
                1.8f,
                _whistleblowerEnemy.IsInCustody ? 0 : 1, target: _whistleblowerEnemy);
        }

        private static void AddBlackoutCctvMarkers(List<MoonContractObjectiveMarker> markers)
        {
            EnsureBlackoutAudit();
            if (BlackoutBreakerZones.Count > 0 && !_blackoutCompleted)
            {
                foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
                {
                    if (zone?.Breaker == null || zone.Restored)
                        continue;
                    AddCctvMarker(markers, $"BREAKER {zone.Index + 1}", zone.Breaker.transform.position + Vector3.up * 1.0f, 1.45f, 0, target: zone.Breaker);
                }

                return;
            }

            if (_blackoutBreaker != null && !_blackoutCompleted)
                AddCctvMarker(markers, "BREAKER BOX", _blackoutBreaker.transform.position + Vector3.up * 1.0f, 1.45f, 0, target: _blackoutBreaker);
        }

        private static void AddShadowRaidCctvMarkers(List<MoonContractObjectiveMarker> markers)
        {
            ShadowRaidContract.AddObjectiveMarkers(markers);
        }

        private static void AddSurveyCctvMarkers(List<MoonContractObjectiveMarker> markers)
        {
            EnsureSurveyTargets();
            if (_surveyTargets == null)
                return;

            for (int i = 0; i < _surveyTargets.Count; i++)
            {
                SurveyTarget target = _surveyTargets[i];
                if (target.Placed)
                    continue;

                AddCctvMarker(markers, $"SURVEY {i + 1}", target.Position + Vector3.up * 0.05f, target.Radius, 0, isArea: true, key: $"survey:{i}");
            }
        }

        private static void AddPayloadCctvMarkers(List<MoonContractObjectiveMarker> markers)
        {
            PayloadCartController cart = PayloadContract.ActiveCart;
            if (cart == null || cart.IsDelivered)
                return;

            AddCctvMarker(markers, "PAYLOAD", cart.MarkerPosition, 1.6f, cart.IsAttached ? 0 : 1, target: cart);
        }

        private static void AddWasteDisposalCctvMarkers(List<MoonContractObjectiveMarker> markers)
        {
            WasteDisposalIncineratorController incinerator = WasteDisposalContract.ActiveIncinerator;
            if (incinerator == null || incinerator.IsComplete)
                return;

            int colorKind = incinerator.StagedValue >= incinerator.RequiredValue ? 0 : 1;
            AddCctvMarker(markers, "INCINERATOR", incinerator.MarkerPosition, 1.8f, colorKind, target: incinerator);
        }

        private static void AddPestControlCctvMarkers(List<MoonContractObjectiveMarker> markers)
        {
            PestControlTrapController trap = PestControlContract.ActiveTrap;
            if (trap == null
                || PestControlCaptureProgress.IsSatisfied(trap.CapturedTotal, PestControlContract.GetCapturesRequired()))
                return;

            AddCctvMarker(markers, "PEST CONTROL RIG", trap.MarkerPosition, 1.8f, trap.SpecimenLured ? 0 : 1, target: trap);
        }

        /// <summary>The Lategame Upgrades-backed directives all blip one object. The
        /// runtime owns the label and the position because it also owns the cached component;
        /// this method only decides how it renders.</summary>
        private static void AddLguCctvMarkers(List<MoonContractObjectiveMarker> markers, MoonContractType contract)
        {
            if (!LguContractRuntime.TryGetCctvMarker(contract, out string label, out Vector3 position, out bool isComplete, out Component target))
                return;

            bool area = contract == MoonContractType.LguExorcism;
            if (area && target != null) position = target.transform.position + Vector3.up * 0.05f;
            AddCctvMarker(markers, label, position, 1.6f, isComplete ? 0 : 1, isComplete, target, isArea: area);
        }

        private static void AddCctvMarker(
            List<MoonContractObjectiveMarker> markers,
            string label,
            Vector3 position,
            float radius,
            int colorKind,
            bool isComplete = false, Component target = null, bool isArea = false, string key = null)
        {
            if (markers == null)
                return;
            if (float.IsNaN(position.x) || float.IsNaN(position.y) || float.IsNaN(position.z))
                return;

            markers.Add(new MoonContractObjectiveMarker
            {
                Key = key ?? (target != null ? "object:" + target.GetInstanceID() : label),
                Target = target,
                IsArea = isArea,
                Label = string.IsNullOrWhiteSpace(label) ? "OBJECTIVE" : label,
                Position = position,
                Radius = Mathf.Clamp(radius, 0.35f, isArea ? 30f : 4f),
                ColorKind = colorKind,
                IsComplete = isComplete,
            });
        }
    }
}
