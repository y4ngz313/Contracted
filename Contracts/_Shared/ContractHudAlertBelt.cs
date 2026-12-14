using System;
using System.Collections.Generic;
using System.Globalization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Separate native-font event strip. Arrive, hold for reading, then scroll; semantic
    /// changes cross-fade at the start, while live counters and scrambling keep moving. The
    /// belt is its own nested canvas so its per-frame motion does not re-batch the vanilla HUD.
    /// </summary>
    internal sealed class ContractHudAlertBelt
    {
        internal const float Height = 38f;
        private const float LabelFontSize = 22f;
        private const float LoopGap = 64f;
        private RectTransform _root;
        private CanvasGroup _group, _textGroup;
        private ContractHudLineArt _warningIcon;
        private readonly List<Image> _frame = new List<Image>(4);
        private RectTransform _labelRect;
        private TextMeshProUGUI _label;
        private readonly ContractHudAlertContent _content = new ContractHudAlertContent();
        private readonly ContractHudAlertMotion _motion = new ContractHudAlertMotion();
        private float _passWidth, _stripWidth;
        private bool _active;
        private float _lastAppliedAlpha = -1f, _lastTextAlpha = -1f;
        private float _lastAppliedX = float.NaN;
        private Color _lastFrameTint, _lastIconTint;
        // The card the strip slides from, and the direct _root children Contracted itself builds
        // (backing, four frame edges, ticker viewport, warning marker); theme chrome under _root never slides.
        private RectTransform _card;
        private readonly RectTransform[] _entranceParts = new RectTransform[7];
        private float _entranceSign = -1f, _entranceHeight = Height, _entranceShift;
        private readonly ContractHudBeltEdgeTracker _edges = new ContractHudBeltEdgeTracker();
        private bool _enterPending;
        // The posted alerts (no source) the last observed poll carried; swapped and cleared, never reallocated.
        private List<string> _postedSeen = new List<string>(4), _postedNext = new List<string>(4);
        // The card style's chrome, through colour alpha and BeltBottom's right anchor only; the themes own
        // `enabled` on these Images and dock through _root. Themed and Framed keep the full frame.
        private const float BackingAlpha = .12f;
        private Image _backing;
        private RectTransform _bottomRule;
        private ContractCardPresentation _style = ContractCardPresentation.Themed;
        private bool _styleDirty = true;
        private float _ruleFill = 1f;

        internal bool IsActive => _active;
        // The view a theme's EscalationBelt renderer attaches to (ContractHudThemeBinding).
        internal Transform Root => _root;
        // The last content change's reading, for the theme cue policy (ContractHudBeltCuePolicy).
        internal bool MessageChanged => _content.MessageChanged;
        internal bool HasLethal => _content.HasLethal;
        // The single-pass message, for the card source (empty while nothing is posted).
        internal string PassText => _content.Pass;
        /// <summary>
        /// One call per transition that raises theme cues (activation, a new message, a lethal
        /// segment appearing, hiding an active strip); never for a change that raises none.
        /// </summary>
        internal Action<ContractHudBeltCues> CuesRaised;

        /// <summary>
        /// The cues that bring a belt attachment made after this strip's transitions to its
        /// current state (<see cref="ContractHudBeltCuePolicy.Steady"/>).
        /// </summary>
        internal ContractHudBeltCues SteadyCues() => ContractHudBeltCuePolicy.Steady(_active, HasLethal);

        internal void Build(Transform parent, Action<TextMeshProUGUI> assignFont)
        {
            _content.Clear(); _motion.Clear(); _frame.Clear();
            _active = false;
            _passWidth = _stripWidth = 0f;
            _lastAppliedAlpha = _lastTextAlpha = -1f;
            _lastAppliedX = float.NaN;
            _lastFrameTint = _lastIconTint = Color.clear;
            _entranceShift = 0f; _enterPending = false;
            _styleDirty = true; _ruleFill = 1f;
            _card = parent as RectTransform;
            var rootGo = new GameObject("AlertBelt");
            rootGo.transform.SetParent(parent, false);
            _root = rootGo.AddComponent<RectTransform>();
            _root.anchorMin = new Vector2(0f, 1f);
            _root.anchorMax = Vector2.one;
            _root.pivot = new Vector2(.5f, 1f);
            // The belt animates every frame; a nested canvas keeps that re-batch out of the vanilla HUD canvas.
            rootGo.AddComponent<Canvas>();
            _group = rootGo.AddComponent<CanvasGroup>();
            _group.interactable = false; _group.blocksRaycasts = false; _group.alpha = 0f;

            // Authored card units: at the resting 0.75 scale these are 1.5px / 3px at 1080p.
            var backing = CreateImage(rootGo.transform, "BeltBacking", Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            backing.color = new Color(0f, 0f, 0f, BackingAlpha);
            _backing = backing;
            _frame.Add(CreateImage(rootGo.transform, "BeltLeft", Vector2.zero, Vector2.up, Vector2.zero, new Vector2(4f, 0f)));
            _frame.Add(CreateImage(rootGo.transform, "BeltTop", Vector2.up, Vector2.one, new Vector2(0f, -2f), Vector2.zero));
            _frame.Add(CreateImage(rootGo.transform, "BeltRight", Vector2.right, Vector2.one, new Vector2(-2f, 0f), Vector2.zero));
            _frame.Add(CreateImage(rootGo.transform, "BeltBottom", Vector2.zero, Vector2.right, Vector2.zero, new Vector2(0f, 2f)));
            _bottomRule = _frame[3].rectTransform;

            var viewportGo = new GameObject("TickerViewport", typeof(RectTransform), typeof(RectMask2D));
            viewportGo.transform.SetParent(rootGo.transform, false);
            var viewport = viewportGo.GetComponent<RectTransform>();
            viewport.anchorMin = Vector2.zero; viewport.anchorMax = Vector2.one;
            viewport.offsetMin = new Vector2(40f, 3f); viewport.offsetMax = new Vector2(-8f, -3f);
            _textGroup = viewportGo.AddComponent<CanvasGroup>();
            _textGroup.interactable = false; _textGroup.blocksRaycasts = false;

            var warningGo = new GameObject("WarningMarker", typeof(RectTransform));
            warningGo.transform.SetParent(rootGo.transform, false);
            _warningIcon = warningGo.AddComponent<ContractHudLineArt>();
            _warningIcon.Icon = ContractHudLineArt.Shape.Warning;
            _warningIcon.raycastTarget = false;
            var warningRect = _warningIcon.rectTransform;
            warningRect.anchorMin = warningRect.anchorMax = new Vector2(0f, .5f);
            warningRect.pivot = new Vector2(0f, .5f);
            warningRect.anchoredPosition = new Vector2(9f, 0f);
            warningRect.sizeDelta = new Vector2(23f, 23f);
            _entranceParts[0] = backing.rectTransform;
            for (int i = 0; i < _frame.Count; i++) _entranceParts[1 + i] = _frame[i].rectTransform;
            _entranceParts[5] = viewport;
            _entranceParts[6] = warningRect;

            var labelGo = new GameObject("BeltLabel");
            labelGo.transform.SetParent(viewport, false);
            _label = labelGo.AddComponent<TextMeshProUGUI>();
            _label.fontSize = LabelFontSize;
            _label.fontStyle = FontStyles.Normal;
            _label.characterSpacing = 0f;
            _label.alignment = TextAlignmentOptions.MidlineLeft;
            _label.enableWordWrapping = false;
            _label.overflowMode = TextOverflowModes.Overflow;
            _label.richText = true;
            _label.raycastTarget = false;
            _labelRect = _label.rectTransform;
            _labelRect.anchorMin = Vector2.zero;
            _labelRect.anchorMax = Vector2.up;
            _labelRect.pivot = new Vector2(0f, .5f);
            _labelRect.anchoredPosition = Vector2.zero;
            assignFont?.Invoke(_label);
            rootGo.SetActive(false);
            ApplyTheme();
        }

        private static Image CreateImage(Transform parent, string name, Vector2 min, Vector2 max, Vector2 insetMin, Vector2 insetMax)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var image = go.AddComponent<Image>();
            image.raycastTarget = false;
            var rect = image.rectTransform;
            rect.anchorMin = min; rect.anchorMax = max;
            rect.offsetMin = insetMin; rect.offsetMax = insetMax;
            return image;
        }

        /// <summary>
        /// Assigns the label's font only. The caller re-measures the showing pass (<see cref="Remeasure"/>)
        /// once an attached theme re-asserted its own font.
        /// </summary>
        internal void AssignFont(Action<TextMeshProUGUI> assignFont)
        {
            if (_label != null) assignFont?.Invoke(_label);
        }

        /// <summary>
        /// A theme swapped the label's font: the showing pass is re-measured so the scroll loop
        /// stays seamless. A pending swap re-measures when it installs the new copy.
        /// </summary>
        internal void Remeasure()
        {
            if (_active && !_motion.WaitingToSwap) RebuildLabel(force: true);
        }

        internal bool SetSegments(List<ContractHudAlertSegment> segments)
        {
            // The latch belongs to this poll's ObserveEdges; a later change never inherits it.
            bool enter = _enterPending;
            _enterPending = false;
            bool wasActive = _active, wasLethal = HasLethal;
            if (!_content.Set(segments, ContractUiTheme.RoleHex(ContractUiTheme.CardLook.EmphasisRole), ContractUiTheme.DangerHex)) return false;
            if (!_content.HasContent) { Hide(); return true; }

            if (!_active)
            {
                _active = true;
                _motion.Show();
                RebuildLabel(force: true);
            }
            else if (_content.MessageChanged)
                _motion.ChangeMessage(enter);
            else if (!_motion.WaitingToSwap)
                RebuildLabel(force: true);

            // Apply zero arrival alpha BEFORE activation so the entire strip really fades in.
            ApplyMotion();
            if (_root != null && !_root.gameObject.activeSelf) _root.gameObject.SetActive(true);
            // After activation, so a theme's Show meets a live strip.
            RaiseCues(ContractHudBeltCuePolicy.For(wasActive, true, MessageChanged, wasLethal, HasLethal));
            return true;
        }

        /// <summary>
        /// Reads this poll's escalation edges before <see cref="SetSegments"/>: plays at most one cue
        /// and makes an added line enter at its swap. The card calls it only once docked. True when a
        /// line or a posted alert joined the strip, or a line on it advanced or failed, since the last observed
        /// poll (<see cref="ContractCardModeFade.BeltWakes"/>); a removal never does.
        /// </summary>
        internal bool ObserveEdges(List<ContractHudAlertSegment> segments)
        {
            ContractHudBeltEdges edges = _edges.Observe(segments);
            if (ContractHudAudioPolicy.TryBeltCue(edges, out ContractHudAudioKind kind))
                ContractHudAudio.PlayCard(kind);
            if ((edges & ContractHudBeltEdges.LineAdded) != 0) _enterPending = true;
            // Not short-circuited: the posted list follows every observed poll.
            return ObservePostedAlerts(segments) | ContractCardModeFade.BeltWakes(edges);
        }

        // The edge tracker ignores posted alerts (no source), so a new one is found here by its identity.
        private bool ObservePostedAlerts(List<ContractHudAlertSegment> segments)
        {
            bool added = false;
            _postedNext.Clear();
            for (int i = 0; segments != null && i < segments.Count; i++)
            {
                if (segments[i].Source != null) continue;
                string identity = segments[i].Identity;
                _postedNext.Add(identity);
                added |= !_postedSeen.Contains(identity);
            }
            (_postedSeen, _postedNext) = (_postedNext, _postedSeen);
            return added;
        }

        /// <summary>A card reveal starts fresh: the first sighting of every source arrives again.</summary>
        internal void ResetEdges()
        {
            _edges.Reset();
            _enterPending = false;
            _postedSeen.Clear();
        }

        internal void Layout(float top, float sidePadding)
        {
            if (_root == null) return;
            _root.offsetMin = new Vector2(sidePadding, -(top + Height));
            _root.offsetMax = new Vector2(-sidePadding, -top);
            float width = Mathf.Max(0f, _root.rect.width - 48f);
            if (width <= 0f && _root.parent is RectTransform parent)
                width = Mathf.Max(0f, parent.rect.width - sidePadding * 2f - 48f);
            if (Mathf.Abs(width - _stripWidth) <= .5f) return;
            _stripWidth = width;
            if (_active && !_motion.WaitingToSwap) RebuildLabel(force: false);
        }

        internal void Tick(float unscaledDeltaTime)
        {
            if (!_active || _labelRect == null || _passWidth <= 0f) return;
            if (_motion.Tick(unscaledDeltaTime)) RebuildLabel(force: true);
            ApplyMotion();
        }

        internal void ApplyTheme()
        {
            ContractHudCardLook look = ContractUiTheme.CardLook;
            if (_label != null) _label.color = ContractUiTheme.Role(look.EmphasisRole);
            if (_content.Recolor(ContractUiTheme.RoleHex(look.EmphasisRole), ContractUiTheme.DangerHex) && _active && !_motion.WaitingToSwap)
                RebuildLabel(force: true);
            ApplyMotion();
        }

        /// <summary>
        /// The strip's chrome for the card style: Themed and Framed draw the backing and all four edges;
        /// Minimal keeps only the bottom edge, drawn left to right while each entrance plays; Bracket drops the
        /// side edges. Cheap when unchanged.
        /// </summary>
        internal void SetStyle(ContractCardPresentation presentation)
        {
            if (presentation == _style) return;
            _style = presentation;
            _styleDirty = true;
            ApplyMotion();
        }

        internal void Hide()
        {
            bool wasActive = _active;
            _active = false; _content.Clear(); _motion.Clear(); _passWidth = 0f;
            ApplyMotion();
            if (_root != null) _root.gameObject.SetActive(false);
            // After deactivation; hiding a strip that was not showing raises nothing.
            RaiseCues(ContractHudBeltCuePolicy.For(wasActive, false, false, false, false));
        }

        private void RaiseCues(ContractHudBeltCues cues)
        {
            if (cues != ContractHudBeltCues.None) CuesRaised?.Invoke(cues);
        }

        private void RebuildLabel(bool force)
        {
            if (_label == null || !_content.HasContent) return;
            float textWidth = _label.GetPreferredValues(_content.Pass, 4000f, Height).x;
            if (textWidth <= 0f) return;
            // A short headline has blank space after it, not a second copy beside it during the hold.
            float width = Mathf.Max(textWidth + LoopGap, _stripWidth + LoopGap);
            if (!force && Mathf.Abs(width - _passWidth) <= .5f) return;
            _passWidth = width;
            string gap = "<space=" + (width - textWidth).ToString("0.###", CultureInfo.InvariantCulture) + ">";
            _label.text = _content.Pass + gap + _content.Pass + gap;
            _labelRect.sizeDelta = new Vector2(width * 2f, 0f);
            _lastAppliedX = float.NaN;
        }

        private void ApplyMotion()
        {
            // The entrance fades the whole strip, theme chrome included, in step with its slide.
            float alpha = _motion.Alpha * _motion.EntranceAlpha;
            if (_group != null && Mathf.Abs(alpha - _lastAppliedAlpha) > .0001f)
            {
                _group.alpha = alpha; _lastAppliedAlpha = alpha;
            }
            float textAlpha = _motion.TextAlpha;
            if (_textGroup != null && Mathf.Abs(textAlpha - _lastTextAlpha) > .0001f)
            {
                _textGroup.alpha = textAlpha; _lastTextAlpha = textAlpha;
            }
            float x = _passWidth > 0f ? -(float)(_motion.ScrollDistance % _passWidth) : 0f;
            if (_labelRect != null && (float.IsNaN(_lastAppliedX) || Mathf.Abs(x - _lastAppliedX) > .01f))
            {
                _labelRect.anchoredPosition = new Vector2(x, 0f); _lastAppliedX = x;
            }
            ApplyEntranceOffset();

            float gain = _motion.PulseGain;
            ContractHudCardLook look = ContractUiTheme.CardLook;
            Color frameTint = Brighten(ContractUiTheme.Role(look.BeltFrameRole), gain);
            Color iconTint = Brighten(ContractUiTheme.Role(look.EmphasisRole), gain);
            if (frameTint != _lastFrameTint || _styleDirty)
            {
                // The style's alpha multiplies in, so the arrival pulse never brings back a hidden edge.
                for (int i = 0; i < _frame.Count; i++)
                {
                    Image edge = _frame[i];
                    if (edge == null) continue;
                    Color tint = frameTint;
                    tint.a *= EdgeAlpha(_style, i);
                    edge.color = tint;
                }
                if (_backing != null) _backing.color = new Color(0f, 0f, 0f, _style == ContractCardPresentation.Minimal ? 0f : BackingAlpha);
                _lastFrameTint = frameTint;
                _styleDirty = false;
            }
            ApplyRuleFill();
            if (_warningIcon != null && iconTint != _lastIconTint)
            {
                _warningIcon.color = iconTint; _lastIconTint = iconTint;
            }
        }

        private static Color Brighten(Color tint, float gain)
            => new Color(Mathf.Min(1f, tint.r * gain), Mathf.Min(1f, tint.g * gain), Mathf.Min(1f, tint.b * gain), tint.a);

        // Edge order as built: left, top, right, bottom. Minimal keeps only the bottom; Bracket drops both sides.
        private static float EdgeAlpha(ContractCardPresentation style, int edge)
        {
            switch (style)
            {
                case ContractCardPresentation.Minimal: return edge == 3 ? 1f : 0f;
                case ContractCardPresentation.Bracket: return edge == 1 || edge == 3 ? 1f : 0f;
                default: return 1f;
            }
        }

        // Minimal: the bottom edge's right anchor follows the rule fill, so it grows from the left; the entrance only
        // moves anchors along y, so the two compose. Every other style rests at the full width.
        private void ApplyRuleFill()
        {
            float fill = _style == ContractCardPresentation.Minimal
                ? ContractHudStyleMotion.RuleFill(_motion.EntranceElapsed)
                : 1f;
            if (_bottomRule == null || fill == _ruleFill) return;
            Vector2 max = _bottomRule.anchorMax;
            max.x = fill;
            _bottomRule.anchorMax = max;
            _ruleFill = fill;
        }

        // Slides only the parts Contracted built, through their anchors. _root never moves (themes dock,
        // measure and parent through it), and the parts' offsets never change (a theme's stock ledger may track
        // them, and would adopt a mid-slide value as its stock). Composing each change keeps a theme write
        // between entrances and lands every part home (float rounding is sub-pixel).
        private void ApplyEntranceOffset()
        {
            float offset = _motion.EntranceOffset;
            if (offset > 0f && _entranceShift == 0f) BeginEntrancePose();
            float shift = offset > 0f ? _entranceSign * offset / _entranceHeight : 0f;
            float delta = shift - _entranceShift;
            // A step under .001 units waits for a larger one; the return home never waits.
            if (delta == 0f || (shift != 0f && Mathf.Abs(delta * _entranceHeight) < .001f)) return;
            var step = new Vector2(0f, delta);
            foreach (RectTransform part in _entranceParts)
            {
                if (part == null) continue;
                part.anchorMin += step;
                part.anchorMax += step;
            }
            _entranceShift = shift;
        }

        // Once per entrance: the strip's height turns units into anchor fractions, and the sign points from the
        // strip toward the card wherever it is docked (above the card, unthemed and in Hairline's BeltDock).
        private void BeginEntrancePose()
        {
            float height = _root != null ? _root.rect.height : 0f;
            _entranceHeight = height > 0f ? height : Height;
            _entranceSign = _root != null && _card != null
                ? ContractHudAlertMotion.TowardCard(
                    _card.InverseTransformPoint(_root.TransformPoint(_root.rect.center)).y, _card.rect.center.y)
                : -1f;
        }
    }

    /// <summary>
    /// Transient belt segments posted by systems outside the escalation
    /// providers: a weather change, or anything else that wants one pass on the strip.
    /// Entries expire on their own; the card collects live ones on its poll.
    /// </summary>
    internal static class ContractHudAlerts
    {
        private struct Entry
        {
            internal string Text;
            internal bool Lethal;
            internal float ExpiresAt;
        }

        private static readonly List<Entry> _entries = new List<Entry>();

        /// <summary>Posts or refreshes a segment. Posting the same text again extends it
        /// rather than duplicating it.</summary>
        internal static void Post(string text, float seconds, bool lethal = false)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            float expiresAt = Time.unscaledTime + Mathf.Max(1f, seconds);
            for (int i = 0; i < _entries.Count; i++)
            {
                if (string.Equals(_entries[i].Text, text, StringComparison.Ordinal))
                {
                    _entries[i] = new Entry { Text = text, Lethal = lethal, ExpiresAt = expiresAt };
                    return;
                }
            }

            _entries.Add(new Entry { Text = text, Lethal = lethal, ExpiresAt = expiresAt });
        }

        internal static void Clear()
        {
            _entries.Clear();
        }

        /// <summary>Appends unexpired entries to <paramref name="segments"/> and prunes the
        /// rest. Returns the number appended.</summary>
        internal static int Collect(List<ContractHudAlertSegment> segments)
        {
            int appended = 0;
            float now = Time.unscaledTime;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].ExpiresAt <= now)
                {
                    _entries.RemoveAt(i);
                    continue;
                }
            }

            for (int i = 0; i < _entries.Count; i++)
            {
                segments.Add(new ContractHudAlertSegment { Text = _entries[i].Text, Lethal = _entries[i].Lethal });
                appended++;
            }

            return appended;
        }
    }
}
