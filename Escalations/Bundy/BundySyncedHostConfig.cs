using System;
using Unity.Netcode;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>
/// A14-F3 / A11-F5: host-authoritative stagger and gait settings replicated to every client on
/// spawn and config reload so client-side stagger bar simulation and locomotion cadence match the
/// host's "Host only." config entries.
/// </summary>
internal struct BundySyncedHostConfig : INetworkSerializable, IEquatable<BundySyncedHostConfig>
{
    internal bool HasSynced;
    internal float StaggerBarMax;
    internal float StaggerBarDamagePerForce;
    internal float StaggerBarStunThresholdPercent;
    internal float KnockdownImmunitySeconds;
    internal float WalkSpeed;
    internal float RunSpeed;
    internal float SprintSpeed;
    internal bool AllowBossPossession;

    public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
    {
        serializer.SerializeValue(ref HasSynced);
        serializer.SerializeValue(ref StaggerBarMax);
        serializer.SerializeValue(ref StaggerBarDamagePerForce);
        serializer.SerializeValue(ref StaggerBarStunThresholdPercent);
        serializer.SerializeValue(ref KnockdownImmunitySeconds);
        serializer.SerializeValue(ref WalkSpeed);
        serializer.SerializeValue(ref RunSpeed);
        serializer.SerializeValue(ref SprintSpeed);
        serializer.SerializeValue(ref AllowBossPossession);
    }

    public bool Equals(BundySyncedHostConfig other)
    {
        return HasSynced == other.HasSynced
            && StaggerBarMax.Equals(other.StaggerBarMax)
            && StaggerBarDamagePerForce.Equals(other.StaggerBarDamagePerForce)
            && StaggerBarStunThresholdPercent.Equals(other.StaggerBarStunThresholdPercent)
            && KnockdownImmunitySeconds.Equals(other.KnockdownImmunitySeconds)
            && WalkSpeed.Equals(other.WalkSpeed)
            && RunSpeed.Equals(other.RunSpeed)
            && SprintSpeed.Equals(other.SprintSpeed)
            && AllowBossPossession == other.AllowBossPossession;
    }

    public override bool Equals(object obj)
    {
        return obj is BundySyncedHostConfig other && Equals(other);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = HasSynced ? 1 : 0;
            hash = (hash * 397) ^ StaggerBarMax.GetHashCode();
            hash = (hash * 397) ^ StaggerBarDamagePerForce.GetHashCode();
            hash = (hash * 397) ^ StaggerBarStunThresholdPercent.GetHashCode();
            hash = (hash * 397) ^ KnockdownImmunitySeconds.GetHashCode();
            hash = (hash * 397) ^ WalkSpeed.GetHashCode();
            hash = (hash * 397) ^ RunSpeed.GetHashCode();
            hash = (hash * 397) ^ SprintSpeed.GetHashCode();
            hash = (hash * 397) ^ (AllowBossPossession ? 1 : 0);
            return hash;
        }
    }
}
