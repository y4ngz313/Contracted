using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy.AI;

// The saw contact. The server decides one contact at a time (material, point, normal) and sends every
// begin, move and end through SetSawContactClientRpc; every peer, host included, presents the contact
// from that message alone: the wall thud and the per-material cut loop.
public abstract partial class BundyAIBase
{
    private enum SawContactSource : byte
    {
        None,
        WallImpact,
        Flesh,
        Sweep,
        External,
    }

    // Cut loop volume at full envelope gain.
    private const float SawCutLoopVolume = 0.5f;
    private const float SawSweepProbeRadius = 0.08f;
    // How far behind a cast's start a ray looks for the surface of a collider the cast started inside,
    // beyond the cast's own length.
    private const float CastHitBackOffMetres = 0.25f;
    private static readonly RaycastHit[] SawSweepHits = new RaycastHit[8];
    // The Base Layer state the PullStart trigger enters. NetworkAnimator carries the server's entry into it
    // to every client, so every peer, host included, sees each pull start on its own animator.
    private static readonly int PullStartStateHash = Animator.StringToHash("PullStart");

    // Server.
    private BundySawContactSender _sawContactSender;
    private SawContactSource _sawContactSource;
    // When the contact ends without a fresh hit; 0 = no hold.
    private float _sawContactHoldUntil;
    private float _nextSawSweepProbeAt;
    // The sweep's last classified collider, so a blade dragged along one surface classifies it once.
    private Collider _sawSweepCollider;
    private BundySawContactMaterial _sawSweepMaterial;
    // Where the blade last touched which victim during the current blade window.
    private PlayerControllerB _sawBladeContactVictim;
    private Vector3 _sawBladeContactPoint;
    private bool _sawContactNonServerLogged;

    private BundySawCutLoopEnvelope _sawCutEnvelope;
    private readonly AudioSource[] _sawCutVoices = new AudioSource[2];

    // Every peer: the saw effects (null until the saw prop resolves, and for good when the effects sidecar is
    // not ready or this Stranger is torn down), whether this peer has seen the saw stall since its last pull
    // start, and whether its animator was in the pull-start state last frame.
    private BundySawFxPresenter _sawFx;
    private bool _sawFxCreateAttempted;
    private bool _sawStallSeen;
    private bool _sawFxInPullStart;

    /// <summary>
    /// Server: start the saw contact at <paramref name="point"/>, or move the live one there. For server
    /// actions that hold the blade on a surface; the contact lasts until <see cref="EndSawContact"/> or the
    /// end of the action.
    /// </summary>
    internal void BeginOrMoveSawContact(Vector3 point, Vector3 normal, BundySawContactMaterial material)
    {
        SetSawContactServer(SawContactSource.External, material, point, normal, 0f, BundySawContactFlags.None);
    }

    /// <summary>Server: end the saw contact on every peer. Nothing happens when no contact is live.</summary>
    internal void EndSawContact(string reason)
    {
        // A non-server peer never holds a live contact: its End() is false, so it returns without logging.
        if (!_sawContactSender.End() || !IsSawContactServer())
            return;

        _sawContactSource = SawContactSource.None;
        _sawContactHoldUntil = 0f;
        if (ShouldLog(BundyLogCategory.Combat, 1))
            LogInfo(BundyLogCategory.Combat, 1, $"saw contact end reason={reason}");
        // A despawned Bundy sends nothing: every peer tears its presentation down on despawn.
        if (IsSpawned)
            SetSawContactClientRpc((byte)BundySawContactMaterial.None, Vector3.zero, Vector3.zero, (byte)BundySawContactFlags.None);
    }

    /// <summary>The saw contact material of a hit collider, from its tag and its collider, physic-material and renderer-material names.</summary>
    internal static BundySawContactMaterial ClassifySawSurface(Collider collider)
    {
        if (collider == null)
            return BundySawSurfaceClassifier.Classify(null, null, null, null);

        PhysicMaterial physicMaterial = collider.sharedMaterial;
        Renderer renderer = collider.GetComponentInParent<Renderer>();
        Material rendererMaterial = renderer != null ? renderer.sharedMaterial : null;
        return BundySawSurfaceClassifier.Classify(
            collider.tag,
            collider.name,
            physicMaterial != null ? physicMaterial.name : null,
            rendererMaterial != null ? rendererMaterial.name : null);
    }

