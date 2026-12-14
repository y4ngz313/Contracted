using System;
using UnityEngine;
namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    // #1788 S2: one landing job around the one landing judge and the per-moon placement cache. A moon's cached
    // landing is re-proved by a probe (BlacksiteLandingSearch's own Steps on that one candidate); a refused probe
    // gives way, in the same job, to a full search with the same inputs, and a full search that seals through
    // normal completion replaces the moon's entry at the end of its seal frame. A probe that seals is not
    // rewritten. Everything is an input, so the runtime job and the extracted-moon fixture drive the same
    // code; the always-on cache lines go out through the log callback.
    internal sealed class BlacksiteLandingPlacementJob
    {
        private const string LinePrefix = "[MoonContracts.Blacksite] Landing placement cache: ";
        private readonly BlacksiteEntranceApproach _entrance;
        private readonly Vector3 _ship;
        private readonly Vector3[] _nodes;
        private readonly int _mask, _members;
        private readonly float _footToDeck;
        private readonly BlacksiteLandingCacheKey? _key;
        private readonly BlacksiteLandingPlacementCache _cache;
        private readonly bool _enabled;
        private readonly Action<string> _log;
        // The refused probe, kept so the job's totals count its slices and work.
        private BlacksiteLandingSearch _refused;

        /// <summary>Looks the moon up and starts the probe or the full search. A null
        /// <paramref name="key"/> (no level) or <paramref name="cache"/> runs the full search with the cache
        /// disabled (reasons <c>no-level</c>, <c>no-store</c>); otherwise the store's lookup decides.</summary>
        internal BlacksiteLandingPlacementJob(BlacksiteEntranceApproach entrance, Vector3 ship, Vector3[] nodes, int mask, float footToDeck,
            int members, BlacksiteLandingCacheKey? key, BlacksiteLandingPlacementCache cache, bool enabled, Action<string> log)
        {
            _entrance = entrance; _ship = ship; _nodes = nodes; _mask = mask; _footToDeck = footToDeck; _members = members;
            _key = key; _cache = cache; _enabled = enabled; _log = log;
            BlacksiteLandingCacheEntry entry = null;
            string reason = key == null ? "no-level" : cache == null ? "no-store" : null;
            var lookup = reason != null ? BlacksiteLandingCacheLookup.Disabled : cache.Lookup(enabled, key.Value, out entry, out reason);
            if (lookup == BlacksiteLandingCacheLookup.Candidate)
            {
                CacheOutcome = "probe";
                Current = new BlacksiteLandingSearch(entrance, ship, mask, footToDeck, members, entry);
                if (Current.Complete) Settle();
                return;
            }
            CacheOutcome = lookup == BlacksiteLandingCacheLookup.Miss ? "miss" : "disabled";
            Log(CacheOutcome, reason);
            Current = new BlacksiteLandingSearch(entrance, ship, nodes, mask, footToDeck, members);
        }

        /// <summary>The search the job is running or ended with: the probe, or the full search.</summary>
        internal BlacksiteLandingSearch Current { get; private set; }
        internal bool Complete => Current.Complete;
        internal bool Found => Current.Found;
        internal BlacksiteLandingPlan Plan => Current.Plan;
        /// <summary>hit, miss, stale or disabled once the job completes; probe while a probe runs.</summary>
        internal string CacheOutcome { get; private set; }
        /// <summary>Slices and work (nominal seconds) of the refused probe and the current search together.</summary>
        internal int TotalSlices => (_refused?.Slices ?? 0) + Current.Slices;
        internal float TotalWorkSeconds => (_refused?.WorkSeconds ?? 0f) + Current.WorkSeconds;

        internal void Advance(double milliseconds = 4, double outsideShipMilliseconds = BlacksiteLandingSearch.OutsideShipSliceMilliseconds)
        {
            if (Current.Complete) return;
            Current.Advance(milliseconds, outsideShipMilliseconds);
            if (Current.Complete) Settle();
        }

        /// <summary>#1513: ends the job at its bound; see <see cref="BlacksiteLandingSearch.ConcludeAtBound"/>. A
        /// probe ended here is not followed by a full search, and a bound seal is never stored.</summary>
        internal int ConcludeAtBound()
        {
            if (Current.Complete) return 0;
            int foot = Current.ConcludeAtBound();
            Settle();
            return foot;
        }

        // Once Current completes: a probe's verdict (a refused one hands over to the full search), or a full
        // search's store. The store's write happens here, after the slice, never inside one.
        private void Settle()
        {
            var search = Current;
            if (search.IsProbe)
            {
                string cost = "slices=" + search.Slices + " work=" + search.WorkSeconds.ToString("0.000") + "s";
                if (search.Found)
                {
                    CacheOutcome = "hit";
                    Log("hit", "reproved mode=" + BlacksiteLandingSearch.SealModeName(search.SealedCandidate.Mode) + " " + cost);
                    return;
                }
                CacheOutcome = "stale";
                Log("stale", (search.StaleCheck ?? "bound") + ": " + (search.StaleDetail ?? search.FailureReason) + "; probe " + cost);
                if (search.BoundHit) return;
                _refused = search;
                Current = new BlacksiteLandingSearch(_entrance, _ship, _nodes, _mask, _footToDeck, _members);
                if (Current.Complete) Settle();
                return;
            }
            if (CacheOutcome == "disabled" || !search.Found || search.BoundHit) return;
            var entry = new BlacksiteLandingCacheEntry
            {
                Key = _key.Value, Candidate = search.SealedCandidate, Plan = search.Plan,
                RouteMetres = search.RouteMetres, LipNavGap = search.LipNavGap,
                SearchSlices = search.Slices, SearchWorkSeconds = search.WorkSeconds,
            };
            if (_cache.TryStore(_enabled, entry, search.Found, search.BoundHit, out _))
                Log("written", "mode=" + BlacksiteLandingSearch.SealModeName(search.SealedCandidate.Mode)
                    + " slices=" + search.Slices + " work=" + search.WorkSeconds.ToString("0.000") + "s");
        }

        private void Log(string outcome, string reason) =>
            _log?.Invoke(LinePrefix + outcome + " key=" + (_key?.Text ?? "none") + " reason=" + reason);
    }
}
