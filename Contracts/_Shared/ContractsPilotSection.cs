using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using UnityEngine;
using Y4NGZCompany.Core.Pilot;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The <c>contracts</c> section of the Y4NGZDebugTools pilot bus <c>status</c> reply:
    /// the current moon contract, its objective rows and its objective
    /// markers as this peer already derives them, read-only.
    ///
    /// Shape: <c>{isHost, resolved, live, contract: null | {id, name, display}, complete, failed,
    /// summary: {complete, total}, objectives: [{key, text, kind, complete, total, done, failed}],
    /// markers: [{key, label, pos, radius, area, complete}], round: null | {inShipPhase, landed,
    /// leaving}}</c>. <c>contract</c> is null on a no-contract (Salvage) round.
    ///
    /// <c>live</c> says whether the objective and marker reads ran. They run only inside a landed
    /// round (<c>shipHasLanded &amp;&amp; !inShipPhase</c>), the window in which the HUD card polls
    /// them (the reveal at the end of StartOfRoundPatches.WrapWithContractHUD → ContractHUDManager.ShowContract, then
    /// RenderLivePanel). Outside it <c>objectives</c> and <c>markers</c> are empty, the summary is
    /// zero and <c>complete</c>/<c>failed</c> are false. The reads are not passive before landing:
    /// BlackoutAudit's objective builder disables the contract for the round when no interior is
    /// built, so they run only on request inside a landed round.
    ///
    /// No key is host-only: every peer derives its objective rows and markers locally from the
    /// replicated assignment, which is why the HUD reads the same calls on clients. A client
    /// reads <c>resolved: false</c> until the host's assignment snapshot covers the current moon.
    /// </summary>
    internal static class ContractsPilotSection
    {
        private const string SectionName = "contracts";

        /// <summary>
        /// Registers the section, or logs at debug level and does nothing when the installed
        /// Y4NGZCore predates <c>PilotState</c>.
        /// </summary>
        internal static void TryRegister(ManualLogSource log)
        {
            try
            {
                RegisterCore();
            }
            catch (Exception e) when (e is TypeLoadException || e is MissingMethodException
                || e is MissingMemberException || e is System.IO.FileNotFoundException)
            {
                log.LogDebug("PilotState unavailable (older Y4NGZCore): " + e.GetType().Name);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RegisterCore()
        {
            PilotState.Register(SectionName, Snapshot);
        }

        private static object Snapshot()
        {
            MoonContractType type = MoonContractState.GetCurrentContract();
            object contract = type == MoonContractType.None
                ? null
                : new { id = (int)type, name = type.ToString(), display = MoonContractCatalog.Get(type).DisplayName };

            // A status read must never change the game: see the class summary for why the objective
            // and marker reads wait for a landed round.
            StartOfRound start = StartOfRound.Instance;
            bool live = start != null && start.shipHasLanded && !start.inShipPhase;

            // One objective read per snapshot: the complete, failed and summary rules are folded here
            // over one copy, because every read of the current objectives rebuilds the list.
            IReadOnlyList<MoonContractObjective> rows = live
                ? MoonContractState.GetCurrentObjectives()
                : (IReadOnlyList<MoonContractObjective>)Array.Empty<MoonContractObjective>();
            var objectives = new List<object>(rows.Count);
            bool complete = live;
            bool failed = false;
            int summaryComplete = 0;
            int summaryTotal = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                MoonContractObjective row = rows[i];
                complete &= row.IsComplete;
                failed |= row.IsFailed;
                int total = Mathf.Max(1, row.Total);
                summaryTotal += total;
                summaryComplete += Mathf.Clamp(row.Complete, 0, total);
                objectives.Add(new
                {
                    key = row.Key,
                    text = row.Text,
                    kind = row.Kind,
                    complete = row.Complete,
                    total = row.Total,
                    done = row.IsComplete,
                    failed = row.IsFailed,
                });
            }

            IReadOnlyList<MoonContractObjectiveMarker> active = live
                ? MoonContractObjectiveMarkerApi.GetActiveMarkers()
                : (IReadOnlyList<MoonContractObjectiveMarker>)Array.Empty<MoonContractObjectiveMarker>();
            var markers = new List<object>(active.Count);
            for (int i = 0; i < active.Count; i++)
            {
                MoonContractObjectiveMarker marker = active[i];
                if (marker == null)
                    continue;
                markers.Add(new
                {
                    key = marker.Key,
                    label = marker.Label,
                    pos = marker.Position,
                    radius = marker.Radius,
                    area = marker.IsArea,
                    complete = marker.IsComplete,
                });
            }

            object round = start != null
                ? new { inShipPhase = start.inShipPhase, landed = start.shipHasLanded, leaving = start.shipIsLeaving }
                : null;

            return new
            {
                isHost = NetRole.IsServerOrHost(),
                resolved = MoonContractState.IsCurrentContractResolved(),
                live,
                contract,
                complete,
                failed,
                summary = new { complete = summaryComplete, total = summaryTotal },
                objectives,
                markers,
                round,
            };
        }
    }
}