    // Server, after a landed basic hit: a short flesh contact where the blade met the victim.
    private void BeginSawFleshContact(PlayerControllerB victim)
    {
        Vector3 chest = victim.transform.position + Vector3.up * 0.9f;
        Vector3 point = _sawBladeContactVictim == victim ? _sawBladeContactPoint : chest;
        Vector3 normal = point - chest;
        SetSawContactServer(
            SawContactSource.Flesh,
            BundySawContactMaterial.Flesh,
            point,
            normal.sqrMagnitude > 0.0001f ? normal.normalized : -transform.forward,
            BundySawContactSender.FleshHoldSeconds,
            BundySawContactFlags.None);
    }

    private void SetSawContactServer(
        SawContactSource source,
        BundySawContactMaterial material,
        Vector3 point,
        Vector3 normal,
        float holdSeconds,
        BundySawContactFlags impactFlags)
    {
        if (!IsSawContactServer())
            return;

        if (material == BundySawContactMaterial.None)
        {
            EndSawContact("contact without a material");
            return;
        }

        // Another source or a fresh impact starts a new contact; its NewContact message replaces the
        // live one on every peer, so no end is sent in between.
        if (source != _sawContactSource || impactFlags != BundySawContactFlags.None)
            _sawContactSender.End();

        _sawContactSource = source;
        _sawContactHoldUntil = holdSeconds > 0f ? Time.time + holdSeconds : 0f;
        if (!_sawContactSender.TryUpdate(material, point.x, point.y, point.z, Time.time, out BundySawContactFlags flags))
            return;

        flags |= impactFlags;
        if ((flags & BundySawContactFlags.NewContact) != 0 && ShouldLog(BundyLogCategory.Combat, 1))
        {
            LogInfo(
                BundyLogCategory.Combat, 1,
                $"saw contact begin source={source} material={material} point={FormatVector(point)} flags={flags}");
        }

        // A despawned Bundy sends nothing: every peer tears its presentation down on despawn.
        if (IsSpawned)
            SetSawContactClientRpc((byte)material, point, normal, (byte)flags);
    }

    // Server, every frame: a held contact ends when its hold runs out; a wall contact that stalled the saw
    // ends with the stall.
    private void UpdateSawContactServer()
    {
        if (!_sawContactSender.Active)
            return;

        if (_sawContactHoldUntil > 0f)
        {
            if (Time.time >= _sawContactHoldUntil)
                EndSawContact("hold expired");
        }
        else if (_sawContactSource == SawContactSource.WallImpact && !_sawStalled)
        {
            EndSawContact("saw stall ended");
        }
    }

