using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts.Whistleblower
{
    internal enum WhistleblowerAnimationMode
    {
        Hiding,
        Cornered,
        Escape,
        LastStand,
        // #963 S14 U1: appended, never renumbered. Every client maps the replicated behaviour
        // state to one of these, so a renumber would repose the four states that already ship.
        Custody,
    }

    internal enum WhistleblowerAnimationAction
    {
        PunchLeft,
        PunchRight,
        Evade,
        HeadHit,
        BodyHit,
        RibHit,
        KnockdownFront,
        KnockdownBack,
        StepBack,
        Stumble,
        Death,
        WindUp,
    }

    // #1702 S14: plays the vanilla-rig clips from WhistleblowerVisualAssets. The state tables
    // below are the runtime contract in docs/assets/40-whistleblower-vanilla-rig.md.
    internal sealed class WhistleblowerAnimationDriver : MonoBehaviour
    {
        private const int LocomotionIdle = 0;
        private const int LocomotionGuard = 1;
        private const int LocomotionWalk = 2;
        private const int LocomotionRun = 3;
        internal const int LocomotionStateCount = 4;

        private const int ActionPunchLeft = 0;
        private const int ActionPunchRight = 1;
        private const int ActionEvade = 2;
        private const int ActionHurt = 3;
        private const int ActionFall = 4;
        private const int ActionCrawl = 5;
        private const int ActionGetUp = 6;
        private const int ActionStumble = 7;
        private const int ActionDeath = 8;
        internal const int ActionStateCount = 9;

        private static readonly string[] LocomotionStateNames = { "Idle", "Guard", "Walk", "Run" };

        private static readonly WhistleblowerClip[] LocomotionStateClips =
        {
            WhistleblowerClip.Idle,       // LocomotionIdle
            WhistleblowerClip.CombatIdle, // LocomotionGuard
            WhistleblowerClip.Walk,       // LocomotionWalk
            WhistleblowerClip.Sprint,     // LocomotionRun
        };

        private static readonly string[] ActionStateNames =
        {
            "PunchLeft", "PunchRight", "Evade", "Hurt", "Fall", "Crawl", "GetUp", "Stumble", "Death",
        };

        // Fall and GetUp are the same GetUp clip on two slots: the fall plays it backward from
        // standing down to the seat, the get-up plays it forward from his back to standing.
        private static readonly WhistleblowerClip[] ActionStateClips =
        {
            WhistleblowerClip.PunchLeft,     // ActionPunchLeft
            WhistleblowerClip.PunchRight,    // ActionPunchRight
            WhistleblowerClip.Evade,         // ActionEvade
            WhistleblowerClip.Hurt,          // ActionHurt
            WhistleblowerClip.GetUp,         // ActionFall
            WhistleblowerClip.CrawlBackward, // ActionCrawl
            WhistleblowerClip.GetUp,         // ActionGetUp
            WhistleblowerClip.Stumble,       // ActionStumble
            WhistleblowerClip.Die,           // ActionDeath
        };

        // The shipped length of each slot's clip (docs/assets/40 "Clips"). ActionLength reads it
        // until the clips load, so every timing returns the same value with or without the bundle.
        private static readonly float[] ActionClipLengths =
        {
            0.8f,    // ActionPunchLeft
            0.8f,    // ActionPunchRight
            0.9f,    // ActionEvade
            0.55f,   // ActionHurt
            2f,      // ActionFall
            1f,      // ActionCrawl
            2f,      // ActionGetUp
            1.2f,    // ActionStumble
            5f / 3f, // ActionDeath
        };

        // Either knockdown direction plays this chain; held here so a knockdown never allocates.
        private static readonly int[] KnockdownSequence = { ActionFall, ActionCrawl, ActionGetUp };

        // Footfalls as fractions of the cycle, from the PlayFootstepLocal events in vanilla's
        // Walk.anim (0.0833 s and 0.5833 s of 1.000 s) and Sprint.anim (0.0333, 0.4, 0.7333 and
        // 1.0667 s of 1.3167 s). The baked clips carry no AnimationEvents, so the driver raises
        // the footstep itself.
        private static readonly float[] WalkFootfallPhases = { 0.0833f, 0.5833f };
        private static readonly float[] RunFootfallPhases = { 0.0253f, 0.3038f, 0.5570f, 0.8101f };

        // #1702 S14: the deleted boxing shuffle states stepped at intensity 0.45 during a cornered
        // in-range burst, and every footstep feeds the AI's audible-noise path. V6 has no shuffle
        // clip, so a moving Guard keeps that noise on a timed cadence instead: the old marks 0.04
        // and 0.54 of a 0.62 s cycle (the ~1.0 s boxing cycle at rate 1.45 and stride ~1.12).
        // A stationary Guard and Idle emit none.
        private const float GuardShuffleFootstepCycle = 0.62f;
        private const float GuardShuffleFootstepIntensity = 0.45f;
        private static readonly float[] GuardShuffleFootfallPhases = { 0.04f, 0.54f };

        private const float ActionFadeIn = 0.15f;
        private const float ActionFadeOut = 0.25f;
        // #983: the get-up rises out of a crouch. Cross-fading that into a standing idle in
        // 250 ms read as a half-kneel hitch on the way up, so it gets its own longer window
        // through FadeOutFor. #1702 S14: the V6 evade plays in 0.6 s and ends nearly standing.
        // The root push stops once the remaining time is inside the fade-out window, so 0.45 s
        // stopped it 0.15 s in and cancelled the side-step travel; it leaves in 0.25 s like the
        // other one-shots.
        private const float CrouchExitFadeOut = 0.45f;
        private const float ActionCrossFade = 0.22f;
        // The knockdown's poses lie furthest apart (guard to the reversed get-up, seat to crawl,
        // crawl to get-up), so the fall fades in from locomotion and each knockdown step
        // cross-fades in over these longer windows.
        private const float KnockdownFadeIn = 0.3f;
        private const float KnockdownStepCrossFade = 0.4f;
        // A death blends the action layer from the weight and rate of change it had when he
        // died to full weight over this window (DeathWeight), so a death in a fade (the
        // get-up's fade-out, a standing death from locomotion) turns without a jolt.
        private const float DeathBlendDuration = 0.45f;

        // Locomotion blend/selection tuning.
        private const float LocomotionBlendRate = 6f;
        private const float LocomotionMoveThreshold = 0.08f;
        private const float LocomotionMinDwell = 0.25f;
        private const float LocomotionIdleDemoteDelay = 0.15f;

        // Authored ground speed of each moving clip when played at its entry in
        // LocomotionPlaybackRates, in metres per second. The active moving clip's
        // playable speed is scaled by actualSpeed / reference so the feet track the
        // NavMeshAgent instead of floating. Only Walk and Run are stride-scaled. Both are the
        // stance-foot speed tests/WhistleblowerDriverChecks R7 measured at root scale 1.576:
        // Walk 1.508 m/s, and Sprint 10.265 m/s, which is the vanilla player's sprint.
        internal const float WalkReferenceSpeed = 1.5f;
        internal const float RunReferenceSpeed = 10.27f;
        private const float StrideScaleMin = 0.6f;
        private const float StrideScaleMax = 1.6f;
        private const float StrideScaleRate = 3f;
        // Transform scale of the prefab the reference speeds above are expressed at
        // (WhistleblowerEnemyRegistry.VanillaVisualScale). Root motion is off, so visual foot
        // travel scales with the model transform while the NavMeshAgent's world speed does
        // not: a different scale needs its references rescaled to match.
        private const float StrideReferenceModelScale = 1.576f;

        // WhistleblowerEnemyAI scales its punch impact delay by this, so the punch
        // entries in ActionPlaybackRates must stay expressed through the const.
        internal const float PunchPlaybackRate = 1f;

        // #765: closing on a target in the cornered state is a walk, not a burst held in the
        // guard. Ground speed at or above this (moving forward) selects the walk cycle.
        internal const float AdvanceLocomotionSpeed = 1.7f;
        // Round 2: the advance jogs now; above this the run cycle carries it, since the
        // walk would hit StrideScaleMax and skate.
        internal const float AdvanceRunSpeed = 3f;

        // #765: root motion is off, so the travel a one-shot carries (the evade's side-step,
        // the fall) moves the hips away from the root, and the fade back to locomotion snaps
        // them home again. The driver measures that hip travel in the root frame every frame,
        // holds the hips at their pre-action offset, and hands the travel to the owner as
        // RootDisplacement so the enemy actually moves where the clip says he moved. Once the
        // action is over the hold eases off over this window so the locomotion pose takes over
        // without a hop. #983: 0.2 s was shorter than the crouch-exit blend that produces the
        // offset it has to unwind.
        private const float DisplacementReleaseDuration = 0.5f;

        // The crawl loops, so the chain plays whole cycles and ends on the phase it started on:
        // four 1.000 s CrawlBackward cycles at rate 2 (docs/assets/40).
        private const int KnockdownCrawlCycles = 4;

        // GetUp clip time of the seated pose the fall stops on, the GetUp pose closest to the
        // crawl at CrawlStartPhase.
        private const float FallSeatTime = 0.20f;
        // CrawlBackward clip time the crawl starts from, the crawl phase closest to FallSeatTime.
        private const float CrawlStartPhase = 0.15f;
        // Seconds the fall takes from standing down to FallSeatTime.
        private const float FallDuration = 5f / 3f;
        // GetUp clip span holding the clip's fastest move, the right knee dropping to the floor
        // as he rolls from sitting onto it. A GetUp playing backward crosses it at KneeDropRate
        // and the rest of the clip at the rate that keeps the fall on FallDuration
        // (ReversedGetUpSpeed).
        private const float KneeDropStart = 0.9f;
        private const float KneeDropEnd = 1.3f;
        private const float KneeDropRate = 0.8f;

        // An ActionStartTimes or ActionStopTimes entry for the clip's edge in the direction of
        // play: a forward action runs from 0 to the clip's end, a reversed one from the end to 0.
        private const float ClipEdge = -1f;
        // How far short of its clip's end a held clip stops: a looping clip sampled at its
        // length shows its first frame.
        private const float LastFrameMargin = 0.02f;

        // Playback multipliers applied to the clip playables; a negative rate plays the clip
        // backward. Every weight-timing duration goes through ActionDuration, so the blend
        // windows match what the graph actually plays.
        private static readonly float[] LocomotionPlaybackRates =
        {
            1f, // LocomotionIdle
            1f, // LocomotionGuard
            1f, // LocomotionWalk
            1f, // LocomotionRun
        };

        private static readonly float[] ActionPlaybackRates =
        {
            PunchPlaybackRate, // ActionPunchLeft
            PunchPlaybackRate, // ActionPunchRight
            // Movement is locked for the whole evade (EvadeDuration), so the rate is what
            // decides how long discovery pins him: the 0.900 s clip plays in 0.600 s.
            1.5f,              // ActionEvade
            1f,                // ActionHurt
            // Backward; ReversedGetUpSpeed sets the speed from the clip time.
            -1f,               // ActionFall
            // The stance feet then travel at the AI's 0.72 m/s crawl speed.
            2f,                // ActionCrawl
            1f,                // ActionGetUp
            1.15f,             // ActionStumble
            1f,                // ActionDeath
        };

        // Clip time each action starts from.
        private static readonly float[] ActionStartTimes =
        {
            ClipEdge,        // ActionPunchLeft
            ClipEdge,        // ActionPunchRight
            ClipEdge,        // ActionEvade
            ClipEdge,        // ActionHurt
            ClipEdge,        // ActionFall
            CrawlStartPhase, // ActionCrawl
            ClipEdge,        // ActionGetUp
            ClipEdge,        // ActionStumble
            ClipEdge,        // ActionDeath
        };

        // Clip time each action stops on. The crawl loops and stops KnockdownCrawlCycles whole
        // cycles after its start instead (ActionStopTime).
        private static readonly float[] ActionStopTimes =
        {
            ClipEdge,     // ActionPunchLeft
            ClipEdge,     // ActionPunchRight
            ClipEdge,     // ActionEvade
            ClipEdge,     // ActionHurt
            FallSeatTime, // ActionFall
            ClipEdge,     // ActionCrawl
            ClipEdge,     // ActionGetUp
            ClipEdge,     // ActionStumble
            ClipEdge,     // ActionDeath
        };

        private static bool _graphBindLogged;

        private Animator _animator;
        private RuntimeAnimatorController _savedController;
        private PlayableGraph _graph;
        private AnimationMixerPlayable _rootMixer;
        private AnimationMixerPlayable _locomotionMixer;
        private AnimationMixerPlayable _actionMixer;
        private AnimationClipPlayable[] _actionPlayables = Array.Empty<AnimationClipPlayable>();
        private AnimationClipPlayable[] _locomotionPlayables = Array.Empty<AnimationClipPlayable>();
        private int _activeLocomotion = -1;
        private int _activeAction = -1;
        private int _previousAction = -1;
        private float _actionSwitchedAt;
        private int[] _actionSequence = Array.Empty<int>();
        private int _sequenceCursor;
        private float _actionStartedAt;
        // The action layer's root-mixer weight when the playing action or the death started;
        // the action's fade-in (ActionWeight) or the death's blend (DeathWeight) starts here.
        private float _actionFadeFrom;
        // How fast the action layer's weight was changing, per second, when he died; the
        // death's blend carries it on (DeathWeight).
        private float _deathFadeSlope;
        private float _actionDuration;
        private float _lastLocomotionPhase;
        // Elapsed time in the guard shuffle cycle. It restarts when Guard is entered and holds
        // across a footstep-gate dip, as the boxing clips' time did.
        private float _guardShuffleTime;
        private float _movementSpeed;
        private float[] _locomotionWeights = Array.Empty<float>();
        private float _locomotionSelectedAt;
        private float _idleCandidateSince = -1f;
        private WhistleblowerAnimationMode _lastMode;
        private bool _hasMode;
        private int _strideLocomotion = -1;
        private float _strideScale = 1f;
        private float _strideModelScale = 1f;
        private bool _deathLocked;
        // The slot and clip time the death parks on. Kept with the death lock across a graph
        // rebuild so RestoreDeathPose shows the pose he died in.
        private int _deathParkAction = -1;
        private float _deathParkTime;
        private bool _ready;

        private Transform _hips;
        private bool _displacementTracking;
        private bool _displacementPushing;
        private Vector3 _displacementBaseline;
        // #983: the hold offset inherited from the sequence steps that already finished.
        // The baseline re-bases per step so each clip measures its own travel, but the
        // root was already pushed by the earlier steps' travel, so the hold has to keep
        // carrying it - dropping it at a boundary would lurch him forward by the fall.
        private Vector3 _displacementCarry;
        private Vector3 _displacementApplied;
        private Vector3 _lastRawHipOffset;
        private float _displacementReleaseStartedAt = -1f;

        internal event Action<float> Footstep;

        /// <summary>World-space hip travel baked into the playing one-shot, reported per
        /// frame so the owner can move the root along with it. Only raised for actions
        /// that are meant to carry him (evade, stumble, hit staggers, fall, get up).</summary>
        internal event Action<Vector3> RootDisplacement;

        internal bool IsReady => _ready && _graph.IsValid();
        internal bool IsKnockdownPlaying =>
            IsReady
            && _actionSequence.Length > 0
            && !_deathLocked;
        internal bool IsCrawling => IsKnockdownPlaying && _activeAction == ActionCrawl;
        internal float StumbleDuration => ActionDuration(ActionStumble);
        /// <summary>How long the evade one-shot actually plays. The owner locks movement for
        /// exactly this, so the combat ladder cannot drive the agent and the stride scaler
        /// underneath a crouched body.</summary>
        internal float EvadeDuration => ActionDuration(ActionEvade);

        // Diagnostics surface for the clip fixture: the state tables and what the graph bound.
        internal static string LocomotionStateName(int slot) => LocomotionStateNames[slot];
        internal static string ActionStateName(int slot) => ActionStateNames[slot];
        internal static WhistleblowerClip LocomotionStateClip(int slot) => LocomotionStateClips[slot];
        internal static WhistleblowerClip ActionStateClip(int slot) => ActionStateClips[slot];
        internal AnimationClip BoundLocomotionClip(int slot) => BoundClip(_locomotionPlayables, slot);
        internal AnimationClip BoundActionClip(int slot) => BoundClip(_actionPlayables, slot);
        internal int ActiveLocomotionState => _activeLocomotion;
        internal int ActiveActionState => _activeAction;

        private AnimationClip BoundClip(AnimationClipPlayable[] playables, int slot)
        {
            return IsReady && slot >= 0 && slot < playables.Length && playables[slot].IsValid()
                ? playables[slot].GetAnimationClip()
                : null;
        }

        internal void Configure(Animator animator)
        {
            if (animator != null)
                _animator = animator;

            EnsureGraph();
        }

        internal float PunchDuration(bool left)
        {
            return ActionDuration(left ? ActionPunchLeft : ActionPunchRight);
        }

        internal float PunchContactDelay(bool left)
        {
            // #1023, #1702 S14: contact is the sample with the punching hand furthest ahead of
            // the hips, frame 13 of PunchLeft and frame 11 of PunchRight (docs/assets/40).
            // Re-audit on clip replacement.
            float length = ActionLength(left ? ActionPunchLeft : ActionPunchRight);
            return WhistleblowerFugitivePolicy.PunchContactTime(left, length, PunchPlaybackRate);
        }

        internal void SetMovement(
            float normalizedSpeed,
            Vector3 worldVelocity,
            WhistleblowerAnimationMode mode,
            bool dead)
        {
            if (!EnsureGraph())
                return;

            if (dead && !_deathLocked)
                ApplyAction(WhistleblowerAnimationAction.Death);

            _movementSpeed = normalizedSpeed;
            float delta = Mathf.Max(Time.deltaTime, 0.001f);
            int locomotion = ChooseLocomotion(normalizedSpeed, worldVelocity, mode, dead);
            if (_activeLocomotion != locomotion)
            {
                // The stored phase belongs to the outgoing clip. Comparing it against
                // the incoming clip's phase can cross a footfall mark that neither
                // clip actually played, firing a footstep on the switch frame.
                _lastLocomotionPhase = -1f;
                _guardShuffleTime = 0f;
                _activeLocomotion = locomotion;
            }

            float blendRate = LocomotionBlendRate * delta;
            float sum = 0f;
            for (int i = 0; i < LocomotionStateCount; i++)
            {
                float target = i == _activeLocomotion ? 1f : 0f;
                float weight = Mathf.MoveTowards(_locomotionMixer.GetInputWeight(i), target, blendRate);
                _locomotionWeights[i] = weight;
                sum += weight;
            }

            // AnimationMixerPlayable does not normalize its inputs. Retargeting a
            // blend mid-transition leaves the weights summing to less than one,
            // which bleeds the bind pose in and reads as a one-frame teleport.
            float scale = sum > 0.0001f && Mathf.Abs(sum - 1f) > 0.0001f ? 1f / sum : 1f;
            for (int i = 0; i < LocomotionStateCount; i++)
                _locomotionMixer.SetInputWeight(i, _locomotionWeights[i] * scale);

            UpdateStride(worldVelocity.magnitude, delta);
        }

        // Only the active moving clip is stride-scaled; the outgoing one returns to
        // its authored rate so a fading clip never drifts further out of phase.
        private void UpdateStride(float actualSpeed, float delta)
        {
            if (_strideLocomotion != _activeLocomotion)
            {
                RestoreLocomotionRate(_strideLocomotion);
                _strideLocomotion = _activeLocomotion;
                _strideScale = 1f;
                RestoreLocomotionRate(_activeLocomotion);
            }

            float reference = LocomotionReferenceSpeed(_activeLocomotion) * _strideModelScale;
            if (reference <= 0f
                || _activeLocomotion < 0
                || _activeLocomotion >= _locomotionPlayables.Length
                || !_locomotionPlayables[_activeLocomotion].IsValid())
                return;

            float target = Mathf.Clamp(actualSpeed / reference, StrideScaleMin, StrideScaleMax);
            _strideScale = Mathf.MoveTowards(_strideScale, target, StrideScaleRate * delta);
            _locomotionPlayables[_activeLocomotion].SetSpeed(
                LocomotionPlaybackRate(_activeLocomotion) * _strideScale);
        }

        private void RestoreLocomotionRate(int index)
        {
            if (index < 0 || index >= _locomotionPlayables.Length || !_locomotionPlayables[index].IsValid())
                return;

            _locomotionPlayables[index].SetSpeed(LocomotionPlaybackRate(index));
        }

        // A model authored at a different transform scale covers proportionally more
        // or less ground per cycle, so the measured references are rescaled to it
        // once per graph build. An unreadable or absurd scale falls back to the
        // baseline rather than driving the playback rate to an extreme.
        internal void RefreshStrideModelScale()
        {
            float scale = _animator != null ? Mathf.Abs(_animator.transform.lossyScale.y) : 0f;
            _strideModelScale = scale > 0.01f && scale < 100f
                ? scale / StrideReferenceModelScale
                : 1f;
        }

        private static float LocomotionReferenceSpeed(int locomotion)
        {
            switch (locomotion)
            {
                case LocomotionWalk:
                    return WalkReferenceSpeed;
                case LocomotionRun:
                    return RunReferenceSpeed;
                default:
                    return 0f;
            }
        }

        private static bool IsIdleLocomotion(int locomotion)
        {
            return locomotion == LocomotionIdle || locomotion == LocomotionGuard;
        }

        internal void ApplyAction(WhistleblowerAnimationAction action)
        {
            if (!EnsureGraph())
                return;

            switch (action)
            {
                case WhistleblowerAnimationAction.PunchLeft:
                    PlaySingle(ActionPunchLeft);
                    break;
                case WhistleblowerAnimationAction.PunchRight:
                    PlaySingle(ActionPunchRight);
                    break;
                case WhistleblowerAnimationAction.Evade:
                case WhistleblowerAnimationAction.StepBack:
                // WindUp: the duck before he throws his own grenade.
                case WhistleblowerAnimationAction.WindUp:
                    // The Evade clip is a flinch, duck and side-step, so it carries the
                    // step-back too.
                    PlaySingle(ActionEvade);
                    break;
                case WhistleblowerAnimationAction.HeadHit:
                case WhistleblowerAnimationAction.BodyHit:
                case WhistleblowerAnimationAction.RibHit:
                    PlaySingle(ActionHurt);
                    break;
                case WhistleblowerAnimationAction.KnockdownFront:
                case WhistleblowerAnimationAction.KnockdownBack:
                    // The hit direction stays a distinct event, but both directions play the
                    // one fall, crawl and get-up chain.
                    PlaySequence(KnockdownSequence);
                    break;
                case WhistleblowerAnimationAction.Stumble:
                    PlaySingle(ActionStumble);
                    break;
                case WhistleblowerAnimationAction.Death:
                    PlayDeath();
                    break;
            }
        }

        // The server-side knockdown timeline reads ActionDuration, the same durations the
        // knockdown sequence plays, so the AI's crawl window and recovery follow the chain.
        internal static float KnockdownDuration(bool hitFromFront)
        {
            return CrawlEndTime(hitFromFront) + ActionDuration(ActionGetUp);
        }

        internal static float CrawlStartTime(bool hitFromFront)
        {
            _ = hitFromFront;
            return ActionDuration(ActionFall);
        }

        internal static float CrawlEndTime(bool hitFromFront)
        {
            return CrawlStartTime(hitFromFront) + ActionDuration(ActionCrawl);
        }

        // How long an action plays: the clip time between its start and stop over the
        // magnitude of its rate. The fall's speed follows the clip time; it takes FallDuration.
        private static float ActionDuration(int action)
        {
            if (action == ActionFall)
                return FallDuration;

            return Mathf.Abs(ActionStopTime(action) - ActionStartTime(action))
                / Mathf.Abs(ActionPlaybackRate(action));
        }

        private static float ActionStartTime(int action)
        {
            float start = ActionStartTimes[action];
            return start != ClipEdge ? start : ActionPlaybackRate(action) < 0f ? ActionLength(action) : 0f;
        }

        private static float ActionStopTime(int action)
        {
            if (action == ActionCrawl)
                return ActionStartTime(action) + KnockdownCrawlCycles * ActionLength(action);

            float stop = ActionStopTimes[action];
            return stop != ClipEdge ? stop : ActionPlaybackRate(action) < 0f ? 0f : ActionLength(action);
        }

        // #983: the blend window back to locomotion is per action. Everything that ends on
        // its feet can leave in 0.25 s; a crouch has further to travel. UpdateActionWeights
        // and the displacement push-off both read this, so the window the pose blends over
        // is the same one the root hold stops pushing through.
        private static float FadeOutFor(int action)
        {
            switch (action)
            {
                case ActionGetUp:
                    return CrouchExitFadeOut;
                default:
                    return ActionFadeOut;
            }
        }

        private static float FadeInFor(int action)
        {
            return action == ActionFall ? KnockdownFadeIn : ActionFadeIn;
        }

        private static float CrossFadeFor(int action)
        {
            switch (action)
            {
                case ActionFall:
                case ActionCrawl:
                case ActionGetUp:
                    return KnockdownStepCrossFade;
                default:
                    return ActionCrossFade;
            }
        }

        private static float ActionPlaybackRate(int index)
        {
            return index >= 0 && index < ActionPlaybackRates.Length
                ? ActionPlaybackRates[index]
                : 1f;
        }

        // The speed of a GetUp clip playing backward at the clip time: KneeDropRate across the
        // knee drop, and elsewhere the rate that brings the fall from the clip's end down to
        // FallSeatTime in FallDuration.
        private static float ReversedGetUpSpeed(double clipTime)
        {
            const float kneeDrop = KneeDropEnd - KneeDropStart;
            if (clipTime > KneeDropStart && clipTime <= KneeDropEnd)
                return -KneeDropRate;
            return -(ActionLength(ActionFall) - FallSeatTime - kneeDrop) / (FallDuration - kneeDrop / KneeDropRate);
        }

        private static float LocomotionPlaybackRate(int index)
        {
            return index >= 0 && index < LocomotionPlaybackRates.Length
                ? LocomotionPlaybackRates[index]
                : 1f;
        }

        private void Awake()
        {
            ResolveAnimator();
            EnsureGraph();
        }

        private void OnEnable()
        {
            ResolveAnimator();
            EnsureGraph();
        }

        // No action slot but the crawl ever wraps its looping clip (Hurt, whose last frame is not
        // its first; the crawl's cycles are meant to loop). Before the graph advances this frame,
        // such a slot that would pass its clip's end holds just short of it, whether it plays,
        // cross-fades out under a knockdown step, another action or a death, or fades back to
        // locomotion. A restart of the playing slot keeps the hold; StartAction after any other
        // action, or none, plays it from its start.
        private void Update()
        {
            if (!IsReady)
                return;

            for (int i = 0; i < _actionPlayables.Length; i++)
            {
                AnimationClipPlayable playable = _actionPlayables[i];
                if (i == ActionCrawl || !playable.IsValid() || playable.GetSpeed() <= 0d)
                    continue;

                AnimationClip clip = playable.GetAnimationClip();
                double hold = clip.length - LastFrameMargin;
                if (!clip.isLooping || playable.GetTime() + playable.GetSpeed() * Time.deltaTime < hold)
                    continue;

                playable.SetTime(hold);
                playable.SetSpeed(0);
            }
        }

        private void LateUpdate()
        {
            UpdateActionWeights();
            ApplyDisplacementCompensation();
            UpdateFootsteps();
        }

        private static bool ActionPushesRoot(int action)
        {
            switch (action)
            {
                case ActionEvade:
                case ActionHurt:
                case ActionFall:
                case ActionGetUp:
                case ActionStumble:
                    return true;
                default:
                    // Punches stay planted, the crawl is already moved by the agent, and
                    // the death pose settles where he stood.
                    return false;
            }
        }

        // Round 2: measured in the frame the tracking started in, not the live root
        // rotation. FaceTarget spins the root during evades and staggers, and a pure
        // turn used to read as hip travel and shove him sideways.
        private Quaternion _displacementFrame = Quaternion.identity;

        private Vector3 MeasureHipOffset()
        {
            Quaternion frame = _displacementTracking ? _displacementFrame : transform.rotation;
            Vector3 offset = Quaternion.Inverse(frame) * (_hips.position - transform.position);
            offset.y = 0f;
            return offset;
        }

        private void BeginDisplacementTracking(int action)
        {
            if (_hips == null)
                return;

            if (!_displacementTracking)
            {
                // The animator has not evaluated this action yet, so the last raw
                // offset is the pre-action pose: that is the offset to hold.
                _displacementFrame = transform.rotation;
                _displacementBaseline = _lastRawHipOffset;
                _displacementCarry = Vector3.zero;
                _displacementApplied = Vector3.zero;
                _displacementTracking = true;
            }
            else
            {
                // A sequence step or an interrupting one-shot. #983: the baseline re-bases
                // to the pose the outgoing clip actually ended on, so the release at the end
                // of a ~7 s chain unwinds the get-up's own travel rather than seven seconds
                // of stale pre-fall offset, and the push measures increments from here
                // instead of re-applying travel the previous action already handed over.
                // What the earlier steps are still holding moves into the carry, which keeps
                // the compensation continuous across the boundary frame.
                _displacementCarry += _lastRawHipOffset - _displacementBaseline;
                _displacementBaseline = _lastRawHipOffset;
                _displacementApplied = Vector3.zero;
            }

            _displacementReleaseStartedAt = -1f;
            _displacementPushing = ActionPushesRoot(action);
        }

        private void EndDisplacementTracking()
        {
            _displacementTracking = false;
            _displacementPushing = false;
            _displacementReleaseStartedAt = -1f;
            _displacementApplied = Vector3.zero;
            _displacementCarry = Vector3.zero;
        }

        private void ApplyDisplacementCompensation()
        {
            if (!IsReady || _hips == null)
                return;

            Vector3 raw = MeasureHipOffset();
            _lastRawHipOffset = raw;
            if (!_displacementTracking)
                return;

            Vector3 delta = raw - _displacementBaseline;
            float hold = 1f;
            if (_activeAction < 0)
            {
                _displacementPushing = false;
                if (_displacementReleaseStartedAt < 0f)
                    _displacementReleaseStartedAt = Time.time;
                float t = (Time.time - _displacementReleaseStartedAt) / DisplacementReleaseDuration;
                if (t >= 1f)
                {
                    EndDisplacementTracking();
                    return;
                }

                hold = 1f - t;
            }
            else if (_displacementPushing && !_deathLocked)
            {
                // The fade-out blends the hips back toward the locomotion pose; pushing
                // through it would drag the root back with them.
                bool hasFollowingAction = _actionSequence.Length > 0
                    && _sequenceCursor + 1 < _actionSequence.Length;
                float remaining = _actionDuration - (Time.time - _actionStartedAt);
                if (!hasFollowingAction && remaining <= FadeOutFor(_activeAction))
                    _displacementPushing = false;
            }

            if (_displacementPushing)
            {
                if (_previousAction >= 0)
                {
                    // A cross-fade between two clips with different baked offsets (the
                    // crawl into the get-up, a hit landing mid-evade) is not travel: the
                    // hold keeps it invisible, and the push re-bases so it never becomes one.
                    _displacementApplied = delta;
                }
                else
                {
                    Vector3 step = delta - _displacementApplied;
                    _displacementApplied = delta;
                    if (step.sqrMagnitude > 1e-8f)
                        RootDisplacement?.Invoke(_displacementFrame * step);
                }
            }

            // The hold is the whole offset the chain has accumulated, not just this step's.
            Vector3 worldDelta = _displacementFrame * (delta + _displacementCarry);
            if (worldDelta.sqrMagnitude > 1e-10f)
                _hips.position -= worldDelta * hold;
        }

        private void UpdateFootsteps()
        {
            if (!IsReady || _deathLocked || Footstep == null)
                return;

            // The gates here are animation-local: no locomotion intensity, effectively no
            // movement, the action layer (fall, crawl, get-up, staggers) holding the root, or
            // the picked locomotion clip barely blended in. #984: they stay exactly as they
            // are, and WhistleblowerEnemyAI.OnDriverFootstep adds the one thing they cannot
            // see — the replicated knockdown state, which outlives the blend back down under
            // 0.5 while he is still on the floor. A Guard only steps while it moves.
            bool guardShuffle = _activeLocomotion == LocomotionGuard;
            float intensity = FootstepIntensity(_activeLocomotion);
            if (intensity <= 0f
                || _movementSpeed < 0.06f
                || (guardShuffle && _movementSpeed <= LocomotionMoveThreshold)
                || _rootMixer.GetInputWeight(1) > 0.5f
                || _locomotionMixer.GetInputWeight(_activeLocomotion) < 0.35f)
            {
                // Only the phase clears: the guard cycle holds across a dip, as the boxing
                // clips' time did, so a burst that pauses resumes its cadence.
                _lastLocomotionPhase = -1f;
                return;
            }

            float phase;
            if (guardShuffle)
            {
                _guardShuffleTime = (_guardShuffleTime + Time.deltaTime) % GuardShuffleFootstepCycle;
                phase = _guardShuffleTime / GuardShuffleFootstepCycle;
            }
            else
            {
                AnimationClipPlayable playable = _locomotionPlayables[_activeLocomotion];
                AnimationClip clip = playable.IsValid() ? playable.GetAnimationClip() : null;
                if (clip == null || clip.length <= 0.05f)
                    return;

                phase = (float)(playable.GetTime() % clip.length) / clip.length;
            }

            if (_lastLocomotionPhase >= 0f
                && PhaseCrossedFootfall(FootfallPhases(_activeLocomotion), _lastLocomotionPhase, phase))
                Footstep(intensity);
            _lastLocomotionPhase = phase;
        }

        private static float[] FootfallPhases(int locomotion)
        {
            switch (locomotion)
            {
                case LocomotionWalk:
                    return WalkFootfallPhases;
                case LocomotionRun:
                    return RunFootfallPhases;
                case LocomotionGuard:
                    return GuardShuffleFootfallPhases;
                default:
                    return Array.Empty<float>();
            }
        }

        private static bool PhaseCrossedFootfall(float[] phases, float previous, float current)
        {
            for (int i = 0; i < phases.Length; i++)
            {
                if (PhaseCrossed(previous, current, phases[i]))
                    return true;
            }

            return false;
        }

        private static bool PhaseCrossed(float previous, float current, float mark)
        {
            if (previous <= current)
                return previous < mark && current >= mark;
            return previous < mark || current >= mark;
        }

        // #984: walk and run are the anchors WhistleblowerEnemyAI.FootstepVolume maps onto
        // vanilla's 0.6 walk / 0.9 sprint pair (WalkFootstepIntensity / RunFootstepIntensity
        // there); the guard shuffle's 0.45 clamps to the walking volume. Changing them changes
        // footstep loudness too.
        private static float FootstepIntensity(int locomotion)
        {
            switch (locomotion)
            {
                case LocomotionRun:
                    return 1f;
                case LocomotionWalk:
                    return 0.62f;
                case LocomotionGuard:
                    return GuardShuffleFootstepIntensity;
                default:
                    return 0f;
            }
        }

        private void OnDisable()
        {
            DestroyGraph();
        }

        private void OnDestroy()
        {
            DestroyGraph();
        }

        private bool EnsureGraph()
        {
            if (IsReady)
                return true;

            ResolveAnimator();
            if (_animator == null || !WhistleblowerVisualAssets.Ready)
                return false;
            if (!gameObject.scene.IsValid())
                return false;

            DestroyGraph();

            if (_savedController == null)
                _savedController = _animator.runtimeAnimatorController;
            _animator.runtimeAnimatorController = null;
            _animator.applyRootMotion = false;
            _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            _animator.enabled = true;

            _graph = PlayableGraph.Create("WhistleblowerAnimationDriver");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);

            _rootMixer = AnimationMixerPlayable.Create(_graph, 2);
            _locomotionMixer = AnimationMixerPlayable.Create(_graph, LocomotionStateCount);
            _actionMixer = AnimationMixerPlayable.Create(_graph, ActionStateCount);

            // Locomotion playables are never restarted, so their rate is applied once
            // here. Action playables get theirs on every StartAction instead.
            _locomotionWeights = new float[LocomotionStateCount];
            _locomotionPlayables = new AnimationClipPlayable[LocomotionStateCount];
            for (int i = 0; i < LocomotionStateCount; i++)
            {
                _locomotionPlayables[i] = ConnectClip(
                    _locomotionMixer, i, WhistleblowerVisualAssets.Clip(LocomotionStateClips[i]));
                _locomotionPlayables[i].SetSpeed(LocomotionPlaybackRate(i));
            }

            _actionPlayables = new AnimationClipPlayable[ActionStateCount];
            for (int i = 0; i < ActionStateCount; i++)
                _actionPlayables[i] = ConnectClip(_actionMixer, i, ActionClip(i));

            _graph.Connect(_locomotionMixer, 0, _rootMixer, 0);
            _graph.Connect(_actionMixer, 0, _rootMixer, 1);
            _rootMixer.SetInputWeight(0, 1f);
            _rootMixer.SetInputWeight(1, 0f);
            _activeLocomotion = LocomotionIdle;
            _locomotionSelectedAt = Time.time;
            _idleCandidateSince = -1f;
            _hasMode = false;
            _strideLocomotion = _activeLocomotion;
            _strideScale = 1f;
            RefreshStrideModelScale();
            for (int i = 0; i < LocomotionStateCount; i++)
                _locomotionMixer.SetInputWeight(i, i == _activeLocomotion ? 1f : 0f);
            ClearActionWeights();

            var output = AnimationPlayableOutput.Create(_graph, "WhistleblowerAnimationOutput", _animator);
            output.SetSourcePlayable(_rootMixer);
            _graph.Play();
            _ready = true;

            if (!_graphBindLogged)
            {
                _graphBindLogged = true;
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Whistleblower animation graph bound {LocomotionStateCount + ActionStateCount} states " +
                    $"({LocomotionStateCount} locomotion, {ActionStateCount} action) from {WhistleblowerVisualAssets.FileName}.");
            }

            _hips = _animator.isHuman ? _animator.GetBoneTransform(HumanBodyBones.Hips) : null;
            EndDisplacementTracking();
            _lastRawHipOffset = _hips != null ? MeasureHipOffset() : Vector3.zero;
            RestoreDeathPose();
            return true;
        }

        // DestroyGraph keeps the death lock, so a rebuilt graph comes back holding the pose he
        // died in instead of standing the corpse up in an idle: the slot and clip time the
        // death parks on, at full weight; nothing replays.
        private void RestoreDeathPose()
        {
            if (!_deathLocked
                || _deathParkAction < 0
                || _deathParkAction >= _actionPlayables.Length
                || !_actionPlayables[_deathParkAction].IsValid())
                return;

            _previousAction = -1;
            _activeAction = _deathParkAction;
            _actionSwitchedAt = Time.time;
            _actionStartedAt = Time.time;
            _actionFadeFrom = 1f;
            _deathFadeSlope = 0f;
            _actionDuration = 999f;

            AnimationClipPlayable playable = _actionPlayables[_deathParkAction];
            playable.SetDone(false);
            playable.SetTime(_deathParkTime);
            playable.SetSpeed(0f);
            playable.Play();
            UpdateActionWeights(force: true);
        }

        private AnimationClipPlayable ConnectClip(AnimationMixerPlayable mixer, int input, AnimationClip clip)
        {
            var playable = AnimationClipPlayable.Create(_graph, clip);
            playable.SetApplyFootIK(false);
            playable.SetApplyPlayableIK(false);
            // A finite duration marks the playable done (and pauses it) after one pass,
            // freezing looping locomotion mid-cycle and making one-shots unplayable a
            // second time. Looping comes from the clip's import settings; one-shots are
            // faded out by weight, so the playables themselves must never expire.
            playable.SetDuration(double.MaxValue);
            playable.SetTime(0);
            playable.SetSpeed(1);

            _graph.Connect(playable, 0, mixer, input);
            mixer.SetInputWeight(input, 0f);
            return playable;
        }

        private int ChooseLocomotion(
            float normalizedSpeed,
            Vector3 worldVelocity,
            WhistleblowerAnimationMode mode,
            bool dead)
        {
            int desired = PickLocomotion(normalizedSpeed, worldVelocity, mode, dead);
            bool forced = dead || !_hasMode || mode != _lastMode || _activeLocomotion < 0;
            _lastMode = mode;
            _hasMode = true;

            if (forced)
            {
                _locomotionSelectedAt = Time.time;
                _idleCandidateSince = -1f;
                return desired;
            }

            if (desired == _activeLocomotion)
            {
                _idleCandidateSince = -1f;
                return desired;
            }

            // Dropping to an idle has to hold: a burst ending or a one-frame steering
            // stutter would otherwise flash idle in the middle of combat footwork.
            if (IsIdleLocomotion(desired) && !IsIdleLocomotion(_activeLocomotion))
            {
                if (_idleCandidateSince < 0f)
                    _idleCandidateSince = Time.time;
                if (Time.time - _idleCandidateSince < LocomotionIdleDemoteDelay)
                    return _activeLocomotion;
            }
            else
            {
                _idleCandidateSince = -1f;
            }

            if (Time.time - _locomotionSelectedAt < LocomotionMinDwell)
                return _activeLocomotion;

            _locomotionSelectedAt = Time.time;
            return desired;
        }

        private int PickLocomotion(
            float normalizedSpeed,
            Vector3 worldVelocity,
            WhistleblowerAnimationMode mode,
            bool dead)
        {
            // A dead body keeps the locomotion clip it had: the death's action layer covers it,
            // and a switch under the death's blend would jolt the pose.
            if (dead)
                return _activeLocomotion >= 0 ? _activeLocomotion : LocomotionIdle;

            switch (mode)
            {
                case WhistleblowerAnimationMode.Hiding:
                    // #765: he roams before discovery, so hiding has a walk.
                    return normalizedSpeed > LocomotionMoveThreshold ? LocomotionWalk : LocomotionIdle;
                case WhistleblowerAnimationMode.Custody:
                    // #963 S14 U1, decision 6: a man being marched out walks, and stands idle
                    // when his escort stops. Same branch as hiding on purpose; a bound-hands clip
                    // is a later, purely additive change (one locomotion slot, one clip).
                    return normalizedSpeed > LocomotionMoveThreshold ? LocomotionWalk : LocomotionIdle;
                case WhistleblowerAnimationMode.Escape:
                    return normalizedSpeed > LocomotionMoveThreshold ? LocomotionRun : LocomotionIdle;
                case WhistleblowerAnimationMode.LastStand:
                    if (normalizedSpeed <= LocomotionMoveThreshold)
                        return LocomotionGuard;
                    // The final stand closes at 5 m/s; a capped walk cycle cannot cover that
                    // distance without skating.
                    if (worldVelocity.magnitude >= AdvanceRunSpeed)
                        return LocomotionRun;
                    // A sidestep or backstep holds the guard.
                    return MovesForward(worldVelocity) ? LocomotionWalk : LocomotionGuard;
                case WhistleblowerAnimationMode.Cornered:
                    if (normalizedSpeed <= LocomotionMoveThreshold || worldVelocity.sqrMagnitude <= 0.01f)
                        return LocomotionGuard;

                    // An advance on the target is a walk, or a run once it is fast.
                    if (worldVelocity.magnitude >= AdvanceLocomotionSpeed && MovesForward(worldVelocity))
                        return worldVelocity.magnitude >= AdvanceRunSpeed ? LocomotionRun : LocomotionWalk;
                    // The vanilla rig has no shuffle clips, so every other in-range burst holds
                    // the guard.
                    return LocomotionGuard;
                default:
                    return LocomotionIdle;
            }
        }

        // Ground velocity within 60 degrees of his facing.
        private bool MovesForward(Vector3 worldVelocity)
        {
            return transform.InverseTransformDirection(worldVelocity.normalized).z > 0.5f;
        }

        private void PlaySingle(int action)
        {
            if (_deathLocked)
                return;
            if (IsKnockdownPlaying && action != ActionDeath)
                return;

            _actionSequence = Array.Empty<int>();
            _sequenceCursor = 0;
            StartAction(action, ActionDuration(action), lockAction: false);
        }

        private void PlaySequence(int[] actions)
        {
            if (_deathLocked || actions == null || actions.Length == 0)
                return;
            // Round 2: a second knockdown request while the chain plays restarted it from
            // the fall at full weight; the server never sends one, but nothing stopped it.
            if (IsKnockdownPlaying)
                return;

            _actionSequence = actions;
            _sequenceCursor = 0;
            StartSequenceAction();
        }

        // A late graph or a new observer joins the existing timeline. Both hit
        // directions use the same seated fall with the clips currently available.
        internal void ResumeKnockdown(float elapsed)
        {
            if (!IsReady || _deathLocked || IsKnockdownPlaying || elapsed >= KnockdownDuration(true))
                return;
            elapsed = Mathf.Max(0f, elapsed);
            _actionSequence = KnockdownSequence;
            _sequenceCursor = 0;
            while (elapsed >= ActionDuration(_actionSequence[_sequenceCursor]))
            {
                elapsed -= ActionDuration(_actionSequence[_sequenceCursor]);
                if (++_sequenceCursor == _actionSequence.Length)
                {
                    _actionSequence = Array.Empty<int>();
                    _sequenceCursor = 0;
                    return;
                }
            }
            StartSequenceAction();
            _actionStartedAt -= elapsed;
            var playable = _actionPlayables[_activeAction];
            if (_activeAction == ActionFall)
            {
                // The fall uses a different rate while his knees drop.
                float start = ActionStartTime(ActionFall);
                float rate = -ReversedGetUpSpeed(start);
                float before = (start - KneeDropEnd) / rate;
                float knee = (KneeDropEnd - KneeDropStart) / KneeDropRate;
                playable.SetTime(elapsed <= before ? start - elapsed * rate
                    : elapsed <= before + knee ? KneeDropEnd - (elapsed - before) * KneeDropRate
                    : KneeDropStart - (elapsed - before - knee) * rate);
            }
            else
                playable.SetTime(ActionStartTime(_activeAction) + elapsed * ActionPlaybackRate(_activeAction));
            UpdateActionWeights(force: true);
        }

        private void StartSequenceAction()
        {
            if (_sequenceCursor < 0 || _sequenceCursor >= _actionSequence.Length)
            {
                _actionSequence = Array.Empty<int>();
                _sequenceCursor = 0;
                _activeAction = -1;
                return;
            }

            int action = _actionSequence[_sequenceCursor];
            StartAction(action, ActionDuration(action), lockAction: false);
        }

        private void PlayDeath()
        {
            // He dies once: a second report (the dead flag and KillEnemy both send one) keeps
            // the pose he died in.
            if (_deathLocked)
                return;

            // The rate the action layer's weight is changing at now, for the death's blend.
            const float slopeProbe = 0.01f;
            _deathFadeSlope = 0f;
            if (_activeAction >= 0)
            {
                float elapsed = Time.time - _actionStartedAt;
                _deathFadeSlope = (ActionWeight(elapsed) - ActionWeight(elapsed - slopeProbe)) / slopeProbe;
            }

            bool knockdown = IsKnockdownPlaying && _activeAction >= 0;
            _actionSequence = Array.Empty<int>();
            _sequenceCursor = 0;

            // A death in the knockdown starts from the pose he is in instead of standing him up
            // into the Die clip. The crawl freezes; the fall and the get-up run their GetUp clip
            // backward under the fall's speed rule (ReversedGetUpSpeed) down onto his back, and
            // park on its first frame. The action layer blends to full weight from the weight it
            // shows now, so a death in the get-up's fade-out turns back from the blended pose.
            if (knockdown && _actionPlayables[_activeAction].IsValid())
            {
                AnimationClipPlayable playable = _actionPlayables[_activeAction];
                _deathLocked = true;
                _displacementPushing = false;
                _actionFadeFrom = _rootMixer.GetInputWeight(1);
                _actionStartedAt = Time.time;
                _deathParkAction = _activeAction;
                if (_activeAction == ActionCrawl)
                {
                    playable.SetSpeed(0);
                    _deathParkTime = (float)playable.GetTime();
                }
                else
                {
                    playable.SetSpeed(ReversedGetUpSpeed(playable.GetTime()));
                    _deathParkTime = 0f;
                }

                UpdateActionWeights(force: true);
                return;
            }

            StartAction(ActionDeath, 999f, lockAction: true);
            _deathParkAction = ActionDeath;
            _deathParkTime = Mathf.Max(0f, ActionLength(ActionDeath) - LastFrameMargin);
        }

        private void StartAction(int index, float duration, bool lockAction)
        {
            if (!EnsureGraph() || index < 0 || index >= _actionPlayables.Length)
                return;

            // A restart of the playing slot (the three hits all play Hurt) never cross-fades into
            // itself: the slot keeps its mixer weight, a cross-fade from another slot runs on, and
            // a looping clip keeps its time and rate (Hurt plays on, or holds its end; Update), so
            // only the action window starts again.
            bool restart = index == _activeAction;
            // A step that follows a full-weight action stays at full weight; anything else fades
            // in from the weight the action layer shows now.
            _actionFadeFrom = _rootMixer.GetInputWeight(1);
            if (!restart)
            {
                _previousAction = _activeAction;
                _actionSwitchedAt = Time.time;
            }

            _activeAction = index;
            _deathLocked = lockAction;
            _actionStartedAt = Time.time;
            _actionDuration = Mathf.Max(0.2f, duration);
            BeginDisplacementTracking(index);

            AnimationClipPlayable playable = _actionPlayables[index];
            if (playable.IsValid())
            {
                playable.SetDone(false);
                if (!restart || !playable.GetAnimationClip().isLooping)
                {
                    playable.SetTime(ActionStartTime(index));
                    // Re-setting the rate here also un-freezes a playable that was parked at speed 0.
                    playable.SetSpeed(ActionPlaybackRate(index));
                }

                playable.Play();
            }

            UpdateActionWeights(force: true);
        }

        private void UpdateActionWeights(bool force = false)
        {
            if (!IsReady)
                return;

            if (_activeAction < 0)
            {
                _rootMixer.SetInputWeight(0, 1f);
                _rootMixer.SetInputWeight(1, 0f);
                ClearActionWeights();
                return;
            }

            float elapsed = Mathf.Max(0f, Time.time - _actionStartedAt);
            if (!_deathLocked && !force && elapsed >= _actionDuration)
            {
                if (_actionSequence.Length > 0 && _sequenceCursor + 1 < _actionSequence.Length)
                {
                    // The finished step holds the pose it stopped on while the next one
                    // cross-fades in, instead of playing on past it.
                    AnimationClipPlayable finished = _actionPlayables[_activeAction];
                    if (finished.IsValid())
                    {
                        finished.SetTime(ActionStopTime(_activeAction));
                        finished.SetSpeed(0);
                    }

                    _sequenceCursor++;
                    StartSequenceAction();
                    return;
                }

                _actionSequence = Array.Empty<int>();
                _sequenceCursor = 0;
                _activeAction = -1;
                UpdateActionWeights(force: true);
                return;
            }

            // A GetUp clip playing backward follows the fall's speed rule; a death that runs it
            // parks on its first frame.
            AnimationClipPlayable playing = _actionPlayables[_activeAction];
            if (playing.IsValid() && playing.GetSpeed() < 0d)
            {
                if (_deathLocked && playing.GetTime() <= 0d)
                {
                    playing.SetTime(0);
                    playing.SetSpeed(0);
                }
                else
                {
                    playing.SetSpeed(ReversedGetUpSpeed(playing.GetTime()));
                }
            }

            float weight = _deathLocked ? DeathWeight(elapsed) : ActionWeight(elapsed);

            _rootMixer.SetInputWeight(0, 1f - weight);
            _rootMixer.SetInputWeight(1, weight);

            // Cross-fade inside the action mixer so sequence steps (fall -> crawl ->
            // get up) and interrupting one-shots blend instead of snapping.
            float crossFade = _previousAction >= 0
                ? Mathf.Clamp01((Time.time - _actionSwitchedAt) / CrossFadeFor(_activeAction))
                : 1f;
            for (int i = 0; i < _actionPlayables.Length; i++)
            {
                float target = 0f;
                if (i == _activeAction)
                    target = crossFade;
                else if (i == _previousAction)
                    target = 1f - crossFade;
                _actionMixer.SetInputWeight(i, target);
            }
            if (crossFade >= 1f)
                _previousAction = -1;
        }

        // The playing action's weight `elapsed` seconds in: it fades in from the weight the
        // action layer showed when it started and fades out at its end unless a sequence step
        // follows.
        private float ActionWeight(float elapsed)
        {
            float fadeIn = Mathf.Clamp01(_actionFadeFrom + elapsed / FadeInFor(_activeAction));
            bool hasFollowingAction = _actionSequence.Length > 0
                && _sequenceCursor + 1 < _actionSequence.Length;
            float fadeOut = hasFollowingAction
                ? 1f
                : Mathf.Clamp01((_actionDuration - elapsed) / FadeOutFor(_activeAction));
            return Mathf.Min(fadeIn, fadeOut);
        }

        // A death's weight `elapsed` seconds in: a cubic from the weight and slope the action
        // layer had when he died to full weight, level, at DeathBlendDuration. A death in a
        // fade-out dips on a little before it turns.
        private float DeathWeight(float elapsed)
        {
            float u = Mathf.Clamp01(elapsed / DeathBlendDuration);
            float u2 = u * u;
            float u3 = u2 * u;
            return Mathf.Clamp01((2f * u3 - 3f * u2 + 1f) * _actionFadeFrom
                + (u3 - 2f * u2 + u) * DeathBlendDuration * _deathFadeSlope
                + (3f * u2 - 2f * u3));
        }

        private void ClearActionWeights()
        {
            if (!_actionMixer.IsValid())
                return;

            for (int i = 0; i < ActionStateCount; i++)
                _actionMixer.SetInputWeight(i, 0f);
        }

        // The loader's clip for an action slot; null until WhistleblowerVisualAssets is Ready,
        // which is also the only state the graph is ever built in.
        private static AnimationClip ActionClip(int index)
        {
            return index >= 0 && index < ActionStateClips.Length
                ? WhistleblowerVisualAssets.Clip(ActionStateClips[index])
                : null;
        }

        // The length of an action slot's clip; its shipped length before the clips load.
        private static float ActionLength(int index)
        {
            AnimationClip clip = ActionClip(index);
            return clip != null && clip.length > 0.05f ? clip.length : ActionClipLengths[index];
        }

        private void ResolveAnimator()
        {
            if (_animator == null)
                _animator = GetComponentInChildren<Animator>(true);
        }

        private void DestroyGraph()
        {
            if (_graph.IsValid())
                _graph.Destroy();

            _ready = false;
            _activeLocomotion = -1;
            _activeAction = -1;
            _previousAction = -1;
            _lastLocomotionPhase = -1f;
            _guardShuffleTime = 0f;
            _actionSequence = Array.Empty<int>();
            _sequenceCursor = 0;
            // The death lock and its park slot and time stay: a graph rebuild after he died (a
            // disable/enable, a late Configure) restores the pose he died in (RestoreDeathPose)
            // instead of replaying a death that stands the corpse up.
            _idleCandidateSince = -1f;
            _hasMode = false;
            _strideLocomotion = -1;
            _strideScale = 1f;
            _strideModelScale = 1f;
            _hips = null;
            EndDisplacementTracking();
            _lastRawHipOffset = Vector3.zero;
            _locomotionWeights = Array.Empty<float>();
            _actionPlayables = Array.Empty<AnimationClipPlayable>();
            _locomotionPlayables = Array.Empty<AnimationClipPlayable>();

            if (_animator != null && _savedController != null && _animator.runtimeAnimatorController == null)
                _animator.runtimeAnimatorController = _savedController;
        }
    }
}
