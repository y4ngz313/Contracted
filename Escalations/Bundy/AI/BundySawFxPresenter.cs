using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy.AI;

/// <summary>
/// One Stranger's saw effects on one peer: a pooled contact particle emitter per material, the chop marks
/// (<see cref="BundySawChopMarks"/>), and the exhaust and engine glow on the saw. Created once the saw prop
/// resolves and only when <see cref="BundySawFxAssets"/> is ready; every object is made at creation, so
/// <see cref="OnContact"/> and <see cref="Tick"/> allocate nothing and search nothing.
/// </summary>
internal sealed class BundySawFxPresenter
{
    private const float RampSeconds = 0.1f;
    private const float MoveSeconds = 0.1f;
    private const float NormalOffsetMetres = 0.01f;
    // A stopped emitter's leftover particles finish in about this long.
    private const float RushSeconds = 0.3f;
    private const float MaxRushSpeed = 8f;
    private const float RetireIntervalSeconds = 0.25f;
    private const int ExhaustPuffCount = 12;
    // EnemyAI.EnableEnemyMesh(false) moves an enemy's renderers to this layer, which no player camera renders.
    private const int HiddenEnemyLayer = 23;

    // The saw bar, engine to tip, in the prop's local space.
    private static readonly Vector3 BarLocalDirection = new Vector3(-0.6995f, -0.0224f, 0.7142f);
    private static readonly Vector3 ExhaustLocalPosition = new Vector3(-0.2249f, 0.1403f, 0.0781f);
    private static readonly Vector3 ExhaustLocalDirection = new Vector3(-0.9413f, -0.1429f, -0.3058f);
    private static readonly Vector3 GlowLocalPosition = new Vector3(-0.2043f, 0.1745f, 0.1442f);

    private sealed class Emitter
    {
        public GameObject Root;
        public Transform Transform;
        public ParticleSystem System;
        public ParticleSystem[] Systems;
        public float[] BaseRates;
        // Simulation speed of a stopped emitter, so the longest start lifetime ends in about RushSeconds.
        public float RushSpeed;
    }

    private readonly Transform _prop;
    // One of the saw's own body renderers; the exhaust and glow renderers show only while it shows.
    private readonly SkinnedMeshRenderer _body;
    private readonly ParticleSystemRenderer[] _effectRenderers;
    private bool _effectsVisible = true;
    private readonly Emitter[] _emitters = new Emitter[3];
    // The emitting emitter's slot (Metal 0, Concrete 1, Wood 2), or -1.
    private int _live = -1;
    private bool _ramping;
    private bool _moving;
    private float _startedAt;
    private float _movedAt;
    private Vector3 _fromPosition;
    private Vector3 _toPosition;
    private Quaternion _fromRotation;
    private Quaternion _toRotation;
    // One bit per emitter that was stopped and may still hold particles.
    private int _stoppedMask;
    private float _nextRetireAt;
    private BundySawChopMarkSpacing _markSpacing;

    private ParticleSystem _exhaust;
    private ParticleSystem[] _exhaustSystems;
    private float[] _exhaustBaseRates;
    private bool _exhaustOn;
    private ParticleSystem _glow;
    private bool _glowOn;

    private BundySawFxPresenter(Transform prop, ulong id)
    {
        _prop = prop;
        _body = prop.GetComponentInChildren<SkinnedMeshRenderer>(true);
        for (int slot = 0; slot < _emitters.Length; slot++)
            _emitters[slot] = CreateEmitter((BundySawContactMaterial)((int)BundySawContactMaterial.Metal + slot), id);

        // The prop's lossy scale is 1.75 in the authored prefab; the anchors undo it so the effects are authored at world scale 1.
        float scale = prop.lossyScale.x;
        Vector3 anchorScale = Vector3.one * (scale > 0.0001f ? 1f / scale : 1f);
        Transform exhaustAnchor = CreateAnchor("StrangerSaw_ExhaustAnchor", ExhaustLocalPosition, ExhaustLocalDirection, anchorScale);
        Transform glowAnchor = CreateAnchor("StrangerSaw_GlowAnchor", GlowLocalPosition, BarLocalDirection, anchorScale);

        GameObject exhaust = InstantiateAtAnchor(BundySawFxAssets.Exhaust, exhaustAnchor);
        _exhaust = exhaust.GetComponent<ParticleSystem>();
        if (_exhaust != null)
        {
            _exhaustSystems = exhaust.GetComponentsInChildren<ParticleSystem>(true);
            _exhaustBaseRates = ReadBaseRates(_exhaustSystems);
            SetRates(_exhaustSystems, _exhaustBaseRates, 0f);
            _exhaust.Play(true);
        }

        _glow = InstantiateAtAnchor(BundySawFxAssets.EngineGlow, glowAnchor).GetComponent<ParticleSystem>();
        // The prop has no particle renderer of its own: these are the exhaust's and the glow's.
        _effectRenderers = prop.GetComponentsInChildren<ParticleSystemRenderer>(true);
    }

