using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1684 S9: the pre-amplified copies of the report's vanilla cue clips, one per source clip at the current
    /// <c>[Contract HUD Audio] Report Cue Boost</c>. A copy is built lazily the first time its clip plays at a boost
    /// above 1 and then reused, so a cue costs a dictionary lookup, never a build. A different boost releases every
    /// copy; a dead copy is rebuilt; an entry whose source died is dropped with its copy when that source is resolved
    /// again or before the next build. A clip that cannot be boosted plays as it is and is reported once until the
    /// boost changes.
    ///
    /// <para>Engine-free on purpose: <c>tests/AudioSurfaceRegression</c> links this file and drives it with counting
    /// delegates. The Unity side passes the <c>UnityEngine.Object</c> alive check, since a destroyed clip compares
    /// equal to null only through Unity's operator.</para>
    /// </summary>
    internal sealed class PerformanceReportCueBoostCache<TClip> where TClip : class
    {
        private readonly Func<TClip, float, TClip> _build;
        private readonly Action<TClip> _reportUnboostable;
        private readonly Func<TClip, bool> _isAlive;
        private readonly Action<TClip> _release;
        private readonly Predicate<TClip> _isDead;
        private readonly Dictionary<TClip, TClip> _copies = new Dictionary<TClip, TClip>(ReferenceComparer.Instance);
        private readonly HashSet<TClip> _unboostable = new HashSet<TClip>(ReferenceComparer.Instance);
        private readonly List<TClip> _deadSources = new List<TClip>();
        // The boost the cached copies and failures belong to; 1 holds none.
        private float _boost = 1f;

        /// <param name="build">A copy of the clip at the boost, or null when it cannot be boosted.</param>
        /// <param name="reportUnboostable">Called once per clip a build failed for, until the boost changes.</param>
        /// <param name="isAlive">Whether a clip still exists.</param>
        /// <param name="release">Destroys a copy the cache dropped.</param>
        internal PerformanceReportCueBoostCache(
            Func<TClip, float, TClip> build,
            Action<TClip> reportUnboostable,
            Func<TClip, bool> isAlive,
            Action<TClip> release)
        {
            _build = build;
            _reportUnboostable = reportUnboostable;
            _isAlive = isAlive;
            _release = release;
            _isDead = clip => !_isAlive(clip);
        }

        /// <summary>
        /// The clip to play for <paramref name="source"/> at <paramref name="boost"/>: <paramref name="source"/>
        /// itself at a boost of 1 or less (or NaN), when it no longer exists, or when it cannot be boosted; else its
        /// cached copy at that boost. Null for a null source.
        /// </summary>
        internal TClip Resolve(TClip source, float boost)
        {
            if (source == null)
                return null;

            float wanted = boost > 1f ? boost : 1f;
            if (wanted != _boost)
            {
                ReleaseAll();
                _boost = wanted;
            }
            if (wanted == 1f)
                return source;

            if (!_isAlive(source))
            {
                Forget(source);
                return source;
            }

            if (_copies.TryGetValue(source, out TClip copy))
            {
                if (copy != null && _isAlive(copy))
                    return copy;
                _copies.Remove(source);
            }
            else if (_unboostable.Contains(source))
            {
                return source;
            }

            DropDeadSources();
            copy = _build(source, wanted);
            if (copy == null || !_isAlive(copy))
            {
                _unboostable.Add(source);
                _reportUnboostable(source);
                return source;
            }

            _copies[source] = copy;
            return copy;
        }

        private void ReleaseAll()
        {
            foreach (TClip copy in _copies.Values)
                ReleaseCopy(copy);
            _copies.Clear();
            _unboostable.Clear();
        }

        private void Forget(TClip source)
        {
            if (_copies.TryGetValue(source, out TClip copy))
            {
                ReleaseCopy(copy);
                _copies.Remove(source);
            }
            _unboostable.Remove(source);
        }

        // Runs only before a build, so a cue the cache answers never walks the entries.
        private void DropDeadSources()
        {
            foreach (KeyValuePair<TClip, TClip> entry in _copies)
            {
                if (!_isAlive(entry.Key))
                    _deadSources.Add(entry.Key);
            }
            for (int i = 0; i < _deadSources.Count; i++)
                Forget(_deadSources[i]);
            _deadSources.Clear();
            _unboostable.RemoveWhere(_isDead);
        }

        private void ReleaseCopy(TClip copy)
        {
            if (copy != null)
                _release(copy);
        }

        // Unity objects override Equals; a copy belongs to one source clip reference.
        private sealed class ReferenceComparer : IEqualityComparer<TClip>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();

            public bool Equals(TClip x, TClip y) => ReferenceEquals(x, y);

            public int GetHashCode(TClip obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
