namespace Y4NGZCompany.Escalations.Bundy.AI;

/// <summary>Where the opener's one door saw run stands.</summary>
internal enum BundyDoorSawPhase
{
    /// <summary>No run: the locked-door route verdict may be asked.</summary>
    Idle,
    /// <summary>Walking to the door until it is inside the blade's reach and his body is free.</summary>
    Approach,
    /// <summary>The saw action runs against the door.</summary>
    Sawing,
}

/// <summary>What one frame of a run decides.</summary>
internal enum BundyDoorSawStep
{
    KeepApproaching,
    StartSaw,
    ApproachTimedOut,
    Sawing,
    /// <summary>The hinge saw's kick: the host unlocks the door and kicks the leaf off its hinges this frame.</summary>
    Release,
    Complete,
    Interrupted,
}

/// <summary>Which saw a run uses on its door (<see cref="BundyDoorSawRules.Choose"/>).</summary>
internal enum BundyDoorSawKind
{
    /// <summary>The double swing held against the leaf; the door then unlocks and swings open the vanilla way.</summary>
    Swing,
    /// <summary>The saw jammed into the hinges and the leaf kicked off them.</summary>
    Hinge,
}

/// <summary>Why a run got its saw: the first check <see cref="BundyDoorSawRules.Choose"/> found failing, else Hinged.</summary>
internal enum BundyDoorSawReason
{
    Hinged,
    LeafNotHinged,
    PartsMissing,
    StandOffNavMesh,
    NoBodyRoom,
    NoFlightRoom,
}

/// <summary>What the shape test (<see cref="BundyDoorSawRules.ClassifyLeaf"/>) says about a door's leaf.</summary>
internal enum BundyDoorLeafVerdict
{
    Hinged,
    SecondLeaf,
    NoAnimatedLeaf,
    LockObjectIncomplete,
    NoOpenPose,
    SeveralOpenPoses,
    SeveralMovers,
    LockNotOnLeaf,
    NotRotating,
    AxisNotVertical,
    Slides,
    PivotNotOnEdge,
}

/// <summary>
/// One door's leaf as <c>BundyDoorLeaf</c> measured it: the door's fields and its lock object (the DoorLock's own
/// GameObject), then the end poses of the door's clips sampled on a shadow rig and the one leaf root they move.
/// The pivot fields are in the leaf root's local units, so a mirrored or non-uniformly scaled leaf reads the same.
/// </summary>
internal struct BundyDoorLeafShape
{
    internal bool HasTwinDoor;
    internal bool HasDoorTrigger;
    internal bool HasDoorTriggerB;
    /// <summary>Clips on the controller of the door's AnimatedObjectTrigger animator; 0 with no trigger, animator or controller.</summary>
    internal int LeafClipCount;
    internal bool HasSecondAnimator;
    internal bool LockHasSolid;
    internal bool LockHasInteractTrigger;
    internal bool LockHasObstacle;
    /// <summary>The moving clips' end poses: 0 with no clip moving anything, 1 when every one ends in the first one's pose.</summary>
    internal int OpenPoseCount;
    /// <summary>Transforms that moved relative to their parent in the open pose and have no moving ancestor.</summary>
    internal int MoverCount;
    internal bool LockOnLeaf;
    internal float RotationDegrees;
    /// <summary>The hinge axis's angle to the world vertical, either way up.</summary>
    internal float AxisTiltDegrees;
    internal float TranslationMetres;
    /// <summary>The leaf's renderer box along its width axis (the wider of the two axes across the hinge).</summary>
    internal float LeafWidth;
    /// <summary>The pivot's distance to the nearer width face of the leaf's renderer box.</summary>
    internal float PivotToWidthFace;
    /// <summary>The pivot lies inside the renderer box's thickness span.</summary>
    internal bool HingeThroughThickness;
}

/// <summary>What the opener measured for one run's choice, in <see cref="BundyDoorSawRules.Choose"/>'s order.</summary>
internal struct BundyDoorSawSurvey
{
    internal BundyDoorLeafVerdict Leaf;
    /// <summary>The measured shape behind <see cref="Leaf"/>, whose numbers the choice line names.</summary>
    internal BundyDoorLeafShape Shape;
    internal bool PartsFound;
    internal bool StandOnNavMesh;
    internal bool BodyRoom;
    internal bool FlightRoom;
}

