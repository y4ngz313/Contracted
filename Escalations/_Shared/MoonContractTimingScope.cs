using System;
using System.Diagnostics;
using System.Text;

namespace Y4NGZCompany.Escalations._Shared
{
    // A stack-only timing scope that reports one named step to the recorder of the pass it runs
    // in, always as a sub-step: the step or pass around it already counts its time. A pass installs
    // its recorder with Collection for its synchronous run, and a nested Collection gives the
    // enclosing recorder back when it ends. With no recorder installed a scope reads no clock and
    // records nothing. Fixtures compile this file without game assemblies, so it uses System only.
    internal readonly struct MoonContractTimingScope : IDisposable
    {
        private static Action<string, long, bool> _recorder;
        private readonly Action<string, long, bool> _sink;
        private readonly string _name;
        private readonly long _startTicks;

        internal MoonContractTimingScope(string name)
        {
            _sink = _recorder;
            _name = name;
            _startTicks = _sink == null ? 0 : Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            _sink?.Invoke(_name, _startTicks, true);
        }

        // For a step named only after it ran (the landing search's indivisible step): take a
        // Timestamp before it, then Record the name. Neither reads the clock without a recorder.
        internal static long Timestamp() => _recorder == null ? 0 : Stopwatch.GetTimestamp();

        internal static void Record(string name, long startTicks)
        {
            _recorder?.Invoke(name, startTicks, true);
        }

        internal readonly struct Collection : IDisposable
        {
            private readonly Action<string, long, bool> _previous;

            internal Collection(Action<string, long, bool> recorder)
            {
                _previous = _recorder;
                _recorder = recorder;
            }

            public void Dispose()
            {
                _recorder = _previous;
            }
        }
    }

    /// <summary>One pass's named steps in fixed slots, so its slow-pass line can name the owners
    /// without allocating on a fast pass. A step recorded again under the same name and sub-step
    /// flag adds to its slot; a new step past capacity is dropped. Each pass keeps its own
    /// instance in a static field and installs <see cref="Recorder"/> with
    /// <see cref="MoonContractTimingScope.Collection"/>.</summary>
    internal sealed class MoonContractStepRecorder
    {
        /// <summary>Steps under this are noise and stay out of the printed line.</summary>
        internal const double ReportThresholdMilliseconds = 0.5;

        private readonly string[] _names;
        private readonly double[] _milliseconds;
        private readonly bool[] _isSubStep;
        internal readonly Action<string, long, bool> Recorder;

        internal MoonContractStepRecorder(int capacity)
        {
            _names = new string[capacity];
            _milliseconds = new double[capacity];
            _isSubStep = new bool[capacity];
            Recorder = Record;
        }

        internal int Count { get; private set; }

        internal string Name(int index) => _names[index];

        internal double Milliseconds(int index) => _milliseconds[index];

        /// <summary>Reads the clock whether or not a recorder is installed, unlike
        /// <see cref="MoonContractTimingScope.Timestamp"/>: a pass times itself either way.</summary>
        internal static long Timestamp() => Stopwatch.GetTimestamp();

        internal static double ToMilliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        internal static double ElapsedMilliseconds(long startTicks) => ToMilliseconds(Stopwatch.GetTimestamp() - startTicks);

        internal void Clear() => Count = 0;

        internal void Record(string name, long startTicks, bool subStep)
        {
            double milliseconds = ElapsedMilliseconds(startTicks);
            // A landing slice can repeat the same indivisible step many times. Sum its cost
            // without exhausting the slots and losing the enclosing branch or later work.
            for (int i = 0; i < Count; i++)
            {
                if (_names[i] != name || _isSubStep[i] != subStep)
                    continue;
                _milliseconds[i] += milliseconds;
                return;
            }
            if (Count >= _names.Length)
                return;

            _names[Count] = name;
            _milliseconds[Count] = milliseconds;
            _isSubStep[Count] = subStep;
            Count++;
        }

        /// <summary>Appends <c> name=0.00ms</c> for every step of at least
        /// <see cref="ReportThresholdMilliseconds"/> in record order, and returns the summed time of
        /// the steps that are not sub-steps. Sub-steps are reported but not attributed: their time
        /// is already inside the enclosing step, so counting both would make an unattributed
        /// figure meaningless.</summary>
        internal double AppendTo(StringBuilder line)
        {
            double attributed = 0.0;
            for (int i = 0; i < Count; i++)
            {
                if (!_isSubStep[i])
                    attributed += _milliseconds[i];
                if (_milliseconds[i] < ReportThresholdMilliseconds)
                    continue;
                line.Append(' ');
                line.Append(_names[i]);
                line.Append('=');
                line.Append(_milliseconds[i].ToString("0.00"));
                line.Append("ms");
            }
            return attributed;
        }
    }
}
