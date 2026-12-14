using System;
using System.Globalization;
using System.Text;
using HarmonyLib;
using TMPro;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.PestControl;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    internal static class MoonContractShipMonitor
    {
        private const float RefreshIntervalSeconds = 0.15f;

        // The monitor's own paragraph spacing is the vanilla prefab's times this, for every moon. At 0.75 the
        // seven-row worst case (see MoonContractShipMonitorText.ShipMonitorRowBudget) ends with REWARD below the
        // level video and inside the screen (#1955 S10 rework 2, computed from the S10-P2 shots). Auto sizing
        // stays off, so nothing shrinks.
        private const float ParagraphSpacingScale = 0.75f;
        private static float _nextRefreshAt;

        // The lines only change when one of the raw inputs behind them changes, so the 0.15s
        // tick compares a cheap key built from those inputs and skips the formatting and the
        // TMP property writes entirely on every other tick (including the whole time the ship
        // is in orbit, and the whole time the setting is off after the restore).
        //
        // _captured is the monitor instance the mod styled and _vanilla the style it had before the
        // first write; _wrote is true from that write until the style is put back.
        private static TextMeshProUGUI _captured;
        private static TextStyle _vanilla;
        private static bool _wrote;
        private static bool _vanillaPending;
        private static string _lastPlanetName;
        private static MoonContractType _lastContract = (MoonContractType)(-1);
        private static bool _lastNoContract;
        private static char _lastRiskTier;
        private static LevelWeatherType _lastWeather = (LevelWeatherType)(-1);
        private static int _lastPestCapturesRequired;
        private static bool _lastChallengeFile;
        private static int _lastSummaryRevision;
        private static string _lastReward;
        private static string _lastText;

        internal static void Tick()
        {
            if (Time.unscaledTime < _nextRefreshAt)
                return;

            _nextRefreshAt = Time.unscaledTime + RefreshIntervalSeconds;
            RefreshCurrent();
        }

        internal static void RefreshCurrent() => Refresh(vanillaJustRan: false);

        // The game's own route display refresh has just put its text on the monitor.
        internal static void AfterVanillaRefresh() => Refresh(vanillaJustRan: true);

        private static void Refresh(bool vanillaJustRan)
        {
            StartOfRound start = StartOfRound.Instance;
            TextMeshProUGUI text = start != null ? start.screenLevelDescription : null;
            SelectableLevel level = start != null ? start.currentLevel : null;
            if (text == null || level == null)
                return;

            // A new lobby brings a new monitor; the old one was never ours to put back.
            if (!ReferenceEquals(text, _captured))
            {
                _wrote = false;
                _vanillaPending = false;
            }

            bool enabled = ContractsBootstrap.ShipMonitorText?.Value ?? true;
            bool leaving = !enabled && (_wrote || _vanillaPending);
            MoonContractShipMonitorPolicy.Decision step = MoonContractShipMonitorPolicy.Decide(
                enabled, _wrote, _vanillaPending,
                leaseHolds: leaving && DaysLeftPopupReplayGate.MonitorLeaseHolds(narrowed: true),
                labelShown: leaving && text.enabled);
            if (!step.Write)
            {
                if (leaving)
                    LeaveMonitor(text, step, vanillaJustRan);
                return;
            }

            MoonContractType contract = MoonContractState.GetCurrentContract();
            // #1760 W14-B: a None assignment on a moon that never takes a contract reads "-".
            bool noContract = contract == MoonContractType.None && MoonContractState.IsNoContractLevel(level);
            char riskTier = MoonContractState.GetCurrentRiskTier();
            LevelWeatherType weatherType = level.currentWeather;
            // #1878: the Pest Control objective names the effective capture count (the trap's
            // replicated value, else the local config's in orbit), so a change in it re-renders the line.
            int pestCapturesRequired = contract == MoonContractType.PestControl
                ? PestControlContract.GetCapturesRequired()
                : 0;

            // Allocation-free change gate over the raw inputs, checked before any formatting.
            // The vanilla route display can still overwrite the label, so the gate also confirms
            // our last rendered string is still the one on screen - one ordinal string compare
            // instead of the whole formatting pass. The reward text is read only when the summary
            // revision or another input moved; an unchanged shortened reward keeps the render.
            bool challengeFile = start.isChallengeFile;
            int summaryRevision = MoonContractState.EffectSummaryRevision;
            bool unchanged = _wrote
                && contract == _lastContract
                && noContract == _lastNoContract
                && riskTier == _lastRiskTier
                && weatherType == _lastWeather
                && pestCapturesRequired == _lastPestCapturesRequired
                && challengeFile == _lastChallengeFile
                && string.Equals(level.PlanetName, _lastPlanetName, StringComparison.Ordinal)
                && string.Equals(text.text, _lastText, StringComparison.Ordinal);
            if (unchanged && summaryRevision == _lastSummaryRevision)
                return;

            string rewardSummary = MoonContractState.GetContractEffectSummaryForLevel(level, ContractEffectDirection.Reward);
            string reward = MoonContractShipMonitorText.Reward(rewardSummary);
            if (unchanged && string.Equals(reward, _lastReward, StringComparison.Ordinal))
            {
                _lastSummaryRevision = summaryRevision;
                return;
            }

            MoonContractDefinition definition = MoonContractNoContractRule.Present(contract, noContract);
            string orbiting = CleanValue(level.PlanetName, "Unknown Moon");
            string contractName = CleanValue(definition.DisplayName, "Salvage");
            // #716/E12: an empty riskLevel makes GetCurrentRiskTier return '\0', which
            // rendered as a stray control character. Route it through CleanValue so it
            // falls back to a dash instead.
            string risk = CleanValue(riskTier == '\0' ? string.Empty : riskTier.ToString(), "-");
            // A8-F5: resolve modded WeatherRegistry names instead of printing raw enum integers.
            string registryWeather = Y4NGZCompany.Core.Compatibility.WeatherChangeAlerts.TryGetRegistryName(weatherType);
            string weather = !string.IsNullOrWhiteSpace(registryWeather)
                ? CleanValue(registryWeather, "None")
                : FormatIdentifier(weatherType.ToString());
            // A moon that shows no contract has no objective to name, and no reward line.
            string desiredText = MoonContractShipMonitorText.Build(
                orbiting, contractName, risk, weather,
                noContract ? null : GetObjectiveSummary(definition, contract), rewardSummary);

            // The style the monitor has right now is the one to put back, so it is read before the first write
            // since the last restore, never after one of ours.
            if (!_wrote)
                CaptureVanillaStyle(text);

            _wrote = true;
            _vanillaPending = false;
            _lastPlanetName = level.PlanetName;
            _lastContract = contract;
            _lastNoContract = noContract;
            _lastRiskTier = riskTier;
            _lastWeather = weatherType;
            _lastPestCapturesRequired = pestCapturesRequired;
            _lastChallengeFile = challengeFile;
            _lastSummaryRevision = summaryRevision;
            _lastReward = reward;
            _lastText = desiredText;

            text.richText = true;
            text.enableWordWrapping = true;
            text.enableAutoSizing = false;
            // B7-F3: keep monitor text cleanly inside bounds and clear of the planet video area.
            text.fontSize = 23f;
            text.fontStyle = FontStyles.Normal;
            text.alignment = TextAlignmentOptions.TopLeft;
            text.overflowMode = TextOverflowModes.Truncate;
            text.lineSpacing = 1f;
            text.paragraphSpacing = _vanilla.ParagraphSpacing * ParagraphSpacingScale;
            text.margin = new Vector4(12f, 8f, 12f, 8f);
            text.color = Color.white;
            if (!string.Equals(text.text, desiredText, StringComparison.Ordinal))
                text.text = desiredText;
        }

        private static void CaptureVanillaStyle(TextMeshProUGUI text)
        {
            bool newMonitor = !ReferenceEquals(text, _captured);
            _captured = text;
            _vanilla = new TextStyle(text);
            if (newMonitor)
            {
                ContractsBootstrap.Log?.LogInfo(string.Format(
                    CultureInfo.InvariantCulture,
                    "[MoonContracts.ShipMonitor] Vanilla monitor style: paragraphSpacing={0}, lineSpacing={1}, fontSize={2}; the mod writes paragraphSpacing x {3}.",
                    _vanilla.ParagraphSpacing, _vanilla.LineSpacing, _vanilla.FontSize, ParagraphSpacingScale));
            }
        }

        // The setting is off on a monitor the mod wrote to: the style comes back now, and the game's refresh
        // (text, video, map camera) when the policy lets it. State is settled before the game's call, whose
        // postfix comes back through AfterVanillaRefresh.
        private static void LeaveMonitor(
            TextMeshProUGUI text, MoonContractShipMonitorPolicy.Decision step, bool vanillaJustRan)
        {
            if (step.RestoreStyle)
            {
                _vanilla.ApplyTo(text);
                _wrote = false;
                // The gate cannot pass with _wrote clear; this only drops the held strings.
                _lastText = null;
                _lastReward = null;
                _lastPlanetName = null;
            }

            _vanillaPending = step.VanillaPending && !vanillaJustRan;
            if (step.VanillaRefresh && !vanillaJustRan)
                StartOfRound.Instance.SetMapScreenInfoToCurrentLevel();
        }

        private static string GetObjectiveSummary(MoonContractDefinition definition, MoonContractType contract)
        {
            // #1878: one capture keeps the catalog wording; a higher count is named.
            if (contract == MoonContractType.PestControl)
            {
                int required = PestControlContract.GetCapturesRequired();
                if (required > 1)
                    return MoonContractShipMonitorText.TrapObjective(required);
            }

            return CleanValue(definition.Objective, "Recover valuable scrap");
        }

        private static string CleanValue(string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
                return fallback;

            string[] words = value.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            return words.Length > 0 ? string.Join(" ", words) : fallback;
        }

        private static string FormatIdentifier(string value)
        {
            string cleaned = CleanValue(value, "None");
            if (string.Equals(cleaned, "None", StringComparison.OrdinalIgnoreCase))
                return "None";

            StringBuilder result = new StringBuilder(cleaned.Length + 4);
            for (int i = 0; i < cleaned.Length; i++)
            {
                char current = cleaned[i];
                if (i > 0 && char.IsUpper(current) && char.IsLower(cleaned[i - 1]))
                    result.Append(' ');
                result.Append(current);
            }
            return result.ToString();
        }

        // The TMP properties RefreshCurrent sets, as the monitor had them before its first write.
        private readonly struct TextStyle
        {
            internal readonly float FontSize;
            internal readonly float LineSpacing;
            internal readonly float ParagraphSpacing;
            private readonly bool _richText;
            private readonly bool _wordWrapping;
            private readonly bool _autoSizing;
            private readonly FontStyles _fontStyle;
            private readonly TextAlignmentOptions _alignment;
            private readonly TextOverflowModes _overflowMode;
            private readonly Vector4 _margin;
            private readonly Color _color;

            internal TextStyle(TextMeshProUGUI text)
            {
                _richText = text.richText;
                _wordWrapping = text.enableWordWrapping;
                _autoSizing = text.enableAutoSizing;
                FontSize = text.fontSize;
                _fontStyle = text.fontStyle;
                _alignment = text.alignment;
                _overflowMode = text.overflowMode;
                LineSpacing = text.lineSpacing;
                ParagraphSpacing = text.paragraphSpacing;
                _margin = text.margin;
                _color = text.color;
            }

            internal void ApplyTo(TextMeshProUGUI text)
            {
                text.richText = _richText;
                text.enableWordWrapping = _wordWrapping;
                text.enableAutoSizing = _autoSizing;
                text.fontSize = FontSize;
                text.fontStyle = _fontStyle;
                text.alignment = _alignment;
                text.overflowMode = _overflowMode;
                text.lineSpacing = LineSpacing;
                text.paragraphSpacing = ParagraphSpacing;
                text.margin = _margin;
                text.color = _color;
            }
        }
    }

    [HarmonyPatch]
    internal static class MoonContractShipMonitorPatches
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(StartOfRound), "SetMapScreenInfoToCurrentLevel")]
        private static void RefreshAfterRouteDisplayUpdate()
        {
            MoonContractShipMonitor.AfterVanillaRefresh();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(StartOfRound), "SetPlanetsWeather")]
        private static void RefreshAfterWeatherUpdate()
        {
            MoonContractShipMonitor.RefreshCurrent();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(StartOfRound), "LateUpdate")]
        private static void KeepContractDisplayAuthoritative()
        {
            MoonContractShipMonitor.Tick();
        }
    }
}
