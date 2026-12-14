using System;

using Unity.Collections;
using Unity.Netcode;

using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Modules.Net;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Host-authoritative quota replication. The end-of-round quota depends on inputs that are
    /// not the same on every machine (per-machine config, local objective completion, local
    /// livingPlayers, per-machine recorded player counts, companion-mod penalty modifiers), so
    /// the host decides once and mirrors the decision here; clients only render and apply what
    /// they receive.
    ///
    /// Two messages ride this channel:
    /// <list type="bullet">
    /// <item><description><c>QuotaRoundEnd.v1</c> - the full round-end report (quota plus every
    /// presentational field the performance report consumes).</description></item>
    /// <item><description><c>QuotaValue.v1</c> - a bare authoritative quota, sent whenever the
    /// host's overhaul rules rewrite the quota outside the round-end path (new run, first-quota
    /// player rescaling on join/disconnect, rollover). Vanilla only replicates the quota to the
    /// player who is joining, so in-lobby clients would otherwise keep a stale first quota.</description></item>
    /// </list>
    /// Registration and validation mirror <see cref="ContractProgressionNetwork"/>.
    /// </summary>
    internal static class QuotaSyncNetwork
    {
        private const string RoundEndMessage = "Y4NGZCompany.QuotaRoundEnd.v1";
        private const string QuotaValueMessage = "Y4NGZCompany.QuotaValue.v1";
        private const int WriterCapacity = 512;

        private static readonly NamedMessageRegistration Messages = BuildMessages();

        private static NamedMessageRegistration BuildMessages()
        {
            var registration = new NamedMessageRegistration(
                "quota sync",
                new NamedMessageHandler(RoundEndMessage, OnRoundEndMessage),
                new NamedMessageHandler(QuotaValueMessage, OnQuotaValueMessage));
            registration.Registered += _ =>
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.Quota] Quota sync message handlers registered.");
            return registration;
        }

        /// <summary>Called every tick, right after the contract assignment handlers.</summary>
        internal static void EnsureNetworkHandlers()
        {
            Messages.EnsureRegistered();
        }

        /// <summary>
        /// Mirrors the host's round-end report to every client. Does nothing without a live
        /// session (offline harness/solo: the host already holds the only copy) and nothing
        /// at all on a client.
        ///
        /// Returns true when the report reached the wire, or when there was nobody to mirror it
        /// to. Returns false only when a real audience existed and the send did not happen, so
        /// the caller knows to keep its "broadcast" latch open and retry.
        /// </summary>
        internal static bool BroadcastRoundEndReport(QuotaRoundEndReport report)
        {
            if (!TryGetSendManager(out CustomMessagingManager manager, out bool noAudience))
                return noAudience;

            var writer = new FastBufferWriter(WriterCapacity, Allocator.Temp);
            try
            {
                QuotaRoundEndReportCodec.Write(ref writer, report);
                manager.SendNamedMessageToAll(RoundEndMessage, writer);
                ContractsBootstrap.Log?.LogInfo(
                    "[MoonContracts.Quota] Broadcast host round-end quota report: " +
                    $"revisedQuota={report.RevisedQuota}, before={report.QuotaBeforeModifiers}, " +
                    $"completed={report.Completed}, reward={report.RewardAmount}, penalty={report.PenaltyAmount}, " +
                    $"hazard={report.HazardPayAmount}, crew={report.CrewLossPenaltyAmount}, " +
                    $"grade={report.Grade ?? "<none>"}, sideObjectives={report.SideObjectivesCompleted}/{report.SideObjectivesAvailable}, " +
                    $"receipts={ContractEffectDisplay.Describe(report.Receipts)}.");
                return true;
            }
            catch (Exception ex)
            {
                if (LogGate.Once("Contracted.Quota.roundEndMirrorFailed"))
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Quota] Failed to mirror round-end quota report: {ex.GetType().Name}: {ex.Message}; "
                        + "the host retries; if no retry lands, clients keep their last synced quota.");
                }
                return false;
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>Mirrors an authoritative quota value the host just applied outside the round-end path.</summary>
        internal static void BroadcastQuotaValue(int quota, string reason)
        {
            if (!TryGetSendManager(out CustomMessagingManager manager))
                return;

            var writer = new FastBufferWriter(WriterCapacity, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(quota);
                QuotaRoundEndReportCodec.WriteText(ref writer, reason);
                manager.SendNamedMessageToAll(QuotaValueMessage, writer);
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Quota] Broadcast host quota ${quota} ({reason}).");
            }
            catch (Exception ex)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Quota] Failed to mirror quota value: {ex.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static bool TryGetSendManager(out CustomMessagingManager manager)
        {
            return TryGetSendManager(out manager, out _);
        }

        /// <summary>
        /// <paramref name="noAudience"/> distinguishes the two reasons a send is skipped: there
        /// is genuinely nobody to mirror to (offline harness, solo, or this machine is not the
        /// host - retrying would never help), versus a live multi-client session whose messaging
        /// manager is momentarily missing, which is worth retrying.
        /// </summary>
        private static bool TryGetSendManager(out CustomMessagingManager manager, out bool noAudience)
        {
            manager = null;
            noAudience = true;
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening || !network.IsServer)
                return false;

            if (network.ConnectedClientsIds == null || network.ConnectedClientsIds.Count <= 1)
                return false;

            noAudience = false;
            manager = network.CustomMessagingManager;
            return manager != null;
        }

        private static void OnRoundEndMessage(ulong senderClientId, FastBufferReader reader)
        {
            if (senderClientId != NetworkManager.ServerClientId)
                return;
            // The host authored this report locally before sending it.
            if (NetworkManager.Singleton?.IsServer == true)
                return;

            try
            {
                QuotaRoundEndReport report = QuotaRoundEndReportCodec.Read(ref reader);
                MoonContractRoundEndState.ApplyServerRoundEndReport(report);
            }
            catch (Exception ex)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Quota] Malformed round-end quota report: {ex.Message}");
            }
        }

        private static void OnQuotaValueMessage(ulong senderClientId, FastBufferReader reader)
        {
            if (senderClientId != NetworkManager.ServerClientId)
                return;
            if (NetworkManager.Singleton?.IsServer == true)
                return;

            try
            {
                reader.ReadValueSafe(out int quota);
                QuotaRoundEndReportCodec.ReadText(ref reader, out string reason);
                QuotaOverhaulRules.ApplyReplicatedQuota(quota, reason);
            }
            catch (Exception ex)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Quota] Malformed quota value message: {ex.Message}");
            }
        }
    }
}
