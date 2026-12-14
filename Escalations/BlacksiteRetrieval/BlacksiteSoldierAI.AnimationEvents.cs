using System;
using UnityEngine;

using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        private void EnsureAnimationEventFootsteps()
        {
            if (_animator == null || _animator.runtimeAnimatorController == null)
                return;

            var forwarder = _animator.GetComponent<BlacksiteAnimationEventForwarder>();
            if (forwarder == null)
                forwarder = _animator.gameObject.AddComponent<BlacksiteAnimationEventForwarder>();
            forwarder.Init(this);

            _footstepEventsEnabled = PrepareControllerAnimationEvents(_animator.runtimeAnimatorController) > 0;
        }

        // The controller PrepareControllerAnimationEvents last walked, and how many of its
        // locomotion clips carry footstep events. Session lifetime, as the clip id sets in BlacksiteSoldierAI.cs.
        private static RuntimeAnimatorController _eventsPreparedController;
        private static int _eventsPreparedFootstepClips;

        /// <summary>
        /// The clip-event injection, per controller rather than per soldier. It touches
        /// only the controller asset's clips, so BlacksiteRuntimePrewarm runs it on every peer ahead
        /// of the first stow, while no live Animator plays those clips; run on the first soldier's
        /// stow it would show as cost in Soldier.RuntimeComponents.Animator. Every soldier after
        /// that reads the cached count. Returns how
        /// many locomotion clips carry footstep events.
        /// </summary>
        internal static int PrepareControllerAnimationEvents(RuntimeAnimatorController controller)
        {
            if (controller == null)
                return 0;
            if (ReferenceEquals(controller, _eventsPreparedController))
                return _eventsPreparedFootstepClips;

            using var timing = new MoonContractTimingScope("Soldier.Animator.Events");
            AnimationClip[] clips = controller.animationClips;
            int configuredClips = 0;
            foreach (AnimationClip clip in clips)
            {
                if (!IsLocomotionFootstepClip(clip))
                    continue;

                if (FootstepEventClipIds.Contains(clip.GetInstanceID()) || ClipHasFootstepEvent(clip))
                {
                    configuredClips++;
                    continue;
                }

                try
                {
                    float length = Mathf.Max(clip.length, 0.1f);
                    clip.AddEvent(new AnimationEvent
                    {
                        functionName = nameof(BlacksiteAnimationEventForwarder.OnBlacksiteLeftStep),
                        time = Mathf.Clamp(length * FootstepCyclePointA, 0.01f, Mathf.Max(0.01f, length - 0.01f))
                    });
                    clip.AddEvent(new AnimationEvent
                    {
                        functionName = nameof(BlacksiteAnimationEventForwarder.OnBlacksiteRightStep),
                        time = Mathf.Clamp(length * FootstepCyclePointB, 0.01f, Mathf.Max(0.01f, length - 0.01f))
                    });
                    FootstepEventClipIds.Add(clip.GetInstanceID());
                    configuredClips++;
                }
                catch (Exception e)
                {
                    if (LogGate.Once("Contracted.Blacksite.footstepEvent." + clip.name, LogScope.Session))
                        ContractsBootstrap.Log?.LogWarning(
                            $"[MoonContracts.Blacksite] Could not add footstep AnimationEvents to clip '{clip.name}' ({e.GetType().Name}: {e.Message}); soldiers play that clip without footstep sounds; check the soldier animation clips are readable.");
                }
            }

            EnsureCombatAnimationEvents(clips);
            _eventsPreparedController = controller;
            _eventsPreparedFootstepClips = configuredClips;
            return configuredClips;
        }

        private static void EnsureCombatAnimationEvents(AnimationClip[] clips)
        {
            foreach (AnimationClip clip in clips)
            {
                if (clip == null || CombatEventClipIds.Contains(clip.GetInstanceID()))
                    continue;

                string name = clip.name ?? string.Empty;
                if (name.IndexOf("Fire", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("Shoot", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    TryAddAnimationEvent(
                        clip,
                        nameof(BlacksiteAnimationEventForwarder.OnBlacksiteFire),
                        0.32f);
                    TryAddAnimationEvent(
                        clip,
                        nameof(BlacksiteAnimationEventForwarder.OnBlacksiteActionComplete),
                        0.9f);
                }
                else if (name.IndexOf("Reload", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    TryAddAnimationEvent(
                        clip,
                        nameof(BlacksiteAnimationEventForwarder.OnBlacksiteMagazineRelease),
                        0.28f);
                    TryAddAnimationEvent(
                        clip,
                        nameof(BlacksiteAnimationEventForwarder.OnBlacksiteMagazineInsert),
                        0.72f);
                    TryAddAnimationEvent(
                        clip,
                        nameof(BlacksiteAnimationEventForwarder.OnBlacksiteActionComplete),
                        0.94f);
                }
                CombatEventClipIds.Add(clip.GetInstanceID());
            }
        }

        private static void TryAddAnimationEvent(AnimationClip clip, string eventName, float normalizedTime)
        {
            if (clip == null || ClipHasAnimationEvent(clip, eventName))
                return;
            try
            {
                float length = Mathf.Max(clip.length, 0.1f);
                clip.AddEvent(new AnimationEvent
                {
                    functionName = eventName,
                    time = Mathf.Clamp(length * normalizedTime, 0.01f, Mathf.Max(0.01f, length - 0.01f))
                });
            }
            catch (Exception e)
            {
                if (LogGate.Once("Contracted.Blacksite.animationEvent." + clip.name + "." + eventName, LogScope.Session))
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Blacksite] Could not add AnimationEvent '{eventName}' to clip '{clip.name}' ({e.GetType().Name}: {e.Message}); that clip plays without it, so the matching weapon cue is missing; check the soldier animation clips are readable.");
            }
        }

        private static bool IsLocomotionFootstepClip(AnimationClip clip)
        {
            if (clip == null)
                return false;

            string name = clip.name ?? string.Empty;
            return name.IndexOf("CombatWalk", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Locomotion", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Walk", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Run", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool ClipHasFootstepEvent(AnimationClip clip)
        {
            AnimationEvent[] events = clip.events;
            if (events == null)
                return false;

            for (int i = 0; i < events.Length; i++)
            {
                if (events[i] != null
                    && (events[i].functionName == nameof(BlacksiteAnimationEventForwarder.OnBlacksiteFootstep)
                        || events[i].functionName == nameof(BlacksiteAnimationEventForwarder.OnBlacksiteLeftStep)
                        || events[i].functionName == nameof(BlacksiteAnimationEventForwarder.OnBlacksiteRightStep)))
                    return true;
            }

            return false;
        }

        private static bool ClipHasAnimationEvent(AnimationClip clip, string functionName)
        {
            AnimationEvent[] events = clip.events;
            if (events == null)
                return false;
            for (int i = 0; i < events.Length; i++)
            {
                if (events[i] != null && events[i].functionName == functionName)
                    return true;
            }
            return false;
        }
    }
}
