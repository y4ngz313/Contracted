using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;
using Object = UnityEngine.Object;

namespace Y4NGZCompany.Escalations.Bundy.AI;

/// <summary>A breakaway message's stage: the leaf kicked off, or its copy come to rest on the host.</summary>
internal enum BundyDoorBreakawayStage : byte
{
    Released,
    Rested,
}

/// <summary>
/// One breakaway message: the DoorLock by its NetworkObjectId and NetworkBehaviourId and the stage; for Released the
/// kick's contact point and the copy's launch velocities, for Rested the copy root's rest pose on the host.
/// </summary>
internal struct BundyDoorBreakawayMessage
{
    internal BundyDoorBreakawayStage Stage;
    internal ulong DoorObjectId;
    internal ushort DoorBehaviourId;
    internal Vector3 Contact;
    internal Vector3 Velocity;
    internal Vector3 AngularVelocity;
    internal Vector3 RestPosition;
    internal Quaternion RestRotation;
}

/// <summary>
/// The door the hinge saw kicked off: every peer switches the leaf's parts off for the rest of the round and
/// launches a local loose copy of the leaf, which comes to rest at the host's pose. Only the host releases
/// (<see cref="ReleaseOnHost"/>) and sends (<see cref="Send"/>); clients only apply, and a late joiner gets every
/// released door replayed. One named message on the live CustomMessagingManager carries both stages, so a rest pose
/// still arrives after the Stranger died or despawned. Apply is idempotent with one copy per door; the copies and
/// the registry clear at the round boundaries (<see cref="BundyDoorBreakawayRoundPatches"/>), never with him.
/// </summary>
internal static class BundyDoorBreakaway
{
    private const string MessageName = "Y4NGZCompany.BundyDoorBreakaway.v1";
    private const int WriterCapacity = 64;
    private const float CopyMassKilograms = 40f;
    // Layer 12 PhysicsObject, whose matrix row (0, 1, 2, 4, 5, 7, 8, 9, 11, 12, 20, 31) never meets players or
    // enemies; the collider adds the floors, terrain, railings and decal surfaces (24, 25, 28, 29) and drops Player,
    // Props, InteractableObject, Enemies, PlayerRagdoll, EnemiesNotRendered and Vehicle (3, 6, 9, 19, 20, 23, 30).
    private const int CopyLayer = 12;
    private const int CopyIncludeLayers = (1 << 24) | (1 << 25) | (1 << 28) | (1 << 29);
    private const int CopyExcludeLayers = (1 << 3) | (1 << 6) | (1 << 9) | (1 << 19) | (1 << 20) | (1 << 23) | (1 << 30);
    private const int CopyLayerOverridePriority = 1;

