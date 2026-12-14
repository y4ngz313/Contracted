using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>Optional, per-viewer XP snapshot. Replacing a snapshot is idempotent.</summary>
    public static class PerformanceReportXpLedger
    {
        public const int ProtocolVersion = 1;

        /// <summary>
        /// The producer's source-label budget, in characters. Contracted shortens a label at a
        /// word boundary only when its line would wrap at the label's width, never with an
        /// ellipsis.
        /// </summary>
        public const int LabelBudgetChars = 19;

        /// <summary>The first line of every Notes label: vanilla's own heading.</summary>
        internal const string NotesHeader = "Notes:";

        /// <summary>
        /// Upgrades#671: the most lines a slot's Notes carry under <see cref="NotesHeader"/>, its
        /// survival fact included.
        /// </summary>
        internal const int MaxNoteLines = 3;

        private static readonly Dictionary<int, Snapshot> Players = new Dictionary<int, Snapshot>();

        /// <summary>
        /// Replaces one slot's snapshot. #1201: crew-wide keys under
        /// <see cref="PerformanceReportXpAmounts.LineKeys.CrewWidePrefix"/> never get a Notes line,
        /// but every amount, crew-wide or not, still has to fit inside <paramref name="total"/>.
        /// </summary>
        public static bool RecordSources(int playerIndex, string[] keys, string[] labels, int[] amounts, int total)
        {
            if (playerIndex < 0 || keys == null || labels == null || amounts == null
                || keys.Length != labels.Length || keys.Length != amounts.Length || total < 0)
                return false;
            var sources = new List<PerformanceReportNoteEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            long hidden = 0;
            for (int i = 0; i < keys.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(keys[i]) || amounts[i] <= 0)
                    continue;
                bool crewWide = IsCrewWideKey(keys[i]);
                if ((!crewWide && string.IsNullOrWhiteSpace(labels[i])) || !seen.Add(keys[i]))
                    continue;
                if (crewWide)
                {
                    hidden += amounts[i];
                    continue;
                }
                sources.Add(new PerformanceReportNoteEntry(labels[i], amounts[i],
                    keys[i].StartsWith("contract.", StringComparison.Ordinal) ? 100 : 80));
            }
            if (sources.Sum(source => (long)source.Amount) + hidden > total)
                return false;
            Players[playerIndex] = new Snapshot(sources, total);
            return true;
        }

        private static bool IsCrewWideKey(string key)
        {
            return key.StartsWith(PerformanceReportXpAmounts.LineKeys.CrewWidePrefix, StringComparison.OrdinalIgnoreCase);
        }

        public static void Clear(string reason = null) => Players.Clear();

        /// <summary>
        /// #1203: the debug report preview writes sample snapshots through
        /// <see cref="RecordSources"/> and must hand back exactly what was there before, so a
        /// real round afterwards sees none of it. Snapshots are immutable, so a shallow copy
        /// of the per-slot map is a complete save.
        /// </summary>
        internal static SavedState Save() => new SavedState(new Dictionary<int, Snapshot>(Players));

        internal static void Restore(SavedState state)
        {
            Players.Clear();
            if (state == null)
                return;
            foreach (KeyValuePair<int, Snapshot> pair in state.Players)
                Players[pair.Key] = pair.Value;
        }

        internal sealed class SavedState
        {
            internal readonly IReadOnlyDictionary<int, Snapshot> Players;
            internal SavedState(IReadOnlyDictionary<int, Snapshot> players) { Players = players; }
        }

        /// <summary>
        /// Upgrades#671: one slot's Notes, top to bottom: <see cref="NotesHeader"/>, then at most
        /// <see cref="MaxNoteLines"/> lines. The survival fact comes first and counts toward them
        /// (<see cref="SurvivalFactLine"/>). A slot with a positive ledger total then lists its XP
        /// sources as "label: N XP", the largest amount first and the earlier recorded on a tie;
        /// one without gets Company's top act line instead (<see cref="SecondLineWithoutLedger"/>)
        /// when it fits. No lines at all when nothing would stand under the heading: the caller
        /// then leaves the slot's own text alone.
        ///
        /// <paramref name="noteLines"/> gets the same lines under the heading, top first, for a
        /// theme's own columns: a source line as its label (shortened as the line is) and its
        /// ledger amount, every other line with no XP. It is left empty with the result.
        ///
        /// <paramref name="blockHeight"/> measures text wrapped at the label's width and fixed
        /// size. A source line is shortened only by dropping whole trailing words until it
        /// measures one line; a single remaining word is kept whole even if it wraps, and no
        /// ellipsis is added. The survival fact is never shortened or dropped. XP lines give way
        /// from the bottom while the block does not fit <paramref name="availableHeight"/>
        /// within half a unit of measurement tolerance. For a living player (no survival fact),
        /// Coroner's joke (<see cref="CoronerJoke"/>) is the last line when one or two lines of
        /// ours stand above it and it fits; with none or three it is left out.
        /// </summary>
        /// <param name="companyNotes">Company's round-stat note candidates; the survival facts are read from them.</param>
        /// <param name="companyNoteBlock">
        /// Company's own Notes block for the slot (the report's PlayerNotes entry): one line per
        /// note, best-ranked first, an act line carrying its " (N XP)" decoration.
        /// </param>
        /// <param name="foreignNote">What another mod left in the slot, its "Notes:" header stripped.</param>
        /// <param name="noteLines">Cleared, then filled with the composed lines and their XP.</param>
        internal static IReadOnlyList<string> ComposeNotes(
            int playerIndex,
            IEnumerable<PerformanceReportNoteEntry> companyNotes,
            string companyNoteBlock,
            string foreignNote,
            Func<string, float> blockHeight,
            float availableHeight,
            List<HudRoundEndNoteLine> noteLines)
        {
            // Half a unit of float noise must not cost a line that fits.
            const float Tolerance = 0.5f;
            noteLines.Clear();
            List<PerformanceReportNoteEntry> company = companyNotes != null
                ? companyNotes.ToList()
                : new List<PerformanceReportNoteEntry>();
            var lines = new List<string>(MaxNoteLines + 1) { NotesHeader };
            string fact = SurvivalFactLine(company, foreignNote);
            if (fact != null)
            {
                lines.Add(fact);
                noteLines.Add(new HudRoundEndNoteLine(fact));
            }
            // Coroner's joke stands in only for a living player: no survival fact, no cause.
            string joke = fact == null ? CoronerJoke(foreignNote) : null;

            if (!Players.TryGetValue(playerIndex, out Snapshot snapshot) || snapshot.Total <= 0)
            {
                string second = SecondLineWithoutLedger(companyNoteBlock, company);
                if (second != null && blockHeight(string.Join("\n", lines) + "\n" + second) <= availableHeight + Tolerance)
                {
                    lines.Add(second);
                    noteLines.Add(new HudRoundEndNoteLine(second));
                }
                AppendJoke(lines, noteLines, joke, blockHeight, availableHeight + Tolerance);
                return lines.Count > 1 ? lines : (IReadOnlyList<string>)Array.Empty<string>();
            }

            // The largest sources that fit under the fact, ranked by amount with stable ties.
            IReadOnlyList<PerformanceReportNoteEntry> sources = snapshot.Sources;
            int room = MaxNoteLines - (lines.Count - 1);
            Span<int> ranked = stackalloc int[MaxNoteLines];
            int rankedCount = 0;
            for (int i = 0; i < sources.Count; i++)
            {
                // Only a strictly larger amount moves up, so the earlier recorded source keeps a tie.
                int rank = rankedCount;
                while (rank > 0 && sources[i].Amount > sources[ranked[rank - 1]].Amount)
                {
                    if (rank < room)
                        ranked[rank] = ranked[rank - 1];
                    rank--;
                }
                if (rank < room)
                {
                    ranked[rank] = i;
                    rankedCount = Math.Min(rankedCount + 1, room);
                }
            }

            int headCount = lines.Count;
            float oneLine = blockHeight(NotesHeader) + Tolerance;
            for (int rank = 0; rank < rankedCount; rank++)
            {
                PerformanceReportNoteEntry source = sources[ranked[rank]];
                lines.Add(SourceNoteLine(source, blockHeight, oneLine, out string label));
                noteLines.Add(new HudRoundEndNoteLine(label, source.Amount));
            }

            // With one-line rows the vanilla slot always fits the heading and three lines (45.35 of
            // its 55.83 units, ReportLayout), so this only drops a line when one wraps.
            while (lines.Count > headCount && blockHeight(string.Join("\n", lines)) > availableHeight + Tolerance)
            {
                lines.RemoveAt(lines.Count - 1);
                noteLines.RemoveAt(noteLines.Count - 1);
            }

            AppendJoke(lines, noteLines, joke, blockHeight, availableHeight + Tolerance);
            return lines.Count > 1 ? lines : (IReadOnlyList<string>)Array.Empty<string>();
        }

        // "label: N XP", the label cut back a whole word at a time while the line measures more
        // than one line; <paramref name="label"/> is the label as the line shows it.
        private static string SourceNoteLine(
            PerformanceReportNoteEntry source, Func<string, float> blockHeight, float oneLineHeight, out string label)
        {
            ReadOnlySpan<char> words = source.Label.AsSpan();
            string suffix = ": " + FormatAmount(source.Amount);
            label = source.Label;
            string row = label + suffix;
            while (blockHeight(row) > oneLineHeight)
            {
                int lastWord = words.LastIndexOf(' ');
                if (lastWord < 0)
                    break;
                words = words.Slice(0, lastWord).TrimEnd(",;:- ".AsSpan());
                label = words.ToString();
                row = label + suffix;
            }
            return row;
        }

        /// <summary>
        /// #1614 (D2): the one place that decides what a slot without a ledger total - no
        /// snapshot, as in Contracted without Upgrades - shows under its survival fact: the
        /// top-ranked act line of Company's own Notes block, without its bullet or its " (N XP)"
        /// decoration. Returning null instead leaves such a slot with its survival fact alone.
        /// </summary>
        private static string SecondLineWithoutLedger(string companyNoteBlock, List<PerformanceReportNoteEntry> companyNotes)
        {
            foreach (string line in (companyNoteBlock ?? string.Empty).Split('\n'))
            {
                var note = new PerformanceReportNoteEntry(XpDecoration.Replace(line, string.Empty), 0, 0);
                if (note.Label.Length > 0 && !IsCompanySurvivalFact(note, companyNotes))
                    return note.NoteLine;
            }

            return null;
        }

        // The stock composer fits a TMP label. A theme has separate note and XP columns, so compose
        // independently from the same immutable ledger and never truncate it to the stock label's height.
        internal static void ComposeThemeNotes(int slot, List<PerformanceReportNoteEntry> company,
            string companyBlock, string foreign, string original, List<HudRoundEndNoteLine> into)
        {
            into.Clear();
            string fact = SurvivalFactLine(company, foreign);
            HudRoundEndNotes.AppendDistinct(fact, into);
            HudRoundEndNotes.AppendAwards(original ?? foreign, into);
            string act = SecondLineWithoutLedger(companyBlock, company);
            if (Players.TryGetValue(slot, out Snapshot snapshot) && snapshot.Total > 0)
            {
                foreach (var source in snapshot.Sources.OrderByDescending(s => s.Amount))
                {
                    if (string.Equals(source.Label, act, StringComparison.OrdinalIgnoreCase))
                        act = null;
                    into.Add(new HudRoundEndNoteLine(source.Label, source.Amount));
                }
            }
            HudRoundEndNotes.AppendDistinct(act, into);
            if (fact == null)
                HudRoundEndNotes.AppendDistinct(CoronerJoke(foreign), into);
        }

        // The decoration PerformanceReportXpAmounts.FormatSuffix appends to a paid line.
        private static readonly System.Text.RegularExpressions.Regex XpDecoration =
            new System.Text.RegularExpressions.Regex(@"\s*\(\d+ XP\)\s*$");

        // Company's death or disconnection line heads its own block; it is the survival fact,
        // or gave way to a Coroner cause, and never doubles as the act line under it.
        private static bool IsCompanySurvivalFact(PerformanceReportNoteEntry note, List<PerformanceReportNoteEntry> companyNotes)
        {
            foreach (PerformanceReportNoteEntry candidate in companyNotes)
            {
                if (candidate.IsSurvivalFact && string.Equals(candidate.Label, note.Label, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>The amount's text: "45 XP". IBM 3270 SDF has no U+002B glyph (#1199).</summary>
        private static string FormatAmount(int amount)
        {
            return Math.Max(0, amount).ToString(CultureInfo.InvariantCulture) + " XP";
        }

        /// <summary>
        /// The slot's survival fact line, or null. Upgrades#671 (Q2): a Coroner cause of death
        /// replaces Company's own survival facts (<see cref="CoronerCause"/>); otherwise
        /// Company's highest-ranked fact stands, without a bullet.
        /// </summary>
        private static string SurvivalFactLine(List<PerformanceReportNoteEntry> companyNotes, string foreignNote)
        {
            string cause = CoronerCause(foreignNote);
            if (cause != null)
                return cause;

            PerformanceReportNoteEntry? fact = null;
            foreach (PerformanceReportNoteEntry note in companyNotes)
            {
                if (note.IsSurvivalFact && note.Label.Length > 0 && (!fact.HasValue || Outranks(note, fact.Value)))
                    fact = note;
            }

            return fact.HasValue ? fact.Value.NoteLine : null;
        }

        /// <summary>
        /// Coroner's cause of death as one line, or null: only when the slot's text names a cause
        /// of death in any of Coroner's languages (<see cref="CauseHeadings"/>), its last body line
        /// that is not a heading or an XP line - Upgrades' or an older Contracted's, written before
        /// the report captured the slot, in any of their formats. Rich-text tags (the label draws
        /// with rich text off), one leading bullet and a leading cause heading are dropped, so only
        /// the cause sentence is left (its period stays); a line with no sentence names no cause
        /// and the walk goes on up.
        /// </summary>
        private static string CoronerCause(string foreignNote)
        {
            if (!HoldsCauseHeading(foreignNote))
                return null;

            string[] foreignLines = foreignNote.Replace("\r", "").Split('\n');
            for (int i = foreignLines.Length - 1; i >= 0; i--)
            {
                string line = RichTextTag.Replace(foreignLines[i], string.Empty).Trim();
                if (XpLine.IsMatch(line))
                    continue;

                if (line.StartsWith("*", StringComparison.Ordinal))
                    line = line.Substring(1).TrimStart();
                int heading = CauseHeadingLength(line);
                if (heading > 0)
                    line = line.Substring(heading).Trim();

                if (line.EndsWith(":", StringComparison.Ordinal) || line.TrimStart('>', ' ').TrimEnd('.').Length == 0)
                    continue;

                return line;
            }

            return null;
        }

        /// <summary>
        /// Coroner's joke for a living player, or null: the one row another mod left under the
        /// heading, once heading rows, XP rows and blank rows are set aside, when it starts with
        /// a bullet and is not one of vanilla's four awards. A cause heading anywhere means the
        /// slot belongs to a dead player's cause, not a joke. The text comes back without its
        /// bullet or rich-text tags.
        /// </summary>
        private static string CoronerJoke(string foreignNote)
        {
            if (string.IsNullOrEmpty(foreignNote))
                return null;

            string row = null;
            foreach (string raw in foreignNote.Replace("\r", "").Split('\n'))
            {
                string line = RichTextTag.Replace(raw, string.Empty).Trim();
                string body = line.StartsWith("*", StringComparison.Ordinal) ? line.Substring(1).TrimStart() : line;
                if (CauseHeadingLength(body) > 0)
                    return null;

                if (line.Length == 0 || line.EndsWith(":", StringComparison.Ordinal)
                    || line.EndsWith("\uFF1A", StringComparison.Ordinal) || XpLine.IsMatch(line))
                    continue;

                if (row != null)
                    return null;
                row = line;
            }

            if (row == null || !row.StartsWith("*", StringComparison.Ordinal))
                return null;

            string joke = row.Substring(1).Trim();
            return joke.Length > 0 && Array.IndexOf(VanillaAwards, joke) < 0 ? joke : null;
        }

        // Coroner 2.4.2, BepInEx/config/EliteMasterEric-Coroner/Strings_<lang>.xml, UICauseOfDeath:
        // en-us and test, de, es, fr, hu, it, ko, nl, pt-br, ru, zh-cn.
        private static readonly string[] CauseHeadings =
        {
            "Cause of Death:", "Todesursache:", "Causa de la muerte:", "Cause de la mort:", "Halál oka:",
            "Causa della Morte:", "사망 원인:", "Doodsoorzaak:", "Causa da Morte:", "Причина смерти:", "死因:",
        };

        // The awards vanilla writes under "Notes:" (StartOfRound.GetEndOfRoundStatsAwards).
        private static readonly string[] VanillaAwards =
        {
            "The laziest employee.", "The most paranoid employee.", "Sustained the most injuries.", "Most profitable",
        };

        // A heading without its colon is enough to say the text names a cause of death.
        private static bool HoldsCauseHeading(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            foreach (string heading in CauseHeadings)
            {
                if (text.AsSpan().IndexOf(heading.AsSpan(0, heading.Length - 1), StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        // The length of the cause heading the line starts with, or 0.
        private static int CauseHeadingLength(string line)
        {
            foreach (string heading in CauseHeadings)
            {
                if (line.StartsWith(heading, StringComparison.OrdinalIgnoreCase))
                    return heading.Length;
            }

            return 0;
        }

        // The joke is the last line and fits only while it leaves room: one or two lines of ours
        // above it, and the block inside the slot.
        private static void AppendJoke(
            List<string> lines, List<HudRoundEndNoteLine> noteLines, string joke, Func<string, float> blockHeight, float limit)
        {
            int ours = lines.Count - 1;
            if (joke != null && ours >= 1 && ours < MaxNoteLines
                && blockHeight(string.Join("\n", lines) + "\n" + joke) <= limit)
            {
                lines.Add(joke);
                noteLines.Add(new HudRoundEndNoteLine(joke));
            }
        }

        private static readonly System.Text.RegularExpressions.Regex RichTextTag =
            new System.Text.RegularExpressions.Regex("<[^>]*>");

        // An XP line once its tags are gone: "label: 45 XP" or "label (45 XP)".
        private static readonly System.Text.RegularExpressions.Regex XpLine =
            new System.Text.RegularExpressions.Regex(@"\d+ XP\)?$");

        // Higher priority first, then the larger amount; the earlier note keeps a tie.
        private static bool Outranks(PerformanceReportNoteEntry note, PerformanceReportNoteEntry other)
        {
            return note.Priority > other.Priority || (note.Priority == other.Priority && note.Amount > other.Amount);
        }

        internal sealed class Snapshot
        {
            internal readonly IReadOnlyList<PerformanceReportNoteEntry> Sources;
            internal readonly int Total;
            internal Snapshot(IReadOnlyList<PerformanceReportNoteEntry> sources, int total)
            { Sources = sources; Total = total; }
        }
    }

    internal readonly struct PerformanceReportNoteEntry
    {
        internal readonly string Label;
        internal readonly int Amount;
        internal readonly int Priority;
        internal PerformanceReportNoteEntry(string label, int amount, int priority)
        {
            string plain = System.Net.WebUtility.HtmlDecode(
                System.Text.RegularExpressions.Regex.Replace(label ?? string.Empty, "<[^>]*>", string.Empty));
            Label = System.Text.RegularExpressions.Regex.Replace(plain, @"\s+", " ")
                .Trim().TrimStart('>', '*', ' ').TrimEnd('.');
            Amount = Math.Max(0, amount);
            Priority = priority;
        }

        /// <summary>Company's death and disconnection lines (<c>BuildXpNoteCandidates</c>).</summary>
        internal const int SurvivalFactPriority = 900;

        /// <summary>
        /// #1200: a death or a disconnection. It stays on the Notes label whatever the room and
        /// is never shortened.
        /// </summary>
        internal bool IsSurvivalFact => Priority >= SurvivalFactPriority;

        /// <summary>
        /// The Notes line for a survival fact or a Company act: its label, without a bullet
        /// (Upgrades#671). XP source lines carry their amounts separately in
        /// <see cref="PerformanceReportXpLedger"/>.
        /// </summary>
        internal string NoteLine => Label;
    }
}
