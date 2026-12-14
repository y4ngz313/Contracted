using System;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Escalations.Congregation
{
    /// <summary>What raised the Congregation's one-shot alarm (#1702 S10b).</summary>
    internal enum CongregationAlarmCause
    {
        None,
        Sight,
        Sound,
        Light,
        Damage,
        NeighbourDeath
    }

    /// <summary>What a congregant's death does to the ceremony.</summary>
    internal enum CongregationKillOutcome
    {
        RuinWhiteLeader,
        RuinAllDead,
        Continue
    }

    /// <summary>The engine half of one congregant/player decision: the occlusion test and the
    /// unchanged hearing rule. A struct implementation keeps <see cref="CongregantPerception.EvaluatePair"/>
    /// allocation-free.</summary>
    internal interface ICongregantPerceptionProbe
    {
        /// <summary>True when nothing but the congregant itself lies between the points.</summary>
        bool IsLineClear(PerceptionVector from, PerceptionVector to);

        /// <summary>True when the player is making a sound the congregant hears at
        /// <paramref name="rootDistance"/> (root to root); asked only within the sound radius.</summary>
        bool Hears(float rootDistance);
    }

    /// <summary>One congregant's view of the eligible players for the glance choice, by index:
    /// whether each is a glance candidate (<see cref="CongregantPerception.IsGlanceCandidate"/>), its
    /// horizontal distance and client id, whether it is the player the glance follows now, and the
    /// occlusion test from the congregant's head to its camera. A struct implementation keeps
    /// <see cref="CongregantPerception.SelectGlanceTarget"/> allocation-free.</summary>
    internal interface ICongregantGlanceProbe
    {
        int Count { get; }
        bool IsCandidate(int index);
        float Distance(int index);
        ulong ClientId(int index);
        bool IsCurrent(int index);
        bool IsLineClear(int index);
    }

    /// <summary>One congregant/player pair as the alarm pass measures it: the congregant's head
    /// (sight origin), chest and root forward, the player's camera, the root-to-root distance, the
    /// two detection radii and the player's held beam, if any.</summary>
    internal readonly struct CongregantPerceptionPair
    {
        internal readonly PerceptionVector Eye;
        internal readonly PerceptionVector Chest;
        internal readonly PerceptionVector RootForward;
        internal readonly PerceptionVector Camera;
        internal readonly float RootDistance;
        internal readonly float CloseRadius;
        internal readonly float SoundRadius;
        internal readonly bool HasBeam;
        internal readonly PerceptionVector BeamOrigin;
        internal readonly PerceptionVector BeamDirection;
        internal readonly float BeamRange;
        internal readonly float BeamHalfAngleDegrees;

        internal CongregantPerceptionPair(PerceptionVector eye, PerceptionVector chest, PerceptionVector rootForward,
            PerceptionVector camera, float rootDistance, float closeRadius, float soundRadius, bool hasBeam,
            PerceptionVector beamOrigin, PerceptionVector beamDirection, float beamRange, float beamHalfAngleDegrees)
        {
            Eye = eye;
            Chest = chest;
            RootForward = rootForward;
            Camera = camera;
            RootDistance = rootDistance;
            CloseRadius = closeRadius;
            SoundRadius = soundRadius;
            HasBeam = hasBeam;
            BeamOrigin = beamOrigin;
            BeamDirection = beamDirection;
            BeamRange = beamRange;
            BeamHalfAngleDegrees = beamHalfAngleDegrees;
        }
    }

    /// <summary>
    /// #1702 S10b: the Congregation's perception and glance rules, Unity-free so a console test
    /// runs the same decisions CongregationEscalationState and CongregantAI make. Yaw follows
    /// Unity's axes: x right, z forward, positive yaw turns to the RIGHT.
    /// </summary>
    internal static class CongregantPerception
    {
        /// <summary>Sight cone half-angle, measured from the congregant's root forward flattened
        /// to horizontal, with its origin at the congregant's head.</summary>
        internal const float SightHalfAngleDegrees = 60f;
        /// <summary>A congregant glances only at a player within this horizontal distance.</summary>
        internal const float GlanceRadius = 10f;
        /// <summary>A congregant glances only at a player within this yaw of its root forward.</summary>
        internal const float GlanceMaxYawDegrees = 100f;
        /// <summary>The head/neck turn the controller authors at |GlanceYaw| = 1.</summary>
        internal const float GlanceAuthoredYawDegrees = 66f;
        /// <summary>Glance steps per side: a step is in [-GlanceSteps, GlanceSteps] and the
        /// animator target is step / GlanceSteps.</summary>
        internal const int GlanceSteps = 3;
        /// <summary>A changed non-zero step is sent at most this often per congregant.</summary>
        internal const float GlanceMinResendSeconds = 0.6f;
        /// <summary>The step changes only once the raw value is this many steps from it.</summary>
        internal const float GlanceHysteresisSteps = 0.75f;
        /// <summary>Every peer eases the animator GlanceYaw toward its target at most this many
        /// normalized units per second (0 to a full side in 0.5 s).</summary>
        internal const float GlanceEasePerSecond = 2f;

        private const double RadiansToDegrees = 180.0 / Math.PI;

        /// <summary>Sight geometry: <paramref name="target"/> (the player's camera) lies within
        /// <paramref name="range"/> of <paramref name="eye"/> (the congregant's head) and within
        /// <see cref="SightHalfAngleDegrees"/> of <paramref name="rootForward"/> flattened to
        /// horizontal, boundaries inclusive. A congregant sees the player when this holds and the
        /// line from eye to target is clear.</summary>
        internal static bool IsInSightCone(PerceptionVector eye, PerceptionVector rootForward, PerceptionVector target, float range)
        {
            return FlashlightBeamAwareness.IsPointInCone(eye, rootForward.Horizontal, target, SightHalfAngleDegrees, range);
        }

        /// <summary>One congregant/player pair's alarm cause. Priority: Sight, then Light, then
        /// Sound; None when the congregant neither sees, is lit by, nor hears the player.</summary>
        internal static CongregationAlarmCause ClassifyPair(bool sees, bool lit, bool hears)
        {
            if (sees)
                return CongregationAlarmCause.Sight;
            if (lit)
                return CongregationAlarmCause.Light;
            if (hears)
                return CongregationAlarmCause.Sound;
            return CongregationAlarmCause.None;
        }

        /// <summary>The alarm pass's decision for one congregant/player pair. Sight: the camera in
        /// the forward cone within the close radius (<see cref="IsInSightCone"/>), then a clear line
        /// from the head. Light: the head, else the chest, inside the held beam's cone, then a clear
        /// line from the light; facing does not matter. Sound: within the sound radius, the probe's
        /// hearing rule, through walls. No line is tested outside a cone. The cause follows
        /// <see cref="ClassifyPair"/>.</summary>
        internal static CongregationAlarmCause EvaluatePair<TProbe>(in CongregantPerceptionPair pair, ref TProbe probe)
            where TProbe : struct, ICongregantPerceptionProbe
        {
            bool sees = IsInSightCone(pair.Eye, pair.RootForward, pair.Camera, pair.CloseRadius)
                && probe.IsLineClear(pair.Eye, pair.Camera);
            bool lit = pair.HasBeam
                && (BeamLights(in pair, pair.Eye, ref probe) || BeamLights(in pair, pair.Chest, ref probe));
            bool hears = pair.RootDistance <= pair.SoundRadius && probe.Hears(pair.RootDistance);
            return ClassifyPair(sees, lit, hears);
        }

        private static bool BeamLights<TProbe>(in CongregantPerceptionPair pair, PerceptionVector point, ref TProbe probe)
            where TProbe : struct, ICongregantPerceptionProbe
        {
            return FlashlightBeamAwareness.IsPointInCone(pair.BeamOrigin, pair.BeamDirection, point,
                    pair.BeamHalfAngleDegrees, pair.BeamRange)
                && probe.IsLineClear(pair.BeamOrigin, point);
        }

        /// <summary>The alarm entry's guard: only the server, only while the ceremony is active and
        /// in a ritual phase, and only once per ceremony.</summary>
        internal static bool CanRaiseAlarm(bool isServer, bool active, bool ritualPhase, bool alreadyTriggered)
        {
            return isServer && active && ritualPhase && !alreadyTriggered;
        }

        /// <summary>A non-lethal hit raises the alarm at once; a lethal one leaves it to the death
        /// path, so one hit never alarms twice.</summary>
        internal static bool DamageRaisesAlarmImmediately(bool lethal)
        {
            return !lethal;
        }

        /// <summary>A death's effect on the ceremony, before it completes: the white ritual leader's
        /// death ruins it first; then the last living congregant's death, with none still to spawn.
        /// After completion, or otherwise, it continues.</summary>
        internal static CongregationKillOutcome ResolveKill(bool ceremonyComplete, bool killedWhite, bool anyLiving, bool pendingSpawns)
        {
            if (ceremonyComplete)
                return CongregationKillOutcome.Continue;
            if (killedWhite)
                return CongregationKillOutcome.RuinWhiteLeader;
            if (!anyLiving && !pendingSpawns)
                return CongregationKillOutcome.RuinAllDead;
            return CongregationKillOutcome.Continue;
        }

        /// <summary>The deterministic nearest-player order: true when a candidate at
        /// <paramref name="distance"/> with <paramref name="clientId"/> beats the best so far
        /// (nearer wins; an exact tie goes to the lower client id). A NaN distance never wins.</summary>
        internal static bool IsNearerCandidate(float distance, ulong clientId, bool hasBest, float bestDistance, ulong bestClientId)
        {
            if (float.IsNaN(distance))
                return false;
            if (!hasBest || distance < bestDistance)
                return true;
            return distance == bestDistance && clientId < bestClientId;
        }

        /// <summary>Signed horizontal angle in degrees from <paramref name="forward"/> to
        /// <paramref name="toTarget"/>, in (-180, 180]; positive turns right (Unity's
        /// <c>Vector3.SignedAngle(forward, toTarget, Vector3.up)</c> on the flattened vectors).
        /// 0 when either flattened vector is zero.</summary>
        internal static float SignedYawDegrees(PerceptionVector forward, PerceptionVector toTarget)
        {
            double cross = (double)forward.Z * toTarget.X - (double)forward.X * toTarget.Z;
            double dot = (double)forward.X * toTarget.X + (double)forward.Z * toTarget.Z;
            if (cross == 0.0 && dot == 0.0)
                return 0f;
            return (float)(Math.Atan2(cross, dot) * RadiansToDegrees);
        }

        /// <summary>A glance candidate: within <see cref="GlanceRadius"/> horizontally and within
        /// <see cref="GlanceMaxYawDegrees"/> of the root forward, both inclusive.</summary>
        internal static bool IsGlanceCandidate(float horizontalDistance, float signedYawDegrees)
        {
            return horizontalDistance <= GlanceRadius && Math.Abs(signedYawDegrees) <= GlanceMaxYawDegrees;
        }

        /// <summary>The player a congregant glances at, or -1. The current player is kept while it
        /// is still a candidate with a clear line; otherwise the nearest candidate with a clear line
        /// wins (an exact tie goes to the lower client id). Lines are tested lazily, the current
        /// player first and then nearest first, stopping at the first clear one; none is tested
        /// twice.</summary>
        internal static int SelectGlanceTarget<TProbe>(ref TProbe probe) where TProbe : struct, ICongregantGlanceProbe
        {
            int count = probe.Count;
            int current = -1;
            for (int i = 0; i < count; i++)
            {
                if (probe.IsCurrent(i) && probe.IsCandidate(i))
                {
                    current = i;
                    break;
                }
            }

            bool hasTested = false;
            float testedDistance = 0f;
            ulong testedClientId = 0UL;
            int pick = current >= 0 ? current : NextNearestGlanceCandidate(ref probe, current, hasTested, testedDistance, testedClientId);
            while (pick >= 0)
            {
                if (probe.IsLineClear(pick))
                    return pick;
                if (pick != current)
                {
                    hasTested = true;
                    testedDistance = probe.Distance(pick);
                    testedClientId = probe.ClientId(pick);
                }
                pick = NextNearestGlanceCandidate(ref probe, current, hasTested, testedDistance, testedClientId);
            }
            return -1;
        }

        /// <summary>The nearest candidate other than <paramref name="skip"/> that comes after the last
        /// tested one in the (distance, client id) order, or -1.</summary>
        private static int NextNearestGlanceCandidate<TProbe>(ref TProbe probe, int skip, bool hasTested,
            float testedDistance, ulong testedClientId) where TProbe : struct, ICongregantGlanceProbe
        {
            int best = -1;
            float bestDistance = 0f;
            ulong bestClientId = 0UL;
            int count = probe.Count;
            for (int i = 0; i < count; i++)
            {
                if (i == skip || !probe.IsCandidate(i))
                    continue;
                float distance = probe.Distance(i);
                ulong clientId = probe.ClientId(i);
                if (hasTested && !IsNearerCandidate(testedDistance, testedClientId, true, distance, clientId))
                    continue;
                if (!IsNearerCandidate(distance, clientId, best >= 0, bestDistance, bestClientId))
                    continue;
                best = i;
                bestDistance = distance;
                bestClientId = clientId;
            }
            return best;
        }

        /// <summary>The glance step for a target at <paramref name="signedYawDegrees"/>:
        /// round(clamp(yaw / <see cref="GlanceAuthoredYawDegrees"/>, -1, 1) * <see cref="GlanceSteps"/>),
        /// halves away from zero, except that <paramref name="currentStep"/> is kept while the raw
        /// value is less than <see cref="GlanceHysteresisSteps"/> from it. NaN gives 0.</summary>
        internal static int QuantizeGlance(float signedYawDegrees, int currentStep)
        {
            if (float.IsNaN(signedYawDegrees))
                return 0;

            int current = ClampGlanceStep(currentStep);
            double normalized = Math.Max(-1.0, Math.Min(1.0, signedYawDegrees / (double)GlanceAuthoredYawDegrees));
            double raw = normalized * GlanceSteps;
            if (Math.Abs(raw - current) < GlanceHysteresisSteps)
                return current;
            return (int)Math.Round(raw, MidpointRounding.AwayFromZero);
        }

        /// <summary>A received or chosen step held to [-GlanceSteps, GlanceSteps].</summary>
        internal static int ClampGlanceStep(int step)
        {
            return Math.Max(-GlanceSteps, Math.Min(GlanceSteps, step));
        }

        /// <summary>Whether the server sends <paramref name="newStep"/> now: only a change from
        /// <paramref name="sentStep"/>; a clear to 0 at once; any other change once
        /// <see cref="GlanceMinResendSeconds"/> have passed since the last glance send.</summary>
        internal static bool ShouldSendGlance(int newStep, int sentStep, float now, float lastSendTime)
        {
            if (newStep == sentStep)
                return false;
            if (newStep == 0)
                return true;
            return now - lastSendTime >= GlanceMinResendSeconds;
        }

        /// <summary>One visual tick of the animator GlanceYaw: moves <paramref name="current"/>
        /// toward step / <see cref="GlanceSteps"/> by at most <see cref="GlanceEasePerSecond"/>
        /// per second, without overshooting.</summary>
        internal static float StepGlanceYaw(float current, int step, float deltaSeconds)
        {
            float target = ClampGlanceStep(step) / (float)GlanceSteps;
            if (float.IsNaN(current) || float.IsInfinity(current))
                current = 0f;
            float maxDelta = deltaSeconds > 0f ? deltaSeconds * GlanceEasePerSecond : 0f;
            return current < target ? Math.Min(target, current + maxDelta) : Math.Max(target, current - maxDelta);
        }
    }
}
