using System.Collections.Generic;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Per-moon no-contract verdicts from assignment snapshot rows
    /// (<see cref="MoonContractNoContractRule.NoContractFlag"/>). A client keeps the host's verdicts
    /// from the last snapshot, replaced whole by every snapshot; the host keeps the verdicts it last
    /// sent, so it can tell when one changes. Rows are kept by their <c>StartOfRound.levels</c> index
    /// and, apart, by that level's levelID: one moon's levelID can equal another moon's index, so a
    /// single shared key space would let a later row overwrite an earlier moon's verdict.
    /// </summary>
    internal sealed class MoonContractNoContractVerdicts
    {
        private readonly Dictionary<int, bool> _byIndex = new Dictionary<int, bool>();
        private readonly Dictionary<int, bool> _byLevelId = new Dictionary<int, bool>();

        internal void Clear()
        {
            _byIndex.Clear();
            _byLevelId.Clear();
        }

        /// <summary>
        /// Records the row for level <paramref name="index"/> (levelID <paramref name="levelId"/>, or -1
        /// when unknown). True when the index's verdict differs from the one recorded before, a
        /// missing one counting as false.
        /// </summary>
        internal bool Record(int index, int levelId, byte rowFlags)
        {
            bool noContract = MoonContractNoContractRule.IsNoContract(rowFlags);
            _byIndex.TryGetValue(index, out bool previous);
            _byIndex[index] = noContract;
            if (levelId >= 0)
                _byLevelId[levelId] = noContract;
            return previous != noContract;
        }

        /// <summary>
        /// The recorded verdict for a level: by its <paramref name="levelIndex"/> in
        /// <c>StartOfRound.levels</c> when it has one, else by its <paramref name="levelId"/>.
        /// </summary>
        internal bool TryGet(int levelIndex, int levelId, out bool noContract)
        {
            noContract = false;
            if (levelIndex >= 0)
                return _byIndex.TryGetValue(levelIndex, out noContract);
            return levelId >= 0 && _byLevelId.TryGetValue(levelId, out noContract);
        }

        /// <summary>
        /// The host's verdict for a level, as <see cref="TryGet"/> finds it. False, and the caller uses
        /// its own rule, on the host or in solo play (<paramref name="remoteAuthority"/> false) and on a
        /// client before a snapshot row covers the level.
        /// </summary>
        internal bool TryGetRemoteVerdict(bool remoteAuthority, int levelIndex, int levelId, out bool noContract)
        {
            noContract = false;
            return remoteAuthority && TryGet(levelIndex, levelId, out noContract);
        }
    }
}
