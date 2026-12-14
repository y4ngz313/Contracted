using System.Collections.Generic;

namespace Y4NGZCompany.Contracts.ShadowRaid
{
    // Host-owned decisions; Unity wrappers supply current-round liveness and authority.
    internal sealed class ShadowRaidContainerEncounters
    {
        private readonly HashSet<ulong> _opened = new HashSet<ulong>();
        private readonly HashSet<ulong> _eligible = new HashSet<ulong>();
        private readonly HashSet<ulong> _decided = new HashSet<ulong>();
        private readonly Queue<ulong> _pending = new Queue<ulong>();
        private int _lastDrainFrame = -1;

        internal void Open(ulong id) { if (id != 0) _opened.Add(id); }
        internal void Stock(ulong id, bool objective)
        {
            if (id == 0) return;
            if (objective) _decided.Add(id);
            else _eligible.Add(id);
        }

        internal bool NeedsRoll(ulong id, bool live) => live && _opened.Contains(id)
            && _eligible.Contains(id) && !_decided.Contains(id);

        internal bool Roll(ulong id, bool live, int chance, double unitRoll)
        {
            if (!NeedsRoll(id, live)) return false;
            _decided.Add(id);
            bool spawn = chance >= 100 || (chance > 0 && unitRoll < chance / 100d);
            if (spawn) _pending.Enqueue(id);
            return spawn;
        }

        internal bool TryTake(int frame, bool runtimeReady, out ulong id)
        {
            id = 0;
            if (!runtimeReady || _lastDrainFrame == frame || _pending.Count == 0) return false;
            _lastDrainFrame = frame;
            id = _pending.Dequeue();
            return true;
        }

        internal void Reset()
        {
            _opened.Clear();
            _eligible.Clear();
            _decided.Clear();
            _pending.Clear();
            _lastDrainFrame = -1;
        }
    }
}
