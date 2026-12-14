using System;
using Unity.Netcode;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Every field of the round-end quota report the host computes once and every
    /// machine renders. Purely presentational on the receiving side except
    /// <see cref="RevisedQuota"/>, which is the authoritative post-modifier quota.
    /// </summary>
    internal struct QuotaRoundEndReport
    {
        internal bool HasContract;
        internal int ContractType;
        internal bool Completed;
        internal bool RewardApplied;
        internal int RewardAmount;
        internal bool UsesExactQuotaCredit;
        internal int SuccessfulBurnValue;
        internal bool PenaltyApplied;
        internal int PenaltyAmount;
        internal int QuotaBeforeModifiers;
        internal int NewQuota;
        internal int DirectivePercent;
        internal int RevisedQuota;
        internal bool HazardPayApplied;
        internal string HazardPayWeather;
        internal int HazardPayPercent;
        internal int HazardPayAmount;
        internal bool CrewLossCaptured;
        internal int CrewLossPlayersDead;
        internal int CrewLossBodiesInsured;
        internal int CrewLossPlayerCount;
        internal float CrewLossPenaltyFraction;
        internal int CrewLossPenaltyAmount;
        // The host's quota verdict. ReportOn rides the byte after the crew-loss fields: a host that predates
        // it ends early and the reader takes the report as on, so a mixed session keeps the report rather than
        // dropping it. MathOn rides one byte after the receipts block: a host without it never yields, so the
        // reader takes the math as following the report byte.
        internal QuotaOwnership Ownership;
        // The host's grade letter (PerformanceReportGrade) and this round's optional objective counts, three
        // bytes after the report byte. A host that predates them ends early: no grade (the renderer falls
        // back to vanilla's letter) and no optional objectives.
        internal string Grade;
        internal int SideObjectivesAvailable;
        internal int SideObjectivesCompleted;
        // What each of the contract's reward or penalty effects did this round, in plan order, as a
        // length-prefixed block after the grade bytes (see QuotaRoundEndReportCodec). Null or empty is none.
        // A host that predates it ends early, and a block this build cannot read (too long, cut short, an
        // unknown kind) reads as none, never as a dropped report; Read never leaves it null.
        internal ContractEffectReceipt[] Receipts;
    }

    /// <summary>
    /// The field-by-field wire layout of <c>Y4NGZCompany.QuotaRoundEnd.v1</c>, kept apart from
    /// <see cref="QuotaSyncNetwork"/>'s send and receive guards so tests/PerformanceReportRegression
    /// round-trips it against a byte-backed FastBufferWriter/FastBufferReader.
    ///
    /// <para>Append-only: a new field goes after the last one and is read behind a
    /// <c>TryBeginRead</c> guard, so an older host's shorter payload still parses with the new
    /// fields at their defaults, and an older client stops reading before them.</para>
    ///
    /// <para>The tail, in order: the report byte (<see cref="QuotaOwnership.ReportOn"/>, 1 byte); the grade
    /// letter and the optional-objective counts (3 bytes, all or none); the receipts block, a <c>ushort</c>
    /// block length then the block itself - <c>byte count</c> (at most <see cref="MaxReceipts"/>) and per
    /// receipt <c>byte kind, byte direction, byte status, int plannedHundredths, int appliedHundredths,
    /// byte labelLength</c> (at most <see cref="MaxReceiptLabelLength"/>) and that many ASCII bytes; then the
    /// math byte (<see cref="QuotaOwnership.MathOn"/>, 1 byte). Every int in the block is little-endian. The
    /// block is written whenever the rest is, an empty one included, so the math byte has a fixed place to
    /// start. The math byte is read only after a receipts block the reader consumed whole; a reader ignores
    /// whatever follows the math byte.</para>
    /// </summary>
    internal static class QuotaRoundEndReportCodec
    {
        internal const int MaxTextLength = 64;

        // A plan holds at most eight effects (ContractEffectConfig.MaxEffectsPerList), one receipt each.
        internal const int MaxReceipts = 8;
        // A label past this is cut on the host; the wire never carries a longer one.
        internal const int MaxReceiptLabelLength = 24;
        // Kind, direction and status bytes, the planned and applied ints, the label length byte.
        private const int ReceiptFixedBytes = 3 + 2 * sizeof(int) + 1;

        /// <summary>
        /// The longest receipts block this build writes or reads (after its <c>ushort</c> length): the count
        /// byte and <see cref="MaxReceipts"/> receipts with full labels. A longer block reads as no receipts.
        /// </summary>
        internal const int MaxReceiptBlockLength = 1 + MaxReceipts * (ReceiptFixedBytes + MaxReceiptLabelLength);

        private static readonly ContractEffectReceipt[] NoReceipts = Array.Empty<ContractEffectReceipt>();

        internal static void Write(ref FastBufferWriter writer, in QuotaRoundEndReport report)
        {
            writer.WriteValueSafe(report.HasContract ? (byte)1 : (byte)0);
            writer.WriteValueSafe(report.ContractType);
            writer.WriteValueSafe(report.Completed ? (byte)1 : (byte)0);
            writer.WriteValueSafe(report.RewardApplied ? (byte)1 : (byte)0);
            writer.WriteValueSafe(report.RewardAmount);
            writer.WriteValueSafe(report.UsesExactQuotaCredit ? (byte)1 : (byte)0);
            writer.WriteValueSafe(report.SuccessfulBurnValue);
            writer.WriteValueSafe(report.PenaltyApplied ? (byte)1 : (byte)0);
            writer.WriteValueSafe(report.PenaltyAmount);
            writer.WriteValueSafe(report.QuotaBeforeModifiers);
            writer.WriteValueSafe(report.NewQuota);
            writer.WriteValueSafe(report.DirectivePercent);
            writer.WriteValueSafe(report.RevisedQuota);
            writer.WriteValueSafe(report.HazardPayApplied ? (byte)1 : (byte)0);
            writer.WriteValueSafe(report.HazardPayPercent);
            writer.WriteValueSafe(report.HazardPayAmount);
            WriteText(ref writer, report.HazardPayWeather);
            writer.WriteValueSafe(report.CrewLossCaptured ? (byte)1 : (byte)0);
            writer.WriteValueSafe(report.CrewLossPlayersDead);
            writer.WriteValueSafe(report.CrewLossBodiesInsured);
            writer.WriteValueSafe(report.CrewLossPlayerCount);
            writer.WriteValueSafe(report.CrewLossPenaltyFraction);
            writer.WriteValueSafe(report.CrewLossPenaltyAmount);
            writer.WriteValueSafe(report.Ownership.ReportOn ? (byte)1 : (byte)0);
            writer.WriteValueSafe(EncodeGrade(report.Grade));
            writer.WriteValueSafe(ClampToByte(report.SideObjectivesAvailable));
            writer.WriteValueSafe(ClampToByte(report.SideObjectivesCompleted));
            WriteReceipts(ref writer, report.Receipts);
            writer.WriteValueSafe(report.Ownership.MathOn ? (byte)1 : (byte)0);
        }

        /// <summary>
        /// Throws on a payload that ends before the fixed fields do; the trailing fields default, and a receipts
        /// block this build cannot read leaves <see cref="QuotaRoundEndReport.Receipts"/> empty without throwing.
        /// <see cref="QuotaRoundEndReport.Ownership"/> is set on every return: the report defaults on, and the
        /// math follows the report byte unless the math byte is read.
        /// </summary>
        internal static QuotaRoundEndReport Read(ref FastBufferReader reader)
        {
            var report = new QuotaRoundEndReport();
            reader.ReadValueSafe(out byte hasContract);
            report.HasContract = hasContract != 0;
            reader.ReadValueSafe(out int contractType);
            report.ContractType = contractType;
            reader.ReadValueSafe(out byte completed);
            report.Completed = completed != 0;
            reader.ReadValueSafe(out byte rewardApplied);
            report.RewardApplied = rewardApplied != 0;
            reader.ReadValueSafe(out int rewardAmount);
            report.RewardAmount = rewardAmount;
            reader.ReadValueSafe(out byte exactCredit);
            report.UsesExactQuotaCredit = exactCredit != 0;
            reader.ReadValueSafe(out int burnValue);
            report.SuccessfulBurnValue = burnValue;
            reader.ReadValueSafe(out byte penaltyApplied);
            report.PenaltyApplied = penaltyApplied != 0;
            reader.ReadValueSafe(out int penaltyAmount);
            report.PenaltyAmount = penaltyAmount;
            reader.ReadValueSafe(out int quotaBefore);
            report.QuotaBeforeModifiers = quotaBefore;
            reader.ReadValueSafe(out int newQuota);
            report.NewQuota = newQuota;
            reader.ReadValueSafe(out int directivePercent);
            report.DirectivePercent = directivePercent;
            reader.ReadValueSafe(out int revisedQuota);
            report.RevisedQuota = revisedQuota;
            reader.ReadValueSafe(out byte hazardApplied);
            report.HazardPayApplied = hazardApplied != 0;
            reader.ReadValueSafe(out int hazardPercent);
            report.HazardPayPercent = hazardPercent;
            reader.ReadValueSafe(out int hazardAmount);
            report.HazardPayAmount = hazardAmount;
            ReadText(ref reader, out string hazardWeather);
            report.HazardPayWeather = hazardWeather;
            reader.ReadValueSafe(out byte crewCaptured);
            report.CrewLossCaptured = crewCaptured != 0;
            reader.ReadValueSafe(out int crewDead);
            report.CrewLossPlayersDead = crewDead;
            reader.ReadValueSafe(out int crewInsured);
            report.CrewLossBodiesInsured = crewInsured;
            reader.ReadValueSafe(out int crewPlayers);
            report.CrewLossPlayerCount = crewPlayers;
            reader.ReadValueSafe(out float crewFraction);
            report.CrewLossPenaltyFraction = crewFraction;
            reader.ReadValueSafe(out int crewPenalty);
            report.CrewLossPenaltyAmount = crewPenalty;
            // Absent from a host that predates the report byte: the report reads as on.
            bool reportOn = true;
            if (reader.TryBeginRead(1))
            {
                reader.ReadByte(out byte reportByte);
                reportOn = reportByte != 0;
            }

            report.Ownership = QuotaMathOwnership.FromOlderHost(reportOn);

            // All three or none; absent from a host that predates them, and so is everything after them.
            report.Receipts = NoReceipts;
            if (!reader.TryBeginRead(3))
                return report;

            reader.ReadByte(out byte grade);
            reader.ReadByte(out byte sideObjectivesAvailable);
            reader.ReadByte(out byte sideObjectivesCompleted);
            report.Grade = DecodeGrade(grade);
            report.SideObjectivesAvailable = sideObjectivesAvailable;
            report.SideObjectivesCompleted = sideObjectivesCompleted;

            // Absent from a host that predates the receipts block. A block the reader did not consume whole
            // leaves the reader somewhere inside it, so the math byte is read only after a consumed one.
            if (!ReadReceipts(ref reader, out report.Receipts) || !reader.TryBeginRead(1))
                return report;

            reader.ReadByte(out byte mathByte);
            report.Ownership = new QuotaOwnership(mathByte != 0, reportOn);
            return report;
        }

        internal static void WriteText(ref FastBufferWriter writer, string value)
        {
            string text = value ?? string.Empty;
            if (text.Length > MaxTextLength)
                text = text.Substring(0, MaxTextLength);

            writer.WriteValueSafe(text.Length);
            for (int i = 0; i < text.Length; i++)
                writer.WriteValueSafe((ushort)text[i]);
        }

        internal static void ReadText(ref FastBufferReader reader, out string value)
        {
            reader.ReadValueSafe(out int length);
            if (length < 0 || length > MaxTextLength)
            {
                value = string.Empty;
                return;
            }

            var characters = new char[length];
            for (int i = 0; i < length; i++)
            {
                reader.ReadValueSafe(out ushort character);
                characters[i] = (char)character;
            }

            value = new string(characters);
        }

        // The letter as one ASCII byte; 0 (and anything that is not a grade letter) is no grade.
        private static byte EncodeGrade(string grade)
        {
            return !string.IsNullOrEmpty(grade) && grade.Length == 1 && PerformanceReportGrade.IsGrade(grade[0])
                ? (byte)grade[0]
                : (byte)0;
        }

        private static string DecodeGrade(byte grade)
        {
            return PerformanceReportGrade.IsGrade((char)grade) ? ((char)grade).ToString() : null;
        }

        private static byte ClampToByte(int value)
        {
            return value <= 0 ? (byte)0 : value >= byte.MaxValue ? byte.MaxValue : (byte)value;
        }

        // The block for the first MaxReceipts receipts, behind its ushort length.
        private static void WriteReceipts(ref FastBufferWriter writer, ContractEffectReceipt[] receipts)
        {
            byte[] block = EncodeReceipts(receipts);
            writer.WriteValueSafe((ushort)block.Length);
            for (int i = 0; i < block.Length; i++)
                writer.WriteValueSafe(block[i]);
        }

        // True when the block was consumed whole: its length was present, at most MaxReceiptBlockLength, and
        // every byte of it was there. A longer block, one the payload cuts short, and one holding anything this
        // build cannot decode all read as no receipts; only a consumed block lets a later field be read.
        private static bool ReadReceipts(ref FastBufferReader reader, out ContractEffectReceipt[] receipts)
        {
            receipts = NoReceipts;
            if (!reader.TryBeginRead(sizeof(ushort)))
                return false;

            reader.ReadValueSafe(out ushort blockLength);
            if (blockLength > MaxReceiptBlockLength || !reader.TryBeginRead(blockLength))
                return false;

            var block = new byte[blockLength];
            for (int i = 0; i < block.Length; i++)
                reader.ReadByte(out block[i]);

            receipts = DecodeReceipts(block);
            return true;
        }

        // A receipt whose kind, direction or status this build does not define (the pipeline never makes one) is
        // left out, rather than written into a block every reader would then refuse whole.
        private static byte[] EncodeReceipts(ContractEffectReceipt[] receipts)
        {
            var block = new byte[MaxReceiptBlockLength];
            int length = 1;
            int count = 0;
            int available = receipts != null ? receipts.Length : 0;
            for (int i = 0; i < available && count < MaxReceipts; i++)
            {
                ContractEffectReceipt receipt = receipts[i];
                if (!IsDefinedReceipt((int)receipt.Planned.Kind, (int)receipt.Direction, (int)receipt.Status))
                    continue;

                string label = WireLabel(receipt.Planned.TargetLabel);
                block[length++] = (byte)receipt.Planned.Kind;
                block[length++] = (byte)receipt.Direction;
                block[length++] = (byte)receipt.Status;
                length = PutInt32(block, length, ToHundredths(receipt.Planned.Amount));
                length = PutInt32(block, length, ToHundredths(receipt.AppliedAmount));
                block[length++] = (byte)label.Length;
                for (int c = 0; c < label.Length; c++)
                    block[length++] = (byte)label[c];
                count++;
            }

            block[0] = (byte)count;
            Array.Resize(ref block, length);
            return block;
        }

        // The label is both the target id and its label on this side; a non-ASCII byte reads as '?'.
        private static ContractEffectReceipt[] DecodeReceipts(byte[] block)
        {
            if (block.Length < 1 || block[0] > MaxReceipts)
                return NoReceipts;

            var receipts = new ContractEffectReceipt[block[0]];
            int at = 1;
            for (int i = 0; i < receipts.Length; i++)
            {
                if (block.Length - at < ReceiptFixedBytes)
                    return NoReceipts;

                int kind = block[at];
                int direction = block[at + 1];
                int status = block[at + 2];
                int planned = GetInt32(block, at + 3);
                int applied = GetInt32(block, at + 3 + sizeof(int));
                int labelLength = block[at + ReceiptFixedBytes - 1];
                at += ReceiptFixedBytes;
                if (!IsDefinedReceipt(kind, direction, status)
                    || labelLength > MaxReceiptLabelLength
                    || block.Length - at < labelLength)
                {
                    return NoReceipts;
                }

                var label = new char[labelLength];
                for (int c = 0; c < labelLength; c++)
                    label[c] = AsciiOrQuestionMark((char)block[at + c]);
                at += labelLength;

                string target = new string(label);
                var effect = new ContractEffect((ContractEffectKind)kind, planned / 100d, target, target);
                var effectDirection = (ContractEffectDirection)direction;
                switch ((ContractEffectStatus)status)
                {
                    case ContractEffectStatus.Applied:
                        receipts[i] = ContractEffectReceipt.Applied(effect, effectDirection, applied / 100d);
                        break;
                    case ContractEffectStatus.Owed:
                        receipts[i] = ContractEffectReceipt.Owed(effect, effectDirection);
                        break;
                    case ContractEffectStatus.Suppressed:
                        receipts[i] = ContractEffectReceipt.Suppressed(effect, effectDirection);
                        break;
                    default:
                        receipts[i] = ContractEffectReceipt.Rejected(effect, effectDirection);
                        break;
                }
            }

            return receipts;
        }

        private static bool IsDefinedReceipt(int kind, int direction, int status)
        {
            return Enum.IsDefined(typeof(ContractEffectKind), kind)
                && Enum.IsDefined(typeof(ContractEffectDirection), direction)
                && Enum.IsDefined(typeof(ContractEffectStatus), status);
        }

        // TargetLabel (TargetId when it has none) cut to MaxReceiptLabelLength, as printable ASCII with anything else
        // a '?'. The reader's ContractEffect trims what a cut leaves at the end.
        private static string WireLabel(string label)
        {
            string text = label ?? string.Empty;
            if (text.Length > MaxReceiptLabelLength)
                text = text.Substring(0, MaxReceiptLabelLength);

            var characters = text.ToCharArray();
            for (int i = 0; i < characters.Length; i++)
                characters[i] = AsciiOrQuestionMark(characters[i]);
            return new string(characters);
        }

        private static char AsciiOrQuestionMark(char value)
        {
            return value >= ' ' && value <= '~' ? value : '?';
        }

        // An amount in hundredths, rounded half away from zero and held to the int range; not a number is 0.
        private static int ToHundredths(double amount)
        {
            if (double.IsNaN(amount))
                return 0;

            double hundredths = Math.Round(amount * 100d, MidpointRounding.AwayFromZero);
            if (hundredths >= int.MaxValue)
                return int.MaxValue;
            if (hundredths <= int.MinValue)
                return int.MinValue;
            return (int)hundredths;
        }

        private static int PutInt32(byte[] buffer, int at, int value)
        {
            buffer[at] = (byte)value;
            buffer[at + 1] = (byte)(value >> 8);
            buffer[at + 2] = (byte)(value >> 16);
            buffer[at + 3] = (byte)(value >> 24);
            return at + sizeof(int);
        }

        private static int GetInt32(byte[] buffer, int at)
        {
            return buffer[at] | buffer[at + 1] << 8 | buffer[at + 2] << 16 | buffer[at + 3] << 24;
        }
    }
}