    /// <summary>The presenter for the Stranger whose saw is <paramref name="prop"/>; null when the effects sidecar is not ready.</summary>
    internal static BundySawFxPresenter Create(Transform prop, ulong id)
    {
        return prop != null && BundySawFxAssets.Ready ? new BundySawFxPresenter(prop, id) : null;
    }

    /// <summary>
    /// The contact the server sent: begins, moves or ends the material's particles, and tries the chop marks
    /// the spacing calls for. Flesh and None end the particles; the blood is the flesh visual.
    /// </summary>
    internal void OnContact(
        BundySawContactMaterial material,
        Vector3 point,
        Vector3 normal,
        BundySawContactFlags flags,
        float now)
    {
        if ((flags & BundySawContactFlags.NewContact) != 0 || material == BundySawContactMaterial.None)
            _markSpacing.Reset();

        int slot = (int)material - (int)BundySawContactMaterial.Metal;
        if (slot < 0 || slot >= _emitters.Length || _prop == null)
        {
            StopLive(now);
            return;
        }

        if (_live != slot)
            StopLive(now);

        Vector3 strike = _prop.TransformDirection(BarLocalDirection).normalized;
        var placer = new ChopMarkPlacer(material, normal, strike);
        _markSpacing.Place(material, flags, point.x, point.y, point.z, ref placer);

        Emitter emitter = _emitters[slot];
        if (emitter == null || emitter.Root == null)
            return;

        Vector3 position = normal.sqrMagnitude > 1e-8f ? point + normal.normalized * NormalOffsetMetres : point;
        Quaternion rotation = Quaternion.LookRotation(EmitDirection(strike, normal), Vector3.up);
        if (_live != slot)
        {
            Start(slot, emitter, position, rotation, now);
        }
        else if ((flags & BundySawContactFlags.NewContact) != 0)
        {
            emitter.Transform.SetPositionAndRotation(position, rotation);
            _moving = false;
        }
        else
        {
            _fromPosition = emitter.Transform.position;
            _fromRotation = emitter.Transform.rotation;
            _toPosition = position;
            _toRotation = rotation;
            _movedAt = now;
            _moving = true;
        }
    }

    /// <summary>
    /// Every frame on a living Stranger: the contact ramp and glide, the stopped emitters' retirement, the
    /// exhaust and glow following <paramref name="running"/>, and their renderers following the saw body's
    /// visibility. <paramref name="pullStart"/> is the frame the pull-start began: the exhaust coughs a puff.
    /// </summary>
    internal void Tick(float now, bool running, bool pullStart)
    {
        bool visible = _body == null || (_body.enabled && _body.gameObject.layer != HiddenEnemyLayer && !_body.forceRenderingOff);
        if (visible != _effectsVisible)
        {
            _effectsVisible = visible;
            for (int i = 0; i < _effectRenderers.Length; i++)
            {
                if (_effectRenderers[i] != null)
                    _effectRenderers[i].enabled = visible;
            }
        }

        if (pullStart && _exhaust != null)
            _exhaust.Emit(ExhaustPuffCount);
        SetExhaust(running);
        SetGlow(running);

        if (_live >= 0)
        {
            Emitter emitter = _emitters[_live];
            if (emitter == null || emitter.Root == null)
            {
                _live = -1;
            }
            else
            {
                if (_ramping)
                {
                    float weight = Mathf.Clamp01((now - _startedAt) / RampSeconds);
                    SetRates(emitter.Systems, emitter.BaseRates, weight);
                    _ramping = weight < 1f;
                }

                if (_moving)
                {
                    float weight = Mathf.Clamp01((now - _movedAt) / MoveSeconds);
                    emitter.Transform.SetPositionAndRotation(
                        Vector3.Lerp(_fromPosition, _toPosition, weight),
                        Quaternion.Slerp(_fromRotation, _toRotation, weight));
                    _moving = weight < 1f;
                }
            }
        }

        if (_stoppedMask != 0 && now >= _nextRetireAt)
            RetireDead(now);
    }

