using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZCompany.Contracts.ContainmentBreach
{
    // Probe only while there is an outstanding spawn. Re-read the live array so a late
    // dungeon build or a destroyed vent cannot poison the rest of the encounter.
    internal sealed class ContainmentApproach
    {
        private const int ProbesPerTick = 3;
        private readonly NavMeshPath _path = new NavMeshPath();
        private readonly Vector3[] _corners = new Vector3[64];
        private int _cursor;
        private int _targetOffset;
        private EnemyVent _lastVent;
        private float _reuseAfter;

        internal ContainmentApproach(int seed) => _cursor = seed;

        internal bool TryFind(EnemyVent[] vents, int duration, NavMeshQueryFilter filter, out EnemyVent vent, out Vector3 destination)
        {
            vent = null;
            destination = default;
            var start = StartOfRound.Instance;
            var players = start?.allPlayerScripts;
            if (vents == null || vents.Length == 0 || players == null) return false;
            int probes = Mathf.Min(vents.Length, ProbesPerTick);
            int targetOffset = _targetOffset;
            for (int i = 0; i < probes; i++)
            {
                _cursor %= vents.Length;
                var candidate = vents[_cursor++];
                // Try the nearest player first. Later sweeps also try other players in
                // case the nearest one is beyond a disconnected staircase or floor.
                if (_cursor == vents.Length) _targetOffset = (_targetOffset + 1) % (players.Length + 1);
                if (candidate == _lastVent && Time.time < _reuseAfter) continue;
                if (candidate == null || candidate.floorNode == null || !candidate.isActiveAndEnabled || candidate.occupied)
                    continue;
                Vector3 point = candidate.floorNode.position;
                PlayerControllerB nearest = null;
                float distance = float.PositiveInfinity;
                bool visible = false;
                foreach (var player in players)
                {
                    if (player == null || !player.isPlayerControlled || player.isPlayerDead || !player.isInsideFactory) continue;
                    float gap = Vector3.Distance(point, player.transform.position);
                    if (gap < distance)
                    {
                        nearest = player;
                        distance = gap;
                    }
                    var camera = player.gameplayCamera;
                    if (camera == null || gap > ContainmentBreachRules.MaximumRoute) continue;
                    Vector3 head = point + Vector3.up;
                    Vector3 view = camera.WorldToViewportPoint(head);
                    if (view.z > 0 && view.x >= 0 && view.x <= 1 && view.y >= 0 && view.y <= 1
                        && !Physics.Linecast(camera.transform.position, head, start.collidersAndRoomMaskAndDefault,
                            QueryTriggerInteraction.Ignore))
                    {
                        visible = true;
                        break;
                    }
                }
                if (nearest == null || !ContainmentBreachRules.SafeVent(candidate.occupied, distance, visible)
                    || distance > ContainmentBreachRules.MaximumRoute) continue;
                var alternate = targetOffset > 0 && targetOffset <= players.Length ? players[targetOffset - 1] : null;
                var approach = alternate != null && alternate.isPlayerControlled && !alternate.isPlayerDead
                    && alternate.isInsideFactory ? alternate : nearest;
                if (!NavMesh.SamplePosition(point, out var origin, 1.5f, filter)
                    || !NavMesh.SamplePosition(approach.transform.position, out var target, 2f, filter)
                    || !NavMesh.CalculatePath(origin.position, target.position, filter, _path)
                    || _path.status != NavMeshPathStatus.PathComplete) continue;
                int count = _path.GetCornersNonAlloc(_corners);
                if (count < 2 || count >= _corners.Length) continue;
                float length = 0f;
                for (int j = 1; j < count; j++)
                    length += Vector3.Distance(_corners[j - 1], _corners[j]);
                if (!ContainmentBreachRules.UsableRoute(true, length, duration)) continue;
                _lastVent = candidate;
                _reuseAfter = Time.time + 2f;
                vent = candidate;
                destination = target.position;
                return true;
            }
            return false;
        }
    }
}
