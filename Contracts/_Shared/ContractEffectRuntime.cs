using System;
using System.Collections.Generic;
using System.Globalization;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Interop;
using Y4NGZCore.Modules.Quota;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The host half of contract effects: <see cref="Host(bool)"/>, which picks the live
    /// <see cref="IContractEffectHost"/>, and the one <see cref="ContractEffectLedger"/> of owed
    /// effects with its ES3 key and retries.
    ///
    /// <para><b>Host only.</b> Effects, retries and loading need a listening server of a
    /// non-challenge save; the ES3 key is written only with vanilla's own host save; a client's <c>currentSaveFileName</c> is its own solo slot.
    /// Clients see the results through vanilla's own sync: credits through
    /// <c>Terminal.SyncGroupCreditsClientRpc</c>, items through the dropship's spawned objects,
    /// upgrades through Ship Systems.</para>
    ///
    /// <para><b>Store.</b> <see cref="LedgerSaveKey"/> in the host's save, cached per save name,
    /// reloaded on every new session (<c>StartOfRound.Start</c>) and dropped on disconnect. Changes
    /// stay in memory and reach the save only with vanilla's own save of the game values
    /// (<c>GameNetworkManager.SaveGameValues</c> in orbit), the same write that stores the group
    /// credits these effects pay into: a reload never pairs a paid-off ledger with the balance
    /// from before the payment. A fired run clears it when vanilla resets the save
    /// (<c>GameNetworkManager.ResetSavedGameValues</c>) and again on <c>StartOfRound.ResetShip</c>,
    /// whether or not Quota is enabled.</para>
    ///
    /// <para><b>Retries.</b> Credits, upgrades and credit penalties when the ship is made ready to
    /// land, when a reward provider registers while in orbit, and every
    /// <see cref="OrbitRetryIntervalSeconds"/> in orbit while any is owed. Items once the ship has
    /// landed on a moon with a dropship, every <see cref="LandedRetryIntervalSeconds"/> until the
    /// dropship takes them.</para>
    /// </summary>
    internal static class ContractEffectRuntime
    {
        internal const string LedgerSaveKey = "Y4NGZ_ContractEffectLedger.v1";

        private const string LogPrefix = "[MoonContracts.Effects]";
        private const float OrbitRetryIntervalSeconds = 10f;
        private const float LandedRetryIntervalSeconds = 2f;
        private const float SessionSettleSeconds = 5f;

        /// <summary>Vanilla's own dropship limit: <c>Terminal</c> refuses an order past 12 items.</summary>
        private const int MaxDropshipItems = 12;

        private static readonly RuntimeHost HostInstance = new RuntimeHost(paysRewardXp: true);
        private static readonly RuntimeHost HostRefusingRewardXp = new RuntimeHost(paysRewardXp: false);
        private static readonly ContractEffectLedger Ledger = new ContractEffectLedger();
        private static readonly SaveFileLedgerStore Store = new SaveFileLedgerStore();
        private static readonly HashSet<string> LoggedOwed = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Warned = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Action<ContractEffectLedgerEntry, ContractEffectReceipt> RetryObserver = LogRetryOutcome;
        private static readonly Action<string> ProviderAvailableHandler = OnRewardProviderAvailable;

        private static string _loadedSave;
        private static bool _persistBlocked;
        private static float _nextRetryAt;
        private static bool _dropshipMissingThisLanding;
        private static Terminal _terminal;
        private static ItemDropship _dropship;

        // Not readonly: a native check swaps in a bridge over a stand-in type and puts this one back.
        private static ContractRewardXpBridge _rewardXp = new ContractRewardXpBridge(
            () => PluginPresence.IsLoaded(Y4NGZUpgradesCompat.PLUGIN_GUID, ContractsBootstrap.Log)
                ? TypeLookup.Find(ContractRewardXpBridge.ApiTypeName)
                : null,
            member => PluginPresence.WarnShapeChanged(ContractsBootstrap.Log, "MoonContracts.Effects", "Contract reward XP",
                Y4NGZUpgradesCompat.PLUGIN_GUID, member, "packages holding xp are not rolled", Plugin.Name, Plugin.Version),
            ex =>
            {
                if (LogGate.Once("Contracted.Effects.rewardXpCheckFailed"))
                    ContractsBootstrap.Log?.LogWarning(
                        $"{LogPrefix} Asking Y4NGZUpgrades whether it can pay contract reward XP failed ({ex.GetType().Name}: " +
                        $"{ex.Message}); packages holding xp are not rolled and xp rewards are refused while it fails.");
            });

        /// <summary>
        /// The live host a contract's effects are applied through. Only <paramref name="paysRewardXp"/> pays reward XP:
        /// the round-end settle of the <c>EndOfGameClientRpc</c> pass, which publishes before that RPC is queued to any
        /// client and before any peer's Y4NGZUpgrades closes its round. The other host refuses xp.
        /// </summary>
        internal static IContractEffectHost Host(bool paysRewardXp) => paysRewardXp ? HostInstance : HostRefusingRewardXp;

        /// <summary>Whether Y4NGZUpgrades can pay contract reward XP now; asked on the host only.</summary>
        internal static ContractRewardXpBridge RewardXp => _rewardXp;

        /// <summary>
        /// Keeps what <paramref name="application"/> still owes in the host ledger, once, at
        /// settlement. An entry the ledger refuses (full, or not owable), or every entry when this
        /// machine holds no host save to keep it in, turns its receipt Rejected in
        /// <paramref name="application"/> with one warning each. Everything else is reported Owed,
        /// including a ship upgrade the ship already owns: Ship Systems checks the phase before
        /// ownership, so it answers Deferred at round end and the first orbit retry drops it.
        /// Nothing is written to the save here (<see cref="OnGameValuesSaved"/>).
        /// </summary>
        internal static void KeepOwed(ContractEffectApplication application)
        {
            if (application == null || application.Owed.Length == 0)
                return;

            try
            {
                ContractEffectLedgerEntry[] owed = application.Owed;
                if (!IsLedgerHost() || !EnsureLoaded())
                {
                    for (int i = 0; i < owed.Length; i++)
                    {
                        application.RejectOwed(owed[i].ActionId);
                        ContractsBootstrap.Log?.LogWarning(
                            $"{LogPrefix} {Describe(owed[i])} (action {owed[i].ActionId}) cannot be owed without a host save; it is refused.");
                    }

                    return;
                }

                ContractEffectLedgerAdd[] results = Ledger.Keep(application);
                for (int i = 0; i < owed.Length; i++)
                    LogKept(owed[i], results[i]);
            }
            catch (Exception ex)
            {
                MoonContractCatchReporter.Report("ContractEffectRuntime.KeepOwed", $"{LogPrefix} Keeping owed effects failed", ex);
            }
        }

        private static void LogKept(ContractEffectLedgerEntry entry, ContractEffectLedgerAdd result)
        {
            switch (result)
            {
                case ContractEffectLedgerAdd.Added:
                    LoggedOwed.Add(entry.ActionId);
                    ContractsBootstrap.Log?.LogInfo(
                        $"{LogPrefix} Owed {Describe(entry)} (action {entry.ActionId}); " +
                        (entry.Effect.Kind == ContractEffectKind.NextLandingItem
                            ? "it rides the dropship after the next landing."
                            : "it is retried in orbit."));
                    break;
                case ContractEffectLedgerAdd.AlreadyOwed:
                    ContractsBootstrap.Log?.LogInfo(
                        $"{LogPrefix} {Describe(entry)} (action {entry.ActionId}) is already owed; it is not kept twice.");
                    break;
                case ContractEffectLedgerAdd.Full:
                    ContractsBootstrap.Log?.LogWarning(
                        $"{LogPrefix} The owed-effect ledger is full ({ContractEffectLedger.MaxEntries} entries); " +
                        $"{Describe(entry)} (action {entry.ActionId}) is refused.");
                    break;
                default:
                    ContractsBootstrap.Log?.LogWarning(
                        $"{LogPrefix} {Describe(entry)} (action {entry.ActionId}) cannot be owed; it is refused.");
                    break;
            }
        }

        /// <summary>
        /// A fresh action prefix for one round's plan: <c>ce:{daysSpent}:{r|p}:{8 hex}</c>. The
        /// nonce keeps two applications on the same day (a replayed day after a reload) apart.
        /// </summary>
        internal static string NewActionPrefix(ContractEffectDirection direction)
        {
            StartOfRound start = StartOfRound.Instance;
            int day = start != null && start.gameStats != null ? start.gameStats.daysSpent : 0;
            string nonce = Guid.NewGuid().ToString("N").Substring(0, 8);
            return "ce:" + day.ToString(CultureInfo.InvariantCulture)
                + (direction == ContractEffectDirection.Penalty ? ":p:" : ":r:")
                + nonce;
        }

        /// <summary>
        /// Per-frame tick from <c>MoonContractState.UpdateActiveContractMechanics</c>. Free unless
        /// this host holds owed effects and a retry is due.
        /// </summary>
        internal static void Tick()
        {
            if (_loadedSave == null || Ledger.Count == 0)
                return;

            float now = Time.realtimeSinceStartup;
            if (now < _nextRetryAt)
                return;

            StartOfRound start = StartOfRound.Instance;
            if (start == null)
                return;

            if (start.inShipPhase)
            {
                _nextRetryAt = now + OrbitRetryIntervalSeconds;
                _dropshipMissingThisLanding = false;
                if (HasOwed(items: false))
                    RetryOwed("orbit retry", shipLanded: false);
                return;
            }

            _nextRetryAt = now + LandedRetryIntervalSeconds;
            if (!start.shipHasLanded || start.shipIsLeaving || _dropshipMissingThisLanding || !HasOwed(items: true))
                return;

            if (FindDropship() == null)
            {
                _dropshipMissingThisLanding = true;
                ContractsBootstrap.Log?.LogInfo($"{LogPrefix} This moon has no item dropship; owed items wait for the next landing.");
                return;
            }

            RetryOwed("landing delivery", shipLanded: true);
        }

        /// <summary>Core <c>RoundEvent.SessionStarted</c> subscriber, raised from Core's <c>StartOfRound.Start</c> postfix, every peer: a new session reloads the ledger.</summary>
        internal static void OnSessionStart()
        {
            try
            {
                QuotaRewardBroker.RewardProviderAvailable -= ProviderAvailableHandler;
                QuotaRewardBroker.RewardProviderAvailable += ProviderAvailableHandler;
                DropSessionState();
                if (!IsLedgerHost())
                    return;

                EnsureLoaded();
                _nextRetryAt = Time.realtimeSinceStartup + SessionSettleSeconds;
            }
            catch (Exception ex)
            {
                MoonContractCatchReporter.Report("ContractEffectRuntime.OnSessionStart", $"{LogPrefix} Loading owed effects failed", ex);
            }
        }

        /// <summary>
        /// <c>StartOfRound.SetShipReadyToLand</c> postfix, every peer: back in orbit, where Ship
        /// Systems' grant gate (<c>inShipPhase</c>) can pass, so the host pays what it can.
        /// </summary>
        internal static void OnShipReadyToLand()
        {
            try
            {
                if (!IsLedgerHost())
                    return;

                _dropshipMissingThisLanding = false;
                _nextRetryAt = Time.realtimeSinceStartup + OrbitRetryIntervalSeconds;
                RetryOwed("back in orbit", shipLanded: false);
            }
            catch (Exception ex)
            {
                MoonContractCatchReporter.Report("ContractEffectRuntime.OnShipReadyToLand", $"{LogPrefix} Orbit retry failed", ex);
            }
        }

        /// <summary>
        /// Core <c>RoundEvent.RunReset</c> subscriber, raised from Core's <c>StartOfRound.ResetShip</c>
        /// postfix, every peer: the fired reset forgets every owed
        /// effect in memory (host), whether or not Quota is enabled. The fired run's save was
        /// already cleared in <see cref="OnSavedGameValuesReset"/>; any other reset reaches the
        /// save with vanilla's next save of the game values.
        /// </summary>
        internal static void OnRunReset()
        {
            try
            {
                LoggedOwed.Clear();
                if (!IsLedgerHost())
                    return;

                int dropped = ForgetRun();
                if (dropped > 0)
                    ContractsBootstrap.Log?.LogInfo($"{LogPrefix} Run reset cleared {dropped} owed contract effect(s).");
            }
            catch (Exception ex)
            {
                MoonContractCatchReporter.Report("ContractEffectRuntime.OnRunReset", $"{LogPrefix} Clearing owed effects failed", ex);
            }
        }

        /// <summary>
        /// Core <c>RoundEvent.SavedValuesReset</c> subscriber, raised from Core's
        /// <c>GameNetworkManager.ResetSavedGameValues</c> postfix on the hosting peer only. Vanilla calls it only from
        /// <c>StartOfRound.playersFiredGameOver</c>, on the server, right before
        /// <c>ResetShip</c>, and it writes the fired run's starting credits and quota into the host
        /// save at once; the cleared ledger goes into the same save at the same moment. Host-ness
        /// is vanilla's (<c>isHostingGame</c>) on a non-challenge file, not whether the network is
        /// still listening.
        /// </summary>
        internal static void OnSavedGameValuesReset(GameNetworkManager manager)
        {
            try
            {
                if (!IsVanillaSaveHost(manager))
                    return;

                int dropped = ForgetRun();
                Persist();
                ContractsBootstrap.Log?.LogInfo($"{LogPrefix} The crew was fired: cleared {dropped} owed contract effect(s).");
            }
            catch (Exception ex)
            {
                MoonContractCatchReporter.Report("ContractEffectRuntime.OnSavedGameValuesReset", $"{LogPrefix} Clearing saved owed effects failed", ex);
            }
        }

        /// <summary>
        /// <c>GameNetworkManager.SaveGameValues</c> postfix, every vanilla save (the autosave when
        /// the ship is back in orbit, the save on disconnect and quit): the only place the
        /// ledger's changes reach the save, and only when that call wrote the group credits. It
        /// never asks the network: on quit vanilla saves after the network may be gone, and the
        /// ledger has to land in the same save as the credits it paid.
        /// </summary>
        internal static void OnGameValuesSaved(GameNetworkManager manager)
        {
            try
            {
                if (_loadedSave == null || !Ledger.HasUnsavedChanges || !VanillaSavedGameValues(manager))
                    return;

                Persist();
            }
            catch (Exception ex)
            {
                MoonContractCatchReporter.Report("ContractEffectRuntime.OnGameValuesSaved", $"{LogPrefix} Saving owed effects failed", ex);
            }
        }

        /// <summary><c>GameNetworkManager.Disconnect</c> postfix, every peer: nothing survives into the next lobby.</summary>
        internal static void OnDisconnect()
        {
            DropSessionState();
        }

        private static void DropSessionState()
        {
            Ledger.Clear();
            LoggedOwed.Clear();
            _loadedSave = null;
            _persistBlocked = false;
            _dropshipMissingThisLanding = false;
            _terminal = null;
            _dropship = null;
        }

        /// <summary>
        /// Forgets the run's owed effects for the current save, readable or not, and returns how
        /// many were held. The next <see cref="Persist"/> removes the stored ledger.
        /// </summary>
        private static int ForgetRun()
        {
            LoggedOwed.Clear();
            int dropped = Ledger.Count;
            Ledger.Clear();
            _persistBlocked = false;
            string saveName = CurrentSaveName();
            _loadedSave = string.IsNullOrWhiteSpace(saveName) ? null : saveName;
            return dropped;
        }

        /// <summary>
        /// Whether this machine is the host vanilla saves game values for: <c>isHostingGame</c> on
        /// a non-challenge file. Reads only the manager and <c>StartOfRound</c> (which vanilla
        /// itself dereferences in <c>SaveGameValues</c> and <c>Disconnect</c>), never the network.
        /// </summary>
        private static bool IsVanillaSaveHost(GameNetworkManager manager)
        {
            if (manager == null || !manager.isHostingGame)
                return false;

            StartOfRound start = StartOfRound.Instance;
            return start != null && !start.isChallengeFile;
        }

        /// <summary>
        /// Whether a <c>SaveGameValues</c> call wrote the game values. Vanilla writes the group
        /// credits, quota and ship only for the host of a non-challenge file, in orbit, with no
        /// level loading and no dungeon generating; on a moon it writes none of them.
        /// </summary>
        private static bool VanillaSavedGameValues(GameNetworkManager manager)
        {
            if (!IsVanillaSaveHost(manager))
                return false;

            StartOfRound start = StartOfRound.Instance;
            RoundManager round = RoundManager.Instance;
            return start.inShipPhase && !start.beganLoadingNewLevel
                && round != null && !round.dungeonIsGenerating;
        }

        private static void OnRewardProviderAvailable(string rewardKind)
        {
            try
            {
                if (_loadedSave == null || Ledger.Count == 0 || !IsLedgerHost())
                    return;

                StartOfRound start = StartOfRound.Instance;
                if (start == null || !start.inShipPhase || !HasOwedRewardKind(rewardKind))
                    return;

                RetryOwed(rewardKind + " provider available", shipLanded: false);
            }
            catch (Exception ex)
            {
                MoonContractCatchReporter.Report("ContractEffectRuntime.OnRewardProviderAvailable", $"{LogPrefix} Provider retry failed", ex);
            }
        }

        private static void RetryOwed(string reason, bool shipLanded)
        {
            if (!IsLedgerHost() || !EnsureLoaded() || Ledger.Count == 0)
                return;

            // What a retry pays or refuses stays in memory until vanilla saves the credits it paid
            // into (OnGameValuesSaved).
            try
            {
                Ledger.Retry(HostInstance, shipLanded, RetryObserver);
            }
            catch (Exception ex)
            {
                MoonContractCatchReporter.Report("ContractEffectRuntime.Retry", $"{LogPrefix} Retry ({reason}) failed", ex);
            }
        }

        private static void LogRetryOutcome(ContractEffectLedgerEntry entry, ContractEffectReceipt receipt)
        {
            switch (receipt.Status)
            {
                case ContractEffectStatus.Applied:
                    LoggedOwed.Remove(entry.ActionId);
                    ContractsBootstrap.Log?.LogInfo(
                        $"{LogPrefix} Paid owed {ContractEffectText.Format(receipt)} (action {entry.ActionId}).");
                    break;
                case ContractEffectStatus.Owed:
                    if (LoggedOwed.Add(entry.ActionId))
                    {
                        ContractsBootstrap.Log?.LogInfo(
                            $"{LogPrefix} Still owed {Describe(entry)} (action {entry.ActionId}).");
                    }
                    break;
                default:
                    LoggedOwed.Remove(entry.ActionId);
                    ContractsBootstrap.Log?.LogInfo(entry.Effect.Kind == ContractEffectKind.ShipUpgrade
                        ? $"{LogPrefix} Dropped owed {Describe(entry)} (action {entry.ActionId}): the ship already has it."
                        : $"{LogPrefix} Refused owed {Describe(entry)} (action {entry.ActionId}): it can never be paid, so it is no longer owed.");
                    break;
            }
        }

        private static bool EnsureLoaded()
        {
            string saveName = CurrentSaveName();
            if (string.IsNullOrWhiteSpace(saveName))
                return false;
            if (_loadedSave != null && string.Equals(_loadedSave, saveName, StringComparison.Ordinal))
                return true;

            Ledger.Clear();
            LoggedOwed.Clear();
            _persistBlocked = false;
            _loadedSave = saveName;

            string raw;
            try
            {
                raw = ES3.Load<string>(LedgerSaveKey, saveName, string.Empty);
            }
            catch (Exception ex)
            {
                // Never write over a ledger that could not be read: the empty set is a read
                // failure, not a history.
                _persistBlocked = true;
                WarnOnce("load:" + saveName,
                    $"{LogPrefix} Owed contract effects could not be read from {saveName} ({ex.GetType().Name}: {ex.Message}); " +
                    "this session keeps new ones in memory only.");
                return true;
            }

            if (!Ledger.TryDecode(raw))
            {
                _persistBlocked = true;
                WarnOnce("format:" + saveName,
                    $"{LogPrefix} Owed contract effects in {saveName} are in an unknown format; they are left untouched " +
                    "and this session keeps new ones in memory only.");
                return true;
            }

            if (Ledger.DroppedOnDecode > 0)
            {
                WarnOnce("dropped:" + saveName,
                    $"{LogPrefix} Dropped {Ledger.DroppedOnDecode} unreadable owed contract effect(s) from {saveName}.");
            }

            IReadOnlyList<ContractEffectLedgerEntry> entries = Ledger.Entries;
            for (int i = 0; i < entries.Count; i++)
                LoggedOwed.Add(entries[i].ActionId);
            if (entries.Count > 0)
                ContractsBootstrap.Log?.LogInfo($"{LogPrefix} Loaded {entries.Count} owed contract effect(s) from {saveName}.");
            return true;
        }

        /// <summary>
        /// Writes the ledger's unsaved changes into the save it was loaded from (never over a
        /// ledger that could not be read). Called only from the two vanilla-save postfixes, which
        /// have already decided this machine is the saving host.
        /// </summary>
        private static void Persist()
        {
            if (_persistBlocked || _loadedSave == null)
                return;

            // Never write one save's ledger into another.
            string saveName = CurrentSaveName();
            if (!string.Equals(saveName, _loadedSave, StringComparison.Ordinal))
                return;

            try
            {
                Ledger.Flush(Store);
            }
            catch (Exception ex)
            {
                WarnOnce("save:" + saveName,
                    $"{LogPrefix} Saving owed contract effects to {saveName} failed ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private static bool HasOwed(bool items)
        {
            IReadOnlyList<ContractEffectLedgerEntry> entries = Ledger.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if ((entries[i].Effect.Kind == ContractEffectKind.NextLandingItem) == items)
                    return true;
            }

            return false;
        }

        private static bool HasOwedRewardKind(string rewardKind)
        {
            IReadOnlyList<ContractEffectLedgerEntry> entries = Ledger.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (ContractEffectKinds.TryGetRewardKind(entries[i].Effect.Kind, out string kind)
                    && string.Equals(kind, rewardKind, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static string Describe(ContractEffectLedgerEntry entry) =>
            ContractEffectText.Format(entry.Effect, entry.Direction);

        private static void WarnOnce(string key, string message)
        {
            if (Warned.Add(key))
                ContractsBootstrap.Log?.LogWarning(message);
        }

        /// <summary>The listening server of a non-challenge save; the only peer that owns the ledger.</summary>
        private static bool IsLedgerHost()
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening || !network.IsServer)
                return false;

            StartOfRound start = StartOfRound.Instance;
            return start != null && !start.isChallengeFile;
        }

        private static bool IsServerListening()
        {
            NetworkManager network = NetworkManager.Singleton;
            return network != null && network.IsListening && network.IsServer;
        }

        private static string CurrentSaveName() =>
            GameNetworkManager.Instance != null ? GameNetworkManager.Instance.currentSaveFileName : string.Empty;

        /// <summary>The ship terminal, cached; also read by the Survey beacon delivery.</summary>
        internal static Terminal FindTerminal()
        {
            // Unity's == turns a destroyed terminal back into null, so a stale cache rescans once.
            if (_terminal == null)
                _terminal = UnityEngine.Object.FindObjectOfType<Terminal>();
            return _terminal;
        }

        /// <summary>The moon's item drop ship, cached; also read by the Survey beacon delivery.</summary>
        internal static ItemDropship FindDropship()
        {
            if (_dropship == null)
                _dropship = UnityEngine.Object.FindObjectOfType<ItemDropship>();
            return _dropship;
        }

        /// <summary>The ledger's ES3 key in the save it was loaded from (<see cref="Persist"/> checks the name).</summary>
        private sealed class SaveFileLedgerStore : IContractEffectLedgerStore
        {
            public void Save(string encoded) => ES3.Save<string>(LedgerSaveKey, encoded, _loadedSave);

            public void Delete()
            {
                if (ES3.KeyExists(LedgerSaveKey, _loadedSave))
                    ES3.DeleteKey(LedgerSaveKey, _loadedSave);
            }
        }

        private sealed class RuntimeHost : IContractEffectHost
        {
            private readonly bool _paysRewardXp;

            internal RuntimeHost(bool paysRewardXp)
            {
                _paysRewardXp = paysRewardXp;
            }

            public int QuotaTarget
            {
                get
                {
                    TimeOfDay time = TimeOfDay.Instance;
                    return time != null ? time.profitQuota : 0;
                }
            }

            public int QuotasFulfilled
            {
                get
                {
                    TimeOfDay time = TimeOfDay.Instance;
                    return time != null ? time.timesFulfilledQuota : 0;
                }
            }

            public int ClampQuotaTarget(int value, string reason) => QuotaOverhaulRules.ClampQuotaTarget(value, reason);

            public void SetQuotaTarget(int value)
            {
                TimeOfDay time = TimeOfDay.Instance;
                if (time == null || !QuotaOverhaulRules.IsServerRuntime())
                    return;

                time.profitQuota = value;
                time.UpdateProfitQuotaCurrentTime();
            }

            public bool TryDebitCredits(int amount, out int taken)
            {
                taken = 0;
                if (!IsServerListening())
                    return false;

                Terminal terminal = FindTerminal();
                if (terminal == null || !terminal.IsSpawned)
                    return false;
                if (amount <= 0)
                    return true;

                int before = terminal.groupCredits;
                int take = Math.Min(amount, Math.Max(0, before));
                if (take <= 0)
                {
                    ContractsBootstrap.Log?.LogInfo($"{LogPrefix} Contract penalty of ${amount} took nothing: the crew has no credits.");
                    return true;
                }

                terminal.groupCredits = before - take;
                try
                {
                    // Vanilla's host-to-clients credit sync, the same call Core's credit purse uses.
                    terminal.SyncGroupCreditsClientRpc(terminal.groupCredits, terminal.numberOfItemsInDropship);
                }
                catch (Exception ex)
                {
                    // Not taken means not taken: restore, so the debit stays owed and runs once.
                    terminal.groupCredits = before;
                    WarnOnce("debit-sync",
                        $"{LogPrefix} Credit penalty sync failed ({ex.GetType().Name}: {ex.Message}); the penalty stays owed.");
                    return false;
                }

                taken = take;
                ContractsBootstrap.Log?.LogInfo(
                    $"{LogPrefix} Contract penalty took ${take} of ${amount} credits (${before} -> ${terminal.groupCredits}).");
                return true;
            }

            public bool IsRewardProviderAvailable(string rewardKind) => QuotaRewardBroker.IsProviderAvailable(rewardKind);

            public QuotaRewardResult OfferReward(QuotaRewardGrant grant)
            {
                // Ship Systems grants only in the ship phase (RefitPurchaseRules.EvaluateGrant answers
                // WrongPhase, i.e. Deferred, anywhere else) and logs every refusal, so outside orbit the
                // answer is given here: the same owed outcome, without a refusal line per retry.
                if (string.Equals(grant.RewardKind, QuotaRewardKinds.ShipUpgrade, StringComparison.Ordinal))
                {
                    StartOfRound start = StartOfRound.Instance;
                    if (start == null || !start.inShipPhase)
                        return QuotaRewardResult.Deferred;
                }

                QuotaRewardResult result = QuotaRewardBroker.Offer(grant);
                if (QuotaRewardOutcome.Consumes(result))
                {
                    string target = grant.TargetId.Length > 0 ? " " + grant.TargetId : string.Empty;
                    ContractsBootstrap.Log?.LogInfo(
                        $"{LogPrefix} Granted {grant.RewardKind}{target} x{grant.Amount.ToString(CultureInfo.InvariantCulture)} " +
                        $"(action {grant.ActionId}{(grant.IsReplay ? ", owed" : string.Empty)}).");
                }

                return result;
            }

            public ContractItemLookup LookupItem(string targetId, out int itemIndex, out string label)
            {
                itemIndex = -1;
                label = string.Empty;
                Terminal terminal = FindTerminal();
                Item[] items = terminal != null ? terminal.buyableItemsList : null;
                if (items == null || items.Length == 0)
                    return ContractItemLookup.NotReady;

                string wanted = (targetId ?? string.Empty).Trim();
                for (int i = 0; wanted.Length > 0 && i < items.Length; i++)
                {
                    Item item = items[i];
                    if (item == null || item.itemName == null
                        || !string.Equals(item.itemName.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (item.spawnPrefab == null)
                    {
                        // The dropship instantiates spawnPrefab; a null one would break the whole delivery.
                        WarnOnce("item-prefab:" + wanted.ToLowerInvariant(),
                            $"{LogPrefix} Store item '{item.itemName}' has no prefab; next_landing_item '{wanted}' is refused.");
                        return ContractItemLookup.Unknown;
                    }

                    itemIndex = i;
                    label = item.itemName.Trim();
                    return ContractItemLookup.Known;
                }

                WarnOnce("item-unknown:" + wanted.ToLowerInvariant(),
                    $"{LogPrefix} next_landing_item '{wanted}' names no store item; it is refused.");
                return ContractItemLookup.Unknown;
            }

            public bool TryQueueDropshipItem(int itemIndex, int quantity)
            {
                if (quantity < 1 || !IsServerListening())
                    return false;

                StartOfRound start = StartOfRound.Instance;
                if (start == null || !start.shipHasLanded || FindDropship() == null)
                    return false;

                Terminal terminal = FindTerminal();
                Item[] items = terminal != null ? terminal.buyableItemsList : null;
                if (items == null || itemIndex < 0 || itemIndex >= items.Length
                    || items[itemIndex] == null || items[itemIndex].spawnPrefab == null)
                    return false;

                // Vanilla's purchase rule, minus the charge: one list entry per unit, counted in
                // numberOfItemsInDropship, never past the 12-item limit while other items are on route.
                int onRoute = Math.Max(0, terminal.numberOfItemsInDropship);
                if (onRoute > 0 && onRoute + quantity > MaxDropshipItems)
                    return false;

                if (terminal.orderedItemsFromTerminal == null)
                    terminal.orderedItemsFromTerminal = new List<int>();
                for (int i = 0; i < quantity; i++)
                    terminal.orderedItemsFromTerminal.Add(itemIndex);
                terminal.numberOfItemsInDropship = onRoute + quantity;

                try
                {
                    // Vanilla's host purchase path ends the same way (Terminal: SyncGroupCreditsClientRpc
                    // with the new dropship count); the credits are unchanged.
                    terminal.SyncGroupCreditsClientRpc(terminal.groupCredits, terminal.numberOfItemsInDropship);
                }
                catch (Exception ex)
                {
                    // The host's order list is what the dropship delivers, so the items are on their
                    // way; only the clients' "items on route" count missed this update.
                    WarnOnce("queue-sync",
                        $"{LogPrefix} Dropship count sync failed ({ex.GetType().Name}: {ex.Message}); the items are still queued.");
                }

                ContractsBootstrap.Log?.LogInfo(
                    $"{LogPrefix} Queued {quantity}x {items[itemIndex].itemName} on the dropship ({terminal.numberOfItemsInDropship} on route).");
                return true;
            }

            public bool AwardRewardXp(string actionId, int amount) =>
                RewardXp.Pay(_paysRewardXp, actionId, amount, ContractProgressionEvents.PublishRewardXp);
        }
    }
}
