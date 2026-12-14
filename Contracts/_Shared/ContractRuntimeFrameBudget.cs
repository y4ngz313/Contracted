namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1433 S3: one frame's measured spend across the contract runtime work, so a deferrable heavy
    /// step waits for a frame with headroom. The runtime passes charge what they measured; a step
    /// that can wait asks a <see cref="ContractFrameDeferral"/> before it starts. Nothing is skipped:
    /// a refused step runs on a later frame with the same inputs.
    ///
    /// Pure BCL and free of UnityEngine, so the regression suites link and pin it. Single-threaded:
    /// every caller is the RoundManager.Update postfix chain on the Unity main thread.
    /// </summary>
    internal sealed class ContractRuntimeFrameBudget
    {
        /// <summary>The 2 ms slice the Stranger spawn cache (MoonEscalationState) and the ritual placement already use.</summary>
        internal const double FrameBudgetMilliseconds = 2.0;

        /// <summary>A step refused this many frames runs on the next one regardless: deferred, never starved.</summary>
        internal const int MaxDeferredFrames = 3;

        internal static readonly ContractRuntimeFrameBudget Shared = new ContractRuntimeFrameBudget();

        private int _frame;
        private double _spent;

        /// <summary>Adds a measured spend to <paramref name="frame"/>; a new frame starts from zero.</summary>
        internal void Charge(int frame, double milliseconds)
        {
            if (frame != _frame)
            {
                _frame = frame;
                _spent = 0.0;
            }
            if (milliseconds > 0.0)
                _spent += milliseconds;
        }

        /// <summary>What <paramref name="frame"/> has spent so far; 0 for a frame nothing charged.</summary>
        internal double Spent(int frame) => frame == _frame ? _spent : 0.0;

        internal bool HasHeadroom(int frame) => Spent(frame) < FrameBudgetMilliseconds;

        internal static double ElapsedMilliseconds(long startTimestamp)
            => (System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp) * 1000.0
               / System.Diagnostics.Stopwatch.Frequency;
    }

    /// <summary>#1433 S3: one deferrable step's claim on frames.</summary>
    internal sealed class ContractFrameDeferral
    {
        private int _deferredFrames;
        private int _lastRefusedFrame;

        /// <summary>Distinct frames the step has been refused since it last ran.</summary>
        internal int DeferredFrames => _deferredFrames;

        /// <summary>
        /// True = run now: the frame has headroom, or the step was already refused
        /// <see cref="ContractRuntimeFrameBudget.MaxDeferredFrames"/> distinct frames; either way the
        /// count resets. False = defer; each distinct refused frame counts once.
        /// </summary>
        internal bool TryRun(ContractRuntimeFrameBudget budget, int frame)
        {
            if (budget.HasHeadroom(frame) || _deferredFrames >= ContractRuntimeFrameBudget.MaxDeferredFrames)
            {
                _deferredFrames = 0;
                return true;
            }
            if (_deferredFrames == 0 || frame != _lastRefusedFrame)
            {
                _lastRefusedFrame = frame;
                _deferredFrames++;
            }
            return false;
        }

        internal void Reset() => _deferredFrames = 0;
    }
}
