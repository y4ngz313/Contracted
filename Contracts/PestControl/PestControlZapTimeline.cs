using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// #1702 S7, #1878 D. The single source of the pest zap's timing, and its pure evaluation. A zap
    /// runs for <see cref="ZapDurationSeconds"/> from the moment a peer receives it: four authored arcs
    /// draw for the whole window and surge three times, the body strobes black and white at
    /// <see cref="ElectrocuteFlashHz"/>, and in the last third the body is eased down to
    /// <see cref="MinScale"/> while an ash pile grows where it stood. The host removes the creature at
    /// the window's end (see <see cref="PestControlZapLedger{TEnemy}"/>).
    ///
    /// Deliberately free of Unity and Netcode types so the headless regression suite can link it.
    /// </summary>
    internal static class PestControlZapTimeline
    {
        /// <summary>Length of one zap, beams first frame to body removal.</summary>
        internal const float ZapDurationSeconds = 2.4f;

        /// <summary>
        /// Host-only. How long a killed creature lies (shrunk to nothing) before its NetworkObject is
        /// despawned, so the kill's death cue and item drops land before the object goes. It must
        /// outlast vanilla's delayed death work, which runs on the corpse and dies with it: the Butler
        /// pops and spawns its knife and hornets 1.1 s after the kill (ButlerEnemyAI.cs:214-237,
        /// <c>ButlerBlowUpAndPop</c>), the Nutcracker spawns its shells 1.2 s after it
        /// (NutcrackerEnemyAI.cs:1243-1262, <c>spawnShotgunShellsOnDelay</c>).
        /// </summary>
        internal const float KillDespawnGraceSeconds = 2.0f;

        /// <summary>Length of the opening surge: the arcs and the impact light flare.</summary>
        internal const float SurgeSeconds = 0.15f;

        /// <summary>Length of each later surge.</summary>
        internal const float SurgeFlickerSeconds = 0.06f;

        /// <summary>Where in the window the mid-zap surge lands, as a fraction of its length.</summary>
        internal const float SurgeFraction = 0.4f;

        /// <summary>Surge onsets per zap: the opening, one mid-zap, and one as the collapse starts.</summary>
        internal const int SurgesPerZap = 3;

        /// <summary>
        /// #1878 D19, D29. The electrocution strobe, in full black-and-white cycles per second. 3 Hz is
        /// the accessibility ceiling of three flashes in any one second (WCAG 2.3.1; broadcast flash rules
        /// use the same figure), since close to the cage the creature can fill much of the view. The body
        /// shows white for the first half cycle, then black, and so on: each colour holds 1/6 s, and a
        /// 2.4 s zap fits 14 phases (7 white, 7 black) ending on black (see <see cref="FlashPhaseCount"/>).
        /// </summary>
        internal const float ElectrocuteFlashHz = 3f;

        /// <summary>Fraction of the window after which the body starts to shrink and the ash pile grows.</summary>
        internal const float ScaleOutStartFraction = 2f / 3f;

        /// <summary>
        /// Final body scale. Never exactly zero: a zero scale makes degenerate colliders and a
        /// singular transform matrix while the body waits for the host's removal.
        /// </summary>
        internal const float MinScale = 0.001f;

        /// <summary>One beam per winch head.</summary>
        internal const int BeamsPerZap = 4;

        /// <summary>How often the beams' lateral jitter is re-rolled.</summary>
        internal const float JitterIntervalSeconds = 0.05f;

        /// <summary>Ash flakes released from the body the instant the collapse begins.</summary>
        internal const int AshBurstCount = 18;

        /// <summary>Ash flakes per second over the rest of the collapse.</summary>
        internal const float AshRatePerSecond = 45f;

        /// <summary>#1878 D20. Ash pile diameter as a fraction of the creature's horizontal footprint.</summary>
        internal const float AshPileFootprintFraction = 0.8f;

        /// <summary>#1878 D20. Smallest ash pile, in metres across (below every vanilla creature: a snare flea's is 0.6 m).</summary>
        internal const float AshPileMinDiameter = 0.35f;

        /// <summary>#1878 D20. Largest ash pile, in metres across; it stays inside a 3 m cage (a thumper's, a bracken's, a spider's).</summary>
        internal const float AshPileMaxDiameter = 1.6f;

        /// <summary>
        /// #1878 D20. Widest falling-ash box, in metres across: the footprint at which the pile reaches
        /// <see cref="AshPileMaxDiameter"/> (2 m). A creature whose contact colliders reach far (a forest
        /// giant's hand: 11.4 m) sheds its flakes over the cage, not the room.
        /// </summary>
        internal const float AshFallMaxWidth = AshPileMaxDiameter / AshPileFootprintFraction;

        /// <summary>Seconds into the window at which the scale-out (and the ash) begins.</summary>
        internal static float ScaleOutStart(float duration)
        {
            return Math.Max(0f, duration) * ScaleOutStartFraction;
        }

        /// <summary>The beams draw for t in [0, duration).</summary>
        internal static bool BeamsVisible(float t, float duration)
        {
            return t >= 0f && t < duration;
        }

        /// <summary>
        /// Body scale factor at <paramref name="t"/>: 1 until <see cref="ScaleOutStart"/>, then eased
        /// to <see cref="MinScale"/> at the window's end, and held there.
        /// </summary>
        internal static float ScaleFactor(float t, float duration)
        {
            if (t >= duration)
                return MinScale;

            float start = ScaleOutStart(duration);
            if (t < start)
                return 1f;

            float u = (t - start) / (duration - start);
            u = u * u * (3f - 2f * u);
            return 1f + (MinScale - 1f) * u;
        }

        /// <summary>
        /// Cumulative ash flakes that should have been released by <paramref name="t"/>: the burst at
        /// the scale-out's start plus a steady rate over the window. A caller releases the difference
        /// against what it already released, so the count never depends on frame rate.
        /// </summary>
        internal static int AshEmittedBy(float t, float duration)
        {
            float start = ScaleOutStart(duration);
            if (t < start || duration <= 0f)
                return 0;

            float shed = Math.Min(t, duration) - start;
            return AshBurstCount + (int)(shed * AshRatePerSecond);
        }

        /// <summary>
        /// #1878 D19. Strobe colour phases in a window of <paramref name="duration"/>: one per half cycle
        /// that fits whole, at least one. The window's remainder goes to the last phase, so the colour
        /// shown before the restore never holds for less than half a cycle.
        /// </summary>
        internal static int FlashPhaseCount(float duration)
        {
            return Math.Max(1, (int)Math.Floor(Math.Max(0f, duration) * ElectrocuteFlashHz * 2f));
        }

        /// <summary>
        /// #1878 D19. Strobe phase at <paramref name="t"/>: phase 0 is the first white half, and the
        /// last of <see cref="FlashPhaseCount"/> holds to the window's end. A caller swaps materials
        /// only when the phase changes.
        /// </summary>
        internal static int FlashPhase(float t, float duration)
        {
            int phase = t <= 0f ? 0 : (int)Math.Floor(t * ElectrocuteFlashHz * 2f);
            return Math.Min(phase, FlashPhaseCount(duration) - 1);
        }

        /// <summary>#1878 D19. True while the strobe shows white at <paramref name="t"/>, false while black.</summary>
        internal static bool IsFlashWhite(float t, float duration)
        {
            return (FlashPhase(t, duration) & 1) == 0;
        }

        /// <summary>
        /// #1878 D20. Ash pile diameter for a creature whose horizontal footprint (the larger of its
        /// body's width and depth, from its contact colliders) is <paramref name="footprintMeters"/>, clamped to
        /// [<see cref="AshPileMinDiameter"/>, <see cref="AshPileMaxDiameter"/>].
        /// </summary>
        internal static float AshPileDiameter(float footprintMeters)
        {
            if (!(footprintMeters > 0f))
                return AshPileMinDiameter;

            return Math.Min(AshPileMaxDiameter, Math.Max(AshPileMinDiameter, footprintMeters * AshPileFootprintFraction));
        }

        /// <summary>
        /// #1878 D20. Ash pile growth at <paramref name="t"/>: 0 before the collapse, eased to 1 as the
        /// body reaches <see cref="MinScale"/>, and held at 1, so the pile replaces the body.
        /// </summary>
        internal static float AshPileGrowth(float t, float duration)
        {
            if (t >= duration)
                return 1f;

            float start = ScaleOutStart(duration);
            if (t < start)
                return 0f;

            float u = (t - start) / (duration - start);
            return u * u * (3f - 2f * u);
        }

        /// <summary>Seconds into the window at which surge <paramref name="index"/> begins.</summary>
        internal static float SurgeOnset(int index, float duration)
        {
            switch (index)
            {
                case 0:
                    return 0f;
                case 1:
                    return Math.Max(0f, duration) * SurgeFraction;
                default:
                    return ScaleOutStart(duration);
            }
        }

        /// <summary>Surge onsets reached by <paramref name="t"/> while the arcs draw.</summary>
        internal static int SurgesBy(float t, float duration)
        {
            if (!BeamsVisible(t, duration))
                return t >= duration ? SurgesPerZap : 0;

            int count = 0;
            for (int i = 0; i < SurgesPerZap; i++)
            {
                if (t >= SurgeOnset(i, duration))
                    count++;
            }

            return count;
        }

        /// <summary>True inside the opening surge or one of the later ones.</summary>
        internal static bool IsSurging(float t, float duration)
        {
            if (!BeamsVisible(t, duration))
                return false;

            for (int i = 0; i < SurgesPerZap; i++)
            {
                float onset = SurgeOnset(i, duration);
                float length = i == 0 ? SurgeSeconds : SurgeFlickerSeconds;
                if (t >= onset && t < onset + length)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// #1702 S7. A free list that hands out objects made by one factory and takes them back, so a
    /// repeated effect reuses what the first one built. <c>onAcquire</c>/<c>onRelease</c> run on
    /// every hand-out and return, which is where a pooled renderer is shown and hidden: an object
    /// back in the pool is never left visible.
    /// </summary>
    internal sealed class PestControlZapPool<T> where T : class
    {
        private readonly Func<T> _factory;
        private readonly Action<T> _onAcquire;
        private readonly Action<T> _onRelease;
        private readonly List<T> _free = new List<T>(PestControlZapTimeline.BeamsPerZap);

        internal PestControlZapPool(Func<T> factory, Action<T> onAcquire = null, Action<T> onRelease = null)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _onAcquire = onAcquire;
            _onRelease = onRelease;
        }

        /// <summary>Objects the factory has made over the pool's life.</summary>
        internal int CreatedCount { get; private set; }

        /// <summary>Objects handed out and not yet returned.</summary>
        internal int ActiveCount { get; private set; }

        /// <summary>A pooled object if one is free, otherwise a new one; null only when the factory fails.</summary>
        internal T Acquire()
        {
            T item = null;
            int last = _free.Count - 1;
            if (last >= 0)
            {
                item = _free[last];
                _free.RemoveAt(last);
            }
            else
            {
                item = _factory();
                if (item == null)
                    return null;
                CreatedCount++;
            }

            ActiveCount++;
            _onAcquire?.Invoke(item);
            return item;
        }

        internal void Release(T item)
        {
            if (item == null)
                return;

            _onRelease?.Invoke(item);
            _free.Add(item);
            if (ActiveCount > 0)
                ActiveCount--;
        }

        /// <summary>Forgets every free object; the owner destroys them (they die with their parent).</summary>
        internal void Clear()
        {
            _free.Clear();
            ActiveCount = 0;
        }
    }

    /// <summary>
    /// #1702 S7. One zap's beams: takes <see cref="PestControlZapTimeline.BeamsPerZap"/> from the
    /// pool when it begins and gives every one back the moment the window ends or the body is
    /// gone, so a beam can never outlive its zap.
    /// </summary>
    internal sealed class PestControlZapRun<T> where T : class
    {
        private readonly T[] _beams = new T[PestControlZapTimeline.BeamsPerZap];

        internal float StartTime { get; private set; }

        internal float Duration { get; private set; }

        internal bool IsRunning { get; private set; }

        internal int BeamCount => _beams.Length;

        /// <summary>The pooled beam in slot <paramref name="index"/>, or null when the run holds none.</summary>
        internal T Beam(int index)
        {
            return _beams[index];
        }

        internal void Begin(PestControlZapPool<T> pool, float now, float duration)
        {
            End(pool);
            StartTime = now;
            Duration = Math.Max(0f, duration);
            IsRunning = true;
            for (int i = 0; i < _beams.Length; i++)
                _beams[i] = pool.Acquire();
        }

        /// <summary>True while the zap still draws. Ending (window over or body gone) returns its beams.</summary>
        internal bool Tick(PestControlZapPool<T> pool, float now, bool bodyGone)
        {
            if (!IsRunning)
                return false;

            if (bodyGone || !PestControlZapTimeline.BeamsVisible(now - StartTime, Duration))
            {
                End(pool);
                return false;
            }

            return true;
        }

        internal void End(PestControlZapPool<T> pool)
        {
            for (int i = 0; i < _beams.Length; i++)
            {
                if (_beams[i] == null)
                    continue;

                pool.Release(_beams[i]);
                _beams[i] = null;
            }

            IsRunning = false;
        }
    }
}
