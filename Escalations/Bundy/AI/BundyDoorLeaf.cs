using System.Collections.Generic;
using System.Reflection;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace Y4NGZCompany.Escalations.Bundy.AI;

/// <summary>
/// A door's leaf as the shape test found it: the leaf root the door's clips move (null unless exactly one root
/// moves and it has an enabled renderer under it), the door's animator, the union of the leaf's renderer bounds in
/// the leaf root's local space with its hinge and width axes, and how far the box centre moves in the open pose.
/// </summary>
internal struct BundyDoorLeafParts
{
    internal Transform Leaf;
    internal Animator Animator;
    internal Vector3 BoxCentre;
    internal Vector3 BoxSize;
    internal int HingeAxis;
    internal int WidthAxis;
    internal Vector3 OpenSwing;
}

/// <summary>
/// The hinge saw's plan for one run: the door normal N toward his side, his stand point S, the blade's contact point
/// C in the hinges, which hand the hinges are on as he faces the door, and whether the leaf opens away from him (push
/// face).
/// </summary>
internal struct BundyDoorHingePlan
{
    internal Vector3 Normal;
    internal Vector3 Stand;
    internal Vector3 Contact;
    internal bool HingesOnLeft;
    internal bool PushFace;
}

/// <summary>
/// Measures a locked door for the hinge saw (<see cref="BundyDoorSawRules.ClassifyLeaf"/>,
/// <see cref="BundyDoorSawRules.Choose"/>) and finds the leaf parts the release switches off. Every peer measures
/// with the same code, so the release finds the same leaf the host chose. Never by name.
/// </summary>
internal static class BundyDoorLeaf
{
    // StartOfRound.collidersAndRoomMaskAndDefault (Default, Room, Colliders, Terrain, Vehicle): level geometry only.
    private const int LevelLayers = 1107298561;
    // The ship radar's layer (MapRadar): the map icon a door carries under its leaf, a strip laid across the doorway
    // past the hinge edge, is drawn only on the radar and is no part of the leaf's shape.
    private const int MapRadarLayer = 14;
    // His body's room at the stand point, in his frame facing the door: to his left (the saw side) and right, behind
    // him and ahead (the frame face is 1.69 m ahead), and its floor and top above his floor.
    private const float BodyLeftMetres = 1.0f;
    private const float BodyRightMetres = 0.7f;
    private const float BodyBehindMetres = 0.30f;
    private const float BodyAheadMetres = 1.60f;
    private const float BodyFloorClearMetres = 0.25f;
    private const float BodyTopMetres = 3.05f;
    // The flight cast's leaf box is shrunk across and in height by this fraction so it does not graze the frame.
    private const float FlightBoxShrink = 0.1f;
    // A looping clip is sampled this far before its end, where it wraps to its start.
    private const float LoopingClipEndOffsetSeconds = 0.001f;

    private static readonly FieldInfo CachedObstacleField =
        typeof(DoorLock).GetField("navMeshObstacle", BindingFlags.NonPublic | BindingFlags.Instance);
    // The shadow rig: each live transform of the animator's subtree, its copy and its parent's index (parents first),
    // and the first open pose's local transforms.
    private static readonly List<Transform> LiveNodes = new List<Transform>();
    private static readonly List<Transform> ShadowNodes = new List<Transform>();
    private static readonly List<int> ParentNodes = new List<int>();
    private static readonly List<Vector3> OpenPositions = new List<Vector3>();
    private static readonly List<Quaternion> OpenRotations = new List<Quaternion>();
    private static readonly Collider[] RoomHits = new Collider[32];
    private static readonly RaycastHit[] FlightHits = new RaycastHit[32];

    /// <summary>The door's AnimatedObjectTrigger: on the DoorLock, else on a parent, else on a child.</summary>
    internal static AnimatedObjectTrigger FindAnimatedTrigger(DoorLock door)
    {
        return door.GetComponent<AnimatedObjectTrigger>()
            ?? door.GetComponentInParent<AnimatedObjectTrigger>()
            ?? door.GetComponentInChildren<AnimatedObjectTrigger>(true);
    }

