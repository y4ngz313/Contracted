using System;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
namespace Y4NGZCompany.Escalations._Shared
{
    internal static partial class MoonEscalationState
    {
        /// <summary>Branch timing for UpdateRuntime: the method total cannot say which branch owns a
        /// slow pass. The steady-state path is cheap; the cost is almost always one of the one-shot
        /// roll/schedule/start branches, all of which spawn or instantiate. Name the owner before
        /// amortizing it - guessing has a poor record here.
        ///
        /// Cost of the instrumentation: one QPC read per branch taken, and a write into preallocated
        /// arrays. Nothing allocates unless a call actually breaches the threshold.</summary>
        internal const double SlowPassThresholdMilliseconds = 25.0;
        private static readonly MoonContractStepRecorder RuntimeSteps = new MoonContractStepRecorder(128);

        internal static void UpdateRuntime()
        {
            RuntimeSteps.Clear();
            using var timing = new MoonContractTimingScope.Collection(RuntimeSteps.Recorder);
            long passStart = MoonContractStepRecorder.Timestamp();
            double preparationChargedAtStart = BlacksitePreparationLane.Shared.ChargedMilliseconds;
            try
            {
                UpdateRuntimeCore();
            }
            finally
            {
                double passMilliseconds = MoonContractStepRecorder.ElapsedMilliseconds(passStart);
                // Charged to the shared frame budget the contract runtime steps after this one defer against.
                // The preparation lane's units charged themselves as they ran; only the rest of the pass is charged here.
                ContractRuntimeFrameBudget.Shared.Charge(Time.frameCount,
                    BlacksitePreparationLane.Shared.UnchargedPassMilliseconds(preparationChargedAtStart, passMilliseconds));
                ReportSlowUpdateRuntime(passMilliseconds);
                AccumulateRuntimeWindow(passMilliseconds);
            }
        }

        /// <summary>Timestamp source for sub-steps recorded from the escalation states themselves, so
        /// the existing breakdown can name an owner inside a branch without a second report format.
        /// Paired with <see cref="RecordRuntimeStep"/>.</summary>
        internal static long RuntimeStepTimestamp()
        {
            return MoonContractStepRecorder.Timestamp();
        }

        internal static void RecordRuntimeStep(string stepName, long startTicks, bool subStep = false)
        {
            RuntimeSteps.Record(stepName, startTicks, subStep);
        }

        /// <summary>Warning level on purpose: Info is filtered off disk in the diagnostic profiles
        /// that read these logs. Unthrottled because a call this far above budget is rare, and the
        /// CCTV harness already proved that throttling the report loses the one pass worth reading.</summary>
        private static void ReportSlowUpdateRuntime(double passMilliseconds)
        {
            if (passMilliseconds < SlowPassThresholdMilliseconds)
                return;

            var line = new System.Text.StringBuilder(256);
            line.Append("[MoonContracts.Timing] Slow MoonEscalationState.UpdateRuntime ");
            line.Append(passMilliseconds.ToString("0.00"));
            line.Append("ms (escalation=");
            line.Append(_runtimeEscalation);
            line.Append("):");
            double attributed = RuntimeSteps.AppendTo(line);

            double unattributed = passMilliseconds - attributed;
            if (unattributed >= 0.5)
            {
                line.Append(" unattributed=");
                line.Append(unattributed.ToString("0.00"));
                line.Append("ms");
            }

            ContractsBootstrap.Log?.LogWarning(line.ToString());
        }

