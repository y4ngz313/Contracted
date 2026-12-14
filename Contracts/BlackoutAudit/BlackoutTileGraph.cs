using System.Collections.Generic;
using DunGen;
using UnityEngine;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.BlackoutAudit
{
    /// <summary>
    /// Hop distances over the generated dungeon's tile graph, one BFS per
    /// breaker zone, so fixtures can be grouped by the wing they are actually in rather
    /// than by straight-line distance through walls.
    ///
    /// Built once at zone init (or a client rebuild) and thrown away. The graph itself is a
    /// <see cref="FacilityTileGraph"/>; this class adds the per-zone hop tables and a
    /// per-position tile cache, so each fixture position costs one bounds scan.
    /// </summary>
    internal sealed class BlackoutTileGraph
    {
        private readonly FacilityTileGraph _graph;
        private readonly Dictionary<int, int[]> _hopsByZone = new Dictionary<int, int[]>();
        private readonly Dictionary<Vector3, int> _tileForPosition = new Dictionary<Vector3, int>();

        internal int TileCount => _graph.TileCount;
        internal string Method => "tile-graph";

        private BlackoutTileGraph(FacilityTileGraph graph)
        {
            _graph = graph;
        }

        /// <summary>Null when no dungeon has been generated, which makes the caller fall back
        /// to straight-line assignment.</summary>
        internal static BlackoutTileGraph TryBuild(List<BlackoutBreakerZone> zones)
        {
            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            if (dungeon?.AllTiles == null || dungeon.AllTiles.Count == 0 || zones == null || zones.Count == 0)
                return null;

            FacilityTileGraph shared = FacilityTileGraph.TryBuild(dungeon.AllTiles);
            if (shared == null)
                return null;

            var graph = new BlackoutTileGraph(shared);
            foreach (BlackoutBreakerZone zone in zones)
            {
                int start = graph.FindTile(zone.Position);
                graph._hopsByZone[zone.Index] = shared.HopsFrom(start);
            }

            return graph;
        }

        /// <summary>Tile hops from the zone's breaker to the tile holding <paramref name="position"/>.
        /// Unreachable or unknown tiles report a large finite value so straight-line distance
        /// still orders them.</summary>
        internal int HopsFromZone(int zoneIndex, Vector3 position)
        {
            if (!_hopsByZone.TryGetValue(zoneIndex, out int[] hops))
                return 100000;

            int tile = FindTile(position);
            if (tile < 0 || tile >= hops.Length)
                return 100000;

            int value = hops[tile];
            return value < 0 ? 100000 : value;
        }

        private int FindTile(Vector3 position)
        {
            if (_tileForPosition.TryGetValue(position, out int cached))
                return cached;

            int tile = _graph.FindTile(position);
            _tileForPosition[position] = tile;
            return tile;
        }
    }
}
