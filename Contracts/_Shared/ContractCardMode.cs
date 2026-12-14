using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Contracts._Shared
{
    // Client-local presentation.
    internal enum ContractCardMode
    {
        /// <summary>The live card always shows.</summary>
        Always,
        /// <summary>The live card and docked alert belt are not drawn.</summary>
        Never,
        /// <summary>The card fades after 15 seconds without an update and returns on the next update.</summary>
        FadeAfter15Seconds
    }

    /// <summary>
    /// The Contract Card mode's alpha for the live card. ContractHUDManager writes it to a CanvasGroup
    /// of its own on the card, under the root group its arrival and hide fades write, so the two multiply and
    /// neither animation changes. Always holds 1. Never holds 0. FadeAfter15Seconds holds 1 for
    /// <see cref="IdleSeconds"/> after the last wake, then 0. The alpha rises over <see cref="FadeInSeconds"/>
    /// and falls over <see cref="FadeOutSeconds"/> from wherever it is; a snap wake reaches the target on the
    /// next step. A mode change is a wake, so the idle count starts at the switch. Engine-free so
    /// ContractHudPresentationRegression links it.
    /// </summary>
    internal sealed class ContractCardModeFade
    {
        internal const float IdleSeconds = 15f;
        internal const float FadeOutSeconds = .5f;
        internal const float FadeInSeconds = .25f;

        // FNV-1a over 32-bit words: each step is a bijection of the key, so one changed field always changes it.
        private const ulong KeyOffset = 14695981039346656037UL;
        private const ulong KeyPrime = 1099511628211UL;

        private ContractCardMode _mode = ContractCardMode.Always;
        private float _lastWake = float.NegativeInfinity;
        private float? _hiddenSince;
        private bool _snap;
        private bool _contentSeeded;
        private long _content;

        /// <summary>The alpha the last <see cref="Step"/> reached; 1 before any.</summary>
        internal float Alpha { get; private set; } = 1f;

        /// <summary>Restarts the idle count at <paramref name="now"/>; a snap lands on the target at the next step.</summary>
        internal void Wake(float now, bool snap)
        {
            _lastWake = now;
            _snap |= snap;
        }

        /// <summary>The next <see cref="ObserveContent"/> records its key without comparing it (a new card).</summary>
        internal void ReseedContent() => _contentSeeded = false;

        /// <summary>
        /// One poll's content key (<see cref="ContentKey"/>). True, and a wake, only when it differs from the
        /// last key observed; the first observation after <see cref="ReseedContent"/> only records it, so a poll
        /// that re-renders the same rows never wakes a faded card.
        /// </summary>
        internal bool ObserveContent(long key, float now)
        {
            if (_contentSeeded && key == _content)
                return false;
            bool changed = _contentSeeded;
            _contentSeeded = true;
            _content = key;
            if (changed)
                Wake(now, snap: false);
            return changed;
        }

        /// <summary>Advances the alpha by <paramref name="deltaTime"/> toward this frame's target and returns it.</summary>
        internal float Step(ContractCardMode mode, float now, float deltaTime, bool presented = true)
        {
            if (mode != _mode)
            {
                _mode = mode;
                _lastWake = now;
            }

            // Only visible time counts. A wake during suppression starts its clock on return.
            if (!presented)
            {
                _hiddenSince ??= now;
                now = _hiddenSince.Value;
            }
            else if (_hiddenSince.HasValue)
            {
                _lastWake = now - Math.Max(0f, _hiddenSince.Value - _lastWake);
                _hiddenSince = null;
            }

            float target = Target(mode, now);
            if (_snap)
            {
                _snap = false;
                Alpha = target;
            }
            else if (Alpha < target)
                Alpha = Math.Min(target, Alpha + deltaTime / FadeInSeconds);
            else if (Alpha > target)
                Alpha = Math.Max(target, Alpha - deltaTime / FadeOutSeconds);
            return Alpha;
        }

        /// <summary>
        /// Never: the live card is hidden for good, so it holds no prompt-stack room and types without its
        /// sound. A faded FadeAfter15Seconds card keeps its room, so the prompts below never move.
        /// </summary>
        internal static bool ReleasesFootprint(ContractCardMode mode) => mode == ContractCardMode.Never;

        /// <summary>
        /// The belt edges (<see cref="ContractHudBeltEdgeTracker"/>) that wake the card: a line joining the strip,
        /// or a line already on it advancing a step or failing. A removal, and a poll that repeats the last one,
        /// raise none of these.
        /// </summary>
        internal static bool BeltWakes(ContractHudBeltEdges edges)
            => (edges & (ContractHudBeltEdges.LineAdded | ContractHudBeltEdges.Advanced | ContractHudBeltEdges.Failed)) != 0;

        /// <summary>
        /// Hash the kind, stable key, progress, state and tints of <paramref name="rows"/> without allocating.
        /// Only discrete instructions opt into text changes. Countdown ticks never wake the card.
        /// </summary>
        internal static long ContentKey(int contract, IReadOnlyList<MoonContractObjective> rows)
        {
            int count = rows != null ? rows.Count : 0;
            ulong key = Mix(Mix(KeyOffset, unchecked((uint)contract)), (uint)count);
            for (int i = 0; i < count; i++)
            {
                MoonContractObjective row = rows[i];
                string identity = row.SignatureKey;
                key = Mix(key, (uint)row.Kind);
                key = Mix(key, (uint)identity.Length);
                for (int c = 0; c < identity.Length; c++)
                    key = Mix(key, identity[c]);
                if (row.WakeOnTextChange && !row.IsComplete && !row.IsFailed && row.Text != null)
                {
                    key = Mix(key, (uint)row.Text.Length);
                    for (int c = 0; c < row.Text.Length; c++)
                        key = Mix(key, row.Text[c]);
                }
                key = Mix(key, unchecked((uint)row.Complete));
                key = Mix(key, unchecked((uint)row.Total));
                uint state = row.IsFailed ? 2u : row.IsComplete ? 1u : 0u;
                key = Mix(key, state | (row.Lethal ? 4u : 0u) | (row.Lost ? 8u : 0u));
            }
            return unchecked((long)key);
        }

        private static ulong Mix(ulong key, uint word) => unchecked((key ^ word) * KeyPrime);

        private float Target(ContractCardMode mode, float now)
        {
            switch (mode)
            {
                case ContractCardMode.Never:
                    return 0f;
                case ContractCardMode.FadeAfter15Seconds:
                    return now - _lastWake < IdleSeconds ? 1f : 0f;
                default:
                    return 1f;
            }
        }
    }
}
