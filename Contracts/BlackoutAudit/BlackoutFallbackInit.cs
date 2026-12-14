using System.Collections;
using System.Collections.Generic;
using DunGen;
using UnityEngine;
using Y4NGZCompany.Facility.Interior.Placement;

namespace Y4NGZCompany.Contracts.BlackoutAudit
{
    /// <summary>
    /// #1514: the host's fallback breaker placement as persistent state, pumped one budgeted step
    /// per Blackout tick by MoonContractState instead of running every planner attempt in one
    /// frame. The inputs are frozen when the fixture build lands: the ordered breaker list
    /// (vanilla boxes farthest from the main entrance first, then each spawn appended in attempt
    /// order), the zone target and the vanilla count. One planner enumerator runs at a time, so
    /// candidates are never evaluated in parallel and spawns land in the original attempt order.
    /// Every breaker this placement spawned and every volume it claimed stays listed here until
    /// the zone commit takes them over or a cancel destroys and releases them.
    /// </summary>
    internal sealed class BlackoutFallbackInit
    {
        internal enum Step
        {
            Prefab,
            Markers,
            Setup,
            Plan,
            Mount,
            Spawn,
            Commit
        }

        internal readonly List<BreakerBox> Breakers;
        internal readonly int TargetCount;
        internal readonly int VanillaBreakerCount;
        internal readonly List<string> ReservationKeys = new List<string>(3);

        internal Step Next = Step.Prefab;
        internal GameObject Prefab;
        internal BreakerBox MountTemplate;
        internal HashSet<Tile> ExcludedTiles;
        internal int Attempts;
        internal int Attempt;
        internal int Spawned;

        internal IEnumerator Planner;
        internal bool PlanOk;
        internal InteriorPlacementPlan Plan;
        internal int PlannerUnit;
        internal BlackoutInitTiming.Mark PlannerUnitStart;
        internal BlackoutBreakerRuntimeMountPose MountPose;

        internal BlackoutFallbackInit(List<BreakerBox> breakers, int targetCount)
        {
            Breakers = breakers;
            TargetCount = targetCount;
            VanillaBreakerCount = breakers.Count;
        }

        /// <summary>Breakers this placement spawned, or volumes it holds, that only it knows about.</summary>
        internal bool OwnsWorldObjects => Breakers.Count > VanillaBreakerCount || ReservationKeys.Count > 0;

        internal void BeginPlan(IEnumerator planner)
        {
            Planner = planner;
            PlanOk = false;
            Plan = null;
            PlannerUnit = 0;
        }

        /// <summary>The planner's completion callback; it runs inside the MoveNext that finishes the plan.</summary>
        internal void CompletePlan(bool ok, InteriorPlacementPlan plan)
        {
            PlanOk = ok;
            Plan = plan;
        }
    }
}
