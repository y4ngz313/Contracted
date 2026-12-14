using System;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>The surface the Stranger's saw is touching, as it crosses the wire. None ends the contact.</summary>
internal enum BundySawContactMaterial : byte
{
    None = 0,
    Metal = 1,
    Concrete = 2,
    Wood = 3,
    Flesh = 4,
}

[Flags]
internal enum BundySawContactFlags : byte
{
    None = 0,
    /// <summary>The first message of a contact.</summary>
    NewContact = 1,
    /// <summary>The point is a stand-in for a surface the server could not recover: try no chop mark.</summary>
    NoMark = 2,
    /// <summary>The swing struck a wall: the thud plays on a new contact.</summary>
    Impact = 4,
    /// <summary>The impact stalled the saw.</summary>
    Stalled = 8,
}

/// <summary>
/// Sorts a hit surface into a saw contact material from its tag and names. Pure (no Unity, no Netcode),
/// so the headless regression fixture links this file directly. An unknown surface is Concrete, never None.
/// </summary>
internal static class BundySawSurfaceClassifier
{
    private static readonly string[] MetalTags = { "Catwalk", "Aluminum", "Metal" };
    private static readonly string[] WoodTags = { "Wood", "Tree" };
    private static readonly string[] FleshTags =
    {
        "Player", "PlayerBody", "PlayerBody1", "PlayerBody2", "PlayerBody3",
        "PlayerRagdoll", "PlayerRagdoll1", "PlayerRagdoll2", "PlayerRagdoll3", "Enemy",
    };
    // Modded surfaces carry their material in the tag text.
    private static readonly string[] MetalTagWords = { "metal", "steel", "alumin", "catwalk", "grate" };
    private static readonly string[] WoodTagWords = { "wood", "plank", "tree" };
    // Untagged props carry their material in the collider, physic-material or renderer-material name.
    // No "tree", "iron" or "tin" here: they match "street", "environment" and "building".
    private static readonly string[] MetalNameWords =
    {
        "railing", "pipe", "vent", "girder", "shipinside", "shiphull", "metal", "steel", "alumin", "catwalk", "grate",
    };
    private static readonly string[] WoodNameWords = { "wood", "plank", "timber" };

    internal static BundySawContactMaterial Classify(
        string tag,
        string colliderName,
        string physicMaterialName,
        string rendererMaterialName)
    {
        if (EqualsAny(tag, MetalTags))
            return BundySawContactMaterial.Metal;
        if (EqualsAny(tag, WoodTags))
            return BundySawContactMaterial.Wood;
        if (EqualsAny(tag, FleshTags))
            return BundySawContactMaterial.Flesh;
        if (ContainsAny(tag, MetalTagWords))
            return BundySawContactMaterial.Metal;
        if (ContainsAny(tag, WoodTagWords))
            return BundySawContactMaterial.Wood;
        if (ContainsAny(colliderName, MetalNameWords) ||
            ContainsAny(physicMaterialName, MetalNameWords) ||
            ContainsAny(rendererMaterialName, MetalNameWords))
            return BundySawContactMaterial.Metal;
        if (ContainsAny(colliderName, WoodNameWords) ||
            ContainsAny(physicMaterialName, WoodNameWords) ||
            ContainsAny(rendererMaterialName, WoodNameWords))
            return BundySawContactMaterial.Wood;
        return BundySawContactMaterial.Concrete;
    }