        /// <summary>
        /// The sustained half of the same recorder: a pass can stay under the slow threshold yet
        /// cost a millisecond or two per frame for whole windows, so the per-pass line never names
        /// the owner. Every pass adds its
        /// steps into fixed window slots; every <see cref="RuntimeWindowSeconds"/> a window whose
        /// average reached <see cref="RuntimeWindowReportMillisecondsPerFrame"/> prints one Warning
        /// line naming each step's ms per frame. Steps nest (a branch and its sub-steps both show),
        /// so the figures are inclusive and do not sum. Nothing allocates unless the line prints.
        /// </summary>
        private const float RuntimeWindowSeconds = 10f;
        internal const double RuntimeWindowReportMillisecondsPerFrame = 0.15;
        private const int MaxWindowSteps = 96;
        private static readonly string[] _windowStepNames = new string[MaxWindowSteps];
        private static readonly double[] _windowStepMilliseconds = new double[MaxWindowSteps];
        private static readonly double[] _windowStepMaxMilliseconds = new double[MaxWindowSteps];
        private static int _windowStepCount;
        private static int _windowFrames;
        private static double _windowMilliseconds, _windowMaxMilliseconds;
        private static float _windowStartedAt = -1f;

        /// <summary>The same window split by escalation kind. Each pass adds its total to its
        /// kind's slot (fixed arrays, nothing allocates per frame); at the window edge a kind whose
        /// passes averaged over <see cref="SustainedRuntimeReportMillisecondsPerFrame"/> prints one Info
        /// line, so a steady few milliseconds is named by owner long before the 25 ms Slow line.</summary>
        internal const double SustainedRuntimeReportMillisecondsPerFrame = 0.5;
        private static readonly string[] SustainedKindNames = { "None", "Stranger", "Congregation", "Blacksite" };
        private static readonly int[] _sustainedFrames = new int[4];
        private static readonly double[] _sustainedMilliseconds = new double[4];
        private static readonly double[] _sustainedMaxMilliseconds = new double[4];

        private static void AccumulateRuntimeWindow(double passMilliseconds)
        {
            float now = Time.realtimeSinceStartup;
            if (_windowStartedAt < 0f)
                _windowStartedAt = now;
            _windowFrames++;
            _windowMilliseconds += passMilliseconds;
            if (passMilliseconds > _windowMaxMilliseconds)
                _windowMaxMilliseconds = passMilliseconds;
            int kind = SustainedKind(_runtimeEscalation);
            _sustainedFrames[kind]++;
            _sustainedMilliseconds[kind] += passMilliseconds;
            if (passMilliseconds > _sustainedMaxMilliseconds[kind])
                _sustainedMaxMilliseconds[kind] = passMilliseconds;
            for (int i = 0; i < RuntimeSteps.Count; i++)
                AddWindowStep(RuntimeSteps.Name(i), RuntimeSteps.Milliseconds(i));
            if (now - _windowStartedAt < RuntimeWindowSeconds)
                return;

            ReportRuntimeWindow(now - _windowStartedAt);
            ReportSustainedRuntime();
            _windowStartedAt = now;
            _windowFrames = 0;
            _windowMilliseconds = _windowMaxMilliseconds = 0.0;
            _windowStepCount = 0;
        }

        // Unrolled is a round with no escalation yet, so it shares None's slot.
        private static int SustainedKind(RuntimeEscalationKind kind)
        {
            switch (kind)
            {
                case RuntimeEscalationKind.Stranger: return 1;
                case RuntimeEscalationKind.Congregation: return 2;
                case RuntimeEscalationKind.BlacksiteRetrieval: return 3;
                default: return 0;
            }
        }

        private static void ReportSustainedRuntime()
        {
            for (int kind = 0; kind < _sustainedFrames.Length; kind++)
            {
                int frames = _sustainedFrames[kind];
                if (frames > 0 && _sustainedMilliseconds[kind] / frames > SustainedRuntimeReportMillisecondsPerFrame)
                    ContractsBootstrap.Log?.LogInfo(
                        $"[MoonContracts.Timing] sustained MoonEscalationState.UpdateRuntime kind={SustainedKindNames[kind]} " +
                        $"avg={_sustainedMilliseconds[kind] / frames:0.00} ms/f max={_sustainedMaxMilliseconds[kind]:0.00} over {frames} frames");
                _sustainedFrames[kind] = 0;
                _sustainedMilliseconds[kind] = _sustainedMaxMilliseconds[kind] = 0.0;
            }
        }

