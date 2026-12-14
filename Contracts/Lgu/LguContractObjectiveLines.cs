using System;
using System.Collections.Generic;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.Lgu
{
    // #1614: primitive inputs keep the card's actual rows testable without live LGU objects.
    // Counts belong to the formatter, never the action text, or the card renders them twice.
    internal static class LguContractObjectiveLines
    {
        internal const string DataLocateKey = "lgu.data.locate";
        internal const string ExterminationLocateKey = "lgu.extermination.locate";
        internal const string ExtractionLocateKey = "lgu.extraction.locate";
        internal const string ExorcismLocateKey = "lgu.exorcism.locate";
        internal const string DefusalLocateKey = "lgu.defusal.locate";

        /// <summary>The longest dynamic value a status row shows after its label (DEMON, SERIAL).</summary>
        internal const int StatusValueMaxLength = 20;

        /// <summary>What a status row shows for a value nobody has read yet.</summary>
        internal const string UnknownStatusValue = "UNKNOWN";

        internal static List<MoonContractObjective> DataRetrieval(bool located, bool recovered)
        {
            return new List<MoonContractObjective>(2)
            {
                new MoonContractObjective("Locate the laptop", located ? 1 : 0, 1, key: DataLocateKey),
                // One row after the locate step: LGU announces the login screen opening and the
                // successful exit, and nothing in between (a correct password only activates a panel
                // on the interacting player's own screen), so logging in and recovering the database
                // arrive on one signal. Two rows would tick together; the card shows the one.
                new MoonContractObjective("Recover the survey database", recovered ? 1 : 0, 1, key: "lgu.data.recover"),
            };
        }

        internal static List<MoonContractObjective> Extermination(bool located, int killed, int total, bool destroyed)
        {
            // Destroying the nest closes the cull as well. LGU lets a crew clean the nest
            // whenever they like and a bug can be lost to a landmine, an eyeless dog or the
            // day ending; without this the count could sit one short forever and the card
            // would never reach its closing line.
            killed = destroyed ? total : Math.Min(killed, total);

            return new List<MoonContractObjective>(3)
            {
                new MoonContractObjective("Locate the nest", located ? 1 : 0, 1, key: ExterminationLocateKey),
                // Explicit key: the running total is a volatile payload and must not read as a
                // new objective on every kill (#520).
                new MoonContractObjective(
                    "Exterminate the hoarding bugs",
                    killed,
                    total,
                    key: "lgu.extermination.cull"),
                new MoonContractObjective("Destroy the nest", destroyed ? 1 : 0, 1, key: "lgu.extermination.destroy"),
            };
        }

        internal static List<MoonContractObjective> Extraction(bool located, bool healed, bool delivered)
        {
            return new List<MoonContractObjective>(3)
            {
                new MoonContractObjective("Locate the scavenger", located ? 1 : 0, 1, key: ExtractionLocateKey),
                new MoonContractObjective("Treat the scavenger with a medkit", healed ? 1 : 0, 1, key: "lgu.extraction.treat"),
                new MoonContractObjective("Carry the scavenger aboard", delivered ? 1 : 0, 1, key: "lgu.extraction.carry"),
            };
        }

        internal static List<MoonContractObjective> Exorcism(
            bool located, string demonName, bool ritualComplete, int placed, int total, bool failed)
        {
            return new List<MoonContractObjective>(3)
            {
                new MoonContractObjective("Locate the pentagram", located ? 1 : 0, 1, key: ExorcismLocateKey),
                // Completes on the ritual, not on the label. The demon's name comes from an
                // optional reflected member, and a status line that waits for it would let one
                // unresolved field stop the whole card from ever closing. The text still says
                // UNKNOWN until it is read.
                new MoonContractObjective(
                    "DEMON \u00B7 " + StatusValue(demonName),
                    ritualComplete ? 1 : 0,
                    1,
                    kind: MoonContractObjectiveKind.Status,
                    key: "lgu.exorcism.demon"),
                // A wrong item calls ghost girls onto the crew, so the failure is lethal.
                new MoonContractObjective(
                    "Place the ritual items",
                    placed,
                    total,
                    failed,
                    key: "lgu.exorcism.ritual",
                    lethal: failed),
            };
        }

        internal static List<MoonContractObjective> Defusal(
            bool located, string deviceSerial, string detonationText, bool wiresComplete, int cut, int total, bool detonated)
        {
            return new List<MoonContractObjective>(4)
            {
                new MoonContractObjective("Locate the device", located ? 1 : 0, 1, key: DefusalLocateKey),
                // Both status lines close on the outcome rather than on their own label, so an
                // unresolved optional member costs the detail and never the completion.
                new MoonContractObjective(
                    "SERIAL \u00B7 " + StatusValue(deviceSerial),
                    wiresComplete ? 1 : 0,
                    1,
                    kind: MoonContractObjectiveKind.Status,
                    key: "lgu.defusal.serial"),
                // The detonation clock is never failed on its own: a detonation is one event and the
                // wire line below carries it, lethal tier and all. Marking it twice would put
                // two failures on the card for one bomb.
                new MoonContractObjective(
                    detonationText,
                    wiresComplete ? 1 : 0,
                    1,
                    kind: MoonContractObjectiveKind.Status,
                    key: "lgu.defusal.timer"),
                new MoonContractObjective(
                    "Cut the wires",
                    cut,
                    total,
                    detonated,
                    key: "lgu.defusal.wires",
                    lethal: detonated),
            };
        }

        /// <summary>
        /// The Defusal timer row: the device's own countdown as <c>DETONATION · mm:ss</c>, or the
        /// word for the three states where a number would be a lie: the device lost to a
        /// detonation, the clock suspended once the wires are cut, and an unreadable timer
        /// (<paramref name="seconds"/> below 0).
        /// </summary>
        internal static string DetonationText(bool detonated, bool wiresComplete, float seconds)
        {
            if (detonated)
                return "DETONATION \u00B7 DEVICE LOST";
            if (wiresComplete)
                return "DETONATION \u00B7 SUSPENDED";
            if (seconds < 0f)
                return "DETONATION \u00B7 --:--";

            int whole = Math.Max(0, (int)Math.Floor(seconds));
            return $"DETONATION \u00B7 {whole / 60:00}:{whole % 60:00}";
        }

        /// <summary>
        /// A dynamic status value (a demon's name, a device serial) as the card shows it: upper
        /// case, printable ASCII only, trimmed and cut to <see cref="StatusValueMaxLength"/>
        /// characters. Nothing left reads <see cref="UnknownStatusValue"/>.
        /// </summary>
        internal static string StatusValue(string value)
        {
            if (string.IsNullOrEmpty(value))
                return UnknownStatusValue;

            string text = value.ToUpperInvariant();
            int printable = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (IsPrintableAscii(text[i]))
                    printable++;
            }

            if (printable < text.Length)
            {
                var kept = new char[printable];
                int at = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    if (IsPrintableAscii(text[i]))
                        kept[at++] = text[i];
                }
                text = new string(kept);
            }

            text = text.Trim();
            if (text.Length > StatusValueMaxLength)
                text = text.Substring(0, StatusValueMaxLength).TrimEnd();
            return text.Length == 0 ? UnknownStatusValue : text;
        }

        private static bool IsPrintableAscii(char c) => c >= '\u0020' && c <= '\u007E';
    }
}