    private static bool EqualsAny(string value, string[] candidates)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        for (int i = 0; i < candidates.Length; i++)
        {
            if (string.Equals(value, candidates[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool ContainsAny(string value, string[] words)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        for (int i = 0; i < words.Length; i++)
        {
            if (value.IndexOf(words[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }

        return false;
    }
}

/// <summary>
/// The server's send decisions for one saw contact. A contact starts at once and ends at once; in between,
/// at most one update per <see cref="MinUpdateIntervalSeconds"/>, and only when the point moved
/// <see cref="MinMoveMetres"/> or the material changed.
/// </summary>
internal struct BundySawContactSender
{
    internal const float MinUpdateIntervalSeconds = 0.2f;
    internal const float MinMoveMetres = 0.1f;
    // How long a contact lasts without a fresh hit.
    internal const float FleshHoldSeconds = 0.35f;
    internal const float WallHoldSecondsWithoutStall = 0.45f;
    internal const float SweepProbeIntervalSeconds = 0.1f;
    internal const float SweepReleaseSeconds = 0.25f;

    private bool _active;
    private BundySawContactMaterial _material;
    private float _sentX, _sentY, _sentZ, _sentAt;

    internal bool Active => _active;

    /// <summary>Whether this begin or move must be sent, and with which flags.</summary>
    internal bool TryUpdate(
        BundySawContactMaterial material,
        float x,
        float y,
        float z,
        float now,
        out BundySawContactFlags flags)
    {
        flags = BundySawContactFlags.None;
        if (_active)
        {
            if (now - _sentAt < MinUpdateIntervalSeconds)
                return false;
            if (material == _material && DistanceSquared(_sentX, _sentY, _sentZ, x, y, z) < MinMoveMetres * MinMoveMetres)
                return false;
        }
        else
        {
            _active = true;
            flags = BundySawContactFlags.NewContact;
        }

        _material = material;
        _sentX = x;
        _sentY = y;
        _sentZ = z;
        _sentAt = now;
        return true;
    }

    /// <summary>True (send the end) whenever a contact is active; an end is never rate-limited.</summary>
    internal bool End()
    {
        bool wasActive = _active;
        this = default;
        return wasActive;
    }

    internal static float DistanceSquared(float ax, float ay, float az, float bx, float by, float bz)
    {
        float dx = bx - ax;
        float dy = by - ay;
        float dz = bz - az;
        return dx * dx + dy * dy + dz * dz;
    }
}

/// <summary>
/// The cut loop's gain envelope on each peer: two voices so a material change cross-fades instead of
/// cutting. The active voice attacks from silence, cross-fades against the other voice, and both release
/// after the contact ends.
/// </summary>
internal struct BundySawCutLoopEnvelope
{
    internal const float AttackSeconds = 0.05f;
    internal const float CrossfadeSeconds = 0.12f;
    internal const float ReleaseSeconds = 0.25f;
    private const float MaxStepSeconds = 0.1f;
    // Snaps float residue so a finished ramp lands exactly on 0 or 1.
    private const float GainEpsilon = 0.0001f;

    private BundySawContactMaterial _material0, _material1;
    private float _gain0, _gain1;
    private int _active;
    private BundySawContactMaterial _target;
    private bool _crossfading;

    internal BundySawContactMaterial VoiceMaterial(int voice) => voice == 0 ? _material0 : _material1;

    internal float VoiceGain(int voice) => voice == 0 ? _gain0 : _gain1;

    /// <summary>The material the cut loop follows for one contact message: a stalled saw cuts nothing, so it is None.</summary>
    internal static BundySawContactMaterial LoopMaterial(BundySawContactMaterial material, BundySawContactFlags flags) =>
        (flags & BundySawContactFlags.Stalled) != 0 ? BundySawContactMaterial.None : material;

    /// <summary>
    /// The voice the caller must (re)start with <paramref name="material"/>'s clip, or -1 when no voice starts.
    /// </summary>
    internal int Apply(BundySawContactMaterial material)
    {
        _target = material;
        if (material == BundySawContactMaterial.None || VoiceMaterial(_active) == material)
            return -1;

        int other = 1 - _active;
        if (VoiceMaterial(other) == material)
        {
            // The other voice still carries this material while it fades out: it takes over again.
            _active = other;
            _crossfading = true;
            return -1;
        }

        if (VoiceMaterial(_active) == BundySawContactMaterial.None)
        {
            _crossfading = false;
        }
        else
        {
            _active = other;
            _crossfading = true;
        }

        SetVoice(_active, material, 0f);
        return _active;
    }

    internal void Step(float dt)
    {
        dt = Math.Min(dt, MaxStepSeconds);
        if (dt <= 0f)
            return;

        float release = dt / (_target == BundySawContactMaterial.None ? ReleaseSeconds : CrossfadeSeconds);
        float attack = dt / (_crossfading ? CrossfadeSeconds : AttackSeconds);
        for (int voice = 0; voice < 2; voice++)
        {
            bool rising = voice == _active && _target != BundySawContactMaterial.None;
            float gain = rising ? VoiceGain(voice) + attack : VoiceGain(voice) - release;
            if (gain >= 1f - GainEpsilon)
                gain = 1f;
            BundySawContactMaterial material = VoiceMaterial(voice);
            if (gain <= GainEpsilon)
            {
                gain = 0f;
                if (!rising)
                    material = BundySawContactMaterial.None;
            }

            SetVoice(voice, material, gain);
        }
    }

    private void SetVoice(int voice, BundySawContactMaterial material, float gain)
    {
        if (voice == 0)
        {
            _material0 = material;
            _gain0 = gain;
        }
        else
        {
            _material1 = material;
            _gain1 = gain;
        }
    }
}

/// <summary>Chop marks: a ring of <see cref="Cap"/> reused oldest first, each fading out at the end of its life.</summary>
internal static class BundySawChopMarkRules
{
    internal const int Cap = 24;
    internal const float LifetimeSeconds = 15f;
    internal const float FadeSeconds = 2f;

    internal static int Slot(int placedCount) => placedCount % Cap;

    internal static float Alpha(float ageSeconds)
    {
        if (ageSeconds <= LifetimeSeconds - FadeSeconds)
            return 1f;
        if (ageSeconds >= LifetimeSeconds)
            return 0f;
        return (LifetimeSeconds - ageSeconds) / FadeSeconds;
    }
}

/// <summary>Places one chop mark at a point; false when none went down there.</summary>
internal interface IBundySawChopMarkPlacer
{
    bool TryPlace(float x, float y, float z);
}

/// <summary>
/// Where one Stranger's chop marks go on one peer. A contact message tries a mark when none has been placed
/// since the last <see cref="Reset"/> (a new contact or an end), or when its point is at least
/// <see cref="MarkSpacingMetres"/> from the last placed mark. Further away, it first tries
/// <see cref="MarkSpacingMetres"/> steps along the line from the last placed mark, at most
/// <see cref="MaxStepsPerMessage"/>, so a sweep faster than the send rate still leaves a mark every half metre.
/// Only a placed mark moves the last placed point, so the next message tries again where a try failed.
/// Flesh and a message flagged <see cref="BundySawContactFlags.NoMark"/> never try.
/// </summary>
internal struct BundySawChopMarkSpacing
{
    internal const float MarkSpacingMetres = 0.5f;
    internal const int MaxStepsPerMessage = 4;

    private bool _hasMark;
    private float _markX, _markY, _markZ;

    internal void Reset() => this = default;

    /// <summary>Tries the marks the contact message at (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>) calls for.</summary>
    internal void Place<TPlacer>(BundySawContactMaterial material, BundySawContactFlags flags, float x, float y, float z, ref TPlacer placer)
        where TPlacer : struct, IBundySawChopMarkPlacer
    {
        if (material == BundySawContactMaterial.None ||
            material == BundySawContactMaterial.Flesh ||
            (flags & BundySawContactFlags.NoMark) != 0)
            return;

        if (_hasMark)
        {
            float distance = (float)Math.Sqrt(BundySawContactSender.DistanceSquared(_markX, _markY, _markZ, x, y, z));
            if (distance < MarkSpacingMetres)
                return;

            // The steps fall short of the point itself and start from the mark this message began with.
            float fromX = _markX, fromY = _markY, fromZ = _markZ;
            float stepX = (x - fromX) * MarkSpacingMetres / distance;
            float stepY = (y - fromY) * MarkSpacingMetres / distance;
            float stepZ = (z - fromZ) * MarkSpacingMetres / distance;
            int steps = Math.Min((int)Math.Ceiling(distance / MarkSpacingMetres) - 1, MaxStepsPerMessage);
            for (int step = 1; step <= steps; step++)
                TryAt(fromX + stepX * step, fromY + stepY * step, fromZ + stepZ * step, ref placer);

            if (BundySawContactSender.DistanceSquared(_markX, _markY, _markZ, x, y, z) < MarkSpacingMetres * MarkSpacingMetres)
                return;
        }

        TryAt(x, y, z, ref placer);
    }

    private void TryAt<TPlacer>(float x, float y, float z, ref TPlacer placer)
        where TPlacer : struct, IBundySawChopMarkPlacer
    {
        if (!placer.TryPlace(x, y, z))
            return;

        _hasMark = true;
        _markX = x;
        _markY = y;
        _markZ = z;
    }
}