    /// <summary>The NavMeshObstacle the door caches for its own open and unlock.</summary>
    internal static NavMeshObstacle CachedObstacle(DoorLock door)
    {
        return CachedObstacleField?.GetValue(door) as NavMeshObstacle;
    }

    /// <summary>The door prefab's root: the transform carrying its NetworkObject, else the DoorLock's own.</summary>
    internal static Transform NetworkRoot(DoorLock door)
    {
        NetworkObject networkObject = door.GetComponentInParent<NetworkObject>();
        return networkObject != null ? networkObject.transform : door.transform;
    }

    /// <summary>
    /// Measures the door's leaf with the door closed and idle. Part A reads the door's fields and its lock object
    /// (the DoorLock's own GameObject). Part B evaluates every clip of the door's animator at its end on a shadow rig,
    /// GameObjects copying the animator's subtree and parented like it, with an animator of their own on the root,
    /// destroyed before this returns; the live door is never sampled or changed.
    /// </summary>
    internal static BundyDoorLeafShape Measure(DoorLock door, out BundyDoorLeafParts parts)
    {
        parts = default;
        AnimatedObjectTrigger animated = FindAnimatedTrigger(door);
        Animator animator = animated != null ? animated.triggerAnimator : null;
        RuntimeAnimatorController controller = animator != null ? animator.runtimeAnimatorController : null;
        AnimationClip[] clips = controller != null ? controller.animationClips : null;
        BundyDoorLeafShape shape = new BundyDoorLeafShape
        {
            HasTwinDoor = door.twinDoor != null,
            HasDoorTrigger = door.doorTrigger != null,
            HasDoorTriggerB = door.doorTriggerB != null,
            LeafClipCount = clips != null ? clips.Length : 0,
            HasSecondAnimator = animated != null && animated.triggerAnimatorB != null,
            LockHasSolid = HasEnabledSolid(door.GetComponents<Collider>()),
            LockHasInteractTrigger = door.GetComponent<InteractTrigger>() != null,
            LockHasObstacle = door.GetComponent<NavMeshObstacle>() != null,
        };
        parts.Animator = animator;
        if (shape.LeafClipCount > 0)
            MeasureMotion(door, animator.transform, clips, ref shape, ref parts);
        return shape;
    }

    /// <summary>
    /// The parts the release switches off: the leaf root (found only with an enabled renderer under it), an enabled
    /// solid collider under it, the door's interact trigger and the NavMeshObstacle the door caches.
    /// </summary>
    internal static bool PartsFound(DoorLock door, in BundyDoorLeafParts parts)
    {
        return parts.Leaf != null && HasEnabledSolid(parts.Leaf.GetComponentsInChildren<Collider>())
            && door.doorTrigger != null && CachedObstacle(door) != null;
    }

    /// <summary>
    /// Everything <see cref="BundyDoorSawRules.Choose"/> asks, measured in its order and only as far as the first
    /// failing check, with the hinge plan for the side of the door his body stands on. The stand point is on the
    /// NavMesh only when its sample lies within the start tolerance of it across the floor, as close as his approach
    /// must reach; the plan then stands on the sample, where the saw's warp sets him.
    /// </summary>
    internal static BundyDoorSawSurvey Survey(DoorLock door, Transform body, int areaMask, out BundyDoorHingePlan plan)
    {
        plan = default;
        BundyDoorLeafShape shape = Measure(door, out BundyDoorLeafParts parts);
        BundyDoorSawSurvey survey = new BundyDoorSawSurvey { Leaf = BundyDoorSawRules.ClassifyLeaf(shape), Shape = shape };
        if (survey.Leaf != BundyDoorLeafVerdict.Hinged)
            return survey;
        survey.PartsFound = PartsFound(door, parts);
        if (!survey.PartsFound)
            return survey;

        plan = PlanHinge(parts, body.position);
        if (!NavMesh.SamplePosition(plan.Stand, out NavMeshHit standHit, BundyDoorSawRules.HingeSawStandSampleMetres, areaMask) ||
            BundyDoorOpener.HorizontalDistance(standHit.position, plan.Stand) > BundyDoorSawRules.HingeSawStartToleranceMetres)
            return survey;
        survey.StandOnNavMesh = true;
        plan.Stand = standHit.position;
        plan.Contact.y = plan.Stand.y + BundyDoorSawRules.HingeSawContactHeightMetres;

        Transform doorRoot = NetworkRoot(door);
        survey.BodyRoom = HasBodyRoom(plan, doorRoot, body);
        survey.FlightRoom = survey.BodyRoom && HasFlightRoom(parts, plan, doorRoot, body);
        return survey;
    }

