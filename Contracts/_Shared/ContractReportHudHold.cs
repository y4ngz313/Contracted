using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1631: what the round-end presentation hides of the gameplay HUD, held in
    /// <see cref="HudSuppressionRegistry"/> as <see cref="HudSuppressionHolders.RoundEndReport"/>.
    /// Engine-light (CanvasGroup, GameObject, vanilla's HUDElement and the Core registry), so the
    /// off-engine rows run the claims and releases <see cref="ContractPerformanceReportUi"/> makes.
    /// Client-local presentation: nothing here replicates.
    /// </summary>
    internal sealed class ContractReportHudHold
    {
        // #451: what the report *claims*, not what it snapshotted. The alpha/activeSelf snapshots
        // live in HudSuppressionRegistry, refcounted against the monitor takeover, which hides the
        // very same CanvasGroups and the very same hotbar icons.
        private readonly List<CanvasGroup> _groups = new List<CanvasGroup>();
        private readonly List<GameObject> _objects = new List<GameObject>();
        // #1631: groups a timed release of the report's handed back that may still be fading in. The
        // registry drops the holder at once and runs the fade-in with no holder, so a later
        // ReleaseAll(0f) cannot reach it; ForceRestore lands these.
        private readonly List<CanvasGroup> _fadingIn = new List<CanvasGroup>();
        private bool _enabled = true;

        internal int GroupCount => _groups.Count;

        internal int ObjectCount => _objects.Count;

        internal bool HasClaims => _groups.Count > 0 || _objects.Count > 0;

        /// <summary>True while a group the report handed back with a fade is still fading in.</summary>
        internal bool HasFadesIn
        {
            get
            {
                for (int i = 0; i < _fadingIn.Count; i++)
                {
                    if (HudSuppressionRegistry.IsFadingIn(_fadingIn[i]))
                        return true;
                }
                return false;
            }
        }

        /// <summary>
        /// The player's <c>[Hide HUD] During Landing, Takeoff And Report</c> choice (Y4NGZUI's, read through
        /// <c>ContractReportHudSetting</c>), set before each claim
        /// frame; returns it. Off, every claim takes nothing, and whatever the hold still has is
        /// released over <paramref name="fadeSeconds"/> (the key turned off mid-report). On again,
        /// claims resume.
        /// </summary>
        internal bool SetEnabled(bool enabled, float fadeSeconds)
        {
            // Once per claim frame: drop the fade-ins that have landed or that a hold took over.
            for (int i = _fadingIn.Count - 1; i >= 0; i--)
            {
                if (!HudSuppressionRegistry.IsFadingIn(_fadingIn[i]))
                    _fadingIn.RemoveAt(i);
            }

            _enabled = enabled;
            if (!enabled && HasClaims)
                ReleaseAll(fadeSeconds);
            return enabled;
        }

        /// <summary>
        /// Hide <paramref name="group"/>, fading it out over <paramref name="fadeSeconds"/> on the
        /// first claim. An element-backed group passes its <paramref name="element"/>, or the
        /// registry cannot keep HUDManager's lerp toward <c>targetAlpha</c> from showing it.
        /// </summary>
        internal void ClaimGroup(CanvasGroup group, HUDElement element, float fadeSeconds)
        {
            if (!_enabled || group == null)
                return;

            // #716 (audit B12): the report re-asserts about twenty of these every frame for its
            // whole length, and each assert was a registry lookup plus four component writes. The
            // re-assert exists for the frames where vanilla writes an element's target alpha back,
            // so it is kept - but only as a write when something actually moved. The first claim
            // always goes through, because that is the call the registry captures the
            // pre-suppression snapshot and the HUDElement half from. A fade-out in flight keeps the
            // alpha above 0, so its re-asserts join it in the registry.
            if (!_groups.Contains(group))
            {
                _groups.Add(group);
            }
            else if (group.alpha <= 0f
                && !group.interactable
                && !group.blocksRaycasts
                && (element == null || element.targetAlpha <= 0f))
            {
                return;
            }

            HudSuppressionRegistry.Suppress(group, HudSuppressionHolders.RoundEndReport, element, fadeSeconds);
        }

        /// <summary>Deactivate <paramref name="obj"/>; objects have no fade.</summary>
        internal void ClaimObject(GameObject obj)
        {
            if (!_enabled || obj == null)
                return;

            // Same write-on-change rule as ClaimGroup: an object already claimed and still
            // inactive needs no SetActive(false) this frame.
            if (!_objects.Contains(obj))
                _objects.Add(obj);
            else if (!obj.activeSelf)
                return;

            HudSuppressionRegistry.SuppressObject(obj, HudSuppressionHolders.RoundEndReport);
        }

        /// <summary>
        /// Hand one group back. True when the report was its last holder and it fades back in
        /// over <paramref name="fadeSeconds"/> (0 restores it at once).
        /// </summary>
        internal bool ReleaseGroup(CanvasGroup group, float fadeSeconds)
        {
            if (group == null)
                return false;

            _groups.Remove(group);
            bool released = HudSuppressionRegistry.Release(group, HudSuppressionHolders.RoundEndReport, fadeSeconds);
            if (released)
                TrackFadeIn(group);
            return released;
        }

        /// <summary>
        /// Hand back everything the report holds: groups fade back in over
        /// <paramref name="fadeSeconds"/>, 0 restoring them at once and ending any fade-out the
        /// report started; objects come back at once.
        /// </summary>
        internal void ReleaseAll(float fadeSeconds)
        {
            // Release by holder, not by list: anything the takeover still holds stays hidden until
            // it releases too, and the original state is written back exactly once, by whoever
            // releases last (#451).
            HudSuppressionRegistry.ReleaseAll(HudSuppressionHolders.RoundEndReport, fadeSeconds);
            HudSuppressionRegistry.ReleaseAllObjects(HudSuppressionHolders.RoundEndReport);
            // Only a group the report was last on fades in; one another holder keeps does not.
            for (int i = 0; i < _groups.Count; i++)
                TrackFadeIn(_groups[i]);
            _groups.Clear();
            _objects.Clear();
        }

        /// <summary>
        /// The round reset: hand back everything the report holds at once, and land every fade-in
        /// its earlier timed releases still run, so no holder and no fade of the report's is left.
        /// A group another holder has taken since is left to that holder. Returns how many fade-ins
        /// it landed.
        /// </summary>
        internal int ForceRestore()
        {
            ReleaseAll(0f);

            int landed = 0;
            for (int i = 0; i < _fadingIn.Count; i++)
            {
                CanvasGroup group = _fadingIn[i];
                // A fade-in has no holder: a hold that arrives during one adopts its snapshot and ends
                // it, so a group another holder re-took is not fading in and is skipped here.
                if (!HudSuppressionRegistry.IsFadingIn(group) || HudSuppressionRegistry.IsSuppressed(group))
                    continue;

                // The instant hold adopts the fade-in's snapshot and drops the fade; the instant last
                // release then writes that snapshot back this frame (alpha, inputs, element target).
                HudSuppressionRegistry.Suppress(group, HudSuppressionHolders.RoundEndReport, null, 0f);
                HudSuppressionRegistry.Release(group, HudSuppressionHolders.RoundEndReport, 0f);
                landed++;
            }

            _fadingIn.Clear();
            return landed;
        }

        private void TrackFadeIn(CanvasGroup group)
        {
            if (HudSuppressionRegistry.IsFadingIn(group) && !_fadingIn.Contains(group))
                _fadingIn.Add(group);
        }
    }
}
