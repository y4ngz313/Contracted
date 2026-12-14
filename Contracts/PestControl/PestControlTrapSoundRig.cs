using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// #1702 S17. Plays the trap's cues from the parts that make them, on the beats the player
    /// sees. The trap used to play everything from one source at the platform centre, deck level,
    /// and the lever on the interact press, so every cue sounded low from the floor and out of step
    /// with the motion. Now the lever clacks from its pivot when the arm bottoms out
    /// (<see cref="PestControlTrapPreview.LeverContact"/>), the slam comes from the fence side
    /// nearest the listener as the cage lands, and the winch runs a loop from the winch heads for
    /// the whole raise, then a stop clunk. A caught pest's zap (#1702 S7) crackles from its body
    /// (<see cref="PestControlTrapPreview.ZapStarted"/>).
    ///
    /// Local only: every peer attaches one to its own preview and hears its own preview's beats.
    /// Nothing here touches the network.
    /// </summary>
    internal sealed class PestControlTrapSoundRig : MonoBehaviour
    {
        // Gains and pitch ranges: docs/assets/35-pest-control-rig-kit.md, audio section.
        internal const float LeverGain = 0.56f;
        internal const float SlamGain = 0.61f;
        internal const float WinchRunVolume = 0.24f;
        internal const float WinchStopGain = 0.32f;

        // Matched to the slam at 1 m (both inside the 2 m plateau), ffmpeg ebur128 momentary max:
        // pest_zap.wav -12.8 LUFS x 0.55 = -18.0, pest_cage_slam.wav -13.7 x 0.61 = -18.0.
        internal const float ZapGain = 0.55f;

        // The vanilla stand-ins keep the gain and pitch they had on the old single source.
        private const float SlamFallbackGain = 0.95f;
        private const float WinchFallbackVolume = 0.45f;

        internal const string LeverEmitterName = "PestLeverAudio";
        internal const string FenceEmitterName = "PestFenceAudio";
        internal const string WinchEmitterName = "PestWinchAudio";
        internal const string ZapEmitterName = "PestZapAudio";

        /// <summary>Fence emitter height above the fence's bottom edge: where the bars meet the deck.</summary>
        internal const float FenceEmitterHeight = 0.3f;

        /// <summary>How far outside the cage or winch ring a perimeter emitter sits.</summary>
        internal const float PerimeterOutsetMeters = 0.15f;

        private const float EmitterMinDistance = 2f;
        private const float NearFieldPlateauMeters = 2f;
        private const float LeverSpread = 25f;
        private const float FenceSpread = 60f;
        private const float WinchSpread = 60f;
        private const float ZapSpread = 60f;

        /// <summary>The assembler's lever axle height; used only when the preview has no arm.</summary>
        private const float LeverFallbackPivotHeight = 0.95f;

        private const float ListenerSearchIntervalSeconds = 1f;

        private PestControlTrapPreview _preview;
        private Transform _fenceEmitter;
        private Transform _winchEmitter;
        private ContractAudioPropagation _leverPropagation;
        private ContractAudioPropagation _fencePropagation;
        private ContractAudioPropagation _winchPropagation;
        private ContractAudioPropagation _zapPropagation;
        private float _fenceHalf;
        private float _winchHalf;
        private float _winchY;
        private bool _winchRunning;
        private AudioListener _fallbackListener;
        private float _nextListenerSearchAt;
        private int _zapFrame = -1;
        private int _zapBodies;
        private Vector3 _zapBodySum;
        private float _zapAudibleUntil = float.NegativeInfinity;

        internal AudioSource LeverSource { get; private set; }

        internal AudioSource FenceSource { get; private set; }

        internal AudioSource WinchSource { get; private set; }

        internal AudioSource ZapSource { get; private set; }

        /// <summary>
        /// Adds the rig to <paramref name="preview"/>'s object, or returns the one already there.
        /// Loads any clip the round-start preload has not yet, synchronously, so the first pull of a round is never silent.
        /// </summary>
        internal static PestControlTrapSoundRig Attach(PestControlTrapPreview preview, float carryMeters)
        {
            if (preview == null)
                return null;

            PestControlTrapAudio.EnsureLoaded();
            PestControlTrapSoundRig rig = preview.GetComponent<PestControlTrapSoundRig>();
            if (rig != null)
                return rig;

            rig = preview.gameObject.AddComponent<PestControlTrapSoundRig>();
            rig.Build(preview, carryMeters);
            return rig;
        }

        /// <summary>
        /// The point on the edge of a square of half-size <paramref name="halfExtent"/> nearest a
        /// listener, in the square's local space, <paramref name="outset"/> beyond the edge. Outside
        /// the square, each axis the listener is past sits on that side and the other follows the
        /// listener. Inside it (a player standing on the deck), the side nearest the listener is
        /// used, x on a tie, so the sound never comes from under their feet.
        /// </summary>
        internal static Vector3 NearestPerimeterPoint(Vector3 listenerLocal, float halfExtent, float localY, float outset)
        {
            float x = listenerLocal.x;
            float z = listenerLocal.z;
            float edge = halfExtent + outset;
            bool pastX = Mathf.Abs(x) > halfExtent;
            bool pastZ = Mathf.Abs(z) > halfExtent;
            if (pastX || pastZ)
                return new Vector3(pastX ? SideOf(x) * edge : x, localY, pastZ ? SideOf(z) * edge : z);

            if (halfExtent - Mathf.Abs(x) <= halfExtent - Mathf.Abs(z))
                return new Vector3(SideOf(x) * edge, localY, z);

            return new Vector3(x, localY, SideOf(z) * edge);
        }

        private static float SideOf(float coordinate)
        {
            return coordinate >= 0f ? 1f : -1f;
        }

        private void Build(PestControlTrapPreview preview, float carryMeters)
        {
            _preview = preview;
            Transform root = preview.transform;
            _fenceHalf = preview.FootprintMeters * 0.5f;
            ResolveWinchRing(preview, out _winchHalf, out _winchY);

            Transform leverArm = preview.LeverArm;
            LeverSource = CreateEmitter(LeverEmitterName, leverArm != null ? leverArm : root, carryMeters, LeverSpread, out _leverPropagation);
            if (leverArm == null)
                LeverSource.transform.position = preview.LeverPosition + Vector3.up * LeverFallbackPivotHeight;

            Transform fence = preview.Fence;
            FenceSource = CreateEmitter(FenceEmitterName, fence != null ? fence : root, carryMeters, FenceSpread, out _fencePropagation);
            _fenceEmitter = FenceSource.transform;
            _fenceEmitter.localPosition = new Vector3(0f, FenceEmitterHeight, 0f);

            WinchSource = CreateEmitter(WinchEmitterName, root, carryMeters, WinchSpread, out _winchPropagation);
            _winchEmitter = WinchSource.transform;
            _winchEmitter.localPosition = new Vector3(0f, _winchY, 0f);

            // Not a perimeter emitter: UpdateEmitterPositions never moves it, so a zap stays on
            // the body it started on for the whole clip.
            ZapSource = CreateEmitter(ZapEmitterName, root, carryMeters, ZapSpread, out _zapPropagation);

            UpdateEmitterPositions();

            preview.LeverContact += OnLeverContact;
            preview.FenceLanded += OnFenceLanded;
            preview.FenceRaiseBegan += OnFenceRaiseBegan;
            preview.FenceRaised += OnFenceRaised;
            preview.ZapStarted += OnZapStarted;
        }

        private static AudioSource CreateEmitter(
            string name,
            Transform parent,
            float carryMeters,
            float spread,
            out ContractAudioPropagation propagation)
        {
            var host = new GameObject(name);
            host.transform.SetParent(parent, false);
            AudioSource source = host.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = false;
            source.volume = 1f;
            propagation = ContractSpatialAudio.ApplyNearFieldCarryProfile(
                source,
                carryMeters,
                minDistance: EmitterMinDistance,
                nearFieldPlateauMeters: NearFieldPlateauMeters,
                spread: spread);
            return source;
        }

        /// <summary>
        /// The winch heads' square in the preview's local space: the mean of max(|x|, |z|) and the
        /// mean height over <c>Winch0</c>..<c>Winch3</c>, or the cage top over its footprint when the
        /// build has none.
        /// </summary>
        private static void ResolveWinchRing(PestControlTrapPreview preview, out float half, out float y)
        {
            Transform root = preview.transform;
            Transform[] descendants = root.GetComponentsInChildren<Transform>(true);
            float halfSum = 0f;
            float ySum = 0f;
            int found = 0;
            for (int i = 0; i < descendants.Length; i++)
            {
                if (!IsWinchHeadName(descendants[i].name))
                    continue;

                Vector3 local = root.InverseTransformPoint(descendants[i].position);
                halfSum += Mathf.Max(Mathf.Abs(local.x), Mathf.Abs(local.z));
                ySum += local.y;
                found++;
            }

            if (found > 0)
            {
                half = halfSum / found;
                y = ySum / found;
                return;
            }

            half = preview.FootprintMeters * 0.5f;
            y = preview.RestBottomMeters + preview.CageHeightMeters;
        }

        private static bool IsWinchHeadName(string name)
        {
            return name == "Winch0" || name == "Winch1" || name == "Winch2" || name == "Winch3";
        }

        private void Update()
        {
            _leverPropagation?.Tick();
            _fencePropagation?.Tick();
            _winchPropagation?.Tick();

            // The zap source only sounds while a shot plays (audio runs on real time, hence the
            // unscaled clock), and its filter only matters then: an idle trap must not pay its
            // occlusion linecast.
            if (Time.unscaledTime < _zapAudibleUntil)
                _zapPropagation?.Tick();

            // A raise cut short (snap on a state jump, or a drop over it) ends the loop without
            // the clunk; the clunk belongs only to the winch arriving at rest.
            if (_winchRunning
                && (_preview == null || _preview.State != PestControlTrapPreview.TrapMotionState.Raising))
            {
                _winchRunning = false;
                if (WinchSource != null)
                    WinchSource.Stop();
            }
        }

        private void LateUpdate()
        {
            UpdateEmitterPositions();
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(_preview, null))
                return;

            _preview.LeverContact -= OnLeverContact;
            _preview.FenceLanded -= OnFenceLanded;
            _preview.FenceRaiseBegan -= OnFenceRaiseBegan;
            _preview.FenceRaised -= OnFenceRaised;
            _preview.ZapStarted -= OnZapStarted;
            _preview = null;
        }

        /// <summary>
        /// Moves the cage and winch emitters to the point of each square nearest the listener, so
        /// they sound from the side you are on rather than from the middle of the deck.
        /// </summary>
        private void UpdateEmitterPositions()
        {
            Transform listener = ResolveListener();
            if (listener == null)
                return;

            Vector3 listenerWorld = listener.position;
            if (_fenceEmitter != null)
            {
                Transform frame = _fenceEmitter.parent;
                if (frame != null)
                {
                    _fenceEmitter.localPosition = NearestPerimeterPoint(
                        frame.InverseTransformPoint(listenerWorld), _fenceHalf, FenceEmitterHeight, PerimeterOutsetMeters);
                }
            }

            if (_winchEmitter != null)
            {
                Transform frame = _winchEmitter.parent;
                if (frame != null)
                {
                    _winchEmitter.localPosition = NearestPerimeterPoint(
                        frame.InverseTransformPoint(listenerWorld), _winchHalf, _winchY, PerimeterOutsetMeters);
                }
            }
        }

        /// <summary>
        /// The local player's listener. Without a StartOfRound (an isolated native fixture), the
        /// scene's AudioListener, searched for at most once a second while missing.
        /// </summary>
        private Transform ResolveListener()
        {
            StartOfRound round = StartOfRound.Instance;
            if (round != null)
                return round.audioListener != null ? round.audioListener.transform : null;

            if (_fallbackListener == null && Time.unscaledTime >= _nextListenerSearchAt)
            {
                _nextListenerSearchAt = Time.unscaledTime + ListenerSearchIntervalSeconds;
                _fallbackListener = FindObjectOfType<AudioListener>();
            }

            return _fallbackListener != null ? _fallbackListener.transform : null;
        }

        private void OnLeverContact(bool pushingDown)
        {
            if (LeverSource == null)
                return;

            AudioClip clip = PestControlTrapAudio.PickLeverClip();
            if (clip == null)
            {
                PestControlTrapAudio.LogOnce("lever", "Lever clack clips are missing; the lever is silent.");
                return;
            }

            LeverSource.pitch = Random.Range(0.95f, 1.05f);
            LeverSource.PlayOneShot(clip, LeverGain);
        }

        private void OnFenceLanded()
        {
            if (FenceSource == null)
                return;

            UpdateEmitterPositions();
            AudioClip clip = PestControlTrapAudio.SlamClip;
            if (clip != null)
            {
                FenceSource.pitch = Random.Range(0.97f, 1.03f);
                FenceSource.PlayOneShot(clip, SlamGain);
                return;
            }

            PestControlTrapAudio.LogOnce("slam", "Cage slam clip is missing; using the vanilla metal door slam.");
            clip = PestControlTrapAudio.ResolveSlamFallback();
            if (clip == null)
                return;

            FenceSource.pitch = Random.Range(0.86f, 0.96f);
            FenceSource.PlayOneShot(clip, SlamFallbackGain);
        }

        private void OnFenceRaiseBegan()
        {
            if (WinchSource == null)
                return;

            UpdateEmitterPositions();
            WinchSource.Stop();
            _winchRunning = false;

            AudioClip clip = PestControlTrapAudio.WinchRunClip;
            float volume = WinchRunVolume;
            float pitch = Random.Range(0.97f, 1.03f);
            if (clip == null)
            {
                PestControlTrapAudio.LogOnce("winch-run", "Winch loop clip is missing; using the vanilla start-game whir.");
                clip = PestControlTrapAudio.ResolveWinchFallback();
                volume = WinchFallbackVolume;
                pitch = Random.Range(0.7f, 0.8f);
                if (clip == null)
                    return;
            }

            WinchSource.clip = clip;
            WinchSource.loop = true;
            WinchSource.volume = volume;
            WinchSource.pitch = pitch;
            WinchSource.Play();
            _winchRunning = true;
        }

        private void OnFenceRaised()
        {
            if (!_winchRunning)
                return;

            _winchRunning = false;
            if (WinchSource == null)
                return;

            UpdateEmitterPositions();
            WinchSource.Stop();
            WinchSource.loop = false;
            WinchSource.volume = 1f;
            AudioClip stop = PestControlTrapAudio.WinchStopClip;
            if (stop == null)
            {
                PestControlTrapAudio.LogOnce("winch-stop", "Winch stop clip is missing; the winch just stops.");
                return;
            }

            WinchSource.PlayOneShot(stop, WinchStopGain);
        }

        // B6-F13: tactile audio feedback for an empty cage drop and for the winch finishing its rearm cycle.
        internal void PlayRearmReadyCue()
        {
            if (LeverSource == null)
                return;

            AudioClip clip = PestControlTrapAudio.WinchStopClip ?? PestControlTrapAudio.PickLeverClip();
            if (clip == null)
                return;

            LeverSource.pitch = 1.12f;
            LeverSource.PlayOneShot(clip, WinchStopGain);
        }

        internal void PlayEmptyDropCue()
        {
            if (FenceSource == null)
                return;

            AudioClip clip = PestControlTrapAudio.PickLeverClip() ?? PestControlTrapAudio.WinchStopClip;
            if (clip == null)
                return;

            FenceSource.pitch = 0.78f;
            FenceSource.PlayOneShot(clip, 0.36f);
        }

        /// <summary>
        /// Plays the zap from <paramref name="bodyCentre"/>. The host sends one zap per pest of a
        /// capture in one loop, so they start on the same frame; those share one shot from the
        /// middle of their bodies, because the same clip stacked in phase on one source only adds
        /// level, up to clipping.
        /// </summary>
        private void OnZapStarted(Vector3 bodyCentre)
        {
            if (ZapSource == null)
                return;

            AudioClip clip = PestControlTrapAudio.ZapClip;
            if (clip == null)
            {
                PestControlTrapAudio.LogOnce("zap", "Zap clip is missing; the pest zap is silent.");
                return;
            }

            int frame = Time.frameCount;
            if (frame == _zapFrame)
            {
                _zapBodies++;
                _zapBodySum += bodyCentre;
                ZapSource.transform.position = _zapBodySum / _zapBodies;
                return;
            }

            _zapFrame = frame;
            _zapBodies = 1;
            _zapBodySum = bodyCentre;
            ZapSource.transform.position = bodyCentre;
            ZapSource.pitch = Random.Range(0.95f, 1.05f);
            ZapSource.PlayOneShot(clip, ZapGain);
            float effectiveVolume = ZapSource.volume * ZapGain;
            ContractsBootstrap.Log?.LogInfo(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "[MoonContracts.PestControl] PEST_ZAP_FX audio clip='{0}' emitter={1} volume={2:0.00}",
                clip.name, ZapSource.gameObject.name, effectiveVolume));
            _zapAudibleUntil = Mathf.Max(_zapAudibleUntil, Time.unscaledTime + clip.length / ZapSource.pitch);
        }
    }
}
