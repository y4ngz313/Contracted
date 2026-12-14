using System;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// The server's record of a Stranger's portal sequence, replicated so every peer, a late joiner included, derives
/// the rings, the hidden body and his outside state from one value and the server clock.
/// </summary>
internal struct BundyPortalSnapshot : INetworkSerializable, IEquatable<BundyPortalSnapshot>
{
    /// <summary>Counts sequences on this Stranger, from 1; never reused.</summary>
    internal uint Generation;

    /// <summary>The <see cref="BundyPortalStage"/>.</summary>
    internal byte Stage;

    /// <summary>The <see cref="BundyPortalFlags"/>.</summary>
    internal byte Flags;

    /// <summary>
    /// Server time the stage began. Transit begins exactly <see cref="BundyPortalPolicy.ExitThroughSeconds"/> after
    /// its Exit, and the None that ends a completed Entrance exactly <see cref="BundyPortalPolicy.EntranceThroughSeconds"/>
    /// after it, so a client recovers each ring's ignition from the current stage start.
    /// </summary>
    internal double StageStart;

    /// <summary>The floor point where he vanishes into the exit ring; a wall ring's disc stands 0.8 m further along the yaw.</summary>
    internal Vector3 ExitPosition;

    /// <summary>The direction he walks into the exit ring, in degrees.</summary>
    internal float ExitYaw;

    /// <summary>The exit ring's width in metres.</summary>
    internal float ExitWidth;

    /// <summary>The floor point where he is revealed; a wall ring's disc stands 0.8 m behind it.</summary>
    internal Vector3 EntrancePosition;

    /// <summary>The direction he walks out of the entrance ring, in degrees.</summary>
    internal float EntranceYaw;

    /// <summary>The entrance ring's width in metres.</summary>
    internal float EntranceWidth;

    public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
    {
        serializer.SerializeValue(ref Generation);
        serializer.SerializeValue(ref Stage);
        serializer.SerializeValue(ref Flags);
        serializer.SerializeValue(ref StageStart);
        serializer.SerializeValue(ref ExitPosition);
        serializer.SerializeValue(ref ExitYaw);
        serializer.SerializeValue(ref ExitWidth);
        serializer.SerializeValue(ref EntrancePosition);
        serializer.SerializeValue(ref EntranceYaw);
        serializer.SerializeValue(ref EntranceWidth);
    }

    public bool Equals(BundyPortalSnapshot other)
    {
        return Generation == other.Generation
            && Stage == other.Stage
            && Flags == other.Flags
            && StageStart.Equals(other.StageStart)
            && ExitPosition.Equals(other.ExitPosition)
            && ExitYaw.Equals(other.ExitYaw)
            && ExitWidth.Equals(other.ExitWidth)
            && EntrancePosition.Equals(other.EntrancePosition)
            && EntranceYaw.Equals(other.EntranceYaw)
            && EntranceWidth.Equals(other.EntranceWidth);
    }

    public override bool Equals(object obj)
    {
        return obj is BundyPortalSnapshot other && Equals(other);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = (int)Generation;
            hash = (hash * 397) ^ Stage;
            hash = (hash * 397) ^ Flags;
            hash = (hash * 397) ^ StageStart.GetHashCode();
            return hash;
        }
    }
}
