using System;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        internal void OnBlacksiteFootstep()
        {
            PlayAnimationStep(_nextLegacyStepIsLeft);
            _nextLegacyStepIsLeft = !_nextLegacyStepIsLeft;
        }

        internal void OnBlacksiteLeftStep()
        {
            PlayAnimationStep(leftFoot: true);
        }

        internal void OnBlacksiteRightStep()
        {
            PlayAnimationStep(leftFoot: false);
        }

        private void PlayAnimationStep(bool leftFoot)
        {
            if (isEnemyDead)
                return;
            if (!IsActivelyMoving(_currentMoveSpeed) && _currentMoveSpeed < 0.35f)
                return;

            PlayFootstepAudio(leftFoot);
        }

        private void TickFootstepAudio(float speed)
        {
            if (speed < 0.35f || isEnemyDead)
            {
                _lastFootstepCycle = -1f;
                return;
            }

            if (_footstepEventsEnabled && Time.time - _lastFootstepAudioAt < 0.7f)
                return;

            if (_animator != null && _animator.isActiveAndEnabled)
            {
                AnimatorStateInfo state = _animator.GetCurrentAnimatorStateInfo(0);
                if (state.shortNameHash == LocomotionStateHash)
                {
                    float cycle = Mathf.Repeat(state.normalizedTime, 1f);
                    bool step = CrossedAnimationCyclePoint(_lastFootstepCycle, cycle, FootstepCyclePointA)
                        || CrossedAnimationCyclePoint(_lastFootstepCycle, cycle, FootstepCyclePointB);
                    _lastFootstepCycle = cycle;
                    if (!step)
                        return;
                    PlayFootstepAudio(_nextLegacyStepIsLeft);
                    _nextLegacyStepIsLeft = !_nextLegacyStepIsLeft;
                    return;
                }
            }

            if (Time.time < _nextFootstepTime)
                return;

            _nextFootstepTime = Time.time + Mathf.Lerp(0.46f, 0.26f, Mathf.InverseLerp(0.5f, 3.5f, speed));
            PlayFootstepAudio(_nextLegacyStepIsLeft);
            _nextLegacyStepIsLeft = !_nextLegacyStepIsLeft;
        }

        private static bool CrossedAnimationCyclePoint(float previous, float current, float point)
        {
            if (previous < 0f)
                return false;
            if (current >= previous)
                return previous < point && current >= point;
            return previous < point || current >= point;
        }

        private void PlayFootstepAudio(bool leftFoot)
        {
            EmitFootstepNoise();
            int count = ContractAssetLoader.BlacksiteFootstepClips.Length;
            if (count <= 0 || _footstepSource == null)
                return;
            if (Time.time < _lastFootstepAudioAt + FootstepAudioMinInterval)
                return;

            int index = UnityEngine.Random.Range(0, count);
            if (count > 1 && index == _lastFootstepClipIndex)
                index = (index + UnityEngine.Random.Range(1, count)) % count;

            _lastFootstepClipIndex = index;
            _lastFootstepAudioAt = Time.time;
            UpdateFootstepOcclusion();
            _footstepSource.pitch = UnityEngine.Random.Range(0.94f, 1.07f) + (leftFoot ? -0.008f : 0.008f);
            _footstepSource.PlayOneShot(
                ContractAssetLoader.BlacksiteFootstepClips[index],
                UnityEngine.Random.Range(0.32f, 0.42f));

            AudioClip[] gear = ContractAssetLoader.BlacksiteGearFoleyClips;
            if (gear == null || gear.Length == 0)
                return;
            int gearIndex = UnityEngine.Random.Range(0, gear.Length);
            if (gear.Length > 1 && gearIndex == _lastGearClipIndex)
                gearIndex = (gearIndex + UnityEngine.Random.Range(1, gear.Length)) % gear.Length;
            _lastGearClipIndex = gearIndex;
            _footstepSource.PlayOneShot(gear[gearIndex], UnityEngine.Random.Range(0.10f, 0.16f));
        }

        private static readonly RaycastHit[] FootstepOcclusionHits = new RaycastHit[16];

        private void UpdateFootstepOcclusion()
        {
            if (_footstepLowPass == null || _footstepSource == null)
                return;
            PlayerControllerB listener = GameNetworkManager.Instance?.localPlayerController;
            if (listener == null)
            {
                _footstepLowPass.enabled = false;
                return;
            }

            Vector3 origin = _footstepSource.transform.position + Vector3.up * 0.18f;
            Vector3 target = listener.gameplayCamera != null
                ? listener.gameplayCamera.transform.position
                : listener.transform.position + Vector3.up * 1.5f;
            Vector3 delta = target - origin;
            bool occluded = false;
            float sqrDist = delta.sqrMagnitude;
            if (sqrDist > 0.04f)
            {
                int mask = StartOfRound.Instance != null
                    ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                    : ~0;
                float dist = Mathf.Sqrt(sqrDist);
                BlacksiteHitchTracer.CountPhysicsQuery();
                // A15-F15: zero-alloc RaycastNonAlloc instead of allocating RaycastHit[] per footstep.
                int hitCount = Physics.RaycastNonAlloc(
                    origin,
                    delta / dist,
                    FootstepOcclusionHits,
                    dist,
                    mask,
                    QueryTriggerInteraction.Ignore);
                for (int i = 0; i < hitCount; i++)
                {
                    Collider collider = FootstepOcclusionHits[i].collider;
                    if (collider == null
                        || collider.transform.IsChildOf(transform)
                        || collider.GetComponentInParent<PlayerControllerB>() == listener)
                    {
                        continue;
                    }
                    occluded = true;
                    break;
                }
            }
            _footstepLowPass.cutoffFrequency = occluded ? 1800f : 22000f;
            _footstepLowPass.enabled = occluded;
        }

        private void RequestSquadVoice(
            BlacksiteVoiceEvent voiceEvent,
            bool critical = false,
            bool transition = false,
            int transitionToken = 0,
            float volume = 0.76f,
            bool ambient = false,
            bool immediate = false)
        {
            if (!IsServerAuthority() || !TryGetSquadDirector(out BlacksiteSquadDirector director))
                return;
            director.RequestVoice(
                voiceEvent,
                this,
                critical,
                transition,
                transitionToken,
                volume,
                ambient,
                immediate);
        }

        /// <summary>
        /// The call-out a rifleman makes when he refuses a round because the contact is
        /// attached to a squadmate. It reuses <see cref="BlacksiteVoiceEvent.MonsterContact"/> - the
        /// squad's existing monster alert line - rather than adding a bundle event, and raises it as
        /// a TRANSITION keyed on the captor, so one capture produces one call-out however many
        /// members hold fire on it and a second capture by a different monster still speaks.
        ///
        /// The token is derived from the captor's network id and forced negative, because the
        /// other MonsterContact sender keys its transitions on the director's own ascending
        /// counter: a negative key cannot collide with a positive one, so a rescue call-out can
        /// never silently consume an ordinary contact bark or be consumed by one.
        /// </summary>
        internal void ReportAllyAttachedToSquad(EnemyAI captor)
        {
            if (captor == null) return;
            int token = -(int)(captor.NetworkObjectId % int.MaxValue) - 1;
            RequestSquadVoice(
                BlacksiteVoiceEvent.MonsterContact,
                critical: true,
                transition: true,
                transitionToken: token,
                volume: 0.84f);
        }

        // The one line that is worthless late: it has to beat the fuse, so it bypasses the
        // channel queue. One request per grenade keeps that from being a spam channel.


        internal void ReportKillClearToSquad()
        {
            if (IsServerAuthority() && TryGetSquadDirector(out BlacksiteSquadDirector director))
                director.ReportKillClear(this);
        }

        // Acquisition ramp: he calls the target before he shoots it, using an existing
        // tactical line rather than a dedicated clip.
        internal void RequestAcquisitionVoice()
        {
            RequestSquadVoice(BlacksiteVoiceEvent.TacticalAction, volume: 0.66f);
        }

        internal void PresentSquadVoiceServer(
            BlacksiteVoiceEvent voiceEvent,
            int clipIndex,
            float volume,
            float pitch)
        {
            if (!IsServerAuthority())
                return;
            PlaySquadVoiceLocal(voiceEvent, clipIndex, volume, pitch);
            if (NetworkObject != null && NetworkObject.IsSpawned)
                PlaySquadVoiceClientRpc((int)voiceEvent, clipIndex, volume, pitch);
        }

        [ClientRpc]
        private void PlaySquadVoiceClientRpc(int voiceEvent, int clipIndex, float volume, float pitch)
        {
            if (IsServerAuthority())
                return;
            PlaySquadVoiceLocal((BlacksiteVoiceEvent)voiceEvent, clipIndex, volume, pitch);
        }

        private void PlaySquadVoiceLocal(
            BlacksiteVoiceEvent voiceEvent,
            int clipIndex,
            float volume,
            float pitch)
        {
            AudioClip[] clips = ContractAssetLoader.GetBlacksiteVoiceClips(voiceEvent);
            if (clips == null || clips.Length == 0 || _voiceSource == null)
                return;
            AudioClip clip = clips[Mathf.Clamp(clipIndex, 0, clips.Length - 1)];
            if (clip == null)
                return;
            _voiceSource.pitch = Mathf.Clamp(pitch, 0.85f, 1.15f);
            _voiceSource.PlayOneShot(clip, Mathf.Clamp01(volume));
        }

        /// <summary>
        /// Give this soldier the death clip vanilla's own kill path plays.
        ///
        /// EnemyAI.KillEnemy calls creatureVoice.PlayOneShot(dieSFX) with no null check, so an
        /// unassigned dieSFX logs "PlayOneShot was called with a null AudioClip" immediately before
        /// vanilla's "Playing death sound for enemy: Blacksite Soldier". The clips themselves exist
        /// (the bootstrap reports death=7); this assigns the field.
        ///
        /// The clip is the seeded per-member one HandleDeadState already picked, so the squad keeps
        /// its seven-clip variety rather than every soldier dying on Death_01, and it is re-derived
        /// wherever the seed is written - the server's own init and the replicated spawn state - so
        /// a client and a late joiner resolve the same clip as the host.
        /// </summary>
        private void RefreshDeathSfx()
        {
            AudioClip[] deathClips = ContractAssetLoader.BlacksiteDeathReactionClips;
            if (deathClips == null || deathClips.Length == 0)
                return;
            dieSFX = deathClips[(int)((uint)_animationSeed % (uint)deathClips.Length)];
        }

        private void PlayReactionClipLocal(AudioClip clip, float volume, float pitch)
        {
            if (clip == null || _voiceSource == null)
                return;
            _voiceSource.pitch = Mathf.Clamp(pitch, 0.85f, 1.15f);
            _voiceSource.PlayOneShot(clip, Mathf.Clamp01(volume));
        }

        private void PlayAudioCueNetworked(BlacksiteAudioCue cue, int clipIndex, float volume, float pitch)
        {
            PlayAudioCueLocal(cue, clipIndex, volume, pitch);
            if (NetworkObject != null && NetworkObject.IsSpawned && IsServerAuthority())
                PlayAudioCueClientRpc((int)cue, clipIndex, volume, pitch);
        }

        [ClientRpc]
        private void PlayAudioCueClientRpc(int cue, int clipIndex, float volume, float pitch)
        {
            if (IsServerAuthority())
                return;
            PlayAudioCueLocal((BlacksiteAudioCue)cue, clipIndex, volume, pitch);
        }

        private void PlayAudioCueLocal(BlacksiteAudioCue cue, int clipIndex, float volume, float pitch)
        {
            // This peer's own soldier carries a hosted MX16A4 with its own fire audio, which
            // PlayMuzzleFlashLocal already plays per round. Dropping the shot cue here - rather than
            // at the sender - keeps the decision local, so a peer without the pack still hears the
            // built-in gunshot even when the server has one, and vice versa.
            if ((cue == BlacksiteAudioCue.SingleShot || cue == BlacksiteAudioCue.BurstShot)
                && _weaponVisual != null
                && _weaponVisual.HasFireAudio)
            {
                return;
            }

            AudioClip[] clips = GetCueClips(cue);
            AudioClip clip = null;
            if (clips != null && clips.Length > 0)
                clip = clips[Mathf.Clamp(clipIndex, 0, clips.Length - 1)];
            if (clip == null && cue == BlacksiteAudioCue.SingleShot)
                clip = GetShotClip();
            if (clip == null)
                return;

            AudioSource source = _audioSource;
            if (source == null)
                return;

            // The authored gunshot clips sit below full scale, so the gain is the measured distance
            // between the clip's own peak and the -1 dBFS ceiling, applied once to a cached copy, and
            // the presented volume is 1.0 so the carry curve alone decides what distance costs.
            if (cue == BlacksiteAudioCue.SingleShot || cue == BlacksiteAudioCue.BurstShot)
            {
                clip = BlacksiteAudioPolicy.NormalizedShot(clip) ?? clip;
                volume = 1f;
            }

            source.pitch = Mathf.Clamp(pitch, 0.75f, 1.25f);
            source.PlayOneShot(clip, volume);
        }

        /// <summary>
        /// Put the rig's weapon source on the facility carry path. The prefab serializes it as
        /// a bare AudioSource: no mixer group (so no occlusion low-pass, no room reverb, no volume
        /// slider) and whatever rolloff it happens to carry. Routed once per bound source, because
        /// a re-bind to the same source must not re-log or re-add anything.
        /// </summary>
        private void ConfigureWeaponAudio()
        {
            if (_audioSource == null || ReferenceEquals(_weaponAudioRouted, _audioSource))
                return;
            _weaponAudioRouted = _audioSource;
            _weaponPropagation = BlacksiteAudioPolicy.ConfigureWeaponSource(_audioSource, MemberIndex);
        }

        private static AudioClip[] GetCueClips(BlacksiteAudioCue cue)
        {
            switch (cue)
            {
                case BlacksiteAudioCue.SingleShot:
                    return ContractAssetLoader.BlacksiteGunshotSingleClips.Length > 0
                        ? ContractAssetLoader.BlacksiteGunshotSingleClips
                        : new[] { GetShotClip() };
                case BlacksiteAudioCue.BurstShot:
                    return ContractAssetLoader.BlacksiteGunshotBurstClip != null
                        ? new[] { ContractAssetLoader.BlacksiteGunshotBurstClip }
                        : ContractAssetLoader.BlacksiteGunshotSingleClips;
                case BlacksiteAudioCue.Footstep:
                    return ContractAssetLoader.BlacksiteFootstepClips;
                default:
                    return Array.Empty<AudioClip>();
            }
        }

        private static AudioClip GetShotClip()
        {
            if (_shotClip != null)
                return _shotClip;

            const int sampleRate = 24000;
            const float duration = 0.18f;
            int samples = Mathf.CeilToInt(sampleRate * duration);
            float[] data = new float[samples];
            var random = new System.Random(7139);
            for (int i = 0; i < samples; i++)
            {
                float t = i / (float)sampleRate;
                float envelope = Mathf.Exp(-t * 26f);
                float noise = (float)(random.NextDouble() * 2.0 - 1.0);
                float crack = Mathf.Sin(2f * Mathf.PI * 96f * t) * 0.45f;
                data[i] = Mathf.Clamp((noise * 0.82f + crack) * envelope, -1f, 1f);
            }

            _shotClip = AudioClip.Create("Blacksite rifle shot", samples, 1, sampleRate, stream: false);
            _shotClip.SetData(data, 0);
            return _shotClip;
        }
    }
}
