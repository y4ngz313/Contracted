using UnityEngine;

using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
using Y4NGZCompany.Escalations.Congregation;
using Y4NGZCompany.RoundSetup;
namespace Y4NGZCompany.Escalations._Shared
{
    internal static partial class MoonEscalationState
    {
        // Host-only round-setup debug force (RoundSetupEscalationDebugApi). The armed kind waits for
        // a landing's roll and is ended only by its lifetime hooks and Clear. The round-ended latch
        // holds from the ship leaving until the next landing starts. The forced kind, its requested
        // delay and the roll's last refusal belong to the running round and reset with it.
        internal static readonly RoundSetupForce<(RuntimeEscalationKind Kind, float DelaySeconds)> ArmedDebugForce =
            new RoundSetupForce<(RuntimeEscalationKind Kind, float DelaySeconds)>();
        private static bool _debugForceRoundEnded;
        private static RuntimeEscalationKind? _debugForcedKind;
        private static float _debugForcedDelaySeconds;
        private static string _debugForceLastRefusal;

        /// <summary>True when <paramref name="kind"/> runs this round by the round-setup debug force.</summary>
        internal static bool IsDebugForced(RuntimeEscalationKind kind) => _debugForcedKind == kind;

        internal static RuntimeEscalationKind? DebugForcedKind => _debugForcedKind;
        internal static string DebugForceLastRefusal => _debugForceLastRefusal;

        /// <summary>The debug-forced kind's delay: the requested seconds, or a draw inside the kind's
        /// own range when the request was below 0.</summary>
        internal static float DebugForcedDelay(float minDelay, float maxDelay)
            => EscalationForceRule.ResolveDelay(_debugForcedDelaySeconds, minDelay, maxDelay, UnityEngine.Random.value);

        /// <summary>The ship's phase for the escalation debug force.</summary>
        internal static EscalationForcePhase DebugForcePhase(StartOfRound start)
            => EscalationForceRule.PhaseOf(start.inShipPhase, start.shipIsLeaving, _debugForceRoundEnded);

        /// <summary>From the StartGame prefix: the armed kind belongs to this landing.</summary>
        internal static void NoteDebugForceLandingStarted()
        {
            _debugForceRoundEnded = false;
            ArmedDebugForce.NoteLandingStarted();
        }

        /// <summary>From the ShipLeave postfix: the round is over until the next landing starts.</summary>
        internal static void NoteDebugForceShipLeft()
        {
            _debugForceRoundEnded = true;
            ArmedDebugForce.NoteShipLeft();
        }

        /// <summary>From the lobby-end hook: the armed kind and the round-ended latch end with the lobby.</summary>
        internal static void EndDebugForceLobby()
        {
            _debugForceRoundEnded = false;
            ArmedDebugForce.Clear();
        }

        /// <summary>Why <paramref name="kind"/> cannot be forced into the round now, or null.</summary>
        internal static string GetDebugForceRefusal(RuntimeEscalationKind kind)
            => EscalationForceRule.ApplyRefusal(kind, CollectDebugForceFacts(kind));

        /// <summary>
        /// Host: forces <paramref name="kind"/> into the running round in place of what was rolled,
        /// unscheduling another kind that has not started, and schedules it after
        /// <paramref name="delaySeconds"/> (below 0: the kind's own range). Returns why it cannot
        /// run, or null; a refusal changes nothing.
        /// </summary>
        internal static string ApplyDebugForce(RuntimeEscalationKind kind, float delaySeconds)
        {
            EscalationForceFacts facts = CollectDebugForceFacts(kind);
            string refusal = EscalationForceRule.ApplyRefusal(kind, facts);
            if (refusal != null)
                return refusal;

            for (int i = 0; i < EscalationForceRule.ForceableKinds.Length; i++)
            {
                RuntimeEscalationKind other = EscalationForceRule.ForceableKinds[i];
                if (EscalationForceRule.Replaces(kind, other, facts))
                    UnscheduleDebugForceKind(other);
            }

            _debugForcedKind = kind;
            _debugForcedDelaySeconds = delaySeconds;
            switch (kind)
            {
                case RuntimeEscalationKind.Stranger:
                    _strangerFailed = false;
                    ScheduleStrangerEscalation();
                    break;
                case RuntimeEscalationKind.Congregation:
                    CongregationEscalationState.ScheduleDebugForce();
                    break;
                case RuntimeEscalationKind.BlacksiteRetrieval:
                    _rollFailed = false;
                    _scheduled = false;
                    // A Payload raid still waits for its cart; the Blacksite update schedules it then.
                    if (!BlacksiteRetrievalRules.WaitsForPayloadCart(
                            MoonContractState.GetCurrentContract(), Y4NGZCompany.Contracts.Payload.PayloadContract.CartSpawned))
                        ScheduleBlacksiteRetrieval();
                    break;
            }

            SelectRuntimeEscalation(kind, "debug-forced");
            return null;
        }

        /// <summary>
        /// Host: ends this round's debug force and returns the forced kind, or null when nothing was
        /// forced. A kind that has not started is unscheduled and the round runs no escalation; one
        /// that failed stays failed. A started or finished kind keeps its force, so its bypasses
        /// hold. <paramref name="status"/> and <paramref name="failed"/> describe it before the clear.
        /// </summary>
        internal static RuntimeEscalationKind? ClearDebugForcedRound(out EscalationKindStatus status, out bool failed)
        {
            status = default;
            failed = false;
            if (_debugForcedKind == null)
                return null;

            RuntimeEscalationKind kind = _debugForcedKind.Value;
            status = DebugForceStatus(kind);
            if (status.Running || status.Finished)
                return kind;

            _debugForcedKind = null;
            failed = DescribeDebugStage(host: true, out _, out _) == "failed";
            if (failed)
                return kind;

            UnscheduleDebugForceKind(kind);
            SelectRuntimeEscalation(RuntimeEscalationKind.None, "debug force cleared");
            return kind;
        }

