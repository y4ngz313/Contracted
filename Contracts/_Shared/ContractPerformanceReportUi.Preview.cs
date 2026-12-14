using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1203: the parts of the debug report preview that need the report's own private state -
    /// the preview's sequence handle, and opening and closing the vanilla endgame panel. The
    /// orchestration (sample, refusals, save and restore) is <see cref="PerformanceReportPreview"/>.
    /// </summary>
    internal static partial class ContractPerformanceReportUi
    {
        private static Coroutine _previewSequence;
        private static HUDManager _previewSequenceHost;
        private static IPerformanceReportCells _previewCells;

        private static IEnumerable<PerformanceReportNoteEntry> GetPreviewXpNoteCandidates(
            ContractPerformanceReportData report,
            int playerIndex)
        {
            IReadOnlyList<PerformanceReportNoteEntry>[] candidates = report?.PreviewXpNoteCandidates;
            // Never null for a preview slot: null would fall through to this round's stats.
            return candidates != null && playerIndex >= 0 && playerIndex < candidates.Length && candidates[playerIndex] != null
                ? candidates[playerIndex]
                : Array.Empty<PerformanceReportNoteEntry>();
        }

        // A retried apply or a replaced preview must not leave an earlier sequence animating
        // cells the new pass has already destroyed.
        private static void StartPreviewSequence(HUDManager hud, IPerformanceReportCells cells, int boxCount)
        {
            StopPreviewSequence();
            _previewSequenceHost = hud;
            _previewCells = cells;
            _previewSequence = hud.StartCoroutine(AnimateQuotaNumbers(hud, cells, boxCount, preview: true));
        }

        /// <summary>
        /// Stops the preview's sequence wherever it is. A stopped coroutine never runs its
        /// finally block, so (#1523 G3f) a themed report's reveal ends here, so its tiles show
        /// their settled values.
        /// </summary>
        internal static void StopPreviewSequence()
        {
            if (_previewSequence != null && _previewSequenceHost != null)
                _previewSequenceHost.StopCoroutine(_previewSequence);

            _previewCells?.End();
            _previewSequence = null;
            _previewSequenceHost = null;
            _previewCells = null;
        }

        /// <summary>
        /// Starts the vanilla endgame panel the way the round end does. #1684 S5: the trigger is stamped by
        /// <see cref="NoteEndgameStatsTrigger"/>; the caller begins the preview's epoch
        /// (<see cref="BeginEndgameStatsEpoch"/>) before the apply whose sequence follows this clip. Any frame phase
        /// may call this, the preview's end of frame included: the epoch reads the clip only two frames after the
        /// trigger's (<see cref="EndgameStatsTriggerEpoch.IsTriggerCurrent"/>).
        /// </summary>
        internal static void OpenPreviewPanel(HUDManager hud)
        {
            Animator animator = hud != null ? hud.endgameStatsAnimator : null;
            if (animator == null)
                return;

            animator.SetTrigger(IsChallengeFile()
                ? VanillaEndgameStatsDisplayChallengeTriggerName
                : VanillaEndgameStatsDisplayTriggerName);
        }

        /// <summary>
        /// Hands the endgame animator back: an unconsumed display trigger dropped, and a panel
        /// still open seeked to the point the report treats as closed, from where the clip
        /// finishes on its own. Never seeks backwards.
        /// </summary>
        internal static void ClosePreviewPanel(HUDManager hud)
        {
            Animator animator = hud != null ? hud.endgameStatsAnimator : null;
            if (animator == null)
                return;

            animator.ResetTrigger(VanillaEndgameStatsDisplayTriggerName);
            animator.ResetTrigger(VanillaEndgameStatsDisplayChallengeTriggerName);
            if (!animator.isActiveAndEnabled)
                return;

            AnimatorStateInfo state = GetEndgameStatsState(animator);
            if (!IsEndgameStatsState(state) || state.normalizedTime >= ReportClosedAnimatorNormalizedTime)
                return;

            animator.Play(state.fullPathHash, 0, ReportClosedAnimatorNormalizedTime);
            animator.Update(0f);
        }

        /// <summary>True while the vanilla endgame panel is open, whoever opened it.</summary>
        internal static bool IsEndgameStatsPanelOpen(HUDManager hud)
        {
            Animator animator = hud != null ? hud.endgameStatsAnimator : null;
            if (animator == null || !animator.isActiveAndEnabled)
                return false;

            AnimatorStateInfo state = GetEndgameStatsState(animator);
            return IsEndgameStatsState(state) && state.normalizedTime < ReportClosedAnimatorNormalizedTime;
        }

        /// <summary>
        /// #1614: true while the endgame panel is at rest - not open, or open and past its intro
        /// (#1684 S5: the clip's 0.05 s scale-in). Inside the intro the panel is still scaling down
        /// to its resting size. This is the panel's pose only, whoever's clip it is: a finished clip
        /// rests at full size, so unlike the report clock it reads any stats state.
        /// </summary>
        internal static bool IsEndgameStatsPanelSettled(HUDManager hud)
        {
            Animator animator = hud != null ? hud.endgameStatsAnimator : null;
            if (animator == null || !animator.isActiveAndEnabled)
                return true;
            if (animator.IsInTransition(0))
                return false;

            return !IsEndgameStatsState(animator.GetCurrentAnimatorStateInfo(0))
                || (TryGetEndgameStatsClipSeconds(hud, out float seconds) && seconds >= IntroSettleSeconds);
        }

        /// <summary>
        /// #1684 S5: true while the endgame panel plays a stats clip short of its body fade
        /// (<see cref="BodyFadeStartSeconds"/>), where a replacement preview sample still shows. A
        /// closed panel, or one at or past the fade, needs a fresh clip for the new sample.
        /// </summary>
        internal static bool IsEndgameStatsBodyShowing(HUDManager hud)
        {
            return TryGetEndgameStatsClipSeconds(hud, out float seconds) && seconds < BodyFadeStartSeconds;
        }

        /// <summary>
        /// #1614: the endgame panel's pose, for the preview's measure line. The report root's
        /// scale is there too: the clip may scale a child of the animator rather than its own.
        /// </summary>
        internal static string DescribeEndgameStatsPose(HUDManager hud)
        {
            Animator animator = hud != null ? hud.endgameStatsAnimator : null;
            if (animator == null)
                return "animator=<null>";

            Vector3 scale = animator.transform.lossyScale;
            RectTransform reportRoot = FindReportRoot(hud, null);
            Vector3 rootScale = reportRoot != null ? reportRoot.lossyScale : Vector3.zero;
            string pose = $"endgameStatsLossyScale=({scale.x:G4},{scale.y:G4},{scale.z:G4}), " +
                $"reportRoot='{DescribeTransform(reportRoot)}', reportRootLossyScale=({rootScale.x:G4},{rootScale.y:G4},{rootScale.z:G4})";
            if (!animator.isActiveAndEnabled)
                return "animator=inactive, " + pose;

            AnimatorStateInfo state = GetEndgameStatsState(animator);
            return $"statsState={IsEndgameStatsState(state)}, normalized={state.normalizedTime:0.000}, " +
                $"inTransition={animator.IsInTransition(0)}, " + pose;
        }

        // Mid-transition the current state is still the idle one, so the state being entered
        // is the one that decides.
        private static AnimatorStateInfo GetEndgameStatsState(Animator animator)
        {
            return animator.IsInTransition(0)
                ? animator.GetNextAnimatorStateInfo(0)
                : animator.GetCurrentAnimatorStateInfo(0);
        }

        private static bool IsEndgameStatsState(AnimatorStateInfo state)
        {
            return state.shortNameHash == Animator.StringToHash(VanillaEndgameStatsStateName)
                || state.shortNameHash == Animator.StringToHash(VanillaEndgameStatsChallengeStateName);
        }

        private static bool IsChallengeFile()
        {
            return StartOfRound.Instance != null && StartOfRound.Instance.isChallengeFile;
        }
    }
}
