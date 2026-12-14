using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>#1702 S7. How the host removes a zapped creature.</summary>
    internal enum PestControlZapRemoval
    {
        /// <summary>The creature can die: killed at the window's end, despawned after the grace.</summary>
        Kill,

        /// <summary>The creature cannot die: despawned at the window's end.</summary>
        Despawn
    }

    /// <summary>#1702 S7. One step the host owes a zapped creature.</summary>
    internal enum PestControlZapAction
    {
        Kill,
        Despawn,

        /// <summary>The creature was already gone when its step came due; nothing is left to do.</summary>
        Gone
    }

    /// <summary>#1702 S7. A step that came due, for the creature it belongs to.</summary>
    internal readonly struct PestControlZapDue<TEnemy> where TEnemy : class
    {
        internal PestControlZapDue(TEnemy enemy, PestControlZapAction action, PestControlZapRemoval removal)
        {
            Enemy = enemy;
            Action = action;
            Removal = removal;
        }

        internal TEnemy Enemy { get; }

        internal PestControlZapAction Action { get; }

        internal PestControlZapRemoval Removal { get; }
    }

    /// <summary>
    /// #1702 S7. Host-only book of creatures being zapped. It owns every removal step, so a zap
    /// finishes from here whatever happens to the cage meanwhile: raising the lever mid-zap finds
    /// the contained list already empty and the creature is still removed on time. The zap takes
    /// the whole credited set, not only what custody still holds
    /// (<see cref="CollectZapTargets{TEntry}"/>), so a raise during the capture beat cannot leave
    /// a credited creature alive.
    ///
    /// A creature that can die is killed at the window's end and despawned
    /// <see cref="PestControlZapTimeline.KillDespawnGraceSeconds"/> later, never both in one
    /// collection; one that cannot die is despawned at the window's end. A creature already in
    /// flight, dead or gone is refused, so nothing is zapped twice.
    ///
    /// Generic and free of Unity and Netcode types so the headless regression suite drives the
    /// same logic the controller runs.
    /// </summary>
    internal sealed class PestControlZapLedger<TEnemy> where TEnemy : class
    {
        private struct Entry
        {
            public TEnemy Enemy;
            public PestControlZapRemoval Removal;
            public float RemoveAt;
            public float DespawnAt;
            public bool Killed;
        }

        private readonly List<Entry> _entries = new List<Entry>(4);

        /// <summary>Creatures with a step still owed.</summary>
        internal int Count => _entries.Count;

        internal static PestControlZapRemoval ChooseRemoval(bool canDie)
        {
            return canDie ? PestControlZapRemoval.Kill : PestControlZapRemoval.Despawn;
        }

        /// <summary>
        /// Narrows <paramref name="captured"/>, in place and in order, to the creatures the capture
        /// credits: those <paramref name="isCredited"/> accepts (the controller passes "still alive
        /// after the beat"). The same list then names the credit and feeds
        /// <see cref="CollectZapTargets{TEntry}"/>, so a credited creature is always zapped.
        /// Returns how many remain.
        /// </summary>
        internal static int KeepCredited(List<TEnemy> captured, Func<TEnemy, bool> isCredited)
        {
            if (captured == null)
                return 0;

            int kept = 0;
            for (int i = 0; i < captured.Count; i++)
            {
                TEnemy enemy = captured[i];
                if (enemy == null || !isCredited(enemy))
                    continue;

                captured[kept++] = enemy;
            }

            captured.RemoveRange(kept, captured.Count - kept);
            return kept;
        }

        /// <summary>
        /// The creatures a credited capture zaps, into <paramref name="targets"/>, once each: every
        /// one still in <paramref name="contained"/>, which is left empty so custody (the clamp and
        /// the pacing) ends, then every one in <paramref name="credited"/>. A lever raise during the
        /// capture beat empties <paramref name="contained"/> before the credit lands; the credit
        /// stands, and so does the zap. Returns how many were added.
        /// </summary>
        internal static int CollectZapTargets<TEntry>(
            List<TEntry> contained,
            Func<TEntry, TEnemy> selector,
            List<TEnemy> credited,
            List<TEnemy> targets)
        {
            int added = DrainContained(contained, selector, targets);
            if (credited == null)
                return added;

            for (int i = 0; i < credited.Count; i++)
            {
                TEnemy enemy = credited[i];
                if (enemy == null || ContainsReference(targets, enemy))
                    continue;

                targets.Add(enemy);
                added++;
            }

            return added;
        }

        /// <summary>
        /// Moves every creature out of <paramref name="contained"/> into <paramref name="drained"/>
        /// (once each, skipping empty entries) and leaves <paramref name="contained"/> empty.
        /// Returns how many were added.
        /// </summary>
        private static int DrainContained<TEntry>(List<TEntry> contained, Func<TEntry, TEnemy> selector, List<TEnemy> drained)
        {
            if (contained == null)
                return 0;

            int added = 0;
            for (int i = 0; i < contained.Count; i++)
            {
                TEnemy enemy = selector(contained[i]);
                if (enemy == null || ContainsReference(drained, enemy))
                    continue;

                drained.Add(enemy);
                added++;
            }

            contained.Clear();
            return added;
        }

        internal bool IsZapping(TEnemy enemy)
        {
            if (enemy == null)
                return false;

            for (int i = 0; i < _entries.Count; i++)
            {
                if (ReferenceEquals(_entries[i].Enemy, enemy))
                    return true;
            }

            return false;
        }

        /// <param name="isGone">The creature is dead, destroyed or despawned.</param>
        /// <param name="canDie">The creature's type can die; decides <paramref name="removal"/>.</param>
        /// <returns>False, starting nothing, for a gone creature or one already being zapped.</returns>
        internal bool TryBegin(TEnemy enemy, bool isGone, bool canDie, float now, float duration, out PestControlZapRemoval removal)
        {
            removal = ChooseRemoval(canDie);
            if (enemy == null || isGone || IsZapping(enemy))
                return false;

            float removeAt = now + Math.Max(0f, duration);
            _entries.Add(new Entry
            {
                Enemy = enemy,
                Removal = removal,
                RemoveAt = removeAt,
                DespawnAt = removal == PestControlZapRemoval.Kill
                    ? removeAt + PestControlZapTimeline.KillDespawnGraceSeconds
                    : removeAt,
                Killed = false
            });
            return true;
        }

        /// <summary>
        /// Appends every step due at <paramref name="now"/>, in the order the zaps began. A creature
        /// <paramref name="isGone"/> reports gone completes with <see cref="PestControlZapAction.Gone"/>
        /// instead; a killed creature is still despawned even though it is now dead.
        /// </summary>
        internal void CollectDue(float now, Func<TEnemy, bool> isGone, List<PestControlZapDue<TEnemy>> results)
        {
            int i = 0;
            while (i < _entries.Count)
            {
                Entry entry = _entries[i];
                bool due = entry.Killed ? now >= entry.DespawnAt : now >= entry.RemoveAt;
                if (!due)
                {
                    i++;
                    continue;
                }

                if (isGone != null && isGone(entry.Enemy))
                {
                    results.Add(new PestControlZapDue<TEnemy>(entry.Enemy, PestControlZapAction.Gone, entry.Removal));
                    _entries.RemoveAt(i);
                    continue;
                }

                if (entry.Removal == PestControlZapRemoval.Kill && !entry.Killed)
                {
                    results.Add(new PestControlZapDue<TEnemy>(entry.Enemy, PestControlZapAction.Kill, entry.Removal));
                    entry.Killed = true;
                    _entries[i] = entry;
                    i++;
                    continue;
                }

                results.Add(new PestControlZapDue<TEnemy>(entry.Enemy, PestControlZapAction.Despawn, entry.Removal));
                _entries.RemoveAt(i);
            }
        }

        /// <summary>
        /// Appends every step still owed, regardless of time, and empties the ledger: the cage is
        /// going away and must not leave a shrunk live creature behind it.
        /// </summary>
        internal void DrainAll(Func<TEnemy, bool> isGone, List<PestControlZapDue<TEnemy>> results)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry entry = _entries[i];
                if (isGone != null && isGone(entry.Enemy))
                {
                    results.Add(new PestControlZapDue<TEnemy>(entry.Enemy, PestControlZapAction.Gone, entry.Removal));
                    continue;
                }

                if (entry.Removal == PestControlZapRemoval.Kill && !entry.Killed)
                    results.Add(new PestControlZapDue<TEnemy>(entry.Enemy, PestControlZapAction.Kill, entry.Removal));

                results.Add(new PestControlZapDue<TEnemy>(entry.Enemy, PestControlZapAction.Despawn, entry.Removal));
            }

            _entries.Clear();
        }

        internal void Clear()
        {
            _entries.Clear();
        }

        private static bool ContainsReference(List<TEnemy> list, TEnemy value)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], value))
                    return true;
            }

            return false;
        }
    }
}