    /// <summary>Death, despawn or destroy: the contact emitters are destroyed, the exhaust stops emitting and the glow goes dark. The exhaust and glow objects go with the saw.</summary>
    internal void TearDown()
    {
        for (int slot = 0; slot < _emitters.Length; slot++)
        {
            Emitter emitter = _emitters[slot];
            _emitters[slot] = null;
            if (emitter != null && emitter.Root != null)
                Object.Destroy(emitter.Root);
        }

        _live = -1;
        _ramping = false;
        _moving = false;
        _stoppedMask = 0;
        SetExhaust(false);
        SetGlow(false);
    }

    // Each chop mark a contact message tries gets its own anchor ray along the message's normal.
    private readonly struct ChopMarkPlacer : IBundySawChopMarkPlacer
    {
        private readonly BundySawContactMaterial _material;
        private readonly Vector3 _normal;
        private readonly Vector3 _strike;

        internal ChopMarkPlacer(BundySawContactMaterial material, Vector3 normal, Vector3 strike)
        {
            _material = material;
            _normal = normal;
            _strike = strike;
        }

        public bool TryPlace(float x, float y, float z) =>
            BundySawChopMarks.TryPlace(_material, new Vector3(x, y, z), _normal, _strike);
    }

    private static Emitter CreateEmitter(BundySawContactMaterial material, ulong id)
    {
        GameObject root = Object.Instantiate(BundySawFxAssets.Contact(material));
        root.name = $"StrangerSaw_Contact_{material}_{id}";
        root.SetActive(false);
        ParticleSystem system = root.GetComponent<ParticleSystem>();
        if (system == null)
        {
            Object.Destroy(root);
            return null;
        }

        ParticleSystem[] systems = root.GetComponentsInChildren<ParticleSystem>(true);
        float tail = 0f;
        for (int i = 0; i < systems.Length; i++)
            tail = Mathf.Max(tail, MaxStartLifetime(systems[i]));

        return new Emitter
        {
            Root = root,
            Transform = root.transform,
            System = system,
            Systems = systems,
            BaseRates = ReadBaseRates(systems),
            RushSpeed = Mathf.Clamp(tail / RushSeconds, 1f, MaxRushSpeed),
        };
    }

    private Transform CreateAnchor(string name, Vector3 localPosition, Vector3 localDirection, Vector3 localScale)
    {
        Transform anchor = new GameObject(name).transform;
        anchor.SetParent(_prop, false);
        anchor.localPosition = localPosition;
        anchor.localRotation = Quaternion.LookRotation(localDirection);
        anchor.localScale = localScale;
        return anchor;
    }

    private static GameObject InstantiateAtAnchor(GameObject prefab, Transform anchor)
    {
        GameObject instance = Object.Instantiate(prefab, anchor, false);
        Transform transform = instance.transform;
        transform.localPosition = Vector3.zero;
        transform.localRotation = Quaternion.identity;
        transform.localScale = Vector3.one;
        return instance;
    }

    private void Start(int slot, Emitter emitter, Vector3 position, Quaternion rotation, float now)
    {
        emitter.Transform.SetPositionAndRotation(position, rotation);
        SetRates(emitter.Systems, emitter.BaseRates, 0f);
        SetSimulationSpeed(emitter, 1f);
        emitter.Root.SetActive(true);
        emitter.System.Play(true);
        _stoppedMask &= ~(1 << slot);
        _live = slot;
        _ramping = true;
        _startedAt = now;
        _moving = false;
    }

