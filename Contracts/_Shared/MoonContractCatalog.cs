using System.Collections.Generic;

namespace Y4NGZCompany.Contracts._Shared
{
    internal static class MoonContractCatalog
    {
        private static readonly Dictionary<MoonContractType, MoonContractDefinition> Definitions =
            new Dictionary<MoonContractType, MoonContractDefinition>
            {
                {
                    MoonContractType.None,
                    new MoonContractDefinition(
                        "Salvage",
                        "Salvage",
                        "SALVAGE",
                        "Find scrap and get it to the ship.",
                        "Recover valuable scrap")
                },
                {
                    MoonContractType.Whistleblower,
                    new MoonContractDefinition(
                        "Whistleblower",
                        "Whistle",
                        "WHISTLEBLOWER",
                        "Corner the witness inside and hold to secure him, or neutralize him. Finish before Blacksite or the crew leaves.",
                        "Find and secure the witness",
                        "  \\  |  /\n -- [X] --\n  /  |  \\")
                },
                {
                    MoonContractType.BlackoutAudit,
                    new MoonContractDefinition(
                        "Blackout Audit",
                        "Blackout",
                        "BLACKOUT AUDIT",
                        "The power is out. Find every breaker box and flip all of its levers until the lights come back on.",
                        "Restore facility power",
                        "  [POWER]\n     |\n   --o\n     |")
                },
                {
                    MoonContractType.ShadowRaid,
                    new MoonContractDefinition(
                        "Shadow Raid",
                        "Raid",
                        "SHADOW RAID",
                        "Drop the drill in front of the sealed container. Open the cache inside and take the hard drive.",
                        "Recover the sealed hard drive",
                        "  [####]\n  | VA |\n ==    ==")
                },
                {
                    MoonContractType.ContainmentBreach,
                    new MoonContractDefinition(
                        "Containment Breach",
                        "Containment",
                        "CONTAINMENT BREACH",
                        "Enter the facility. Keep at least one crew member alive inside until lockdown ends.",
                        "Survive hostile response waves",
                        "   /\\/\\\n  (o  o)\n  /|##|\\\n   /  \\")
                },
                {
                    MoonContractType.Survey,
                    new MoonContractDefinition(
                        "Survey",
                        "Survey",
                        "SURVEY",
                        "Follow the arrow inside. Drop a beacon at each site when its ring turns green.",
                        "Deploy survey beacons",
                        "  .------.\n  |SCAN>>|\n  |  03  |\n  '------'")
                },
                {
                    MoonContractType.Payload,
                    new MoonContractDefinition(
                        "Payload Haul",
                        "Payload",
                        "PAYLOAD HAUL",
                        "Push the cart outside. Park it by the ship magnet, release the handle and switch on the magnet.",
                        "Deliver sealed containment cargo",
                        "  .------.\n  |[####]|\n  | (o)  |\n  '-oo--oo'")
                },
                {
                    MoonContractType.WasteDisposal,
                    new MoonContractDefinition(
                        "Waste Disposal",
                        "Disposal",
                        "WASTE DISPOSAL",
                        "Find the incinerator, load scrap worth the screen target, close the door and start the burn. Repair faults to resume. Collect the sellable ingot out front.",
                        "Incinerate assigned scrap",
                        "   /^^\\\n  |FIRE|\n  |____|\n  /|  |\\")
                },
                {
                    MoonContractType.PestControl,
                    new MoonContractDefinition(
                        "Pest Control",
                        "Pest",
                        "PEST CONTROL",
                        "Find the cage rig inside. Lure a live monster onto the platform and pull the lever to exterminate it. Higher risk needs more.",
                        "Trap and exterminate a specimen",
                        "   ______\n  /|    |\\\n /_|____|_\\\n   | () |")
                },
                // #803: the Lategame Upgrades-backed directives. The mechanics are LGU's; the
                // copy, the rotation slot and the payout framing are Contracted's.
                {
                    MoonContractType.LguDataRetrieval,
                    new MoonContractDefinition(
                        "Data Retrieval",
                        "Data",
                        "DATA RETRIEVAL",
                        "Find the laptop and note its IP. Run 'bruteforce <ip>' on the ship terminal, then log in on the laptop and download survey.db.",
                        "Recover the survey database",
                        "  .------.\n  |>_    |\n  '------'\n  [======]")
                },
                {
                    MoonContractType.LguExtermination,
                    new MoonContractDefinition(
                        "Extermination",
                        "Exterminate",
                        "EXTERMINATION",
                        "Find the hoarding bug nest and destroy it. That finishes the job even if some bugs are still alive.",
                        "Destroy the hoarding bug nest",
                        "   .-''-.\n  ( o  o )\n   '-..-'\n  /_||||_\\")
                },
                {
                    MoonContractType.LguExtraction,
                    new MoonContractDefinition(
                        "Extraction",
                        "Extract",
                        "EXTRACTION",
                        "Find the downed scavenger, heal him with the medkit left on the moon, then carry him into the ship.",
                        "Rescue the downed scavenger",
                        "   .--.\n  ( ++ )\n  /|__|\\\n  _|  |_")
                },
                {
                    MoonContractType.LguExorcism,
                    new MoonContractDefinition(
                        "Exorcism",
                        "Exorcism",
                        "EXORCISM",
                        // #804: the item count comes from the demon's list, so the text names none, and the
                        // order is not enforced - LGU's altar only checks that the item is on the demon's list.
                        "Find the pentagram and run 'demon <name>' on the terminal for its item list. Place those items on it. A wrong item fails the ritual and calls ghost girls.",
                        "Complete the banishing ritual",
                        "   /\\_/\\\n  <  *  >\n   \\/ \\/\n  ---------")
                },
                {
                    MoonContractType.LguDefusal,
                    new MoonContractDefinition(
                        "Defusal",
                        "Defusal",
                        "DEFUSAL",
                        "Find the device and read its serial. Run 'lookup <serial>' on the terminal and cut the wires in the order it gives. A wrong cut or timeout sets it off.",
                        "Disarm the armed device",
                        "  .--------.\n  | * ARM  |\n  | //// |\n  '--------'")
                }
            };

        internal static MoonContractDefinition Get(MoonContractType type)
        {
            if (Definitions.TryGetValue(type, out var definition))
                return definition;
            return Definitions[MoonContractType.None];
        }
    }
}