    private static readonly FieldInfo HauntedDoorField =
        typeof(DoorLock).GetField("hauntedDoor", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly List<Entry> Entries = new List<Entry>();
    private static readonly HashSet<ulong> UnresolvedDoors = new HashSet<ulong>();
    private static readonly EscalationLateJoinResync LateJoin = new EscalationLateJoinResync("[Bundy]", ResendRegistry);
    private static CustomMessagingManager _registeredMessaging;
    private static Transform _container;

    // One released door on this peer: its copy, the leaf box the copy spawned from (world centre, half extents,
    // orientation) and when it spawned, whether a client's release of it failed here, whether the no-leaf fallback
    // already ran on it here, and on the host the stages a late joiner is replayed.
    private sealed class Entry
    {
        internal DoorLock Door;
        internal string DoorName;
        internal BundyDoorLeafCopy Copy;
        internal bool Failed;
        internal bool FellBack;
        internal Vector3 SpawnBoxCentre;
        internal Vector3 SpawnBoxHalfExtents;
        internal Quaternion SpawnBoxOrientation;
        internal float SpawnedAt;
        internal bool HasReleased;
        internal BundyDoorBreakawayMessage Released;
        internal bool HasRested;
        internal BundyDoorBreakawayMessage Rested;
    }

    /// <summary>
    /// Every frame: keeps the handler on the live messaging manager, forgetting every released door when a new manager
    /// (a new session) appears, and runs the host's late-join resend.
    /// </summary>
    internal static void Tick()
    {
        NetworkManager network = NetworkManager.Singleton;
        CustomMessagingManager messaging = network != null && network.IsListening ? network.CustomMessagingManager : null;
        if (messaging != null && !ReferenceEquals(messaging, _registeredMessaging))
        {
            ClearAll("NewMessagingManager");
            _registeredMessaging = messaging;
            messaging.RegisterNamedMessageHandler(MessageName, OnMessage);
        }

        LateJoin.Sync(network);
    }

    /// <summary>
    /// Host, at the hinge saw's kick, after the door is unlocked: applies the release here first, where the copy
    /// settles for every peer, then records the door for late joiners and sends the release to every client. Returns
    /// the copy it launched; null for a door already released, or one whose leaf did not come off here, which is then
    /// neither recorded nor sent.
    /// </summary>
    internal static BundyDoorLeafCopy ReleaseOnHost(DoorLock door, Vector3 contact, Vector3 velocity, Vector3 angularVelocity)
    {
        Entry entry = FindOrAdd(door);
        if (entry.HasReleased)
            return null;

        BundyDoorBreakawayMessage released = new BundyDoorBreakawayMessage
        {
            Stage = BundyDoorBreakawayStage.Released,
            DoorObjectId = door.NetworkObjectId,
            DoorBehaviourId = door.NetworkBehaviourId,
            Contact = contact,
            Velocity = velocity,
            AngularVelocity = angularVelocity,
        };
        try
        {
            Apply(entry, released, host: true);
        }
        catch (Exception e)
        {
            BundyPlugin.Log?.LogWarning($"[Bundy] Door breakaway on '{entry.DoorName}' (host) failed: {e.Message}");
            if (entry.Copy != null)
                Object.Destroy(entry.Copy.gameObject);
            entry.Copy = null;
        }
        if (entry.Copy == null)
        {
            Entries.Remove(entry);
            return null;
        }

        entry.Released = released;
        entry.HasReleased = true;
        Send(entry.Released);
        return entry.Copy;
    }

    /// <summary>A client's release: the leaf's parts off and a copy launched; a door already released or failed here is kept.</summary>
    internal static void ApplyReleased(DoorLock door, in BundyDoorBreakawayMessage message)
    {
        Entry entry = FindOrAdd(door);
        if (entry.Copy == null && !entry.Failed)
            ApplyOnClient(entry, message);
    }

    /// <summary>
    /// A client's rest pose from the host: the copy blends there over its blend time and freezes. A door with no copy
    /// yet (a late joiner) is released here with its copy placed at the rest pose, frozen; a door whose release failed
    /// here is kept.
    /// </summary>
    internal static void ApplyRested(DoorLock door, in BundyDoorBreakawayMessage message)
    {
        Entry entry = FindOrAdd(door);
        if (entry.HasRested || entry.Failed)
            return;

        bool launched = entry.Copy != null;
        if (!launched)
            ApplyOnClient(entry, message);
        if (entry.Copy == null)
            return;

        entry.Rested = message;
        entry.HasRested = true;
        float metres = Vector3.Distance(entry.Copy.transform.position, message.RestPosition);
        entry.Copy.MoveToRest(message.RestPosition, message.RestRotation, launched);
        BundyPlugin.Log?.LogInfo($"[Bundy] Door leaf copy of '{entry.DoorName}' moved to the host's rest pose ({metres:F2} m)");
    }

    /// <summary>
    /// The one host send: a breakaway stage to every client of a live session this peer is the host of, or to
    /// <paramref name="targetClientId"/> alone (the late-join replay; a client that already has the stage ignores it).
    /// </summary>
    internal static void Send(in BundyDoorBreakawayMessage message, ulong? targetClientId = null)
    {
        NetworkManager network = NetworkManager.Singleton;
        if (!NetRole.IsServerOrHost() || network == null || !network.IsListening || network.CustomMessagingManager == null)
            return;

        FastBufferWriter writer = new FastBufferWriter(WriterCapacity, Allocator.Temp);
        try
        {
            writer.WriteValueSafe((byte)message.Stage);
            writer.WriteValueSafe(message.DoorObjectId);
            writer.WriteValueSafe(message.DoorBehaviourId);
            if (message.Stage == BundyDoorBreakawayStage.Released)
            {
                writer.WriteValueSafe(message.Contact);
                writer.WriteValueSafe(message.Velocity);
                writer.WriteValueSafe(message.AngularVelocity);
            }
            else
            {
                writer.WriteValueSafe(message.RestPosition);
                writer.WriteValueSafe(message.RestRotation);
            }

            if (targetClientId.HasValue)
                network.CustomMessagingManager.SendNamedMessage(MessageName, targetClientId.Value, writer);
            else
                network.CustomMessagingManager.SendNamedMessageToAll(MessageName, writer);
        }
        catch (Exception e)
        {
            BundyPlugin.Log?.LogWarning($"[Bundy] Door breakaway {message.Stage} send failed: {e.Message}");
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>Destroys every copy and forgets every released door: a round boundary or a disconnect.</summary>
    internal static void ClearAll(string hook)
    {
        int cleared = 0;
        for (int i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].Copy == null)
                continue;
            cleared++;
            Object.Destroy(Entries[i].Copy.gameObject);
        }

        Entries.Clear();
        UnresolvedDoors.Clear();
        if (_container != null)
            Object.Destroy(_container.gameObject);
        _container = null;
        if (cleared > 0)
            BundyPlugin.Log?.LogInfo($"[Bundy] Door leaf copies cleared: {cleared} ({hook})");
    }

    /// <summary>
    /// Whether this peer has switched the door's leaf off and holds its copy. The native DoorSaw checks read it
    /// through reflection.
    /// </summary>
    internal static bool IsReleased(DoorLock door)
    {
        return Find(door)?.Copy != null;
    }

    /// <summary>The door's loose copy on this peer. The native DoorSaw checks read it through reflection.</summary>
    internal static bool TryGetCopy(DoorLock door, out GameObject copy)
    {
        BundyDoorLeafCopy found = Find(door)?.Copy;
        copy = found != null ? found.gameObject : null;
        return copy != null;
    }

    /// <summary>
    /// The copy on this peer, spawned within <see cref="BundyDoorLeafCopy.RestCapSeconds"/> of now, whose spawn box
    /// (the leaf box it was built from) lies nearest <paramref name="point"/> across the floor, measured to the box's
    /// closest point, within <paramref name="radius"/>.
    /// </summary>
    internal static bool TryGetCopyNear(Vector3 point, float radius, out BundyDoorLeafCopy copy)
    {
        copy = null;
        float best = radius * radius;
        for (int i = 0; i < Entries.Count; i++)
        {
            Entry entry = Entries[i];
            if (entry.Copy == null || Time.time - entry.SpawnedAt > BundyDoorLeafCopy.RestCapSeconds)
                continue;
            Vector3 extents = entry.SpawnBoxHalfExtents;
            Vector3 local = Quaternion.Inverse(entry.SpawnBoxOrientation) * (point - entry.SpawnBoxCentre);
            Vector3 closest = entry.SpawnBoxCentre + entry.SpawnBoxOrientation * Vector3.Min(Vector3.Max(local, -extents), extents);
            Vector3 offset = Vector3.ProjectOnPlane(closest - point, Vector3.up);
            if (offset.sqrMagnitude > best)
                continue;
            best = offset.sqrMagnitude;
            copy = entry.Copy;
        }

        return copy != null;
    }

    /// <summary>Host: the copy came to rest and froze; its pose goes to every client once and to late joiners.</summary>
    internal static void SettleOnHost(BundyDoorLeafCopy copy, float seconds)
    {
        Entry entry = null;
        for (int i = 0; i < Entries.Count && entry == null; i++)
        {
            if (Entries[i].Copy == copy)
                entry = Entries[i];
        }
        if (entry == null || entry.HasRested)
            return;

        Transform root = copy.transform;
        entry.Rested = new BundyDoorBreakawayMessage
        {
            Stage = BundyDoorBreakawayStage.Rested,
            DoorObjectId = entry.Released.DoorObjectId,
            DoorBehaviourId = entry.Released.DoorBehaviourId,
            RestPosition = root.position,
            RestRotation = root.rotation,
        };
        entry.HasRested = true;
        Send(entry.Rested);
        BundyPlugin.Log?.LogInfo($"[Bundy] Door leaf copy of '{entry.DoorName}' at rest after {seconds:F2}s at {root.position.ToString("F2")}");
    }

    // A client's apply. On an exception the door's copy, whole or part built, is destroyed and the door takes the
    // no-leaf fallback, its trigger animator enabled again in case the leaf's switch-off had stopped it; a door the
    // fallback already ran on keeps it. The door is never applied again on this peer.
    private static void ApplyOnClient(Entry entry, in BundyDoorBreakawayMessage message)
    {
        try
        {
            Apply(entry, message, host: false);
        }
        catch (Exception e)
        {
            if (entry.Copy != null)
                Object.Destroy(entry.Copy.gameObject);
            entry.Copy = null;
            entry.Failed = true;
            BundyPlugin.Log?.LogWarning(
                $"[Bundy] Door breakaway on '{entry.DoorName}' (client) failed: {e.Message}; the door takes the no-leaf fallback on this peer");
            if (entry.FellBack)
                return;
            AnimatedObjectTrigger animated = BundyDoorLeaf.FindAnimatedTrigger(entry.Door);
            if (animated != null && animated.triggerAnimator != null)
                animated.triggerAnimator.enabled = true;
            ApplyFallback(entry);
        }
    }

    // Switches the leaf's parts off and spawns its copy, launched with the message's velocities, or for a Rested
    // message held where the leaf stands until it is moved to the rest pose. A client that finds no leaf takes the
    // no-leaf fallback.
    private static void Apply(Entry entry, in BundyDoorBreakawayMessage message, bool host)
    {
        string role = host ? "host" : "client";
        BundyDoorLeaf.Measure(entry.Door, out BundyDoorLeafParts parts);
        if (parts.Leaf == null)
        {
            bool opened = !host && ApplyFallback(entry);
            BundyPlugin.Log?.LogInfo($"[Bundy] Door breakaway on '{entry.DoorName}' ({role}): no hinged leaf found, nothing switched off"
                + (opened ? "; the door opened on this peer" : string.Empty));
            return;
        }

        SpawnCopy(entry, parts, host);
        SwitchOff(entry.Door, parts);
        if (message.Stage == BundyDoorBreakawayStage.Rested)
        {
            BundyPlugin.Log?.LogInfo($"[Bundy] Door breakaway on '{entry.DoorName}' ({role}): leaf parts off, loose copy placed at the host's rest pose");
            return;
        }

        entry.Copy.Body.velocity = message.Velocity;
        entry.Copy.Body.angularVelocity = message.AngularVelocity;
        BundyPlugin.Log?.LogInfo(
            $"[Bundy] Door breakaway on '{entry.DoorName}' ({role}): leaf parts off, loose copy launched from {message.Contact.ToString("F2")}");
    }

    // For the rest of the round: the leaf's animator (its clips would write the colliders back), every renderer and
    // collider under the leaf, the door's local lock and haunt, its interaction and its obstacles; and the door's
    // vanilla open bool reads open (a plain field write, which fires nothing), so a vanilla toggle that checks it
    // leaves the doorway alone. Every GameObject stays active and the DoorLock enabled.
    private static void SwitchOff(DoorLock door, in BundyDoorLeafParts parts)
    {
        Transform leaf = parts.Leaf;
        if (parts.Animator != null)
            parts.Animator.enabled = false;
        foreach (Renderer renderer in leaf.GetComponentsInChildren<Renderer>(true))
            renderer.enabled = false;
        foreach (Collider collider in leaf.GetComponentsInChildren<Collider>(true))
            collider.enabled = false;
        ClearLockAndHaunt(door);
        SwitchOffTriggers(door);
        foreach (InteractTrigger trigger in leaf.GetComponentsInChildren<InteractTrigger>(true))
            trigger.interactable = false;
        SwitchOff(BundyDoorLeaf.CachedObstacle(door));
        foreach (NavMeshObstacle obstacle in leaf.GetComponentsInChildren<NavMeshObstacle>(true))
            SwitchOff(obstacle);
        AnimatedObjectTrigger animated = BundyDoorLeaf.FindAnimatedTrigger(door);
        if (animated != null)
            animated.boolValue = true;
    }

    // A client's door with no leaf here, or whose release failed here; its haunt goes off first. A door with an
    // animated trigger and its animator opens on this peer alone, once, with no sound, no RPC and no onTriggerBool: a
    // bool shut sets the trigger's bool and its animator's bool (SetBoolOnClientOnly without its PlayAudio), a bool
    // already open is left as it is, and any other trigger fires its animator's trigger (the local half of
    // TriggerAnimationNonPlayer). Its lock then clears without a click and its triggers go off, since a press on any
    // trigger runs onTriggerBool on the host and shuts its open doorway. Only a door without an animated trigger or its
    // animator keeps its triggers, so this peer can still open it: one still locked here (a late joiner, whose LockDoor
    // switched the triggers off) takes vanilla's UnlockDoor, which makes them usable with vanilla's hover tip and hold
    // time and plays the one unlock click this peer never got. Returns whether the door opened.
    private static bool ApplyFallback(Entry entry)
    {
        DoorLock door = entry.Door;
        bool first = !entry.FellBack;
        entry.FellBack = true;
        HauntedDoorField?.SetValue(door, false);
        AnimatedObjectTrigger animated = BundyDoorLeaf.FindAnimatedTrigger(door);
        if (animated == null || animated.triggerAnimator == null)
        {
            if (!door.isLocked)
                return false;
            try
            {
                door.UnlockDoor();
            }
            catch (Exception e)
            {
                BundyPlugin.Log?.LogWarning($"[Bundy] Door breakaway on '{entry.DoorName}' (client): vanilla unlock failed: {e.Message}");
            }
            return false;
        }

        door.isLocked = false;
        SwitchOffTriggers(door);
        if (!first || (animated.isBool && animated.boolValue))
            return false;

        if (animated.isBool)
        {
            animated.boolValue = true;
            animated.triggerAnimator.SetBool(animated.animationString, true);
        }
        else
        {
            animated.triggerAnimator.SetTrigger(animated.animationString);
        }
        return true;
    }

    // Where the triggers go off: the vanilla ways an open doorway shuts again on this peer, the haunt and a key on a
    // lock still set here (it turns the triggers back on). A plain write, not UnlockDoor, which would click on every
    // call and turn the triggers on; a vanilla unlock arriving later still clicks but finds the door unlocked and leaves
    // the triggers off.
    private static void ClearLockAndHaunt(DoorLock door)
    {
        HauntedDoorField?.SetValue(door, false);
        door.isLocked = false;
    }

    private static void SwitchOffTriggers(DoorLock door)
    {
        if (door.doorTrigger != null)
            door.doorTrigger.interactable = false;
        if (door.doorTriggerB != null)
            door.doorTriggerB.interactable = false;
    }

    private static void SwitchOff(NavMeshObstacle obstacle)
    {
        if (obstacle == null)
            return;
        obstacle.carving = false;
        obstacle.enabled = false;
    }

    // The leaf's loose copy at the leaf's pose, in the copies' container: its leaf geometry's meshes (shared mesh and
    // materials, same relative transforms, their own layers; no radar map icon), one box collider the size of its
    // renderer box, and a rigidbody. Its collider ignores every active, enabled collider of the door it starts inside.
    // The entry keeps the leaf box and the spawn time and holds the copy from its root on, so a failure part way leaves
    // the whole root to the caller's cleanup.
    private static void SpawnCopy(Entry entry, in BundyDoorLeafParts parts, bool host)
    {
        BundyDoorLeaf.LeafBox(parts, 0f, out Vector3 boxCentre, out Vector3 halfExtents, out Quaternion orientation);
        entry.SpawnBoxCentre = boxCentre;
        entry.SpawnBoxHalfExtents = halfExtents;
        entry.SpawnBoxOrientation = orientation;
        entry.SpawnedAt = Time.time;
        Transform leaf = parts.Leaf;
        GameObject root = new GameObject("StrangerDoorLeaf " + entry.DoorName) { layer = CopyLayer };
        root.transform.SetParent(Container(), false);
        root.transform.SetPositionAndRotation(leaf.position, orientation);
        BundyDoorLeafCopy copy = root.AddComponent<BundyDoorLeafCopy>();
        entry.Copy = copy;
        Matrix4x4 toRoot = root.transform.worldToLocalMatrix;
        foreach (MeshRenderer renderer in leaf.GetComponentsInChildren<MeshRenderer>())
        {
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (!BundyDoorLeaf.IsLeafGeometry(renderer) || filter == null || filter.sharedMesh == null)
                continue;
            GameObject part = new GameObject(renderer.name) { layer = renderer.gameObject.layer };
            part.transform.SetParent(root.transform, false);
            SetLocalMatrix(part.transform, toRoot * renderer.transform.localToWorldMatrix);
            part.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
            MeshRenderer copyRenderer = part.AddComponent<MeshRenderer>();
            copyRenderer.sharedMaterials = renderer.sharedMaterials;
            copyRenderer.shadowCastingMode = renderer.shadowCastingMode;
        }

        BoxCollider box = root.AddComponent<BoxCollider>();
        box.center = root.transform.InverseTransformPoint(boxCentre);
        box.size = halfExtents * 2f;
        box.includeLayers = CopyIncludeLayers;
        box.excludeLayers = CopyExcludeLayers;
        box.layerOverridePriority = CopyLayerOverridePriority;
        Rigidbody body = root.AddComponent<Rigidbody>();
        body.mass = CopyMassKilograms;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        body.interpolation = RigidbodyInterpolation.Interpolate;
        foreach (Collider doorCollider in BundyDoorLeaf.NetworkRoot(entry.Door).GetComponentsInChildren<Collider>())
        {
            if (doorCollider.enabled)
                Physics.IgnoreCollision(box, doorCollider);
        }
        copy.Init(body, entry.DoorName, settlesHere: host);
    }

    // A local matrix onto a transform, a mirrored one keeping its reflection on x.
    private static void SetLocalMatrix(Transform target, Matrix4x4 local)
    {
        Vector3 x = local.GetColumn(0);
        Vector3 y = local.GetColumn(1);
        Vector3 z = local.GetColumn(2);
        float xScale = Vector3.Dot(Vector3.Cross(x, y), z) < 0f ? -x.magnitude : x.magnitude;
        target.localPosition = local.GetColumn(3);
        target.localRotation = Quaternion.LookRotation(z, y);
        target.localScale = new Vector3(xScale, y.magnitude, z.magnitude);
    }

    private static Transform Container()
    {
        if (_container == null)
            _container = new GameObject("StrangerDoorLeafCopies").transform;
        return _container;
    }

    private static Entry Find(DoorLock door)
    {
        for (int i = 0; i < Entries.Count; i++)
        {
            if (ReferenceEquals(Entries[i].Door, door))
                return Entries[i];
        }

        return null;
    }

    private static Entry FindOrAdd(DoorLock door)
    {
        Entry entry = Find(door);
        if (entry == null)
        {
            entry = new Entry { Door = door, DoorName = door.gameObject.name };
            Entries.Add(entry);
        }

        return entry;
    }

    // A late joiner: every door released this round, as its latest stage, to the joiner alone.
    private static void ResendRegistry(ulong joiningClientId)
    {
        for (int i = 0; i < Entries.Count; i++)
        {
            Entry entry = Entries[i];
            if (entry.HasReleased)
                Send(entry.HasRested ? entry.Rested : entry.Released, joiningClientId);
        }
    }

    // Client: a stage from the host, applied to the door it names; a door that does not resolve is logged once.
    private static void OnMessage(ulong senderClientId, FastBufferReader reader)
    {
        NetworkManager network = NetworkManager.Singleton;
        if (network == null || network.IsServer || senderClientId != NetworkManager.ServerClientId)
            return;

        BundyDoorBreakawayMessage message = default;
        string unreadable = null;
        try
        {
            reader.ReadValueSafe(out byte stage);
            message.Stage = (BundyDoorBreakawayStage)stage;
            reader.ReadValueSafe(out message.DoorObjectId);
            reader.ReadValueSafe(out message.DoorBehaviourId);
            if (message.Stage == BundyDoorBreakawayStage.Released)
            {
                reader.ReadValueSafe(out message.Contact);
                reader.ReadValueSafe(out message.Velocity);
                reader.ReadValueSafe(out message.AngularVelocity);
            }
            else if (message.Stage == BundyDoorBreakawayStage.Rested)
            {
                reader.ReadValueSafe(out message.RestPosition);
                reader.ReadValueSafe(out message.RestRotation);
            }
            else
            {
                unreadable = $"unknown stage {stage}";
            }
        }
        catch (Exception e)
        {
            unreadable = e.Message;
        }
        if (unreadable != null)
        {
            BundyPlugin.Log?.LogWarning($"[Bundy] Door breakaway message unreadable: {unreadable}");
            return;
        }

        DoorLock door = null;
        if (network.SpawnManager != null &&
            network.SpawnManager.SpawnedObjects.TryGetValue(message.DoorObjectId, out NetworkObject owner) && owner != null)
            door = owner.GetNetworkBehaviourAtOrderIndex(message.DoorBehaviourId) as DoorLock;
        if (door == null)
        {
            if (UnresolvedDoors.Add(message.DoorObjectId))
                BundyPlugin.Log?.LogInfo(
                    $"[Bundy] Door breakaway {message.Stage} for unknown door {message.DoorObjectId}/{message.DoorBehaviourId} dropped");
            return;
        }

        if (message.Stage == BundyDoorBreakawayStage.Released)
            ApplyReleased(door, message);
        else
            ApplyRested(door, message);
    }
}

/// <summary>
/// A kicked-off leaf's loose copy. On the host it settles (asleep, or slow for <see cref="RestHoldSeconds"/>, or
/// <see cref="RestCapSeconds"/> after launch), freezes and reports its rest pose once, and its first hard impact
/// plays the kicker's landing sound once; on a client it flies on its own until the host's rest pose arrives, then
/// blends there over <see cref="BlendSeconds"/> and freezes.
/// </summary>
internal sealed class BundyDoorLeafCopy : MonoBehaviour
{
    private const float RestSpeedMetresPerSecond = 0.05f;
    private const float RestSpinRadiansPerSecond = 0.1f;
    private const float RestHoldSeconds = 0.5f;
    internal const float RestCapSeconds = 8f;
    private const float BlendSeconds = 0.5f;
    // The landing: the first impact this fast along its contact normal. The kick's 1 m/s lift and 0.6 s flight bring
    // the leaf down at about 5 m/s; a settling leaf's bumps stay under 1 m/s, and at the launch its bottom edge
    // leaves the sill rather than striking it. 2 m/s is a 0.2 m drop.
    internal const float LandingImpactMetresPerSecond = 2f;

