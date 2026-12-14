using System;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static readonly string[] MarkerTimingNames = new string[24];
        private static readonly double[] MarkerTimingMilliseconds = new double[24];
        private static readonly Action<string, long, bool> MarkerTimingRecorder = RecordMarkerTiming;
        private static int _markerTimingCount;
        private static float _nextMarkerTimingLogAt;

        private static void RecordMarkerTiming(string name, long start, bool subStep)
        {
            if (_markerTimingCount == MarkerTimingNames.Length)
                return;
            MarkerTimingNames[_markerTimingCount] = name;
            MarkerTimingMilliseconds[_markerTimingCount++] = ContractRuntimeFrameBudget.ElapsedMilliseconds(start);
        }

        // A marker branch at or above this always reports its children, throttle or
        // not, so a slow branch is never left without its breakdown.
        private const double MarkerBreakdownAlwaysMilliseconds = 10.0;

        private static void ReportMarkerTiming(double branchMilliseconds)
        {
            if (_markerTimingCount == 0)
                return;
            if (branchMilliseconds < MarkerBreakdownAlwaysMilliseconds
                && (branchMilliseconds < 2.0 || Time.unscaledTime < _nextMarkerTimingLogAt))
                return;
            _nextMarkerTimingLogAt = Time.unscaledTime + 5f;
            var line = new System.Text.StringBuilder("[MoonContracts.Timing]");
            for (int i = 0; i < _markerTimingCount; i++)
                line.Append(' ').Append(MarkerTimingNames[i]).Append('=')
                    .Append(MarkerTimingMilliseconds[i].ToString("0.00")).Append("ms");
            ContractsBootstrap.Log?.LogInfo(line.ToString());
        }

        // A slow pass is attributed to a named step, not to the whole
        // "MoonContractState.UpdateActiveContractMechanics". These nested steps are recorded
        // unconditionally (one timestamp read per step boundary) and are only formatted when the
        // outer harness in MoonContractRuntimePatch already decided the pass was slow.
        private const int MechanicsStepRegisterHandler = 0;
        private const int MechanicsStepProgressionHandlers = 1;
        private const int MechanicsStepRoundEndBroadcast = 2;
        private const int MechanicsStepSnapshotBroadcast = 3;
        private const int MechanicsStepContractTransition = 4;
        private const int MechanicsStepContractBranch = 5;

        private static readonly string[] MechanicsStepNames =
        {
            "TryRegisterAssignmentSnapshotHandler",
            "ContractProgressionNetwork.EnsureNetworkHandlers",
            "TickPendingRoundEndBroadcast",
            "AssignmentSnapshotBroadcast",
            "HandleRuntimeContractTransition",
            "ContractBranch",
        };

        // Sized from MechanicsStepNames so adding a step cannot silently desync the two.
        private static readonly double[] MechanicsStepMilliseconds = new double[MechanicsStepNames.Length];
        private static string _mechanicsBranchLabel;

        private static long MarkMechanicsStep(int index, long stepStart)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            MechanicsStepMilliseconds[index] =
                (now - stepStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return now;
        }

        /// <summary>Appends the per-step breakdown of the last mechanics pass. Called only from
        /// the slow-pass report, and only when this step was itself over the report threshold.</summary>
        internal static void AppendMechanicsBreakdown(System.Text.StringBuilder line, double stepThresholdMilliseconds)
        {
            for (int i = 0; i < MechanicsStepMilliseconds.Length; i++)
            {
                if (MechanicsStepMilliseconds[i] < stepThresholdMilliseconds)
                    continue;
                line.Append(' ');
                line.Append(MechanicsStepNames[i]);
                if (i == MechanicsStepContractBranch && !string.IsNullOrEmpty(_mechanicsBranchLabel))
                {
                    line.Append('(');
                    line.Append(_mechanicsBranchLabel);
                    line.Append(')');
                }
                line.Append('=');
                line.Append(MechanicsStepMilliseconds[i].ToString("0.00"));
                line.Append("ms");
            }
        }

        internal static void ClearMechanicsStepTimes()
        {
            for (int i = 0; i < MechanicsStepMilliseconds.Length; i++)
                MechanicsStepMilliseconds[i] = 0.0;
        }
    }
}
