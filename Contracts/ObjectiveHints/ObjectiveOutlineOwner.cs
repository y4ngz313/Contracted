namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    /// <summary>
    /// Which objective cue put an outline up. Each owner keeps its own requests; one Core outline effect on
    /// a hidden child of the gameplay camera draws every owner's outlines as one halo, so the pity window, a
    /// first-sight outline and a scan reveal can be on screen at once without one drawing over another.
    /// </summary>
    internal enum ObjectiveOutlineOwner
    {
        /// <summary>The pity window's outline, held for the window.</summary>
        Pity,
        /// <summary>The brief outline on a first-sighted side objective.</summary>
        FirstSight,
        /// <summary>The outline an accepted scan press puts on unfound objectives in its scan tube.</summary>
        Reveal
    }

    /// <summary>Sizes the per-owner tables indexed by <see cref="ObjectiveOutlineOwner"/>, names the hint's colour,
    /// and decides which owner may take an outlined renderer from another.</summary>
    internal static class ObjectiveOutlineOwners
    {
        internal const int Count = (int)ObjectiveOutlineOwner.Reveal + 1;

        /// <summary>Core's outline channel every objective hint draws on: 2, Blue.</summary>
        internal const int HintChannel = 2;

        /// <summary>
        /// Whether a <paramref name="requester"/> request takes a renderer <paramref name="holder"/> already
        /// outlines. Only the pity window does, from the other owners, so an outline already showing is never
        /// cut short by a first sighting or a scan reveal.
        /// </summary>
        internal static bool TakesOver(ObjectiveOutlineOwner requester, ObjectiveOutlineOwner holder)
        {
            return requester == ObjectiveOutlineOwner.Pity && holder != ObjectiveOutlineOwner.Pity;
        }
    }
}