    private bool _settlesHere;
    private bool _landed;
    private float _launchedAt;
    private float _slowSince = -1f;
    private float _blendStartedAt = -1f;
    private Vector3 _blendFromPosition;
    private Vector3 _blendToPosition;
    private Quaternion _blendFromRotation;
    private Quaternion _blendToRotation;

    internal Rigidbody Body { get; private set; }
    internal string DoorName { get; private set; }
    /// <summary>Host: the Stranger who kicked the leaf off, whose landing sound its first hard impact plays.</summary>
    internal BundyAIBase Kicker { get; set; }

    internal void Init(Rigidbody body, string doorName, bool settlesHere)
    {
        Body = body;
        DoorName = doorName;
        _settlesHere = settlesHere;
        _launchedAt = Time.time;
    }

    /// <summary>Client: to the host's rest pose, blended from where its own flight left it or placed at once, then frozen.</summary>
    internal void MoveToRest(Vector3 position, Quaternion rotation, bool blend)
    {
        Freeze();
        if (!blend)
        {
            transform.SetPositionAndRotation(position, rotation);
            return;
        }

        _blendFromPosition = transform.position;
        _blendFromRotation = transform.rotation;
        _blendToPosition = position;
        _blendToRotation = rotation;
        _blendStartedAt = Time.time;
    }

