using System.IO;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>#1343. Client-local HUD one-shots, separate from the card's looping typewriter.</summary>
    internal enum ContractHudAudioKind
    {
        Arrival,
        ObjectiveAdvance,
        ObjectiveComplete,
        OptionalReveal,
        PityBlink,
        /// <summary>#1614. A FAULT section's first reveal.</summary>
        FaultReveal,
        /// <summary>#1614. A live completion of any in-card section.</summary>
        SideComplete,
        // #1614 P5: the escalation belt's edges (ContractHudBeltEdgeTracker). Appended after main's kinds, so earlier
        // kinds keep their cooldown slots.
        EscalationArrived,
        EscalationAdvanced,
        EscalationFailed,
        /// <summary>#1684. The card's main row turning failed; appended so earlier kinds keep their cooldown slots.</summary>
        ObjectiveFailed,
        /// <summary>#1684. The last step before "Return to orbit" completing; appended after ObjectiveFailed.</summary>
        ObjectiveFinalComplete
    }

    /// <summary>
    /// The clip slot a cue plays: a vanilla HUDManager clip, whose field and guarded array index the Unity adapter
    /// resolves, or (#1684, appended) a loose clip from ContractAudio\UI (<see cref="ContractHudAudioPolicy.FileName"/>)
    /// that falls back to a vanilla slot until it loads (<see cref="ContractHudAudioPolicy.Fallback"/>).
    /// </summary>
    internal enum ContractHudAudioClip
    {
        None,
        Scan,
        ScrapTally,
        ScrapFinish,
        TipFirst,
        /// <summary>#1614. <c>warningSFX[0]</c>, vanilla's DisplayTip warning one-shot.</summary>
        WarningFirst,
        /// <summary>#1614. <c>displayCollectedScrapSFXSmall</c>, vanilla's small scrap-collected confirm.</summary>
        CollectedScrapSmall,
        /// <summary>#1684. <c>decreaseXPSFX</c>, vanilla's XP-loss sting.</summary>
        DecreaseXp,
        /// <summary>#1684. <c>new_objective_ufx_1.ogg</c>: a side objective appears on the card.</summary>
        NewObjective,
        /// <summary>#1684. <c>ui_click_mx_2.ogg</c>: the step click's first turn.</summary>
        Click2,
        /// <summary>#1684. <c>ui_click_mx_3.ogg</c>: the step click's second turn.</summary>
        Click3,
        /// <summary>#1684. <c>ui_submit_mx_4.ogg</c>: the final step.</summary>
        Submit4,
        /// <summary>#1684. <c>ui_submit_mx_5.ogg</c>: a step failed.</summary>
        Submit5
    }

    /// <summary>Unity-free cue routing, mix and cooldown policy. The runtime resolves actual clips.</summary>
    internal static class ContractHudAudioPolicy
    {
        internal const double PerKindCooldownSeconds = .5;
        internal const double GlobalCooldownSeconds = .15;
        internal const int KindCount = 12;
        /// <summary>#1684. Every <see cref="ContractHudAudioClip"/> value; the loose-clip library indexes by it.</summary>
        internal const int ClipCount = 13;

        /// <summary>The clip slot a cue plays. #1684: <paramref name="alternate"/> is the step click's turn
        /// (<see cref="ContractHudClipAlternation"/>); every other kind ignores it.</summary>
        internal static ContractHudAudioClip Clip(ContractHudAudioKind kind, bool alternate = false) => kind switch
        {
            ContractHudAudioKind.Arrival => ContractHudAudioClip.Scan,
            ContractHudAudioKind.ObjectiveAdvance => ContractHudAudioClip.ScrapTally,
            // #1684: a step completing while another is open clicks, alternating between two clips per played click.
            ContractHudAudioKind.ObjectiveComplete => alternate ? ContractHudAudioClip.Click3 : ContractHudAudioClip.Click2,
            ContractHudAudioKind.OptionalReveal => ContractHudAudioClip.NewObjective,
            ContractHudAudioKind.PityBlink => ContractHudAudioClip.TipFirst,
            ContractHudAudioKind.FaultReveal => ContractHudAudioClip.WarningFirst,
            ContractHudAudioKind.SideComplete => ContractHudAudioClip.CollectedScrapSmall,
            // #1614 P5: an advance is the card's own objective tally. A belt failure stays silent; #1684's
            // ObjectiveFailed cue on the card's main row is the one fail sting, so a lost row never plays twice.
            ContractHudAudioKind.EscalationArrived => ContractHudAudioClip.WarningFirst,
            ContractHudAudioKind.EscalationAdvanced => ContractHudAudioClip.ScrapTally,
            ContractHudAudioKind.EscalationFailed => ContractHudAudioClip.None,
            ContractHudAudioKind.ObjectiveFailed => ContractHudAudioClip.Submit5,
            ContractHudAudioKind.ObjectiveFinalComplete => ContractHudAudioClip.Submit4,
            _ => ContractHudAudioClip.None
        };

        /// <summary>#1684. Whether a kind takes turns between two clips (<see cref="ContractHudClipAlternation"/>).</summary>
        internal static bool Alternates(ContractHudAudioKind kind) => Clip(kind) != Clip(kind, alternate: true);

        /// <summary>The mix level of the clip <see cref="Clip"/> names. #1684: the loose clips play at 1, as authored.</summary>
        internal static float Gain(ContractHudAudioKind kind) => kind switch
        {
            ContractHudAudioKind.Arrival => .30f,
            ContractHudAudioKind.ObjectiveAdvance => .25f,
            ContractHudAudioKind.ObjectiveComplete => 1f,
            ContractHudAudioKind.OptionalReveal => 1f,
            ContractHudAudioKind.PityBlink => .18f,
            ContractHudAudioKind.FaultReveal => .22f,
            ContractHudAudioKind.SideComplete => .30f,
            ContractHudAudioKind.EscalationArrived => .30f,
            ContractHudAudioKind.EscalationAdvanced => .25f,
            ContractHudAudioKind.EscalationFailed => 0f,
            ContractHudAudioKind.ObjectiveFailed => 1f,
            ContractHudAudioKind.ObjectiveFinalComplete => 1f,
            _ => 0f
        };

        /// <summary>
        /// #1684. The mix level while a loose clip's vanilla stand-in plays (the clip has not loaded yet, or its file is
        /// missing): the gain the kind played that vanilla clip at before #1684. A kind with a vanilla clip keeps its
        /// <see cref="Gain"/>.
        /// </summary>
        internal static float FallbackGain(ContractHudAudioKind kind) => kind switch
        {
            ContractHudAudioKind.OptionalReveal => .20f,
            ContractHudAudioKind.ObjectiveComplete or ContractHudAudioKind.ObjectiveFinalComplete => .40f,
            ContractHudAudioKind.ObjectiveFailed => .20f,
            _ => Gain(kind)
        };

        /// <summary>#1684. The file a loose clip slot loads from ContractAudio\UI; null for a vanilla HUDManager slot.</summary>
        internal static string FileName(ContractHudAudioClip clip) => clip switch
        {
            ContractHudAudioClip.NewObjective => "new_objective_ufx_1.ogg",
            ContractHudAudioClip.Click2 => "ui_click_mx_2.ogg",
            ContractHudAudioClip.Click3 => "ui_click_mx_3.ogg",
            ContractHudAudioClip.Submit4 => "ui_submit_mx_4.ogg",
            ContractHudAudioClip.Submit5 => "ui_submit_mx_5.ogg",
            _ => null
        };

        /// <summary>#1684. The vanilla HUDManager slot a loose clip plays until it loads, or for the session when its
        /// file is missing: the clip its kind played before #1684. A vanilla slot is its own fallback.</summary>
        internal static ContractHudAudioClip Fallback(ContractHudAudioClip clip) => clip switch
        {
            ContractHudAudioClip.NewObjective => ContractHudAudioClip.ScrapTally,
            ContractHudAudioClip.Click2 or ContractHudAudioClip.Click3 or ContractHudAudioClip.Submit4 => ContractHudAudioClip.ScrapFinish,
            ContractHudAudioClip.Submit5 => ContractHudAudioClip.DecreaseXp,
            _ => clip
        };

        /// <summary>
        /// #1684. Where a contract HUD UI file (the loose one-shots and the typewriter loop) may sit, in lookup order:
        /// ContractAudio\UI beside the DLL, under either package folder name, under the plugins root, then under the
        /// game folder. Engine-free so the fixture pins it; ContractHudClipLibrary.ResolvePath supplies the live roots
        /// and picks the first file that exists.
        /// </summary>
        internal static string[] CandidatePaths(string assemblyDir, string pluginPath, string baseDirectory, string fileName)
            => new[]
            {
                Path.Combine(assemblyDir, "ContractAudio", "UI", fileName),
                Path.Combine(pluginPath, "Y4NGZ-Contracted", "ContractAudio", "UI", fileName),
                Path.Combine(pluginPath, "y4ngz-Y4NGZCompany", "ContractAudio", "UI", fileName),
                Path.Combine(pluginPath, "ContractAudio", "UI", fileName),
                Path.Combine(baseDirectory, "ContractAudio", "UI", fileName)
            };

        /// <summary>#1614. The first-reveal cue of an in-card section: the OPTIONAL tally or the FAULT warning.</summary>
        internal static ContractHudAudioKind SideReveal(ContractHudSideKind kind)
            => kind == ContractHudSideKind.Fault ? ContractHudAudioKind.FaultReveal : ContractHudAudioKind.OptionalReveal;

        /// <summary>The cue's volume under the master. #1684: <paramref name="fallback"/> is a loose clip's vanilla
        /// stand-in playing, at <see cref="FallbackGain"/>.</summary>
        internal static float EffectiveVolume(ContractHudAudioKind kind, float master, bool fallback = false)
        {
            if (!(master > 0f))
                return 0f;
            return (fallback ? FallbackGain(kind) : Gain(kind)) * (master < 1f ? master : 1f);
        }

        /// <summary>One-shot events belong to the visible transition, never to hidden history.</summary>
        internal static bool TransitionAudible(bool visibleOnPoll, bool hiddenSinceLastPoll)
            => visibleOnPoll && !hiddenSinceLastPoll;

        /// <summary>
        /// #1614 P5. The one cue a belt poll plays: an arrival over a failure over an advance. False for no edge
        /// or a new line alone (the crashed ship's line, whose sound belongs to its side section).
        /// </summary>
        internal static bool TryBeltCue(ContractHudBeltEdges edges, out ContractHudAudioKind kind)
        {
            if ((edges & ContractHudBeltEdges.Arrived) != 0) kind = ContractHudAudioKind.EscalationArrived;
            else if ((edges & ContractHudBeltEdges.Failed) != 0) kind = ContractHudAudioKind.EscalationFailed;
            else if ((edges & ContractHudBeltEdges.Advanced) != 0) kind = ContractHudAudioKind.EscalationAdvanced;
            else
            {
                kind = default;
                return false;
            }
            return true;
        }

        /// <summary>
        /// #1684. The one cue a card poll's step plays (<see cref="ContractHudRowFeedbackTracker.StepCueThisObserve"/>):
        /// a failure, the final step or an intermediate step. False when no step changed, including "Return to orbit"
        /// completing alone.
        /// </summary>
        internal static bool TryStepCue(ContractHudStepCue cue, out ContractHudAudioKind kind)
        {
            switch (cue)
            {
                case ContractHudStepCue.Failed:
                    kind = ContractHudAudioKind.ObjectiveFailed;
                    return true;
                case ContractHudStepCue.Final:
                    kind = ContractHudAudioKind.ObjectiveFinalComplete;
                    return true;
                case ContractHudStepCue.Intermediate:
                    kind = ContractHudAudioKind.ObjectiveComplete;
                    return true;
                default:
                    kind = default;
                    return false;
            }
        }

        /// <summary>
        /// #1684. Whether a completed row's checkbox fill plays the <see cref="ContractHudAudioKind.ObjectiveAdvance"/>
        /// tick. "Return to orbit" completing plays nothing, so its fill animates without the tick.
        /// </summary>
        internal static bool PlaysAdvanceTick(in MoonContractObjective completed)
            => !ContractHudRowFeedback.IsReturnRow(completed);
    }

    /// <summary>Per-local-peer one-shot timing; rejected/inaudible cues never move either window.</summary>
    internal sealed class ContractHudAudioCooldown
    {
        private readonly double[] _lastByKind = new double[ContractHudAudioPolicy.KindCount];
        private double _lastGlobal = double.NegativeInfinity;

        internal ContractHudAudioCooldown()
        {
            for (int i = 0; i < _lastByKind.Length; i++)
                _lastByKind[i] = double.NegativeInfinity;
        }

        /// <summary>Consumes the cue only when visible, enabled, nonzero and equipped with a live
        /// source and clip. Callers decide eligibility before this; no audio is queued for later.</summary>
        internal bool TryBegin(ContractHudAudioKind kind, double now, bool audible)
        {
            int index = (int)kind;
            if (!audible || (uint)index >= (uint)_lastByKind.Length || !(now >= 0d)
                || now - _lastGlobal < ContractHudAudioPolicy.GlobalCooldownSeconds
                || now - _lastByKind[index] < ContractHudAudioPolicy.PerKindCooldownSeconds)
                return false;

            _lastGlobal = now;
            _lastByKind[index] = now;
            return true;
        }
    }

    /// <summary>
    /// #1684. Per-local-peer turn of an alternating cue (the step click): each click that actually plays hands the next
    /// one the other clip, so a click the gates or cooldowns dropped keeps its clip for the next attempt.
    /// </summary>
    internal sealed class ContractHudClipAlternation
    {
        private bool _alternate;

        /// <summary>The clip slot <paramref name="kind"/> plays next; reading it never moves the turn.</summary>
        internal ContractHudAudioClip Next(ContractHudAudioKind kind) => ContractHudAudioPolicy.Clip(kind, _alternate);

        /// <summary>Records that <paramref name="kind"/> played; an alternating kind's next play takes the other clip.</summary>
        internal void Played(ContractHudAudioKind kind)
        {
            if (ContractHudAudioPolicy.Alternates(kind))
                _alternate = !_alternate;
        }
    }
}