/// <summary>One run's saw, the reason for it, and the leaf verdict a swing saw on an unhinged leaf names.</summary>
internal struct BundyDoorSawChoice
{
    internal BundyDoorSawKind Kind;
    internal BundyDoorSawReason Reason;
    internal BundyDoorLeafVerdict Leaf;
}

/// <summary>What the opener remembers about one locked door between runs.</summary>
internal struct BundyDoorSawMemory
{
    /// <summary>Vanilla's unlock threw, or left the door locked: the door is never sawn again.</summary>
    internal bool UnlockFailed;
    /// <summary>A run that did not cut through lets a new run start on this door from this time.</summary>
    internal float RetryAt;
}

/// <summary>
/// The Stranger's locked-door saws. A locked door that gates his route (<see cref="BundyLockedDoorVerdict.Unlock"/>)
/// is cut one of two ways, chosen once per run (<see cref="Choose"/>): a leaf on a vertical hinge edge with room for
/// him and for the leaf gets the hinge saw (<see cref="HingeSaw"/>: the saw jammed into the hinges, the leaf kicked
/// off them at <see cref="HingeSawReleaseSeconds"/>); every other door gets the swing saw (<see cref="Saw"/>: a door
/// sawn through for its full length unlocks and opens). A run that ends before its release or full length leaves the
/// door locked, never marks it failed, and lets him try again after its retry wait (<see cref="RetrySeconds"/>).
/// Pure on purpose: no Unity and no Netcode types, so tests/BundyDoorSawRegression links this file directly.
/// <c>BundyDoorOpener</c> runs the run and asks every decision here.
/// </summary>
internal static class BundyDoorSawRules
{
    /// <summary>An approach that still has the door outside the blade's reach by then gives up.</summary>
    internal const float ApproachTimeoutSeconds = 3f;

    /// <summary>
    /// An approach with the door in reach but his body busy (a pull start, a stagger) waits for it until this
    /// long after the approach started: the out-of-reach timeout plus a pull start's 3.25 s fallback length, so
    /// a pull start begun as the door comes into reach at the timeout still ends inside it.
    /// </summary>
    internal const float ApproachMaxSeconds = 6.5f;

    /// <summary>How long after any other early end of a run the same door may be sawn again.</summary>
    internal const float RetryCooldownSeconds = 5.5f;

    /// <summary>
    /// The retry wait after an approach that timed out without the door ever inside the blade's reach. The
    /// approach owns his destination, so the blocked pursuit's clock starts over after every run; this wait
    /// outlasts the pursuit's roam threshold (<see cref="BundyBlockedPursuitPolicy.RoamAfterSeconds"/>), so the
    /// pursuit he goes back to can roam before the door is tried again.
    /// </summary>
    internal const float UnreachableRetrySeconds = BundyBlockedPursuitPolicy.RoamAfterSeconds + 5f;

    /// <summary>
    /// The saw action's own fallback end comes this long after the saw's length, so the opener's completion
    /// always lands first and the fallback only ends a saw nothing completed.
    /// </summary>
    internal const float ActionFallbackMarginSeconds = 1f;

    // The hinge saw's stand point: square to the door, this far out from the hinge line and this far in from it
    // along the leaf; the blade goes into the hinges at this height above his floor.
    internal const float HingeSawStandOffMetres = 1.90f;
    internal const float HingeSawStandInsetMetres = 0.15f;
    internal const float HingeSawContactHeightMetres = 1.54f;
    /// <summary>The hinge saw's stand point is sampled onto the NavMesh within this radius.</summary>
    internal const float HingeSawStandSampleMetres = 0.25f;
    /// <summary>The hinge saw starts once his root is this close to its stand point, which he is then set onto.</summary>
    internal const float HingeSawStartToleranceMetres = 0.15f;
    /// <summary>The leaf's own width: a kicked leaf must clear this much past the doorway to fall away from the frame.</summary>
    internal const float HingeSawFlightClearMetres = 1.5f;
    /// <summary>The blade leaves the hinges this long after the hinge saw's start: its contact and engine swell end.</summary>
    internal const float HingeSawContactEndSeconds = 3.67f;
    /// <summary>The kick lands this long after the hinge saw's start: the door unlocks and the leaf comes off.</summary>
    internal const float HingeSawReleaseSeconds = 4.20f;
    /// <summary>The hinge saw's action ends here: the Animator's exit time on its 5.50 s clip (0.85 x 5.50).</summary>
    internal const float HingeSawActionEndSeconds = 4.675f;