    // The live emitter stops emitting and its leftover particles finish, rushed.
    private void StopLive(float now)
    {
        if (_live < 0)
            return;

        int slot = _live;
        _live = -1;
        _ramping = false;
        _moving = false;
        Emitter emitter = _emitters[slot];
        if (emitter == null || emitter.Root == null)
            return;

        emitter.System.Stop(true, ParticleSystemStopBehavior.StopEmitting);
        SetSimulationSpeed(emitter, emitter.RushSpeed);
        _stoppedMask |= 1 << slot;
        _nextRetireAt = now + RetireIntervalSeconds;
    }

    // A stopped emitter whose particles have all died is deactivated.
    private void RetireDead(float now)
    {
        _nextRetireAt = now + RetireIntervalSeconds;
        for (int slot = 0; slot < _emitters.Length; slot++)
        {
            int bit = 1 << slot;
            if ((_stoppedMask & bit) == 0)
                continue;

            Emitter emitter = _emitters[slot];
            if (emitter == null || emitter.Root == null)
            {
                _stoppedMask &= ~bit;
            }
            else if (!emitter.System.IsAlive(true))
            {
                emitter.Root.SetActive(false);
                _stoppedMask &= ~bit;
            }
        }
    }

    // Already-emitted smoke finishes: only the emission rate goes to 0.
    private void SetExhaust(bool on)
    {
        if (on == _exhaustOn || _exhaust == null)
            return;

        _exhaustOn = on;
        SetRates(_exhaustSystems, _exhaustBaseRates, on ? 1f : 0f);
    }

    private void SetGlow(bool on)
    {
        // The one glow particle lives 1000 s; while the glow stays on, a new one replaces it when it dies.
        if (on && _glowOn && _glow != null && _glow.particleCount == 0)
            _glow.Emit(1);
        if (on == _glowOn || _glow == null)
            return;

        _glowOn = on;
        if (on)
        {
            _glow.Play();
            _glow.Emit(1);
        }
        else
        {
            _glow.Clear();
            _glow.Stop();
        }
    }

    private static float[] ReadBaseRates(ParticleSystem[] systems)
    {
        float[] rates = new float[systems.Length];
        for (int i = 0; i < systems.Length; i++)
            rates[i] = systems[i].emission.rateOverTimeMultiplier;
        return rates;
    }

    private static void SetRates(ParticleSystem[] systems, float[] baseRates, float weight)
    {
        for (int i = 0; i < systems.Length; i++)
        {
            ParticleSystem.EmissionModule emission = systems[i].emission;
            emission.rateOverTimeMultiplier = baseRates[i] * weight;
        }
    }

    private static void SetSimulationSpeed(Emitter emitter, float speed)
    {
        for (int i = 0; i < emitter.Systems.Length; i++)
        {
            ParticleSystem.MainModule main = emitter.Systems[i].main;
            main.simulationSpeed = speed;
        }
    }

    // The longest a particle of this system lives: a constant, two constants' maximum, or a curve's multiplier.
    private static float MaxStartLifetime(ParticleSystem system)
    {
        ParticleSystem.MinMaxCurve lifetime = system.main.startLifetime;
        switch (lifetime.mode)
        {
            case ParticleSystemCurveMode.Constant:
                return lifetime.constant;
            case ParticleSystemCurveMode.TwoConstants:
                return lifetime.constantMax;
            default:
                return lifetime.curveMultiplier;
        }
    }

    // The spray axis: the bar reflected off the surface, so the spray leaves the cut the way the chain throws
    // it. The normal itself when the normal or the bar is unusable or the reflection points into the surface.
    private static Vector3 EmitDirection(Vector3 bar, Vector3 normal)
    {
        float normalLength = normal.magnitude;
        if (!(normalLength >= 1e-6f))
            return Vector3.up;

        Vector3 unitNormal = normal / normalLength;
        float barLength = bar.magnitude;
        if (!(barLength >= 1e-6f))
            return unitNormal;

        Vector3 reflected = Vector3.Reflect(bar / barLength, unitNormal);
        return Vector3.Dot(reflected, unitNormal) < 0f ? unitNormal : reflected.normalized;
    }
}
