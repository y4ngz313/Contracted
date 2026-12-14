using System;
using System.Collections.Generic;
using System.Text;

namespace Y4NGZCompany.Contracts._Shared
{
    internal struct ContractHudAlertSegment
    {
        internal string Text;
        internal string Key;
        internal bool Lethal;
        // #1614 P5: what the belt's edge tracker reads (ContractHudBeltEdgeTracker). Source is the provider
        // title and stays null for posted alerts; Audible marks a line whose edges may sound; Progress counts
        // the source's finished action steps, so a count tick or a status change is never an advance.
        internal string Source;
        internal bool Audible;
        internal bool Failed;
        internal int Progress;
        internal string Identity => Key ?? Text ?? string.Empty;
    }

    /// <summary>Presentation copy only; the provider's objective and replicated state stay intact.</summary>
    internal static class ContractHudAlertText
    {
        internal static void Append(StringBuilder text, string title, in MoonContractObjective objective)
        {
            string key = objective.SignatureKey;
            string headline = null;
            if (title == "BLACKSITE RETRIEVAL")
            {
                if (key == "blacksite.inbound" || key == "blacksite.none")
                    headline = "BLACKSITE SHIP INBOUND";
                else if (key == "blacksite.deploying")
                    headline = "BLACKSITE TEAM DEPLOYING";
                else
                    title = "BLACKSITE";
            }

            if (headline == null && !key.StartsWith("cult.broadcast.", StringComparison.Ordinal))
                text.Append(title ?? string.Empty).Append(" · ");
            if (objective.IsFailed) text.Append("FAILED · ");
            text.Append(headline ?? objective.Text ?? string.Empty);
            if (objective.Kind == MoonContractObjectiveKind.Action && objective.Total > 1)
                text.Append(' ').Append(objective.Complete).Append('/').Append(objective.Total);
        }

        internal static string Identity(string title, in MoonContractObjective objective, bool lethal)
            => (title ?? string.Empty) + "|" + objective.SignatureKey
                + (objective.IsFailed ? "|failed" : objective.IsComplete ? "|complete" : "|active")
                + (lethal ? "|lethal" : string.Empty);
    }

    /// <summary>
    /// Distinguish an event from volatile copy. A newly changed source leads the pass, while
    /// every other live source remains in it. Poll order does not undo that reading position.
    /// </summary>
    internal sealed class ContractHudAlertContent
    {
        private List<ContractHudAlertSegment> _segments = new List<ContractHudAlertSegment>(6);
        private List<ContractHudAlertSegment> _next = new List<ContractHudAlertSegment>(6);
        private readonly StringBuilder _builder = new StringBuilder(160);
        private string _lead;
        internal string Pass { get; private set; } = string.Empty;
        internal bool MessageChanged { get; private set; }
        internal bool HasContent => _segments.Count != 0;

        /// <summary>#1523 H4. Whether any current segment is lethal; false once cleared.</summary>
        internal bool HasLethal
        {
            get
            {
                for (int i = 0; i < _segments.Count; i++)
                    if (_segments[i].Lethal) return true;
                return false;
            }
        }

        /// <param name="dangerHex">#1684: the colour a segment carrying <c>FAILED ·</c> is drawn in.</param>
        internal bool Set(IReadOnlyList<ContractHudAlertSegment> segments, string accentHex, string dangerHex)
        {
            _next.Clear();
            if (segments != null)
                for (int i = 0; i < segments.Count; i++)
                    if (!string.IsNullOrWhiteSpace(segments[i].Text)) _next.Add(segments[i]);

            MessageChanged = _next.Count != _segments.Count;
            int changed = -1;
            for (int i = 0; i < _next.Count; i++)
            {
                if (Find(_segments, _next[i].Identity, _next[i].Lethal) >= 0) continue;
                MessageChanged = true;
                // A new lethal warning gets the first readable position when several arrive together.
                if (changed < 0 || (!_next[changed].Lethal && _next[i].Lethal)) changed = i;
            }
            if (changed >= 0) _lead = _next[changed].Identity;
            (_segments, _next) = (_next, _segments);
            return Recolor(accentHex, dangerHex) || MessageChanged;
        }