    /// <summary>
    /// The kicked leaf's launch from the plan: along his facing and up, with Unity's angular velocity (a point at r
    /// moves by Cross(w, r)) about his right tipping the top along the kick, and about up, signed by the hinge side,
    /// swinging the hinge edge out along the kick.
    /// </summary>
    internal static void Launch(in BundyDoorHingePlan plan, out Vector3 velocity, out Vector3 angularVelocity)
    {
        Vector3 kick = -plan.Normal;
        velocity = kick * BundyDoorSawRules.LeafLaunchForwardMetresPerSecond
            + Vector3.up * BundyDoorSawRules.LeafLaunchUpMetresPerSecond;
        angularVelocity = Vector3.Cross(Vector3.up, kick) * BundyDoorSawRules.LeafLaunchTipRadiansPerSecond
            + Vector3.up * ((plan.HingesOnLeft ? 1f : -1f) * BundyDoorSawRules.LeafLaunchYawRadiansPerSecond);
    }

    /// <summary>
    /// The leaf's renderer box in world space at its current pose: centre, half extents and orientation, shrunk by
    /// <paramref name="shrink"/> across and in height. A mirrored leaf gives the same box, which is symmetric.
    /// </summary>
    internal static void LeafBox(
        in BundyDoorLeafParts parts, float shrink, out Vector3 centre, out Vector3 halfExtents, out Quaternion orientation)
    {
        Transform leaf = parts.Leaf;
        Vector3 x = leaf.TransformVector(Vector3.right);
        Vector3 y = leaf.TransformVector(Vector3.up);
        Vector3 z = leaf.TransformVector(Vector3.forward);
        Vector3 size = parts.BoxSize;
        size[parts.HingeAxis] *= 1f - shrink;
        size[parts.WidthAxis] *= 1f - shrink;
        centre = leaf.TransformPoint(parts.BoxCentre);
        halfExtents = new Vector3(size.x * x.magnitude, size.y * y.magnitude, size.z * z.magnitude) * 0.5f;
        orientation = Quaternion.LookRotation(z, y);
    }

    private static void MeasureMotion(
        DoorLock door, Transform rigRoot, AnimationClip[] clips, ref BundyDoorLeafShape shape, ref BundyDoorLeafParts parts)
    {
        PlayableGraph graph = default;
        try
        {
            Transform shadowRoot = BuildShadowRig(rigRoot);
            ResetToRest();
            Animator sampler = shadowRoot.gameObject.AddComponent<Animator>();
            sampler.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            sampler.applyRootMotion = false;
            sampler.Rebind();
            graph = PlayableGraph.Create("StrangerDoorLeafSample");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            AnimationPlayableOutput output = AnimationPlayableOutput.Create(graph, "StrangerDoorLeafSample", sampler);
            AnimationClip open = null;
            for (int c = 0; c < clips.Length; c++)
            {
                if (clips[c] == null || !SampleEnd(clips[c], graph, output))
                    continue;
                if (open == null)
                {
                    open = clips[c];
                    StoreOpenPose();
                    shape.OpenPoseCount = 1;
                }
                else if (!MatchesOpenPose())
                {
                    shape.OpenPoseCount++;
                }
            }
            if (open == null)
                return;

            SampleEnd(open, graph, output);
            int leafNode = -1;
            for (int i = 0; i < LiveNodes.Count; i++)
            {
                if (!Moved(i) || HasMovingAncestor(i))
                    continue;
                shape.MoverCount++;
                leafNode = i;
            }
            if (shape.MoverCount == 1)
                MeasureLeaf(door, LiveNodes[leafNode], ShadowNodes[leafNode], ref shape, ref parts);
        }
        finally
        {
            if (graph.IsValid())
                graph.Destroy();
            if (ShadowNodes.Count > 0)
                Object.DestroyImmediate(ShadowNodes[0].gameObject);
            LiveNodes.Clear();
            ShadowNodes.Clear();
            ParentNodes.Clear();
            OpenPositions.Clear();
            OpenRotations.Clear();
        }
    }

