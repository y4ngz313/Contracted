using System;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// #1702 S11 D3: the server's record of Bundy's current paired chainsaw finisher, replicated so a
/// client that joins mid-action, or misses a begin/release RPC, reconciles to the same
/// presentation. Every milestone derives from <see cref="Start"/> (server clock) and the variant
/// through <see cref="BundyFinisherTimeline"/>.
/// </summary>
internal struct BundyFinisherSnapshot : INetworkSerializable, IEquatable<BundyFinisherSnapshot>
{
    internal const byte PhaseNone = 0;
    internal const byte PhaseActive = 1;
    internal const byte PhaseKilled = 2; // the server issued the kill
    internal const byte PhaseReleased = 3;

    // The only Mode value written. The byte stays serialized so the wire layout is unchanged.
    internal const byte ModeInteractions = 0;

    internal uint Generation;
    internal byte Phase;
    internal int VictimIndex;
    internal byte BodyIndex;
    internal byte Mode;
    internal double Start;
    internal Vector3 PairedOrigin;
    internal Quaternion VictimLockRotation;
    internal Vector3 AttackerRootPosition;
    internal Quaternion PairedRotation;

    internal static BundyFinisherSnapshot Active(
        uint generation,
        int victimIndex,
        int bodyIndex,
        double start,
        Vector3 pairedOrigin,
        Quaternion victimLockRotation,
        Vector3 attackerRootPosition,
        Quaternion pairedRotation)
    {
        return new BundyFinisherSnapshot
        {
            Generation = generation,
            Phase = PhaseActive,
            VictimIndex = victimIndex,
            BodyIndex = (byte)Mathf.Clamp(bodyIndex, 0, 2),
            Mode = ModeInteractions,
            Start = start,
            PairedOrigin = pairedOrigin,
            VictimLockRotation = victimLockRotation,
            AttackerRootPosition = attackerRootPosition,
            PairedRotation = pairedRotation,
        };
    }

    public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
    {
        serializer.SerializeValue(ref Generation);
        serializer.SerializeValue(ref Phase);
        serializer.SerializeValue(ref VictimIndex);
        serializer.SerializeValue(ref BodyIndex);
        serializer.SerializeValue(ref Mode);
        serializer.SerializeValue(ref Start);
        serializer.SerializeValue(ref PairedOrigin);
        serializer.SerializeValue(ref VictimLockRotation);
        serializer.SerializeValue(ref AttackerRootPosition);
        serializer.SerializeValue(ref PairedRotation);
    }

    public bool Equals(BundyFinisherSnapshot other)
    {
        return Generation == other.Generation
            && Phase == other.Phase
            && VictimIndex == other.VictimIndex
            && BodyIndex == other.BodyIndex
            && Mode == other.Mode
            && Start.Equals(other.Start)
            && PairedOrigin.Equals(other.PairedOrigin)
            && VictimLockRotation.Equals(other.VictimLockRotation)
            && AttackerRootPosition.Equals(other.AttackerRootPosition)
            && PairedRotation.Equals(other.PairedRotation);
    }

    public override bool Equals(object obj)
    {
        return obj is BundyFinisherSnapshot other && Equals(other);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = (int)Generation;
            hash = (hash * 397) ^ Phase;
            hash = (hash * 397) ^ VictimIndex;
            hash = (hash * 397) ^ BodyIndex;
            hash = (hash * 397) ^ Mode;
            hash = (hash * 397) ^ Start.GetHashCode();
            return hash;
        }
    }
}
