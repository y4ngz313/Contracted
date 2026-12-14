using System;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>#1684. The card's typing coroutines, each of which can hold its one typewriter loop.</summary>
    [Flags]
    internal enum ContractHudTypewriterOwner
    {
        /// <summary>Nobody types.</summary>
        None = 0,
        /// <summary>The arrival typing the main row(s), inside <c>_animCoroutine</c>.</summary>
        Arrival = 1,
        /// <summary>An objective advance typing the next row, in <c>_objectiveTypeCoroutine</c>.</summary>
        Objective = 2,
        /// <summary>An in-card section's first reveal, in <c>_sideRevealCoroutine</c>.</summary>
        Side = 4,
    }

    /// <summary>
    /// #1684. Which typing coroutines hold the card's one looping typewriter source. A section's reveal can type
    /// while an objective advance types; the loop starts with the first typer, a second typer joins it without a
    /// restart, and it stops only when the last one ends. An owner holds once however often it acquires, so a typer
    /// killed mid-line (a stopped coroutine never runs its tail) is released by its owner's stop site, or by
    /// <see cref="Clear"/> where every typer dies at once, and never leaves a count behind. Engine-free so
    /// ContractHudPresentationRegression links it.
    /// </summary>
    internal sealed class ContractHudTypewriterHold
    {
        private ContractHudTypewriterOwner _owners;

        /// <summary>Some typer holds the loop.</summary>
        internal bool IsHeld => _owners != ContractHudTypewriterOwner.None;

        /// <summary><paramref name="owner"/> starts typing; the caller starts the loop only when it is silent.</summary>
        internal void Acquire(ContractHudTypewriterOwner owner) => _owners |= owner;

        /// <summary>
        /// <paramref name="owner"/> stopped typing, at its end or at its stop site. True when it was the last
        /// holder, so the caller stops the loop; an owner that holds nothing releases nothing.
        /// </summary>
        internal bool Release(ContractHudTypewriterOwner owner)
        {
            if ((_owners & owner) == ContractHudTypewriterOwner.None)
                return false;
            _owners &= ~owner;
            return !IsHeld;
        }

        /// <summary>Every typer died at once (hide, a new card, disable, destroy); the caller stops the loop.</summary>
        internal void Clear() => _owners = ContractHudTypewriterOwner.None;
    }
}
