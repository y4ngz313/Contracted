using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// Normalized [0, 1] weights for the 6 CC5 mouth channels driven by BundyLipsync:
    /// Jaw_Open, V_Open, V_Wide, V_Tight_O, V_Dental_Lip, V_Lip_Open.
    /// Pure C# (no UnityEngine dependency) so offline headless tests compile this directly.
    /// </summary>
    internal readonly struct BundyVisemeFrame
    {
        internal static readonly BundyVisemeFrame Zero = default;

        internal readonly float JawOpen;
        internal readonly float VOpen;
        internal readonly float VWide;
        internal readonly float VTightO;
        internal readonly float VDentalLip;
        internal readonly float VLipOpen;

        internal BundyVisemeFrame(
            float jawOpen,
            float vOpen,
            float vWide,
            float vTightO,
            float vDentalLip,
            float vLipOpen)
        {
            JawOpen = Clamp01(jawOpen);
            VOpen = Clamp01(vOpen);
            VWide = Clamp01(vWide);
            VTightO = Clamp01(vTightO);
            VDentalLip = Clamp01(vDentalLip);
            VLipOpen = Clamp01(vLipOpen);
        }

        internal bool IsZero =>
            JawOpen <= 0.0001f &&
            VOpen <= 0.0001f &&
            VWide <= 0.0001f &&
            VTightO <= 0.0001f &&
            VDentalLip <= 0.0001f &&
            VLipOpen <= 0.0001f;

        internal float MaxChannel
        {
            get
            {
                float m = JawOpen;
                if (VOpen > m) m = VOpen;
                if (VWide > m) m = VWide;
                if (VTightO > m) m = VTightO;
                if (VDentalLip > m) m = VDentalLip;
                if (VLipOpen > m) m = VLipOpen;
                return m;
            }
        }

        internal static BundyVisemeFrame Lerp(in BundyVisemeFrame a, in BundyVisemeFrame b, float t)
        {
            float u = Clamp01(t);
            return new BundyVisemeFrame(
                a.JawOpen + (b.JawOpen - a.JawOpen) * u,
                a.VOpen + (b.VOpen - a.VOpen) * u,
                a.VWide + (b.VWide - a.VWide) * u,
                a.VTightO + (b.VTightO - a.VTightO) * u,
                a.VDentalLip + (b.VDentalLip - a.VDentalLip) * u,
                a.VLipOpen + (b.VLipOpen - a.VLipOpen) * u);
        }

        internal static BundyVisemeFrame MoveTowards(
            in BundyVisemeFrame current,
            in BundyVisemeFrame target,
            float attackDelta,
            float releaseDelta)
        {
            return new BundyVisemeFrame(
                Step(current.JawOpen, target.JawOpen, attackDelta, releaseDelta),
                Step(current.VOpen, target.VOpen, attackDelta, releaseDelta),
                Step(current.VWide, target.VWide, attackDelta, releaseDelta),
                Step(current.VTightO, target.VTightO, attackDelta, releaseDelta),
                Step(current.VDentalLip, target.VDentalLip, attackDelta, releaseDelta),
                Step(current.VLipOpen, target.VLipOpen, attackDelta, releaseDelta));
        }

        internal BundyVisemeFrame WithSettings(float maxJaw, bool animateVisemes)
        {
            float jaw = Clamp01(JawOpen * Clamp01(maxJaw));
            if (!animateVisemes)
                return new BundyVisemeFrame(jaw, 0f, 0f, 0f, 0f, 0f);
            return new BundyVisemeFrame(jaw, VOpen, VWide, VTightO, VDentalLip, VLipOpen);
        }

        private static float Step(float current, float target, float attackDelta, float releaseDelta)
        {
            float maxDelta = target > current ? Math.Max(0f, attackDelta) : Math.Max(0f, releaseDelta);
            float diff = target - current;
            if (Math.Abs(diff) <= maxDelta)
                return target;
            return current + Math.Sign(diff) * maxDelta;
        }

        internal static float Clamp01(float value)
        {
            if (float.IsNaN(value) || value <= 0f)
                return 0f;
            if (value >= 1f)
                return 1f;
            return value;
        }
    }

    internal readonly struct BundyVisemeKey
    {
        internal readonly float Time;
        internal readonly BundyVisemeFrame Frame;

        internal BundyVisemeKey(float time, in BundyVisemeFrame frame)
        {
            Time = time;
            Frame = frame;
        }
    }

    /// <summary>
    /// Pre-computed piecewise-linear viseme curve for one voice clip.
    /// </summary>
    internal sealed class BundyVisemeTrack
    {
        private readonly BundyVisemeKey[] _keys;

        internal float Duration { get; }
        internal int KeyCount => _keys.Length;

        internal BundyVisemeTrack(float duration, BundyVisemeKey[] keys)
        {
            Duration = duration >= 0f ? duration : 0f;
            _keys = keys ?? Array.Empty<BundyVisemeKey>();
        }

        internal BundyVisemeKey GetKey(int index) => _keys[index];

        /// <summary>
        /// Sample the 6 mouth channels at <paramref name="timeSeconds"/> via piecewise linear
        /// interpolation. Out-of-range timestamps (&lt; 0 or &gt; Duration) return <see cref="BundyVisemeFrame.Zero"/>.
        /// </summary>
        internal BundyVisemeFrame Sample(float timeSeconds)
        {
            int count = _keys.Length;
            if (count == 0 || float.IsNaN(timeSeconds) || float.IsInfinity(timeSeconds))
                return BundyVisemeFrame.Zero;

            if (timeSeconds < 0f || timeSeconds > Duration)
                return BundyVisemeFrame.Zero;

            if (timeSeconds <= _keys[0].Time)
                return _keys[0].Frame;

            int last = count - 1;
            if (timeSeconds >= _keys[last].Time)
                return _keys[last].Frame;

            // Binary search for the rightmost key with key.Time <= timeSeconds.
            int lo = 0;
            int hi = last;
            while (lo + 1 < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (_keys[mid].Time <= timeSeconds)
                    lo = mid;
                else
                    hi = mid;
            }

            BundyVisemeKey a = _keys[lo];
            BundyVisemeKey b = _keys[hi];
            float span = b.Time - a.Time;
            if (span <= 1e-6f)
                return b.Frame;

            float alpha = (timeSeconds - a.Time) / span;
            return BundyVisemeFrame.Lerp(a.Frame, b.Frame, alpha);
        }
    }

    /// <summary>
    /// Case-insensitive table of pre-computed viseme tracks loaded from <c>stranger_visemes.json</c>
    /// inside <c>y4ngz-stranger-voice.bundle</c>. Uses a zero-dependency JSON parser so it runs
    /// identically inside Unity (netstandard2.1) and headless net8.0 regression suites.
    /// </summary>
    internal sealed class BundyVisemeTracks
    {
        internal const int ExpectedSchemaVersion = 1;
        internal static readonly BundyVisemeTracks Empty = new BundyVisemeTracks(
            new Dictionary<string, BundyVisemeTrack>(StringComparer.OrdinalIgnoreCase));

        private readonly Dictionary<string, BundyVisemeTrack> _tracks;

        internal int Count => _tracks.Count;

        private BundyVisemeTracks(Dictionary<string, BundyVisemeTrack> tracks)
        {
            _tracks = tracks;
        }

        internal bool TryGetTrack(string clipName, out BundyVisemeTrack track)
        {
            if (string.IsNullOrEmpty(clipName))
            {
                track = null;
                return false;
            }
            return _tracks.TryGetValue(clipName, out track);
        }

        internal bool TrySample(string clipName, float timeSeconds, out BundyVisemeFrame frame)
        {
            if (!TryGetTrack(clipName, out BundyVisemeTrack track))
            {
                frame = BundyVisemeFrame.Zero;
                return false;
            }

            frame = track.Sample(timeSeconds);
            return true;
        }

        internal IEnumerable<string> ClipNames => _tracks.Keys;

        /// <summary>
        /// Parse <c>stranger_visemes.json</c>. Never throws; on malformed input returns
        /// <see cref="Empty"/> and sets <paramref name="error"/> so callers can fall back cleanly.
        /// </summary>
        internal static BundyVisemeTracks Parse(string json, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "viseme JSON is empty";
                return Empty;
            }

            try
            {
                var reader = new JsonCursor(json);
                reader.SkipWhitespace();
                if (!reader.Consume('{'))
                {
                    error = "expected root JSON object";
                    return Empty;
                }

                int version = -1;
                float scale = 100f;
                Dictionary<string, BundyVisemeTrack> parsedClips = null;

                reader.SkipWhitespace();
                if (!reader.Peek('}'))
                {
                    while (true)
                    {
                        string key = reader.ReadString();
                        reader.Expect(':');
                        if (string.Equals(key, "version", StringComparison.Ordinal))
                        {
                            version = (int)Math.Round(reader.ReadNumber());
                        }
                        else if (string.Equals(key, "scale", StringComparison.Ordinal))
                        {
                            scale = (float)reader.ReadNumber();
                        }
                        else if (string.Equals(key, "clips", StringComparison.Ordinal))
                        {
                            parsedClips = ReadClipsObject(ref reader, scale);
                        }
                        else
                        {
                            reader.SkipValue();
                        }

                        reader.SkipWhitespace();
                        if (reader.Consume(','))
                            continue;
                        if (reader.Consume('}'))
                            break;
                        error = "expected ',' or '}' in root JSON object";
                        return Empty;
                    }
                }
                else
                {
                    reader.Consume('}');
                }

                if (version != ExpectedSchemaVersion)
                {
                    error = "unsupported viseme schema version: " + version;
                    return Empty;
                }

                if (scale <= 0f || float.IsNaN(scale) || float.IsInfinity(scale))
                {
                    error = "invalid viseme value scale: " + scale;
                    return Empty;
                }

                if (parsedClips == null || parsedClips.Count == 0)
                {
                    error = "viseme JSON contains no clips";
                    return Empty;
                }

                // If 'scale' appeared after 'clips', re-read is unnecessary because schema writes
                // version/channels/scale before clips; guard against scale != 100 ordering cleanly.
                return new BundyVisemeTracks(parsedClips);
            }
            catch (FormatException e)
            {
                error = e.Message;
                return Empty;
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
                return Empty;
            }
        }

        private static Dictionary<string, BundyVisemeTrack> ReadClipsObject(ref JsonCursor reader, float scale)
        {
            float invScale = scale > 0f ? 1f / scale : 0.01f;
            reader.Expect('{');
            var clips = new Dictionary<string, BundyVisemeTrack>(StringComparer.OrdinalIgnoreCase);

            reader.SkipWhitespace();
            if (reader.Consume('}'))
                return clips;

            while (true)
            {
                string clipName = reader.ReadString();
                reader.Expect(':');
                BundyVisemeTrack track = ReadTrackObject(ref reader, invScale);
                if (!string.IsNullOrEmpty(clipName) && track != null)
                    clips[clipName] = track;

                reader.SkipWhitespace();
                if (reader.Consume(','))
                    continue;
                reader.Expect('}');
                break;
            }

            return clips;
        }

        private static BundyVisemeTrack ReadTrackObject(ref JsonCursor reader, float invScale)
        {
            reader.Expect('{');
            float duration = -1f;
            List<BundyVisemeKey> keys = null;

            reader.SkipWhitespace();
            if (!reader.Consume('}'))
            {
                while (true)
                {
                    string prop = reader.ReadString();
                    reader.Expect(':');
                    if (string.Equals(prop, "duration", StringComparison.Ordinal))
                    {
                        duration = (float)reader.ReadNumber();
                    }
                    else if (string.Equals(prop, "keys", StringComparison.Ordinal))
                    {
                        keys = ReadKeysArray(ref reader, invScale);
                    }
                    else
                    {
                        reader.SkipValue();
                    }

                    reader.SkipWhitespace();
                    if (reader.Consume(','))
                        continue;
                    reader.Expect('}');
                    break;
                }
            }

            if (keys == null || keys.Count == 0)
                throw new FormatException("viseme track has no keyframes");

            if (duration < 0f)
                duration = keys[keys.Count - 1].Time;

            return new BundyVisemeTrack(duration, keys.ToArray());
        }

        private static List<BundyVisemeKey> ReadKeysArray(ref JsonCursor reader, float invScale)
        {
            reader.Expect('[');
            var keys = new List<BundyVisemeKey>();

            reader.SkipWhitespace();
            if (reader.Consume(']'))
                return keys;

            float prevTime = float.NegativeInfinity;
            while (true)
            {
                reader.Expect('[');
                float t = (float)reader.ReadNumber();
                reader.Expect(',');
                float jaw = (float)reader.ReadNumber() * invScale;
                reader.Expect(',');
                float vOpen = (float)reader.ReadNumber() * invScale;
                reader.Expect(',');
                float vWide = (float)reader.ReadNumber() * invScale;
                reader.Expect(',');
                float vTightO = (float)reader.ReadNumber() * invScale;
                reader.Expect(',');
                float vDental = (float)reader.ReadNumber() * invScale;
                reader.Expect(',');
                float vLipOpen = (float)reader.ReadNumber() * invScale;
                reader.Expect(']');

                if (t < prevTime)
                    throw new FormatException("viseme keyframes must be sorted by ascending timestamp");
                prevTime = t;

                keys.Add(new BundyVisemeKey(t, new BundyVisemeFrame(jaw, vOpen, vWide, vTightO, vDental, vLipOpen)));

                reader.SkipWhitespace();
                if (reader.Consume(','))
                    continue;
                reader.Expect(']');
                break;
            }

            return keys;
        }

        private struct JsonCursor
        {
            private readonly string _text;
            private int _pos;

            internal JsonCursor(string text)
            {
                _text = text;
                _pos = 0;
            }

            internal void SkipWhitespace()
            {
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                        _pos++;
                    else
                        break;
                }
            }

            internal bool Peek(char expected)
            {
                SkipWhitespace();
                return _pos < _text.Length && _text[_pos] == expected;
            }

            internal bool Consume(char expected)
            {
                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == expected)
                {
                    _pos++;
                    return true;
                }
                return false;
            }

            internal void Expect(char expected)
            {
                if (!Consume(expected))
                    throw new FormatException("expected '" + expected + "' at offset " + _pos);
            }

            internal string ReadString()
            {
                Expect('"');
                int start = _pos;
                bool hasEscape = false;
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (c == '"')
                    {
                        string result = hasEscape
                            ? Unescape(_text, start, _pos)
                            : _text.Substring(start, _pos - start);
                        _pos++;
                        return result;
                    }
                    if (c == '\\')
                    {
                        hasEscape = true;
                        _pos += 2;
                        continue;
                    }
                    _pos++;
                }
                throw new FormatException("unterminated JSON string");
            }

            private static string Unescape(string text, int start, int end)
            {
                var sb = new StringBuilder(end - start);
                for (int i = start; i < end; i++)
                {
                    char c = text[i];
                    if (c == '\\' && i + 1 < end)
                    {
                        char n = text[++i];
                        switch (n)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (i + 4 < end &&
                                    int.TryParse(text.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                                {
                                    sb.Append((char)code);
                                    i += 4;
                                }
                                else
                                {
                                    throw new FormatException("invalid \\u escape");
                                }
                                break;
                            default:
                                sb.Append(n);
                                break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return sb.ToString();
            }

            internal double ReadNumber()
            {
                SkipWhitespace();
                int start = _pos;
                if (_pos < _text.Length && _text[_pos] == '-')
                    _pos++;
                bool anyDigit = false;
                while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9')
                {
                    anyDigit = true;
                    _pos++;
                }
                if (_pos < _text.Length && _text[_pos] == '.')
                {
                    _pos++;
                    while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9')
                    {
                        anyDigit = true;
                        _pos++;
                    }
                }
                if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
                {
                    _pos++;
                    if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-'))
                        _pos++;
                    while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9')
                        _pos++;
                }

                if (!anyDigit)
                    throw new FormatException("expected JSON number at offset " + start);

                string slice = _text.Substring(start, _pos - start);
                if (!double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    throw new FormatException("invalid JSON number '" + slice + "'");
                return value;
            }

            internal void SkipValue()
            {
                SkipWhitespace();
                if (_pos >= _text.Length)
                    throw new FormatException("unexpected end of JSON");

                char c = _text[_pos];
                if (c == '"')
                {
                    ReadString();
                    return;
                }
                if (c == '{')
                {
                    _pos++;
                    if (Consume('}'))
                        return;
                    while (true)
                    {
                        ReadString();
                        Expect(':');
                        SkipValue();
                        if (Consume(','))
                            continue;
                        Expect('}');
                        return;
                    }
                }
                if (c == '[')
                {
                    _pos++;
                    if (Consume(']'))
                        return;
                    while (true)
                    {
                        SkipValue();
                        if (Consume(','))
                            continue;
                        Expect(']');
                        return;
                    }
                }
                if (c == 't' && MatchLiteral("true")) return;
                if (c == 'f' && MatchLiteral("false")) return;
                if (c == 'n' && MatchLiteral("null")) return;
                ReadNumber();
            }

            private bool MatchLiteral(string literal)
            {
                if (_pos + literal.Length > _text.Length)
                    throw new FormatException("unexpected token at offset " + _pos);
                for (int i = 0; i < literal.Length; i++)
                {
                    if (_text[_pos + i] != literal[i])
                        throw new FormatException("unexpected token at offset " + _pos);
                }
                _pos += literal.Length;
                return true;
            }
        }
    }

    /// <summary>
    /// Pure playback-gating, viseme sampling, envelope fallback, and smoothing helpers for
    /// <see cref="BundyLipsync"/> and <see cref="BundyVoicePack"/>.
    /// </summary>
    internal static class BundyLipsyncEvaluator
    {
        internal const float SilenceGate = 0.06f;
        internal const float MinAudibleVolume = 0.001f;

        /// <summary>
        /// True only when the live AudioSource is actively playing the tracked vocal clip with
        /// audible volume (not stopped, not swapped, not muted, not faded to zero).
        /// </summary>
        internal static bool ShouldDriveSpeech(
            bool hasVoiceSource,
            bool sourceIsPlaying,
            bool clipMatchesActive,
            float sourceVolume,
            bool sourceMuted)
        {
            return hasVoiceSource &&
                   sourceIsPlaying &&
                   clipMatchesActive &&
                   !sourceMuted &&
                   sourceVolume > MinAudibleVolume;
        }

        /// <summary>
        /// Parse an optional <c>stranger_visemes</c> TextAsset payload without ever rejecting
        /// the voice pack when absent or malformed.
        /// </summary>
        internal static BundyVisemeTracks LoadOptionalVisemeText(
            string text,
            out string logMessage,
            out bool isWarning)
        {
            if (text == null)
            {
                logMessage = "[Bundy] Voice pack has no 'stranger_visemes' track table (older bundle); using envelope fallback.";
                isWarning = false;
                return BundyVisemeTracks.Empty;
            }

            BundyVisemeTracks parsed = BundyVisemeTracks.Parse(text, out string parseError);
            if (!string.IsNullOrEmpty(parseError) || parsed.Count == 0)
            {
                logMessage = "[Bundy] Voice pack viseme track table ignored (" + (parseError ?? "empty") + "); using envelope fallback.";
                isWarning = true;
                return BundyVisemeTracks.Empty;
            }

            logMessage = null;
            isWarning = false;
            return parsed;
        }

        /// <summary>
        /// Evaluate the target 6-channel mouth pose for the current frame.
        /// Prefers pre-computed phoneme/viseme tracks synced to <paramref name="playbackTimeSeconds"/>;
        /// falls back deterministically to the clip's cached RMS envelope (zero Perlin noise)
        /// when an older voice bundle or unmapped clip has no track.
        /// </summary>
        internal static BundyVisemeFrame EvaluateTarget(
            BundyVisemeTracks tracks,
            string activeClipName,
            float playbackTimeSeconds,
            bool isSpeaking,
            float[] fallbackEnvelope,
            float envelopeBinSeconds,
            float maxJaw,
            float speechFloor,
            float envelopeExponent,
            bool animateVisemes,
            out bool usedVisemeTrack)
        {
            usedVisemeTrack = false;
            if (!isSpeaking || string.IsNullOrEmpty(activeClipName))
                return BundyVisemeFrame.Zero;

            if (tracks != null && tracks.TrySample(activeClipName, playbackTimeSeconds, out BundyVisemeFrame sampled))
            {
                usedVisemeTrack = true;
                return sampled.WithSettings(maxJaw, animateVisemes);
            }

            return EvaluateEnvelopeFallback(
                fallbackEnvelope,
                envelopeBinSeconds,
                playbackTimeSeconds,
                maxJaw,
                speechFloor,
                envelopeExponent,
                animateVisemes);
        }

        /// <summary>
        /// Deterministic RMS-envelope mouth synthesis for legacy voice bundles without viseme tracks
        /// or unmapped custom clips. No PerlinNoise; snaps cleanly to zero on silence bins and clip end.
        /// </summary>
        internal static BundyVisemeFrame EvaluateEnvelopeFallback(
            float[] envelope,
            float binSeconds,
            float playbackTimeSeconds,
            float maxJaw,
            float speechFloor,
            float envelopeExponent,
            bool animateVisemes)
        {
            if (envelope == null || envelope.Length == 0 || binSeconds <= 0f)
                return BundyVisemeFrame.Zero;
            if (float.IsNaN(playbackTimeSeconds) || playbackTimeSeconds < 0f)
                return BundyVisemeFrame.Zero;

            float fBin = playbackTimeSeconds / binSeconds;
            int idx0 = (int)fBin;
            if (idx0 >= envelope.Length)
                return BundyVisemeFrame.Zero;

            int idx1 = Math.Min(idx0 + 1, envelope.Length - 1);
            float frac = fBin - idx0;
            float rms = envelope[idx0] + (envelope[idx1] - envelope[idx0]) * frac;
            if (rms <= SilenceGate)
                return BundyVisemeFrame.Zero;

            float exp = Math.Max(0.2f, envelopeExponent);
            float shaped = (float)Math.Pow(BundyVisemeFrame.Clamp01(rms), exp);
            float floor = BundyVisemeFrame.Clamp01(speechFloor);
            float clampedMaxJaw = BundyVisemeFrame.Clamp01(maxJaw);
            float jaw = clampedMaxJaw * Math.Max(floor, shaped);

            if (!animateVisemes)
                return new BundyVisemeFrame(jaw, 0f, 0f, 0f, 0f, 0f);

            // Shape visemes deterministically from local envelope dynamics (peak vs onset/release),
            // never random noise.
            float prev = idx0 > 0 ? envelope[idx0 - 1] : 0f;
            float next = idx0 + 1 < envelope.Length ? envelope[idx0 + 1] : 0f;
            float slope = next - prev;
            float openWeight = BundyVisemeFrame.Clamp01(shaped * 0.68f);
            float lipOpenWeight = BundyVisemeFrame.Clamp01((1f - Math.Abs(slope)) * shaped * 0.35f);
            float wideWeight = BundyVisemeFrame.Clamp01(slope * 0.8f) * shaped * 0.28f;
            float tightWeight = BundyVisemeFrame.Clamp01(-slope * 0.8f) * shaped * 0.25f;

            return new BundyVisemeFrame(jaw, openWeight, wideWeight, tightWeight, 0f, lipOpenWeight);
        }

        /// <summary>
        /// Build a normalized [0, 1] per-bin RMS envelope from raw interleaved PCM samples.
        /// </summary>
        internal static float[] ComputeNormalizedEnvelope(float[] samples, int channels, int frequency, float binSeconds)
        {
            if (samples == null || samples.Length == 0 || channels <= 0 || frequency <= 0 || binSeconds <= 0f)
                return null;

            int frames = samples.Length / channels;
            if (frames <= 0)
                return null;

            int framesPerBin = Math.Max(1, (int)Math.Round(frequency * binSeconds));
            return ReadEnvelope(samples, frames, channels, framesPerBin, null);
        }

        // GetData takes an offset in frames but writes interleaved samples. Keep whole bins
        // in a block, and ignore the wrapped start of the clip after the final partial bin.
        internal static float[] ReadEnvelope(float[] samples, int frames, int channels, int framesPerBin,
            Func<float[], int, bool> read)
        {
            int binCount = (frames - 1) / framesPerBin + 1;
            var envelope = new float[binCount];
            int binsPerBlock = read == null ? binCount : Math.Max(1, samples.Length / channels / framesPerBin);
            float peak = 0f;

            for (int bin = 0; bin < binCount; bin++)
            {
                int localBin = bin % binsPerBlock;
                if (localBin == 0 && read != null && !read(samples, bin * framesPerBin))
                    return null;
                int start = localBin * framesPerBin * channels;
                int end = start + Math.Min(framesPerBin, frames - bin * framesPerBin) * channels;
                double sum = 0.0;
                for (int i = start; i < end; i++)
                {
                    double s = samples[i];
                    sum += s * s;
                }
                int count = Math.Max(1, end - start);
                float value = (float)Math.Sqrt(sum / count);
                envelope[bin] = value;
                if (value > peak)
                    peak = value;
            }

            if (peak > 0.005f)
            {
                for (int i = 0; i < binCount; i++)
                    envelope[i] /= peak;
            }

            return envelope;
        }

        internal static BundyVisemeFrame AdvanceSmoothedFrame(
            in BundyVisemeFrame current,
            in BundyVisemeFrame target,
            float attackSpeed,
            float releaseSpeed,
            float deltaTime)
        {
            float dt = deltaTime > 0f ? deltaTime : 0f;
            return BundyVisemeFrame.MoveTowards(
                current,
                target,
                Math.Max(0f, attackSpeed) * dt,
                Math.Max(0f, releaseSpeed) * dt);
        }
    }
}
