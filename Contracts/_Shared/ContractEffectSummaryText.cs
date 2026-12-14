using System.Collections.Generic;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The reward or penalty text a moon shows: each effect of its plan in order, then hazard pay on a reward,
    /// fitted to <see cref="MoonContractEffectSummarySnapshot.MaxSummaryLength"/> without cutting an item.
    /// </summary>
    internal static class ContractEffectSummaryText
    {
        /// <summary>
        /// The plan's effects (<see cref="ContractEffectText.Format(ContractEffect, ContractEffectDirection)"/>)
        /// and, on a reward with <paramref name="hazardPayPercent"/> above 0, <c>HAZARD PAY: QUOTA -{n}%</c> last;
        /// empty when there is nothing to show.
        /// </summary>
        internal static string Build(ContractEffectPlan plan, int hazardPayPercent)
        {
            bool hazardPay = plan.Direction == ContractEffectDirection.Reward && hazardPayPercent > 0;
            if (plan.IsEmpty && !hazardPay)
                return string.Empty;

            var items = new List<string>(plan.Effects.Count + 1);
            for (int i = 0; i < plan.Effects.Count; i++)
            {
                string item = ContractEffectText.Format(plan.Effects[i], plan.Direction);
                if (item.Length > 0)
                    items.Add(item);
            }
            if (hazardPay)
                items.Add("HAZARD PAY: " + ContractEffectText.Format(
                    new ContractEffect(ContractEffectKind.QuotaPercent, hazardPayPercent), ContractEffectDirection.Reward));

            return ContractEffectSummaryFit.Fit(items, MoonContractEffectSummarySnapshot.MaxSummaryLength);
        }
    }
}