        internal bool Recolor(string accentHex, string dangerHex)
        {
            int lead = 0;
            for (int i = 0; i < _segments.Count; i++)
                if (string.Equals(_segments[i].Identity, _lead, StringComparison.Ordinal)) { lead = i; break; }
            if (_segments.Count != 0) _lead = _segments[lead].Identity;
            _builder.Clear();
            for (int i = 0; i < _segments.Count; i++)
            {
                if (i > 0) _builder.Append("   //   ");
                ContractHudAlertSegment segment = _segments[(lead + i) % _segments.Count];
                _builder.Append("<color=").Append(segment.Failed ? dangerHex : accentHex).Append('>');
                string text = segment.Text.Trim();
                foreach (char c in text)
                    if (c != '<' && c != '>') _builder.Append(char.ToUpperInvariant(c));
                _builder.Append("</color>");
            }
            if (EqualsBuilder(_builder, Pass)) return false;
            Pass = _builder.ToString();
            return true;
        }

        internal void Clear()
        {
            _segments.Clear(); _next.Clear(); _builder.Clear();
            _lead = null; Pass = string.Empty; MessageChanged = false;
        }

        private static int Find(List<ContractHudAlertSegment> segments, string key, bool lethal)
        {
            for (int i = 0; i < segments.Count; i++)
                if (segments[i].Lethal == lethal && string.Equals(segments[i].Identity, key, StringComparison.Ordinal)) return i;
            return -1;
        }

        private static bool EqualsBuilder(StringBuilder builder, string text)
        {
            if (builder.Length != text.Length) return false;
            for (int i = 0; i < builder.Length; i++) if (builder[i] != text[i]) return false;
            return true;
        }
    }

    /// <summary>#1523 H4. The theme motion cues one belt transition raises, played in declaration order.</summary>
    [Flags]
    internal enum ContractHudBeltCues
    {
        None = 0,
        Show = 1,
        Escalate = 2,
        Warning = 4,
        Hide = 8
    }

    /// <summary>
    /// #1523 H4. Which cues a belt transition raises for an attached theme. Hidden: Hide, only when it
    /// was showing. Showing: Show when it just became active; Escalate on that first activation, a new
    /// message, or a lethal segment appearing; Warning with every Escalate that carries a lethal segment.
    /// A progress-only or recolour change raises nothing. #1523 S11: <see cref="Steady"/> replays the
    /// state those cues leave the belt in to an attachment made after them.
    /// </summary>
    internal static class ContractHudBeltCuePolicy
    {
        internal static ContractHudBeltCues For(bool wasActive, bool isActive, bool messageChanged, bool wasLethal, bool isLethal)
        {
            if (!isActive)
                return wasActive ? ContractHudBeltCues.Hide : ContractHudBeltCues.None;

            ContractHudBeltCues cues = wasActive ? ContractHudBeltCues.None : ContractHudBeltCues.Show;
            if (!wasActive || messageChanged || (isLethal && !wasLethal))
                cues |= isLethal ? ContractHudBeltCues.Escalate | ContractHudBeltCues.Warning : ContractHudBeltCues.Escalate;
            return cues;
        }

        /// <summary>
        /// #1523 S11. The cues that bring a belt attachment made after the belt's transitions (a theme
        /// switch or re-bind) to the belt's current state: Warning while a showing belt carries a lethal
        /// segment, the state <see cref="For"/>'s Warning leaves it in. Show and Escalate are one-shot
        /// entrances a fresh attachment's rest pose already covers, so they are never replayed; a hidden
        /// belt or one with no lethal segment replays nothing.
        /// </summary>
        internal static ContractHudBeltCues Steady(bool isActive, bool isLethal)
            => isActive && isLethal ? ContractHudBeltCues.Warning : ContractHudBeltCues.None;
    }

    /// <summary>#1614 P5. The belt edges one poll raises, read by the strip's entrance and the escalation cues.</summary>
    [Flags]
    internal enum ContractHudBeltEdges
    {
        None = 0,
        LineAdded = 1,
        Arrived = 2,
        Advanced = 4,
        Failed = 8
    }

