using System;
using System.Diagnostics;
using System.Text;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Contracts.BlackoutAudit
{
    /// <summary>
    /// #1514: the Blackout Audit zone init, metered per frame. A slice is everything the init spent
    /// in one frame, summed over every caller that pumped it (the Blackout tick, the HUD objectives,
    /// the CCTV markers), so a second caller in the same frame cannot open a second budget. The
    /// host's fallback placement asks <see cref="HasSliceBudget"/> before each step. Every step is
    /// also handed to the current <see cref="MoonContractTimingScope"/> recorder as a
    /// BlackoutAudit.Init.* phase, so inside the contract runtime pass it joins that pass's
    /// sub-step line and prints only when and where the pass reports. Named phase timers, the
    /// worst slice no garbage collection advanced in, and every step that ran longer than
    /// <see cref="SlowMilliseconds"/> (a step the budget cannot split) make up the summary line
    /// <see cref="End"/> returns for an over-budget init.
    /// Pure BCL; single-threaded (the RoundManager.Update postfix chain on the main thread).
    /// </summary>
    internal sealed class BlackoutInitTiming
    {
        /// <summary>The per-frame budget the host's fallback placement is pumped against.</summary>
        internal const double SliceBudgetMilliseconds = 3.0;

        /// <summary>The ceiling for a slice no garbage collection advanced in, and for one indivisible step.</summary>
        internal const double SlowMilliseconds = 4.0;

        private const int MaxNamedSlowSteps = 8;

        /// <summary>The init's timers. PlannerPrepare is an attempt's plan preparation plus its first
        /// scored tile; Planner is every later planner unit (tile scans of any tier, selection,
        /// recovery), because Core's yield check does not say which one it follows.</summary>
        internal enum Phase
        {
            Fixtures,
            Discover,
            PlannerPrepare,
            Planner,
            MountSpawn,
            GraphAssign,
            Power
        }

        private static readonly string[] PhaseNames =
        {
            "fixtures",
            "discover",
            "plannerPrepare",
            "planner",
            "mountSpawn",
            "graphAssign",
            "power"
        };

        private static readonly string[] SubStepNames =
        {
            "BlackoutAudit.Init.Fixtures",
            "BlackoutAudit.Init.Discover",
            "BlackoutAudit.Init.PlannerPrepare",
            "BlackoutAudit.Init.Planner",
            "BlackoutAudit.Init.MountSpawn",
            "BlackoutAudit.Init.GraphAssign",
            "BlackoutAudit.Init.Power"
        };

        internal readonly struct Mark
        {
            internal readonly long Ticks;
            internal readonly int Collections;

            internal Mark(long ticks, int collections)
            {
                Ticks = ticks;
                Collections = collections;
            }
        }

        internal static Mark Now() => new Mark(Stopwatch.GetTimestamp(), GC.CollectionCount(0));

        private readonly double[] _phaseMilliseconds = new double[PhaseNames.Length];
        private readonly StringBuilder _slowStepNames = new StringBuilder(192);
        private bool _active;
        private int _firstFrame;
        private int _lastSliceFrame;
        private int _slices;
        private int _gcSlices;
        private double _totalMilliseconds;
        private double _worstNonGcMilliseconds;
        private int _slowSteps;
        private bool _slowStepOutsideCollection;
        private int _planAttempts;
        private int _fallbackSpawns;

        private int _sliceFrame = int.MinValue;
        private int _lastWorkFrame = int.MinValue;
        private double _sliceMilliseconds;
        private bool _sliceCollected;
        private bool _sliceHasWork;
        private bool _callOpen;
        private Mark _callStart;

        /// <summary>True once any init step ran in <paramref name="frame"/> (including after <see cref="End"/>
        /// closed the report on the commit frame, so deferred post-commit work starts on <c>frame + 1</c>).</summary>
        internal bool HasWorkInFrame(int frame) => (_sliceHasWork && _sliceFrame == frame) || _lastWorkFrame == frame;

        internal bool HasSliceBudget => SliceMilliseconds < SliceBudgetMilliseconds;

        private double SliceMilliseconds => _sliceMilliseconds
            + (_callOpen ? ContractRuntimeFrameBudget.ElapsedMilliseconds(_callStart.Ticks) : 0.0);

        /// <summary>Starts the report for a new init. Slice accounting carries on regardless: it is
        /// what the budget reads, whether or not a report is being collected.</summary>
        internal void Begin(int frame)
        {
            Array.Clear(_phaseMilliseconds, 0, _phaseMilliseconds.Length);
            _slowStepNames.Clear();
            _active = true;
            _firstFrame = frame;
            _lastSliceFrame = frame;
            _slices = 0;
            _gcSlices = 0;
            _totalMilliseconds = 0.0;
            _worstNonGcMilliseconds = 0.0;
            _slowSteps = 0;
            _slowStepOutsideCollection = false;
            _planAttempts = 0;
            _fallbackSpawns = 0;
        }

        /// <summary>Opens one caller's pass; the first pass of a new frame closes the previous slice.</summary>
        internal void OpenCall(int frame)
        {
            if (frame != _sliceFrame)
            {
                CloseSlice();
                _sliceFrame = frame;
                _sliceMilliseconds = 0.0;
                _sliceCollected = false;
                _sliceHasWork = false;
            }

            _callStart = Now();
            _callOpen = true;
        }

        internal void CloseCall()
        {
            if (!_callOpen)
                return;

            _callOpen = false;
            _sliceMilliseconds += ContractRuntimeFrameBudget.ElapsedMilliseconds(_callStart.Ticks);
            if (GC.CollectionCount(0) != _callStart.Collections)
                _sliceCollected = true;
        }

        /// <summary>Charges one indivisible step to <paramref name="phase"/> and returns the mark it
        /// ended on, so back-to-back steps share their boundary. <paramref name="attempt"/> is the
        /// zero-based planner attempt the step belongs to, or -1.</summary>
        internal Mark Step(Phase phase, string name, int attempt, Mark start)
        {
            double milliseconds = ContractRuntimeFrameBudget.ElapsedMilliseconds(start.Ticks);
            Mark end = Now();
            _sliceHasWork = true;
            _lastWorkFrame = _sliceFrame;
            MoonContractTimingScope.Record(SubStepNames[(int)phase], start.Ticks);
            if (_active)
            {
                _phaseMilliseconds[(int)phase] += milliseconds;
                if (milliseconds > SlowMilliseconds)
                    NoteSlowStep(name, attempt, milliseconds, end.Collections != start.Collections);
            }

            return end;
        }

        /// <summary>Marks <paramref name="frame"/> as having run un-metered zone commit work (such as a client
        /// snapshot rebuild) so deferred post-commit attachments start on <c>frame + 1</c>.</summary>
        internal void NoteWorkInFrame(int frame)
        {
            _lastWorkFrame = frame;
        }

        /// <summary>Clears all active and per-frame slice state at round reset.</summary>
        internal void Reset()
        {
            _active = false;
            _callOpen = false;
            _sliceFrame = int.MinValue;
            _lastWorkFrame = int.MinValue;
            _sliceMilliseconds = 0.0;
            _sliceCollected = false;
            _sliceHasWork = false;
        }

        internal void NotePlanAttempt()
        {
            _planAttempts++;
        }

        internal void NoteFallbackSpawns(int count)
        {
            _fallbackSpawns += count;
        }

        /// <summary>Ends the report. Returns its summary line when the init ran over budget - a
        /// slice no garbage collection advanced in, or a step that overlapped none, past
        /// <see cref="SlowMilliseconds"/> - and null otherwise or when no init was being reported:
        /// an init within budget has already put its cost on the pass's sub-step line.</summary>
        internal string End(string outcome, string role)
        {
            if (!_active)
            {
                _callOpen = false;
                _sliceHasWork = false;
                _sliceMilliseconds = 0.0;
                _sliceCollected = false;
                return null;
            }

            CloseSlice();
            _active = false;
            _callOpen = false;
            _sliceHasWork = false;
            _sliceMilliseconds = 0.0;
            _sliceCollected = false;
            if (_worstNonGcMilliseconds <= SlowMilliseconds && !_slowStepOutsideCollection)
                return null;

            var line = new StringBuilder(512);
            line.Append("[MoonContracts.Timing] Blackout Audit init ").Append(outcome)
                .Append(" role=").Append(role)
                .Append(": ").Append(_slices).Append(" slice(s) over ")
                .Append(_lastSliceFrame - _firstFrame + 1).Append(" frame(s), total=")
                .Append(_totalMilliseconds.ToString("0.00")).Append("ms, worstNonGcSlice=")
                .Append(_worstNonGcMilliseconds.ToString("0.00")).Append("ms (budget ")
                .Append(SliceBudgetMilliseconds.ToString("0.0")).Append("ms), gcSlices=")
                .Append(_gcSlices).Append(';');
            for (int i = 0; i < PhaseNames.Length; i++)
            {
                line.Append(' ').Append(PhaseNames[i]).Append('=')
                    .Append(_phaseMilliseconds[i].ToString("0.00")).Append("ms");
            }

            line.Append("; planAttempts=").Append(_planAttempts)
                .Append(" fallbackSpawned=").Append(_fallbackSpawns)
                .Append("; steps>").Append(SlowMilliseconds.ToString("0")).Append("ms=");
            if (_slowSteps == 0)
            {
                line.Append("none");
            }
            else
            {
                line.Append(_slowStepNames);
                if (_slowSteps > MaxNamedSlowSteps)
                    line.Append(" (+").Append(_slowSteps - MaxNamedSlowSteps).Append(" more)");
            }

            return line.Append('.').ToString();
        }

        private void CloseSlice()
        {
            if (!_active || !_sliceHasWork)
                return;

            double slice = SliceMilliseconds;
            bool collected = _sliceCollected
                || (_callOpen && GC.CollectionCount(0) != _callStart.Collections);
            _slices++;
            _totalMilliseconds += slice;
            _lastSliceFrame = _sliceFrame;
            _sliceHasWork = false;
            if (collected)
                _gcSlices++;
            else if (slice > _worstNonGcMilliseconds)
                _worstNonGcMilliseconds = slice;
        }

        private void NoteSlowStep(string name, int attempt, double milliseconds, bool collected)
        {
            _slowSteps++;
            if (!collected)
                _slowStepOutsideCollection = true;
            if (_slowSteps > MaxNamedSlowSteps)
                return;

            if (_slowStepNames.Length > 0)
                _slowStepNames.Append(", ");
            _slowStepNames.Append(name);
            if (attempt >= 0)
                _slowStepNames.Append('#').Append(attempt + 1);
            _slowStepNames.Append('=').Append(milliseconds.ToString("0.00")).Append("ms");
            if (collected)
                _slowStepNames.Append("(gc)");
        }
    }
}
