using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// The client-local presenter of the Stranger portal rings, driven by the replicated portal snapshot on every peer.
/// It creates no networked object, collider or DontDestroyOnLoad object, and nothing while
/// <see cref="BundyPortalAssets.Ready"/> is false. Each ring runs to its own end after the next stage, and goes at
/// once when its Stranger dies, despawns or is destroyed. No sound raises vanilla noise: this class never calls
/// RoundManager.PlayAudibleNoise and never routes through BundyAudioCue, BundyAudioCatalog or the Stranger's voice
/// and saw sources.
/// </summary>
internal static class BundyPortalPresenter
{
    // Tuning: every presenter-owned value is here.
    private const float AudioMaxDistanceMeters = 45f;
    private const float LightRangeMeters = 9f;
    private static readonly Color LightColor = new Color(1f, 0.45f, 0.14f);
    private const float LightLumens = 2000f;
    // Flicker multiplies by Lerp(min, 1, PerlinNoise), and Perlin noise mostly stays between 0.3 and 0.7, so the
    // swing seen in game is about half of 1 - min.
    private const float LightFlickerMin = 0.4f;
    private const float GlowFlickerMin = 0.7f;
    private const float FlickerHz = 6f;
    private const float LoopVolume = 1f;
    private const float OneShotVolume = 1f;
    private const float AudioSpread = 25f;
    private const int AudioPriority = 110;
    // The bundle's Burst system holds at most 80 particles.
    private const int BurstParticles = 80;
    // A gone ring stays this long for the close sound's tail and the last particles.
    private const float LingerSeconds = 2f;
    // The bundle's ring is a circle of 1 m radius.
    private const float AuthoredRingDiameterMeters = 2f;

    private static readonly int OpenId = Shader.PropertyToID(BundyPortalAssetRules.OpenProperty);
    private static readonly int GlowId = Shader.PropertyToID(BundyPortalAssetRules.GlowProperty);
    private static readonly MaterialPropertyBlock Block = new MaterialPropertyBlock();
    private static readonly List<Ring> Rings = new List<Ring>();

    /// <summary>
    /// Follows every Stranger's applied portal snapshot. Called once from plugin start after the portal bundle loads;
    /// does nothing when the bundle is not ready.
    /// </summary>
    internal static void Subscribe()
    {
        if (!BundyPortalAssets.Ready)
            return;

        BundyAIBase.PortalSnapshotApplied -= OnSnapshotApplied;
        BundyAIBase.PortalSnapshotApplied += OnSnapshotApplied;
    }

    private static void OnSnapshotApplied(BundyAIBase stranger, BundyPortalSnapshot snapshot, bool tornDown)
    {
        if (tornDown || stranger.isEnemyDead)
        {
            DiscardRings(stranger, tornDown ? "teardown" : "dead");
            return;
        }

        // An abort (always stage None) closes this sequence's rings from the abort moment; it never shows a new one.
        if (((BundyPortalFlags)snapshot.Flags & BundyPortalFlags.Aborted) != 0)
        {
            for (int i = 0; i < Rings.Count; i++)
            {
                Ring ring = Rings[i];
                if (ReferenceEquals(ring.Owner, stranger) && ring.Generation == snapshot.Generation)
                    ring.Abort(snapshot.StageStart);
            }
            return;
        }

        // Applied twice, or a stage that shows no new ring: nothing new.
        if (!BundyPortalPresenterRules.ShowsRing((BundyPortalStage)snapshot.Stage, out BundyPortalEnd end) ||
            FindRing(stranger, snapshot.Generation, end) != null)
            return;

        CreateRing(stranger, snapshot, end);
    }