    // The one mover, at rest (live) and in the open pose (its shadow): turn, hinge axis, slide, and the pivot against
    // the leaf's renderer box in the leaf's own local space.
    private static void MeasureLeaf(
        DoorLock door, Transform leaf, Transform open, ref BundyDoorLeafShape shape, ref BundyDoorLeafParts parts)
    {
        shape.LockOnLeaf = door.transform.IsChildOf(leaf);
        Quaternion rest = leaf.localRotation;
        shape.RotationDegrees = Quaternion.Angle(rest, open.localRotation);
        (Quaternion.Inverse(rest) * open.localRotation).ToAngleAxis(out _, out Vector3 axis);
        float tilt = Vector3.Angle(leaf.localToWorldMatrix.MultiplyVector(axis), Vector3.up);
        shape.AxisTiltDegrees = Mathf.Min(tilt, 180f - tilt);
        shape.TranslationMetres = Vector3.Distance(leaf.position, open.position);
        if (!TryGetRendererBox(leaf, out Vector3 min, out Vector3 max))
            return;

        int hinge = LargestAxis(axis);
        int a = (hinge + 1) % 3;
        int b = (hinge + 2) % 3;
        int width = max[a] - min[a] >= max[b] - min[b] ? a : b;
        int thickness = width == a ? b : a;
        shape.LeafWidth = max[width] - min[width];
        shape.PivotToWidthFace = Mathf.Min(Mathf.Abs(min[width]), Mathf.Abs(max[width]));
        shape.HingeThroughThickness = min[thickness] <= 0f && max[thickness] >= 0f;

        Vector3 centre = (min + max) * 0.5f;
        parts.Leaf = leaf;
        parts.BoxCentre = centre;
        parts.BoxSize = max - min;
        parts.HingeAxis = hinge;
        parts.WidthAxis = width;
        parts.OpenSwing = open.TransformPoint(centre) - leaf.TransformPoint(centre);
    }

    // Empty GameObjects with the names and hierarchy of the animator's subtree, its root parented where the animator's
    // GameObject is, so the clips bind by path and world poses compare. Each is listed as it is made, so the caller
    // destroys the root even after a throw part way.
    private static Transform BuildShadowRig(Transform rigRoot)
    {
        Transform shadowRoot = new GameObject(rigRoot.name).transform;
        LiveNodes.Add(rigRoot);
        ShadowNodes.Add(shadowRoot);
        ParentNodes.Add(-1);
        shadowRoot.SetParent(rigRoot.parent, false);
        for (int i = 0; i < LiveNodes.Count; i++)
        {
            Transform live = LiveNodes[i];
            for (int c = 0; c < live.childCount; c++)
            {
                Transform child = live.GetChild(c);
                Transform copy = new GameObject(child.name).transform;
                copy.SetParent(ShadowNodes[i], false);
                LiveNodes.Add(child);
                ShadowNodes.Add(copy);
                ParentNodes.Add(i);
            }
        }

        return shadowRoot;
    }

