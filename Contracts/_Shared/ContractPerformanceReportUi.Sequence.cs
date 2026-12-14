using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using RoundEndPath = Y4NGZCompany.Experience.UITheme.HudPrefabContract.RoundEndPath;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// What the performance report's sequence (<see cref="ContractPerformanceReportUi.RunReportSequence"/>)
    /// needs from the game: its frame time, its realtime and its reading of the endgame animator (the sequence keeps
    /// its report clock on those, <see cref="PerformanceReportClock"/>), its sounds and the XP
    /// hand-off. The game's host lives with the report; a test host records the calls and steps the sequence itself.
    /// </summary>
    internal interface IPerformanceReportSequenceHost
    {
        /// <summary>The frame's unscaled delta time; every fade, count-up, flicker and flash steps on it at <see cref="Speed"/>.</summary>
        float UnscaledDeltaTime { get; }

        /// <summary>Realtime now, in seconds. The intro timeout and the report clock's fallback run on it.</summary>
        float Realtime { get; }

        /// <summary>
        /// The report's speed for this run, 1 the stock speed, read once when the sequence starts. Every tween and the
        /// report clock's realtime fallback step at it, and below 1 the endgame clip plays at it
        /// (<see cref="EndgameStatsSpeedHold"/>); at 1 the endgame animator keeps the speed it has.
        /// </summary>
        float Speed { get; }

        // Hairline and Immersive show one summary after the crew, then the final grade.
        bool GroupedSummary { get; }

        /// <summary>
        /// This frame's reading of vanilla's EndgameStats clip for this report. The clip's time counts only
        /// once a stats trigger set after the report's epoch began has reached the animator
        /// (<see cref="EndgameStatsTriggerEpoch"/>); before that the animator still holds an earlier round's clip.
        /// </summary>
        EndgameStatsReading ReadEndgameStats();

        /// <summary>A round's report opens: the XP presentation is held and the control tips hide. Never for a preview.</summary>
        void OpenReport();

        /// <summary>The sequence is under way (its diagnostic line).</summary>
        void Engaged();

        /// <summary>Plays one of the report's sounds once.</summary>
        void Play(PerformanceReportCue cue);

        /// <summary>
        /// A round's report closes: the XP hold drops and the XP window takes over, and the control tips come back.
        /// Never for a preview.
        /// </summary>
        void HandOff();
    }

    /// <summary>What an <see cref="EndgameStatsReading"/> says about this report's clip.</summary>
    internal enum EndgameStatsClipState
    {
        /// <summary>The HUD has no endgame animator, so there is no clip and no trigger to wait for.</summary>
        NoAnimator,

        /// <summary>
        /// No stats trigger set since the report's epoch began has reached the animator yet. Whatever state it holds
        /// is an earlier round's finished clip, or the preview's, and is never read.
        /// </summary>
        AwaitingTrigger,

        /// <summary>
        /// The report's trigger has reached the animator, but the clip cannot be read: the animator is inactive, in a
        /// transition or in another state.
        /// </summary>
        Unreadable,

        /// <summary>The stats clip the report's trigger started, at <see cref="EndgameStatsReading.ClipSeconds"/>.</summary>
        Playing,
    }

    /// <summary>One frame's reading of the endgame animator for a report (<see cref="EndgameStatsClipState"/>).</summary>
    internal readonly struct EndgameStatsReading
    {
        internal static readonly EndgameStatsReading NoAnimator = new EndgameStatsReading(EndgameStatsClipState.NoAnimator, 0f);
        internal static readonly EndgameStatsReading AwaitingTrigger = new EndgameStatsReading(EndgameStatsClipState.AwaitingTrigger, 0f);
        internal static readonly EndgameStatsReading Unreadable = new EndgameStatsReading(EndgameStatsClipState.Unreadable, 0f);

        internal readonly EndgameStatsClipState State;

        /// <summary>
        /// Seconds into the stats clip in the clip's own time, at any animator speed
        /// (<see cref="ContractPerformanceReportUi.TryStockClipSeconds"/>); 0 unless Playing.
        /// </summary>
        internal readonly float ClipSeconds;

        private EndgameStatsReading(EndgameStatsClipState state, float clipSeconds)
        {
            State = state;
            ClipSeconds = clipSeconds;
        }

        internal static EndgameStatsReading Playing(float clipSeconds) =>
            new EndgameStatsReading(EndgameStatsClipState.Playing, clipSeconds);
    }

    /// <summary>
    /// Which stats trigger a report's clock may follow. Nothing in vanilla takes the endgame animator out
    /// of its stats state: in EndgameStats.controller the EndgameStats, FinesUI and EndgameStatsChallenge states have
    /// no outgoing transitions, only AnyState entries on their triggers. Between rounds it sits on the last round's
    /// finished clip, or on the preview's close seek, and reads 11.65 s or more. Vanilla fills the stats
    /// (StartOfRound.cs:3099) about a second before it sets <c>displayStats</c> (:3233), and the report starts right
    /// after the fill. So a report's epoch begins at the fill, or when the preview is about to open the panel, and
    /// only a stats trigger set after that, read two frames after the one it was set on (see
    /// <see cref="IsTriggerCurrent"/>), starts the report's clip. Counts and frame numbers only grow, so nothing here
    /// needs a reset between rounds or lobbies.
    /// </summary>
    internal sealed class EndgameStatsTriggerEpoch
    {
        private int _triggers;
        private int _epochTriggers;
        private int _lastTriggerFrame;

        /// <summary>A report's epoch begins: every stats trigger set so far belongs to an earlier one.</summary>
        internal void BeginEpoch() => _epochTriggers = _triggers;

        /// <summary>A stats trigger was set on the endgame animator on <paramref name="frame"/>.</summary>
        internal void NoteTrigger(int frame)
        {
            _triggers++;
            _lastTriggerFrame = frame;
        }

        /// <summary>
        /// True on <paramref name="frame"/> when a stats trigger set during the current epoch has surely been taken by
        /// the animator: two frames after the frame it was set on, whatever phase set it. Unity runs a frame's Update
        /// coroutines, then the animator update, then the end of frame. For a trigger set on frame N: vanilla's
        /// EndOfGame sets displayStats in the coroutine phase, so N's animator update takes it; the preview sets its
        /// trigger after WaitForEndOfFrame, past N's animator update, so only N+1's update takes it. The report reads
        /// in the coroutine phase, before that frame's animator update, so on N+1 it may still see the earlier clip;
        /// from N+2 it sees this trigger's. The real round pays one frame, on a report that starts a second early.
        /// </summary>
        internal bool IsTriggerCurrent(int frame) => _triggers > _epochTriggers && frame > _lastTriggerFrame + 1;

        /// <summary>
        /// The report's reading on <paramref name="frame"/> of an endgame animator that exists
        /// (<paramref name="hasAnimator"/>) and, when <paramref name="clipReadable"/>, is
        /// <paramref name="clipSeconds"/> into a stats clip, whoever's: the clip counts only once this epoch's trigger
        /// is current.
        /// </summary>
        internal EndgameStatsReading Read(int frame, bool hasAnimator, bool clipReadable, float clipSeconds)
        {
            if (!hasAnimator)
                return EndgameStatsReading.NoAnimator;
            if (!IsTriggerCurrent(frame))
                return EndgameStatsReading.AwaitingTrigger;

            return clipReadable ? EndgameStatsReading.Playing(clipSeconds) : EndgameStatsReading.Unreadable;
        }
    }

    /// <summary>
    /// The report clock, in seconds of vanilla's EndgameStats clip (0 at the displayStats trigger), never
    /// running backwards; every cell lands on a beat of it. While the report's clip plays
    /// (<see cref="EndgameStatsClipState.Playing"/>) it takes the clip's own time, so the row lands on the same frames
    /// as the panel it sits in; a clock already ahead of the clip waits for it. With no reading (no animator, no
    /// trigger once the intro wait gave up, an inactive animator, another state) it runs on from its last value, or
    /// from 0 when it never had one, at the report's speed: each realtime second adds that many clip seconds, as the
    /// clip itself would. A reading that has not risen for <see cref="StallSeconds"/> of realtime (Time.timeScale 0)
    /// counts as no reading; at animator speed 0 the clip gives no reading at all (see
    /// <see cref="TryStockClipSeconds"/>). So the sequence always reaches its hand-off: the XP hold has no timer of
    /// its own.
    /// </summary>
    internal sealed class PerformanceReportClock
    {
        internal const float StallSeconds = 0.5f;

        private readonly float _speed;
        private float _seconds;
        // Realtime of the previous read; negative before the first.
        private float _readAt = -1f;
        // The highest clip reading so far, and the realtime it was first seen.
        private float _clip = -1f;
        private float _clipRoseAt;

        /// <summary>A clock whose realtime fallback runs at <paramref name="speed"/>, the report's speed.</summary>
        internal PerformanceReportClock(float speed) => _speed = speed;

        internal float Read(float realtime, EndgameStatsReading reading)
        {
            float elapsed = _readAt >= 0f && realtime > _readAt ? realtime - _readAt : 0f;
            _readAt = realtime;
            if (reading.State == EndgameStatsClipState.Playing)
            {
                if (reading.ClipSeconds > _clip)
                {
                    _clip = reading.ClipSeconds;
                    _clipRoseAt = realtime;
                }

                if (realtime - _clipRoseAt < StallSeconds)
                {
                    if (reading.ClipSeconds > _seconds)
                        _seconds = reading.ClipSeconds;
                    return _seconds;
                }
            }

            _seconds += elapsed * _speed;
            return _seconds;
        }
    }

    /// <summary>
    /// The report's hold on the speed of vanilla's endgame stats animator, so its clip plays at the report's speed.
    /// <see cref="Hold"/> writes the speed and records the speed it found; <see cref="Release"/> gives the found speed
    /// back only to an animator that is still alive and still has the speed the hold wrote, so a speed another writer
    /// set since, or a destroyed animator, is left alone. At the stock speed nothing is written or recorded.
    /// </summary>
    internal sealed class EndgameStatsSpeedHold
    {
        private Animator _animator;
        private float _foundSpeed;
        private float _heldSpeed;

        /// <summary>
        /// Releases any hold first. Then, for an <paramref name="animator"/> and a <paramref name="speed"/> below the
        /// stock speed, records the animator, the speed it has (<paramref name="foundSpeed"/>) and
        /// <paramref name="speed"/>, and writes <paramref name="speed"/>. True when it wrote.
        /// </summary>
        internal bool Hold(Animator animator, float speed, out float foundSpeed)
        {
            Release(out _);
            foundSpeed = 0f;
            if (animator == null || !(speed < ContractPerformanceReportUi.MaxReportSpeed))
                return false;

            foundSpeed = animator.speed;
            _animator = animator;
            _foundSpeed = foundSpeed;
            _heldSpeed = speed;
            animator.speed = speed;
            return true;
        }

        /// <summary>
        /// Clears the hold; true when there was one, whether or not it wrote. <paramref name="gaveBack"/> is true when
        /// it wrote the found speed back: the animator is alive and still has the speed the hold wrote.
        /// </summary>
        internal bool Release(out bool gaveBack)
        {
            Animator animator = _animator;
            _animator = null;
            gaveBack = false;
            if ((object)animator == null)
                return false;

            if (animator != null && animator.speed == _heldSpeed)
            {
                animator.speed = _foundSpeed;
                gaveBack = true;
            }

            return true;
        }
    }

    /// <summary>
    /// The cells the report sequence plays over: the legacy row's Text and Image cells, or a themed prefab's
    /// meter tiles through reveal beats (<see cref="PerformanceReportPrefabCells"/>). An index is the sequence's item
    /// order, left to right. Every call only presents; the sequence owns the order, the timing and the sound.
    /// </summary>
    internal interface IPerformanceReportCells
    {
        /// <summary>How many items the sequence plays.</summary>
        int Count { get; }

        /// <summary>
        /// Item <paramref name="index"/>'s box. An item without one is skipped, silently, but keeps its beat, so the items
        /// after it keep theirs.
        /// </summary>
        ContractPerformanceReportBox Box(int index);

        /// <summary>The reveal starts: cells not revealed yet sit hidden. Called before the sequence's first wait.</summary>
        void Begin();

        /// <summary>Before the intro: item <paramref name="index"/>'s starting text (null when it has no box).</summary>
        void Prepare(int index, string value);

        /// <summary>Item <paramref name="index"/> starts to show; false when it has nothing to fade in, which skips the fade.</summary>
        bool Reveal(int index);

        /// <summary>One frame of item <paramref name="index"/>'s fade-in (0..1), and 1 once more when it ends.</summary>
        void Fade(int index, float alpha);

        /// <summary>Item <paramref name="index"/> is the one playing: it lights up.</summary>
        void Activate(int index);

        /// <summary>Item <paramref name="index"/>'s value text: a count-up frame, a grade flicker or its final value.</summary>
        void SetValue(int index, string value);

        /// <summary>Item <paramref name="index"/>'s count-up progress (0..1), scanning up for a positive direction, down for a negative one.</summary>
        void Scan(int index, float progress, int direction);

        /// <summary>Whether item <paramref name="index"/>'s revised-quota direction arrow shows.</summary>
        void ShowDirection(int index, bool shown);

        /// <summary>
        /// Item <paramref name="index"/>'s confirm flash starts, <paramref name="strong"/> for the revised quota; false
        /// when nothing flashes, which skips the flash.
        /// </summary>
        bool Confirm(int index, bool strong);

        /// <summary>One frame of item <paramref name="index"/>'s confirm flash: <paramref name="pulse"/> falls from 1 to 0.</summary>
        void Flash(int index, float pulse, bool strong);

        /// <summary>Item <paramref name="index"/> rests after its flash.</summary>
        void Deactivate(int index);

        /// <summary>Every footer line under the row shows at once, when the report has any.</summary>
        void ShowFooter();

        /// <summary>The reveal is over: every cell shows its settled value. Repeat calls do nothing.</summary>
        void End();
    }

    /// <summary>
    /// The stock report's player rows past the fourth (MoreCompany's on-screen slots 4 to 7), which vanilla's
    /// EndgameStats clip does not reveal. The report sequence hides them as it starts and shows extra row k
    /// (slot 4 + k), its Symbol and Notes together, on player row k's beat; at its end every row it hid shows again.
    /// </summary>
    internal interface IPerformanceReportStockRows
    {
        /// <summary>How many rows past the fourth are on screen, 0 to 4.</summary>
        int Count { get; }

        /// <summary>Hides every one of them.</summary>
        void HideAll();

        /// <summary>Shows extra row <paramref name="index"/> (slot 4 + index).</summary>
        void Show(int index);

        /// <summary>Shows every row <see cref="HideAll"/> hid.</summary>
        void ShowAll();
    }

    /// <summary>
    /// A themed prefab report's tiles under the report sequence. Each call that shows something is a reveal
    /// beat on <see cref="ContractRoundEndThemeBinding"/>, carrying the token <see cref="Begin"/> got, so a sequence a
    /// preview or a retry replaced, or one whose view a theme change released, drops its beats. Ordinary boxes take the
    /// meter slots in order - SCRAP 0, CONTRACT 1, QUOTA 2, slots 3 and 4 unused - and the grade box slot 5, as
    /// <see cref="ContractPerformanceReportUi.FillRoundEndFooterCells"/> and the renderer lay them out. A box only the
    /// legacy row draws (DEATHS) has no tile: its item has no box here, so it plays nothing and the later cells keep
    /// their own beats (QUOTA 4.4667 s). The beats land at the sequence's vanilla times; the legacy row's fades, scans,
    /// arrows and flash frames are the prefab's own motion, so those calls do nothing. Core's round-end view has no
    /// footer field, so the footer lines do not reach a themed report.
    /// </summary>
    internal sealed class PerformanceReportPrefabCells : IPerformanceReportCells
    {
        private readonly ContractRoundEndThemeBinding _binding;
        private readonly IReadOnlyList<ContractPerformanceReportBox> _boxes;
        private readonly int[] _slots;
        private int _token;

        /// <summary>The tiles of <paramref name="boxes"/>, the report <paramref name="binding"/> just published, in its order.</summary>
        internal PerformanceReportPrefabCells(
            ContractRoundEndThemeBinding binding, IReadOnlyList<ContractPerformanceReportBox> boxes)
        {
            _binding = binding;
            _boxes = boxes;
            _slots = new int[boxes != null ? boxes.Count : 0];
            int ordinary = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                ContractPerformanceReportBox box = boxes[i];
                if (box == null || box.LegacyRowOnly)
                    _slots[i] = -1;
                else if (box.Kind == ReportPerformanceBoxKind.Grade)
                    _slots[i] = RoundEndPath.GradeCell;
                else
                    _slots[i] = ordinary < RoundEndPath.GradeCell ? ordinary++ : -1;
            }
        }

        public int Count => _slots.Length;

        public ContractPerformanceReportBox Box(int index)
        {
            ContractPerformanceReportBox box = _boxes[index];
            return box != null && box.LegacyRowOnly ? null : box;
        }

        public void Begin() => _token = _binding.BeginReveal();

        public void Prepare(int index, string value)
        {
            if (value != null)
                SetValue(index, value);
        }

        public bool Reveal(int index)
        {
            int slot = _slots[index];
            if (slot >= 0)
                _binding.RevealCell(_token, slot);
            return true;
        }

        public void Fade(int index, float alpha)
        {
        }

        public void Activate(int index)
        {
        }

        public void SetValue(int index, string value)
        {
            int slot = _slots[index];
            if (slot >= 0)
                _binding.SetCellValue(_token, slot, value);
        }

        public void Scan(int index, float progress, int direction)
        {
        }

        public void ShowDirection(int index, bool shown)
        {
        }

        public bool Confirm(int index, bool strong)
        {
            int slot = _slots[index];
            if (slot >= 0)
                _binding.ConfirmCell(_token, slot);
            return true;
        }

        public void Flash(int index, float pulse, bool strong)
        {
        }

        public void Deactivate(int index)
        {
        }

        public void ShowFooter()
        {
        }

        public void End() => _binding.EndReveal(_token);
    }

    internal static partial class ContractPerformanceReportUi
    {
        // The vanilla report's beats, from EndgameStats.anim (AssetRipperOutput/ExportedProject/Assets/
        // AnimationClip/EndgameStats.anim, 60 fps), in seconds after the displayStats trigger (StartOfRound.cs:3233).
        // The row lands on them instead of holding the clip: its ordinary cells on the four player rows' Symbol keys
        // (Text/PlayerSlot1..4/Symbol m_IsActive), in row order.
        internal const float SlotOneBeatSeconds = 0.5333f;
        internal const float SlotTwoBeatSeconds = 1.85f;
        internal const float SlotThreeBeatSeconds = 3.15f;
        internal const float SlotFourBeatSeconds = 4.4667f;
        // Text/QuotaNumerator and QuotaDenominator m_IsActive: vanilla's scrap line. The footer pops on here, as does
        // any ordinary cell past the fourth (a row this slice never builds).
        internal const float ScrapLineBeatSeconds = 5.4333f;
        // Text/GradeLetter m_IsActive.
        internal const float GradeBeatSeconds = 6.9167f;
        // Text, Lines and BGBoxes CanvasGroup m_Alpha 1 -> 0: the report body fades, and the row under Text with it.
        internal const float BodyFadeStartSeconds = 8.5833f;
        internal const float BodyFadeEndSeconds = 8.6833f;
        // The EndgameStats m_LocalScale key, 3.004 -> 1 over 0..0.05 s: after it the panel is at its resting size.
        internal const float IntroSettleSeconds = 0.05f;
        // How long the sequence waits for its panel's intro (its trigger and scale-in) before the report clock starts
        // without it, on realtime. Vanilla sets the trigger about 1 s after the report starts (StartOfRound.cs:3224
        // waits 1 s, then :3233).
        private const float ReportIntroTimeoutSeconds = 3f;

        // The [HUD] Report Speed key's default and range; 1 plays the report at the stock speed.
        internal const float DefaultReportSpeed = 0.8f;
        internal const float MinReportSpeed = 0.7f;
        internal const float MaxReportSpeed = 1f;

        // A hard pop on reveal, a short flash on confirm and a longer one for QUOTA, the revised quota. At speed 1 they
        // equal Core's prefab tile clips (UiThemesGroup3Author EndRevealSeconds, EndConfirmSeconds,
        // EndConfirmStrongSeconds); the sequence steps them at the report's speed, so at a slower speed it waits
        // proportionally longer after each tile while Core's clips keep their length.
        private const float CellRevealSeconds = 0.05f;
        private const float ConfirmFlashSeconds = 0.12f;
        private const float StrongConfirmFlashSeconds = 0.2f;
        private const float GradeFlickerSeconds = 0.2f;
        // The longest count-up of any figure but QUOTA. Every such cell has a full beat gap (1.3 s) after it.
        private const float CountWindowSeconds = 0.6f;
        // QUOTA, the fourth cell, counts this long as a steady tally: 4.4667 + reveal 0.05 + count 1.5
        // settles with its Settle cue and strong confirm at about 6.0167, and its 0.2 s flash ends about 6.2167, before
        // GRADE's 6.9167 beat. The footer's 5.4333 beat falls inside that count, so the footer runs on its own timer
        // (ReportSequence.ShowFooterIfDue, checked every frame) instead of waiting for QUOTA to settle.
        private const float QuotaCountSeconds = 1.5f;
        // A cell whose beat passed more than this before the sequence reached it - a report applied late, a slow
        // client, a retry pass - settles at once and silently, so a late report never bursts its sounds. Within it the
        // cell still plays, a few frames late.
        private const float LateBeatToleranceSeconds = 0.25f;
        // PerformanceReportCells.Contract's value for a failed contract; its reveal plays the failure cue.
        private const string ContractFailureValue = "FAILURE";
        private static readonly string[] GradeFlicker = { "F", "D", "C", "B", "A", "S" };

        /// <summary>The configured report speed clamped to its range; NaN plays the stock speed.</summary>
        internal static float ClampReportSpeed(float value)
        {
            if (!(value < MaxReportSpeed))
                return MaxReportSpeed;

            return value > MinReportSpeed ? value : MinReportSpeed;
        }

        /// <summary>
        /// Seconds into an endgame stats clip in the clip's own time, the time the beats are in, from the stats state's
        /// <paramref name="normalizedTime"/> and <paramref name="stateLength"/> on an animator at
        /// <paramref name="animatorSpeed"/>. Unity reports the state's length as the clip's length over Animator.speed
        /// (native row S6n1, a 2 s clip: 2.5 at 0.8, 4 at 0.5, Infinity at 0), so normalized time times that length is
        /// the clip's time over the current speed, and times the speed it is the clip's own time. At speed 1 the
        /// product is returned as it is. False, with 0, when the result is not a finite number (speed 0).
        /// </summary>
        internal static bool TryStockClipSeconds(float normalizedTime, float stateLength, float animatorSpeed, out float seconds)
        {
            seconds = Mathf.Max(0f, normalizedTime) * stateLength;
            if (animatorSpeed == 1f)
                return true;

            seconds *= animatorSpeed;
            if (float.IsNaN(seconds) || float.IsInfinity(seconds))
            {
                seconds = 0f;
                return false;
            }

            return true;
        }

        /// <summary>
        /// The beat an item lands on, in clip seconds: GRADE on the grade letter's, ordinary cell
        /// <paramref name="ordinaryIndex"/> (0-based, in row order, GRADE not counted) on the player row of the same
        /// index. The row has four ordinary cells; a fifth or later one would share the scrap line's beat, which still
        /// settles before the body fades.
        /// </summary>
        internal static float CellBeatSeconds(int ordinaryIndex, bool isGrade)
        {
            if (isGrade)
                return GradeBeatSeconds;

            switch (ordinaryIndex)
            {
                case 1:
                    return SlotTwoBeatSeconds;
                case 2:
                    return SlotThreeBeatSeconds;
                case 3:
                    return SlotFourBeatSeconds;
                default:
                    return ordinaryIndex > 3 ? ScrapLineBeatSeconds : SlotOneBeatSeconds;
            }
        }

        /// <summary>
        /// The performance report's one sequence, played over the legacy row's cells or a themed prefab's
        /// tiles (<paramref name="cells"/>), so the two cannot drift. A round's report (not <paramref name="preview"/>)
        /// opens the XP hold before the sequence's try and hands off in its finally, so a sequence that dies in its
        /// intro still hands off the XP.
        ///
        /// <para>In order: the reveal begins (before the first yield); every cell gets its
        /// starting text; the intro (this report's displayStats trigger reaching the animator, then the panel's
        /// 0.05 s scale-in; 3 s at most); then each cell waits for its beat (<see cref="CellBeatSeconds"/>) on the
        /// report clock (<see cref="PerformanceReportClock"/>) and pops on (0.05 s) with its reveal cue, lights up and
        /// plays its value - a counting value counts from its start and settles with its cue (QUOTA 1.5 s
        /// as a steady tally, any other figure at most 0.6 s), a grade flickers F to S over 0.2 s and lands with its
        /// cue, any other value is set at once - flashes (0.2 s for the revised quota, 0.12 s otherwise) and rests.
        /// The footer lines pop on together at the scrap line's beat, silently, on its own timer whatever cell is playing then
        /// (during QUOTA's count). A cell whose beat has already passed settles at once without a sound.
        /// Then the reveal ends, the sequence waits for the body fade to finish (8.6833 s), and in the finally the
        /// reveal ends (nothing unless the sequence died first) and a round's report hands off to the XP window.
        /// Nothing pauses or seeks the vanilla clip. Beats are clip seconds and every length above is at speed 1: the
        /// tweens step at the host's <see cref="IPerformanceReportSequenceHost.Speed"/>, as the clip plays, so a slower
        /// report stretches them with it; only the intro's 3 s is realtime.</para>
        /// </summary>
        /// <param name="preview">
        /// The debug preview plays the same sequence but owns no round-end state: it never opens the XP
        /// hand-off.
        /// </param>
        /// <param name="stockRows">
        /// The stock rows past the fourth, or null: hidden from the sequence's start, extra row k shown on player row
        /// k's beat (<see cref="CellBeatSeconds"/>) or at once when the clock has passed it, silently, and every one
        /// shown again in the finally.
        /// </param>
        internal static IEnumerator RunReportSequence(
            IPerformanceReportSequenceHost host, IPerformanceReportCells cells, bool preview,
            IPerformanceReportStockRows stockRows = null)
        {
            return new ReportSequence(host, cells, preview, stockRows).Run();
        }

        // The text a cell is built with and the sequence starts it from: a word or a literal as it stands, a counting
        // figure at its start.
        private static string FormatInitialAmount(ContractPerformanceReportBox box)
        {
            if (box == null)
                return string.Empty;

            if (box.Kind == ReportPerformanceBoxKind.Grade)
                return string.Empty;

            if (!string.IsNullOrWhiteSpace(box.ValueOverride))
                return box.ValueOverride;

            if (box.HasStartAmount)
                return FormatAmount(box, box.StartAmount);

            if (box.Animate)
                return FormatAmount(box, 0);

            return FormatAmount(box, box.Amount);
        }

        // The grade cell is a bare letter, so a missing grade is one glyph wide like every grade that resolves - a
        // five-dash rule read as a redacted field rather than as "no grade".
        private static string FormatGradeLetter(ContractPerformanceReportBox box)
        {
            return string.IsNullOrWhiteSpace(box.ValueOverride) ? "-" : box.ValueOverride.Trim();
        }

        // A count's whole-dollar figure at progress 0..1. A steady count moves at one rate, as vanilla's
        // scan tally does (HUDManager.Update steps it with Mathf.MoveTowards, 1500 * deltaTime); any other eases out.
        private static int GetSettlingAmount(int start, int target, float progress, bool steady)
        {
            if (start == target)
                return target;

            float clamped = Mathf.Clamp01(progress);
            return Mathf.RoundToInt(Lerp(start, target, steady ? clamped : EaseOutCubic(clamped)));
        }

        // Unity's Mathf.Pow and Mathf.Lerp, written out so the sequence also runs against the test fixtures' stubs.
        private static float EaseOutCubic(float progress) => 1f - (float)Math.Pow(1f - progress, 3f);

        private static float Lerp(float from, float to, float t) => from + (to - from) * Mathf.Clamp01(t);

        // Only a figure counts; a word or an impact cell (CONTRACT's SUCCESS, DEATHS' count) is set at once.
        private static bool ShouldAnimateNumeric(ContractPerformanceReportBox box)
        {
            if (box == null || box.Kind == ReportPerformanceBoxKind.Grade)
                return false;

            if (box.Kind == ReportPerformanceBoxKind.Impact)
                return false;

            if (box.Kind == ReportPerformanceBoxKind.RevisedQuota)
                return box.HasStartAmount && box.StartAmount != box.Amount;

            return box.Animate
                && string.IsNullOrWhiteSpace(box.ValueOverride)
                && Mathf.Abs(box.Amount) > 0;
        }

        private static int GetStartAmount(ContractPerformanceReportBox box)
        {
            if (box == null)
                return 0;

            return box.HasStartAmount ? Mathf.Max(0, box.StartAmount) : 0;
        }

        // A count's length. QUOTA is a steady QuotaCountSeconds tally; any other figure goes by how far it
        // moves: a small move (under 10) reads as a 0.5 s tick, a larger one as a CountWindowSeconds roll.
        private static float GetCountdownDuration(ContractPerformanceReportBox box)
        {
            if (box == null)
                return 0.5f;
            if (box.IsFinalQuota)
                return QuotaCountSeconds;

            int span = Math.Abs(GetTargetAmount(box) - GetStartAmount(box));
            if (span <= 0)
                return 0f;

            return span < 10 ? 0.5f : CountWindowSeconds;
        }

        // One run of RunReportSequence: the host and the cells it plays on.
        private sealed class ReportSequence
        {
            private readonly IPerformanceReportSequenceHost _host;
            private readonly IPerformanceReportCells _cells;
            private readonly bool _preview;
            private readonly IPerformanceReportStockRows _stockRows;
            private readonly float _speed;
            private readonly PerformanceReportClock _clock;
            // The footer shows once, on its own beat; see ShowFooterIfDue.
            private bool _footerShown;
            // The stock rows past the fourth this sequence hid, and how many of them it has shown.
            private int _stockRowCount;
            private int _stockRowsShown;

            internal ReportSequence(
                IPerformanceReportSequenceHost host, IPerformanceReportCells cells, bool preview,
                IPerformanceReportStockRows stockRows)
            {
                _host = host;
                _cells = cells;
                _preview = preview;
                _stockRows = stockRows;
                _speed = host.Speed;
                _clock = new PerformanceReportClock(_speed);
            }

            // Read only once the intro is over, so a clock that starts without its clip starts at 0 there.
            private float ClipSeconds => _clock.Read(_host.Realtime, _host.ReadEndgameStats());

            // One frame of a tween: the frame's unscaled time at the report's speed.
            private float TweenStep => _host.UnscaledDeltaTime * _speed;

            internal IEnumerator Run()
            {
                int count = _cells.Count;
                if (!_preview)
                    _host.OpenReport();

                // The finally below is the report's close, so the try starts right after the
                // open - a sequence that dies in its intro still hands off the XP.
                try
                {
                    // StartCoroutine runs this in the frame the settled report was published, so a prefab's
                    // tiles hide before they can show their final values.
                    _cells.Begin();
                    _stockRowCount = _stockRows != null ? _stockRows.Count : 0;
                    if (_stockRowCount > 0)
                        _stockRows.HideAll();
                    _host.Engaged();

                    for (int i = 0; i < count; i++)
                    {
                        ContractPerformanceReportBox box = _cells.Box(i);
                        _cells.Prepare(i, box != null ? FormatInitialAmount(box) : null);
                    }

                    yield return WaitForIntro();
                    // Every tween steps on unscaled time at the report's speed, so the pause menu does not park the
                    // ledger; the beats are on the report clock, the vanilla clip's own time, so the row and the panel
                    // it sits in cannot drift apart.
                    int ordinary = 0;
                    for (int i = 0; i < count; i++)
                    {
                        ContractPerformanceReportBox box = _cells.Box(i);
                        bool isGrade = box != null && box.Kind == ReportPerformanceBoxKind.Grade;
                        // Taken before a skipped item's continue, so the items after it keep their beats.
                        int ordinaryIndex = isGrade ? 0 : ordinary++;
                        if (box == null)
                            continue;

                        float beat = CellBeatSeconds(ordinaryIndex, isGrade);
                        if (!_footerShown && beat > ScrapLineBeatSeconds)
                            yield return ShowFooterOnBeat();

                        if (IsLate(beat))
                        {
                            SettleCell(i, box);
                            continue;
                        }

                        yield return WaitForClip(beat);
                        yield return PlayCell(i, box, isGrade);
                    }

                    if (!_footerShown)
                        yield return ShowFooterOnBeat();

                    _cells.End();
                    yield return WaitForClip(BodyFadeEndSeconds);
                }
                finally
                {
                    _cells.End();
                    if (!_preview)
                        _host.HandOff();
                    if (_stockRowCount > 0)
                        _stockRows.ShowAll();
                }
            }

            // Until this report's panel has scaled in to its resting size (the EndgameStats.anim
            // m_LocalScale key, 3.004 to 1 over the clip's first 0.05 s). The report starts right after vanilla fills
            // the stats (StartOfRound.cs:3099), about a second before vanilla sets displayStats (:3233); until that
            // trigger reaches the animator, the panel is still an earlier round's or the preview's finished clip, and
            // the wait goes on. With no animator, or once the trigger is in but the clip cannot be read, there is
            // nothing to wait for. After ReportIntroTimeoutSeconds the clock starts without it, on realtime at the
            // report's speed.
            private IEnumerator WaitForIntro()
            {
                float giveUpAt = _host.Realtime + ReportIntroTimeoutSeconds;
                while (!IsIntroOver(_host.ReadEndgameStats()) && _host.Realtime < giveUpAt)
                    yield return null;
            }

            private static bool IsIntroOver(EndgameStatsReading reading)
            {
                switch (reading.State)
                {
                    case EndgameStatsClipState.AwaitingTrigger:
                        return false;
                    case EndgameStatsClipState.Playing:
                        return reading.ClipSeconds >= IntroSettleSeconds;
                    default:
                        return true;
                }
            }

            // A beat this far behind the clock, or any beat once the body has started to fade, is not played.
            private bool IsLate(float beat)
            {
                float clip = ClipSeconds;
                return clip >= BodyFadeStartSeconds || clip > beat + LateBeatToleranceSeconds;
            }

            private IEnumerator WaitForClip(float seconds)
            {
                while (ClipSeconds < seconds)
                    yield return NextFrame();
            }

            // Every frame after the intro ends here (yield return NextFrame()), so the footer and the stock rows past
            // the fourth pop on their own beats whatever cell is playing then - QUOTA's count runs over the footer's.
            // Never before the intro is over: the clock must not be read there (see ClipSeconds).
            private object NextFrame()
            {
                ShowFooterIfDue();
                ShowStockRowsIfDue();
                return null;
            }

            // Extra stock row k with player row k, on its beat; rows whose beat the clock has passed show at once.
            private void ShowStockRowsIfDue()
            {
                while (_stockRowsShown < _stockRowCount && ClipSeconds >= CellBeatSeconds(_stockRowsShown, isGrade: false))
                    _stockRows.Show(_stockRowsShown++);
            }

            // The footer once the clock has reached the scrap line's beat; a clock already past it (a late report)
            // shows it at once.
            private void ShowFooterIfDue()
            {
                if (!_footerShown && ClipSeconds >= ScrapLineBeatSeconds)
                    ShowFooter();
            }

            // The footer before a cell whose beat is past the scrap line's (GRADE), or at the end, when its timer has
            // not shown it yet: an unchanged QUOTA that ends before the beat, or late cells settled in one frame.
            private IEnumerator ShowFooterOnBeat()
            {
                if (!IsLate(ScrapLineBeatSeconds))
                    yield return WaitForClip(ScrapLineBeatSeconds);
                ShowFooter();
            }

            private void ShowFooter()
            {
                if (_footerShown)
                    return;

                _footerShown = true;
                _cells.ShowFooter();
                if (_host.GroupedSummary && !IsLate(ScrapLineBeatSeconds))
                    _host.Play(PerformanceReportCue.Reveal);
            }

            private IEnumerator PlayCell(int index, ContractPerformanceReportBox box, bool isGrade)
            {
                if (_host.GroupedSummary)
                {
                    // The old footer cells are invisible during the crew beats. Publish their
                    // settled data silently and let the visible summary and grade own the cues.
                    SettleCell(index, box);
                    if (isGrade)
                        PlayGrade(FormatGradeLetter(box));
                    yield break;
                }

                _host.Play(string.Equals(box.ValueOverride, ContractFailureValue, StringComparison.Ordinal)
                    ? PerformanceReportCue.Failure
                    : PerformanceReportCue.Reveal);
                yield return RevealCell(index);
                _cells.Activate(index);
                if (isGrade)
                {
                    yield return AnimateGradeLetter(index, box);
                }
                else if (ShouldAnimateNumeric(box))
                {
                    yield return AnimateNumericAmount(index, box, GetCountdownDuration(box));
                    _host.Play(PerformanceReportCue.Settle);
                }
                else
                {
                    _cells.SetValue(index, FormatFinalAmount(box));
                }

                yield return FlashCellConfirm(index, box.IsFinalQuota);
                _cells.Deactivate(index);
            }

            // A late cell: everything PlayCell would leave behind, at once and without a sound.
            private void SettleCell(int index, ContractPerformanceReportBox box)
            {
                _cells.Reveal(index);
                _cells.Fade(index, 1f);
                _cells.SetValue(index, box.Kind == ReportPerformanceBoxKind.Grade
                    ? FormatGradeLetter(box)
                    : FormatFinalAmount(box));
                _cells.ShowDirection(index, box.IsFinalQuota && box.HasStartAmount && box.Amount != box.StartAmount);
                _cells.Deactivate(index);
            }

            private IEnumerator RevealCell(int index)
            {
                if (!_cells.Reveal(index))
                    yield break;

                float elapsed = 0f;
                while (elapsed < CellRevealSeconds)
                {
                    _cells.Fade(index, Mathf.Clamp01(elapsed / CellRevealSeconds));
                    elapsed += TweenStep;
                    yield return NextFrame();
                }

                _cells.Fade(index, 1f);
            }

            private IEnumerator AnimateNumericAmount(int index, ContractPerformanceReportBox box, float duration)
            {
                int start = GetStartAmount(box);
                int target = GetTargetAmount(box);
                int direction = Math.Sign(target - start);
                _cells.ShowDirection(index, box.IsFinalQuota && box.HasStartAmount && box.Amount != box.StartAmount);
                if (duration <= 0.01f)
                {
                    _cells.SetValue(index, FormatAmount(box, target));
                    _cells.Scan(index, 1f, direction);
                    yield break;
                }

                // QUOTA tallies steadily; any other figure eases out.
                bool steady = box.IsFinalQuota;
                float elapsed = 0f;
                while (elapsed < duration)
                {
                    float progress = Mathf.Clamp01(elapsed / duration);
                    _cells.SetValue(index, FormatAmount(box, GetSettlingAmount(start, target, progress, steady)));
                    _cells.Scan(index, progress, direction);
                    elapsed += TweenStep;
                    yield return NextFrame();
                }

                _cells.SetValue(index, FormatAmount(box, target));
                _cells.Scan(index, 1f, direction);
            }

            private IEnumerator AnimateGradeLetter(int index, ContractPerformanceReportBox box)
            {
                string finalGrade = FormatGradeLetter(box);
                float elapsed = 0f;
                while (elapsed < GradeFlickerSeconds)
                {
                    int frame = Mathf.Clamp(
                        (int)Math.Floor((elapsed / GradeFlickerSeconds) * GradeFlicker.Length), 0, GradeFlicker.Length - 1);
                    _cells.SetValue(index, GradeFlicker[frame]);
                    elapsed += TweenStep;
                    yield return NextFrame();
                }

                _cells.SetValue(index, finalGrade);
                PlayGrade(finalGrade);
            }

            private void PlayGrade(string finalGrade)
            {
                _host.Play(string.Equals(finalGrade, "F", StringComparison.OrdinalIgnoreCase)
                    ? PerformanceReportCue.Failure
                    : PerformanceReportCue.Grade);
            }

            private IEnumerator FlashCellConfirm(int index, bool strong)
            {
                if (!_cells.Confirm(index, strong))
                    yield break;

                float duration = strong ? StrongConfirmFlashSeconds : ConfirmFlashSeconds;
                float elapsed = 0f;
                while (elapsed < duration)
                {
                    _cells.Flash(index, 1f - Mathf.Clamp01(elapsed / duration), strong);
                    elapsed += TweenStep;
                    yield return NextFrame();
                }
            }
        }
    }
}
