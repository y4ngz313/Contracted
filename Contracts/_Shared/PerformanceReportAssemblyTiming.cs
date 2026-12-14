using System.Diagnostics;

namespace Y4NGZCompany.Contracts._Shared
{
    internal enum PerformanceReportStage
    {
        Data,
        Resolve,
        Sprites,
        Panel,
        Cells,
        Theme,
        Show,
    }

    internal enum PerformanceReportLogLevel
    {
        None,
        Info,
        Warning,
    }

    /// <summary>
    /// #1433 S14: where one performance report's assembly time goes, summed across the frames it
    /// is built over. One line per report, and only when the report cost enough to matter.
    /// </summary>
    internal sealed class PerformanceReportAssemblyTiming
    {
        private const double LogThresholdMilliseconds = 20.0;
        private const double WarnThresholdMilliseconds = 50.0;
        private static readonly string[] StageNames = { "data", "resolve", "sprites", "panel", "cells", "theme", "show" };

        private readonly double[] _stageMilliseconds = new double[StageNames.Length];
        private double _frameMilliseconds;
        private double _frameMaxMilliseconds;
        private int _frames;

        internal static long Now()
        {
            return Stopwatch.GetTimestamp();
        }

        internal static double MillisecondsSince(long startTimestamp)
        {
            return (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
        }

        internal void Reset()
        {
            for (int i = 0; i < _stageMilliseconds.Length; i++)
                _stageMilliseconds[i] = 0.0;
            _frameMilliseconds = 0.0;
            _frameMaxMilliseconds = 0.0;
            _frames = 0;
        }

        internal void BeginFrame()
        {
            _frames++;
            _frameMilliseconds = 0.0;
        }

        internal void Add(PerformanceReportStage stage, double milliseconds)
        {
            _stageMilliseconds[(int)stage] += milliseconds;
            _frameMilliseconds += milliseconds;
            if (_frameMilliseconds > _frameMaxMilliseconds)
                _frameMaxMilliseconds = _frameMilliseconds;
        }

        /// <summary>Charges the time since <paramref name="startTimestamp"/> to a stage and returns now.</summary>
        internal long Lap(PerformanceReportStage stage, long startTimestamp)
        {
            long now = Stopwatch.GetTimestamp();
            Add(stage, (now - startTimestamp) * 1000.0 / Stopwatch.Frequency);
            return now;
        }

        internal double TotalMilliseconds
        {
            get
            {
                double total = 0.0;
                for (int i = 0; i < _stageMilliseconds.Length; i++)
                    total += _stageMilliseconds[i];
                return total;
            }
        }

        /// <summary>
        /// #1405: what a report timing line of <paramref name="milliseconds"/> prints at. Above 50 ms
        /// is a real hitch and always warns; 20-50 ms is only a diagnostic, so it prints at Info
        /// when Performance Timing Logging is on and not at all otherwise. Both bounds are strict.
        /// </summary>
        internal static PerformanceReportLogLevel ResolveLevel(double milliseconds, bool timingLoggingEnabled)
        {
            if (milliseconds > WarnThresholdMilliseconds)
                return PerformanceReportLogLevel.Warning;

            return timingLoggingEnabled && milliseconds > LogThresholdMilliseconds
                ? PerformanceReportLogLevel.Info
                : PerformanceReportLogLevel.None;
        }

        internal PerformanceReportLogLevel Level(bool timingLoggingEnabled) =>
            ResolveLevel(TotalMilliseconds, timingLoggingEnabled);

        internal string Describe(int readbacks)
        {
            int largest = 0;
            for (int i = 1; i < _stageMilliseconds.Length; i++)
            {
                if (_stageMilliseconds[i] > _stageMilliseconds[largest])
                    largest = i;
            }

            return "[MoonContracts.Timing] Performance report assembled: " +
                $"total={TotalMilliseconds:0.00}ms over {_frames} frame(s), " +
                $"largest={StageNames[largest]} {_stageMilliseconds[largest]:0.00}ms, frameMax={_frameMaxMilliseconds:0.00}ms; " +
                $"data={Stage(PerformanceReportStage.Data):0.00} resolve={Stage(PerformanceReportStage.Resolve):0.00} " +
                $"sprites={Stage(PerformanceReportStage.Sprites):0.00} (readbacks={readbacks}) " +
                $"panel={Stage(PerformanceReportStage.Panel):0.00} " +
                $"cells={Stage(PerformanceReportStage.Cells):0.00} " +
                $"theme={Stage(PerformanceReportStage.Theme):0.00} show={Stage(PerformanceReportStage.Show):0.00}";
        }

        private double Stage(PerformanceReportStage stage)
        {
            return _stageMilliseconds[(int)stage];
        }
    }
}