    // Server, effects only: while the blade window is open but no wall impact can resolve (the spin's later
    // revolutions, the wall-impact cooldown), the blade bar is swept against the world so a blade dragged
    // along a surface still shows its contact. It changes no gameplay state and never replaces a wall,
    // flesh or external contact.
    private void UpdateSawSweepProbe()
    {
        if (!_chainsawBladeWindowActive ||
            _chainsawBladeHitbox == null ||
            CanResolveChainsawWallImpact() ||
            (_sawContactSource != SawContactSource.None && _sawContactSource != SawContactSource.Sweep) ||
            Time.time < _nextSawSweepProbeAt ||
            !IsSawContactServer())
            return;

        _nextSawSweepProbeAt = Time.time + BundySawContactSender.SweepProbeIntervalSeconds;
        if (!_chainsawBladeHitbox.TryGetBladeSegment(out Vector3 start, out Vector3 end, out _))
            return;

        Vector3 bar = end - start;
        float length = bar.magnitude;
        if (length < 0.01f)
            return;

        Vector3 direction = bar / length;
        int hitCount = Physics.SphereCastNonAlloc(
            start,
            SawSweepProbeRadius,
            direction,
            SawSweepHits,
            length,
            GetWorldCollisionMask(),
            QueryTriggerInteraction.Ignore);

        float bestDistance = float.PositiveInfinity;
        Collider bestCollider = null;
        Vector3 bestPoint = Vector3.zero;
        Vector3 bestNormal = -direction;
        for (int i = 0; i < hitCount; i++)
        {
            RaycastHit hit = SawSweepHits[i];
            SawSweepHits[i] = default;
            if (hit.distance >= bestDistance ||
                !IsBundyMovementBlockingCollider(hit.collider) ||
                !TryGetCastHitSurface(hit, start, direction, length, out Vector3 point, out Vector3 normal))
                continue;

            bestDistance = hit.distance;
            bestCollider = hit.collider;
            bestPoint = point;
            bestNormal = normal.sqrMagnitude > 0.0001f ? normal.normalized : -direction;
        }

        if (bestCollider == null)
            return;

        if (bestCollider != _sawSweepCollider)
        {
            _sawSweepCollider = bestCollider;
            _sawSweepMaterial = ClassifySawSurface(bestCollider);
        }

        SetSawContactServer(
            SawContactSource.Sweep,
            _sawSweepMaterial,
            bestPoint,
            bestNormal,
            BundySawContactSender.SweepReleaseSeconds,
            BundySawContactFlags.None);
    }

    // A cast hit's surface point and normal. A cast that starts inside a collider reports no point: then the
    // collider's closest point to the cast start, when the start lies outside the collider, or else where a
    // ray from behind the start, along the cast, enters the collider. False when neither finds the surface.
    private static bool TryGetCastHitSurface(
        RaycastHit hit,
        Vector3 start,
        Vector3 direction,
        float castDistance,
        out Vector3 point,
        out Vector3 normal)
    {
        point = hit.point;
        normal = hit.normal;
        if (hit.distance > 0f)
            return true;

        Collider collider = hit.collider;
        if (SupportsClosestPoint(collider))
        {
            point = collider.ClosestPoint(start);
            normal = start - point;
            if (normal.sqrMagnitude > 0.0001f)
                return true;
        }

        float backOff = castDistance + CastHitBackOffMetres;
        if (collider.Raycast(new Ray(start - direction * backOff, direction), out RaycastHit entry, backOff + castDistance))
        {
            point = entry.point;
            normal = entry.normal;
            return true;
        }

        return false;
    }

    private static bool SupportsClosestPoint(Collider collider)
    {
        return collider is BoxCollider ||
            collider is SphereCollider ||
            collider is CapsuleCollider ||
            (collider is MeshCollider mesh && mesh.convex);
    }

    // The server owns the saw contact; a non-server peer reaching a server method means that broke.
    private bool IsSawContactServer()
    {
        if (IsServer)
            return true;

        if (!_sawContactNonServerLogged)
        {
            _sawContactNonServerLogged = true;
            LogError("Saw contact ran on a non-server peer; nothing was sent.");
        }

        return false;
    }

    [ClientRpc]
    private void SetSawContactClientRpc(byte material, Vector3 point, Vector3 normal, byte flags)
    {
        ApplySawContactLocal((BundySawContactMaterial)material, point, normal, (BundySawContactFlags)flags);
    }

    // Every peer, host included: present the contact the server sent. Material None ends it.
    private void ApplySawContactLocal(
        BundySawContactMaterial material,
        Vector3 point,
        Vector3 normal,
        BundySawContactFlags flags)
    {
        if (isEnemyDead)
            return;

        const BundySawContactFlags impactBegin = BundySawContactFlags.NewContact | BundySawContactFlags.Impact;
        if ((flags & impactBegin) == impactBegin)
        {
            PlayBundyAudioLocal(
                BundyAudioCue.ChainsawWallImpact,
                BundyAudioCatalog.PickIndex(BundyAudioCue.ChainsawWallImpact),
                ChainsawAudioVolume,
                UnityEngine.Random.Range(0.92f, 1.06f));
        }

        // A stalled saw cuts nothing: the cut loop follows the contact only while the saw runs.
        StartSawCutVoice(_sawCutEnvelope.Apply(BundySawCutLoopEnvelope.LoopMaterial(material, flags)), material);
        if ((flags & BundySawContactFlags.Stalled) != 0)
            _sawStallSeen = true;
        _sawFx?.OnContact(material, point, normal, flags, Time.time);
    }

