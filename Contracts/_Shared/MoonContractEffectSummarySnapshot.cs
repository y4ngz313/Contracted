using System;
using System.Collections.Generic;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The append-only assignment trailer, after LGU progress. One byte counts
    /// deduplicated strings (byte length then printable ASCII); each assignment entry then
    /// carries reward and penalty indices, in wire order. 255 means no summary.
    /// </summary>
    internal sealed class MoonContractEffectSummarySnapshot
    {
        internal const int MaxLevelCount = 1024;
        internal const int MaxSummaryLength = 96;
        internal const int MaxStrings = 255;
        // Includes every string's length byte. First occurrence in level/reward/penalty
        // order wins space; later unrepresentable strings are omitted, never local fallbacks.
        internal const int MaxStringTableBytes = 1024;
        internal const int MaxTrailerBytes = 1 + MaxStringTableBytes + MaxLevelCount * 2;
        private const byte NoSummary = byte.MaxValue;

        private readonly string[] _strings = new string[MaxStrings];
        private readonly byte[] _indices = new byte[MaxLevelCount * 2];
        private readonly Dictionary<string, byte> _stringIndices = new Dictionary<string, byte>(StringComparer.Ordinal);
        private readonly Dictionary<int, int> _levelEntries = new Dictionary<int, int>();
        private int _stringCount;
        private int _stringTableBytes;
        private int _entryCount;
        // The last published set, in entry order; Publish compares against it.
        private readonly int[] _publishedLevels = new int[MaxLevelCount];
        private readonly string[] _publishedRewards = new string[MaxLevelCount];
        private readonly string[] _publishedPenalties = new string[MaxLevelCount];
        private int _publishedCount;

        /// <summary>Moves whenever the published reward or penalty texts, or the levels they belong to, change.</summary>
        internal int Revision { get; private set; }

        internal int WireLength => 1 + _stringTableBytes + _entryCount * 2;

        /// <summary>Empties the table; <see cref="Revision"/> moves when that drops published entries.</summary>
        internal void Clear()
        {
            Reset();
            if (_publishedCount == 0)
                return;
            Array.Clear(_publishedRewards, 0, _publishedCount);
            Array.Clear(_publishedPenalties, 0, _publishedCount);
            _publishedCount = 0;
            Revision++;
        }

        private void Reset()
        {
            Array.Clear(_strings, 0, _stringCount);
            _stringIndices.Clear();
            _levelEntries.Clear();
            _stringCount = 0;
            _stringTableBytes = 0;
            _entryCount = 0;
        }

        /// <summary>
        /// Compares the entries just written or read (level, reward and penalty text, ordinal) with the last
        /// published set and moves <see cref="Revision"/> on any difference. An empty
        /// <paramref name="levelIndices"/> means entry i is level i (the host's own write).
        /// </summary>
        private void Publish(ReadOnlySpan<int> levelIndices)
        {
            bool changed = _entryCount != _publishedCount;
            for (int entry = 0; entry < _entryCount; entry++)
            {
                int level = levelIndices.IsEmpty ? entry : levelIndices[entry];
                string reward = TextAt(entry * 2);
                string penalty = TextAt(entry * 2 + 1);
                changed |= level != _publishedLevels[entry]
                    || !string.Equals(reward, _publishedRewards[entry], StringComparison.Ordinal)
                    || !string.Equals(penalty, _publishedPenalties[entry], StringComparison.Ordinal);
                _publishedLevels[entry] = level;
                _publishedRewards[entry] = reward;
                _publishedPenalties[entry] = penalty;
            }
            for (int entry = _entryCount; entry < _publishedCount; entry++)
            {
                _publishedRewards[entry] = null;
                _publishedPenalties[entry] = null;
            }
            _publishedCount = _entryCount;
            if (changed)
                Revision++;
        }

        private string TextAt(int slot)
        {
            byte index = _indices[slot];
            return index < _stringCount ? _strings[index] : null;
        }

        internal void BeginWrite(int levelCount)
        {
            if (levelCount < 0 || levelCount > MaxLevelCount)
                throw new ArgumentOutOfRangeException(nameof(levelCount));
            Reset();
            _entryCount = levelCount;
            Array.Fill(_indices, NoSummary, 0, levelCount * 2);
        }

        /// <summary>False when a non-blank <paramref name="summary"/> found the table full and is sent as no summary.</summary>
        internal bool SetSummary(int entry, ContractEffectDirection direction, string summary)
        {
            if (entry < 0 || entry >= _entryCount)
                throw new ArgumentOutOfRangeException(nameof(entry));
            byte index = Intern(summary);
            _indices[entry * 2 + (direction == ContractEffectDirection.Penalty ? 1 : 0)] = index;
            return index != NoSummary || string.IsNullOrWhiteSpace(summary);
        }

        private byte Intern(string summary)
        {
            if (string.IsNullOrWhiteSpace(summary))
                return NoSummary;

            int length = Math.Min(summary.Length, MaxSummaryLength);
            bool sanitize = length != summary.Length;
            for (int i = 0; i < length && !sanitize; i++)
                sanitize = summary[i] < ' ' || summary[i] > '~';
            if (sanitize)
            {
                Span<char> characters = stackalloc char[length];
                for (int i = 0; i < length; i++)
                    characters[i] = summary[i] >= ' ' && summary[i] <= '~' ? summary[i] : '?';
                summary = new string(characters);
            }

            if (_stringIndices.TryGetValue(summary, out byte index))
                return index;
            if (_stringCount == MaxStrings || _stringTableBytes + 1 + summary.Length > MaxStringTableBytes)
                return NoSummary;

            index = (byte)_stringCount++;
            _strings[index] = summary;
            _stringIndices.Add(summary, index);
            _stringTableBytes += 1 + summary.Length;
            return index;
        }

        internal int Write(Span<byte> destination)
        {
            if (destination.Length < WireLength)
                throw new ArgumentException("Assignment effect summary buffer is too small.", nameof(destination));
            int offset = 0;
            destination[offset++] = (byte)_stringCount;
            for (int i = 0; i < _stringCount; i++)
            {
                string summary = _strings[i];
                destination[offset++] = (byte)summary.Length;
                for (int c = 0; c < summary.Length; c++)
                    destination[offset++] = (byte)summary[c];
            }
            _indices.AsSpan(0, _entryCount * 2).CopyTo(destination.Slice(offset));
            Publish(default);
            return WireLength;
        }

        /// <summary>
        /// A missing, oversized or truncated trailer replaces the old cache with none.
        /// Nothing is published until the entire table and all entry pairs are readable;
        /// unknown indices affect only their own direction. Bytes after this trailer are ignored.
        /// <see cref="Revision"/> moves when the entries read differ from the last published set.
        /// </summary>
        internal bool Read(ReadOnlySpan<byte> source, ReadOnlySpan<int> levelIndices)
        {
            bool read = TryRead(source, levelIndices);
            Publish(levelIndices);
            return read;
        }

        private bool TryRead(ReadOnlySpan<byte> source, ReadOnlySpan<int> levelIndices)
        {
            Reset();
            if (levelIndices.Length > MaxLevelCount || source.IsEmpty)
                return false;

            int stringCount = source[0];
            int offset = 1;
            Span<char> characters = stackalloc char[MaxSummaryLength];
            for (int i = 0; i < stringCount; i++)
            {
                if (offset >= source.Length)
                    return Reject();
                int length = source[offset++];
                if (length == 0 || length > MaxSummaryLength || length > source.Length - offset
                    || _stringTableBytes + 1 + length > MaxStringTableBytes)
                    return Reject();
                for (int c = 0; c < length; c++)
                {
                    byte character = source[offset++];
                    if (character < ' ' || character > '~')
                        return Reject();
                    characters[c] = (char)character;
                }
                _strings[_stringCount++] = new string(characters.Slice(0, length));
                _stringTableBytes += 1 + length;
            }
            if (levelIndices.Length * 2 > source.Length - offset)
                return Reject();

            _entryCount = levelIndices.Length;
            source.Slice(offset, _entryCount * 2).CopyTo(_indices);
            for (int entry = 0; entry < _entryCount; entry++)
            {
                if (levelIndices[entry] >= 0)
                    _levelEntries[levelIndices[entry]] = entry;
            }
            return true;
        }

        private bool Reject()
        {
            Reset();
            return false;
        }

        /// <summary>
        /// True on a remote-authority peer EVEN WITHOUT a host summary: callers must not
        /// fall through to unsynced local config. Host/solo callers keep their own resolver.
        /// </summary>
        internal bool TryGetRemoteSummary(bool remoteAuthority, int levelIndex, ContractEffectDirection direction, out string summary)
        {
            summary = string.Empty;
            if (!remoteAuthority)
                return false;
            if (_levelEntries.TryGetValue(levelIndex, out int entry))
                summary = TextAt(entry * 2 + (direction == ContractEffectDirection.Penalty ? 1 : 0)) ?? string.Empty;
            return true;
        }
    }
}