    private static void CreateRing(BundyAIBase stranger, in BundyPortalSnapshot snapshot, BundyPortalEnd end)
    {
        GameObject prefab = BundyPortalAssets.Prefab;
        if (prefab == null) // null whenever the bundle is not ready
            return;

        bool entrance = end == BundyPortalEnd.Entrance;
        bool onWall = ((BundyPortalFlags)snapshot.Flags & (entrance ? BundyPortalFlags.EntranceOnWall : BundyPortalFlags.ExitOnWall)) != 0;
        Vector3 point = entrance ? snapshot.EntrancePosition : snapshot.ExitPosition;
        float width = entrance ? snapshot.EntranceWidth : snapshot.ExitWidth;
        BundyPortalPose disc = BundyPortalPlacementPolicy.Disc(end, onWall,
            new BundyPortalPose(point.x, point.y, point.z, entrance ? snapshot.EntranceYaw : snapshot.ExitYaw));
        var discPoint = new Vector3(disc.X, disc.Y, disc.Z);

        GameObject root = Object.Instantiate(prefab, discPoint, Quaternion.Euler(0f, disc.YawDegrees, 0f));
        root.name = $"StrangerPortal_{end}_{snapshot.Generation}";
        // The bundle's ring is 2 m across; height is the placement's ring height, depth unscaled so LightAnchor stays 0.35 m out.
        root.transform.localScale = new Vector3(width / AuthoredRingDiameterMeters, BundyPortalPlacementPolicy.RingHeightMeters / AuthoredRingDiameterMeters, 1f);
        root.SetActive(true);
        Ring ring = root.AddComponent<Ring>();
        // The burst offset is zero for a free-standing ring and the wall ring's standoff for a wall ring, so the
        // burst plays where he appears or vanishes, not at the disc.
        try
        {
            ring.Init(stranger, snapshot.Generation, end, snapshot.StageStart, point - discPoint);
        }
        catch
        {
            // A half-built ring would throw every frame; the event's raiser logs the exception.
            Object.Destroy(root);
            throw;
        }

        Rings.Add(ring);
        if (LogEnabled)
            Log($"ring shown gen={snapshot.Generation} end={end} wall={onWall} width={width:F1} seconds={ServerNow() - snapshot.StageStart:F2}");
    }

