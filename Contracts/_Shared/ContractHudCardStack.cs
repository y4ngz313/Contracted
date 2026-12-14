using System;
using System.Collections.Generic;
using System.Text;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>#1684. The colours the stack's rich text writes, as TMP hex strings with their '#'.</summary>
    internal readonly struct ContractHudStackInks
    {
        internal readonly string Accent;
        internal readonly string White;
        internal readonly string Dim;
        internal readonly string DimWhite;
        internal readonly string Danger;

        internal ContractHudStackInks(string accent, string white, string dim, string dimWhite, string danger)
        {
            Accent = accent;
            White = white;
            Dim = dim;
            DimWhite = dimWhite;
            Danger = danger;
        }
    }

    /// <summary>#1684. The marker the line art draws in front of a stack line.</summary>
    internal enum ContractHudStackMarker
    {
        None = 0,
        /// <summary>The square checkbox of a main action row.</summary>
        Checkbox = 1,
        /// <summary>The hollow diamond of an optional sub row, filled when complete.</summary>
        Diamond = 2,
        /// <summary>The warning glyph of a fault sub row.</summary>
        Warning = 3,
    }

    /// <summary>#1684. What a stack line is, which names how far in its text starts.</summary>
    internal enum ContractHudStackLine
    {
        Title = 0,
        Main = 1,
        Status = 2,
        SubHeader = 3,
        SubRow = 4,
        SubCompact = 5,
        FaultRow = 6,
        FaultCompact = 7,
    }

    /// <summary>
    /// #1684. What the Vanilla card styles draw from one poll of the displayed contract: the main row (two for the
    /// Blackout pair), the live status lines under it (timers first), whether the contract is voided and whether
    /// the title is struck. <see cref="Compose"/> refills it in place, so a cached stack costs no allocation.
    /// </summary>
    internal sealed class ContractHudCardStack
    {
        private readonly List<MoonContractObjective> _main = new List<MoonContractObjective>(2);
        private readonly List<MoonContractObjective> _status = new List<MoonContractObjective>(4);

        /// <summary>One row, or the Blackout pair's two.</summary>
        internal IReadOnlyList<MoonContractObjective> MainRows => _main;

        /// <summary>Live status rows other than the main row: clock-valued ones first, otherwise in list order.</summary>
        internal IReadOnlyList<MoonContractObjective> StatusRows => _status;

        /// <summary><c>Contract voided.</c> closes the status block (a failed main row, not the departed drive).</summary>
        internal bool Voided { get; private set; }

        /// <summary>The departed Shadow Raid drive: the title is struck and the row is the whole body.</summary>
        internal bool TitleStruck { get; private set; }

        /// <summary>
        /// Rebuilds the stack for <paramref name="displayed"/> from its <paramref name="objectives"/> after the
        /// completion pins: the salvage row for no contract; the Blackout pair; Objectives complete when nothing is
        /// left; else the selected row, a failed one first.
        /// </summary>
        internal void Compose(MoonContractType displayed, IReadOnlyList<MoonContractObjective> objectives)
        {
            _main.Clear();
            _status.Clear();
            Voided = false;
            TitleStruck = false;
            // Salvage never reads the contract rows, as the legacy body: its own scrap tally stays off the card.
            if (displayed == MoonContractType.None)
            {
                _main.Add(ContractHudCardRows.Salvage);
                return;
            }
            MoonContractObjective[] pair = ContractHudObjectivePresentation.BlackoutPair(objectives);
            if (pair != null)
            {
                _main.Add(pair[0]);
                _main.Add(pair[1]);
            }
            else
            {
                MoonContractObjective? selected = ContractHudObjectivePresentation.Select(objectives);
                if (!selected.HasValue)
                {
                    _main.Add(ContractHudCardStackComposer.AllCompleteRow);
                    return;
                }
                _main.Add(selected.Value);
                TitleStruck = ContractHudObjectivePresentation.IsDriveDeparted(selected.Value);
                Voided = ContractHudObjectivePresentation.AppendsVoidedLine(selected.Value);
                if (TitleStruck) return;
            }
            AddStatusRows(objectives);
        }

        private void AddStatusRows(IReadOnlyList<MoonContractObjective> objectives)
        {
            if (objectives == null) return;
            // A live status main row (Select found no action) is the first live status row; it is not repeated.
            MoonContractObjective first = _main[0];
            bool skipFirst = _main.Count == 1 && IsLiveStatus(first);
            for (int pass = 0; pass < 2; pass++)
            {
                bool skipping = skipFirst;
                for (int i = 0; i < objectives.Count; i++)
                {
                    MoonContractObjective row = objectives[i];
                    if (!IsLiveStatus(row)) continue;
                    if (skipping)
                    {
                        skipping = false;
                        continue;
                    }
                    if (ContractHudCardStackComposer.IsTimer(row) == (pass == 0))
                        _status.Add(row);
                }
            }
        }

        internal static bool IsLiveStatus(in MoonContractObjective row)
            => row.Kind == MoonContractObjectiveKind.Status && !row.IsComplete && !row.IsFailed;
    }

    /// <summary>
    /// #1684. The Vanilla card styles' text: the stack's rows and the in-card sections as TMP rich text, their
    /// plain texts for measuring and change detection, and how far in each line starts. Invisible <c>[ ]</c>,
    /// <c>[X]</c> and <c>[!]</c> carry the markers ContractHudLineArt draws. Engine-free so
    /// ContractHudPresentationRegression links it.
    /// </summary>
    internal static class ContractHudCardStackComposer
    {
        internal const string VoidedText = "Contract voided.";

        /// <summary>The title line: the 36-unit icon and an 8-unit gap before the title text.</summary>
        internal const float TitleIconUnits = 36f;
        internal const float TitleIconGapUnits = 8f;

        /// <summary>Main, status and sub header text starts here; a main marker sits at 0.</summary>
        internal const float RowIndentUnits = 32f;

        /// <summary>Sub row text starts here; its marker sits at <see cref="RowIndentUnits"/>.</summary>
        internal const float SubRowIndentUnits = 64f;

        internal const string Separator = " \u00B7 ";

        /// <summary>The main row when every objective is done.</summary>
        internal static readonly MoonContractObjective AllCompleteRow = new MoonContractObjective(ContractHudCardRows.AllComplete, 1, 1);

        // Poll-time joins only; the HUD composes on the Unity main thread.
        private static readonly StringBuilder Builder = new StringBuilder(256);

        /// <summary>A new stack for one poll; the live card refills a cached one through <see cref="ContractHudCardStack.Compose"/>.</summary>
        internal static ContractHudCardStack Compose(MoonContractType displayed, IReadOnlyList<MoonContractObjective> objectives)
        {
            var stack = new ContractHudCardStack();
            stack.Compose(displayed, objectives);
            return stack;
        }

        /// <summary>
        /// A countdown sorts first among status lines: its key ends with <c>.timer</c>, or the text after its last
        /// <c> · </c> (the whole text without one) reads <c>m:ss</c>, <c>mm:ss</c> or <c>--:--</c>.
        /// </summary>
        internal static bool IsTimer(in MoonContractObjective row)
            => (row.Key != null && row.Key.EndsWith(".timer", StringComparison.Ordinal)) || ClockStart(row.Text) >= 0;

        /// <summary>
        /// Where the clock <paramref name="text"/> ends on starts: the text after its last <c> · </c> (the whole text
        /// without one) when it reads <c>m:ss</c>, <c>mm:ss</c> or <c>--:--</c>; -1 when it reads no clock.
        /// </summary>
        internal static int ClockStart(string text)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            int separator = text.LastIndexOf(Separator, StringComparison.Ordinal);
            int start = separator < 0 ? 0 : separator + Separator.Length;
            return IsClock(text, start) ? start : -1;
        }

        /// <summary>A row's text with its k/n counter on a counted action; a status row never carries one.</summary>
        internal static string MainText(in MoonContractObjective row)
            => row.Kind == MoonContractObjectiveKind.Status
                ? ContractHudObjectivePresentation.Escape(row.Text)
                : ContractHudObjectivePresentation.WithCounter(row);

        internal static string StatusText(in MoonContractObjective row) => ContractHudObjectivePresentation.Escape(row.Text);

        /// <summary>A status main row draws no box unless it failed.</summary>
        internal static ContractHudStackMarker MainMarker(in MoonContractObjective row)
            => row.Kind == MoonContractObjectiveKind.Status && !row.IsFailed ? ContractHudStackMarker.None : ContractHudStackMarker.Checkbox;

        /// <summary>Failed reads Danger, or Dim when lost; a live lethal row Danger; complete Dim; else White.</summary>
        internal static string MainTint(in MoonContractObjective row, in ContractHudStackInks inks)
            => row.IsFailed ? (row.Lost ? inks.Dim : inks.Danger)
                : row.Lethal ? inks.Danger
                : row.IsComplete ? inks.Dim
                : inks.White;

        /// <summary>One main row line at the 32-unit indent, its marker (if any) at 0.</summary>
        internal static string FormatMainRow(in MoonContractObjective row, in ContractHudStackInks inks)
        {
            string tint = MainTint(row, inks);
            string text = MainText(row);
            if (MainMarker(row) == ContractHudStackMarker.None)
                return "<indent=32><color=" + tint + ">" + text + "</color></indent>";
            return "<indent=32><pos=0><alpha=#00>" + MarkerChars(row) + "<alpha=#FF><pos=32><color=" + tint + ">"
                + text + "</color></indent>";
        }

        /// <summary>The ObjectiveText body: each main row, one per line.</summary>
        internal static string FormatMainRows(ContractHudCardStack stack, in ContractHudStackInks inks)
        {
            if (stack == null || stack.MainRows.Count == 0) return string.Empty;
            if (stack.MainRows.Count == 1) return FormatMainRow(stack.MainRows[0], inks);
            Builder.Length = 0;
            for (int i = 0; i < stack.MainRows.Count; i++)
            {
                if (i > 0) Builder.Append('\n');
                Builder.Append(FormatMainRow(stack.MainRows[i], inks));
            }
            return Builder.ToString();
        }

        /// <summary>The StatusText body: the status lines in Dim, then <c>Contract voided.</c>; empty when neither.</summary>
        internal static string FormatStatusBlock(ContractHudCardStack stack, in ContractHudStackInks inks)
        {
            if (stack == null || (stack.StatusRows.Count == 0 && !stack.Voided)) return string.Empty;
            Builder.Length = 0;
            for (int i = 0; i < stack.StatusRows.Count; i++)
                AppendStatusLine(StatusText(stack.StatusRows[i]), inks);
            if (stack.Voided)
                AppendStatusLine(VoidedText, inks);
            return Builder.ToString();
        }

        /// <summary>An in-card section's header (<c>ContractHudSideSection.Header()</c> owns the wording), escaped like row text.</summary>
        internal static string SubHeaderText(ContractHudSideKind kind, string title)
            => ContractHudObjectivePresentation.Escape(ContractHudSideSection.Header(kind, title));

        internal static string SubRowText(in MoonContractObjective row) => MainText(row);

        internal static ContractHudStackMarker SubMarker(ContractHudSideKind kind)
            => kind == ContractHudSideKind.Fault ? ContractHudStackMarker.Warning : ContractHudStackMarker.Diamond;

        /// <summary>
        /// An in-card section:
        /// - Optional: expanded, the Dim header at 32 over the DimWhite row at 64 with its marker at 32; compact, one
        ///   line <c>header · row</c> at 64.
        /// - Fault (#2226 D2): high-contrast Danger header (<c>FAILURE · SHIP POWER</c>) and White fault row at
        ///   <c>indent=32</c> with its <c>[!]</c> warning marker at 0 (replacing dimmed <c>indent=64</c>).
        /// A dimmed (recovered) section is Dim throughout.
        /// </summary>
        internal static string FormatSubBlock(ContractHudSideKind kind, string title, in MoonContractObjective row,
            bool compact, bool dimmed, in ContractHudStackInks inks)
        {
            string header = SubHeaderText(kind, title);
            string text = SubRowText(row);
            if (kind == ContractHudSideKind.Fault)
            {
                string faultHeaderInk = dimmed ? inks.Dim : inks.Danger;
                string faultRowInk = dimmed ? inks.Dim : inks.White;
                string faultMarker = row.IsComplete ? "[X]" : "[!]";
                if (compact)
                    return "<indent=32><pos=0><alpha=#00>" + faultMarker + "<alpha=#FF><pos=32><color=" + faultHeaderInk + ">"
                        + header + "</color><color=" + faultRowInk + ">" + Separator + text + "</color></indent>";
                return "<indent=32><color=" + faultHeaderInk + ">" + header + "</color>\n"
                    + "<indent=32><pos=0><alpha=#00>" + faultMarker + "<alpha=#FF><pos=32><color=" + faultRowInk + ">"
                    + text + "</color></indent>";
            }

            string rowInk = dimmed ? inks.Dim : inks.DimWhite;
            string marker = row.IsComplete ? "[X]" : "[ ]";
            if (compact)
                return "<indent=64><pos=32><alpha=#00>" + marker + "<alpha=#FF><pos=64><color=" + inks.Dim + ">" + header
                    + "</color><color=" + rowInk + ">" + Separator + text + "</color></indent>";
            return "<indent=32><color=" + inks.Dim + ">" + header + "</color>\n"
                + "<indent=64><pos=32><alpha=#00>" + marker + "<alpha=#FF><pos=64><color=" + rowInk + ">" + text
                + "</color></indent>";
        }

        internal static ContractHudStackLine SubLineKind(ContractHudSideKind kind, bool compact)
        {
            if (kind == ContractHudSideKind.Fault)
                return compact ? ContractHudStackLine.FaultCompact : ContractHudStackLine.FaultRow;
            return compact ? ContractHudStackLine.SubCompact : ContractHudStackLine.SubRow;
        }

        /// <summary>Units from the card's inner left edge to where a line's text starts.</summary>
        internal static float LineIndent(ContractHudStackLine line)
        {
            switch (line)
            {
                case ContractHudStackLine.Title:
                    return TitleIconUnits + TitleIconGapUnits;
                case ContractHudStackLine.SubRow:
                case ContractHudStackLine.SubCompact:
                    return SubRowIndentUnits;
                default:
                    return RowIndentUnits;
            }
        }

        /// <summary>A line's width for the card width rule: its indent plus its measured text (NaN or negative reads 0).</summary>
        internal static float LineExtent(ContractHudStackLine line, float textWidth)
            => LineIndent(line) + (textWidth > 0f ? textWidth : 0f);

        private static void AppendStatusLine(string text, in ContractHudStackInks inks)
        {
            if (Builder.Length > 0) Builder.Append('\n');
            Builder.Append("<indent=32><color=").Append(inks.Dim).Append('>').Append(text).Append("</color>");
        }

        private static string MarkerChars(in MoonContractObjective row)
            => row.IsFailed ? "[!]" : row.IsComplete ? "[X]" : "[ ]";

        // m:ss, mm:ss or --:-- from start to the end of the text.
        private static bool IsClock(string text, int start)
        {
            int length = text.Length - start;
            if (length == 5 && string.CompareOrdinal(text, start, "--:--", 0, 5) == 0) return true;
            if (length != 4 && length != 5) return false;
            int colon = text.Length - 3;
            if (text[colon] != ':') return false;
            for (int i = start; i < text.Length; i++)
                if (i != colon && (text[i] < '0' || text[i] > '9')) return false;
            return true;
        }
    }
}
