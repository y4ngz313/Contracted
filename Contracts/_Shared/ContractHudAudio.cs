using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>#1343. Local-only one-shots on vanilla's UI source; never owns a source or RPC. #1684: the loose UI
    /// clips belong to ContractHudClipLibrary; this only resolves and plays them.</summary>
    internal static class ContractHudAudio
    {
        private static readonly ContractHudAudioCooldown Cooldown = new ContractHudAudioCooldown();
        private static readonly ContractHudClipAlternation Alternation = new ContractHudClipAlternation();

        // The same clips also play independently of the live card, e.g. on the round report.
        internal static void PlayCard(ContractHudAudioKind kind)
        {
            if (ContractHUDManager.CardAudioVisible())
                PlayVisible(kind, card: true);
        }

        internal static void Play(ContractHudAudioKind kind)
        {
            if (ContractHUDManager.HudAudioVisible())
                PlayVisible(kind);
        }

        private static AudioClip CardClip(ContractHudAudioKind kind)
        {
            var resolve = HudPresentationPreferences.ObjectiveClip;
            if (resolve == null)
                return null;
            return kind switch
            {
                ContractHudAudioKind.Arrival => resolve(HudObjectiveCue.Arrival),
                ContractHudAudioKind.ObjectiveComplete or ContractHudAudioKind.ObjectiveAdvance => resolve(HudObjectiveCue.Step),
                ContractHudAudioKind.SideComplete => resolve(HudObjectiveCue.Side),
                ContractHudAudioKind.ObjectiveFinalComplete => resolve(HudObjectiveCue.Final),
                _ => null
            };
        }

        private static void PlayVisible(ContractHudAudioKind kind, bool card = false)
        {
            if (ContractsBootstrap.ContractHudAudioEnabled == null || !ContractsBootstrap.ContractHudAudioEnabled.Value
                || ContractsBootstrap.ContractHudAudioVolume == null)
                return;

            HUDManager hud = HUDManager.Instance;
            if (hud == null || hud.UIAudio == null || !hud.UIAudio.isActiveAndEnabled)
                return;

            AudioClip clip = card ? CardClip(kind) : null;
            // The row tracker already announces a step. Its later cursor movement must not play it again.
            if (clip != null && kind == ContractHudAudioKind.ObjectiveAdvance)
                return;
            bool themed = clip != null;
            bool fallback = false;
            if (!themed)
                clip = Resolve(hud, Alternation.Next(kind), out fallback);
            float master = ContractsBootstrap.ContractHudAudioVolume.Value;
            float volume = themed ? Mathf.Clamp01(master) : ContractHudAudioPolicy.EffectiveVolume(kind, master, fallback);
            if (clip == null || !(volume > 0f) || !Cooldown.TryBegin(kind, Time.realtimeSinceStartupAsDouble, audible: true))
                return;

            // #1684: only a click that actually plays moves the step click's turn.
            if (!themed)
                Alternation.Played(kind);
            hud.UIAudio.PlayOneShot(clip, volume);
            if (themed)
                ContractsBootstrap.Log?.LogDebug($"[ContractHUD] {kind} played {clip.name} on frame {Time.frameCount} at pitch {hud.UIAudio.pitch}.");
        }

        /// <summary>
        /// The one clip resolver. #1684: a loose slot's loaded clip, else the vanilla HUDManager clip it falls back to
        /// (<paramref name="fallback"/> set, so the cue keeps its pre-#1684 gain); a vanilla slot resolves directly.
        /// </summary>
        private static AudioClip Resolve(HUDManager hud, ContractHudAudioClip slot, out bool fallback)
        {
            AudioClip loose = ContractHudClipLibrary.Get(slot);
            fallback = loose == null && ContractHudAudioPolicy.FileName(slot) != null;
            if (loose != null)
                return loose;
            return ContractHudAudioPolicy.Fallback(slot) switch
            {
                ContractHudAudioClip.Scan => hud.scanSFX,
                ContractHudAudioClip.ScrapTally => hud.addToScrapTotalSFX,
                ContractHudAudioClip.ScrapFinish => hud.finishAddingToTotalSFX,
                ContractHudAudioClip.TipFirst => FirstClip(hud.tipsSFX),
                ContractHudAudioClip.WarningFirst => FirstClip(hud.warningSFX),
                ContractHudAudioClip.CollectedScrapSmall => hud.displayCollectedScrapSFXSmall,
                ContractHudAudioClip.DecreaseXp => hud.decreaseXPSFX,
                _ => null
            };
        }

        private static AudioClip FirstClip(AudioClip[] clips) => clips != null && clips.Length > 0 ? clips[0] : null;
    }
}