    // The kicked leaf's launch: along his facing and up, its top tipping forward and its hinge edge swinging out
    // first, where the kick landed. The authored kick mock lands the leaf about 2.6 m past the doorway after
    // 0.62 s in the air, about 4.2 m/s; the lift takes its bottom edge off the sill.
    internal const float LeafLaunchForwardMetresPerSecond = 4.2f;
    internal const float LeafLaunchUpMetresPerSecond = 1.0f;
    internal const float LeafLaunchTipRadiansPerSecond = 2.5f;
    internal const float LeafLaunchYawRadiansPerSecond = 0.6f;

    // The shape test (ClassifyLeaf): an end pose differs from rest past these tolerances; a hinged leaf turns
    // between 20 and 180 degrees about an axis within 10 degrees of vertical, slides at most 0.25 m, and pivots
    // within 0.1 m (or 10% of a narrower leaf's width) of a width face.
    internal const float LeafPoseToleranceDegrees = 1f;
    internal const float LeafPoseToleranceMetres = 0.01f;
    internal const float LeafMinTurnDegrees = 20f;
    internal const float LeafMaxTurnDegrees = 180f;
    internal const float LeafMaxAxisTiltDegrees = 10f;
    internal const float LeafMaxSlideMetres = 0.25f;
    internal const float PivotEdgeMaxMetres = 0.1f;
    internal const float PivotEdgeMaxWidthFraction = 0.1f;

    private static readonly string[] WoodDoorNameWords = { "fancy", "wood", "plank", "timber" };

    /// <summary>
    /// Whether a run may start on one locked door: only on an Unlock verdict, never on a door whose unlock
    /// failed, never before its retry time and never while his body is busy.
    /// </summary>
    internal static bool MayStart(BundyLockedDoorVerdict verdict, BundyDoorSawMemory memory, bool bodyFree, float now)
    {
        return verdict == BundyLockedDoorVerdict.Unlock && !memory.UnlockFailed && now >= memory.RetryAt && bodyFree;
    }

    /// <summary>The route verdict is asked only with no run in flight, so a run never asks it twice.</summary>
    internal static bool AsksVerdict(BundyDoorSawPhase phase)
    {
        return phase == BundyDoorSawPhase.Idle;
    }

    /// <summary>
    /// One approach frame: the saw starts once the door is inside the blade's reach and his body is free.
    /// Out of reach he keeps approaching until <see cref="ApproachTimeoutSeconds"/> after the approach started;
    /// in reach with his body busy (a pull start, a stagger) he waits until <see cref="ApproachMaxSeconds"/>.
    /// </summary>
    internal static BundyDoorSawStep Approach(float now, float approachStartedAt, bool inReach, bool bodyFree)
    {
        if (inReach && bodyFree)
            return BundyDoorSawStep.StartSaw;
        return now - approachStartedAt >= (inReach ? ApproachMaxSeconds : ApproachTimeoutSeconds)
            ? BundyDoorSawStep.ApproachTimedOut
            : BundyDoorSawStep.KeepApproaching;
    }

    /// <summary>
    /// One saw frame. The door opens only on Complete: a saw whose action no longer runs (a stagger, stun,
    /// knockdown, capture or death replaced it, or its fallback ended it) is Interrupted whatever its time,
    /// and a running saw completes only once its full length has passed since this saw's own start.
    /// </summary>
    internal static BundyDoorSawStep Saw(float now, float sawStartedAt, float sawSeconds, bool actionRunning)
    {
        if (!actionRunning)
            return BundyDoorSawStep.Interrupted;
        return now - sawStartedAt >= sawSeconds ? BundyDoorSawStep.Complete : BundyDoorSawStep.Sawing;
    }

