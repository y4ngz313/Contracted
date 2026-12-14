using System.Collections.Generic;
using Y4NGZCompany.ShipSystems.Rendering.Outlines;

namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    /// <summary>
    /// The first-sight outline's per-round latch and timing, engine-free. The spotter's
    /// first sighting of a Wesley side-objective prop or enemy draws the objective halo on it at
    /// full strength: the vanilla scan-node pop-in, a hold, then the vanilla fade, ending
    /// <see cref="DurationSeconds"/> after the sighting. A sighting is consumed even when its
    /// presentation is suppressed, so a suppressed first sighting never replays later.
    /// </summary>
    internal sealed class FirstSightOutlinePolicy
    {
        /// <summary>From the sighting until the outline is gone.</summary>
        internal const float DurationSeconds = 2.0f;
        /// <summary>The request's length: the hold ends here, so the
        /// <see cref="OutlineHaloStyle.FadeOutSeconds"/> fade ends at <see cref="DurationSeconds"/>.
        /// The pop-in (<see cref="OutlineHaloStyle.PopInSeconds"/>) runs inside the hold.</summary>
        internal const float HoldSeconds = DurationSeconds - OutlineHaloStyle.FadeOutSeconds;

        private readonly HashSet<int> _seenTargets = new HashSet<int>();

        internal static bool Enabled(bool masterEnabled, bool outlineEnabled)
        {
            return masterEnabled && outlineEnabled;
        }

        internal bool TryConsume(int targetId, bool enabled, bool pityActive)
        {
            if (!_seenTargets.Add(targetId))
                return false;

            return enabled && !pityActive;
        }

        internal void Reset()
        {
            _seenTargets.Clear();
        }
    }
}
