using Y4NGZCompany.Bootstrap;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy.AI;

public abstract partial class BundyAIBase
{
    private const float FinisherClearanceRefreshSeconds = 0.25f;
    private readonly bool[] _finisherClearanceFits = new bool[BundyFinisherClearancePolicy.VariantCount];
    private readonly Collider[] _finisherClearanceBlockers = new Collider[BundyFinisherClearancePolicy.VariantCount];
    private readonly float[] _finisherClearanceBlockerDistances = new float[BundyFinisherClearancePolicy.VariantCount];
    private readonly string[] _finisherClearanceFailures = new string[BundyFinisherClearancePolicy.VariantCount];
    private readonly Collider[] _finisherClearanceOverlap = new Collider[1];
    private int _finisherClearanceGeneration = int.MinValue;
    private int _finisherClearancePlayerIndex = -1;
    private int _finisherClearanceSkippedGeneration = int.MinValue;
    private float _finisherClearanceCheckedAt = float.NegativeInfinity;
    private Vector3 _finisherClearancePin;

    private bool HasChainsawFinisherClearance(PlayerControllerB victim)
    {
        if (!IsServer || !IsLivingPlayer(victim))
            return false;

        RefreshChainsawFinisherClearance(victim);
        if (BundyFinisherClearancePolicy.SelectVariant(-1, _finisherClearanceFits) >= 0)
            return true;

        if (_finisherClearanceSkippedGeneration != _forcedCriticalGeneration)
        {
            _finisherClearanceSkippedGeneration = _forcedCriticalGeneration;
            WriteFinisherPlaytestLine(
                $"BundyFinisherClearance skipped: victim={PlayerLabel(victim)}, pin={FormatVector(_finisherClearancePin)}, " +
                $"neck={FinisherClearanceBlockerLabel(0)}, saw={FinisherClearanceBlockerLabel(1)}, " +
                $"stab={FinisherClearanceBlockerLabel(2)}.");
        }

        return false;
    }

    // #1746 SP7: ungated on purpose; each fires at most once per finisher, substitution or forced-critical
    // window, so Lawson's log shows placement with DebugLogs off.
    private void WriteFinisherPlaytestLine(string message)
    {
        if (BundyPlugin.Log != null)
            BundyPlugin.Log.LogInfo($"[{VariantName}] [BundyFinisherPlaytest] {message}");
        else
            Debug.Log($"[{VariantName}] [BundyFinisherPlaytest] {message}", this);
    }

    protected int SelectClearChainsawFinisherBodyIndex(int preferred)
    {
        if (!IsServer)
            return preferred;

        // Do not refresh here: BeginFinisher calls selection before _activeFinisherVictim is
        // assigned, so a refresh would test the previous finisher's victim. The forced-critical
        // entry gate already refreshed the mask for the correct victim this tick; reuse it.
        bool fitsCurrent = _finisherClearanceGeneration == _forcedCriticalGeneration
            && Time.time - _finisherClearanceCheckedAt < FinisherClearanceRefreshSeconds;
        int selected = BundyFinisherClearancePolicy.ResolveBeginVariant(
            preferred, _finisherClearanceFits, fitsCurrent);
        if (selected != preferred)
        {
            WriteFinisherPlaytestLine(
                $"BundyFinisherClearance substituted: preferred={preferred} blocked by " +
                $"{FinisherClearanceBlockerLabel(preferred)} -> {selected}.");
        }
        return selected;
    }

    private void RefreshChainsawFinisherClearance(PlayerControllerB victim)
    {
        if (!IsServer || !IsLivingPlayer(victim))
            return;

        int playerIndex = GetPlayerIndex(victim);
        if (_finisherClearanceGeneration == _forcedCriticalGeneration &&
            _finisherClearancePlayerIndex == playerIndex &&
            Time.time - _finisherClearanceCheckedAt < FinisherClearanceRefreshSeconds)
            return;

        _finisherClearanceGeneration = _forcedCriticalGeneration;
        _finisherClearancePlayerIndex = playerIndex;
        _finisherClearanceCheckedAt = Time.time;
        PreviewChainsawFinisherRoot(victim, out Vector3 attackerRoot, out Vector3 attackerForward);
        // All three chainsaw clips share the same authored pin and pair facing.
        Quaternion rotation = GetPairedVictimRotation(victim, attackerRoot, attackerForward);
        Vector3 pin = GetPairedVictimOrigin(victim, rotation, attackerRoot);
        _finisherClearancePin = pin;
        // Vanilla world mask plus Railing (layer 28), as paired-root grounding does (TryResolvePhysicsGroundY);
        // catwalk grates and rail panels are on Railing, so the floor ray and sweep would miss them otherwise.
        int mask = Y4NGZCompany.Contracts.Payload.PayloadCartGroundSampler.SurfaceMask;
        for (int bodyIndex = 0; bodyIndex < BundyFinisherClearancePolicy.VariantCount; bodyIndex++)
        {
            _finisherClearanceBlockers[bodyIndex] = null;
            _finisherClearanceBlockerDistances[bodyIndex] = 0f;
            _finisherClearanceFailures[bodyIndex] = null;
            bool fits = CheckChainsawFinisherEnvelope(bodyIndex, pin, rotation, mask);
            if (fits && !IsChainsawFinisherBodyIndexSelectable(bodyIndex))
            {
                fits = false;
                _finisherClearanceFailures[bodyIndex] = "<unavailable>";
            }
            _finisherClearanceFits[bodyIndex] = fits;
        }
    }

