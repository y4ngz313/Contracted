namespace Y4NGZCompany.Escalations.Bundy.AI;

internal sealed class BundyRuntimeReferenceGate
{
    internal const float MissRetryIntervalSeconds = 1f;

    private bool _invalidated = true;
    private bool _missing;
    private float _nextMissRetryAt;

    internal int ResolveCount { get; private set; }

    internal void Invalidate()
    {
        _invalidated = true;
    }

    internal bool ShouldResolve(bool allPresent, float now)
    {
        if (allPresent)
        {
            _missing = false;
            return _invalidated;
        }

        bool shouldResolve = _invalidated || !_missing || now >= _nextMissRetryAt;
        _missing = true;
        return shouldResolve;
    }

    internal void MarkResolved(float now)
    {
        _invalidated = false;
        _nextMissRetryAt = now + MissRetryIntervalSeconds;
        ResolveCount++;
    }
}