    // Starts a cut loop voice on the blade contact emitter at a random point in the material's clip.
    private void StartSawCutVoice(int voice, BundySawContactMaterial material)
    {
        if (voice < 0)
            return;

        AudioClip clip = BundyAudioCatalog.GetSawCutClip(material);
        if (clip == null)
        {
            // Silent for this material only: the voice must not go on playing another material's clip.
            StopLoopLayer(_sawCutVoices[voice]);
            return;
        }

        EnsureLoopLayerSource(ref _sawCutVoices[voice], ResolveChainsawContactAudioSource(), BundyAudioProfile.SawContact);
        AudioSource source = _sawCutVoices[voice];
        if (source == null)
            return;

        StartLoopLayer(source, clip, loopSource: true, restart: true);
        source.timeSamples = UnityEngine.Random.Range(0, clip.samples);
    }

    // Every peer, every frame: the cut loop voices follow the envelope. A voice that fell silent goes to
    // volume 0 that frame and stops on the next.
    private void UpdateSawCutLoop(float dt)
    {
        _sawCutEnvelope.Step(dt);
        for (int voice = 0; voice < _sawCutVoices.Length; voice++)
        {
            AudioSource source = _sawCutVoices[voice];
            if (source == null || !source.isPlaying)
                continue;

            if (_sawCutEnvelope.VoiceMaterial(voice) != BundySawContactMaterial.None)
                source.volume = SawCutLoopVolume * _sawCutEnvelope.VoiceGain(voice);
            else if (source.volume > 0f)
                source.volume = 0f;
            else
                source.Stop();
        }
    }

    // Every peer, every frame, after the cut loop: the contact particles, exhaust and glow. The exhaust and
    // glow run while the engine loop plays and the saw has not stalled; a pull start (this peer's animator
    // entering the pull-start state) coughs a puff and ends the stall.
    private void UpdateSawFx()
    {
        if (_sawFx == null)
        {
            if (_sawFxCreateAttempted || _latchedChainsawProp == null)
                return;

            _sawFxCreateAttempted = true;
            _sawFx = BundySawFxPresenter.Create(_latchedChainsawProp, NetworkObjectId);
            _sawFxInPullStart = IsAnimatorInPullStart();
            return;
        }

        bool inPullStart = IsAnimatorInPullStart();
        bool pullStart = inPullStart && !_sawFxInPullStart;
        _sawFxInPullStart = inPullStart;
        if (pullStart)
            _sawStallSeen = false;

        bool running = !isEnemyDead &&
            !_sawStallSeen &&
            _movementLoopAudioSource != null &&
            _movementLoopAudioSource.isPlaying;
        _sawFx.Tick(Time.time, running, pullStart);
    }

    // Whether this peer's animator is in the pull-start state or blending into it.
    private bool IsAnimatorInPullStart()
    {
        if (creatureAnimator == null || !creatureAnimator.isInitialized)
            return false;

        AnimatorStateInfo state = creatureAnimator.IsInTransition(0)
            ? creatureAnimator.GetNextAnimatorStateInfo(0)
            : creatureAnimator.GetCurrentAnimatorStateInfo(0);
        return state.shortNameHash == PullStartStateHash;
    }

    // Every peer: stop the saw contact presentation at once (death, network despawn, destroy).
    private void TearDownSawContactLocal()
    {
        StopLoopLayer(_sawCutVoices[0]);
        StopLoopLayer(_sawCutVoices[1]);
        _sawCutEnvelope = default;
        _sawFx?.TearDown();
        _sawFx = null;
        _sawStallSeen = false;
    }
}
