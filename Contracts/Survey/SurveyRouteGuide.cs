using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.Survey
{
    // Only the local equipped meter requests routes. Sample one open site
    // per interval, keeping the next turn for each site until its next sample.
    internal sealed class SurveyRouteGuide
    {
        private struct Route
        {
            internal Vector3 Origin;
            internal Vector3 Turn;
            internal float Distance;
            internal bool Walkable;
        }

        private readonly Route[] _routes = new Route[MoonContractState.MaxSurveyDrones];
        private readonly Vector3[] _corners = new Vector3[128];
        private readonly NavMeshPath _path = new NavMeshPath();
        private int _cursor;
        private float _nextProbe;
        private int _selected = -1;

        internal bool Select(Vector3 from, bool equipped, out int index, out Vector3 turn)
        {
            index = -1;
            turn = default;
            var sites = MoonContractState.SurveySites;
            if (sites == null || sites.Count == 0)
                return false;

            if (equipped && Time.time >= _nextProbe)
            {
                _nextProbe = Time.time + 0.2f;
                for (int i = 0; i < sites.Count; i++)
                {
                    int probe = _cursor++ % sites.Count;
                    if (sites[probe].Placed) continue;
                    _routes[probe] = Sample(from, sites[probe].Position);
                    break;
                }
            }

            float best = float.PositiveInfinity;
            for (int i = 0; i < sites.Count; i++)
            {
                var site = sites[i];
                if (site.Placed) continue;
                var route = _routes[i];
                bool walked = equipped && route.Walkable && (from - route.Origin).sqrMagnitude < 36f;
                // During navigation warmup or across a lift, keep a bearing
                // but prefer any confirmed walk. Only the drop gate can go green.
                float distance = walked ? route.Distance
                    : 10000f + Vector3.Distance(from, site.Position) + Mathf.Abs(from.y - site.FloorY) * 2.5f;
                if (i == _selected) distance -= SurveyGuidanceRule.SelectionBias;
                if (distance >= best) continue;
                best = distance;
                index = i;
                turn = walked && (route.Turn - from).sqrMagnitude > 1f ? route.Turn : site.Position;
            }
            _selected = index;
            return index >= 0;
        }

        private Route Sample(Vector3 from, Vector3 to)
        {
            const int mask = MoonContractState.SurveyWalkMask;
            if (!NavMesh.SamplePosition(from, out var start, 1.25f, mask)
                || !NavMesh.CalculatePath(start.position, to, mask, _path)
                || _path.status != NavMeshPathStatus.PathComplete)
                return default;
            int count = _path.GetCornersNonAlloc(_corners);
            if (count < 2 || count >= _corners.Length) return default;
            float length = 0f;
            int turn = 1;
            for (int i = 1; i < count; i++)
            {
                length += Vector3.Distance(_corners[i - 1], _corners[i]);
                if (turn == i && i < count - 1 && (_corners[i] - from).sqrMagnitude < 1f)
                    turn++;
            }
            return new Route { Origin = from, Turn = _corners[turn], Distance = length, Walkable = true };
        }
    }
}
