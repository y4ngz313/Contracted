using System;
using System.Collections.Generic;
using System.Globalization;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>What the host can say about the store item a next-landing reward names.</summary>
    internal enum ContractItemLookup
    {
        /// <summary>The store cannot be read yet (no terminal, no item list). Ask again later.</summary>
        NotReady = 0,

        /// <summary>No store item has that name: the reward can never be delivered.</summary>
        Unknown = 1,

        /// <summary>A store item matches; its terminal index and display name were returned.</summary>
        Known = 2
    }

    /// <summary>
    /// Everything <see cref="ContractEffectPipeline"/> and <see cref="ContractEffectLedger"/> touch
    /// outside themselves. The shipped implementations come from
    /// <see cref="ContractEffectRuntime.Host(bool)"/> (host only); a regression harness supplies a fake.
    /// </summary>
    internal interface IContractEffectHost
    {
        /// <summary>The current quota target (<c>TimeOfDay.profitQuota</c>).</summary>
        int QuotaTarget { get; }

        /// <summary>
        /// Quotas the crew has completed (<c>TimeOfDay.timesFulfilledQuota</c>); carried as the
        /// broker grant's informational <see cref="QuotaRewardGrant.Quota"/>.
        /// </summary>
        int QuotasFulfilled { get; }

        /// <summary>The quota-target floor and ceiling (<c>QuotaOverhaulRules.ClampQuotaTarget</c>).</summary>
        int ClampQuotaTarget(int value, string reason);

        /// <summary>Writes the quota target (<c>profitQuota</c> + <c>UpdateProfitQuotaCurrentTime</c>).</summary>
        void SetQuotaTarget(int value);

        /// <summary>
        /// Takes up to <paramref name="amount"/> group credits, floored at 0;
        /// <paramref name="taken"/> is what was actually taken. False when there is no terminal to
        /// take from, and then nothing was taken (the debit stays owed).
        /// </summary>
        bool TryDebitCredits(int amount, out int taken);

        /// <summary><see cref="QuotaRewardBroker.IsProviderAvailable"/>.</summary>
        bool IsRewardProviderAvailable(string rewardKind);

        /// <summary><see cref="QuotaRewardBroker.Offer"/>.</summary>
        QuotaRewardResult OfferReward(QuotaRewardGrant grant);

        /// <summary>
        /// Finds the store item named <paramref name="targetId"/>. <paramref name="itemIndex"/>
        /// and <paramref name="label"/> are meaningful only for <see cref="ContractItemLookup.Known"/>.
        /// </summary>
        ContractItemLookup LookupItem(string targetId, out int itemIndex, out string label);

        /// <summary>
        /// Queues <paramref name="quantity"/> units of the store item at
        /// <paramref name="itemIndex"/> on the dropship, free. Host only, ship landed, dropship
        /// present; false when it could not, and then nothing was queued.
        /// </summary>
        bool TryQueueDropshipItem(int itemIndex, int quantity);

        /// <summary>
        /// Pays every connected player <paramref name="amount"/> XP through Y4NGZUpgrades; false when
        /// Upgrades cannot pay reward XP now or no copy went out.
        /// </summary>
        bool AwardRewardXp(string actionId, int amount);
    }

    /// <summary>
    /// One effect a contract still owes: kept in the host's
    /// <see cref="ContractEffectLedger"/> until it is paid or refused. Every string member is
    /// non-null, including on <c>default</c>.
    /// </summary>
    internal readonly struct ContractEffectLedgerEntry
    {
        private readonly string _actionId;

        internal ContractEffectLedgerEntry(
            string actionId,
            ContractEffectDirection direction,
            ContractEffect effect,
            int quota)
        {
            _actionId = (actionId ?? string.Empty).Trim();
            Direction = direction;
            Effect = effect;
            Quota = quota;
        }

        /// <summary>
        /// The save-persisted identity of this payout, <c>{prefix}:{index}</c>; the broker
        /// grant's <see cref="QuotaRewardGrant.ActionId"/>.
        /// </summary>
        internal string ActionId => _actionId ?? string.Empty;

        internal ContractEffectDirection Direction { get; }

        /// <summary>The effect as planned (an item carries the store's label when it was known).</summary>
        internal ContractEffect Effect { get; }

        /// <summary>Quotas completed when the effect was owed; the grant's informational Quota.</summary>
        internal int Quota { get; }
    }

    /// <summary>The outcome of one <see cref="ContractEffectPipeline.Apply"/> call.</summary>
    internal sealed class ContractEffectApplication
    {
        internal ContractEffectApplication(
            ContractEffectReceipt[] receipts,
            string[] actionIds,
            ContractEffectLedgerEntry[] owed,
            int quotaReduced,
            int quotaIncreased,
            int directivePercent,
            int quotaAfter)
        {
            Receipts = receipts ?? Array.Empty<ContractEffectReceipt>();
            ActionIds = actionIds ?? Array.Empty<string>();
            Owed = owed ?? Array.Empty<ContractEffectLedgerEntry>();
            QuotaReduced = quotaReduced;
            QuotaIncreased = quotaIncreased;
            DirectivePercent = directivePercent;
            QuotaAfter = quotaAfter;
        }

        /// <summary>
        /// One receipt per planned effect, in plan order. <see cref="RejectOwed"/> may still turn
        /// an Owed one Rejected when the ledger cannot keep it.
        /// </summary>
        internal ContractEffectReceipt[] Receipts { get; }

        /// <summary>The action id of each receipt, index for index, for logs.</summary>
        internal string[] ActionIds { get; }

        /// <summary>
        /// The effects the plan could not pay on the spot, for the host ledger
        /// (<see cref="ContractEffectLedger.Keep"/>). Not trimmed when the ledger refuses one:
        /// the receipts say what was kept.
        /// </summary>
        internal ContractEffectLedgerEntry[] Owed { get; }

        /// <summary>Credits the quota target actually moved down, summed over the quota effects.</summary>
        internal int QuotaReduced { get; }

        /// <summary>Credits the quota target actually moved up, summed over the quota effects.</summary>
        internal int QuotaIncreased { get; }

        /// <summary>The applied quota_percent amounts, summed and rounded.</summary>
        internal int DirectivePercent { get; }

        /// <summary>The quota target after every effect.</summary>
        internal int QuotaAfter { get; }

        /// <summary>
        /// The owed effect <paramref name="actionId"/> can never be paid (the ledger refused it):
        /// its Owed receipt turns Rejected, so every later reader of this application says so.
        /// False when no Owed receipt has that action id.
        /// </summary>
        internal bool RejectOwed(string actionId)
        {
            for (int i = 0; i < ActionIds.Length && i < Receipts.Length; i++)
            {
                if (!string.Equals(ActionIds[i], actionId, StringComparison.Ordinal)
                    || Receipts[i].Status != ContractEffectStatus.Owed)
                    continue;

                Receipts[i] = ContractEffectReceipt.Rejected(Receipts[i].Planned, Receipts[i].Direction);
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Applies a contract's reward or penalty plan: every effect in plan order, each
    /// on the state the earlier ones left (a second quota_percent takes its share of the already
    /// reduced quota). Host only; the caller latches (see <see cref="ContractEffectSettlement"/>).
    /// </summary>
    internal static class ContractEffectPipeline
    {
        private const string RewardReason = "contract reward";
        private const string PenaltyReason = "contract penalty";

        internal static ContractEffectApplication Apply(
            ContractEffectPlan plan,
            bool quotaEnabled,
            string actionPrefix,
            IContractEffectHost host)
        {
            if (host == null)
                throw new ArgumentNullException(nameof(host));

            IReadOnlyList<ContractEffect> effects = plan != null ? plan.Effects : Array.Empty<ContractEffect>();
            ContractEffectDirection direction = plan != null ? plan.Direction : ContractEffectDirection.Reward;
            var receipts = new ContractEffectReceipt[effects.Count];
            var actionIds = new string[effects.Count];
            var owed = new List<ContractEffectLedgerEntry>();
            var totals = new QuotaTotals();

            for (int i = 0; i < effects.Count; i++)
            {
                string actionId = ActionId(actionPrefix, i);
                actionIds[i] = actionId;
                receipts[i] = ApplyOne(effects[i], direction, quotaEnabled, actionId, host, owed, ref totals);
            }

            return new ContractEffectApplication(
                receipts,
                actionIds,
                owed.ToArray(),
                ToInt(totals.Reduced),
                ToInt(totals.Increased),
                (int)Math.Round(totals.DirectivePercent, MidpointRounding.AwayFromZero),
                host.QuotaTarget);
        }

        /// <summary>The action id of effect <paramref name="index"/>: <c>{prefix}:{index}</c>.</summary>
        internal static string ActionId(string actionPrefix, int index) =>
            (actionPrefix ?? string.Empty) + ":" + index.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Credits, quota_flat, xp and item quantities are whole numbers: the amount rounded toward
        /// zero, which must be at least 1 (the credits provider never pays a fraction either).
        /// </summary>
        internal static bool TryWholeAmount(double amount, out int whole)
        {
            double truncated = Math.Truncate(amount);
            if (!(truncated >= 1d))
            {
                whole = 0;
                return false;
            }

            whole = truncated >= int.MaxValue ? int.MaxValue : (int)truncated;
            return true;
        }

        /// <summary>
        /// A ship upgrade answered <see cref="QuotaRewardResult.NoHeadroom"/>: Ship Systems says so
        /// only when the ship already owns it, and ownership is binary, so unlike a full purse or
        /// tank it can never turn into a grant. It is refused, never owed.
        /// </summary>
        internal static bool IsAlreadyOwned(ContractEffectKind kind, QuotaRewardResult result) =>
            kind == ContractEffectKind.ShipUpgrade && result == QuotaRewardResult.NoHeadroom;

        private static ContractEffectReceipt ApplyOne(
            ContractEffect effect,
            ContractEffectDirection direction,
            bool quotaEnabled,
            string actionId,
            IContractEffectHost host,
            List<ContractEffectLedgerEntry> owed,
            ref QuotaTotals totals)
        {
            if (!effect.IsValid)
                return ContractEffectReceipt.Rejected(effect, direction);

            bool penalty = direction == ContractEffectDirection.Penalty;
            if (penalty && !ContractEffectKinds.PenaltyAccepts(effect.Kind))
                return ContractEffectReceipt.Rejected(effect, direction);

            if (ContractEffectKinds.IsQuotaEffect(effect.Kind) && !quotaEnabled)
                return ContractEffectReceipt.Suppressed(effect, direction);

            switch (effect.Kind)
            {
                case ContractEffectKind.QuotaPercent:
                    return ApplyQuotaPercent(effect, direction, host, ref totals);
                case ContractEffectKind.QuotaFlat:
                    return ApplyQuotaFlat(effect, direction, host, ref totals);
                case ContractEffectKind.Credits:
                    return penalty
                        ? DebitCredits(effect, direction, actionId, host, owed)
                        : OfferCredits(effect, direction, actionId, host, owed);
                case ContractEffectKind.ShipUpgrade:
                    return OfferUpgrade(effect, direction, actionId, host, owed);
                case ContractEffectKind.NextLandingItem:
                    return OweItem(effect, direction, actionId, host, owed);
                case ContractEffectKind.Xp:
                    return AwardXp(effect, direction, actionId, host);
                default:
                    return ContractEffectReceipt.Rejected(effect, direction);
            }
        }

        private static ContractEffectReceipt ApplyQuotaPercent(
            ContractEffect effect,
            ContractEffectDirection direction,
            IContractEffectHost host,
            ref QuotaTotals totals)
        {
            int before = host.QuotaTarget;
            long current = Math.Max(0, before);
            double percent = effect.Amount;
            long delta = current <= 0 ? 0 : Math.Max(1L, CeilingWithoutDrift(current * percent / 100d));

            long actual = MoveQuota(host, before, current, delta, direction, ref totals);
            double applied = current == 0
                ? 0d
                : actual == delta
                    ? percent
                    : Math.Round(100d * actual / current, 2, MidpointRounding.AwayFromZero);
            totals.DirectivePercent += applied;
            return ContractEffectReceipt.Applied(effect, direction, applied);
        }

        private static ContractEffectReceipt ApplyQuotaFlat(
            ContractEffect effect,
            ContractEffectDirection direction,
            IContractEffectHost host,
            ref QuotaTotals totals)
        {
            if (!TryWholeAmount(effect.Amount, out int credits))
                return ContractEffectReceipt.Rejected(effect, direction);

            int before = host.QuotaTarget;
            long current = Math.Max(0, before);
            long actual = MoveQuota(host, before, current, credits, direction, ref totals);
            return ContractEffectReceipt.Applied(effect, direction, actual);
        }

        /// <summary>
        /// Moves the quota target <paramref name="delta"/> down (reward) or up (penalty) through
        /// the clamp, and returns how far it actually moved.
        /// </summary>
        private static long MoveQuota(
            IContractEffectHost host,
            int before,
            long current,
            long delta,
            ContractEffectDirection direction,
            ref QuotaTotals totals)
        {
            bool penalty = direction == ContractEffectDirection.Penalty;
            long wanted = penalty ? current + delta : current - delta;
            int target = host.ClampQuotaTarget(ToInt(wanted), penalty ? PenaltyReason : RewardReason);
            if (target != before)
                host.SetQuotaTarget(target);

            long movement = target - current;
            if (movement < 0)
                totals.Reduced += -movement;
            else
                totals.Increased += movement;
            return Math.Abs(movement);
        }

        private static ContractEffectReceipt OfferCredits(
            ContractEffect effect,
            ContractEffectDirection direction,
            string actionId,
            IContractEffectHost host,
            List<ContractEffectLedgerEntry> owed)
        {
            if (!TryWholeAmount(effect.Amount, out int credits))
                return ContractEffectReceipt.Rejected(effect, direction);

            int quotas = host.QuotasFulfilled;
            var grant = new QuotaRewardGrant(QuotaRewardKinds.Credits, actionId, quotas, credits, false, string.Empty);
            if (QuotaRewardOutcome.Consumes(host.OfferReward(grant)))
                return ContractEffectReceipt.Applied(effect, direction, credits);

            owed.Add(new ContractEffectLedgerEntry(actionId, direction, effect, quotas));
            return ContractEffectReceipt.Owed(effect, direction);
        }

        private static ContractEffectReceipt DebitCredits(
            ContractEffect effect,
            ContractEffectDirection direction,
            string actionId,
            IContractEffectHost host,
            List<ContractEffectLedgerEntry> owed)
        {
            if (!TryWholeAmount(effect.Amount, out int credits))
                return ContractEffectReceipt.Rejected(effect, direction);

            if (host.TryDebitCredits(credits, out int taken))
                return ContractEffectReceipt.Applied(effect, direction, taken);

            owed.Add(new ContractEffectLedgerEntry(actionId, direction, effect, host.QuotasFulfilled));
            return ContractEffectReceipt.Owed(effect, direction);
        }

        private static ContractEffectReceipt OfferUpgrade(
            ContractEffect effect,
            ContractEffectDirection direction,
            string actionId,
            IContractEffectHost host,
            List<ContractEffectLedgerEntry> owed)
        {
            // No provider (Ship Systems not installed): nothing could ever pay it.
            if (!host.IsRewardProviderAvailable(QuotaRewardKinds.ShipUpgrade))
                return ContractEffectReceipt.Rejected(effect, direction);

            int quotas = host.QuotasFulfilled;
            var grant = new QuotaRewardGrant(QuotaRewardKinds.ShipUpgrade, actionId, quotas, 1d, false, effect.TargetId);
            QuotaRewardResult result = host.OfferReward(grant);
            if (QuotaRewardOutcome.Consumes(result))
                return ContractEffectReceipt.Applied(effect, direction, 1d);
            if (IsAlreadyOwned(effect.Kind, result))
                return ContractEffectReceipt.Rejected(effect, direction);

            owed.Add(new ContractEffectLedgerEntry(actionId, direction, effect, quotas));
            return ContractEffectReceipt.Owed(effect, direction);
        }

        private static ContractEffectReceipt OweItem(
            ContractEffect effect,
            ContractEffectDirection direction,
            string actionId,
            IContractEffectHost host,
            List<ContractEffectLedgerEntry> owed)
        {
            if (!TryWholeAmount(effect.Amount, out _))
                return ContractEffectReceipt.Rejected(effect, direction);

            ContractItemLookup lookup = host.LookupItem(effect.TargetId, out _, out string label);
            if (lookup == ContractItemLookup.Unknown)
                return ContractEffectReceipt.Rejected(effect, direction);

            // Delivery is always the next landing's dropship, so even a known item is owed here.
            ContractEffect planned = lookup == ContractItemLookup.Known && !string.IsNullOrWhiteSpace(label)
                ? new ContractEffect(effect.Kind, effect.Amount, effect.TargetId, label)
                : effect;
            owed.Add(new ContractEffectLedgerEntry(actionId, direction, planned, host.QuotasFulfilled));
            return ContractEffectReceipt.Owed(planned, direction);
        }

        private static ContractEffectReceipt AwardXp(
            ContractEffect effect,
            ContractEffectDirection direction,
            string actionId,
            IContractEffectHost host)
        {
            return TryWholeAmount(effect.Amount, out int xp) && host.AwardRewardXp(actionId, xp)
                ? ContractEffectReceipt.Applied(effect, direction, xp)
                : ContractEffectReceipt.Rejected(effect, direction);
        }

        /// <summary>
        /// Ceiling of a share computed in doubles. Rounding to nine places first stops binary
        /// drift (10000 * 1.1 / 100 reads 110.00000000000001) from paying one credit too many.
        /// </summary>
        private static long CeilingWithoutDrift(double value)
        {
            if (!(value < int.MaxValue))
                return int.MaxValue;

            return (long)Math.Ceiling(Math.Round(value, 9, MidpointRounding.AwayFromZero));
        }

        private static int ToInt(long value)
        {
            if (value > int.MaxValue)
                return int.MaxValue;
            if (value < int.MinValue)
                return int.MinValue;
            return (int)value;
        }

        private struct QuotaTotals
        {
            internal long Reduced;
            internal long Increased;
            internal double DirectivePercent;
        }
    }

    /// <summary>
    /// The once-per-round latch around <see cref="ContractEffectPipeline.Apply"/>.
    /// Contracted reaches round end twice (the <c>EndOfGameClientRpc</c> and
    /// <c>FillEndGameStats</c> prefixes); the first <see cref="Settle"/> applies, every later one
    /// returns the same application without touching the host. <see cref="Reset"/> opens the
    /// latch for the next round.
    /// </summary>
    internal sealed class ContractEffectSettlement
    {
        private ContractEffectApplication _application;

        internal bool IsSettled => _application != null;

        /// <summary>The settled application; null until <see cref="Settle"/> ran.</summary>
        internal ContractEffectApplication Application => _application;

        internal ContractEffectApplication Settle(
            ContractEffectPlan plan,
            bool quotaEnabled,
            string actionPrefix,
            IContractEffectHost host)
        {
            if (_application == null)
                _application = ContractEffectPipeline.Apply(plan, quotaEnabled, actionPrefix, host);
            return _application;
        }

        internal void Reset()
        {
            _application = null;
        }
    }
}
