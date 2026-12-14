using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using UnityEngine;
using UnityEngine.Networking;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Assets;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.WasteDisposal
{
    /// <summary>Loads the supplied loose audio and owns all state-aware incinerator playback.</summary>
    internal sealed class WasteDisposalIncineratorAudio : MonoBehaviour
    {
        private const string AudioFolder = "WasteDisposal";
        private const double BurnLoopStartAfterSeconds = 0.60d;

        /// <summary>
        /// #716 E13: the idle and burn loops used to cut dead on every state change. A short
        /// ramp keeps the machine from clicking off mid-cycle.
        /// </summary>
        private const float LoopFadeSeconds = 0.22f;

        private AudioSource _idle;
        private AudioSource _burn;
        private AudioSource _oneShot;
        private AudioSource _fault;
        private float _idleVolume;
        private float _burnVolume;
        private Coroutine _idleFade;
        private Coroutine _burnFade;
        private AudioClip _idleLoop;
        private AudioClip _burnStart;
        private AudioClip _burnLoop;
        private AudioClip _complete;
        private AudioClip _buttonStart;
        private AudioClip _buttonStop;
        private AudioClip _doorOpenClip;
        private AudioClip _doorClose;
        private AudioClip _itemPlace1;
        private AudioClip _itemPlace2;
        private AudioClip _ember1;
        private AudioClip _ember2;
        private IncineratorState _state;
        private bool _hasState;
        private IncineratorDoorTransition _feedDoor;
        private IncineratorDoorTransition _ashDoor;
        private static readonly HashSet<string> MissingClips = new HashSet<string>();

        internal void Initialize(Transform socket)
        {
            transform.position = socket != null ? socket.position : transform.position;
            _idleVolume = 0.20f;
            _burnVolume = 0.43f;
            _idle = CreateSource("IdleLoop", loop: true, volume: _idleVolume, maxDistance: 26f);
            _burn = CreateSource("BurnLoop", loop: true, volume: _burnVolume, maxDistance: 42f);
            _oneShot = CreateSource("IncineratorCues", loop: false, volume: 0.78f, maxDistance: 40f);
            // #716 E13: the malfunction had no cue at all beyond screen text. The loaded set has
            // no dedicated fault clip, so the stop cue is reused on its own detuned source,
            // which reads as the machine tripping rather than as somebody pressing stop.
            _fault = CreateSource("IncineratorFault", loop: false, volume: 0.95f, maxDistance: 46f);
            _fault.pitch = 0.68f;
            StartCoroutine(LoadAll());
        }

        internal void SetState(IncineratorState state)
        {
            // Multiple replicated fields refresh the rig for a single transition.
            // Do not restart a scheduled loop or cancel its fade on duplicate refresh.
            if (_hasState && _state == state) return;
            bool transition = _hasState;
            bool repaired = transition && _state == IncineratorState.Malfunctioned;
            _state = state;
            _hasState = true;

            switch (state)
            {
                case IncineratorState.Loading:
                case IncineratorState.Paused:
                    StopBurn();
                    PlayIdle();
                    break;
                case IncineratorState.Malfunctioned:
                    StopBurn();
                    PlayIdle();
                    // Driven by the replicated state, so every peer hears the fault once.
                    if (transition) PlayMalfunctionCue();
                    break;
                case IncineratorState.Burning:
                    StopIdle();
                    // The repair button pulse already supplies the confirmation
                    // click. Resume the loop without replaying the ignition.
                    if (transition && !repaired)
                        StartBurnTransition();
                    else
                        PlayBurnLoopNow();
                    break;
                case IncineratorState.Complete:
                    StopIdle();
                    StopBurn();
                    if (transition)
                    {
                        if (_complete != null) _oneShot.PlayOneShot(_complete, 3.5f);
                        if (_itemPlace1 != null) _oneShot.PlayOneShot(_itemPlace1, 1.8f);
                    }
                    break;
            }
        }

        internal void SetDoorOpen(bool open)
        {
            if (_feedDoor.ChangeTo(open))
                PlayDoorCue(open);
        }

        internal void SetAshDoorOpen(bool open)
        {
            if (_ashDoor.ChangeTo(open))
                PlayDoorCue(open);
        }

        private void PlayDoorCue(bool open)
        {
            AudioClip clip = open ? _doorOpenClip : _doorClose;
            if (clip != null && _oneShot != null)
                // Source peaks are -23 dBFS open and 0 dBFS closed.
                _oneShot.PlayOneShot(clip, open ? 5f : 0.34f);
            else
                WarnMissingClip(open ? "door_open.wav" : "door_close.wav");
        }

        private static void WarnMissingClip(string fileName)
        {
            if (MissingClips.Add(fileName))
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.WasteDisposal] Required audio unavailable: {fileName}");
        }

        internal void PlayStartButton()
        {
            if (_buttonStart != null) _oneShot.PlayOneShot(_buttonStart, 0.85f);
        }

        internal void PlayStopButton()
        {
            if (_buttonStop != null) _oneShot.PlayOneShot(_buttonStop, 0.85f);
        }

        internal void PlayItemPlaced(int index)
        {
            AudioClip clip = index % 2 == 0 ? _itemPlace1 : _itemPlace2;
            if (clip != null) _oneShot.PlayOneShot(clip, 0.82f);
        }

        internal void PlayEmber(int index)
        {
            AudioClip clip = index % 2 == 0 ? _ember1 : _ember2;
            if (clip != null) _oneShot.PlayOneShot(clip, 0.4f);
        }

        // A3-F8: short low clunk/buzz when START is refused.
        internal void PlayRefusedStartCue()
        {
            if (_fault != null && _buttonStop != null)
            {
                _fault.pitch = 0.68f;
                _fault.PlayOneShot(_buttonStop, 0.72f);
            }
        }

        private AudioSource CreateSource(string name, bool loop, float volume, float maxDistance)
        {
            GameObject obj = new GameObject(name);
            obj.transform.SetParent(transform, false);
            AudioSource source = obj.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = loop;
            source.spatialBlend = 1f;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = 2f;
            source.maxDistance = maxDistance;
            source.volume = volume;
            return source;
        }

        private void PlayMalfunctionCue()
        {
            if (_fault == null)
                return;

            // B6-F14: play a distinct fault warning alarm rather than only reusing the pitched-down stop button.
            HUDManager hud = HUDManager.Instance;
            AudioClip warning = hud != null && hud.warningSFX != null && hud.warningSFX.Length > 0
                ? hud.warningSFX[0]
                : null;
            if (warning != null)
            {
                _fault.pitch = 0.85f;
                _fault.PlayOneShot(warning, 0.9f);
                if (_buttonStop != null)
                    _fault.PlayOneShot(_buttonStop, 0.45f);
                return;
            }

            if (_buttonStop != null)
            {
                _fault.pitch = 0.72f;
                _fault.PlayOneShot(_buttonStop, 0.95f);
            }
        }

        private void PlayIdle()
        {
            if (_idle == null || _idleLoop == null)
                return;
            CancelFade(ref _idleFade, _idle, _idleVolume);
            if (_idle.isPlaying)
                return;
            _idle.clip = _idleLoop;
            _idle.Play();
        }

        private void StopIdle()
        {
            FadeOutAndStop(_idle, ref _idleFade, _idleVolume);
        }

        private void StartBurnTransition()
        {
            // The scheduled restart owns this source immediately, so it must be a hard stop:
            // a fade here would still be ramping the volume down when the loop comes back.
            CancelFade(ref _burnFade, _burn, _burnVolume);
            if (_burn != null) _burn.Stop();
            if (_burnStart != null)
                _oneShot.PlayOneShot(_burnStart, 0.46f);
            if (_burnLoop == null)
                return;
            _burn.clip = _burnLoop;
            _burn.PlayScheduled(AudioSettings.dspTime + (_burnStart != null ? BurnLoopStartAfterSeconds : 0.01d));
        }

        private void PlayBurnLoopNow()
        {
            if (_burn == null || _burnLoop == null)
                return;
            CancelFade(ref _burnFade, _burn, _burnVolume);
            if (_burn.isPlaying)
                return;
            _burn.clip = _burnLoop;
            _burn.Play();
        }

        private void StopBurn()
        {
            FadeOutAndStop(_burn, ref _burnFade, _burnVolume);
        }

        private void CancelFade(ref Coroutine handle, AudioSource source, float restoreVolume)
        {
            if (handle != null)
            {
                StopCoroutine(handle);
                handle = null;
            }
            if (source != null) source.volume = restoreVolume;
        }

        private void FadeOutAndStop(AudioSource source, ref Coroutine handle, float restoreVolume)
        {
            if (source == null)
                return;
            if (handle != null)
            {
                StopCoroutine(handle);
                handle = null;
            }
            if (!source.isPlaying || !isActiveAndEnabled)
            {
                source.Stop();
                source.volume = restoreVolume;
                return;
            }
            handle = StartCoroutine(FadeOutRoutine(source, restoreVolume));
        }

        private IEnumerator FadeOutRoutine(AudioSource source, float restoreVolume)
        {
            float start = source.volume;
            float elapsed = 0f;
            while (elapsed < LoopFadeSeconds && source != null)
            {
                elapsed += Time.unscaledDeltaTime;
                source.volume = Mathf.Lerp(start, 0f, Mathf.Clamp01(elapsed / LoopFadeSeconds));
                yield return null;
            }
            if (source == null)
                yield break;
            source.Stop();
            source.volume = restoreVolume;
        }

        private IEnumerator LoadAll()
        {
            yield return LoadClip("idle_loop.wav", value => _idleLoop = value);
            yield return LoadClip("burn_start.wav", value => _burnStart = value);
            yield return LoadClip("burn_loop.wav", value => _burnLoop = value);
            yield return LoadClip("bake_complete.ogg", value => _complete = value);
            yield return LoadClip("button_start.ogg", value => _buttonStart = value);
            yield return LoadClip("button_stop.ogg", value => _buttonStop = value);
            yield return LoadClip("door_open.wav", value => _doorOpenClip = value, "door_open.ogg");
            yield return LoadClip("door_close.wav", value => _doorClose = value);
            yield return LoadClip("item_place_01.ogg", value => _itemPlace1 = value);
            yield return LoadClip("item_place_02.wav", value => _itemPlace2 = value);
            yield return LoadClip("ember_01.wav", value => _ember1 = value);
            yield return LoadClip("ember_02.wav", value => _ember2 = value);

            if (!_hasState)
                yield break;
            if (_state == IncineratorState.Burning)
                PlayBurnLoopNow();
            else if (_state == IncineratorState.Loading
                     || _state == IncineratorState.Paused
                     || _state == IncineratorState.Malfunctioned)
                PlayIdle();
        }

        private IEnumerator LoadClip(string fileName, Action<AudioClip> assign, string looseFallback = null)
        {
            AudioClip bundled = CompressedContractAudio.Load("contracts/" + AudioFolder + "/" + fileName);
            if (bundled != null)
            {
                assign?.Invoke(bundled);
                yield break;
            }

            string path = ContractAudioLoader.ResolveContractAudioPath(AudioFolder, fileName)
                ?? (looseFallback != null ? ContractAudioLoader.ResolveContractAudioPath(AudioFolder, looseFallback) : null);
            if (string.IsNullOrEmpty(path))
            {
                WarnMissingClip(fileName);
                yield break;
            }

            yield return ContractAudioLoader.LoadClipCoroutine(
                path,
                assign,
                _ => WarnMissingClip(fileName),
                clipName: "LGU_Incinerator_" + Path.GetFileNameWithoutExtension(fileName));
        }
    }
}