    // The rig at rest: the live door's local transforms, every node active (a clip's GameObject activity curve can
    // switch one off, and an inactive node takes no further pose).
    private static void ResetToRest()
    {
        for (int i = 0; i < LiveNodes.Count; i++)
        {
            Transform live = LiveNodes[i];
            ShadowNodes[i].gameObject.SetActive(true);
            ShadowNodes[i].localPosition = live.localPosition;
            ShadowNodes[i].localRotation = live.localRotation;
            ShadowNodes[i].localScale = live.localScale;
        }
    }

    // Puts the rig back at rest, evaluates the clip's last frame on it through the rig root's animator (a looping
    // clip just before its end, which is its start) and says whether anything moved. The graph keeps every clip's
    // playable until it is destroyed, so the pose stays on the rig for the caller to read.
    private static bool SampleEnd(AnimationClip clip, PlayableGraph graph, AnimationPlayableOutput output)
    {
        ResetToRest();
        AnimationClipPlayable playable = AnimationClipPlayable.Create(graph, clip);
        playable.SetTime(clip.isLooping ? Mathf.Max(0f, clip.length - LoopingClipEndOffsetSeconds) : clip.length);
        output.SetSourcePlayable(playable);
        graph.Evaluate();
        for (int i = 0; i < LiveNodes.Count; i++)
        {
            if (Moved(i))
                return true;
        }

        return false;
    }

    private static void StoreOpenPose()
    {
        for (int i = 0; i < ShadowNodes.Count; i++)
        {
            OpenPositions.Add(ShadowNodes[i].localPosition);
            OpenRotations.Add(ShadowNodes[i].localRotation);
        }
    }

    private static bool MatchesOpenPose()
    {
        for (int i = 0; i < ShadowNodes.Count; i++)
        {
            if (Differs(ShadowNodes[i], OpenPositions[i], OpenRotations[i]))
                return false;
        }

        return true;
    }

    private static bool Moved(int node)
    {
        return Differs(ShadowNodes[node], LiveNodes[node].localPosition, LiveNodes[node].localRotation);
    }

    private static bool HasMovingAncestor(int node)
    {
        for (int parent = ParentNodes[node]; parent >= 0; parent = ParentNodes[parent])
        {
            if (Moved(parent))
                return true;
        }

        return false;
    }

    private static bool Differs(Transform shadow, Vector3 localPosition, Quaternion localRotation)
    {
        return Quaternion.Angle(shadow.localRotation, localRotation) > BundyDoorSawRules.LeafPoseToleranceDegrees
            || Vector3.Distance(shadow.localPosition, localPosition) > BundyDoorSawRules.LeafPoseToleranceMetres;
    }

    /// <summary>A renderer that is part of the leaf's shape: enabled, and not one of the radar's map icons.</summary>
    internal static bool IsLeafGeometry(Renderer renderer)
    {
        return renderer.enabled && renderer.gameObject.layer != MapRadarLayer;
    }

    // The union of the leaf geometry's local bounds under the leaf, in the leaf's local space.
    private static bool TryGetRendererBox(Transform leaf, out Vector3 min, out Vector3 max)
    {
        min = Vector3.positiveInfinity;
        max = Vector3.negativeInfinity;
        Matrix4x4 toLeaf = leaf.worldToLocalMatrix;
        Renderer[] renderers = leaf.GetComponentsInChildren<Renderer>();
        for (int r = 0; r < renderers.Length; r++)
        {
            if (!IsLeafGeometry(renderers[r]))
                continue;
            Bounds bounds = renderers[r].localBounds;
            Matrix4x4 toLeafFromRenderer = toLeaf * renderers[r].transform.localToWorldMatrix;
            for (int corner = 0; corner < 8; corner++)
            {
                Vector3 sign = new Vector3((corner & 1) == 0 ? -1f : 1f, (corner & 2) == 0 ? -1f : 1f, (corner & 4) == 0 ? -1f : 1f);
                Vector3 point = toLeafFromRenderer.MultiplyPoint3x4(bounds.center + Vector3.Scale(bounds.extents, sign));
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
            }
        }

        return min.x <= max.x;
    }

