using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    /// <summary>
    /// #1684 S11. The first-sight outline's Unity side. The spotter's first sighting of a Wesley
    /// side-objective prop or enemy (<c>SideObjectiveSight</c>) requests that target for
    /// <see cref="FirstSightOutlinePolicy.HoldSeconds"/> as an
    /// <see cref="ObjectiveOutlineOwner.FirstSight"/> outline on the local gameplay camera; the
    /// driver (<see cref="ObjectiveHintOutlines"/>) pops it in, holds it, fades it and takes it down
    /// at <see cref="FirstSightOutlinePolicy.DurationSeconds"/>. Local to the spotter; nothing is
    /// sent.
    ///
    /// <para>Each sighted target has its own envelope. A pity window opening on a live
    /// target takes the target's renderers over and ends its first-sight request, so it fades
    /// (<see cref="CancelTargets"/>). The hint runtime's frame removes every first-sight outline at once
    /// when it is switched off or its camera changed (<see cref="ObjectiveHintOutlines.ClearUnlessShowingOn"/>).</para>
    /// </summary>
    internal static class FirstSightOutlineRuntime
    {
        private static readonly FirstSightOutlinePolicy Policy = new FirstSightOutlinePolicy();

        internal static void TryShow(Component target, Camera camera, bool pityActive)
        {
            if (target == null || !target.gameObject.activeInHierarchy)
                return;
            GrabbableObject targetItem = target.GetComponentInParent<GrabbableObject>();
            int targetId = (targetItem != null ? targetItem.gameObject : target.gameObject).GetInstanceID();

            // Discovery is consumed even when presentation is suppressed (including a disabled switch).
            bool enabled = FirstSightOutlinePolicy.Enabled(
                    ContractsBootstrap.ObjectiveHintsEnabled != null && ContractsBootstrap.ObjectiveHintsEnabled.Value,
                    ContractsBootstrap.ObjectiveFirstSightOutlineEnabled != null
                        && ContractsBootstrap.ObjectiveFirstSightOutlineEnabled.Value)
                && camera != null && camera.enabled;
            if (!Policy.TryConsume(targetId, enabled, pityActive))
                return;

            // The hint runtime's clock, so the envelope runs on the same time its tick writes.
            float now = Time.unscaledTime;
            if (!ObjectiveHintOutlines.Request(ObjectiveOutlineOwner.FirstSight, camera, target, now,
                    now + FirstSightOutlinePolicy.HoldSeconds))
            {
                // A target is consumed once per round, so this logs at most once per target.
                ContractsBootstrap.Log?.LogDebug(
                    $"[MoonContracts.Hints] First-sight outline: nothing outlined on '{target.name}' (no eligible renderer, or no outline shaders); nothing shown.");
            }
        }

        /// <summary>
        /// A pity window opened on <paramref name="windowTargets"/>: the pity outline wins, so every
        /// first-sight target that is, contains or sits under a window target ends its request and fades.
        /// </summary>
        internal static void CancelTargets(List<Component> windowTargets, float now)
        {
            ObjectiveHintOutlines.ReleaseRelated(ObjectiveOutlineOwner.FirstSight, windowTargets, now);
        }

        /// <summary>Round reset, disconnect and lobby change: remove the outlines and forget round sightings.</summary>
        internal static void ResetRunState()
        {
            ObjectiveHintOutlines.Clear(ObjectiveOutlineOwner.FirstSight);
            Policy.Reset();
        }
    }
}