        /// <summary>The selected kind's stage for the debug state (none, scheduled, starting, active,
        /// complete or failed; the Congregation also ruined), and on the host the seconds until a
        /// scheduled start.</summary>
        internal static string DescribeDebugStage(bool host, out RuntimeEscalationKind kind, out float? startsInSeconds)
        {
            kind = _runtimeEscalation;
            startsInSeconds = null;
            switch (kind)
            {
                case RuntimeEscalationKind.Stranger:
                    if (_strangerComplete)
                        return "complete";
                    if (_strangerFailed)
                        return "failed";
                    if (_strangerActive)
                        return "active";
                    if (_strangerSpawnInProgress)
                        return "starting";
                    if (host && _strangerScheduled)
                        startsInSeconds = Mathf.Max(0f, _strangerTriggerTime - Time.time);
                    return "scheduled";
                case RuntimeEscalationKind.Congregation:
                    return CongregationEscalationState.DescribeDebugStage(host, out startsInSeconds);
                case RuntimeEscalationKind.BlacksiteRetrieval:
                    if (_complete)
                        return "complete";
                    if (_rollFailed)
                        return "failed";
                    if (_active || BlacksiteHardDriveObjectiveService.ActiveMission != null)
                        return "active";
                    if (_landingInProgress || _landingBeginStep > 0)
                        return "starting";
                    if (host && _scheduled)
                        startsInSeconds = Mathf.Max(0f, _triggerTime - Time.time);
                    return "scheduled";
                default:
                    return "none";
            }
        }

        private static EscalationForceFacts CollectDebugForceFacts(RuntimeEscalationKind kind)
        {
            SelectableLevel level = StartOfRound.Instance?.currentLevel;
            MoonContractType contract = MoonContractState.GetCurrentContract();
            return new EscalationForceFacts
            {
                HasLevel = level != null,
                LevelSpawnsEnemies = level != null && level.spawnEnemiesAndScrap,
                MissingAssets = MissingDebugForceAssets(kind),
                ContractExcluded = !BlacksiteRetrievalRules.IsContractEligible(contract),
                ContractName = MoonContractCatalog.Get(contract).DisplayName,
                CartPlacedWithoutRaid = Y4NGZCompany.Contracts.Payload.PayloadContract.CartPlacedWithoutRaid,
                Stranger = DebugForceStatus(RuntimeEscalationKind.Stranger),
                Congregation = DebugForceStatus(RuntimeEscalationKind.Congregation),
                Blacksite = DebugForceStatus(RuntimeEscalationKind.BlacksiteRetrieval),
            };
        }

        private static EscalationKindStatus DebugForceStatus(RuntimeEscalationKind kind)
        {
            bool selected = _runtimeEscalation == kind;
            switch (kind)
            {
                case RuntimeEscalationKind.Stranger:
                    return new EscalationKindStatus
                    {
                        Pending = !_strangerComplete && (_strangerScheduled || (selected && !_strangerFailed)),
                        Running = _strangerActive || _strangerSpawnInProgress,
                        Finished = _strangerComplete,
                    };
                case RuntimeEscalationKind.Congregation:
                    return CongregationEscalationState.DebugForceStatus(selected);
                case RuntimeEscalationKind.BlacksiteRetrieval:
                    return new EscalationKindStatus
                    {
                        Pending = !_complete && _landingBeginStep == 0 && (_scheduled || (selected && !_rollFailed)),
                        Running = _landingInProgress || _active || _landingBeginStep > 0
                            || BlacksiteHardDriveObjectiveService.ActiveMission != null,
                        Finished = _complete,
                    };
                default:
                    return default;
            }
        }

        private static string MissingDebugForceAssets(RuntimeEscalationKind kind)
        {
            switch (kind)
            {
                case RuntimeEscalationKind.Stranger:
                    return TryGetBundyStrangerEnemyType(out _, out _, out _) ? null : "the chainsaw Bundy enemy type is not registered";
                case RuntimeEscalationKind.Congregation:
                    return CongregationEscalationState.MissingDebugForceAssets();
                case RuntimeEscalationKind.BlacksiteRetrieval:
                    if (!HasBlacksiteFlightAssets())
                        return "the ship or soldier prefab is missing";
                    return HasBlacksiteEquipmentAssets() ? null : "the retrieval equipment is missing";
                default:
                    return null;
            }
        }

        /// <summary>Host: drops a kind that is selected or scheduled and has not started.</summary>
        private static void UnscheduleDebugForceKind(RuntimeEscalationKind kind)
        {
            switch (kind)
            {
                case RuntimeEscalationKind.Stranger:
                    _strangerScheduled = false;
                    StopStrangerSpawnPlacementCache("debug force");
                    break;
                case RuntimeEscalationKind.Congregation:
                    CongregationEscalationState.UnscheduleForDebugForce();
                    break;
                case RuntimeEscalationKind.BlacksiteRetrieval:
                    _scheduled = false;
                    break;
            }
        }
    }
}
