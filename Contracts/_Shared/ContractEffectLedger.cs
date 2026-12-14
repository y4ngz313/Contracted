using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>What <see cref="ContractEffectLedger.Add"/> did with one entry.</summary>
    internal enum ContractEffectLedgerAdd
    {
        /// <summary>Kept as a new owed entry.</summary>
        Added = 0,

        /// <summary>
        /// Already owed, so nothing new was kept and the effect is still owed: its action id is
        /// held, or a ship upgrade of the same target is. Ownership is binary, so a second grant
        /// of one upgrade could never be paid; the first covers both.
        /// </summary>
        AlreadyOwed = 1,

        /// <summary>Refused: the ledger already holds <see cref="ContractEffectLedger.MaxEntries"/>.</summary>
        Full = 2,

        /// <summary>Refused: a blank action id, or an effect <see cref="ContractEffectLedger.IsOwable"/> refuses.</summary>
        NotOwable = 3
    }

    /// <summary>
    /// Where <see cref="ContractEffectLedger.Flush"/> writes: the host save's ES3 key
    /// in <see cref="ContractEffectRuntime"/>, a fake in the regression harness.
    /// </summary>
    internal interface IContractEffectLedgerStore
    {
        /// <summary>Stores <paramref name="encoded"/> (<see cref="ContractEffectLedger.Encode"/>) in place of what was stored.</summary>
        void Save(string encoded);

        /// <summary>Removes the stored ledger; nothing stored is fine.</summary>
        void Delete();
    }

    /// <summary>
    /// The contract effects the host still owes: credits and ship upgrades a provider
    /// deferred, credit penalties with no terminal to take from, and every next-landing item until
    /// the dropship takes it. Pure; <see cref="ContractEffectRuntime"/> owns the one live instance,
    /// its ES3 key and the retry timing.
    ///
    /// <para>Quota effects never enter: they apply on the spot or not at all. At most
    /// <see cref="MaxEntries"/> entries, one per action id and one per owed upgrade target.</para>
    ///
    /// <para>Changes stay in memory until <see cref="Flush"/>: the runtime writes the ledger only
    /// when vanilla saves the credits and quota it pays into, so a reload never pairs a paid-off
    /// ledger with the balance from before the payment.</para>
    /// </summary>
    internal sealed class ContractEffectLedger
    {
        /// <summary>The ledger never holds, writes or reads more than this many entries.</summary>
        internal const int MaxEntries = 64;

        /// <summary>The first segment of <see cref="Encode"/>; any other first segment is refused.</summary>
        internal const string EncodingVersion = "v1";

        private const char EntrySeparator = ';';
        private const char FieldSeparator = ',';
        private const char EscapeMark = '%';
        private const int FieldCount = 7;

        private readonly List<ContractEffectLedgerEntry> _entries = new List<ContractEffectLedgerEntry>();

        internal IReadOnlyList<ContractEffectLedgerEntry> Entries => _entries;

        internal int Count => _entries.Count;

        internal bool IsFull => _entries.Count >= MaxEntries;

        /// <summary>
        /// True once the entries changed (an add, a removal, a retry that paid or refused one, a
        /// clear) since the last <see cref="TryDecode"/> or <see cref="Flush"/>.
        /// </summary>
        internal bool HasUnsavedChanges { get; private set; }

        /// <summary>Entries the last <see cref="TryDecode"/> dropped: malformed, duplicate, ineligible or over the bound.</summary>
        internal int DroppedOnDecode { get; private set; }

        /// <summary>
        /// Whether <paramref name="effect"/> may be owed at all: a valid credits, next-landing item or
        /// ship upgrade effect; a penalty only as credits; and a whole amount of at least one for
        /// credits and items.
        /// </summary>
        internal static bool IsOwable(ContractEffectDirection direction, ContractEffect effect)
        {
            if (!effect.IsValid)
                return false;
            if (direction != ContractEffectDirection.Reward && direction != ContractEffectDirection.Penalty)
                return false;
            if (direction == ContractEffectDirection.Penalty && !ContractEffectKinds.PenaltyAccepts(effect.Kind))
                return false;
            return effect.Kind == ContractEffectKind.ShipUpgrade
                || ((effect.Kind == ContractEffectKind.Credits || effect.Kind == ContractEffectKind.NextLandingItem)
                    && ContractEffectPipeline.TryWholeAmount(effect.Amount, out _));
        }

        /// <summary>
        /// Adds <paramref name="entry"/> and says what happened: <see cref="ContractEffectLedgerAdd.Added"/>
        /// is the only outcome that keeps something new. A held action id, or a ship upgrade whose
        /// target (case-insensitive) is already owed, is <see cref="ContractEffectLedgerAdd.AlreadyOwed"/>;
        /// a full ledger is <see cref="ContractEffectLedgerAdd.Full"/>; a blank action id or an effect
        /// <see cref="IsOwable"/> refuses is <see cref="ContractEffectLedgerAdd.NotOwable"/>.
        /// </summary>
        internal ContractEffectLedgerAdd Add(ContractEffectLedgerEntry entry)
        {
            if (entry.ActionId.Length == 0 || !IsOwable(entry.Direction, entry.Effect))
                return ContractEffectLedgerAdd.NotOwable;
            if (IndexOf(entry.ActionId) >= 0 || OwesUpgrade(entry))
                return ContractEffectLedgerAdd.AlreadyOwed;
            if (IsFull)
                return ContractEffectLedgerAdd.Full;

            _entries.Add(entry);
            HasUnsavedChanges = true;
            return ContractEffectLedgerAdd.Added;
        }

        /// <summary>
        /// Keeps what <paramref name="application"/> still owes, in order, and returns what
        /// <see cref="Add"/> did with each of its <see cref="ContractEffectApplication.Owed"/>
        /// entries, index for index. An entry the ledger refuses (full, or never owable) can never
        /// be paid, so its receipt in <paramref name="application"/> turns Rejected in place: every
        /// later reader of that same application sees the corrected receipt.
        /// </summary>
        internal ContractEffectLedgerAdd[] Keep(ContractEffectApplication application)
        {
            if (application == null)
                throw new ArgumentNullException(nameof(application));

            ContractEffectLedgerEntry[] owed = application.Owed;
            var results = new ContractEffectLedgerAdd[owed.Length];
            for (int i = 0; i < owed.Length; i++)
            {
                results[i] = Add(owed[i]);
                if (results[i] == ContractEffectLedgerAdd.Full || results[i] == ContractEffectLedgerAdd.NotOwable)
                    application.RejectOwed(owed[i].ActionId);
            }

            return results;
        }

        internal bool Contains(string actionId) => IndexOf(actionId) >= 0;

        internal bool Remove(string actionId)
        {
            int index = IndexOf(actionId);
            if (index < 0)
                return false;

            _entries.RemoveAt(index);
            HasUnsavedChanges = true;
            return true;
        }

        /// <summary>
        /// Empties the ledger and marks it unsaved even when it was already empty, so the next
        /// <see cref="Flush"/> also removes a stored ledger this one never read (a fired run
        /// forgets an unreadable one too).
        /// </summary>
        internal void Clear()
        {
            _entries.Clear();
            HasUnsavedChanges = true;
        }

        /// <summary>
        /// Writes the ledger to <paramref name="store"/> when it has unsaved changes:
        /// <see cref="Encode"/> while it holds entries, a delete once it is empty. True when it
        /// wrote. A store that throws leaves the changes unsaved for the next flush.
        /// </summary>
        internal bool Flush(IContractEffectLedgerStore store)
        {
            if (store == null)
                throw new ArgumentNullException(nameof(store));
            if (!HasUnsavedChanges)
                return false;

            if (_entries.Count == 0)
                store.Delete();
            else
                store.Save(Encode());
            HasUnsavedChanges = false;
            return true;
        }

        /// <summary>
        /// One save string: <see cref="EncodingVersion"/>, then per entry
        /// <c>;actionId,r|p,kind,amount,targetId,targetLabel,quota</c>. The kind is its stable
        /// id, numbers are culture-invariant, and <c>%</c>, <c>;</c>, <c>,</c> and control
        /// characters inside text fields are written as <c>%XX</c>.
        /// </summary>
        internal string Encode()
        {
            var text = new StringBuilder(EncodingVersion);
            int count = Math.Min(_entries.Count, MaxEntries);
            for (int i = 0; i < count; i++)
            {
                ContractEffectLedgerEntry entry = _entries[i];
                ContractEffect effect = entry.Effect;
                text.Append(EntrySeparator);
                AppendEscaped(text, entry.ActionId);
                text.Append(FieldSeparator).Append(entry.Direction == ContractEffectDirection.Penalty ? 'p' : 'r');
                text.Append(FieldSeparator).Append(ContractEffectKinds.ToId(effect.Kind));
                text.Append(FieldSeparator).Append(effect.Amount.ToString("R", CultureInfo.InvariantCulture));
                text.Append(FieldSeparator);
                AppendEscaped(text, effect.TargetId);
                text.Append(FieldSeparator);
                AppendEscaped(text, effect.TargetLabel);
                text.Append(FieldSeparator).Append(entry.Quota.ToString(CultureInfo.InvariantCulture));
            }

            return text.ToString();
        }

        /// <summary>
        /// Replaces the contents with <paramref name="text"/> as <see cref="Encode"/> wrote it,
        /// and counts as saved: what was read is what is stored. Blank text is an empty ledger.
        /// False, leaving the ledger empty, when the version segment is not
        /// <see cref="EncodingVersion"/>. A malformed, duplicate or ineligible entry, and every
        /// entry past <see cref="MaxEntries"/>, is dropped and counted in
        /// <see cref="DroppedOnDecode"/>; the rest survive. Never throws.
        /// </summary>
        internal bool TryDecode(string text)
        {
            _entries.Clear();
            DroppedOnDecode = 0;
            HasUnsavedChanges = false;
            if (string.IsNullOrWhiteSpace(text))
                return true;

            try
            {
                string[] segments = text.Split(EntrySeparator);
                if (!string.Equals(segments[0].Trim(), EncodingVersion, StringComparison.Ordinal))
                    return false;

                for (int i = 1; i < segments.Length; i++)
                {
                    if (!TryDecodeEntry(segments[i], out ContractEffectLedgerEntry entry)
                        || Add(entry) != ContractEffectLedgerAdd.Added)
                        DroppedOnDecode++;
                }

                HasUnsavedChanges = false;
                return true;
            }
            catch (Exception)
            {
                _entries.Clear();
                HasUnsavedChanges = false;
                return false;
            }
        }

        /// <summary>
        /// One retry pass (host): every owed entry is tried once, in order.
        /// <list type="bullet">
        /// <item>Credits and ship upgrades are re-offered as replays; consumed (Granted) is
        /// removed, and so is an upgrade the ship already owns (Rejected); anything else stays
        /// owed.</item>
        /// <item>A credit penalty re-debits; removed once a terminal took it.</item>
        /// <item>Items only when <paramref name="shipLanded"/>: an unknown item is removed as
        /// refused, a known one is removed only when the dropship took it, a not-ready store keeps
        /// it.</item>
        /// </list>
        /// Returns one receipt per entry tried (Applied and Rejected were removed, Owed was kept);
        /// an item skipped because the ship has not landed has none.
        /// </summary>
        internal IReadOnlyList<ContractEffectReceipt> Retry(IContractEffectHost host, bool shipLanded) =>
            Retry(host, shipLanded, null);

        /// <summary>
        /// <see cref="Retry(IContractEffectHost, bool)"/> that also reports each tried entry with
        /// its receipt to <paramref name="onOutcome"/>, for logs keyed by action id.
        /// </summary>
        internal IReadOnlyList<ContractEffectReceipt> Retry(
            IContractEffectHost host,
            bool shipLanded,
            Action<ContractEffectLedgerEntry, ContractEffectReceipt> onOutcome)
        {
            if (host == null)
                throw new ArgumentNullException(nameof(host));
            if (_entries.Count == 0)
                return Array.Empty<ContractEffectReceipt>();

            // A snapshot, so a host call that re-enters the ledger cannot shift the walk.
            ContractEffectLedgerEntry[] snapshot = _entries.ToArray();
            var receipts = new List<ContractEffectReceipt>(snapshot.Length);
            for (int i = 0; i < snapshot.Length; i++)
            {
                ContractEffectLedgerEntry entry = snapshot[i];
                if (!Contains(entry.ActionId))
                    continue;
                if (!TryRetryOne(entry, host, shipLanded, out ContractEffectReceipt receipt))
                    continue;

                if (receipt.Status != ContractEffectStatus.Owed)
                    Remove(entry.ActionId);
                receipts.Add(receipt);
                onOutcome?.Invoke(entry, receipt);
            }

            return receipts;
        }

        private static bool TryRetryOne(
            ContractEffectLedgerEntry entry,
            IContractEffectHost host,
            bool shipLanded,
            out ContractEffectReceipt receipt)
        {
            ContractEffect effect = entry.Effect;
            ContractEffectDirection direction = entry.Direction;
            switch (effect.Kind)
            {
                case ContractEffectKind.Credits when direction == ContractEffectDirection.Penalty:
                {
                    ContractEffectPipeline.TryWholeAmount(effect.Amount, out int credits);
                    receipt = host.TryDebitCredits(credits, out int taken)
                        ? ContractEffectReceipt.Applied(effect, direction, taken)
                        : ContractEffectReceipt.Owed(effect, direction);
                    return true;
                }
                case ContractEffectKind.Credits:
                case ContractEffectKind.ShipUpgrade:
                {
                    double amount = 1d;
                    if (effect.Kind == ContractEffectKind.Credits)
                    {
                        ContractEffectPipeline.TryWholeAmount(effect.Amount, out int credits);
                        amount = credits;
                    }

                    ContractEffectKinds.TryGetRewardKind(effect.Kind, out string rewardKind);
                    QuotaRewardGrant grant = new QuotaRewardGrant(
                        rewardKind, entry.ActionId, entry.Quota, amount, false, effect.TargetId).AsReplay();
                    QuotaRewardResult result = host.OfferReward(grant);
                    receipt = QuotaRewardOutcome.Consumes(result)
                        ? ContractEffectReceipt.Applied(effect, direction, amount)
                        : ContractEffectPipeline.IsAlreadyOwned(effect.Kind, result)
                            ? ContractEffectReceipt.Rejected(effect, direction)
                            : ContractEffectReceipt.Owed(effect, direction);
                    return true;
                }
                case ContractEffectKind.NextLandingItem:
                {
                    if (!shipLanded)
                    {
                        receipt = default;
                        return false;
                    }

                    ContractEffectPipeline.TryWholeAmount(effect.Amount, out int quantity);
                    switch (host.LookupItem(effect.TargetId, out int itemIndex, out string label))
                    {
                        case ContractItemLookup.Unknown:
                            receipt = ContractEffectReceipt.Rejected(effect, direction);
                            return true;
                        case ContractItemLookup.Known:
                        {
                            ContractEffect delivered = string.IsNullOrWhiteSpace(label)
                                ? effect
                                : new ContractEffect(effect.Kind, effect.Amount, effect.TargetId, label);
                            receipt = host.TryQueueDropshipItem(itemIndex, quantity)
                                ? ContractEffectReceipt.Applied(delivered, direction, quantity)
                                : ContractEffectReceipt.Owed(delivered, direction);
                            return true;
                        }
                        default:
                            receipt = ContractEffectReceipt.Owed(effect, direction);
                            return true;
                    }
                }
                default:
                    // Unreachable through Add; a hand-edited save is refused rather than kept forever.
                    receipt = ContractEffectReceipt.Rejected(effect, direction);
                    return true;
            }
        }

        private int IndexOf(string actionId)
        {
            if (string.IsNullOrEmpty(actionId))
                return -1;

            for (int i = 0; i < _entries.Count; i++)
            {
                if (string.Equals(_entries[i].ActionId, actionId, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }

        /// <summary>True when <paramref name="entry"/> is a ship upgrade whose target is already owed.</summary>
        private bool OwesUpgrade(ContractEffectLedgerEntry entry)
        {
            if (entry.Effect.Kind != ContractEffectKind.ShipUpgrade)
                return false;

            for (int i = 0; i < _entries.Count; i++)
            {
                ContractEffect owed = _entries[i].Effect;
                if (owed.Kind == ContractEffectKind.ShipUpgrade
                    && string.Equals(owed.TargetId, entry.Effect.TargetId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool TryDecodeEntry(string segment, out ContractEffectLedgerEntry entry)
        {
            entry = default;
            string[] fields = segment.Split(FieldSeparator);
            if (fields.Length != FieldCount)
                return false;

            ContractEffectDirection direction;
            switch (fields[1])
            {
                case "r": direction = ContractEffectDirection.Reward; break;
                case "p": direction = ContractEffectDirection.Penalty; break;
                default: return false;
            }

            if (!TryUnescape(fields[0], out string actionId)
                || !ContractEffectKinds.TryParse(fields[2], out ContractEffectKind kind)
                || !double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double amount)
                || !TryUnescape(fields[4], out string targetId)
                || !TryUnescape(fields[5], out string targetLabel)
                || !int.TryParse(fields[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int quota))
            {
                return false;
            }

            entry = new ContractEffectLedgerEntry(
                actionId, direction, new ContractEffect(kind, amount, targetId, targetLabel), quota);
            return true;
        }

        private static void AppendEscaped(StringBuilder text, string value)
        {
            if (string.IsNullOrEmpty(value))
                return;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == EscapeMark || c == EntrySeparator || c == FieldSeparator || c < ' ')
                    text.Append(EscapeMark).Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
                else
                    text.Append(c);
            }
        }

        private static bool TryUnescape(string value, out string result)
        {
            if (value.IndexOf(EscapeMark) < 0)
            {
                result = value;
                return true;
            }

            var text = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c != EscapeMark)
                {
                    text.Append(c);
                    continue;
                }

                if (i + 2 >= value.Length
                    || !int.TryParse(value.Substring(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code))
                {
                    result = null;
                    return false;
                }

                text.Append((char)code);
                i += 2;
            }

            result = text.ToString();
            return true;
        }
    }
}
