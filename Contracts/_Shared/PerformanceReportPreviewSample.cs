using System;
using System.Collections.Generic;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>#1203: which bottom row the debug report preview renders.</summary>
    internal enum PerformanceReportPreviewVariant
    {
        /// <summary>
        /// A hazard-pay round: SCRAP, CONTRACT, DEATHS, QUOTA, GRADE, the quota lowered. The name is #1203's; the
        /// row has had five cells since #1684 S5 dropped the HAZARD PAY cell.
        /// </summary>
        SixCells,
        /// <summary>The same row on a round without hazard pay, the quota raised.</summary>
        FiveCells,
        /// <summary>
        /// The <see cref="FiveCells"/> round with up to eight crew rows (MoreCompany): the four rows the other
        /// variants show, then a German Coroner cause, a Coroner joke kept under one act line, a joke left out under
        /// three XP lines and an act line alone.
        /// </summary>
        EightRows,
    }

    /// <summary>The vanilla crew-state icon a preview row shows.</summary>
    internal enum PerformanceReportPreviewPlayerState
    {
        Alive,
        Dead,
        Missing,
    }

    internal sealed class PerformanceReportPreviewRow
    {
        internal int Slot;
        internal string Name;
        internal PerformanceReportPreviewPlayerState State;
        /// <summary>What vanilla, and Coroner after it, left in the slot before the report pass.</summary>
        internal string VanillaNotes;
        /// <summary>The note block Company composes for the slot (the report's PlayerNotes entry).</summary>
        internal string CompanyNote;
        /// <summary>
        /// Stands in for Company's round-stat note candidates for the slot
        /// (<c>MoonContractRoundStats.BuildXpNoteCandidates</c>): a dead crew member's death line,
        /// and the ledger slot's act lines.
        /// </summary>
        internal IReadOnlyList<PerformanceReportNoteEntry> XpNoteCandidates = Array.Empty<PerformanceReportNoteEntry>();
        /// <summary>A protocol-1 ledger snapshot, or null keys when the slot has none.</summary>
        internal string[] SourceKeys;
        internal string[] SourceLabels;
        internal int[] SourceAmounts;
        internal int SourceTotal;

        internal bool HasLedger => SourceKeys != null;
    }

    /// <summary>
    /// #1203: the sample a debug-only preview renders through the real performance report,
    /// so a layout change can be checked in seconds rather than a full round. Pure data - no
    /// Unity and no shared state - so it is covered by the report regression tests; the
    /// in-game half lives in <c>PerformanceReportPreview</c>.
    ///
    /// The sample exercises what layout work on the report needs: a contract title, four
    /// named crew rows whose Notes take every Upgrades#671 case - the local slot's three largest
    /// XP sources from its ledger, a slot without a ledger showing Company's top act line without
    /// its amount, a dead crew member's death line over an act line, and a Coroner cause of death
    /// that wraps onto three lines, first and as its bare sentence (no heading, no leading
    /// marker, no tags) - and a hazard-pay round or one without. The local player's ledger (as
    /// in a real round) holds ten entries: labels past the 19-character budget, a crew award the
    /// Notes never list and a total above what they list. The revised quota rises in one variant
    /// and falls in the other, so both arrows are seen. #1702 S2b: under the cells, the objective
    /// line and the contract's reward receipts: three, one a line, in one variant, and the most a
    /// plan holds, two to a line, in the other.
    /// The eight-row variant adds four more crew rows past vanilla's four
    /// (<see cref="PerformanceReportPreviewVariant.EightRows"/>), as many as the HUD has slots.
    /// </summary>
    internal sealed class PerformanceReportPreviewSample
    {
        /// <summary>The most rows <see cref="PerformanceReportPreviewVariant.SixCells"/> and FiveCells show.</summary>
        internal const int MaxRows = 4;
        /// <summary>The most rows <see cref="PerformanceReportPreviewVariant.EightRows"/> shows: MoreCompany's on-screen slots.</summary>
        internal const int MaxEightRows = 8;
        // Coroner's cause, long enough to wrap onto three lines of the vanilla Notes slot.
        internal const string CoronerNotes =
            "Notes: \nCause of Death:\n* Dragged off into the dark by a Bracken while carrying the apparatus back out.";
        // Coroner's German cause, as Strings_de.xml writes a dead player's slot.
        internal const string GermanCoronerNotes = "Todesursache: \n* Hat die Landmine für einen Teller gehalten.\n";
        // Coroner's jokes for living players, under vanilla's heading; both invented.
        internal const string KeptJokeNotes = "Notes: \n* Waved at the turret.\n";
        internal const string DroppedJokeNotes = "Notes: \n* Hid in the ship all day.\n";
        private const string VanillaNotesHeader = "Notes: \n";
        private const int SampleSideObjectivesAvailable = 2;
        private const int SampleSideObjectivesCompleted = 1;

        internal PerformanceReportPreviewVariant Variant;
        internal string ContractName;
        internal int DirectivePercent;
        internal bool HazardPayApplied;
        internal string HazardPayWeather;
        internal int HazardPayPercent;
        internal int PlayersDead;
        internal float CrewLossPenaltyFraction;
        internal int QuotaBeforeModifiers;
        internal int RevisedQuota;
        internal int ScrapCollected;
        internal int ScrapInLevel;
        internal string Grade;
        /// <summary>#1684: optional objectives presented and completed (the footer line), 1 of 2.</summary>
        internal int SideObjectivesAvailable;
        internal int SideObjectivesCompleted;
        /// <summary>
        /// #1702 S2b: what the sample contract's reward effects did, as the footer prints them
        /// (<c>ContractEffectText.Format</c>).
        /// </summary>
        internal IReadOnlyList<string> FooterReceiptLines;
        /// <summary>The slot carrying the ledger; the local player's slot when it fits.</summary>
        internal int XpSlot;
        internal IReadOnlyList<PerformanceReportPreviewRow> Rows;

        /// <summary>
        /// Builds the sample for a report with <paramref name="slotCount"/> vanilla crew slots.
        /// The ledger lands on <paramref name="localSlot"/> (named <paramref name="localName"/>)
        /// when that slot is one of the sample rows, and on slot 0 otherwise.
        /// </summary>
        internal static PerformanceReportPreviewSample Build(
            PerformanceReportPreviewVariant variant,
            int slotCount,
            int localSlot,
            string localName)
        {
            int rowCount = Math.Max(0, Math.Min(
                variant == PerformanceReportPreviewVariant.EightRows ? MaxEightRows : MaxRows, slotCount));
            int xpSlot = localSlot >= 0 && localSlot < rowCount ? localSlot : 0;
            bool hazardPay = variant == PerformanceReportPreviewVariant.SixCells;
            const int directivePercent = 20;
            const int hazardPayPercent = 10;
            const float crewLossPenaltyPerPlayer = 0.12f;
            const int quotaBefore = 1200;

            var templates = new List<PerformanceReportPreviewRow>
            {
                BuildLedgerRow(string.IsNullOrWhiteSpace(localName) ? "Employee" : localName.Trim()),
                BuildCoronerRow(),
                BuildNotesRow(),
                BuildMissingRow(),
            };
            if (variant == PerformanceReportPreviewVariant.EightRows)
            {
                templates.Add(BuildGermanCoronerRow());
                templates.Add(BuildKeptJokeRow());
                templates.Add(BuildDroppedJokeRow());
                templates.Add(BuildActLineRow());
            }

            var rows = new List<PerformanceReportPreviewRow>(rowCount);
            int nextTemplate = 1;
            for (int slot = 0; slot < rowCount; slot++)
            {
                PerformanceReportPreviewRow row = slot == xpSlot ? templates[0] : templates[nextTemplate++];
                row.Slot = slot;
                rows.Add(row);
            }

            int playersDead = 0;
            foreach (PerformanceReportPreviewRow row in rows)
            {
                if (row.State != PerformanceReportPreviewPlayerState.Alive)
                    playersDead++;
            }

            // Directive and hazard pay lower the quota, casualties raise it. With the full four
            // rows (two dead) that is 1200 * 0.94 with hazard pay and 1200 * 1.04 without, so
            // the two four-row variants' QUOTA arrows point opposite ways; the eight-row sample
            // (three dead, no hazard pay) rises to 1200 * 1.16. Hazard pay has no cell; it
            // shows only in where QUOTA lands.
            float crewLossPenaltyFraction = playersDead * crewLossPenaltyPerPlayer;
            float factor = 1f - directivePercent / 100f - (hazardPay ? hazardPayPercent / 100f : 0f) + crewLossPenaltyFraction;

            return new PerformanceReportPreviewSample
            {
                Variant = variant,
                ContractName = "Containment Breach",
                DirectivePercent = directivePercent,
                HazardPayApplied = hazardPay,
                HazardPayWeather = hazardPay ? "Eclipsed" : string.Empty,
                HazardPayPercent = hazardPay ? hazardPayPercent : 0,
                PlayersDead = playersDead,
                CrewLossPenaltyFraction = crewLossPenaltyFraction,
                QuotaBeforeModifiers = quotaBefore,
                RevisedQuota = (int)Math.Round(quotaBefore * factor),
                ScrapCollected = 1284,
                ScrapInLevel = 1690,
                SideObjectivesAvailable = SampleSideObjectivesAvailable,
                SideObjectivesCompleted = SampleSideObjectivesCompleted,
                FooterReceiptLines = BuildReceiptLines(fewReceipts: hazardPay),
                // #1684: graded by the host's own rule from the sample's inputs.
                Grade = PerformanceReportGrade.Compute(
                    1284, 1690f, rows.Count, playersDead, rows.Count > 0 && playersDead >= rows.Count,
                    PerformanceReportContractResult.Success,
                    SampleSideObjectivesAvailable, SampleSideObjectivesCompleted).ToString(),
                XpSlot = xpSlot,
                Rows = rows,
            };
        }

        /// <summary>The report's PlayerNotes, one entry per vanilla slot.</summary>
        internal string[] BuildPlayerNotes(int slotCount)
        {
            var notes = new string[Math.Max(0, slotCount)];
            foreach (PerformanceReportPreviewRow row in Rows)
            {
                if (row.Slot >= 0 && row.Slot < notes.Length)
                    notes[row.Slot] = row.CompanyNote;
            }

            return notes;
        }

        // The hazard-pay variant's three receipts stack one a line under the objective line. The other's
        // eight - the most a plan holds, every kind among them, with an owed item and credits, a refused upgrade, long
        // labels and a percentage the quota floor cut short - pack two to a line, the stack's tallest and widest case.
        private static string[] BuildReceiptLines(bool fewReceipts)
        {
            const ContractEffectDirection reward = ContractEffectDirection.Reward;
            ContractEffectReceipt[] receipts = fewReceipts
                ? new[]
                {
                    ContractEffectReceipt.Applied(new ContractEffect(ContractEffectKind.QuotaPercent, 20d), reward, 20d),
                    ContractEffectReceipt.Applied(new ContractEffect(ContractEffectKind.Credits, 150d), reward, 150d),
                    ContractEffectReceipt.Owed(
                        new ContractEffect(ContractEffectKind.NextLandingItem, 2d, "Walkie-talkie", "Walkie-talkie"), reward),
                }
                : new[]
                {
                    ContractEffectReceipt.Applied(new ContractEffect(ContractEffectKind.Xp, 250d), reward, 250d),
                    ContractEffectReceipt.Applied(new ContractEffect(ContractEffectKind.QuotaPercent, 10d), reward, 7.5d),
                    ContractEffectReceipt.Applied(new ContractEffect(ContractEffectKind.QuotaFlat, 100d), reward, 100d),
                    ContractEffectReceipt.Applied(new ContractEffect(ContractEffectKind.Credits, 250d), reward, 250d),
                    ContractEffectReceipt.Owed(
                        new ContractEffect(ContractEffectKind.NextLandingItem, 2d, "Extension ladder", "Extension ladder"), reward),
                    ContractEffectReceipt.Applied(
                        new ContractEffect(ContractEffectKind.ShipUpgrade, 1d, "WiderShip", "Wider Ship"), reward, 1d),
                    ContractEffectReceipt.Rejected(
                        new ContractEffect(ContractEffectKind.ShipUpgrade, 1d, "TwoStoryShip", "Two Story Ship"), reward),
                    ContractEffectReceipt.Owed(new ContractEffect(ContractEffectKind.Credits, 100d), reward),
                };

            var lines = new string[receipts.Length];
            for (int i = 0; i < receipts.Length; i++)
                lines[i] = ContractEffectText.Format(receipts[i]);
            return lines;
        }

        // The local player's slot, as a real round leaves it: Upgrades' snapshot with nine
        // visible sources and one crew award the Notes never list (#1201), plus a paid Company
        // act line. The ledger then holds ten entries, labels past the 19-character budget (the
        // longest would wrap onto three lines or more, so their lines shorten at word boundaries)
        // and a total above what they list; the Notes show the three largest sources.
        private static PerformanceReportPreviewRow BuildLedgerRow(string name)
        {
            string[] keys =
            {
                "contract.completion",
                "subobjective.containmentbreachwavesurvived",
                "scrap.delivered",
                "combat.kills",
                "employee.record",
                "presence.interior",
                "rank.streak",
                "movement.steps",
                "scrap.discovered",
                PerformanceReportXpAmounts.LineKeys.CrewWidePrefix + "subobjective.containmentbreachwavesurvived",
            };
            string[] labels =
            {
                "Containment Breach completed",
                "Survived the third and final containment breach wave",
                "$1,284 scrap delivered to the Company ship",
                "3 hostiles killed",
                "Recovered a crewmate's body from the lower maintenance tunnels behind the reactor",
                "8m 12s inside the facility",
                "Five days in a row without losing a single crew member",
                "2,140 steps covered",
                "$406 scrap found",
                "Crew share of a breach wave",
            };
            int[] amounts = { 120, 45, 80, 36, 25, 18, 15, 12, 10, 30 };
            // Company's act line holds its own amount; the snapshot total includes it.
            var cracked = new PerformanceReportNoteEntry("Cracked the container", 30, 110);
            int total = 7 + cracked.Amount;
            for (int i = 0; i < amounts.Length; i++)
                total += amounts[i];

            var hardDrive = new PerformanceReportNoteEntry("Recovered the hard drive", 0, 40);
            return new PerformanceReportPreviewRow
            {
                Name = name,
                State = PerformanceReportPreviewPlayerState.Alive,
                VanillaNotes = VanillaNotesHeader,
                // Replaced by the composed Notes; it is also what captures the slot so the
                // report can restore it.
                CompanyNote = NoteLine("$1,284 scrap delivered.", 80),
                XpNoteCandidates = new[] { cracked, hardDrive },
                SourceKeys = keys,
                SourceLabels = labels,
                SourceAmounts = amounts,
                SourceTotal = total,
            };
        }

        // A remote crew member killed with Coroner installed and no ledger: Coroner's cause stands
        // first, as its bare sentence (the 'Cause of Death:' heading and leading '* ' dropped, tags
        // stripped), in place of Company's death line, and Company's act line
        // follows when it fits under the wrapped cause.
        private static PerformanceReportPreviewRow BuildCoronerRow()
        {
            return new PerformanceReportPreviewRow
            {
                Name = "Mira Castellanos-Whitfield",
                State = PerformanceReportPreviewPlayerState.Dead,
                VanillaNotes = CoronerNotes,
                CompanyNote = string.Join("\n",
                    NoteLine("Died to Bracken inside.", 0),
                    NoteLine("$120 scrap delivered.", 0)),
                XpNoteCandidates = new[] { DeathLine("Died to Bracken inside.") },
            };
        }

        // A remote crew member with a full three-line block of decorated notes and no ledger.
        private static PerformanceReportPreviewRow BuildNotesRow()
        {
            return new PerformanceReportPreviewRow
            {
                Name = "Dex",
                State = PerformanceReportPreviewPlayerState.Alive,
                VanillaNotes = VanillaNotesHeader,
                CompanyNote = string.Join("\n",
                    NoteLine("$206 scrap delivered.", 45),
                    NoteLine("Planted 3 survey beacons", 45),
                    NoteLine("2m 37s through the breach.", 0)),
            };
        }

        // A crew member left behind: vanilla's missing icon, Company's death line as the
        // survival fact and the act line under it.
        private static PerformanceReportPreviewRow BuildMissingRow()
        {
            return new PerformanceReportPreviewRow
            {
                Name = "xX_NightShiftJanitor_Xx",
                State = PerformanceReportPreviewPlayerState.Missing,
                VanillaNotes = VanillaNotesHeader,
                CompanyNote = string.Join("\n",
                    NoteLine("Died outside; cause unknown.", 0),
                    NoteLine("1m 12s inside the facility.", 0)),
                XpNoteCandidates = new[] { DeathLine("Died outside; cause unknown.") },
            };
        }

        // A remote crew member killed with Coroner in German: the cause stands first, as for the English row, and
        // Company's act line follows.
        private static PerformanceReportPreviewRow BuildGermanCoronerRow()
        {
            return new PerformanceReportPreviewRow
            {
                Name = "Jürgen",
                State = PerformanceReportPreviewPlayerState.Dead,
                VanillaNotes = GermanCoronerNotes,
                CompanyNote = string.Join("\n",
                    NoteLine("Died to a landmine inside.", 0),
                    NoteLine("$64 scrap delivered.", 0)),
                XpNoteCandidates = new[] { DeathLine("Died to a landmine inside.") },
            };
        }

        // A living crew member with Coroner's joke and no ledger: one act line, then the joke as the last line.
        private static PerformanceReportPreviewRow BuildKeptJokeRow()
        {
            return new PerformanceReportPreviewRow
            {
                Name = "Pip",
                State = PerformanceReportPreviewPlayerState.Alive,
                VanillaNotes = KeptJokeNotes,
                CompanyNote = NoteLine("$58 scrap delivered.", 0),
            };
        }

        // A living crew member with Coroner's joke and a ledger of three sources: three XP lines leave no room for
        // the joke.
        private static PerformanceReportPreviewRow BuildDroppedJokeRow()
        {
            string[] keys = { "scrap.delivered", "combat.kills", "presence.interior" };
            string[] labels = { "$312 scrap found", "2 hostiles killed", "6m 40s inside" };
            int[] amounts = { 60, 24, 12 };
            return new PerformanceReportPreviewRow
            {
                Name = "Okonkwo-Lindqvist",
                State = PerformanceReportPreviewPlayerState.Alive,
                VanillaNotes = DroppedJokeNotes,
                CompanyNote = NoteLine("$312 scrap delivered.", 60),
                SourceKeys = keys,
                SourceLabels = labels,
                SourceAmounts = amounts,
                SourceTotal = 96,
            };
        }

        // A living crew member with nothing but Company's act line under vanilla's heading.
        private static PerformanceReportPreviewRow BuildActLineRow()
        {
            return new PerformanceReportPreviewRow
            {
                Name = "Sal",
                State = PerformanceReportPreviewPlayerState.Alive,
                VanillaNotes = VanillaNotesHeader,
                CompanyNote = NoteLine("Opened 4 locked doors.", 0),
            };
        }

        // Company's death line as BuildXpNoteCandidates hands it over: a survival fact.
        private static PerformanceReportNoteEntry DeathLine(string text)
        {
            return new PerformanceReportNoteEntry(NoteLine(text, 0), 0, PerformanceReportNoteEntry.SurvivalFactPriority);
        }

        // One line as MoonContractRoundStats authors it: bullet, catalog stem, and the XP
        // suffix when an amount was recorded for it.
        private static string NoteLine(string text, int amount)
        {
            return "> " + text + (amount > 0 ? PerformanceReportXpAmounts.FormatSuffix(amount) : string.Empty);
        }
    }
}
