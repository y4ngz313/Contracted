using System;
using System.Collections.Generic;
using Unity.Netcode;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.Whistleblower;
using Y4NGZCompany.Contracts.Payload;
using Y4NGZCompany.Contracts.ShadowRaid;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        /// <summary>
        /// Latched once a Blacksite ship has departed with the witness aboard. It is
        /// the contract's first real failure and it is one-way for the round: nothing un-extracts
        /// a man who has left the moon. The host raises it in NotifyWhistleblowerExtractedServer
        /// (and logs the custody terminal); every other peer raises it from the
        /// BlacksiteObjectiveDeparted progression event that NotifyBlacksiteObjectiveDepartedServer
        /// publishes in the same departure branch, and a late joiner from that event's round-keyed
        /// replay. One-way per round; cleared by ResetRunState.
        /// </summary>
        private static bool _whistleblowerExtracted;
        /// <summary>
        /// The departure tokens this round's host has already put on the progression
        /// channel. This is the publish dedupe, kept SEPARATE from the three contract latches on
        /// purpose: the witness latch is raised by NotifyWhistleblowerExtractedServer one line
        /// before the departure terminal runs, so a dedupe that read the latch would never publish
        /// the witness at all.
        /// </summary>
        private static readonly HashSet<string> _blacksiteDepartedPublished = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Raised by the manifest's departure confirmation when a Blacksite ship leaves with the
        /// witness loaded: that is the only thing that voids this contract. It also logs the
        /// custody terminal through <see cref="LogWitnessExtractedServer"/>.
        /// </summary>
        internal static void NotifyWhistleblowerExtractedServer(WhistleblowerEnemyAI enemy)
        {
            if (GetCurrentContract() != MoonContractType.Whistleblower)
                return;
            if (_whistleblowerExtracted || _whistleblowerNeutralized)
                return;

            _whistleblowerExtracted = true;
            LogWitnessExtractedServer(enemy);
            ContractsBootstrap.Log?.LogInfo("[MoonContracts] Whistleblower extracted by the recovery team; contract voided.");
        }

        /// <summary>
        /// The one departure terminal for all three contracts whose objective the squad can
        /// carry off the moon, called once per extracted record from
        /// <c>BlacksiteObjectiveManifestController.ConfirmDepartureServer</c>.
        ///
        /// Server only. It raises the host's own latch DIRECTLY - it must not depend on its own
        /// subscriber being registered - and then puts the fact on the progression channel for
        /// everybody else. That channel is the only carrier that works here: the whole departure is
        /// one synchronous chain (<c>BlacksiteShipController.Update</c> -> this ->
        /// <c>MoonEscalationState.NotifyBlacksiteShipDeparted</c> -> <c>TryDespawnObject</c>), so
        /// the ship, the mission that is a component of it, the cart, the witness and the drive are
        /// all despawned before NGO's PostLateUpdate flush; any NetworkVariable, NetworkList or
        /// object RPC written here is dropped and only the destroy message reaches the client.
        /// </summary>
        internal static void NotifyBlacksiteObjectiveDepartedServer(
            Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteObjectiveKind kind)
        {
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening
                && !NetworkManager.Singleton.IsServer)
            {
                return;
            }

            string token = BlacksiteDepartureToken(kind);
            // Loot is scrap a raider pocketed on the way past; it voids no contract.
            if (token == null)
                return;
            // Raise the host's own latch (a no-op when the witness path already raised it one
            // line earlier in ConfirmDepartureServer), then publish exactly once per token per
            // round. The dedupe is its own set, never the latch: see _blacksiteDepartedPublished.
            NoteBlacksiteObjectiveDeparted(token);
            if (!_blacksiteDepartedPublished.Add(token))
                return;

            ContractProgressionEvents.PublishBlacksiteObjectiveDeparted(token, BlacksiteDepartureContract(token));
        }

        /// <summary>
        /// The wire token for the three objective kinds a departure can void a contract
        /// with. The enum name is the token, so the two cannot drift; every other kind answers
        /// null and is ignored.
        /// </summary>
        private static string BlacksiteDepartureToken(
            Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteObjectiveKind kind)
        {
            switch (kind)
            {
                case Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteObjectiveKind.Payload:
                case Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteObjectiveKind.Witness:
                case Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteObjectiveKind.ShadowDrive:
                    return kind.ToString();
                default:
                    return null;
            }
        }

        private static string BlacksiteDepartureContract(string token)
        {
            return token == "Payload" ? "Payload"
                : token == "Witness" ? "Whistleblower"
                : "ShadowRaid";
        }

        /// <summary>
        /// Raises the per-peer one-way latch for one objective kind. Returns true on the
        /// transition only. Identical on host and client, because the host reaches it from
        /// <see cref="NotifyBlacksiteObjectiveDepartedServer"/> and every other peer reaches it
        /// from the progression subscriber below - including a late joiner, whose copy arrives on
        /// the round-keyed replay rather than live.
        /// </summary>
        private static bool NoteBlacksiteObjectiveDeparted(string token)
        {
            switch (token)
            {
                case "Witness":
                    if (_whistleblowerExtracted || _whistleblowerNeutralized)
                        return false;
                    _whistleblowerExtracted = true;
                    return true;
                case "Payload":
                    return PayloadContract.NoteBlacksiteDeparted();
                case "ShadowDrive":
                    if (!ShadowRaidContract.NoteDriveDeparted())
                        return false;
                    // The hard drive's extraction tip. It is raised HERE rather than from a
                    // ClientRpc on the mission so that the tip and the card row can never
                    // disagree: both come off this one transition, on every peer, and a tip
                    // announcing a departure the card had not registered would contradict the
                    // card. The cart keeps its own shipped tip (PayloadCartController.Blacksite.cs),
                    // which is why this is the only one.
                    HUDManager.Instance?.DisplayTip("Hard drive extracted", "Blacksite departed with the hard drive.", true);
                    return true;
                default:
                    return false;
            }
        }

        private static bool _blacksiteDepartureHandlerRegistered;

        /// <summary>
        /// Subscribe once per session to the progression funnel. The handler is a static
        /// method on a static class, so there is nothing to unsubscribe and nothing to leak; the
        /// latches it raises are the per-round state and they are cleared by ResetRunState.
        /// </summary>
        private static void EnsureBlacksiteDepartureHandler()
        {
            if (_blacksiteDepartureHandlerRegistered)
                return;

            _blacksiteDepartureHandlerRegistered = true;
            ContractProgressionEvents.Published += OnContractProgressionEventPublished;
        }

        private static void OnContractProgressionEventPublished(ContractProgressionEvent progressionEvent)
        {
            if (progressionEvent == null
                || progressionEvent.Kind != ContractProgressionEventKind.BlacksiteObjectiveDeparted)
            {
                return;
            }

            // The player id is deliberately ignored. A departure belongs to the crew, so the
            // publisher fans one copy out per participant; a peer that joined afterwards receives
            // copies addressed to players it never shared a lobby with, and any one of them is the
            // same fact.
            //
            // The ROUND is not ignored. The progression ledger replays this round's events to a joiner,
            // and the only late-join window the game has is orbit, after the round has ended: the
            // ledger still names the ended round until the next round's first event, so a joiner
            // would otherwise inherit the departure (and the drive tip) and open the next moon's
            // card already voided. Same fold-over the LGU trailer guards with its round stamp.
            // A copy is honoured only while the round it was minted for is the live one.
            StartOfRound start = StartOfRound.Instance;
            bool roundLive = start != null && start.shipHasLanded && !start.inShipPhase;
            if (!roundLive || !ContractProgressionEvents.IsBlacksiteDepartureForCurrentRound(progressionEvent.EventId))
                return;
            NoteBlacksiteObjectiveDeparted(progressionEvent.SourceLabel);
        }

        /// <summary>
        /// The terminal line of the <c>[UAT][Custody]</c> vocabulary. <c>aboard</c> is
        /// emitted when the witness's escort completes his board crossing; <c>extracted</c> is
        /// emitted here, once, on the transition that voids the contract. Not rate-gated, because
        /// it can happen at most once per round by construction.
        /// </summary>
        private static void LogWitnessExtractedServer(WhistleblowerEnemyAI enemy)
        {
            Y4NGZCompany.Escalations.BlacksiteRetrieval.BlacksiteDiagnostics.Log(
                "Custody",
                $"event=extracted, witness={(enemy != null ? enemy.NetworkObjectId : 0UL)}, member=-1");
        }
    }
}
