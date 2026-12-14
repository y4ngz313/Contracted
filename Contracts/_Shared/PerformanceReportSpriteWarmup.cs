using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1433 S14: decides when the performance report's sprite readbacks happen. The report reads
    /// a few vanilla sprites back from the GPU (the panel art it measures, the neutral copies it
    /// tints); done at round end, those readbacks were most of a 110 ms frame. They are warmed at
    /// quiet moments instead (doors open, orbit), one readback per frame, through the same caches
    /// the report reads, so the round end only hits the caches.
    ///
    /// <para>Pure BCL: PerformanceReportRegression links this file and drives the same schedule,
    /// stepper, ledger and cache check production uses.</para>
    /// </summary>
    internal sealed class PerformanceReportSpriteWarmup
    {
        internal const int MaxReadbacksPerFrame = 1;

        /// <summary>The one schedule production uses; both readback sites report to it.</summary>
        internal static readonly PerformanceReportSpriteWarmup Shared = new PerformanceReportSpriteWarmup();

        private enum Phase
        {
            Idle,
            Prewarm,
            Report,
        }

        private Phase _phase;
        // Nothing has been warmed yet, so the first quiet moment always has work to do.
        private bool _dirty = true;
        private int _cursor;
        private int _frameReadbacks;
        private double _prewarmMilliseconds;
        private double _prewarmMaxFrameMilliseconds;

        /// <summary>Total readback cost of the current or last prewarm run, in milliseconds.</summary>
        internal double PrewarmMilliseconds => _prewarmMilliseconds;

        /// <summary>Readbacks the current or last prewarm run paid.</summary>
        internal int PrewarmReadbacks { get; private set; }

        /// <summary>Frames the current or last prewarm run spread its work over.</summary>
        internal int PrewarmFrames { get; private set; }

        /// <summary>Readbacks paid since the report window last opened.</summary>
        internal int ReportReadbacks { get; private set; }

        /// <summary>
        /// A quiet moment asks to warm. True starts a run: only when something is left to warm
        /// (first time, or a theme change since the last complete run), and never while a report
        /// is being assembled or presented.
        /// </summary>
        internal bool TryBeginPrewarm(bool presentationActive)
        {
            if (!_dirty || _phase != Phase.Idle || presentationActive)
                return false;

            _dirty = false;
            _phase = Phase.Prewarm;
            _cursor = 0;
            PrewarmReadbacks = 0;
            PrewarmFrames = 0;
            _prewarmMilliseconds = 0.0;
            _prewarmMaxFrameMilliseconds = 0.0;
            return true;
        }

        /// <summary>False once a report opened or the presentation took the screen; the run then stops.</summary>
        internal bool ShouldContinuePrewarm(bool presentationActive)
        {
            return _phase == Phase.Prewarm && !presentationActive;
        }

        /// <summary>An interrupted run leaves the work for the next quiet moment.</summary>
        internal void EndPrewarm(bool completed)
        {
            if (_phase == Phase.Prewarm)
                _phase = Phase.Idle;
            if (!completed)
                _dirty = true;
        }

        /// <summary>A theme change: the theme-dependent copies are redone at the next quiet moment.</summary>
        internal void MarkDirty()
        {
            _dirty = true;
        }

        /// <summary>A report started assembling. A prewarm still running stops and is redone later.</summary>
        internal void BeginReportWindow()
        {
            if (_phase == Phase.Prewarm)
                _dirty = true;
            _phase = Phase.Report;
            ReportReadbacks = 0;
        }

        internal void EndReportWindow()
        {
            if (_phase == Phase.Report)
                _phase = Phase.Idle;
        }

        /// <summary>Called next to every GPU readback (ReadPixels) the report path performs.</summary>
        internal void RecordReadback()
        {
            _frameReadbacks++;
            if (_phase == Phase.Prewarm)
                PrewarmReadbacks++;
            else if (_phase == Phase.Report)
                ReportReadbacks++;
        }

        /// <summary>
        /// One frame of a prewarm run: runs queued steps in order until one of them reads back,
        /// so cache hits cost nothing and a frame never pays more than
        /// <see cref="MaxReadbacksPerFrame"/>. Each step performs at most one readback. True once
        /// every step has run.
        /// </summary>
        internal bool RunFrame(IReadOnlyList<Action> steps)
        {
            long start = Stopwatch.GetTimestamp();
            _frameReadbacks = 0;
            while (_cursor < steps.Count && _frameReadbacks < MaxReadbacksPerFrame)
                steps[_cursor++]();

            double milliseconds = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            PrewarmFrames++;
            _prewarmMilliseconds += milliseconds;
            if (milliseconds > _prewarmMaxFrameMilliseconds)
                _prewarmMaxFrameMilliseconds = milliseconds;
            return _cursor >= steps.Count;
        }

        /// <summary>
        /// The cache check the panel-art path uses: a key measured once is never measured again,
        /// whatever the measurement returned. This is what lets a prewarm make the report's
        /// later lookup free.
        /// </summary>
        internal static TValue GetOrMeasure<TArg, TValue>(
            Dictionary<int, TValue> cache,
            int key,
            TArg arg,
            Func<TArg, TValue> measure)
        {
            if (cache.TryGetValue(key, out TValue value))
                return value;

            value = measure(arg);
            cache[key] = value;
            return value;
        }

        /// <summary>
        /// The one line a prewarm run logs, naming the quiet moment that started it.
        /// <paramref name="stopReason"/> is null for a complete run.
        /// </summary>
        internal string DescribePrewarm(string trigger, string stopReason)
        {
            return "[MoonContracts.Timing] Performance report sprite prewarm: " +
                $"readbacks={PrewarmReadbacks} over {PrewarmFrames} frame(s), " +
                $"total={_prewarmMilliseconds:0.00}ms, max={_prewarmMaxFrameMilliseconds:0.00}ms ({trigger}" +
                (stopReason != null ? $"; stopped early: {stopReason})." : ").");
        }
    }
}
