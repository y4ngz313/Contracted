using System;

using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Interop;
using Y4NGZCore.Modules.Quota;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static class QuotaOverhaulRules
    {
        internal const string DefaultHazardPayPercentByWeather = "Eclipse=10";

        private const string BaseQuotaKey = "Y4NGZ_QuotaOverhaulBaseQuota";
        private const string FirstQuotaPlayerCountKey = "Y4NGZ_QuotaOverhaulFirstQuotaPlayerCount";
        private const string MoonPlayerCountKey = "Y4NGZ_QuotaOverhaulMoonPlayerCount";

        private static int _baseQuota;
        private static bool _hasBaseQuota;
        private static int _recordPlayersThisQuota;
        private static int _recordPlayersThisMoon;
        private static int _pendingRolloverQuota;
        private static bool _deathPenaltyModifierWarned;

        /// <summary>
        /// Optional death-penalty fraction modifier supplied by companion mods
        /// (Y4NGZUpgrades' Veteran). Receives the computed per-round-end penalty
        /// fraction and returns a possibly-reduced fraction; the result is clamped
        /// to [0, original] so a modifier can only reduce the penalty, never
        /// increase it. Applied on the server/host path when the crew-loss quota
        /// penalty is charged. Same seam pattern as
        /// CctvSupportApi.DetectionTimeMultiplierProvider.
        /// </summary>
        public static System.Func<float, float> DeathPenaltyFractionModifier = null;

        /// <summary>
        /// The host's quota verdict, read live: <c>[Quota] Enabled</c>, and whether the QuotaOverhaul mod is
        /// loaded beside it. With QuotaOverhaul loaded and Enabled on, Contracted's quota math is off and its
        /// performance report stays; the first such answer in a game process logs one Info line. Only host
        /// paths ask: a client takes the verdict from the host's round-end report.
        /// </summary>
        internal static QuotaOwnership Ownership
        {
            get
            {
                bool enabled = ContractsBootstrap.QuotaOverhaulEnabled == null || ContractsBootstrap.QuotaOverhaulEnabled.Value;
                QuotaOwnership ownership = QuotaMathOwnership.Decide(
                    enabled,
                    enabled && PluginPresence.IsLoaded(QuotaMathOwnership.QuotaOverhaulGuid, ContractsBootstrap.Log));
                if (QuotaMathOwnership.ShouldLogYield(ownership))
                {
                    PluginPresence.TryGetVersion(QuotaMathOwnership.QuotaOverhaulGuid, out string name, out Version version);
                    ContractsBootstrap.Log?.LogInfo(
                        QuotaMathOwnership.YieldNotice(name ?? "QuotaOverhaul", version?.ToString() ?? "unknown"));
                }

                return ownership;
            }
        }

        /// <summary>
        /// True when this machine owns quota decisions: the host of a live session, or any
        /// machine with no live session at all (solo save load before the session is listening,
        /// and the offline regression harness, both of which behave as the host does).
        /// Mirrors <c>ContractProgressionNetwork.BroadcastServer</c>'s "no live session" branch.
        /// </summary>
        internal static bool IsServerRuntime()
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return true;

            return manager.IsServer;
        }

        /// <summary>
        /// Single choke point for every quota-target write. A quota of $0 reads as
        /// already fulfilled to vanilla (<c>timeUntilDeadline</c> checks against $0 sold), so
        /// the target is floored at $1; a lower attempt is logged as a warning.
        /// </summary>
        internal static int ClampQuotaTarget(int quota, string context)
        {
            int clamped = Mathf.Clamp(quota, 1, 1000000000);
            if (quota < 1)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.Quota] Refused quota target ${quota} ({context}); floored to ${clamped} - a $0 quota reads as already fulfilled (#517).");
            }

            return clamped;
        }

        /// <summary>
        /// Client-side apply for a quota the host authored. Never touches the save file:
        /// a client's <c>currentSaveFileName</c> is its own solo slot.
        /// </summary>
        internal static void ApplyReplicatedQuota(int quota, string reason)
        {
            var time = TimeOfDay.Instance;
            if (time == null || quota < 0)
                return;

            time.profitQuota = ClampQuotaTarget(quota, string.IsNullOrWhiteSpace(reason) ? "host sync" : reason);
            time.UpdateProfitQuotaCurrentTime();
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Applied host quota ${time.profitQuota} ({(string.IsNullOrWhiteSpace(reason) ? "host sync" : reason)}).");
        }

        internal static int CalculateFirstQuotaPlayerScaledBase(int playerCount)
        {
            int startingQuota = Mathf.Max(1, ContractsBootstrap.QuotaStartingQuota?.Value ?? 200);
            if (ContractsBootstrap.QuotaPlayerMultiplierEnabled != null && !ContractsBootstrap.QuotaPlayerMultiplierEnabled.Value)
                return startingQuota;

            int cap = Mathf.Max(1, ContractsBootstrap.QuotaPlayerMultiplierCap?.Value ?? 8);
            int threshold = Mathf.Max(0, ContractsBootstrap.QuotaPlayerMultiplierThreshold?.Value ?? 1);
            int countedPlayers = Mathf.Clamp(Mathf.Max(1, playerCount), 1, cap) - threshold;
            if (countedPlayers < 0)
                countedPlayers = 0;

            float perPlayer = Mathf.Max(0f, ContractsBootstrap.QuotaPlayerMultiplierPerPlayer?.Value ?? 0.25f);
            float quota = startingQuota * (1f + perPlayer * countedPlayers);
            return Mathf.Max(1, Mathf.FloorToInt(quota));
        }

        internal static void EnsureSaveStateLoaded(StartOfRound start)
        {
            if (start == null || start.isChallengeFile)
                return;

            var time = TimeOfDay.Instance;
            if (time == null)
                return;

            if (!IsServerRuntime())
            {
                // A client's currentSaveFileName is its own solo save slot, so neither
                // reading run state from it nor writing into it means anything here. The host's
                // quota reaches this machine through vanilla's OnPlayerConnectedClientRpc and
                // through QuotaSyncNetwork. Drop any state left over from a previous session
                // this process hosted so nothing stale can leak into a client's report.
                ResetLocalState();
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts] Quota overhaul save state skipped on client; host quota is authoritative.");
                return;
            }

            QuotaOwnership ownership = Ownership;
            if (!ownership.MathOn)
            {
                if (ownership.Yielded)
                    ForgetSavedBaseQuota();
                return;
            }

            LoadSavedState(time);

            if (time.timesFulfilledQuota <= 0 && !_hasBaseQuota)
            {
                if (time.quotaFulfilled <= 0 && start.gameStats.daysSpent <= 0)
                {
                    InitializeNewRun(start, "save load");
                    return;
                }

                _baseQuota = Mathf.Max(1, time.profitQuota);
                _hasBaseQuota = true;
                _recordPlayersThisQuota = Mathf.Max(1, GetCurrentTotalPlayers(start));
                _recordPlayersThisMoon = _recordPlayersThisQuota;
                SaveAllQuotaState(time);
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Inferred quota overhaul base quota ${_baseQuota} from existing first-quota save.");
                return;
            }

            if (!_hasBaseQuota)
            {
                _baseQuota = Mathf.Max(1, time.profitQuota);
                _hasBaseQuota = true;
                SaveBaseQuota(_baseQuota);
            }
        }

        internal static void ResetSessionState()
        {
            ResetLocalState();
        }

        private static void ResetLocalState()
        {
            _baseQuota = 0;
            _hasBaseQuota = false;
            _recordPlayersThisQuota = 0;
            _recordPlayersThisMoon = 0;
            _pendingRolloverQuota = 0;
        }

        // While QuotaOverhaul owns the quota Contracted saves no base quota, so a saved one goes stale. Deleting
        // it means a later load without QuotaOverhaul infers the base from the quota the save holds, rather than
        // rolling the quota back to the stale base at the next rollover.
        private static void ForgetSavedBaseQuota()
        {
            ResetLocalState();
            string saveName = GetSaveName();
            if (string.IsNullOrWhiteSpace(saveName) || !ES3.KeyExists(BaseQuotaKey, saveName))
                return;

            ES3.DeleteKey(BaseQuotaKey, saveName);
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Quota] Dropped Contracted's saved base quota from {saveName}: QuotaOverhaul owns the quota, so a later round without it starts from the quota the save holds.");
        }

        internal static void InitializeNewRun(StartOfRound start, string reason)
        {
            if (start == null || start.isChallengeFile)
                return;

            // Host-authoritative. StartOfRound.ResetShip runs on every machine, so
            // without this gate a client would rewrite its own quota and solo save file.
            if (!IsServerRuntime())
            {
                ResetLocalState();
                return;
            }

            if (!Ownership.MathOn)
                return;

            var time = TimeOfDay.Instance;
            if (time == null)
                return;

            int playerCount = GetCurrentTotalPlayers(start);
            _recordPlayersThisQuota = Mathf.Max(1, playerCount);
            _recordPlayersThisMoon = _recordPlayersThisQuota;
            _baseQuota = CalculateFirstQuotaPlayerScaledBase(_recordPlayersThisQuota);
            _hasBaseQuota = true;
            _pendingRolloverQuota = 0;

            ApplyQuotaToTime(time, _baseQuota);
            SaveAllQuotaState(time);

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Initialized quota overhaul base quota ${_baseQuota} for {_recordPlayersThisQuota} player(s) ({reason}).");
        }

        internal static void RecordCurrentPlayerCountForFirstQuota()
        {
            RecordCurrentPlayerCountForFirstQuota(GetCurrentTotalPlayers(StartOfRound.Instance), "current player count");
        }

        internal static int CalculateFirstQuotaTargetAfterPlayerCountChange(
            int currentProfitQuota,
            int previousBase,
            int newBase)
        {
            return QuotaMathOwnership.FirstQuotaTargetAfterPlayerCountChange(currentProfitQuota, previousBase, newBase);
        }

        internal static void RecordCurrentPlayerCountForFirstQuota(int playerCount, string reason)
        {
            if (!IsServerRuntime() || !Ownership.MathOn)
                return;

            var start = StartOfRound.Instance;
            var time = TimeOfDay.Instance;
            if (start == null || time == null || start.isChallengeFile || time.timesFulfilledQuota > 0)
                return;

            int totalPlayers = Mathf.Max(1, playerCount);
            if (totalPlayers <= _recordPlayersThisQuota && _hasBaseQuota)
                return;

            int previousBase = _hasBaseQuota
                ? _baseQuota
                : CalculateFirstQuotaPlayerScaledBase(Mathf.Max(1, _recordPlayersThisQuota));
            _recordPlayersThisQuota = totalPlayers;
            int newBase = CalculateFirstQuotaPlayerScaledBase(_recordPlayersThisQuota);
            _baseQuota = newBase;
            _hasBaseQuota = true;

            // Preserve contract cuts, penalties, hazard pay, and crew-loss adjustments already
            // applied to profitQuota during quota 1 by applying only the base scaling delta.
            int adjustedQuota = CalculateFirstQuotaTargetAfterPlayerCountChange(time.profitQuota, previousBase, newBase);
            ApplyQuotaToTime(time, adjustedQuota);
            SaveAllQuotaState(time);

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Updated first quota to ${time.profitQuota} (base ${_baseQuota}) for {_recordPlayersThisQuota} player(s) ({reason}).");
        }

        internal static void RecordCurrentPlayerCountForMoon()
        {
            RecordCurrentPlayerCountForMoon(GetCurrentTotalPlayers(StartOfRound.Instance));
        }

        internal static void RecordCurrentPlayerCountForMoon(int playerCount)
        {
            if (!IsServerRuntime() || !Ownership.MathOn)
                return;

            int totalPlayers = Mathf.Max(1, playerCount);
            if (totalPlayers <= _recordPlayersThisMoon)
                return;

            _recordPlayersThisMoon = totalPlayers;
            SaveInt(MoonPlayerCountKey, _recordPlayersThisMoon);
        }

        internal static void PrepareNextBaseQuotaAfterCompletion(TimeOfDay time)
        {
            // A client must never stage a rollover quota: the host stages it, rewrites the
            // wire value in SyncNewProfitQuotaClientRpc, and the client applies what arrives.
            // Gating here keeps _pendingRolloverQuota provably 0 on clients rather than
            // accidentally 0, so OverrideSyncedRolloverQuota can never fire client-side. It only
            // computes, because another mod's prefix can still skip the original after this one;
            // ApplyPreparedRolloverQuota commits.
            if (time == null || !IsServerRuntime() || !Ownership.MathOn)
            {
                _pendingRolloverQuota = 0;
                return;
            }

            _pendingRolloverQuota = NextBaseQuota(CurrentBaseQuota(time));
        }

        internal static void OverrideSyncedRolloverQuota(ref int newProfitQuota)
        {
            if (_pendingRolloverQuota <= 0 || !Ownership.MathOn)
                return;

            newProfitQuota = _pendingRolloverQuota;
        }

        internal static void ApplyPreparedRolloverQuota(TimeOfDay time, int timesFulfilledBefore)
        {
            int pending = _pendingRolloverQuota;
            _pendingRolloverQuota = 0;
            if (time == null || pending <= 0 || !IsServerRuntime() || !Ownership.MathOn)
                return;

            if (!QuotaRolloverCheck.QuotaAdvanced(timesFulfilledBefore, time.timesFulfilledQuota))
                return;

            _baseQuota = pending;
            _hasBaseQuota = true;
            _recordPlayersThisQuota = Mathf.Max(1, GetCurrentTotalPlayers(StartOfRound.Instance));
            _recordPlayersThisMoon = _recordPlayersThisQuota;
            ApplyQuotaToTime(time, pending);
            SaveAllQuotaState(time);
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Quota overhaul rolled base quota to ${pending}.");
        }

        // The caller gates on the round's ownership stamp.
        internal static float CalculateDeathPenaltyFraction(int playersDead, int bodiesInsured, int recordedPlayers)
        {
            if (ContractsBootstrap.QuotaDeathPenaltyEnabled != null && !ContractsBootstrap.QuotaDeathPenaltyEnabled.Value)
                return 0f;

            int dead = Mathf.Max(0, playersDead);
            if (dead <= 0)
                return 0f;

            int recovered = Mathf.Clamp(bodiesInsured, 0, dead);
            int playerCount = Mathf.Max(1, recordedPlayers);
            bool dynamicPenalty = ContractsBootstrap.QuotaDeathPenaltyDynamic == null || ContractsBootstrap.QuotaDeathPenaltyDynamic.Value;
            float cap = Mathf.Clamp01(ContractsBootstrap.QuotaDeathPenaltyDynamicCap?.Value ?? 0.5f);
            float recoveryBonus = Mathf.Clamp01(ContractsBootstrap.QuotaDeathPenaltyRecoveryBonus?.Value ?? 0.5f);
            float penaltyPerDead = dynamicPenalty
                ? cap / playerCount
                : Mathf.Clamp01(ContractsBootstrap.QuotaDeathPenaltyPercentPerPlayer?.Value ?? 0.12f);

            float penalty = penaltyPerDead * dead;
            penalty -= penaltyPerDead * recoveryBonus * recovered;
            float threshold = Mathf.Clamp01(ContractsBootstrap.QuotaDeathPenaltyThreshold?.Value ?? 0.25f);
            if (penalty < threshold)
                return 0f;

            return Mathf.Clamp01(penalty);
        }

        internal static float ApplyDeathPenaltyFractionModifier(float fraction)
        {
            System.Func<float, float> modifier = DeathPenaltyFractionModifier;
            if (modifier == null || fraction <= 0f)
                return fraction;

            try
            {
                // Reduce-only: a companion modifier can soften the crew-loss
                // penalty but never worsen it past the computed fraction.
                return Mathf.Clamp(modifier(fraction), 0f, fraction);
            }
            catch (Exception ex)
            {
                if (!_deathPenaltyModifierWarned)
                {
                    _deathPenaltyModifierWarned = true;
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts] DeathPenaltyFractionModifier threw; using unmodified fraction. {ex.Message}");
                }
                return fraction;
            }
        }

        // The caller gates on HazardPayRule.Pays.
        internal static bool TryGetHazardPayPercent(SelectableLevel level, out int percent, out string weatherName)
        {
            percent = 0;
            weatherName = string.Empty;
            if (level == null || level.currentWeather == LevelWeatherType.None)
                return false;

            return HazardPayRule.TryGetPercent(
                ContractsBootstrap.QuotaHazardPayPercentByWeather?.Value ?? DefaultHazardPayPercentByWeather,
                level.currentWeather.ToString(), out percent, out weatherName);
        }

        // The base quota the next rollover raises, read without writing: the settled base, else
        // the save's, else the current target (the value the first rollover of a save settles on).
        private static int CurrentBaseQuota(TimeOfDay time)
        {
            if (_hasBaseQuota)
                return _baseQuota;

            string saveName = GetSaveName();
            if (!string.IsNullOrWhiteSpace(saveName) && ES3.KeyExists(BaseQuotaKey, saveName))
                return Mathf.Max(1, ES3.Load(BaseQuotaKey, saveName, time.profitQuota));

            return Mathf.Max(1, time.profitQuota);
        }

        private static int NextBaseQuota(int baseQuota)
        {
            int percent = Mathf.Max(0, ContractsBootstrap.QuotaBaseIncreasePercent?.Value ?? 25);
            float multiplier = 1f + percent / 100f;
            return Mathf.Max(1, Mathf.CeilToInt(baseQuota * multiplier));
        }

        private static void LoadSavedState(TimeOfDay time)
        {
            // Clear any previous lobby/save's static state first so a fresh save never inherits
            // the old save's _baseQuota or record player counts when keys are absent.
            ResetLocalState();

            string saveName = GetSaveName();
            if (string.IsNullOrWhiteSpace(saveName))
                return;

            if (ES3.KeyExists(BaseQuotaKey, saveName))
            {
                _baseQuota = Mathf.Max(1, ES3.Load(BaseQuotaKey, saveName, time != null ? time.profitQuota : 200));
                _hasBaseQuota = true;
            }

            _recordPlayersThisQuota = Mathf.Max(
                0,
                ES3.Load(FirstQuotaPlayerCountKey, saveName, 0));
            _recordPlayersThisMoon = Mathf.Max(
                _recordPlayersThisQuota,
                ES3.Load(MoonPlayerCountKey, saveName, 0));
        }

        private static void ApplyQuotaToTime(TimeOfDay time, int quota)
        {
            // Backstop: every caller is already server-gated, so a client reaching here
            // would be a regression. Refuse rather than diverge.
            if (time == null || !IsServerRuntime())
                return;

            time.profitQuota = ClampQuotaTarget(quota, "quota overhaul rules");
            time.UpdateProfitQuotaCurrentTime();

            // Vanilla only ships the quota to the player who is joining
            // (OnPlayerConnectedClientRpc), so in-lobby clients would keep a stale first
            // quota when the host rescales it for a later join, and would never see a
            // post-wipe reset. Mirror every host-side rewrite instead.
            QuotaSyncNetwork.BroadcastQuotaValue(time.profitQuota, "quota overhaul rules");
        }

        private static void SaveAllQuotaState(TimeOfDay time)
        {
            SaveBaseQuota(_baseQuota);
            SaveInt(FirstQuotaPlayerCountKey, _recordPlayersThisQuota);
            SaveInt(MoonPlayerCountKey, _recordPlayersThisMoon);
            if (time != null)
                SaveInt("ProfitQuota", time.profitQuota);
        }

        private static void SaveBaseQuota(int quota)
        {
            SaveInt(BaseQuotaKey, quota);
        }

        private static void SaveInt(string key, int value)
        {
            // The single cheapest stop to all save pollution: on a client
            // GetSaveName() resolves to that player's own solo save slot, and the vanilla
            // "ProfitQuota" key written below is read straight back by StartOfRound when
            // they next load that solo game.
            if (!IsServerRuntime())
                return;

            string saveName = GetSaveName();
            if (string.IsNullOrWhiteSpace(saveName))
                return;

            ES3.Save(key, value, saveName);
        }

        private static string GetSaveName()
        {
            return GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.currentSaveFileName
                : string.Empty;
        }

        private static int GetCurrentTotalPlayers(StartOfRound start)
        {
            return start != null ? Mathf.Max(1, start.connectedPlayersAmount + 1) : 1;
        }
    }
}