    private bool CheckChainsawFinisherEnvelope(int bodyIndex, Vector3 pin, Quaternion rotation, int mask)
    {
        BundyFinisherClearancePolicy.Envelope envelope = BundyFinisherClearancePolicy.GetEnvelope(bodyIndex);
        const float radius = BundyFinisherClearancePolicy.BodyRadius;
        Vector3 bottom = pin + Vector3.up * 0.45f;
        Vector3 top = pin + Vector3.up * (envelope.Top - radius);
        if (Physics.CheckCapsule(bottom, top, radius, mask, QueryTriggerInteraction.Ignore))
        {
            // CheckCapsule supplies no hit. A reusable single slot identifies an initial overlap
            // at distance zero without allocating an array each time the approach retries.
            if (Physics.OverlapCapsuleNonAlloc(bottom, top, radius, _finisherClearanceOverlap,
                    mask, QueryTriggerInteraction.Ignore) > 0)
            {
                _finisherClearanceBlockers[bodyIndex] = _finisherClearanceOverlap[0];
                _finisherClearanceOverlap[0] = null;
            }
            _finisherClearanceFailures[bodyIndex] = "<overlap>";
            return false;
        }

        Vector3 travel = rotation * new Vector3(envelope.Lateral, 0f, envelope.Forward);
        float distance = travel.magnitude;
        if (Physics.CapsuleCast(bottom, top, radius, travel / distance, out RaycastHit hit,
                distance, mask, QueryTriggerInteraction.Ignore))
        {
            _finisherClearanceBlockers[bodyIndex] = hit.collider;
            _finisherClearanceBlockerDistances[bodyIndex] = hit.distance;
            return false;
        }

        Vector3 floorProbe = pin + travel + Vector3.up;
        if (!Physics.Raycast(floorProbe, Vector3.down, 2.5f, mask, QueryTriggerInteraction.Ignore))
        {
            _finisherClearanceFailures[bodyIndex] = "<no floor>";
            _finisherClearanceBlockerDistances[bodyIndex] = 2.5f;
            return false;
        }

        return true;
    }

    private string FinisherClearanceBlockerLabel(int bodyIndex)
    {
        Collider blocker = _finisherClearanceBlockers[bodyIndex];
        string label = blocker != null ? ColliderLabel(blocker) : _finisherClearanceFailures[bodyIndex];
        return $"{label}@{_finisherClearanceBlockerDistances[bodyIndex]:F2}m";
    }

    private void PreviewChainsawFinisherRoot(
        PlayerControllerB victim, out Vector3 root, out Vector3 forward)
    {
        // BeginFinisher selects before PreparePairedFinisherMovement's extra bounded turn and
        // SnapRootToPairedFinisherVictim. Preview those existing operations without moving either
        // actor; checking the current pre-snap pin would miss up to 0.75 m of placement change.
        root = transform.position;
        Vector3 toVictim = victim.transform.position - root;
        toVictim.y = 0f;
        Quaternion rotation = transform.rotation;
        if (toVictim.sqrMagnitude >= 0.001f)
        {
            rotation = Quaternion.RotateTowards(rotation, Quaternion.LookRotation(toVictim, Vector3.up),
                Mathf.Max(0f, ActionTurnSpeedDegrees) * Time.deltaTime);
        }

        forward = rotation * Vector3.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude < 0.001f)
            forward = toVictim;
        if (forward.sqrMagnitude < 0.001f)
            forward = Vector3.forward;
        forward.Normalize();

        Vector3 desired = ResolveGroundedPairedRoot(
            victim.transform.position - forward * GetPairedFinisherRootBackoff(), victim);
        Vector3 delta = desired - root;
        if (IsFinite(delta))
        {
            float maxDistance = Mathf.Max(0.1f, GetPairedFinisherMaxRootSnapDistance());
            root = delta.sqrMagnitude > maxDistance * maxDistance
                ? root + Vector3.ClampMagnitude(delta, maxDistance)
                : desired;
        }
    }
}
