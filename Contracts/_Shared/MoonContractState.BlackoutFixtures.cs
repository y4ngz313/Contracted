using System;
using System.Collections.Generic;
using System.Linq;
using DunGen;
using GameNetcodeStuff;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static readonly List<BlackoutPoweredFixture> BlackoutPoweredFixtures = new List<BlackoutPoweredFixture>();

        /// <summary>The fixture build is the expensive half of the blackout zone
        /// init, and it runs on the landed frame on every machine, so it is resumable: the
        /// vanilla powered-light lists are folded in on the opening pass, and the untagged
        /// interior sweep — one <c>FindObjectsOfType&lt;Light&gt;</c> tested against every
        /// dungeon tile — is metered out over subsequent passes against one Light snapshot
        /// and one tile-bounds snapshot taken at the start of the build.</summary>
        private enum BlackoutFixtureBuildResult
        {
            Pending,
            Ready,
            Failed
        }

        private const int BlackoutFixtureSweepLightsPerPass = 64;
        private static Light[] _blackoutFixtureSweepLights;
        private static Bounds[] _blackoutFixtureSweepTileBounds;
        private static HashSet<Light> _blackoutFixtureSweepSeenLights;
        private static int _blackoutFixtureSweepCursor;
        private static int _blackoutFixtureSweepAdded;
        private static bool _blackoutFixturesSwept;

        private static void ResetBlackoutFixtureBuild()
        {
            _blackoutFixtureSweepLights = null;
            _blackoutFixtureSweepTileBounds = null;
            _blackoutFixtureSweepSeenLights = null;
            _blackoutFixtureSweepCursor = 0;
            _blackoutFixtureSweepAdded = 0;
            _blackoutFixturesSwept = false;
        }

        private static bool IsBlackoutFixtureBuildInProgress => _blackoutFixtureSweepLights != null;

        private static BlackoutFixtureBuildResult PumpBlackoutPoweredFixtureBuild()
        {
            var round = RoundManager.Instance;
            if (round == null)
            {
                ResetBlackoutFixtureBuild();
                return BlackoutFixtureBuildResult.Failed;
            }

            if (!IsBlackoutFixtureBuildInProgress)
            {
                if (!BeginBlackoutPoweredFixtureBuild(round))
                {
                    ResetBlackoutFixtureBuild();
                    return BlackoutFixtureBuildResult.Failed;
                }

                return BlackoutFixtureBuildResult.Pending;
            }

            Light[] lights = _blackoutFixtureSweepLights;
            int end = Mathf.Min(lights.Length, _blackoutFixtureSweepCursor + BlackoutFixtureSweepLightsPerPass);
            for (; _blackoutFixtureSweepCursor < end; _blackoutFixtureSweepCursor++)
                ExamineBlackoutFixtureSweepLight(lights[_blackoutFixtureSweepCursor]);

            if (_blackoutFixtureSweepCursor < lights.Length)
                return BlackoutFixtureBuildResult.Pending;

            if (_blackoutFixtureSweepAdded > 0)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout fixture sweep added {_blackoutFixtureSweepAdded} untagged interior light(s) beyond the vanilla PoweredLight lists.");

            ResetBlackoutFixtureBuild();
            return BlackoutPoweredFixtures.Count > 0
                ? BlackoutFixtureBuildResult.Ready
                : BlackoutFixtureBuildResult.Failed;
        }

        private static void ExamineBlackoutFixtureSweepLight(Light light)
        {
            // Interiors like CIDOM light most of their tiles with untagged Lights the
            // vanilla PoweredLight lists never see — 51 of them stayed lit through a
            // full blackout on Deadlock. Sweep every other enabled light inside the
            // dungeon into its own fixture. Swept fixtures carry no Animator on
            // purpose: their parent animators are not lighting rigs, and a stray
            // SetBool("on") could drive anything.
            if (light == null || _blackoutFixtureSweepSeenLights.Contains(light))
                return;
            if (!light.enabled || !light.gameObject.activeInHierarchy || light.intensity <= 0.0001f)
                return;
            if (light.CompareTag("IndirectLightSource"))
                return;
            if (!IsPositionInsideBlackoutTileBounds(light.transform.position, _blackoutFixtureSweepTileBounds))
                return;
            if (IsBlackoutSweepExemptLight(light))
                return;

            _blackoutFixtureSweepSeenLights.Add(light);
            var fixture = new BlackoutPoweredFixture
            {
                Root = light.gameObject,
                Animator = null,
                Position = light.transform.position
            };
            fixture.Lights.Add(light);
            BlackoutPoweredFixtures.Add(fixture);
            _blackoutFixtureSweepAdded++;
        }

        private static bool BeginBlackoutPoweredFixtureBuild(RoundManager round)
        {
            BlackoutPoweredFixtures.Clear();

            var seenRoots = new HashSet<GameObject>();
            var seenLights = new HashSet<Light>();
            if (round.allPoweredLightsAnimators != null)
            {
                foreach (Animator animator in round.allPoweredLightsAnimators)
                {
                    if (animator == null || animator.gameObject == null || !seenRoots.Add(animator.gameObject))
                        continue;

                    var fixture = new BlackoutPoweredFixture
                    {
                        Root = animator.gameObject,
                        Animator = animator,
                        Position = animator.transform.position
                    };

                    Light[] lights = animator.gameObject.GetComponentsInChildren<Light>(true);
                    foreach (Light light in lights)
                    {
                        if (light == null || light.CompareTag("IndirectLightSource") || !seenLights.Add(light))
                            continue;
                        fixture.Lights.Add(light);
                    }

                    BlackoutPoweredFixtures.Add(fixture);
                }
            }

            if (round.allPoweredLights != null)
            {
                foreach (Light light in round.allPoweredLights)
                {
                    if (light == null || seenLights.Contains(light))
                        continue;

                    seenLights.Add(light);
                    var fixture = new BlackoutPoweredFixture
                    {
                        Root = light.gameObject,
                        Animator = light.GetComponentInParent<Animator>(),
                        Position = light.transform.position
                    };
                    fixture.Lights.Add(light);
                    BlackoutPoweredFixtures.Add(fixture);
                }
            }

            // One Light scan and one tile-bounds snapshot for the whole build; the sweep
            // itself is metered out by PumpBlackoutPoweredFixtureBuild.
            _blackoutFixtureSweepSeenLights = seenLights;
            _blackoutFixtureSweepTileBounds = SnapshotBlackoutDungeonTileBounds();
            _blackoutFixtureSweepLights = UnityEngine.Object.FindObjectsOfType<Light>() ?? Array.Empty<Light>();
            _blackoutFixtureSweepCursor = 0;
            _blackoutFixtureSweepAdded = 0;
            return true;
        }

        private static bool IsBlackoutSweepExemptLight(Light light)
        {
            // Breaker indicator lights are the beacon players search for in the dark,
            // and the apparatus glow is the facility's power source, not a consumer.
            if (light.GetComponentInParent<BreakerBox>() != null)
                return true;
            if (light.GetComponentInParent<LungProp>() != null)
                return true;
            if (light.GetComponentInParent<PlayerControllerB>() != null)
                return true;

            string path = GetTransformPath(light.transform);
            return ContainsIgnoreCase(path, "LethalCCTV")
                || ContainsIgnoreCase(path, "CCTV")
                || ContainsIgnoreCase(path, "NightVisionFillLight")
                || ContainsIgnoreCase(path, "helmet")
                || ContainsIgnoreCase(path, "nightvision")
                || ContainsIgnoreCase(path, "night vision")
                || ContainsIgnoreCase(path, "flashlight")
                || ContainsIgnoreCase(path, "glow");
        }

        private static void RegisterBlackoutBreakerZone(BreakerBox breaker, int index, bool spawnedByBlackout)
        {
            if (breaker == null)
                return;

            breaker.roundManager = RoundManager.Instance;
            BlackoutBreakerZones.Add(new BlackoutBreakerZone
            {
                Index = index,
                Breaker = breaker,
                Position = breaker.transform.position,
                Restored = breaker.isPowerOn && breaker.leversSwitchedOff <= 0,
                SpawnedByBlackout = spawnedByBlackout
            });
            BlackoutBreakerScanNode.Ensure(breaker.transform);
        }

        private static void AssignBlackoutFixturesToZones()
        {
            foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
                zone.Fixtures.Clear();

            // Zones follow the dungeon's tile graph, not straight-line distance: straight-line
            // would put a corridor one wall away from breaker A into breaker B's zone when B is
            // nearer through the wall, so a restore would light rooms the crew could not see from
            // the breaker they just pulled. Each fixture belongs to the breaker that is fewest
            // tile hops away; straight-line only breaks ties, and is the whole rule when no
            // dungeon graph is available.
            BlackoutTileGraph graph = BlackoutTileGraph.TryBuild(BlackoutBreakerZones);
            foreach (BlackoutPoweredFixture fixture in BlackoutPoweredFixtures)
            {
                BlackoutBreakerZone nearest = null;
                int bestHops = int.MaxValue;
                float bestDistance = float.MaxValue;
                foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
                {
                    int hops = graph != null ? graph.HopsFromZone(zone.Index, fixture.Position) : 0;
                    float distance = (fixture.Position - zone.Position).sqrMagnitude;
                    if (hops < bestHops || (hops == bestHops && distance < bestDistance))
                    {
                        bestHops = hops;
                        bestDistance = distance;
                        nearest = zone;
                    }
                }

                if (nearest == null)
                    continue;

                fixture.ZoneIndex = nearest.Index;
                nearest.Fixtures.Add(fixture);
            }

            if (BlackoutBreakerZones.Count > 1)
            {
                // Fixture count >= zone count is guaranteed at init (zones merge down
                // otherwise), so a donor with >= 2 fixtures always exists while any
                // zone is empty. Take the fixture nearest to the starved zone across
                // every donor, not just the largest one, so the donated fixture is
                // the best spatial fit available.
                foreach (BlackoutBreakerZone empty in BlackoutBreakerZones.Where(zone => zone.Fixtures.Count == 0).ToList())
                {
                    BlackoutBreakerZone donor = null;
                    BlackoutPoweredFixture fixture = null;
                    float bestDistance = float.MaxValue;
                    foreach (BlackoutBreakerZone candidateZone in BlackoutBreakerZones)
                    {
                        if (candidateZone.Fixtures.Count < 2)
                            continue;
                        foreach (BlackoutPoweredFixture candidate in candidateZone.Fixtures)
                        {
                            float distance = (candidate.Position - empty.Position).sqrMagnitude;
                            if (distance < bestDistance)
                            {
                                bestDistance = distance;
                                donor = candidateZone;
                                fixture = candidate;
                            }
                        }
                    }

                    if (donor == null || fixture == null)
                        break;

                    donor.Fixtures.Remove(fixture);
                    fixture.ZoneIndex = empty.Index;
                    empty.Fixtures.Add(fixture);
                }
            }

            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout zone fixture assignment ({(graph != null ? graph.Method + ", " + graph.TileCount + " tiles" : "straight-line")}): {string.Join(", ", BlackoutBreakerZones.Select(zone => $"zone {zone.Index + 1}={zone.Fixtures.Count}"))} (total {BlackoutPoweredFixtures.Count}).");
        }

        private static void ApplyBlackoutZonePowerState(bool allowImmediateDistressAttach = true)
        {
            if (BlackoutBreakerZones.Count == 0)
                return;

            // A3-F3: once the apparatus has been pulled (powerOffPermanently), never relight
            // facility fixtures or play ambient surges while still keeping distress effects synced.
            bool permanentPowerOff = RoundManager.Instance != null && RoundManager.Instance.powerOffPermanently;

            float now = Time.time;
            bool pulseActive = !permanentPowerOff && _blackoutAmbientPulseZoneIndex >= 0 && now < _blackoutAmbientPulseEndTime;
            if (_blackoutAmbientPulseZoneIndex >= 0 && !pulseActive)
                _blackoutAmbientPulseZoneIndex = -1;
            // A surge is a stutter, not a steady second of light. The zone is
            // sampled against a fixed on/off pattern over the pulse so it reads as a grid
            // trying and failing to hold, which is what makes it noticeable from a corridor.
            bool pulseLit = pulseActive && IsBlackoutSurgeLit(now - _blackoutAmbientPulseStartTime);

            foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
            {
                bool on = !permanentPowerOff
                    && (_blackoutCompleted
                        || zone.Restored
                        || (pulseLit && zone.Index == _blackoutAmbientPulseZoneIndex));
                foreach (BlackoutPoweredFixture fixture in zone.Fixtures)
                    SetBlackoutFixturePowered(fixture, on);
                bool distressed = !_blackoutCompleted && !zone.Restored;
                if (BlackoutDistressAttachRule.ShouldUpdateInPowerPass(
                        hasAttachedEffect: zone.DistressEffect != null,
                        allowImmediateDistressAttach: allowImmediateDistressAttach,
                        initMeter: BlackoutInitMeter,
                        frame: Time.frameCount))
                {
                    UpdateBlackoutBreakerDistressEffect(zone, distressed);
                }
            }
        }

        private static void PumpPendingBlackoutDistressEffects()
        {
            int nextZoneIndex = BlackoutDistressAttachRule.SelectNextPendingZoneIndex(
                completed: _blackoutCompleted,
                unsupportedThisRound: _blackoutUnsupportedThisRound,
                zoneCount: BlackoutBreakerZones.Count,
                initMeter: BlackoutInitMeter,
                frame: Time.frameCount,
                isZonePendingAttach: i =>
                {
                    BlackoutBreakerZone zone = BlackoutBreakerZones[i];
                    return zone != null && !zone.Restored && zone.Breaker != null && zone.DistressEffect == null;
                });
            if (nextZoneIndex >= 0)
            {
                // Attach at most one breaker's 10-ray wall probe + particle/audio rig per frame.
                UpdateBlackoutBreakerDistressEffect(BlackoutBreakerZones[nextZoneIndex], distressed: true);
            }
        }

        // Runs from ApplyBlackoutZonePowerState (~1s cadence on every machine), so
        // effects self-attach after client zone rebuilds and self-clear on restore.
        private static void UpdateBlackoutBreakerDistressEffect(BlackoutBreakerZone zone, bool distressed)
        {
            if (zone?.Breaker == null)
                return;

            if (zone.DistressEffect == null)
            {
                if (!distressed)
                    return;
                ResolveBlackoutBreakerDistressAnchor(zone.Breaker, out Vector3 anchor, out Vector3 faceForward);
                zone.DistressEffect = BlackoutBreakerDistressEffect.Attach(zone.Breaker, anchor, faceForward);
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts] Blackout breaker zone {zone.Index + 1} distress anchored at {anchor:F2} facing {faceForward:F2} (pivot {zone.Breaker.transform.position:F2}).");
            }

            zone.DistressEffect?.SetDistressed(distressed);
        }

        /// <summary>
        /// Where the distress smoke and sparks leave the box: the renderer bounds
        /// give the real panel regardless of where the Z-up prefab keeps its pivot, the
        /// mounted-wall probe gives the direction the panel faces, and the emitter sits a
        /// few centimetres off the face in the upper third where the lever bank is.
        /// </summary>
        private static void ResolveBlackoutBreakerDistressAnchor(BreakerBox breaker, out Vector3 anchor, out Vector3 faceForward)
        {
            faceForward = ResolveBlackoutBreakerFaceForward(breaker);
            Vector3 pivot = breaker.transform.position;
            // The mount pose puts the pivot 13 cm off the wall at lever height, so the
            // panel face is about a box depth ahead of it and the lever bank a little above.
            Vector3 fallback = pivot + faceForward * BlackoutBreakerDistressFallbackForward + Vector3.up * BlackoutBreakerDistressFallbackUp;

            // The whole-hierarchy bounds would put the emitter 0.8 m out in the room. The prefab
            // carries renderers that are not the box (disabled trigger meshes, the door's swing
            // envelope), so only enabled, box-sized mesh renderers count, and the result is
            // clamped to the box footprint around the pivot.
            if (!TryGetBlackoutBreakerBodyBounds(breaker.gameObject, out Bounds bounds, out string used))
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts] Blackout breaker distress anchor: no box-sized renderer under '{breaker.name}'; using pivot fallback.");
                anchor = fallback;
                return;
            }

            Vector3 extents = bounds.extents;
            float depth = Mathf.Abs(extents.x * faceForward.x) + Mathf.Abs(extents.z * faceForward.z);
            Vector3 candidate = bounds.center
                + faceForward * (depth + 0.03f)
                + Vector3.up * (extents.y * 0.45f);

            Vector3 delta = candidate - pivot;
            float forwardOffset = Mathf.Clamp(Vector3.Dot(delta, faceForward), 0.05f, BlackoutBreakerDistressMaxForward);
            Vector3 lateralAxis = Vector3.Cross(Vector3.up, faceForward).normalized;
            float lateralOffset = Mathf.Clamp(Vector3.Dot(delta, lateralAxis), -BlackoutBreakerDistressMaxLateral, BlackoutBreakerDistressMaxLateral);
            float upOffset = Mathf.Clamp(delta.y, -BlackoutBreakerDistressMaxVertical, BlackoutBreakerDistressMaxVertical);
            anchor = pivot + faceForward * forwardOffset + lateralAxis * lateralOffset + Vector3.up * upOffset;
            ContractsBootstrap.Log?.LogDebug($"[MoonContracts] Blackout breaker distress anchor from renderers [{used}] bounds center {bounds.center:F2} size {bounds.size:F2}; candidate {candidate:F2} clamped to {anchor:F2}.");
        }

        private const float BlackoutBreakerDistressFallbackForward = 0.2f;
        private const float BlackoutBreakerDistressFallbackUp = 0.25f;
        private const float BlackoutBreakerDistressMaxForward = 0.4f;
        private const float BlackoutBreakerDistressMaxLateral = 0.3f;
        private const float BlackoutBreakerDistressMaxVertical = 0.5f;
        private const float BlackoutBreakerBodyRendererMaxSize = 1.6f;

        /// <summary>Bounds of the breaker's visible body only: enabled mesh renderers on
        /// active objects whose own bounds are no larger than a breaker box.</summary>
        private static bool TryGetBlackoutBreakerBodyBounds(GameObject root, out Bounds bounds, out string used)
        {
            bounds = default;
            used = string.Empty;
            if (root == null)
                return false;

            bool hasBounds = false;
            var names = new List<string>(4);
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                    continue;
                if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer))
                    continue;

                Bounds own = renderer.bounds;
                Vector3 size = own.size;
                if (size.x > BlackoutBreakerBodyRendererMaxSize || size.y > BlackoutBreakerBodyRendererMaxSize || size.z > BlackoutBreakerBodyRendererMaxSize)
                    continue;

                if (!hasBounds)
                {
                    bounds = own;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(own);
                }

                if (names.Count < 6)
                    names.Add($"{renderer.name}:{size.x:0.00}x{size.y:0.00}x{size.z:0.00}");
            }

            used = string.Join(", ", names);
            return hasBounds;
        }

        private static Vector3 ResolveBlackoutBreakerFaceForward(BreakerBox breaker)
        {
            if (FindBlackoutMountedWallNormal(breaker, out Vector3 wallNormal, out _))
                return wallNormal;

            // No wall found: fall back to the prefab's own out-of-wall axis. The vanilla
            // mesh is authored Z-up, so its outward face is -up in local space; the
            // horizontal forward only wins when the box was re-authored upright.
            Quaternion rotation = breaker.transform.rotation;
            Vector3 horizontalOut = -(rotation * Vector3.up);
            horizontalOut.y = 0f;
            Vector3 horizontalForward = rotation * Vector3.forward;
            horizontalForward.y = 0f;
            Vector3 pick = horizontalForward.sqrMagnitude >= horizontalOut.sqrMagnitude ? horizontalForward : horizontalOut;
            return pick.sqrMagnitude > 1e-4f ? pick.normalized : Vector3.forward;
        }

        private static void SetBlackoutFixturePowered(BlackoutPoweredFixture fixture, bool on)
        {
            if (fixture == null)
                return;

            // The zone re-apply runs at 1 Hz (0.1 s while a zone is being enforced) and writes
            // only fixtures whose state differs. The applied state is read back off the fixture
            // itself rather than cached beside it, because reasserting over an outside change —
            // a vanilla breaker flip, ship power, another mod — is exactly what this loop exists
            // for, and a desired-state cache would make it stop doing that.
            Animator animator = fixture.Animator;
            if (animator != null && animator.GetBool(BlackoutFixturePoweredParameter) != on)
                animator.SetBool(BlackoutFixturePoweredParameter, on);

            List<Light> lights = fixture.Lights;
            for (int i = 0; i < lights.Count; i++)
            {
                Light light = lights[i];
                if (light != null && light.enabled != on)
                    light.enabled = on;
            }
        }

        private static void TriggerBlackoutZoneFlicker(BlackoutBreakerZone zone)
        {
            if (zone == null)
                return;

            foreach (BlackoutPoweredFixture fixture in zone.Fixtures)
            {
                if (fixture?.Animator != null)
                    fixture.Animator.SetTrigger("Flicker");
            }
        }

        private static Bounds[] SnapshotBlackoutDungeonTileBounds()
        {
            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            if (dungeon?.AllTiles == null)
                return new Bounds[0];

            var bounds = new List<Bounds>();
            foreach (Tile tile in dungeon.AllTiles)
            {
                if (tile != null)
                    bounds.Add(tile.Bounds);
            }

            return bounds.ToArray();
        }

        private static bool IsPositionInsideBlackoutTileBounds(Vector3 position, Bounds[] tileBounds)
        {
            if (tileBounds == null)
                return false;

            for (int i = 0; i < tileBounds.Length; i++)
            {
                Bounds bounds = tileBounds[i];
                if (position.x >= bounds.min.x - 0.4f && position.x <= bounds.max.x + 0.4f
                    && position.z >= bounds.min.z - 0.4f && position.z <= bounds.max.z + 0.4f
                    && position.y >= bounds.min.y - 0.4f && position.y <= bounds.max.y + 0.4f)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsIgnoreCase(string value, string fragment)
        {
            return !string.IsNullOrEmpty(value)
                && !string.IsNullOrEmpty(fragment)
                && value.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetTransformPath(Transform transform)
        {
            if (transform == null)
                return string.Empty;

            var parts = new List<string>();
            Transform current = transform;
            while (current != null && parts.Count < 12)
            {
                parts.Add(current.name);
                current = current.parent;
            }

            parts.Reverse();
            string path = string.Join("/", parts);
            return current != null ? ".../" + path : path;
        }
    }
}