        private static void AddWindowStep(string name, double milliseconds)
        {
            for (int i = 0; i < _windowStepCount; i++)
            {
                if (!string.Equals(_windowStepNames[i], name))
                    continue;
                _windowStepMilliseconds[i] += milliseconds;
                if (milliseconds > _windowStepMaxMilliseconds[i])
                    _windowStepMaxMilliseconds[i] = milliseconds;
                return;
            }
            if (_windowStepCount >= MaxWindowSteps)
                return;
            _windowStepNames[_windowStepCount] = name;
            _windowStepMilliseconds[_windowStepCount] = milliseconds;
            _windowStepMaxMilliseconds[_windowStepCount] = milliseconds;
            _windowStepCount++;
        }

        private static void ReportRuntimeWindow(float seconds)
        {
            if (_windowFrames == 0)
                return;
            double perFrame = _windowMilliseconds / _windowFrames;
            if (perFrame < RuntimeWindowReportMillisecondsPerFrame)
                return;

            var line = new System.Text.StringBuilder(512);
            line.Append("[MoonContracts.Timing] MoonEscalationState.UpdateRuntime window ");
            line.Append(seconds.ToString("0.0"));
            line.Append("s over ");
            line.Append(_windowFrames);
            line.Append(" frame(s): ");
            line.Append(perFrame.ToString("0.000"));
            line.Append("ms/f, max ");
            line.Append(_windowMaxMilliseconds.ToString("0.00"));
            line.Append("ms (escalation=");
            line.Append(_runtimeEscalation);
            line.Append("); inclusive, do not sum:");
            for (int i = 0; i < _windowStepCount; i++)
            {
                double stepPerFrame = _windowStepMilliseconds[i] / _windowFrames;
                if (stepPerFrame < 0.005)
                    continue;
                line.Append(' ');
                line.Append(_windowStepNames[i]);
                line.Append('=');
                line.Append(stepPerFrame.ToString("0.000"));
                line.Append("ms/f(max ");
                line.Append(_windowStepMaxMilliseconds[i].ToString("0.00"));
                line.Append(')');
            }
            ContractsBootstrap.Log?.LogWarning(line.ToString());
        }

        /// <summary>
        /// One MonoBehaviour Update that runs outside <see cref="UpdateRuntime"/> (the
        /// Blacksite ship's and mission's), timed as a pass on the same step arrays: its
        /// MoonContractTimingScope sub-steps collect here, and a pass at or over the threshold prints
        /// <c>Slow &lt;Type&gt;.Update &lt;ms&gt;ms: &lt;sub-steps&gt;</c> at Warning, whatever
        /// Performance Timing Logging says. Every step is a sub-step and they may nest, so the line
        /// has no unattributed figure. Unity never runs one Update inside another or inside
        /// UpdateRuntime, so two passes never share the arrays at once.
        /// </summary>
        internal readonly struct UpdateTiming : IDisposable
        {
            private readonly string _owner;
            private readonly long _startTicks;
            private readonly MoonContractTimingScope.Collection _collection;

            internal UpdateTiming(string owner)
            {
                RuntimeSteps.Clear();
                _collection = new MoonContractTimingScope.Collection(RuntimeSteps.Recorder);
                _owner = owner;
                _startTicks = MoonContractStepRecorder.Timestamp();
            }

            public void Dispose()
            {
                double passMilliseconds = MoonContractStepRecorder.ElapsedMilliseconds(_startTicks);
                _collection.Dispose();
                if (passMilliseconds < SlowPassThresholdMilliseconds)
                    return;

                var line = new System.Text.StringBuilder(256);
                line.Append("[MoonContracts.Timing] Slow ");
                line.Append(_owner);
                line.Append(' ');
                line.Append(passMilliseconds.ToString("0.00"));
                line.Append("ms:");
                RuntimeSteps.AppendTo(line);
                ContractsBootstrap.Log?.LogWarning(line.ToString());
            }
        }
    }
}
