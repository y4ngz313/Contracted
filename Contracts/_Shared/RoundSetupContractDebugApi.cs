// Reflection contract: Y4NGZDebugTools finds this class and its methods by name. Do not rename
// them or change their parameters or return types.
using System;
using System.Collections.Generic;
using System.Globalization;
using Y4NGZCompany.Core;
using Y4NGZCompany.RoundSetup;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Host-only debug entry points that force a moon's contract. A forced contract wins over the
    /// weights, the config switches and the allow and deny lists, and is refused only when it cannot
    /// work there. Before the landing it shows on the terminal and takes the route lock at once; a
    /// landed round keeps its contract and the force takes the next landing. A one-shot belongs to
    /// the next landing and ends when that landing's ship leaves; a sticky force stays until cleared
    /// or the lobby ends. Changing calls answer <c>ok: </c> or <c>refused: </c> and one sentence;
    /// <see cref="ListContracts"/> and <see cref="GetStateJson"/> work on every peer and change nothing.
    /// </summary>
    public static class RoundSetupContractDebugApi
    {
        /// <summary>One line per selectable contract, judged for the routed moon:
        /// <c>name|display name|true or false|reason when false</c>.</summary>
        public static string[] ListContracts()
        {
            try
            {
                SelectableLevel level = StartOfRound.Instance?.currentLevel;
                MoonContractType[] contracts = ContractSelectionConfig.SelectableContracts;
                var lines = new string[contracts.Length];
                for (int i = 0; i < contracts.Length; i++)
                {
                    MoonContractType contract = contracts[i];
                    string displayName = MoonContractCatalog.Get(contract).DisplayName;
                    string refusal = level != null
                        ? MoonContractState.GetForcedContractRefusal(level, contract)
                        : MoonContractForceRule.Refusal(contract, displayName, string.Empty,
                            MoonContractLguBridge.IsContractCapabilityAvailable(contract), noContractMoon: false, interiorPoolFailure: null);
                    lines[i] = $"{contract}|{displayName}|{(refusal == null ? "true" : "false")}|{refusal}";
                }

                return lines;
            }
            catch (Exception ex)
            {
                return new[] { RoundSetupDebugReply.InternalError(nameof(ListContracts), ex) };
            }
        }

        /// <summary>
        /// Forces <paramref name="contract"/> (enum name) on <paramref name="moon"/>: <c>current</c>,
        /// a level id, or a planet name with or without its number.
        /// </summary>
        public static string ForceContract(string moon, string contract, bool sticky)
        {
            try
            {
                StartOfRound start = StartOfRound.Instance;
                string refusal = RoundSetupDebugReply.AuthorityRefusal(start);
                if (refusal != null)
                    return refusal;
                if (!TryResolveMoon(start, moon, out int index, out refusal)
                    || !MoonContractForceRule.TryParseContract(contract, ContractSelectionConfig.SelectableContracts, out MoonContractType forced, out refusal))
                    return RoundSetupDebugReply.Refused(refusal);

                SelectableLevel level = start.levels[index];
                refusal = MoonContractState.GetForcedContractRefusal(level, forced);
                if (refusal != null)
                    return RoundSetupDebugReply.Refused(refusal);

                MoonContractState.SetForcedContract(index, forced, sticky);
                string forcedText = $"{MoonContractCatalog.Get(forced).DisplayName} is forced on {level.PlanetName} "
                    + (sticky ? "for every landing there until cleared" : "for the next landing");
                if (MoonContractState.IsBeforeLanding(start))
                    return RoundSetupDebugReply.Ok(forcedText + " and applies now.");
                if (ReferenceEquals(start.currentLevel, level))
                    return RoundSetupDebugReply.Ok($"{forcedText}; the running round keeps {ShownContract(level)}.");
                return RoundSetupDebugReply.Ok(forcedText + ".");
            }
            catch (Exception ex)
            {
                return RoundSetupDebugReply.InternalError(nameof(ForceContract), ex);
            }
        }

        /// <summary>Drops the force on <paramref name="moon"/>, or every force for <c>all</c>; the
        /// moon shows its rolled contract again.</summary>
        public static string ClearForcedContract(string moon)
        {
            try
            {
                StartOfRound start = StartOfRound.Instance;
                string refusal = RoundSetupDebugReply.AuthorityRefusal(start);
                if (refusal != null)
                    return refusal;

                bool landed = !MoonContractState.IsBeforeLanding(start);
                if (string.Equals(moon?.Trim(), "all", StringComparison.OrdinalIgnoreCase))
                {
                    int cleared = MoonContractState.ClearForcedContracts(-1, lobbyEnd: false);
                    if (cleared == 0)
                        return RoundSetupDebugReply.Ok("No contract was forced.");
                    return RoundSetupDebugReply.Ok($"Cleared {cleared} forced contract{(cleared == 1 ? string.Empty : "s")}; "
                        + (landed ? "the running round keeps its contract and the other moons" : "the moons")
                        + " show their rolled contracts again.");
                }

                if (!TryResolveMoon(start, moon, out int index, out refusal))
                    return RoundSetupDebugReply.Refused(refusal);

                SelectableLevel level = start.levels[index];
                if (MoonContractState.ClearForcedContracts(index, lobbyEnd: false) == 0)
                    return RoundSetupDebugReply.Ok($"No contract was forced on {level.PlanetName}.");
                if (landed && ReferenceEquals(start.currentLevel, level))
                    return RoundSetupDebugReply.Ok($"Cleared the forced contract on {level.PlanetName}; the running round keeps {ShownContract(level)}.");
                return RoundSetupDebugReply.Ok($"Cleared the forced contract on {level.PlanetName}; it shows {ShownContract(level)} again.");
            }
            catch (Exception ex)
            {
                return RoundSetupDebugReply.InternalError(nameof(ClearForcedContract), ex);
            }
        }

        /// <summary>One line of JSON: the host's forces and the routed moon's contract.</summary>
        public static string GetStateJson()
        {
            try
            {
                StartOfRound start = StartOfRound.Instance;
                bool host = NetRole.IsServerOrHost(start);
                var root = new Y4NGZJsonObject();
                root.SetString("authority", host ? "host" : "client");
                root.Set("forced", host ? BuildForcedJson(start) : null);
                root.Set("current", start != null && start.currentLevel != null ? BuildCurrentJson(start) : null);
                return Y4NGZJson.Write(root, prettyPrint: false);
            }
            catch (Exception ex)
            {
                return RoundSetupDebugReply.InternalError(nameof(GetStateJson), ex);
            }
        }

        private static Y4NGZJsonArray BuildForcedJson(StartOfRound start)
        {
            var forced = new Y4NGZJsonArray();
            foreach (KeyValuePair<int, RoundSetupForce<MoonContractType>> entry in MoonContractState.ForcedContractSlots)
            {
                SelectableLevel level = start.levels != null && entry.Key < start.levels.Length ? start.levels[entry.Key] : null;
                var item = new Y4NGZJsonObject();
                item.SetInt("levelId", level != null ? level.levelID : -1);
                item.SetString("moon", level != null ? level.PlanetName : string.Empty);
                item.SetString("contract", entry.Value.Value.ToString());
                item.SetBool("sticky", entry.Value.Sticky);
                item.SetString("landing", entry.Value.BoundToLanding ? "this" : "next");
                forced.Add(item);
            }

            return forced;
        }

        private static Y4NGZJsonObject BuildCurrentJson(StartOfRound start)
        {
            SelectableLevel level = start.currentLevel;
            var current = new Y4NGZJsonObject();
            current.SetInt("levelId", level.levelID);
            current.SetString("moon", level.PlanetName);
            current.SetString("contract", MoonContractState.GetContractForLevel(level).ToString());
            current.SetString("displayName", MoonContractState.GetDisplayNameForLevel(level));
            current.SetBool("locked", MoonContractState.IsContractLocked(level));
            current.SetBool("landed", !MoonContractState.IsBeforeLanding(start));
            return current;
        }

        private static string ShownContract(SelectableLevel level)
            => MoonContractCatalog.Get(MoonContractState.GetContractForLevel(level)).DisplayName;

        /// <summary>
        /// <c>current</c>, a level id, or a planet name: first exactly (ignoring case, with or
        /// without the number), then by letters and digits only. Never by substring; a name two
        /// moons share is refused.
        /// </summary>
        private static bool TryResolveMoon(StartOfRound start, string moon, out int index, out string reason)
        {
            index = -1;
            reason = null;
            string query = moon?.Trim() ?? string.Empty;
            SelectableLevel[] levels = start.levels;
            if (levels == null)
            {
                reason = "The moon list is not loaded.";
                return false;
            }

            if (query.Length == 0)
            {
                reason = "No moon was named.";
                return false;
            }

            if (string.Equals(query, "current", StringComparison.OrdinalIgnoreCase))
            {
                index = MoonContractState.FindLevelIndex(start.currentLevel);
                if (index < 0)
                    reason = "There is no current moon.";
                return index >= 0;
            }

            if (int.TryParse(query, NumberStyles.Integer, CultureInfo.InvariantCulture, out int levelId))
            {
                int matches = 0;
                for (int i = 0; i < levels.Length; i++)
                {
                    if (levels[i] != null && levels[i].levelID == levelId)
                    {
                        matches++;
                        index = i;
                    }
                }

                if (matches == 1)
                    return true;
                index = -1;
                reason = matches == 0 ? $"No moon has level id {levelId}." : $"More than one moon has level id {levelId}.";
                return false;
            }

            string key = ContractConfigRules.NormalizeLookupKey(query);
            for (int pass = 0; pass < 2; pass++)
            {
                int matches = 0;
                for (int i = 0; i < levels.Length; i++)
                {
                    SelectableLevel level = levels[i];
                    if (level == null)
                        continue;

                    string planet = level.PlanetName?.Trim() ?? string.Empty;
                    string numberless = MoonContractCatalogueFormatter.NumberlessMoonName(planet);
                    bool match = pass == 0
                        ? string.Equals(planet, query, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(numberless, query, StringComparison.OrdinalIgnoreCase)
                        : key.Length > 0
                            && (ContractConfigRules.NormalizeLookupKey(planet) == key
                                || ContractConfigRules.NormalizeLookupKey(numberless) == key);
                    if (!match)
                        continue;

                    matches++;
                    index = i;
                }

                if (matches == 1)
                    return true;
                if (matches > 1)
                {
                    index = -1;
                    reason = $"More than one moon matches '{query}'.";
                    return false;
                }
            }

            reason = $"No moon is named '{query}'.";
            return false;
        }
    }
}
