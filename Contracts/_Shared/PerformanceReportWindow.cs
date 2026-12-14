namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1433 S14: the round-end report's window and the part-built assembly it holds across
    /// frames. Open from a report's first apply attempt until it is applied or its retry ends,
    /// so the timing line covers every attempt and the sprite prewarm stays out.
    ///
    /// <para>The retry coroutine closes the window from its finally, but that coroutine lives on
    /// the HUD: a disconnect or scene unload that destroys the HUD mid-report never reaches that
    /// finally. <see cref="Abandon"/> is the lifecycle paths' teardown for exactly that case;
    /// without it the abandoned window held off every later prewarm for the rest of the
    /// session.</para>
    ///
    /// <para>Pure BCL: PerformanceReportRegression links this file and drives the same window and
    /// warmup production uses.</para>
    /// </summary>
    internal sealed class PerformanceReportWindow<TAssembly> where TAssembly : class
    {
        private readonly PerformanceReportSpriteWarmup _warmup;

        internal PerformanceReportWindow(PerformanceReportSpriteWarmup warmup)
        {
            _warmup = warmup;
        }

        internal bool IsOpen { get; private set; }

        /// <summary>The report being assembled over several frames, or null.</summary>
        internal TAssembly Assembly { get; private set; }

        /// <summary>A report is being applied or assembled; the sprite prewarm stays out.</summary>
        internal bool IsActive => IsOpen || Assembly != null;

        /// <summary>A report's apply attempt. True when this call opened the window.</summary>
        internal bool Open()
        {
            if (IsOpen)
                return false;

            IsOpen = true;
            _warmup.BeginReportWindow();
            return true;
        }

        /// <summary>The report's apply attempts are over, applied or not.</summary>
        internal void Close()
        {
            if (!IsOpen)
                return;

            IsOpen = false;
            _warmup.EndReportWindow();
        }

        internal void Hold(TAssembly assembly)
        {
            Assembly = assembly;
        }

        /// <summary>Stops holding the assembly and returns it (null when none was held).</summary>
        internal TAssembly Release()
        {
            TAssembly assembly = Assembly;
            Assembly = null;
            return assembly;
        }

        /// <summary>
        /// Lifecycle teardown for a report no retry will ever close: releases the part-built
        /// assembly to the caller, which destroys what it built, and closes the window. Safe to
        /// call repeatedly; a second call returns null and changes nothing.
        /// </summary>
        internal TAssembly Abandon()
        {
            TAssembly assembly = Release();
            Close();
            return assembly;
        }
    }
}