    private void FixedUpdate()
    {
        if (!_settlesHere || Body.isKinematic)
            return;

        float now = Time.time;
        bool slow = Body.velocity.sqrMagnitude < RestSpeedMetresPerSecond * RestSpeedMetresPerSecond
            && Body.angularVelocity.sqrMagnitude < RestSpinRadiansPerSecond * RestSpinRadiansPerSecond;
        _slowSince = !slow ? -1f : _slowSince < 0f ? now : _slowSince;
        if (!Body.IsSleeping() && (_slowSince < 0f || now - _slowSince < RestHoldSeconds) && now - _launchedAt < RestCapSeconds)
            return;

        Freeze();
        BundyDoorBreakaway.SettleOnHost(this, now - _launchedAt);
    }

    /// <summary>Host: the first impact at <see cref="LandingImpactMetresPerSecond"/> or more plays the landing once.</summary>
    private void OnCollisionEnter(Collision collision)
    {
        if (!_settlesHere || _landed || Body.isKinematic)
            return;
        Vector3 normal = collision.contactCount > 0 ? collision.GetContact(0).normal : Vector3.up;
        if (Mathf.Abs(Vector3.Dot(collision.relativeVelocity, normal)) < LandingImpactMetresPerSecond)
            return;

        _landed = true;
        if (Kicker != null)
            Kicker.PlayDoorLandSound(DoorName, Time.time - _launchedAt);
    }

