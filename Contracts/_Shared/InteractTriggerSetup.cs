using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.UI;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Configures vanilla InteractTriggers that contract and escalation props add at runtime.
    /// </summary>
    internal static class InteractTriggerSetup
    {
        /// <summary>Vanilla's own <c>timeToHold</c> default, for triggers that never hold.</summary>
        internal const float VanillaHoldSeconds = 0.5f;

        /// <param name="applyHoverIcons">False leaves <c>hoverIcon</c> and <c>disabledHoverIcon</c> as they are.</param>
        internal static void ConfigureCommonTrigger(InteractTrigger trigger, bool holdInteraction, float holdSeconds, bool applyHoverIcons = true)
        {
            trigger.oneHandedItemAllowed = true;
            trigger.twoHandedItemAllowed = true;
            trigger.holdInteraction = holdInteraction;
            trigger.timeToHold = Mathf.Max(0.05f, holdSeconds);
            trigger.timeToHoldSpeedMultiplier = 1f;
            trigger.interactCooldown = true;
            trigger.cooldownTime = 0.18f;
            trigger.disableTriggerMesh = true;
            // InteractTrigger declares hoverTip/disabledHoverTip as plain strings with no
            // initialiser, so a runtime AddComponent leaves them null. Vanilla
            // PlayerControllerB.SetHoverTipAndCurrentInteractTrigger assigns cursorTip.text from
            // disabledHoverTip whenever the trigger is not interactable and then calls
            // cursorTip.text.Replace("[LMB]", "[E]") unconditionally, so a null tip throws an NRE out
            // of LateUpdate - skipping arm placement, SetWhoToSpectate and every LateUpdate postfix
            // for as long as the player looks at the trigger. Default both here so no consumer of
            // this helper can leave one null; every caller that wants a real tip still overwrites it.
            trigger.hoverTip ??= string.Empty;
            trigger.disabledHoverTip ??= string.Empty;
            HideTriggerVisuals(trigger.gameObject);
            if (applyHoverIcons)
                ApplyInteractionIcons(trigger);
            EnsureInteractTriggerEvents(trigger);
        }

        internal static void ApplyInteractionIcons(InteractTrigger trigger)
        {
            if (trigger == null || trigger.hoverIcon != null)
                return;

            PlayerControllerB player = GameNetworkManager.Instance?.localPlayerController
                                       ?? StartOfRound.Instance?.localPlayerController;
            if (player?.grabItemIcon == null)
                return;

            trigger.hoverIcon = player.grabItemIcon;
            trigger.disabledHoverIcon = player.grabItemIcon;
        }

        private static void EnsureInteractTriggerEvents(InteractTrigger trigger)
        {
            if (trigger.onInteract == null)
                trigger.onInteract = new InteractEvent();
            if (trigger.onInteractEarly == null)
                trigger.onInteractEarly = new InteractEvent();
            if (trigger.onInteractEarlyOtherClients == null)
                trigger.onInteractEarlyOtherClients = new InteractEvent();
            if (trigger.onStopInteract == null)
                trigger.onStopInteract = new InteractEvent();
            if (trigger.onCancelAnimation == null)
                trigger.onCancelAnimation = new InteractEvent();
            if (trigger.holdingInteractEvent == null)
                trigger.holdingInteractEvent = new InteractEventFloat();
        }

        private static void HideTriggerVisuals(GameObject triggerObject)
        {
            if (triggerObject == null)
                return;

            Renderer[] renderers = triggerObject.GetComponentsInChildren<Renderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer != null)
                    renderer.enabled = false;
            }

            MeshFilter[] filters = triggerObject.GetComponentsInChildren<MeshFilter>(includeInactive: true);
            for (int i = 0; i < filters.Length; i++)
            {
                MeshFilter filter = filters[i];
                if (filter != null)
                    filter.sharedMesh = null;
            }

            Image[] images = triggerObject.GetComponentsInChildren<Image>(includeInactive: true);
            for (int i = 0; i < images.Length; i++)
            {
                Image image = images[i];
                if (image != null)
                    image.enabled = false;
            }
        }
    }
}
