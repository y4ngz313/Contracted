using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class ContractPerformanceReportUi
    {
        // The note labels belong to the vanilla report, which also renders without a
        // contract. What the report borrows it has to give back, so the first touch of each
        // label is snapshotted here and replayed in Restore().
        private static readonly Dictionary<TextMeshProUGUI, NoteLabelState> NoteLabelStates =
            new Dictionary<TextMeshProUGUI, NoteLabelState>();

        /// <summary>
        /// Snapshots a note label's authored presentation the first time this report touches
        /// it. Idempotent on purpose: the apply pass retries for up to 90 frames, and a
        /// snapshot taken on the second pass would record our own mutations as the original.
        /// </summary>
        internal static void CaptureNoteLabelState(TextMeshProUGUI note)
        {
            if (note == null || NoteLabelStates.ContainsKey(note))
                return;

            RectTransform rect = note.rectTransform;
            NoteLabelStates[note] = new NoteLabelState
            {
                OffsetMin = rect != null ? rect.offsetMin : Vector2.zero,
                OffsetMax = rect != null ? rect.offsetMax : Vector2.zero,
                HasRect = rect != null,
                RichText = note.richText,
                WordWrapping = note.enableWordWrapping,
                OverflowMode = note.overflowMode,
                Alignment = note.alignment,
                AutoSizing = note.enableAutoSizing,
                FontSizeMin = note.fontSizeMin,
                FontSizeMax = note.fontSizeMax,
                FontSize = note.fontSize,
                LineSpacing = note.lineSpacing,
                Margin = note.margin,
                Color = note.color,
            };
        }

        /// <summary>
        /// Hands every note label back the presentation it had before the contract report
        /// borrowed it. Without this a following vanilla (non-contract) endgame report renders
        /// with our offsets, our negative line spacing and our zeroed margin still applied.
        /// </summary>
        internal static void RestoreNoteLabelStates()
        {
            foreach (KeyValuePair<TextMeshProUGUI, NoteLabelState> pair in NoteLabelStates)
            {
                TextMeshProUGUI note = pair.Key;
                if (note == null)
                    continue;

                NoteLabelState original = pair.Value;
                note.richText = original.RichText;
                note.enableWordWrapping = original.WordWrapping;
                note.overflowMode = original.OverflowMode;
                note.alignment = original.Alignment;
                note.enableAutoSizing = original.AutoSizing;
                note.fontSizeMin = original.FontSizeMin;
                note.fontSizeMax = original.FontSizeMax;
                note.fontSize = original.FontSize;
                note.lineSpacing = original.LineSpacing;
                note.margin = original.Margin;
                note.color = original.Color;

                RectTransform rect = note.rectTransform;
                if (original.HasRect && rect != null)
                {
                    rect.offsetMin = original.OffsetMin;
                    rect.offsetMax = original.OffsetMax;
                }
            }

            NoteLabelStates.Clear();
        }

        /// <summary>
        /// Everything <see cref="ApplyPlayerNotes"/> overwrites on one vanilla note label.
        /// </summary>
        private sealed class NoteLabelState
        {
            internal Vector2 OffsetMin;
            internal Vector2 OffsetMax;
            internal bool HasRect;
            internal bool RichText;
            internal bool WordWrapping;
            internal TextOverflowModes OverflowMode;
            internal TextAlignmentOptions Alignment;
            internal bool AutoSizing;
            internal float FontSizeMin;
            internal float FontSizeMax;
            internal float FontSize;
            internal float LineSpacing;
            internal Vector4 Margin;
            internal Color Color;
        }
    }
}
