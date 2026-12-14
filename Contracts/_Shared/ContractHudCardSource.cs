using System;
using System.Collections.Generic;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// What the contract card says, for a prefab theme that draws the card itself: set once on the
    /// card slot (<see cref="ContractHudThemeBinding.Card"/>), so it outlives every rebuild and theme switch.
    /// It carries meaning, never the stock card's presentation: plain title and row texts (no check
    /// markers, no TMP tags, never a half-typed string), each row's check state, the current step (its goal, the goal's
    /// context, marks and clock), the OPTIONAL and battery rows, the result, the kind's icon name and the belt's pass. While Contracted's
    /// reveal types the OPTIONAL row in, its text stays whole and <see cref="HudContractCardState.SideVisibleCharacters"/> says how much of it
    /// shows. <see cref="Changed"/> is raised only when a publish differs from <see cref="Current"/>,
    /// which is mutated in place, so a repeated publish costs a compare and nothing else.
    ///
    /// <para><b>Rules.</b> A card with a result has no rows, step, OPTIONAL, battery row, icon or belt; a card without a
    /// title (hidden, sections only) has no icon either. A hidden card publishes
    /// the empty state. The stock icon is line art, so <see cref="HudContractCardState.Icon"/> stays null; the
    /// theme draws its own sprite named by <see cref="HudContractCardState.IconName"/>. The belt's pass is
    /// published exactly while Contracted's strip shows. Unity-free apart from Core's seam types, so
    /// ContractHudPresentationRegression runs it.</para>
    /// </summary>
    internal sealed class ContractHudCardSource : IHudContractCardSource
    {
        private const string SalvageIconName = "contract-salvage";

        private readonly HudContractCardState _current = new HudContractCardState();
        private readonly List<HudCheckRow> _rows = new List<HudCheckRow>(4);
        // The kind _iconName names: the name is built when the kind changes, never per publish.
        private MoonContractType _iconKind = MoonContractType.None;
        private string _iconName = SalvageIconName;

        public event Action Changed;

        public HudContractCardState Current => _current;

        /// <summary>The main rows the next <see cref="Publish"/> shows, staged by <see cref="ContractHudCardRows"/>.</summary>
        internal List<HudCheckRow> Rows => _rows;

        /// <summary>The step the next <see cref="Publish"/> states, staged with <see cref="Rows"/>.</summary>
        internal ContractHudCardStep Step { get; set; }

        /// <summary>
        /// Moves on each publish that changes the OPTIONAL row's presence or text or the fault row's text:
        /// lines a prefab card fits its width to while the stock section height can stay the same, so the manager
        /// re-measures the card when it moves. The OPTIONAL row's visible character count never moves it (the
        /// prefab lays out the whole row whatever it shows, so a typing reveal never refits the card).
        /// </summary>
        internal int SectionsRevision { get; private set; }

        /// <summary>
        /// The card height for <paramref name="stockHeight"/> under the card slot's <paramref name="attachment"/>:
        /// while it is a prefab card (<see cref="IHudContractCardView"/>) that reports a laid-out height, that
        /// height (<see cref="IHudContractCardView.PreferredHeight"/>, the published content's need); with any
        /// other attachment, none, or a prefab whose instance is gone (0), <paramref name="stockHeight"/> itself.
        /// </summary>
        internal static float CardHeight(float stockHeight, HudSurfaceAttachment attachment)
        {
            if (!(attachment is IHudContractCardView view))
                return stockHeight;
            float preferred = view.PreferredHeight;
            return preferred > 0f ? preferred : stockHeight;
        }

        /// <summary>
        /// The live card's height after a belt-only change (the strip came or went, nothing else on the
        /// card moved), from its <paramref name="currentHeight"/>: while the card slot's <paramref name="attachment"/>
        /// is a prefab card, the height it reports now (<see cref="CardHeight"/>: its belt dock showing or hiding
        /// dirtied its layout, so the read lays it out again, and a height last read while its instance was inactive
        /// is replaced); with any other attachment or none, <paramref name="currentHeight"/> itself, as the stock
        /// card's size never follows its strip. The manager re-measures the card when this differs from its height.
        /// </summary>
        internal static float BeltChangedHeight(float currentHeight, HudSurfaceAttachment attachment) =>
            attachment is IHudContractCardView ? CardHeight(currentHeight, attachment) : currentHeight;

        /// <summary>
        /// Publishes the card: <paramref name="title"/> with <paramref name="kind"/>'s icon name, the staged
        /// <see cref="Rows"/> and <see cref="Step"/>, the OPTIONAL row while <paramref name="hasSide"/> with <paramref name="sideVisibleCharacters"/>
        /// of it shown (negative, all), the battery row unless <paramref name="fault"/> is empty and the belt's
        /// pass. A non-empty <paramref name="result"/> replaces icon, rows, step, OPTIONAL, battery and belt. True and one
        /// <see cref="Changed"/> when anything differs from <see cref="Current"/>.
        /// </summary>
        internal bool Publish(MoonContractType kind, string title, bool hasSide, HudCheckRow side, string fault,
            string result, string beltText, bool beltLethal, int sideVisibleCharacters = -1)
        {
            bool showsResult = !string.IsNullOrEmpty(result);
            if (showsResult)
            {
                ClearStaged();
                hasSide = false;
                side = default;
                fault = null;
                beltText = null;
                beltLethal = false;
            }
            else
            {
                result = null;
            }
            if (string.IsNullOrEmpty(fault))
                fault = null;
            if (string.IsNullOrEmpty(beltText))
            {
                beltText = null;
                beltLethal = false;
            }
            if (!hasSide)
                side = default;
            if (!hasSide || sideVisibleCharacters < 0)
                sideVisibleCharacters = -1;
            string iconName = showsResult || string.IsNullOrEmpty(title) ? null : IconNameOf(kind);
            return Write(title, iconName, _rows, Step, hasSide, side, sideVisibleCharacters, fault, result, beltText, beltLethal);
        }

        /// <summary>The hidden card: no title, icon, rows, step, sections, result or belt.</summary>
        internal bool PublishHidden()
        {
            ClearStaged();
            return Publish(MoonContractType.None, null, false, default, null, null, null, false);
        }

        /// <summary>Stages no main rows and no step: the intro's title alone, a sections-only card.</summary>
        internal void ClearStaged()
        {
            _rows.Clear();
            Step = default;
        }

        /// <summary>
        /// The strip hid while the card keeps the rest of its content (a fading hide): drops the belt's pass
        /// alone. True and one <see cref="Changed"/> when a belt was published.
        /// </summary>
        internal bool PublishBeltHidden() => Write(_current.Title, _current.IconName, _current.Objectives,
            new ContractHudCardStep(_current.Goal, _current.GoalContext, _current.MarksDone, _current.MarksTotal,
                _current.Timer),
            _current.HasSide, _current.Side, _current.SideVisibleCharacters, _current.Fault, _current.Result, null, false);

        // The one writer of Current, from normalised values: true and one Changed when anything differs.
        private bool Write(string title, string iconName, List<HudCheckRow> rows, ContractHudCardStep step, bool hasSide,
            HudCheckRow side, int sideVisibleCharacters, string fault, string result, string beltText, bool beltLethal)
        {
            bool changed = !SameText(_current.Title, title)
                || !SameText(_current.IconName, iconName)
                || !SameRows(_current.Objectives, rows)
                || !SameText(_current.Goal, step.Goal)
                || !SameText(_current.GoalContext, step.GoalContext)
                || _current.MarksDone != step.MarksDone
                || _current.MarksTotal != step.MarksTotal
                || !SameText(_current.Timer, step.Timer)
                || _current.HasSide != hasSide
                || !SameRow(_current.Side, side)
                || _current.SideVisibleCharacters != sideVisibleCharacters
                || !SameText(_current.Fault, fault)
                || !SameText(_current.Result, result)
                || !SameText(_current.BeltText, beltText)
                || _current.BeltLethal != beltLethal;
            if (!changed)
                return false;

            if (_current.HasSide != hasSide || !SameText(_current.Side.Text, side.Text) || !SameText(_current.Fault, fault))
                SectionsRevision++;

            _current.Title = title;
            _current.IconName = iconName;
            // PublishBeltHidden passes Current's own list, which always matches itself, so it is never cleared.
            if (!SameRows(_current.Objectives, rows))
            {
                _current.Objectives.Clear();
                _current.Objectives.AddRange(rows);
            }
            _current.Goal = step.Goal;
            _current.GoalContext = step.GoalContext;
            _current.MarksDone = step.MarksDone;
            _current.MarksTotal = step.MarksTotal;
            _current.Timer = step.Timer;
            _current.HasSide = hasSide;
            _current.Side = side;
            _current.SideVisibleCharacters = sideVisibleCharacters;
            _current.Fault = fault;
            _current.Result = result;
            _current.BeltText = beltText;
            _current.BeltLethal = beltLethal;
            Changed?.Invoke();
            return true;
        }

        // contract- and the kind's name in lower case (contract-salvage for no moon contract), the theme's
        // sprite for it.
        private string IconNameOf(MoonContractType kind)
        {
            if (kind != _iconKind)
            {
                _iconKind = kind;
                _iconName = kind == MoonContractType.None
                    ? SalvageIconName
                    : "contract-" + kind.ToString().ToLowerInvariant();
            }
            return _iconName;
        }

        // Null and empty read alike: neither draws anything.
        private static bool SameText(string a, string b) =>
            string.IsNullOrEmpty(a) ? string.IsNullOrEmpty(b) : string.Equals(a, b, StringComparison.Ordinal);

        private static bool SameRow(HudCheckRow a, HudCheckRow b) => a.State == b.State && SameText(a.Text, b.Text);

        private static bool SameRows(List<HudCheckRow> a, List<HudCheckRow> b)
        {
            if (a.Count != b.Count)
                return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!SameRow(a[i], b[i]))
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    /// The card's rows as the stock body states them (<c>ContractHUDManager.BuildLiveObjectiveText</c>),
    /// one <see cref="HudCheckRow"/> per objective line: the escaped objective text with its count, and its
    /// check state. The stock body's separate <c>Contract voided.</c> line is not a row; the failed row's
    /// <see cref="HudCheckState.Failed"/> mark says it. Each beat that stages rows also returns the step they state
    /// (<see cref="ContractHudCardStep"/>).
    /// </summary>
    internal static class ContractHudCardRows
    {
        /// <summary>The body of a card with every objective done.</summary>
        internal const string AllComplete = "Objectives complete";

        /// <summary>The salvage card's one objective (no moon contract on a moon that supports salvage).</summary>
        internal static readonly MoonContractObjective Salvage =
            new MoonContractObjective("Collect the scrap", 0, 1, key: "salvage.collect");

        /// <summary>
        /// Stages the live card's rows: the Blackout pair, else the selected row, as the stock body. Returns their step:
        /// the pair's first open row (locate until every box is found, then reset), else the selected row.
        /// </summary>
        internal static ContractHudCardStep Live(MoonContractType displayed, IReadOnlyList<MoonContractObjective> objectives,
            List<HudCheckRow> rows)
        {
            rows.Clear();
            return AppendLive(displayed, objectives, rows);
        }

        /// <summary>
        /// Stages an objective advance: the <paramref name="completed"/> row alone while its check lands, then,
        /// once <paramref name="typedNext"/>, with the live rows typed under it. Returns the step of the row typed
        /// last: the completed one under the contract's live clock (the first live status row's among
        /// <paramref name="objectives"/>; a Containment wave's own clock ends with its wave), then the live one.
        /// </summary>
        internal static ContractHudCardStep Advance(MoonContractObjective completed, bool typedNext, MoonContractType displayed,
            IReadOnlyList<MoonContractObjective> objectives, List<HudCheckRow> rows)
        {
            rows.Clear();
            rows.Add(Row(completed));
            if (typedNext)
                return AppendLive(displayed, objectives, rows);
            ContractHudCardStep landing = Step(completed, null);
            return new ContractHudCardStep(landing.Goal, landing.GoalContext, landing.MarksDone, landing.MarksTotal,
                StatusClock(objectives));
        }

        /// <summary>One objective line: the escaped text, its count when it has more than one step (never on a status row), its state.</summary>
        internal static HudCheckRow Row(MoonContractObjective objective)
        {
            // The shared counter rule, as the stock row (FormatObjectiveLine) applies it.
            string text = objective.Kind == MoonContractObjectiveKind.Status
                ? ContractHudObjectivePresentation.Escape(objective.Text)
                : ContractHudObjectivePresentation.WithCounter(objective);
            return new HudCheckRow(text, State(objective));
        }

        /// <summary>
        /// The prefab's one-line fault row for the card's FAULT section: the section's header
        /// (<c>FAULT · SHIP POWER</c>, escaped like the stock header) and its staged <paramref name="row"/>'s text.
        /// </summary>
        internal static string Fault(string title, HudCheckRow row) =>
            ContractHudObjectivePresentation.Escape(ContractHudSideSection.Header(ContractHudSideKind.Fault, title))
            + ": " + row.Text;

        internal static HudCheckState State(MoonContractObjective objective) =>
            objective.IsFailed ? HudCheckState.Failed
            : objective.IsComplete ? HudCheckState.Done
            : HudCheckState.Open;

        private static ContractHudCardStep AppendLive(MoonContractType displayed,
            IReadOnlyList<MoonContractObjective> objectives, List<HudCheckRow> rows)
        {
            if (displayed == MoonContractType.None)
            {
                rows.Add(Row(Salvage));
                return Step(Salvage, null);
            }
            MoonContractObjective[] pair = ContractHudObjectivePresentation.BlackoutPair(objectives);
            if (pair != null)
            {
                rows.Add(Row(pair[0]));
                rows.Add(Row(pair[1]));
                return Step(pair[0].IsComplete ? pair[1] : pair[0], objectives);
            }
            MoonContractObjective? selected = ContractHudObjectivePresentation.Select(objectives);
            if (!selected.HasValue)
            {
                rows.Add(new HudCheckRow(AllComplete, HudCheckState.Done));
                return new ContractHudCardStep(AllComplete, null, 0, 0, null);
            }
            rows.Add(Row(ContractHudObjectivePresentation.WithStatusContext(selected.Value, objectives)));
            return Step(selected.Value, objectives);
        }

        // The step row states among objectives (null: none), failed or not: its own words without a trailing clock;
        // on an action, each live status row's text but a countdown's as the context; both escaped; an action's
        // counter as marks when it has more than one step; the clock the first live status row ends on, else the
        // action's own trailing clock (a Containment wave).
        private static ContractHudCardStep Step(in MoonContractObjective row, IReadOnlyList<MoonContractObjective> objectives)
        {
            bool action = row.Kind == MoonContractObjectiveKind.Action;
            string words = row.Text ?? string.Empty;
            string timer = StatusClock(objectives);
            int clock = ContractHudCardStackComposer.ClockStart(words);
            if (clock > 0)
            {
                if (timer == null && action)
                    timer = words.Substring(clock);
                words = words.Substring(0, clock - ContractHudCardStackComposer.Separator.Length);
            }
            string context = null;
            if (action && objectives != null)
            {
                for (int i = 0; i < objectives.Count; i++)
                {
                    MoonContractObjective status = objectives[i];
                    if (ContractHudCardStack.IsLiveStatus(status) && !ContractHudCardStackComposer.IsTimer(status))
                        context = context == null ? status.Text : context + ContractHudCardStackComposer.Separator + status.Text;
                }
            }
            bool counted = action && row.Total > 1;
            return new ContractHudCardStep(ContractHudObjectivePresentation.Escape(words),
                context == null ? null : ContractHudObjectivePresentation.Escape(context),
                counted ? row.Complete : 0, counted ? row.Total : 0, timer);
        }

        // The clock the first live status row ends on (DRILL · 00:45, DETONATION · 04:59), or null.
        private static string StatusClock(IReadOnlyList<MoonContractObjective> objectives)
        {
            if (objectives == null)
                return null;
            for (int i = 0; i < objectives.Count; i++)
            {
                MoonContractObjective status = objectives[i];
                int clock = ContractHudCardStack.IsLiveStatus(status) ? ContractHudCardStackComposer.ClockStart(status.Text) : -1;
                if (clock >= 0)
                    return status.Text.Substring(clock);
            }
            return null;
        }
    }

    /// <summary>
    /// The current step as the card's goal line states it (<see cref="HudContractCardState.Goal"/>, its
    /// <see cref="HudContractCardState.GoalContext"/>, its marks and its <see cref="HudContractCardState.Timer"/>),
    /// staged with the rows it belongs to. The default is no step: no goal, context, marks or clock.
    /// </summary>
    internal readonly struct ContractHudCardStep
    {
        internal ContractHudCardStep(string goal, string goalContext, int marksDone, int marksTotal, string timer)
        {
            Goal = goal;
            GoalContext = goalContext;
            MarksDone = marksDone;
            MarksTotal = marksTotal;
            Timer = timer;
        }

        internal string Goal { get; }
        internal string GoalContext { get; }
        internal int MarksDone { get; }
        internal int MarksTotal { get; }
        internal string Timer { get; }
    }
}