    private void Update()
    {
        if (_blendStartedAt < 0f)
            return;

        float t = Mathf.Clamp01((Time.time - _blendStartedAt) / BlendSeconds);
        transform.SetPositionAndRotation(
            Vector3.Lerp(_blendFromPosition, _blendToPosition, t),
            Quaternion.Slerp(_blendFromRotation, _blendToRotation, t));
        if (t >= 1f)
            _blendStartedAt = -1f;
    }

    private void Freeze()
    {
        Body.isKinematic = true;
        Body.interpolation = RigidbodyInterpolation.None;
    }
}

/// <summary>The round boundaries that clear the door leaf copies, the same four every per-round subsystem patches.</summary>
[HarmonyPatch]
internal static class BundyDoorBreakawayRoundPatches
{
    [HarmonyPatch(typeof(StartOfRound), "SetShipReadyToLand")]
    [HarmonyPostfix]
    private static void OnSetShipReadyToLand() => BundyDoorBreakaway.ClearAll("SetShipReadyToLand");

    [HarmonyPatch(typeof(StartOfRound), "ShipLeave")]
    [HarmonyPostfix]
    private static void OnShipLeave() => BundyDoorBreakaway.ClearAll("ShipLeave");

    [HarmonyPatch(typeof(StartOfRound), "EndOfGameClientRpc")]
    [HarmonyPostfix]
    private static void OnEndOfGame() => BundyDoorBreakaway.ClearAll("EndOfGameClientRpc");

    [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
    [HarmonyPostfix]
    private static void OnDisconnect() => BundyDoorBreakaway.ClearAll("Disconnect");
}