    /// <summary>
    /// One hinge saw frame. Before the release an action that no longer runs is Interrupted, and the first running
    /// frame at or past <see cref="HingeSawReleaseSeconds"/> is the Release. Once released the run is Complete when
    /// its action ends, whatever ended it, or at <see cref="HingeSawActionEndSeconds"/>: nothing undoes a release.
    /// </summary>
    internal static BundyDoorSawStep HingeSaw(float now, float sawStartedAt, bool actionRunning, bool released)
    {
        float elapsed = now - sawStartedAt;
        if (released)
            return !actionRunning || elapsed >= HingeSawActionEndSeconds ? BundyDoorSawStep.Complete : BundyDoorSawStep.Sawing;
        if (!actionRunning)
            return BundyDoorSawStep.Interrupted;
        return elapsed >= HingeSawReleaseSeconds ? BundyDoorSawStep.Release : BundyDoorSawStep.Sawing;
    }

    /// <summary>
    /// The saw contact (sparks and cut loop) runs from the first blade contact until the contact end: the swing
    /// saw's to its own end (an infinite contact end), the hinge saw's to <see cref="HingeSawContactEndSeconds"/>.
    /// </summary>
    internal static bool ContactActive(float now, float sawStartedAt, float contactStartSeconds, float contactEndSeconds)
    {
        float elapsed = now - sawStartedAt;
        return elapsed >= contactStartSeconds && elapsed < contactEndSeconds;
    }

    /// <summary>
    /// One run's saw: the swing saw for the first failing check, in this order (the leaf's shape, the parts the
    /// release switches off, his stand point on the NavMesh, room for his body there, room for the leaf to fly),
    /// else the hinge saw.
    /// </summary>
    internal static BundyDoorSawChoice Choose(BundyDoorSawSurvey survey)
    {
        BundyDoorSawReason reason =
            survey.Leaf != BundyDoorLeafVerdict.Hinged ? BundyDoorSawReason.LeafNotHinged :
            !survey.PartsFound ? BundyDoorSawReason.PartsMissing :
            !survey.StandOnNavMesh ? BundyDoorSawReason.StandOffNavMesh :
            !survey.BodyRoom ? BundyDoorSawReason.NoBodyRoom :
            !survey.FlightRoom ? BundyDoorSawReason.NoFlightRoom :
            BundyDoorSawReason.Hinged;
        return new BundyDoorSawChoice
        {
            Kind = reason == BundyDoorSawReason.Hinged ? BundyDoorSawKind.Hinge : BundyDoorSawKind.Swing,
            Reason = reason,
            Leaf = survey.Leaf,
        };
    }

    /// <summary>
    /// The shape test: one leaf on a vertical hinge edge. Part A reads the door's fields and its lock object, Part B
    /// the motion of its clips; the first failing check names the verdict. A leaf that slides is named so before its
    /// missing turn is.
    /// </summary>
    internal static BundyDoorLeafVerdict ClassifyLeaf(BundyDoorLeafShape shape)
    {
        if (shape.HasTwinDoor || !shape.HasDoorTrigger || shape.HasDoorTriggerB)
            return BundyDoorLeafVerdict.SecondLeaf;
        if (shape.LeafClipCount <= 0)
            return BundyDoorLeafVerdict.NoAnimatedLeaf;
        if (shape.HasSecondAnimator)
            return BundyDoorLeafVerdict.SecondLeaf;
        if (!shape.LockHasSolid || !shape.LockHasInteractTrigger || !shape.LockHasObstacle)
            return BundyDoorLeafVerdict.LockObjectIncomplete;
        if (shape.OpenPoseCount <= 0)
            return BundyDoorLeafVerdict.NoOpenPose;
        if (shape.OpenPoseCount > 1)
            return BundyDoorLeafVerdict.SeveralOpenPoses;
        if (shape.MoverCount != 1)
            return BundyDoorLeafVerdict.SeveralMovers;
        if (!shape.LockOnLeaf)
            return BundyDoorLeafVerdict.LockNotOnLeaf;
        if (shape.TranslationMetres > LeafMaxSlideMetres)
            return BundyDoorLeafVerdict.Slides;
        if (shape.RotationDegrees < LeafMinTurnDegrees || shape.RotationDegrees > LeafMaxTurnDegrees)
            return BundyDoorLeafVerdict.NotRotating;
        if (shape.AxisTiltDegrees > LeafMaxAxisTiltDegrees)
            return BundyDoorLeafVerdict.AxisNotVertical;
        if (!shape.HingeThroughThickness ||
            shape.PivotToWidthFace > System.Math.Min(PivotEdgeMaxMetres, PivotEdgeMaxWidthFraction * shape.LeafWidth))
            return BundyDoorLeafVerdict.PivotNotOnEdge;
        return BundyDoorLeafVerdict.Hinged;
    }

