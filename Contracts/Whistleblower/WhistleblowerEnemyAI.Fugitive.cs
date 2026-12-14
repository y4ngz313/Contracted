using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts.Whistleblower
{
    public sealed partial class WhistleblowerEnemyAI
    {
        private const int AssessingState = 6; // Append: existing network state IDs stay stable.
        private float _assessmentUntil;
        private int _exitProbe;
        private float _exitScore;
        private Vector3 _exitPoint;
        private float _nextFugitiveSafetyAt;
        private int _fugitiveNodeCursor;
        private float _fugitiveProgressAt;
        private Vector3 _fugitiveProgressPosition;
        private bool _fugitiveRetreat;
        private readonly NavMeshPath _fugitivePath = new NavMeshPath();

        private void UpdateAssessmentServer()
        {
            if (agent != null)
                agent.updateRotation = false;
            if (IsLivingInteriorPlayer(_combatTarget))
                FaceTarget(_combatTarget);
            if (Time.time < _assessmentUntil)
                return;
            SwitchToBehaviourState(CorneredState);
            _exitProbe = 0;
            UpdateDefensiveServer();
        }

        private void UpdateDefensiveServer()
        {
            if (Time.time < _movementLockedUntil)
                return;
            if (_escapesCompleted.Value >= MaxEscapes || agent == null || !agent.enabled || !agent.isOnNavMesh)
            {
                EnterCowerServer();
                return;
            }
            if (_exitProbe == 0)
            {
                _combatTarget = FindClosestLivingInteriorPlayer(transform.position, out _);
                _exitScore = float.MinValue;
            }
            if (IsLivingInteriorPlayer(_combatTarget))
                FaceTarget(_combatTarget);

            // Spread the eight radial probes across frames. Only try nearby
            // room nodes if all the short exits are obstructed.
            Vector3 away = _combatTarget != null
                ? transform.position - _combatTarget.transform.position : transform.forward;
            away.y = 0f;
            if (away.sqrMagnitude < 0.01f)
                away = transform.forward;
            away.Normalize();
            int budget = 2;
            while (_exitProbe < 8 && budget-- > 0)
                ConsiderFugitiveExit(transform.position + Quaternion.Euler(0f, _exitProbe++ * 45f, 0f) * away * 6f,
                    ref _exitScore, ref _exitPoint);
            if (_exitProbe < 8)
                return;

            if (_exitScore == float.MinValue)
            {
                if (_exitProbe == 8)
                {
                    _exitProbe++;
                    return;
                }
                GameObject[] nodes = RoundManager.Instance?.insideAINodes;
                for (int i = 0; nodes != null && i < Mathf.Min(nodes.Length, 48) && budget > 0; i++)
                {
                    var node = nodes[_fugitiveNodeCursor++ % nodes.Length];
                    if (node == null)
                        continue;
                    float distance = Vector3.Distance(transform.position, node.transform.position);
                    if (distance < 4f || distance > 12f)
                        continue;
                    budget--;
                    ConsiderFugitiveExit(node.transform.position, ref _exitScore, ref _exitPoint);
                }
                if (_exitScore == float.MinValue)
                {
                    EnterCowerServer();
                    return;
                }
            }

            BeginQuietRetreatServer(_combatTarget);
            _escapeDestination = _exitPoint;
            _fugitiveRetreat = true;
            _fugitiveProgressPosition = transform.position;
            _fugitiveProgressAt = Time.time;
            _nextFugitiveSafetyAt = 0f;
            CommitFugitiveDestination();
        }

        private bool HasClearPunchLine(PlayerControllerB player)
        {
            if (!IsLivingInteriorPlayer(player) || StartOfRound.Instance == null)
                return false;
            return !Physics.Linecast(transform.position + Vector3.up,
                player.transform.position + Vector3.up,
                StartOfRound.Instance.collidersAndRoomMask, QueryTriggerInteraction.Ignore);
        }

        private void ConsiderFugitiveExit(Vector3 candidate, ref float best, ref Vector3 exit)
        {
            if (!NavMesh.SamplePosition(candidate, out NavMeshHit sampled, 0.75f, agent.areaMask)
                || Mathf.Abs(sampled.position.y - transform.position.y) > 1.75f
                || !agent.CalculatePath(sampled.position, _fugitivePath)
                || _fugitivePath.status != NavMeshPathStatus.PathComplete)
                return;
            var corners = _fugitivePath.corners;
            float length = PathLength(corners);
            if (length < 4f || length > 12f || !FugitivePathClearsCrew(corners))
                return;
            float gain = _combatTarget != null
                ? Vector3.Distance(sampled.position, _combatTarget.transform.position)
                    - Vector3.Distance(transform.position, _combatTarget.transform.position)
                : 6f;
            if (gain < 2f)
                return;
            float score = gain * 2f - length * 0.2f;
            if (score <= best)
                return;
            best = score;
            exit = sampled.position;
        }

        private bool FugitivePathClearsCrew(Vector3[] corners)
        {
            if (corners.Length < 2)
                return false;
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null)
                return true;
            foreach (PlayerControllerB player in players)
            {
                if (!IsLivingInteriorPlayer(player))
                    continue;
                Vector3 p = player.transform.position;
                for (int i = 1; i < corners.Length; i++)
                {
                    Vector3 a = corners[i - 1], b = corners[i];
                    if (!WhistleblowerFugitivePolicy.SegmentClearsPlayer(
                        a.x, a.y, a.z, b.x, b.y, b.z, p.x, p.y, p.z))
                        return false;
                }
            }
            return true;
        }

        private void CommitFugitiveDestination()
        {
            SetAgentSpeed(EscapeSpeed, stopped: false, stoppingDistance: 0.75f);
            if (agent != null)
                agent.updateRotation = true;
            SetDestinationToPosition(_escapeDestination, checkForPath: false);
            CommitDestination();
        }

        // Called only for an ordinary flee-first retreat. Flashbang and Blacksite
        // custody escapes retain their existing traversal and outcome semantics.
        private bool UpdateFugitiveRetreatServer()
        {
            if (!_fugitiveRetreat)
                return false;
            if (Vector3.Distance(transform.position, _fugitiveProgressPosition) >= 0.35f)
            {
                _fugitiveProgressPosition = transform.position;
                _fugitiveProgressAt = Time.time;
            }
            if (Time.time < _nextFugitiveSafetyAt)
                return false;
            _nextFugitiveSafetyAt = Time.time + 0.25f;
            bool stuck = Time.time - _fugitiveProgressAt >= WhistleblowerFugitivePolicy.StuckSeconds;
            bool safe = agent != null && agent.enabled && agent.isOnNavMesh
                && agent.CalculatePath(_escapeDestination, _fugitivePath)
                && _fugitivePath.status == NavMeshPathStatus.PathComplete
                && FugitivePathClearsCrew(_fugitivePath.corners);
            return !safe || stuck;
        }
    }
}
