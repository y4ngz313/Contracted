using System;
using System.Collections.Generic;
using DunGen;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compatibility;
using Y4NGZCompany.Facility.Interior.Placement;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1702. Registers Wesley's trial props (Wesley's Moons) and objective props (Wesley's
    /// Interiors) as obstacle claims in <see cref="FixtureReservationRegistry"/>, so every contract
    /// placer (pest rig, payload cart, defuse, waste, container, breaker fallback) keeps its
    /// footprint off them. An obstacle claim counts for overlap only, never for the 25 m fixture
    /// separation, so a prop does not push fixtures out of its room.
    ///
    /// Host only. Trial props reserve from the marker's spawn hook and release on despawn; objective
    /// props reserve from the side-objective host poll once the entry's props exist. The claims are
    /// made during the landing sequence, before the landed-gated contract placers run. Each handle
    /// is released in <see cref="ResetRunState"/>: the registry itself only resets with LethalCCTV's
    /// round reset, which does not run when that mod is absent.
    ///
    /// A prop reaches a final outcome once: reserved, conflicting with an existing claim, too wide,
    /// or outside the facility. A transient one (inactive, no usable bounds yet, no dungeon yet to
    /// tell inside from outside) waits in a pending list that <see cref="RetryPending"/> walks on
    /// the host poll tick, up to <see cref="MaxRetries"/> times. Any failure here logs one warning
    /// and never reaches the side-objective poll.
    /// </summary>
    internal static class WesleyPropReservations
    {
        private const string TrialKind = "trial";
        private const string ObjectiveKind = "objective";
        private const float MinSideMeters = 0.05f;
        // A prop wider than this is a scene root parented over the prop, not the prop; claiming it
        // would block whole rooms.
        private const float MaxHorizontalSideMeters = 20f;
        // The slack the Blackout and locate tile tests use around DunGen tile bounds.
        private const float TileSlackMeters = 0.4f;
        // The host poll ticks every 0.25 s, so this is about ten seconds.
        private const int MaxRetries = 40;

        private struct PendingProp
        {
            internal GameObject Prop;
            internal string Kind;
            internal int Id;
            internal int Retries;
        }

        private static readonly Dictionary<int, FixtureReservationHandle> Claims =
            new Dictionary<int, FixtureReservationHandle>(32);
        // Props that reached a final outcome.
        private static readonly HashSet<int> Seen = new HashSet<int>();
        private static readonly List<PendingProp> Pending = new List<PendingProp>(8);
        private static readonly HashSet<int> PendingIds = new HashSet<int>();
        private static readonly List<Component> PropScratch = new List<Component>(16);
        private static readonly List<Renderer> RendererScratch = new List<Renderer>(16);
        private static readonly List<Collider> ColliderScratch = new List<Collider>(16);
        private static bool _faultLogged;

        internal static void OnTrialObjectSpawned(Component marker)
        {
            if (marker == null || !SideObjectiveNetwork.IsServer)
                return;

            try
            {
                Consider(marker.gameObject, TrialKind);
            }
            catch (Exception e)
            {
                ReportFault(e);
            }
        }

        internal static void OnTrialObjectDespawned(Component marker)
        {
            if (marker == null || (Claims.Count == 0 && Seen.Count == 0 && Pending.Count == 0))
                return;

            try
            {
                int id = marker.gameObject.GetInstanceID();
                if (Claims.TryGetValue(id, out FixtureReservationHandle handle))
                {
                    FixtureReservationRegistry.Release(handle);
                    Claims.Remove(id);
                }

                Seen.Remove(id);
                if (PendingIds.Remove(id))
                {
                    for (int i = Pending.Count - 1; i >= 0; i--)
                    {
                        if (Pending[i].Id == id)
                            Pending.RemoveAt(i);
                    }
                }
            }
            catch (Exception e)
            {
                ReportFault(e);
            }
        }

        /// <summary>Host poll hook: claims every prop of the chosen entry that is not claimed yet.
        /// A list-walk and a set lookup per prop when nothing is new.</summary>
        internal static void OnObjectivePropsPolled(NetworkBehaviour controller, string entryName)
        {
            if (controller == null || string.IsNullOrEmpty(entryName) || !SideObjectiveNetwork.IsServer)
                return;

            try
            {
                PropScratch.Clear();
                WesleysInteriorToolsCompat.CollectObjectiveProps(controller, entryName, PropScratch);
                for (int i = 0; i < PropScratch.Count; i++)
                {
                    Component prop = PropScratch[i];
                    if (prop != null)
                        Consider(prop.gameObject, ObjectiveKind);
                }
            }
            catch (Exception e)
            {
                ReportFault(e);
            }
            finally
            {
                PropScratch.Clear();
            }
        }

        /// <summary>Host poll tick: retries each prop that was skipped for a transient reason. Free
        /// when nothing is pending.</summary>
        internal static void RetryPending()
        {
            if (Pending.Count == 0 || !SideObjectiveNetwork.IsServer)
                return;

            try
            {
                for (int i = Pending.Count - 1; i >= 0; i--)
                {
                    PendingProp item = Pending[i];
                    if (item.Prop == null)
                    {
                        Remove(i, item.Id);
                        continue;
                    }

                    Outcome outcome = Evaluate(item.Prop, item.Kind, out string result, out Bounds bounds);
                    if (outcome == Outcome.Final)
                    {
                        Seen.Add(item.Id);
                        Remove(i, item.Id);
                        Log(item.Prop, item.Kind, bounds, result);
                        continue;
                    }

                    item.Retries++;
                    if (item.Retries >= MaxRetries)
                    {
                        Seen.Add(item.Id);
                        Remove(i, item.Id);
                        Log(item.Prop, item.Kind, bounds, result + " (gave up after " + MaxRetries + " retries)");
                        continue;
                    }

                    Pending[i] = item;
                }
            }
            catch (Exception e)
            {
                ReportFault(e);
            }
        }

        internal static void ResetRunState()
        {
            try
            {
                foreach (FixtureReservationHandle handle in Claims.Values)
                    FixtureReservationRegistry.Release(handle);
            }
            catch (Exception e)
            {
                ReportFault(e);
            }

            Claims.Clear();
            Seen.Clear();
            Pending.Clear();
            PendingIds.Clear();
            PropScratch.Clear();
            RendererScratch.Clear();
            ColliderScratch.Clear();
        }

        private enum Outcome
        {
            Final,
            Transient,
        }

        private static void Remove(int index, int id)
        {
            Pending.RemoveAt(index);
            PendingIds.Remove(id);
        }

        private static void Consider(GameObject prop, string kind)
        {
            int id = prop.GetInstanceID();
            if (Seen.Contains(id) || PendingIds.Contains(id))
                return;

            Outcome outcome = Evaluate(prop, kind, out string result, out Bounds bounds);
            if (outcome == Outcome.Final)
            {
                Seen.Add(id);
            }
            else
            {
                Pending.Add(new PendingProp { Prop = prop, Kind = kind, Id = id });
                PendingIds.Add(id);
            }

            // A transient skip is logged here once; its retries stay quiet until they end.
            Log(prop, kind, bounds, result);
        }

        /// <summary>One attempt. Final: reserved, conflict, too wide, outside the facility.
        /// Transient: inactive, no usable bounds, no dungeon yet.</summary>
        private static Outcome Evaluate(GameObject prop, string kind, out string result, out Bounds bounds)
        {
            bounds = default;
            if (!prop.activeInHierarchy)
            {
                result = "skipped:inactive";
                return Outcome.Transient;
            }

            if (!TryMeasure(prop.transform, out bounds))
            {
                result = "skipped:no-bounds";
                return Outcome.Transient;
            }

            if (bounds.size.x < MinSideMeters && bounds.size.y < MinSideMeters && bounds.size.z < MinSideMeters)
            {
                result = "skipped:too-small";
                return Outcome.Transient;
            }

            if (bounds.size.x > MaxHorizontalSideMeters || bounds.size.z > MaxHorizontalSideMeters)
            {
                result = "skipped:too-wide";
                return Outcome.Final;
            }

            if (!TryResolveInsideFacility(bounds.center, out bool inside))
            {
                result = "skipped:no-dungeon";
                return Outcome.Transient;
            }

            if (!inside)
            {
                result = "skipped:outside-facility";
                return Outcome.Final;
            }

            string label = (kind == TrialKind ? "wesley-trial:" : "wesley-objective:")
                + CleanName(prop.name) + "#" + prop.GetInstanceID();
            string source = kind == TrialKind ? "wesley-trial" : "wesley-objective";
            var footprint = new FixtureFootprint(
                Vector3.forward,
                Vector3.back,
                Vector3.up,
                bounds.size,
                0f,
                0f,
                0.5f,
                1.0f);
            // The footprint position is its bottom centre.
            var bottomCentre = new Vector3(bounds.center.x, bounds.min.y, bounds.center.z);
            if (FixtureReservationRegistry.TryReserveObstacle(
                    label,
                    source,
                    footprint,
                    bottomCentre,
                    Quaternion.identity,
                    out FixtureReservationHandle handle,
                    out FixtureReservationConflict conflict))
            {
                Claims[prop.GetInstanceID()] = handle;
                result = "reserved";
            }
            else
            {
                result = "conflict:" + conflict.ToDiagnosticString();
            }

            return Outcome.Final;
        }

        private static void Log(GameObject prop, string kind, Bounds bounds, string result)
        {
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Side] WESLEY_PROP_RESERVE kind={kind} name='{CleanName(prop.name)}' "
                + $"center=({bounds.center.x:0.00},{bounds.center.y:0.00},{bounds.center.z:0.00}) "
                + $"size=({bounds.size.x:0.00},{bounds.size.y:0.00},{bounds.size.z:0.00}) result={result}");
        }

        /// <summary>The union of the prop's enabled mesh renderer bounds and enabled solid collider
        /// bounds. Renderers and colliders under a scan node are left out, as the scan pin does.</summary>
        private static bool TryMeasure(Transform root, out Bounds bounds)
        {
            bool found = false;
            bounds = default;

            RendererScratch.Clear();
            root.GetComponentsInChildren(false, RendererScratch);
            for (int i = 0; i < RendererScratch.Count; i++)
            {
                Renderer renderer = RendererScratch[i];
                if (renderer == null || !renderer.enabled
                    || !(renderer is MeshRenderer || renderer is SkinnedMeshRenderer)
                    || renderer.GetComponentInParent<ScanNodeProperties>() != null)
                    continue;
                Encapsulate(ref bounds, ref found, renderer.bounds);
            }

            ColliderScratch.Clear();
            root.GetComponentsInChildren(false, ColliderScratch);
            for (int i = 0; i < ColliderScratch.Count; i++)
            {
                Collider collider = ColliderScratch[i];
                if (collider == null || !collider.enabled || collider.isTrigger
                    || collider.GetComponentInParent<ScanNodeProperties>() != null)
                    continue;
                Encapsulate(ref bounds, ref found, collider.bounds);
            }

            RendererScratch.Clear();
            ColliderScratch.Clear();
            return found;
        }

        private static void Encapsulate(ref Bounds bounds, ref bool found, Bounds next)
        {
            if (found)
            {
                bounds.Encapsulate(next);
                return;
            }

            bounds = next;
            found = true;
        }

        /// <summary>Inside the generated dungeon's tile bounds, XYZ. The registry's nearest-claim
        /// reading is XZ only, and the facility sits far below the moon surface, so the height test
        /// is what keeps an outdoor prop over the facility out. Same test as the locate hint's.
        /// False when there is no dungeon with tiles yet, so inside cannot be decided.</summary>
        private static bool TryResolveInsideFacility(Vector3 position, out bool inside)
        {
            inside = false;
            RoundManager round = RoundManager.Instance;
            RuntimeDungeon generator = round != null ? round.dungeonGenerator : null;
            Dungeon dungeon = generator != null && generator.Generator != null ? generator.Generator.CurrentDungeon : null;
            var tiles = dungeon != null ? dungeon.AllTiles : null;
            if (tiles == null || tiles.Count == 0)
                return false;

            for (int i = 0; i < tiles.Count; i++)
            {
                Tile tile = tiles[i];
                if (tile == null)
                    continue;
                Bounds b = tile.Bounds;
                if (position.x >= b.min.x - TileSlackMeters && position.x <= b.max.x + TileSlackMeters
                    && position.z >= b.min.z - TileSlackMeters && position.z <= b.max.z + TileSlackMeters
                    && position.y >= b.min.y - TileSlackMeters && position.y <= b.max.y + TileSlackMeters)
                {
                    inside = true;
                    return true;
                }
            }

            return true;
        }

        private static string CleanName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "unnamed";
            const string CloneSuffix = "(Clone)";
            return name.EndsWith(CloneSuffix, StringComparison.Ordinal)
                ? name.Substring(0, name.Length - CloneSuffix.Length)
                : name;
        }

        private static void ReportFault(Exception e)
        {
            if (_faultLogged)
                return;
            _faultLogged = true;
            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.Side] Reserving Wesley's props failed; contract objects may sit on them this session: {e}");
        }
    }
}