    private static void DiscardRings(BundyAIBase stranger, string reason)
    {
        for (int i = Rings.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(Rings[i].Owner, stranger))
                Rings[i].Discard(reason);
        }
    }

    private static Ring FindRing(BundyAIBase stranger, uint generation, BundyPortalEnd end)
    {
        for (int i = 0; i < Rings.Count; i++)
        {
            Ring ring = Rings[i];
            if (ReferenceEquals(ring.Owner, stranger) && ring.Generation == generation && ring.End == end)
                return ring;
        }

        return null;
    }

    // Never List.Remove: Unity's Equals treats two destroyed objects as equal.
    private static void Remove(Ring ring)
    {
        for (int i = 0; i < Rings.Count; i++)
        {
            if (ReferenceEquals(Rings[i], ring))
            {
                Rings.RemoveAt(i);
                return;
            }
        }
    }

    private static double ServerNow() =>
        NetworkManager.Singleton != null ? NetworkManager.Singleton.ServerTime.Time : Time.timeAsDouble;

    private static bool LogEnabled => BundyPlugin.Log != null && BundyLogGate.Allows(BundyLogCategory.Core, 0);

    private static void Log(string message) => BundyPlugin.Log.LogInfo("[BundyPortal] " + message);

    private static AudioSource CreateSource(Transform anchor, string name, AudioMixerGroup group, AnimationCurve rolloff)
    {
        var sourceObject = new GameObject(name);
        sourceObject.transform.SetParent(anchor, false);
        AudioSource source = sourceObject.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.outputAudioMixerGroup = group;
        source.spatialBlend = 1f;
        source.dopplerLevel = 0f;
        source.rolloffMode = AudioRolloffMode.Custom;
        source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, rolloff);
        source.minDistance = 1f;
        source.maxDistance = AudioMaxDistanceMeters;
        source.spread = AudioSpread;
        source.priority = AudioPriority;
        sourceObject.AddComponent<OccludeAudio>().useReverb = true;
        return source;
    }

    /// <summary>One ring on its own root: it removes itself from <see cref="Rings"/> on every ending, scene unload included.</summary>
    private sealed class Ring : MonoBehaviour
    {
        internal BundyAIBase Owner;
        internal uint Generation;
        internal BundyPortalEnd End;

        private double _ignition;
        private float _abortSeconds = BundyPortalPresenterRules.NotAborted;
        private Renderer _disc;
        private float _authoredGlow;
        private ParticleSystem _rim;
        private ParticleSystem[] _rimSystems;
        private float[] _rimRates;
        private ParticleSystem _burst;
        private Light _light;
        private HDAdditionalLightData _hdLight;
        private AudioSource _loop;
        private AudioSource _oneShot;
        private float _flickerSeed;
        private float _appliedLevel = -1f;
        private bool _openDone;
        private bool _loopStarted;
        private bool _stepDone;
        private bool _closeDone;
        private bool _gone;
        private float _discardAt;

        internal void Init(BundyAIBase owner, uint generation, BundyPortalEnd end, double ignition, Vector3 burstOffset)
        {
            Owner = owner;
            Generation = generation;
            End = end;
            _ignition = ignition;

            Transform root = transform;
            _disc = root.Find(BundyPortalAssetRules.DiscChild).GetComponent<Renderer>();
            _authoredGlow = _disc.sharedMaterial.GetFloat(GlowId);
            Block.SetFloat(OpenId, 0f);
            Block.SetFloat(GlowId, _authoredGlow);
            _disc.SetPropertyBlock(Block);

            _rim = root.Find(BundyPortalAssetRules.RimChild).GetComponent<ParticleSystem>();
            _rimSystems = _rim.GetComponentsInChildren<ParticleSystem>(true);
            _rimRates = new float[_rimSystems.Length];
            for (int i = 0; i < _rimSystems.Length; i++)
            {
                ParticleSystem.EmissionModule emission = _rimSystems[i].emission;
                _rimRates[i] = emission.rateOverTimeMultiplier;
                emission.rateOverTimeMultiplier = 0f;
            }

            _burst = root.Find(BundyPortalAssetRules.BurstChild).GetComponent<ParticleSystem>();
            _burst.transform.position += burstOffset;

            Transform anchor = root.Find(BundyPortalAssetRules.LightAnchorChild);
            var lightObject = new GameObject("PortalLight");
            lightObject.transform.SetParent(anchor, false);
            _hdLight = lightObject.AddHDLight(HDLightTypeAndShape.Point);
            _light = lightObject.GetComponent<Light>();
            _light.color = LightColor;
            _light.range = LightRangeMeters;
            _light.shadows = LightShadows.None;
            _light.enabled = false;
            _hdLight.SetIntensity(0f, LightUnit.Lumen);

            AudioMixerGroup group = owner.creatureSFX != null && owner.creatureSFX.outputAudioMixerGroup != null
                ? owner.creatureSFX.outputAudioMixerGroup
                : BundyAIBase.FindDiageticSfxMixerGroup();
            AnimationCurve rolloff = BundyAIBase.BuildFastFalloffCurve();
            _loop = CreateSource(anchor, "PortalLoop", group, rolloff);
            _loop.clip = BundyPortalAssets.LoopClip;
            _loop.loop = true;
            _loop.volume = 0f;
            _oneShot = CreateSource(anchor, "PortalOneShot", group, rolloff);
            _oneShot.volume = OneShotVolume;

            _flickerSeed = Random.Range(0f, 100f);

            // Cues already past on a late join are skipped.
            float seconds = (float)(ServerNow() - ignition);
            _openDone = seconds >= BundyPortalAssets.OpenClip.length;
            _stepDone = seconds >= BundyPortalPresenterRules.StepSeconds(end);
            _closeDone = seconds >= BundyPortalPresenterRules.CloseStartSeconds(end, BundyPortalPresenterRules.NotAborted);

            _rim.Play(true);
        }

        internal void Abort(double abortAt) => _abortSeconds = Mathf.Min(_abortSeconds, (float)(abortAt - _ignition));

        private float LevelAt(double now) => BundyPortalPresenterRules.Level(End, (float)(now - _ignition), _abortSeconds);

        private void Update()
        {
            // A Stranger destroyed without the teardown event.
            if (Owner == null)
            {
                Discard("stranger gone");
                return;
            }

            double now = ServerNow();
            float seconds = (float)(now - _ignition);
            if (_gone)
            {
                if (seconds >= _discardAt)
                    Discard("done");
                return;
            }

            PlayCues(seconds);
            if (seconds >= BundyPortalPresenterRules.GoneSeconds(End, _abortSeconds))
            {
                GoInert(seconds);
                return;
            }

            float level = LevelAt(now);
            float flicker = Mathf.PerlinNoise(_flickerSeed, Time.time * FlickerHz);
            Block.SetFloat(OpenId, level);
            Block.SetFloat(GlowId, _authoredGlow * Mathf.Lerp(GlowFlickerMin, 1f, flicker));
            _disc.SetPropertyBlock(Block);
            if (level != _appliedLevel)
            {
                _appliedLevel = level;
                for (int i = 0; i < _rimSystems.Length; i++)
                {
                    ParticleSystem.EmissionModule emission = _rimSystems[i].emission;
                    emission.rateOverTimeMultiplier = _rimRates[i] * level;
                }
                _light.enabled = level > 0f;
            }

            // Rewritten every frame: the flicker, and HDRP may reseed a runtime light's intensity.
            _hdLight.intensity = LightLumens * level * Mathf.Lerp(LightFlickerMin, 1f, flicker);
            _loop.volume = LoopVolume * BundyPortalPresenterRules.LoopLevel(level, NewerLevels(now));
            if (!_loopStarted && seconds >= 0f)
            {
                _loopStarted = true;
                _loop.Play();
            }
        }

        private void PlayCues(float seconds)
        {
            // Starts mid-clip by the network delay, so it stays in step with the ring.
            if (!_openDone && seconds >= 0f)
            {
                _openDone = true;
                AudioClip open = BundyPortalAssets.OpenClip;
                if (seconds < open.length)
                {
                    _oneShot.clip = open;
                    _oneShot.time = seconds;
                    _oneShot.Play();
                }
            }

            // PlayOneShot from here on, so the cues overlap the open and each other on the one source.
            if (!_stepDone && seconds >= BundyPortalPresenterRules.StepSeconds(End))
            {
                _stepDone = true;
                if (BundyPortalPresenterRules.StepPlays(End, _abortSeconds))
                {
                    _oneShot.PlayOneShot(BundyPortalAssets.StepClip);
                    _burst.Play();
                    _burst.Emit(BurstParticles);
                }
            }

            if (!_closeDone && seconds >= BundyPortalPresenterRules.CloseStartSeconds(End, _abortSeconds))
            {
                _closeDone = true;
                _oneShot.PlayOneShot(BundyPortalAssets.CloseClip);
            }
        }

        // The one-shot source keeps playing the close tail; the linger covers it and the last particles.
        private void GoInert(float seconds)
        {
            _gone = true;
            _discardAt = seconds + LingerSeconds;
            Block.SetFloat(OpenId, 0f);
            Block.SetFloat(GlowId, _authoredGlow);
            _disc.SetPropertyBlock(Block);
            _rim.Stop(true, ParticleSystemStopBehavior.StopEmitting);
            _light.enabled = false;
            _loop.Stop();
        }

        // The summed level of the newer rings of the same Stranger, which the loop gives way to.
        private float NewerLevels(double now)
        {
            float sum = 0f;
            for (int i = 0; i < Rings.Count; i++)
            {
                Ring other = Rings[i];
                if (ReferenceEquals(other.Owner, Owner) && other._ignition > _ignition)
                    sum += other.LevelAt(now);
            }

            return sum;
        }

        internal void Discard(string reason)
        {
            Remove(this);
            _loop.Stop();
            _oneShot.Stop();
            if (LogEnabled)
                Log($"ring removed gen={Generation} end={End} reason={reason}");
            Destroy(gameObject);
        }

        private void OnDestroy() => Remove(this);
    }
}
