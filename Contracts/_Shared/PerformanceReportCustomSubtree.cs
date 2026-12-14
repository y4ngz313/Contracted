using System;
using UnityEngine;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1523 (H3). What the performance report's hierarchy walks treat as not vanilla: Contracted's
    /// own ledger row, with everything under it, and any subtree a Y4NGZ plugin named with the
    /// <c>Y4NGZ_</c> prefix, such as a HUD theme's round-end frame under <c>EndgameStats/BGBoxes</c> or
    /// its footer cells under the quota and grade texts. The panel search, the bottom-row hide pass and
    /// the hierarchy dump skip these, so the row measures and hides the same vanilla objects whether or
    /// not a theme decorates the report (the surface-sprite lookups already skip both prefixes).
    ///
    /// <para>Only <see cref="Transform"/> names and parents, so the headless fixture drives it.</para>
    /// </summary>
    internal static class PerformanceReportCustomSubtree
    {
        /// <summary>The ledger row Contracted builds under the report.</summary>
        internal const string RowName = "LGU_ContractPerformanceQuotaSummaryRow";

        /// <summary>The name prefix every Y4NGZ plugin gives the objects it adds to a vanilla view.</summary>
        internal const string ModObjectPrefix = "Y4NGZ_";

        /// <summary>True for the ledger row's own name and for any <see cref="ModObjectPrefix"/> name.</summary>
        internal static bool IsCustomName(string name)
        {
            return name != null
                && (string.Equals(name, RowName, StringComparison.Ordinal)
                    || name.StartsWith(ModObjectPrefix, StringComparison.Ordinal));
        }

        /// <summary>True when <paramref name="transform"/> or one of its ancestors has a custom name.</summary>
        internal static bool Contains(Transform transform)
        {
            for (Transform current = transform; current != null; current = current.parent)
            {
                if (IsCustomName(current.name))
                    return true;
            }

            return false;
        }
    }
}