    private static int LargestAxis(Vector3 v)
    {
        float x = Mathf.Abs(v.x);
        float y = Mathf.Abs(v.y);
        float z = Mathf.Abs(v.z);
        return x >= y && x >= z ? 0 : y >= z ? 1 : 2;
    }

    private static bool HasEnabledSolid(Collider[] colliders)
    {
        for (int i = 0; i < colliders.Length; i++)
        {
            if (colliders[i].enabled && !colliders[i].isTrigger)
                return true;
        }

        return false;
    }

    // S, C and the door's sides from the leaf and his body; S and C at his floor until the NavMesh sample.
    private static BundyDoorHingePlan PlanHinge(in BundyDoorLeafParts parts, Vector3 body)
    {
        Vector3 pivot = parts.Leaf.position;
        Vector3 direction = Vector3.ProjectOnPlane(parts.Leaf.TransformPoint(parts.BoxCentre) - pivot, Vector3.up).normalized;
        Vector3 normal = Vector3.Cross(Vector3.up, direction);
        if (Vector3.Dot(normal, body - pivot) < 0f)
            normal = -normal;
        Vector3 kick = -normal;
        Vector3 inset = pivot + direction * BundyDoorSawRules.HingeSawStandInsetMetres;
        Vector3 stand = inset + normal * BundyDoorSawRules.HingeSawStandOffMetres;
        stand.y = body.y;
        inset.y = body.y + BundyDoorSawRules.HingeSawContactHeightMetres;
        return new BundyDoorHingePlan
        {
            Normal = normal,
            Stand = stand,
            Contact = inset,
            HingesOnLeft = Vector3.Dot(direction, Vector3.Cross(Vector3.up, kick)) > 0f,
            PushFace = Vector3.Dot(parts.OpenSwing, kick) > 0f,
        };
    }

    // A box in his frame at the stand point facing the door: any level collider in it but the door's own and his.
    private static bool HasBodyRoom(in BundyDoorHingePlan plan, Transform doorRoot, Transform body)
    {
        Vector3 forward = -plan.Normal;
        Vector3 right = Vector3.Cross(Vector3.up, forward);
        Vector3 centre = plan.Stand
            + right * ((BodyRightMetres - BodyLeftMetres) * 0.5f)
            + Vector3.up * ((BodyFloorClearMetres + BodyTopMetres) * 0.5f)
            + forward * ((BodyAheadMetres - BodyBehindMetres) * 0.5f);
        Vector3 halfExtents = new Vector3(
            BodyLeftMetres + BodyRightMetres,
            BodyTopMetres - BodyFloorClearMetres,
            BodyAheadMetres + BodyBehindMetres) * 0.5f;
        int count = Physics.OverlapBoxNonAlloc(
            centre, halfExtents, RoomHits, Quaternion.LookRotation(forward, Vector3.up), LevelLayers, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < count; i++)
        {
            if (!IsDoorOrBody(RoomHits[i], doorRoot, body))
                return false;
        }

        return true;
    }

    // The closed leaf's renderer box, shrunk, cast along his facing for the flight clearance.
    private static bool HasFlightRoom(in BundyDoorLeafParts parts, in BundyDoorHingePlan plan, Transform doorRoot, Transform body)
    {
        LeafBox(parts, FlightBoxShrink, out Vector3 centre, out Vector3 halfExtents, out Quaternion orientation);
        int count = Physics.BoxCastNonAlloc(
            centre, halfExtents, -plan.Normal, FlightHits, orientation,
            BundyDoorSawRules.HingeSawFlightClearMetres, LevelLayers, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < count; i++)
        {
            if (!IsDoorOrBody(FlightHits[i].collider, doorRoot, body))
                return false;
        }

        return true;
    }

    private static bool IsDoorOrBody(Collider hit, Transform doorRoot, Transform body)
    {
        return hit == null || hit.transform.IsChildOf(doorRoot) || hit.transform.IsChildOf(body);
    }
}