    /// <summary>
    /// The survey's shape verdict as the choice line names it: a geometric reject or a count carries its numbers
    /// (<c>PivotNotOnEdge: pivot 0.11 m from the nearer width face, width 1.51 m</c>), every other verdict its name.
    /// </summary>
    internal static string LeafVerdictText(BundyDoorSawSurvey survey)
    {
        BundyDoorLeafVerdict verdict = survey.Leaf;
        BundyDoorLeafShape shape = survey.Shape;
        switch (verdict)
        {
            case BundyDoorLeafVerdict.SeveralOpenPoses:
                return System.FormattableString.Invariant($"{verdict}: {shape.OpenPoseCount} open poses");
            case BundyDoorLeafVerdict.SeveralMovers:
                return System.FormattableString.Invariant($"{verdict}: {shape.MoverCount} moving roots");
            case BundyDoorLeafVerdict.Slides:
                return System.FormattableString.Invariant($"{verdict}: moves {shape.TranslationMetres:F2} m");
            case BundyDoorLeafVerdict.NotRotating:
                return System.FormattableString.Invariant($"{verdict}: turns {shape.RotationDegrees:F1} deg");
            case BundyDoorLeafVerdict.AxisNotVertical:
                return System.FormattableString.Invariant($"{verdict}: hinge axis {shape.AxisTiltDegrees:F1} deg off vertical");
            case BundyDoorLeafVerdict.PivotNotOnEdge:
                return System.FormattableString.Invariant(
                    $"{verdict}: pivot {shape.PivotToWidthFace:F2} m from the nearer width face, width {shape.LeafWidth:F2} m")
                    + (shape.HingeThroughThickness ? string.Empty : ", outside the thickness");
            default:
                return verdict.ToString();
        }
    }

    /// <summary>
    /// The retry wait after a run that did not cut through: <see cref="UnreachableRetrySeconds"/> for an approach
    /// that timed out without the door ever inside the blade's reach, <see cref="RetryCooldownSeconds"/> for every
    /// other early end (an interruption, or an approach that timed out after reaching the door).
    /// </summary>
    internal static float RetrySeconds(bool approachTimedOut, bool reachedDoor)
    {
        return approachTimedOut && !reachedDoor ? UnreachableRetrySeconds : RetryCooldownSeconds;
    }

    /// <summary>
    /// A run that did not cut through keeps the door's unlock failure as it was and lets the door be sawn again
    /// after <paramref name="retrySeconds"/> (<see cref="RetrySeconds"/>).
    /// </summary>
    internal static BundyDoorSawMemory AfterInterrupt(BundyDoorSawMemory memory, float now, float retrySeconds)
    {
        return new BundyDoorSawMemory { UnlockFailed = memory.UnlockFailed, RetryAt = now + retrySeconds };
    }

    /// <summary>A completed saw whose unlock threw, or left the door locked, never saws that door again.</summary>
    internal static BundyDoorSawMemory AfterUnlockFailed(BundyDoorSawMemory memory)
    {
        memory.UnlockFailed = true;
        return memory;
    }

    /// <summary>
    /// The contact material for a door, from the lower-case names of the door and its parents: the manor's
    /// fancy doors and other wooden doors cut as wood, every other door as metal. The door's own collider would
    /// read as concrete (a vanilla steel door's leaf is a "Cube" under "DoorMesh").
    /// </summary>
    internal static BundySawContactMaterial MaterialForDoor(string lowerCaseNameChain)
    {
        if (lowerCaseNameChain != null)
        {
            for (int i = 0; i < WoodDoorNameWords.Length; i++)
            {
                if (lowerCaseNameChain.Contains(WoodDoorNameWords[i]))
                    return BundySawContactMaterial.Wood;
            }
        }

        return BundySawContactMaterial.Metal;
    }
}