    /// <summary>
    /// #1614 P5. Per-source edges between two belt polls, keyed by the provider title. A source absent from the
    /// previous poll is a new line, and an arrival when audible. A known audible source that turns failed fails;
    /// otherwise one whose finished-step count rose advances. A count tick, a status key change, a lethal flip or
    /// new copy raises nothing, and posted alerts (no source) are ignored. A source missing from a poll is
    /// forgotten, so its return arrives again; time between polls plays no part.
    /// </summary>
    internal sealed class ContractHudBeltEdgeTracker
    {
        private struct Seen
        {
            internal bool Failed;
            internal int Progress;
        }

        // Swapped each poll and cleared, never reallocated, so a steady poll allocates nothing.
        private Dictionary<string, Seen> _seen = new Dictionary<string, Seen>(4, StringComparer.Ordinal);
        private Dictionary<string, Seen> _next = new Dictionary<string, Seen>(4, StringComparer.Ordinal);

        internal ContractHudBeltEdges Observe(IReadOnlyList<ContractHudAlertSegment> segments)
        {
            ContractHudBeltEdges edges = ContractHudBeltEdges.None;
            _next.Clear();
            if (segments != null)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    ContractHudAlertSegment segment = segments[i];
                    if (segment.Source == null || _next.ContainsKey(segment.Source)) continue;
                    _next.Add(segment.Source, new Seen { Failed = segment.Failed, Progress = segment.Progress });
                    if (!_seen.TryGetValue(segment.Source, out Seen was))
                    {
                        edges |= ContractHudBeltEdges.LineAdded;
                        if (segment.Audible) edges |= ContractHudBeltEdges.Arrived;
                    }
                    else if (segment.Audible)
                    {
                        if (segment.Failed && !was.Failed) edges |= ContractHudBeltEdges.Failed;
                        else if (!segment.Failed && segment.Progress > was.Progress) edges |= ContractHudBeltEdges.Advanced;
                    }
                }
            }
            (_seen, _next) = (_next, _seen);
            return edges;
        }

        internal void Reset()
        {
            _seen.Clear();
            _next.Clear();
        }
    }

    /// <summary>Unscaled local presentation clock, independent of Unity and gameplay/network state.</summary>
    internal sealed class ContractHudAlertMotion
    {
        internal const float RevealSeconds = .35f;
        internal const float ReadSeconds = 2.5f;
        internal const float FadeOutSeconds = .12f;
        internal const float FadeInSeconds = .20f;
        internal const float ScrollUnitsPerSecond = 35f;
        // #1614 P5: a new line slides in from the card's side by half the 38-unit strip, on the card's smoothstep.
        internal const float EntranceSeconds = .3f;
        internal const float EntranceTravelUnits = 19f;
        private enum Transition { None, Out, In }
        private Transition _transition;
        private double _age, _transitionAge, _hold, _entranceAge;
        private float _fadeFrom;
        private bool _active, _entering, _enterAtSwap;
        internal double ScrollDistance { get; private set; }
        internal bool WaitingToSwap => _transition == Transition.Out;
        internal float Alpha => _active ? Clamp(_age / RevealSeconds) : 0f;
        internal float TextAlpha => _transition == Transition.Out
            ? _fadeFrom * (1f - Clamp(_transitionAge / FadeOutSeconds))
            : _transition == Transition.In ? Clamp(_transitionAge / FadeInSeconds) : 1f;
        internal float PulseGain => _active && _age >= .25 && _age < .65
            ? 1f + .16f * (float)Math.Sin(Math.PI * (_age - .25) / .4) : 1f;

        /// <summary>#1614 P5. Smoothstep of the running entrance; 1 when none runs.</summary>
        internal float EntranceProgress
        {
            get
            {
                if (!_active || !_entering) return 1f;
                float t = Clamp(_entranceAge / EntranceSeconds);
                return t * t * (3f - 2f * t);
            }
        }

        /// <summary>#1614 P5. The whole strip's entrance opacity, multiplied into <see cref="Alpha"/>; 0 while inactive.</summary>
        internal float EntranceAlpha => _active ? EntranceProgress : 0f;

        /// <summary>#1614 P5. Units the strip's own parts still sit toward the card; 0 at rest or while inactive.</summary>
        internal float EntranceOffset => _active && _entering ? (1f - EntranceProgress) * EntranceTravelUnits : 0f;

        /// <summary>
        /// #1684. Seconds into the running entrance, which the Minimal belt's bottom rule draws over; infinity once
        /// it has landed, 0 while inactive.
        /// </summary>
        internal float EntranceElapsed => !_active ? 0f : _entering ? (float)_entranceAge : float.PositiveInfinity;

        internal void Show()
        {
            Clear(); _active = true;
            _hold = (double)RevealSeconds + ReadSeconds;
            // #1614 P5: every activation enters; the reveal's own hold already outlasts the slide.
            _entering = true;
        }

        /// <param name="enter">#1614 P5: the change adds a line, so the latest copy enters at the swap.</param>
        internal void ChangeMessage(bool enter = false)
        {
            if (!_active) return;
            // #1614 P5: latched, so a line added while an older swap is pending still enters at that swap.
            _enterAtSwap |= enter;
            // A newer pending status replaces the pending copy, without indefinitely delaying its swap.
            if (WaitingToSwap) return;
            _fadeFrom = TextAlpha;
            _transition = Transition.Out;
            _transitionAge = 0;
        }

        /// <summary>
        /// #1614 P5. The direction from the strip toward the card along y: an entrance starts the strip's parts
        /// that way and slides them home. -1 when the strip's centre sits above the card's centre, else +1.
        /// </summary>
        internal static float TowardCard(float beltCenterY, float cardCenterY) => beltCenterY > cardCenterY ? -1f : 1f;

        /// <returns>True once when the old text is invisible and the adapter must install the latest copy.</returns>
        internal bool Tick(float deltaTime)
        {
            if (!_active || deltaTime <= 0f || float.IsNaN(deltaTime) || float.IsInfinity(deltaTime)) return false;
            double remaining = deltaTime;
            _age += remaining;
            // #1614 P5: a running entrance keeps its clock through a pending fade-out.
            AdvanceEntrance(remaining);
            bool swap = false;
            if (_transition == Transition.Out)
            {
                double used = Math.Min(remaining, Math.Max(0, FadeOutSeconds - _transitionAge));
                _transitionAge += used; remaining -= used;
                if (_transitionAge < FadeOutSeconds) return false;
                _transition = Transition.In; _transitionAge = 0;
                ScrollDistance = 0; _hold = ReadSeconds; swap = true;
                if (_enterAtSwap) StartEntranceAtSwap(remaining);
            }
            if (_transition == Transition.In)
            {
                double used = Math.Min(remaining, Math.Max(0, FadeInSeconds - _transitionAge));
                _transitionAge += used; remaining -= used;
                if (_transitionAge < FadeInSeconds) return swap;
                _transition = Transition.None;
            }
            double hold = Math.Min(remaining, _hold);
            _hold -= hold; remaining -= hold;
            ScrollDistance += remaining * ScrollUnitsPerSecond;
            return swap;
        }

        internal void Clear()
        {
            _active = false; _age = _transitionAge = _hold = _entranceAge = 0;
            _transition = Transition.None; _fadeFrom = 1; ScrollDistance = 0;
            _entering = _enterAtSwap = false;
        }

        // #1614 P5: the old text has faded out in place, so the new line enters now and its reading pause starts
        // once it has landed. A strip still sliding in keeps that slide instead of popping back out.
        private void StartEntranceAtSwap(double leftover)
        {
            _enterAtSwap = false;
            _hold += Math.Max(0d, (double)EntranceSeconds - FadeInSeconds);
            if (_entering) return;
            _entering = true; _entranceAge = 0;
            AdvanceEntrance(leftover);
        }

        private void AdvanceEntrance(double seconds)
        {
            if (!_entering) return;
            _entranceAge += seconds;
            if (_entranceAge >= EntranceSeconds) _entering = false;
        }

        private static float Clamp(double value) => (float)Math.Max(0, Math.Min(1, value));
    }
}
