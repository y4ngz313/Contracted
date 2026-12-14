using System;
using UnityEngine;
using Y4NGZCompany.Experience.UITheme;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The contract card's and alert belt's hold on the active HUD theme package: one Core
    /// <see cref="HudSurfaceSlot"/> for the card (<see cref="HudSurface.ContractCard"/>) and one for the
    /// belt (<see cref="HudSurface.EscalationBelt"/>). While a slot is unthemed Contracted draws its own
    /// Vanilla view and plays nothing on it; while it is themed Contracted still writes its own content
    /// into that view, the theme owns its presentation, and Contracted raises motion cues on it: the
    /// card's <see cref="HudMotionCue.Intro"/> at the arrival wipe and its <see cref="HudMotionCue.Hide"/>
    /// whenever its presentation resets (hide, round reset, arrival restart), and the belt's
    /// Show, Escalate, Warning and Hide on its transitions (<see cref="ContractHudBeltCuePolicy"/>). A new
    /// belt attachment (a theme switch or re-bind) also hears the belt's steady state once
    /// (<see cref="BeltSteadyCues"/>). The arrival wipe, hold and flight timing stays
    /// Contracted's in every theme.
    ///
    /// <para>Re-resolves on <see cref="HudThemePackages.Changed"/> only, never per frame. Only Core
    /// types and <see cref="Transform"/> references, so the headless fixture drives this class.</para>
    /// </summary>
    internal sealed class ContractHudThemeBinding
    {
        private readonly HudSurfaceSlot _card = new HudSurfaceSlot(HudSurface.ContractCard);
        private readonly HudSurfaceSlot _belt = new HudSurfaceSlot(HudSurface.EscalationBelt);

        internal HudSurfaceSlot Card => _card;
        internal HudSurfaceSlot Belt => _belt;

        /// <summary>
        /// Raised once at the end of a package change that replaced the card's or the belt's
        /// attachment. A HUD theme switch raises no colour-preset repaint, so the owner relays the card
        /// out here for the new theme's belt placement.
        /// </summary>
        internal Action Restyled;

        /// <summary>
        /// Raised once at the end of a package change that moved the drawn HUD theme
        /// (<see cref="UiThemeState.CurrentHudTheme"/>), after <see cref="Restyled"/>: the old theme's attachments
        /// have handed back the stock they held and the new theme's have attached, so the owner's repaint in the new
        /// theme's card ink is the last colour write. A switch whose effective colour preset stays Default raises no
        /// <see cref="UiThemeState.ThemeChanged"/>, so nothing else repaints the card.
        /// </summary>
        internal Action ThemeSwitched;

        // The drawn HUD theme at Subscribe or at the last ThemeSwitched.
        private HudTheme _drawnTheme;

        /// <summary>
        /// The belt's steady cues (<see cref="ContractHudBeltCuePolicy.Steady"/>), read once each
        /// time the belt's slot gets a new attachment and played on it through <see cref="PlayBeltCues"/>,
        /// so an attachment that missed the belt's transitions starts in its state (a lethal strip's
        /// Warning). Null replays nothing.
        /// </summary>
        internal Func<ContractHudBeltCues> BeltSteadyCues;

        /// <summary>Follows package changes until <see cref="Unsubscribe"/>, from the drawn HUD theme in effect now.</summary>
        internal void Subscribe()
        {
            _drawnTheme = UiThemeState.CurrentHudTheme;
            HudThemePackages.Changed += Sync;
        }

        /// <summary>Stops following package changes and releases both views (owner teardown).</summary>
        internal void Unsubscribe()
        {
            HudThemePackages.Changed -= Sync;
            Unbind();
        }

        /// <summary>The card shell was built: binds its root, attaching the theme's card renderer if any.</summary>
        internal void BindCard(Transform cardRoot) => _card.Bind(cardRoot);

        /// <summary>
        /// The card's sections were built: binds the belt's root, then tells the card's attachment its
        /// structure changed (the belt and sections now sit under it). A new belt attachment hears the
        /// belt's steady cues (<see cref="BeltSteadyCues"/>).
        /// </summary>
        internal void BindBelt(Transform beltRoot)
        {
            HudSurfaceAttachment belt = _belt.Attachment;
            AttachBelt(beltRoot);
            ReplayBeltState(belt);
        }

        /// <summary>Contracted finished a relayout of the card, which also lays out the belt.</summary>
        internal void RefreshLayout()
        {
            _card.Refresh();
            _belt.Refresh();
        }

        /// <summary>The belt's content or activity changed.</summary>
        internal void RefreshBelt() => _belt.Refresh();

        /// <summary>
        /// Contracted rewrote the card's and belt's colours or fonts: both attachments re-assert
        /// their own.
        /// </summary>
        internal void RefreshStyle()
        {
            _card.Refresh();
            _belt.Refresh();
        }

        /// <summary>Plays <paramref name="cue"/> on the card's attachment; its seconds, or 0 unthemed.</summary>
        internal float PlayCard(HudMotionCue cue) => Play(_card, cue);

        /// <summary>Plays <paramref name="cue"/> on the belt's attachment; its seconds, or 0 unthemed.</summary>
        internal float PlayBelt(HudMotionCue cue) => Play(_belt, cue);

        /// <summary>
        /// One belt transition's cues, to the belt: Show, Escalate, Warning, then Hide; Warning also
        /// goes to the card while its attachment is a prefab card (<see cref="IHudContractCardView"/>).
        /// </summary>
        internal void PlayBeltCues(ContractHudBeltCues cues)
        {
            if ((cues & ContractHudBeltCues.Show) != 0) PlayBelt(HudMotionCue.Show);
            if ((cues & ContractHudBeltCues.Escalate) != 0) PlayBelt(HudMotionCue.Escalate);
            if ((cues & ContractHudBeltCues.Warning) != 0)
            {
                PlayBelt(HudMotionCue.Warning);
                // A plain card attachment may read any timed cue as its intro, so only a prefab card hears it.
                if (_card.Attachment is IHudContractCardView)
                    Play(_card, HudMotionCue.Warning);
            }
            if ((cues & ContractHudBeltCues.Hide) != 0) PlayBelt(HudMotionCue.Hide);
        }

        /// <summary>
        /// The shell is about to be destroyed: disposes both attachments while the views still exist,
        /// the belt first because it lives under the card.
        /// </summary>
        internal void Unbind()
        {
            _belt.Unbind();
            _card.Unbind();
        }

        /// <summary>
        /// A package change. The belt lives under the card, so a new card renderer releases the belt
        /// before the card and attaches it after the card, as <see cref="Unbind"/> and the shell
        /// rebuild do, and the new card attachment is refreshed once the belt sits under it
        /// (<see cref="BindBelt"/>). A change that keeps the card renderer syncs only what differs. Either
        /// way a new belt attachment hears the belt's steady cues once, then <see cref="Restyled"/> follows
        /// once when an attachment changed and <see cref="ThemeSwitched"/> once when the drawn HUD theme moved.
        /// </summary>
        private void Sync()
        {
            HudSurfaceAttachment card = _card.Attachment;
            HudSurfaceAttachment belt = _belt.Attachment;
            if (ReferenceEquals(_card.Renderer, HudThemePackages.RendererFor(HudSurface.ContractCard)))
            {
                _belt.Sync();
                _card.Sync();
            }
            else
            {
                Transform beltRoot = _belt.Root;
                _belt.Unbind();
                _card.Sync();
                // Unity's null check: a belt root destroyed with the card stays released, as Sync releases it.
                if (beltRoot != null)
                    AttachBelt(beltRoot);
            }
            ReplayBeltState(belt);
            if (!ReferenceEquals(card, _card.Attachment) || !ReferenceEquals(belt, _belt.Attachment))
                Restyled?.Invoke();
            HudTheme drawn = UiThemeState.CurrentHudTheme;
            if (drawn != _drawnTheme)
            {
                _drawnTheme = drawn;
                ThemeSwitched?.Invoke();
            }
        }

        private void AttachBelt(Transform beltRoot)
        {
            _belt.Bind(beltRoot);
            _card.Refresh();
        }

        // Contracted raises belt cues on transitions only, so an attachment made after them
        // (theme switch, re-bind) would start at its rest pose, unwarned, while the belt is lethal. A belt
        // slot whose attachment is new since previous gets the belt's steady cues once; the same or no
        // attachment gets nothing.
        private void ReplayBeltState(HudSurfaceAttachment previous)
        {
            HudSurfaceAttachment current = _belt.Attachment;
            if (current != null && !ReferenceEquals(previous, current) && BeltSteadyCues != null)
                PlayBeltCues(BeltSteadyCues());
        }

        // No attachment, or a root destroyed with the HUD (Unity's null check): nothing is called and the
        // cue lasts 0 s. A throwing theme is isolated; NaN, infinite or negative seconds read as 0.
        private static float Play(HudSurfaceSlot slot, HudMotionCue cue)
        {
            HudSurfaceAttachment attachment = slot.Attachment;
            if (attachment == null || slot.Root == null)
                return 0f;
            float seconds;
            try
            {
                seconds = attachment.Play(cue);
            }
            catch (Exception ex)
            {
                if (LogGate.Once("Contracted.HudTheme.playFailed." + slot.Surface + "." + cue))
                {
                    Debug.LogWarning(
                        $"[MoonContracts] HUD theme {slot.Surface} failed to play {cue}: {ex.Message}; " +
                        "that cue lasts 0 s and the card keeps its own timing; check the theme package.");
                }
                return 0f;
            }
            return seconds > 0f && !float.IsInfinity(seconds) ? seconds : 0f;
        }
    }
}
