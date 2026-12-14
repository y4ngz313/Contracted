using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Core.Compat;
namespace Y4NGZCompany.Escalations.Congregation
{
    internal static class CongregationEscalationState
    {
        private const string MsgState = "lgu.contracts.escalation.cult.state";
        private const float DetectionSuspenseHoldSeconds = 6f;
        private const float DetectionSuspenseFadeSeconds = 1.35f;
        private const float DetectionSuspenseVolume = 0.78f;
        // #845 D drum placement: behind the fire (the ritual rotation faces the main entrance),
        // outside the 3.65 m ring, +Z turned away from the fire; the drummer kneels beyond it.
        private const float DrumBehindFireMeters = 5.2f;
        private const float DrumSampleRadius = 2f;
        // #845 I+J: all three 2.62 m rigs land the real stick at frame 37 from this shared root.
        // Facing stays drum-local -Z; the drum box clears the body even within 120 mm arrival error.
        private static readonly Vector3 DrummerOffsetInDrumFrame = new Vector3(0.26f, 0f, 0.90f);
        // Reject a seat if the sampled point would shift the strike too far.
        private const float DrummerSpotSampleRadius = 1f;
        // #845 C: the drum's footprint for server-side local avoidance and the player blocker.
        private const float DrumObstacleRadius = 0.34f;
        private const float DrumObstacleHeight = 0.6f;
        private static readonly Vector3 DrumBlockerSize = new Vector3(0.62f, 0.56f, 0.62f);
        // #845 D / #1336 ceremony sources: custom distance curves from CongregationAudioMix,
        // priority 64, one OccludeAudio.
        private const int CeremonySourcePriority = 64;
        // Loops due now (or already running, for a late joiner) share one DSP start instant with
        // their offsets computed for that instant.
        private const double LoopScheduleLeadSeconds = 0.1;
        // Schedule a future loop entry once it is this close, so PlayScheduled lands it exactly.
        private const double LoopScheduleWindowSeconds = 0.5;
        private const float DrumPhaseResyncSeconds = 4f;
        // #845 D far spawn: outside AI nodes 60-150 m out, hidden from every living player.
        private const float FarSpawnMinDistance = 60f;
        private const float FarSpawnMaxDistance = 150f;
        private const float NearSpawnMinDistance = 30f;
        private const float SpawnVisibilityRange = 90f;
        private const float SpawnHeadHeight = 2.07f;
        // #1702 D4: approach nodes path-checked per spawn tier, so a moon with many unreachable
        // nodes cannot stretch the site plan without bound.
        private const int SpawnApproachNodesPerTier = 10;
        private const float RitualFireLightBaseIntensity = 9.5f;
        private const float RitualFireLightFlickerIntensity = 2.8f;
        // Fixed at the mean of the former 26 m + Perlin*6 m flicker. Writing Light.range every frame
        // invalidated HDRP's cached light data each frame; the flicker is intensity-only now.
        private const float RitualFireLightRange = 29f;

        private static readonly List<GameObject> SpawnedObjects = new List<GameObject>();
        private static readonly List<CongregantAI> Cultists = new List<CongregantAI>();
        private struct PlayerPositionSample
        {
            public Vector3 Position;
            public float Time;
        }
        private static readonly Dictionary<ulong, PlayerPositionSample> LastPlayerPositions = new Dictionary<ulong, PlayerPositionSample>();
        // #435: keyed on the CustomMessagingManager because NGO builds a new one for every
        // StartHost/StartClient while NetworkManager.Singleton survives the process; a
        // NetworkManager-keyed latch never re-registers in a session's second lobby.
        private static CustomMessagingManager _registeredMessaging;
        private static bool _networkHandlersRegistered;
        /// <summary>#716/G2: resends the ceremony state to a player who joined after the
        /// Congregation started. Without it a late joiner gets no tip, no ritual fire and no
        /// ceremony audio, because the state message is only sent on change. Serviced from
        /// <see cref="EnsureNetworkHandlers"/>, which runs every tick.</summary>
        private static readonly EscalationLateJoinResync _lateJoinResync =
            new EscalationLateJoinResync("[MoonContracts.Cult]", SendStateToClient);
        private static bool _scheduled;
        private static bool _rollFailed;
        private static bool _active;
        private static bool _complete;
        private static bool _ruined;
        private static bool _seraphimSlain;
        private static bool _ceremonyStarted;
        private static bool _detectionTriggered;
        private static bool _aggroReleased;
        private static float _triggerTime;
        private static float _travelStartTime;
        private static float _stareEndTime;
        private static float _nextThinkTime;
        private static float _lastProgressTickTime;
        // Server: per-ceremony arrival timeout from the longest spawn-to-spot path (#845 D).
        private static float _arrivalTimeoutSeconds = CongregationProgress.MinArrivalTimeoutSeconds;
        private static int _lastRuntimeFrame = -1;
        private static int _cultistsTotal;
        private static int _cultistsKilled;
        private static bool _seraphimCultistCleanupActive;
        /// <summary>Ship-leave left the ceremony standing; the drain is owed (#540).</summary>
        private static bool _departureTeardownPending;
        private static bool _seraphimWhiteCultistsCleared;
        private static bool _seraphimFleeReleased;
        private static Vector3 _ritualPoint;
        private static Quaternion _ritualRotation = Quaternion.identity;
        private static CultistRitualPhase _phase = CultistRitualPhase.Traveling;
        private static CultistRitualPhase _pausedRitualPhase = CultistRitualPhase.Phase1Idle;
        private static PlayerControllerB _detectedPlayer;
        private static ulong _detectedClientId;
        private static SeraphimEnemyAI _spawnedSeraphim;
        private static GameObject _localFireObject;
        private static Material _ritualFlameMaterial;
        private static bool _ritualFlameMaterialResolved;

        // ---- #845 D progress ceremony -------------------------------------------------------------
        // Server-owned: the progress model, the drummer and the drum site. Every field below the
        // model is in the named message (appended after the ritual point), so a late joiner gets
        // the drum, the audio offsets and the objective percentage from the existing resend.
        private static CongregationProgress _progress;
        private static CongregantAI _drummer;
        private static Vector3 _drumSpot;
        private static Vector3 _drummerFacePoint;
        private static int _drumBeatsCounted;
        private static int _progressPercent;
        private static Vector3 _drumPosition;
        private static float _drumYaw;
        private static double _ceremonyStartServerTime = -1d;
        private static bool _drumActive;
        private static double _drumLoopStartServerTime = -1d;
        private static double _tempoRampStartServerTime = -1d;
        private static bool _hasDrummer;
        private static ulong _drummerNetworkObjectId;

        // Every peer: the local drum object, its two sources and the playback bookkeeping.
        private static GameObject _localDrumObject;
        private static AudioSource _blowsSource;
        private static AudioSource _drumSource;
        private static bool _localBlowsHandled;
        // Immutable DSP/sample origin for this peer's chants; resumes never re-estimate it from
        // ServerTime (NGO can correct that clock while an existing source keeps playing).
        private static double _localChantRun = -1d;
        private static double _localChantDspOrigin;
        // The drum-loop run (its server start time) this peer has scheduled; -1 when silent.
        private static double _localDrumRun = -1d;
        private static double _localDrumAudibleAt;
        private static CongregantAI _localDrummer;
        private static ulong _localDrummerId;
        private static bool _localDrummerInDrumState;
        private static float _nextDrumPhaseResyncTime;
        private static AudioSource _detectionSuspenseSource;
        private static float _detectionSuspenseFadeStartTime;
        private static float _detectionSuspenseStopTime;
        private static float _ceremonyFadeStartTime;
        private static float _ceremonyFadeDuration;
        private static float _ceremonyFadeStartBlowsVolume;
        private static float _ceremonyFadeStartDrumVolume;
        private static float _ceremonyFadeStartChantVolume;
        private const float CeremonyRuinFadeSeconds = 1.25f;
        private static FieldInfo _voicePlayerStateField;
        private static bool _voicePlayerStateFieldResolved;
        // One speaking-flag accessor per concrete voice state type, resolved once; a null entry
        // records a type with no usable member so the lookup is not repeated every tick.
        private static readonly Dictionary<Type, Func<object, bool>> VoiceSpeakingAccessors = new Dictionary<Type, Func<object, bool>>();
        private static readonly string[] VoiceSpeakingMemberNames = { "IsSpeaking", "isSpeaking", "Speaking", "speaking" };

        // A10-F5 / B3-F4: drop the ascension HUD row once Seraphim has been killed.
        internal static bool IsActive => _active || (_complete && !_ruined && !_seraphimSlain);
        internal static bool IsActiveOrScheduled => _active || _scheduled;
        internal static bool HasRolledOrActive => _scheduled || _rollFailed || _active || _complete || _ruined;
        internal static string ActiveTitle => IsActive ? "THE CONGREGATION" : string.Empty;

        /// <summary>
        /// True from the summon until Seraphim dies or despawns (null or
        /// <c>isEnemyDead</c>). The monitor row's scramble belt runs for exactly
        /// this window.
        /// </summary>
        internal static bool HasSpawnedSeraphim =>
            !_seraphimSlain && _spawnedSeraphim != null && !_spawnedSeraphim.isEnemyDead;

        internal static void NotifySeraphimKilled(SeraphimEnemyAI seraphim)
        {
            if (seraphim != null && _spawnedSeraphim != null && seraphim != _spawnedSeraphim)
                return;
            if (_seraphimSlain)
                return;

            _seraphimSlain = true;
            if (IsServer())
                SendStateToAll();
        }

        internal static bool ScheduleRuntimeSelection()
        {
            if (_scheduled || _active)
                return true;
            if (_complete || _ruined || _rollFailed)
                return false;
            if (!ContractsBootstrap.CultEscalationEnabled.Value && !MoonEscalationState.IsDebugForced(RuntimeEscalationKind.Congregation))
            {
                _rollFailed = true;
                return false;
            }

            ScheduleCultEscalation();
            return _scheduled;
        }

        /// <summary>Resets the ceremony. <paramref name="deferEntityTeardown"/> leaves the cultists,
        /// the Seraphim and the ritual fire standing for <see cref="CompleteDeferredTeardown"/> to
        /// retire at vanilla's end-of-round sweep (#540).</summary>
        internal static void ResetRunState(bool deferEntityTeardown = false)
        {
            DiscardSeraphimPrewarm("run reset");
            if (deferEntityTeardown)
            {
                _departureTeardownPending = true;
                // #1702 S10b: the bodies stand until the end-of-round sweep, without a glance.
                ClearGlancesServer();
            }
            else
            {
                _departureTeardownPending = false;
                DespawnSpawnedObjects();
                DestroyLocalFire();
                Cultists.Clear();
            }
            StopDetectionSuspense();
            LastPlayerPositions.Clear();
            PendingCultistSpawns.Clear();
            ResetPerceptionScratch();
            _lastCultistDrainFrame = -1;
            // Per round, not per session: an overflow is moon-specific evidence, and a session latch
            // would hide it on every moon after the first one that tripped it.
            _ritualClearanceOverflowLogged = false;
            ResetRitualPlacementJob();
            ResetFleeReleaseQueue();
            _cachedOutsideMainValid = false;
            _scheduled = false;
            _rollFailed = false;
            _active = false;
            _complete = false;
            _ruined = false;
            _seraphimSlain = false;
            _ceremonyStarted = false;
            _detectionTriggered = false;
            _aggroReleased = false;
            _triggerTime = 0f;
            _travelStartTime = 0f;
            _stareEndTime = 0f;
            _nextThinkTime = 0f;
            ResetCeremonyProgressState();
            _lastRuntimeFrame = -1;
            _cultistsTotal = 0;
            _cultistsKilled = 0;
            _seraphimCultistCleanupActive = false;
            _seraphimWhiteCultistsCleared = false;
            _seraphimFleeReleased = false;
            _spawnedSeraphim = null;
            _ritualPoint = Vector3.zero;
            _ritualRotation = Quaternion.identity;
            _phase = CultistRitualPhase.Traveling;
            _pausedRitualPhase = CultistRitualPhase.Phase1Idle;
            _detectedPlayer = null;
            _detectedClientId = 0UL;
        }

        /// <summary>Clears the #845 D progress, drummer and drum-audio clock fields. Runs at round
        /// reset and when a ceremony starts; the local drum object goes with the fire.</summary>
        private static void ResetCeremonyProgressState()
        {
            StopLocalChants();
            _progress = null;
            _drummer = null;
            _drumSpot = Vector3.zero;
            _drummerFacePoint = Vector3.zero;
            _drumBeatsCounted = 0;
            _progressPercent = 0;
            _drumPosition = Vector3.zero;
            _drumYaw = 0f;
            _ceremonyStartServerTime = -1d;
            _drumActive = false;
            _drumLoopStartServerTime = -1d;
            _tempoRampStartServerTime = -1d;
            _hasDrummer = false;
            _drummerNetworkObjectId = 0UL;
            _lastProgressTickTime = 0f;
            _arrivalTimeoutSeconds = CongregationProgress.MinArrivalTimeoutSeconds;
        }

        /// <summary>Server: the phase a cultist arriving at its spot takes up (#845 D): the
        /// ceremony's ritual phase once it has started (the paused one during a stare), else none,
        /// so a pre-ceremony arrival waits in Traveling for <see cref="StartCeremony"/>.</summary>
        internal static bool TryGetArrivalRitualPhase(out CultistRitualPhase phase)
        {
            phase = _phase == CultistRitualPhase.Stare ? _pausedRitualPhase : _phase;
            return _active && _ceremonyStarted && !_complete && !_ruined && IsRitualPhase(phase);
        }

        /// <summary>Retires whatever the ship-leave reset left standing (#540). Idempotent, and
        /// null-safe against the cultists vanilla's sweep has already despawned.</summary>
        internal static void CompleteDeferredTeardown(string reason)
        {
            if (!_departureTeardownPending)
                return;

            _departureTeardownPending = false;
            DespawnSpawnedObjects();
            DestroyLocalFire();
            Cultists.Clear();
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Cult] Deferred departure teardown ran ({reason}).");
        }

        /// <summary><see cref="MoonEscalationState"/> calls this twice in a frame when the Congregation
        /// is the rolled escalation: once ungated for the client ceremony audio, once on the server's
        /// Congregation branch with <paramref name="canSchedule"/>. The per-frame work (network
        /// handlers, ceremony audio, flee drain, ceremony tick) runs on the first call only; the
        /// second call only services the schedule, which is all it ever added.</summary>
        internal static void UpdateRuntime(bool canSchedule)
        {
            int frame = Time.frameCount;
            if (_lastRuntimeFrame != frame)
            {
                _lastRuntimeFrame = frame;
                EnsureNetworkHandlers();

                if (!IsRoundRuntimeActive())
                {
                    StopLocalCeremonyAudio();
                    return;
                }

                UpdateLocalCeremonyAudio();

                if (!IsServer())
                    return;

                // The only live part of the old Seraphim cultist cleanup tick: its kill timer and
                // cleanup flag had no reader left, TryGetNextSeraphimCultistTarget owns both.
                DrainFleeReleases();
                PumpSeraphimPrewarm();

                if (_active)
                {
                    DrainPendingCultistSpawn();
                    UpdateActiveCeremony();
                    return;
                }
            }
            else if (_active || !IsRoundRuntimeActive() || !IsServer())
            {
                return;
            }

            if (!canSchedule || _complete || _ruined || _rollFailed)
                return;

            if (!ContractsBootstrap.CultEscalationEnabled.Value && !MoonEscalationState.IsDebugForced(RuntimeEscalationKind.Congregation))
                return;

            // Scheduling itself happens in ScheduleRuntimeSelection, which MoonEscalationState calls
            // before this whenever nothing is scheduled, rolled or active.
            if (_scheduled && Time.time >= _triggerTime)
                TryStartCultEscalation();
        }

        internal static List<MoonContractObjective> GetActiveObjectives()
        {
            if (!IsActive) return new List<MoonContractObjective>();
            bool ascension = _complete && !_ruined;
            // Clients read the percentage from the named message; the key stays stable so each
            // new number updates the strip in place instead of reading as a new objective.
            // B3-F5: hint the white-leader assassination counterplay on the live ceremony row.
            string ceremonyText = _ceremonyStarted
                ? "STOP THE WHITE LEADER \u00B7 RITUAL " + _progressPercent + "%"
                : "FIGURES GATHERING OUTSIDE";
            return new List<MoonContractObjective>
            {
                new MoonContractObjective(
                    ascension ? ContractHudScramble.GetText((int)(Time.unscaledTime * 4f)) : ceremonyText,
                    0, 1, kind: MoonContractObjectiveKind.Status,
                    key: ascension ? "cult.broadcast.ascension" : "cult.broadcast.ceremony",
                    lethal: ascension)
            };
        }

        internal static void NotifyCultistKilled(CongregantAI cultist)
        {
            if (!_active || cultist == null || !IsServer())
                return;

            _cultistsKilled = Mathf.Clamp(_cultistsKilled + 1, 0, Mathf.Max(1, _cultistsTotal));
            PruneCultists();
            switch (CongregantPerception.ResolveKill(_complete, cultist.IsWhiteCultist, Cultists.Count > 0, PendingCultistSpawns.Count > 0))
            {
                case CongregationKillOutcome.RuinWhiteLeader:
                    RuinCeremony("white ritual leader killed before ritual completion");
                    return;
                case CongregationKillOutcome.RuinAllDead:
                    RuinCeremony("all cultists killed before ritual completion");
                    return;
            }

            if (cultist == _drummer)
            {
                _drummer = null;
                PromoteNextDrummer();
                RefreshDrumActive(ServerNow());
            }

            // #1702 S10b: a neighbour's death alarms the rest, naming its last hitter; the alarm's
            // stare sends the state itself.
            if (TryRaiseAlarmServer(cultist, cultist.LastHitterServer, CongregationAlarmCause.NeighbourDeath))
                return;
            SendStateToAll();
        }

        /// <summary>Server, from CongregantAI.HitEnemy (vanilla runs it once per hit on the host):
        /// a non-lethal hit raises the alarm at once (#1702 S10b), and outside the ritual alarm
        /// window still provokes the struck congregant into combat or flight (A10-F4).</summary>
        internal static void NotifyCultistDamagedServer(CongregantAI cultist, PlayerControllerB hitter)
        {
            if (cultist == null || !IsServer())
                return;
            if (TryRaiseAlarmServer(cultist, hitter, CongregationAlarmCause.Damage))
                return;

            if (cultist.isEnemyDead)
                return;

            PlayerControllerB target = IsDetectablePlayer(hitter)
                ? hitter
                : ResolveNearestDetectablePlayer(cultist);
            if (target == null)
                return;

            if (cultist.IsWhiteCultist)
            {
                Vector3 away = cultist.transform.position - target.transform.position;
                away.y = 0f;
                cultist.BeginFleeServer(target.transform.position, away);
            }
            else
            {
                cultist.BeginAggroServer(target);
            }
        }

        /// <summary>Server: the one entry for every alarm cause (#1702 S10b). Only while the
        /// ceremony is active, in a ritual phase and not yet alarmed. The stare targets the causing
        /// player when targetable, else the eligible player nearest <paramref name="source"/>; with
        /// none there is no alarm and no latch. True when the stare began.</summary>
        private static bool TryRaiseAlarmServer(CongregantAI source, PlayerControllerB cause, CongregationAlarmCause reason)
        {
            if (!CongregantPerception.CanRaiseAlarm(IsServer(), _active, IsRitualPhase(_phase), _detectionTriggered))
                return false;

            bool causeTargetable = IsDetectablePlayer(cause);
            PlayerControllerB target = causeTargetable ? cause : ResolveNearestDetectablePlayer(source);
            if (target == null)
                return false;

            string sourceName = source != null ? source.name : "unknown congregant";
            string fallback = causeTargetable ? string.Empty : " (nearest eligible player; the cause is not targetable)";
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Alarm raised by {reason} at {sourceName}; target {target.playerUsername}{fallback}.");
            BeginDetectedStare(target);
            return true;
        }

        /// <summary>Server: the eligible player nearest <paramref name="source"/> (the ritual point
        /// when it is gone); an exact tie goes to the lowest playerClientId.</summary>
        private static PlayerControllerB ResolveNearestDetectablePlayer(CongregantAI source)
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return null;

            Vector3 origin = source != null ? source.transform.position : _ritualPoint;
            PlayerControllerB best = null;
            float bestDistance = 0f;
            ulong bestClientId = 0UL;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (!IsDetectablePlayer(player))
                    continue;
                float distance = Vector3.Distance(origin, player.transform.position);
                if (!CongregantPerception.IsNearerCandidate(distance, player.playerClientId, best != null, bestDistance, bestClientId))
                    continue;
                best = player;
                bestDistance = distance;
                bestClientId = player.playerClientId;
            }
            return best;
        }

        private static void ScheduleCultEscalation()
        {
            bool debugForced = MoonEscalationState.IsDebugForced(RuntimeEscalationKind.Congregation);
            if (!MoonEscalationState.CanCurrentLevelReceiveEscalation(debugForced))
            {
                _rollFailed = true;
                return;
            }

            bool force = ContractsBootstrap.CultEscalationForce.Value;

            float minDelay = Mathf.Max(10f, ContractsBootstrap.CultEscalationMinDelaySeconds.Value);
            float maxDelay = Mathf.Max(minDelay, ContractsBootstrap.CultEscalationMaxDelaySeconds.Value);
            float delay = debugForced
                ? MoonEscalationState.DebugForcedDelay(minDelay, maxDelay)
                : force ? Mathf.Clamp(minDelay, 20f, 45f) : UnityEngine.Random.Range(minDelay, maxDelay);
            _triggerTime = Time.time + delay;
            _scheduled = true;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] The Congregation scheduled in {Mathf.Max(0f, _triggerTime - Time.time):0}s.");
        }

        /// <summary>The placement search is a multi-frame job (WP-A5): the trigger frame was measured
        /// at 41.71ms, almost all of it inside the candidate sweep. <c>_scheduled</c> stays true while
        /// the job and then the site plan run, so <c>UpdateRuntime</c> keeps re-entering here; it is
        /// cleared only when a plan commits or <see cref="SkipCongregationThisRound"/> drops the round.
        /// #1702: nothing spawns, nothing is sent and <c>_active</c> stays false until one ranked
        /// site's whole plan has succeeded.</summary>
        private static void TryStartCultEscalation()
        {
            if (!_placementJobActive && _sitePlanJob == null)
            {
                // #1702 D1: the roll's weather ban again, because WeatherRegistry can change the
                // weather after landing and Congregation Force Every Round never rolls. A debug-forced
                // Congregation runs in any weather.
                if (!MoonEscalationState.IsDebugForced(RuntimeEscalationKind.Congregation)
                    && CongregationWeatherGate.IsCurrentWeatherBanned(out string weather))
                {
                    SkipCongregationThisRound($"weather '{weather}' is in Congregation Banned Weathers");
                    return;
                }

                if (!ContractAssetLoader.CultistAssetsReady)
                {
                    SkipCongregationThisRound("missing one or more cultist prefabs");
                    return;
                }

                PendingRoles.Clear();
                PendingRoles.AddRange(BuildRoleList());
                if (PendingRoles.Count < 2)
                {
                    SkipCongregationThisRound("at least two congregants are needed");
                    return;
                }

                if (!BeginRitualPlacementJob(out string anchorFailure))
                {
                    SkipCongregationThisRound(anchorFailure);
                    return;
                }
            }

            if (_placementJobActive)
            {
                if (!AdvanceRitualPlacementJob())
                    return;
                if (_rankedSiteCount == 0)
                {
                    SkipCongregationThisRound("no flat open ritual site that both the ship and the main entrance reach");
                    return;
                }

                // The first plan slice runs on the next frame, not the one that finished the sweep.
                BeginNextSitePlan();
                return;
            }

            if (!AdvanceSitePlan(out SitePlan plan))
                return;

            if (!plan.Succeeded)
            {
                string failure = $"site {_siteAttempts} at {plan.Site}: {plan.Failure}";
                _sitePlanFailures = _sitePlanFailures == null ? failure : _sitePlanFailures + "; " + failure;
                if (_siteAttempts < RitualMaxSiteAttempts && _siteAttempts < _rankedSiteCount)
                {
                    BeginNextSitePlan();
                    return;
                }

                SkipCongregationThisRound($"no ritual site passed planning ({_sitePlanFailures})");
                return;
            }

            string earlierFailures = _sitePlanFailures;
            ResetRitualPlacementJob();
            _scheduled = false;
            _ritualPoint = plan.RitualPoint;
            _ritualRotation = plan.RitualRotation;
            List<CultistRole> roles = PendingRoles;

            Cultists.Clear();
            SpawnedObjects.Clear();
            ResetCeremonyProgressState();
            _active = true;
            _complete = false;
            _ruined = false;
            _seraphimSlain = false;
            _ceremonyStarted = false;
            _detectionTriggered = false;
            _aggroReleased = false;
            _phase = CultistRitualPhase.Traveling;
            _pausedRitualPhase = CultistRitualPhase.Phase1Idle;
            _travelStartTime = Time.time;
            _cultistsTotal = roles.Count;
            _cultistsKilled = 0;
            _detectedPlayer = null;
            _detectedClientId = 0UL;
            ResetPerceptionScratch();
            _progress = new CongregationProgress(BuildProgressSettings());
            // #845 D drum site as the plan validated it (#1702 D2). Every peer builds the local drum
            // from the synced position and yaw.
            _drumYaw = plan.DrumYaw;
            _drumPosition = plan.DrumPosition;
            _drumSpot = plan.DrumSpot;
            _drummerFacePoint = plan.DrummerFacePoint;

            SpawnCultists(plan, roles);
            SendStateToAll();
            string retried = earlierFailures != null ? $" Earlier site(s) failed: {earlierFailures}." : string.Empty;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] The Congregation started. Ritual={_ritualPoint}, cultists={roles.Count}.{retried}");
        }

        /// <summary>#1702 D3: the one way a scheduled Congregation is dropped for the round. Every
        /// caller runs before anything has spawned or been sent, so clearing the search, the plan and
        /// the spawn queue is the whole cleanup; the <c>_rollFailed</c> latch stops a retry this
        /// round.</summary>
        private static void SkipCongregationThisRound(string reason)
        {
            _scheduled = false;
            _rollFailed = true;
            PendingCultistSpawns.Clear();
            ResetRitualPlacementJob();
            ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Cult] The Congregation is skipped this round: {reason}.");
        }

        private static List<CultistRole> BuildRoleList()
        {
            var roles = new List<CultistRole>();
            for (int i = 0; i < Mathf.Clamp(ContractsBootstrap.CultEscalationRedCount.Value, 0, 8); i++)
                roles.Add(CultistRole.Red);
            for (int i = 0; i < Mathf.Clamp(ContractsBootstrap.CultEscalationBlackCount.Value, 0, 8); i++)
                roles.Add(CultistRole.Black);
            for (int i = 0; i < Mathf.Clamp(ContractsBootstrap.CultEscalationWhiteCount.Value, 0, 3); i++)
                roles.Add(CultistRole.White);
            return roles;
        }

        /// <summary>Host: this round's Congregation as the escalation debug force reads it.</summary>
        internal static EscalationKindStatus DebugForceStatus(bool selected)
        {
            bool running = IsActive || _placementJobActive || _sitePlanJob != null;
            return new EscalationKindStatus
            {
                Pending = !running && !_complete && !_ruined && (_scheduled || (selected && !_rollFailed)),
                Running = running,
                Finished = _complete || _ruined,
            };
        }

        /// <summary>What this install lacks to start the Congregation, or null.</summary>
        internal static string MissingDebugForceAssets()
        {
            if (!ContractAssetLoader.CultistAssetsReady)
                return "one or more cultist prefabs are missing";
            return BuildRoleList().Count < 2 ? "at least two congregants are needed" : null;
        }

        /// <summary>Host: drops a scheduled Congregation that has not started.</summary>
        internal static void UnscheduleForDebugForce()
        {
            _scheduled = false;
            ResetRitualPlacementJob();
        }

        /// <summary>Host: schedules the debug-forced Congregation; this round's skip latch is cleared first.</summary>
        internal static void ScheduleDebugForce()
        {
            UnscheduleForDebugForce();
            _rollFailed = false;
            ScheduleCultEscalation();
        }

        /// <summary>The ceremony's stage for the debug state, and on the host the seconds until a
        /// scheduled start.</summary>
        internal static string DescribeDebugStage(bool host, out float? startsInSeconds)
        {
            startsInSeconds = null;
            if (_ruined)
                return "ruined";
            if (_complete)
                return "complete";
            if (_rollFailed)
                return "failed";
            if (_active)
                return "active";
            if (_placementJobActive || _sitePlanJob != null)
                return "starting";
            if (host && _scheduled)
                startsInSeconds = Mathf.Max(0f, _triggerTime - Time.time);
            return "scheduled";
        }

        private struct PendingCultistSpawn
        {
            internal CultistRole Role;
            internal Vector3 Spawn;
            internal Vector3 RitualSpot;
            internal bool IsDrummer;
            internal int Index;
            internal int Total;
        }

        private static readonly Queue<PendingCultistSpawn> PendingCultistSpawns = new Queue<PendingCultistSpawn>();

        private static CongregationProgressSettings BuildProgressSettings()
        {
            return new CongregationProgressSettings
            {
                RedPrayThreshold = ContractsBootstrap.CultCeremonyRedPrayProgress.Value,
                AllPrayThreshold = ContractsBootstrap.CultCeremonyAllPrayProgress.Value,
                BeatProgress = ContractsBootstrap.CultCeremonyBeatProgress.Value,
                PrayLoopProgress = ContractsBootstrap.CultCeremonyPrayLoopProgress.Value,
                AllPresentProgressPerSecond = ContractsBootstrap.CultCeremonyAllPresentProgressPerSecond.Value,
                StallRuinSeconds = ContractsBootstrap.CultCeremonyStallRuinSeconds.Value,
                SpeedUpEtaSeconds = ContractsBootstrap.CultCeremonySpeedUpEtaSeconds.Value,
                SpeedUpProgress = ContractsBootstrap.CultCeremonySpeedUpProgress.Value,
            };
        }

        // #705: cultists spawn one per runtime pass instead of the whole congregation in
        // the trigger frame; each Instantiate + navmesh activation + network spawn is a
        // slice of what was a 40ms+ schedule-branch stall. The first cultist still spawns
        // in the trigger frame so the ceremony is never live with zero cultists, and the
        // travel phase absorbs the sub-second stagger. #1702: every spawn and spot comes from the
        // committed plan, and the longest planned path sets the arrival timeout.
        private static void SpawnCultists(SitePlan plan, List<CultistRole> roles)
        {
            PendingCultistSpawns.Clear();
            _arrivalTimeoutSeconds = CongregationProgress.ArrivalTimeoutSeconds(plan.LongestPath);
            SpawnTier tier = SpawnTiers[plan.ApproachTier];
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Cult] Spawn placement: {roles.Count} congregant(s) around one {tier.Min:0}-{tier.Max:0} m{(tier.Hidden ? " hidden" : string.Empty)} "
                + $"approach node {plan.ApproachNode} of {plan.CandidateNodes}; longest spawn-to-spot path {plan.LongestPath:0.0} m; "
                + $"arrival timeout {_arrivalTimeoutSeconds:0} s; drum={_drumPosition}, drummerSpot={_drumSpot}.");
            for (int i = 0; i < roles.Count; i++)
            {
                PendingCultistSpawns.Enqueue(new PendingCultistSpawn
                {
                    Role = roles[i],
                    Spawn = plan.Spawns[i],
                    RitualSpot = plan.Spots[i],
                    IsDrummer = i == plan.DrummerIndex,
                    Index = i,
                    Total = roles.Count,
                });
            }

            DrainPendingCultistSpawn();
        }

        /// <summary>#705 queues one cultist per runtime pass, but <see cref="MoonEscalationState"/>
        /// calls this state's <c>UpdateRuntime</c> twice in the same frame - once ungated for the
        /// client ceremony audio, once again on the server's Congregation branch - so the queue was
        /// popping two cultists a frame and halving the slice the queue exists to create. The frame
        /// latch restores the intended one-per-frame cadence without changing either call site's
        /// purpose (2026-09-02 audit, WP-A5).</summary>
        private static int _lastCultistDrainFrame = -1;

        private static void DrainPendingCultistSpawn()
        {
            if (PendingCultistSpawns.Count == 0 || !_active)
                return;
            if (_lastCultistDrainFrame == Time.frameCount)
                return;

            _lastCultistDrainFrame = Time.frameCount;
            PendingCultistSpawn pending = PendingCultistSpawns.Dequeue();
            Vector3 ritualSpot = pending.RitualSpot;
            Quaternion rotation = LookRotationToward(pending.Spawn, _ritualPoint);
            GameObject prefab = ContractAssetLoader.GetCultistPrefab(pending.Role);
            GameObject obj = UnityEngine.Object.Instantiate(prefab, pending.Spawn, rotation);
            obj.name = $"TheCongregation_{pending.Role}_Cultist_{pending.Index + 1}";
            ContractAssetLoader.TryActivateAgentOnNavMesh(obj, 6f);
            var ai = obj.GetComponent<CongregantAI>();
            if (ai != null)
            {
                ai.InitializeServer(pending.Role, _ritualPoint, ritualSpot, pending.Index);
                Cultists.Add(ai);
                RegisterSpawnedEnemy(ai);
                // The planned drummer walks straight to the drum; a later black takes the drum
                // instead if the planned one already died mid-drain.
                if (pending.Role == CultistRole.Black && _drummer == null)
                {
                    if (pending.IsDrummer)
                        ai.MarkDrummerServer(_drummerFacePoint);
                    else
                        ai.AssignDrummerServer(_drumSpot, _drummerFacePoint);
                    _drummer = ai;
                }
            }

            RegisterSpawnedObject(obj);
            SpawnNetworkObject(obj);
            ai?.SyncInitialState();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Spawned {pending.Role} cultist {pending.Index + 1}/{pending.Total} at {pending.Spawn}; ritualSpot={ritualSpot}.");
        }

        private static void UpdateActiveCeremony()
        {
            if (Time.time < _nextThinkTime)
                return;

            _nextThinkTime = Time.time + 0.2f;
            PruneCultists();

            // The pending queue guards keep a mid-drain ceremony (#705) from reading as
            // "all cultists killed" or as an early full arrival.
            if (!_complete && Cultists.Count == 0 && PendingCultistSpawns.Count == 0)
            {
                RuinCeremony("all cultists killed before ritual completion");
                return;
            }

            // A drummer despawned without KillEnemy (NotifyCultistKilled handles a death) still
            // hands the drum on.
            if (!ReferenceEquals(_drummer, null) && (_drummer == null || _drummer.isEnemyDead))
            {
                _drummer = null;
                PromoteNextDrummer();
            }

            double now = ServerNow();
            bool drumChanged = RefreshDrumActive(now);

            if (_phase == CultistRitualPhase.Traveling)
            {
                // Arrival is live. A distant walker or a stale arrival must never
                // be turned into a praying actor by a timeout.
                if (FormationReady())
                    StartCeremony();
                else if (PendingCultistSpawns.Count == 0 && Time.time - _travelStartTime >= _arrivalTimeoutSeconds)
                {
                    LogArrivalShortfall();
                    RuinCeremony("formation could not assemble before the travel deadline");
                }
                else if (drumChanged)
                {
                    SendStateToAll();
                }
                return;
            }

            if (_phase == CultistRitualPhase.Stare)
            {
                // A stare pauses every contribution; the tick still runs so the drum's beats are
                // consumed rather than paid out after the release.
                if (TickProgress(now, staring: true, drumChanged))
                    return;
                if (Time.time >= _stareEndTime)
                    ReleaseAggroAfterStare();
                return;
            }

            if (!IsRitualPhase(_phase))
            {
                if (drumChanged)
                    SendStateToAll();
                return;
            }

            // #1702 S10b: one perception snapshot per tick feeds the alarm pass (until the one-shot
            // alarm) and the glance pass (the whole ritual, after the alarm too).
            bool detectionArmed = !_detectionTriggered;
            RefreshPerceptionPlayers(resolveBeams: detectionArmed);
            if (detectionArmed
                && TryDetectPlayer(out CongregantAI source, out PlayerControllerB detected, out CongregationAlarmCause cause)
                && TryRaiseAlarmServer(source, detected, cause))
                return;

            UpdateGlancesServer();

            TickProgress(now, staring: false, drumChanged);
        }

        /// <summary>Server, every 0.2 s ceremony tick: counts drum beats from the drum cadence
        /// (not the animator), praying congregants and the all-present bonus into the progress
        /// model, starts the drum speed-up, ruins a stalled ceremony, advances one ritual phase per
        /// crossed threshold and sends the state when anything a client shows changed. True when
        /// the ceremony ended (ruined or summoned) inside the tick.</summary>
        private static bool TickProgress(double now, bool staring, bool forceSend)
        {
            if (_progress == null)
                return false;

            float dt = _lastProgressTickTime > 0f ? Time.time - _lastProgressTickTime : 0f;
            _lastProgressTickTime = Time.time;

            int beats = 0;
            if (_drumActive && _drumLoopStartServerTime >= 0d)
            {
                int due = CongregationProgress.BeatsDue(_drumLoopStartServerTime, now, _tempoRampStartServerTime,
                    ContractsBootstrap.CultCeremonyDrumSpeedUpTempo.Value, ContractsBootstrap.CultCeremonyDrumSpeedUpRampSeconds.Value);
                beats = Mathf.Max(0, due - _drumBeatsCounted);
                _drumBeatsCounted = Mathf.Max(due, _drumBeatsCounted);
            }

            int praying = 0;
            bool allPresent = PendingCultistSpawns.Count == 0 && Cultists.Count > 0;
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist == null || cultist.isEnemyDead)
                    continue;
                if (cultist.IsPrayingForProgress)
                    praying++;
                if (!cultist.IsPresentAtRitual)
                    allPresent = false;
            }

            int crossings = _progress.Advance(dt, beats, praying, allPresent, staring);
            bool dirty = forceSend;
            if (_progress.SpeedUp && _tempoRampStartServerTime < 0d)
            {
                _tempoRampStartServerTime = now;
                dirty = true;
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Drum speed-up at progress {_progress.Progress:0.0} (ETA {_progress.EtaSeconds:0.0} s).");
            }

            int percent = _progress.Percent;
            if (percent != _progressPercent)
            {
                _progressPercent = percent;
                dirty = true;
            }

            if (_progress.Stalled)
            {
                RuinCeremony($"no ritual progress for {_progress.SecondsWithoutProgress:0} s");
                return true;
            }

            for (int i = 0; i < crossings && _active; i++)
            {
                AdvanceRitualPhase();
                dirty = false; // each phase change sends the full state
            }

            if (!_active)
                return true;
            if (dirty)
                SendStateToAll();
            return false;
        }

        /// <summary>Server: tracks whether the drum is sounding (the drummer is alive and at the
        /// drum) and which object the peers phase-lock. A drum that starts after the ceremony began
        /// restarts its loop now, at the current cadence, without the blows. True when a synced
        /// field changed.</summary>
        private static bool RefreshDrumActive(double now)
        {
            bool changed = false;
            CongregantAI drummer = _drummer != null && !_drummer.isEnemyDead ? _drummer : null;
            NetworkObject drummerObject = drummer != null ? drummer.NetworkObject : null;
            bool hasDrummer = drummerObject != null && drummerObject.IsSpawned;
            ulong drummerId = hasDrummer ? drummerObject.NetworkObjectId : 0UL;
            if (hasDrummer != _hasDrummer || drummerId != _drummerNetworkObjectId)
            {
                _hasDrummer = hasDrummer;
                _drummerNetworkObjectId = drummerId;
                changed = true;
            }

            // Reserve the drummer during travel, but wait through the opening
            // calls. The first strike is 1.2 s into the authored motion.
            if (drummer != null && _ceremonyStarted && !_complete && !_ruined
                && !drummer.IsDrummingServer && drummer.HasReachedRitualSpot
                && CongregationProgress.SwingDue(_ceremonyStartServerTime, now))
                drummer.SetDrummingServer(true);
            bool drumming = drummer != null && drummer.IsDrummingServer;
            if (drumming != _drumActive)
            {
                _drumActive = drumming;
                if (drumming && _ceremonyStarted)
                {
                    _drumLoopStartServerTime = now + CongregationProgress.FirstSwingSeconds;
                    _drumBeatsCounted = 0;
                }
                changed = true;
            }

            return changed;
        }

        /// <summary>Server: the next living black congregant by index takes the drum; with none
        /// left the drum stays silent and progress comes from prayer only.</summary>
        private static void PromoteNextDrummer()
        {
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI candidate = Cultists[i];
                if (candidate == null || candidate.isEnemyDead || candidate.Role != CultistRole.Black
                    || candidate.IsFleeingFromSeraphim || candidate.IsSeraphimExecutionLocked)
                    continue;

                candidate.AssignDrummerServer(_drumSpot, _drummerFacePoint);
                _drummer = candidate;
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] The drummer fell; {candidate.name} walks to the drum.");
                return;
            }

            ContractsBootstrap.Log?.LogInfo("[MoonContracts.Cult] The drummer fell and no black congregant is left; the drum is silent.");
        }

        /// <summary>Server: the ceremony ended; the drummer stops and its tempo returns to 1.</summary>
        private static void StopDrummerServer()
        {
            if (_drummer != null && !_drummer.isEnemyDead)
            {
                _drummer.SetDrummingServer(false);
                _drummer.SetDrumTempo(1f);
            }

            _drumActive = false;
            _tempoRampStartServerTime = -1d;
        }

        private static void StartCeremony()
        {
            _ceremonyStarted = true;
            double now = ServerNow();
            _ceremonyStartServerTime = now;
            _lastProgressTickTime = Time.time;
            RefreshDrumActive(now);

            CreateLocalFire(_ritualPoint);
            SetRitualPhase(CultistRitualPhase.Phase1Idle);
            UpdateLocalCeremonyAudio();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Ceremony started ({(_drummer != null ? "drummer in position" : "no drummer")}); drumming phase.");
        }

        private static void AdvanceRitualPhase()
        {
            switch (_phase)
            {
                case CultistRitualPhase.Phase1Idle:
                    SetRitualPhase(CultistRitualPhase.Phase2RedPray);
                    ContractsBootstrap.Log?.LogInfo("[MoonContracts.Cult] Progress 33: red prayer started.");
                    break;
                case CultistRitualPhase.Phase2RedPray:
                    SetRitualPhase(CultistRitualPhase.Phase3AllPray);
                    // #1336: Phase 3 lasts 15-30 s; the host builds the Seraphim meanwhile.
                    SeraphimPrewarm.Begin();
                    ContractsBootstrap.Log?.LogInfo("[MoonContracts.Cult] Progress 66: all prayer started.");
                    break;
                case CultistRitualPhase.Phase3AllPray:
                    CompleteCeremony();
                    break;
            }
        }

        private static void SetRitualPhase(CultistRitualPhase phase)
        {
            _phase = phase;
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                // A cultist still walking takes the phase when it reaches its spot (UpdateTravel).
                if (cultist == null || cultist.isEnemyDead || cultist.IsAggroed || cultist.IsWalkingToRitualSpot)
                    continue;
                cultist.SetRitualPhaseServer(phase);
            }
            SendStateToAll();
        }

        private static void BeginDetectedStare(PlayerControllerB detected)
        {
            _detectionTriggered = true;
            _aggroReleased = false;
            _pausedRitualPhase = _phase;
            _phase = CultistRitualPhase.Stare;
            _stareEndTime = Time.time + Mathf.Max(0.1f, ContractsBootstrap.CultEscalationStareSeconds.Value);
            _detectedPlayer = detected;
            _detectedClientId = detected != null ? detected.actualClientId : 0UL;
            PlayDetectionSuspense();

            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                // #845 D: the drummer keeps drumming through detection.
                if (cultist != null && !cultist.isEnemyDead && cultist != _drummer)
                    cultist.BeginStareServer(detected);
            }

            SendStateToAll();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Player detected by ritual cultists: {detected?.playerUsername ?? _detectedClientId.ToString()}.");
        }

        private static void ReleaseAggroAfterStare()
        {
            if (_aggroReleased)
                return;

            _aggroReleased = true;
            _phase = _pausedRitualPhase;
            PlayerControllerB target = ResolveDetectedPlayer();

            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                // #845 D: the drummer is never released into aggro.
                if (cultist == null || cultist.isEnemyDead || cultist == _drummer)
                    continue;

                if (cultist.IsWhiteCultist)
                    cultist.ResumeCeremonyServer(_phase);
                else
                    cultist.BeginAggroServer(target);
            }

            SendStateToAll();
            UpdateLocalCeremonyAudio();
            ContractsBootstrap.Log?.LogInfo("[MoonContracts.Cult] Red and black cultists released into aggro; white cultist resumed ritual.");
        }

        private static void CompleteCeremony()
        {
            _complete = true;
            _active = false;
            _phase = CultistRitualPhase.Phase4Demon;
            _progressPercent = 100;
            StopDrummerServer();
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist != null && !cultist.isEnemyDead && !cultist.IsAggroed)
                    cultist.SetRitualPhaseServer(CultistRitualPhase.Phase4Demon);
            }

            // The summon's cost is named: the 2026-08-31 audit measured a 76ms
            // Congregation.UpdateRuntime(idle) pass (#705), the 2026-10-04 playtest 81ms here.
            // #1336 moved the instantiate and build into Phase 3 (PumpSeraphimPrewarm); the
            // warning splits what is left of the frame.
            long summonStart = System.Diagnostics.Stopwatch.GetTimestamp();
            SpawnSeraphimSpectacle(out SeraphimSummonTiming summonTiming);
            MoonEscalationState.RecordRuntimeStep("Congregation.SeraphimSummon", summonStart, subStep: true);
            double summonMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - summonStart)
                * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (summonMilliseconds >= 10.0)
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Timing] Seraphim summon instantiate took {summonMilliseconds:0.00}ms in one frame ({(summonTiming.UsedDormant ? "activate" : "instantiate")} {summonTiming.CreateMilliseconds:0.00} init {summonTiming.InitMilliseconds:0.00} spawn {summonTiming.SpawnMilliseconds:0.00} sync {summonTiming.SyncMilliseconds:0.00}).");
            // Whatever pre-warm the summon did not take (it bailed before the body) goes now.
            DiscardSeraphimPrewarm("summon did not use it");
            BeginSeraphimCultistCleanup();

            SendStateToAll();
            // B6-F24: fade ceremony audio smoothly over 1.25 s on ruin instead of hard-cutting in 1 frame.
            BeginCeremonyAudioFadeOut(CeremonyRuinFadeSeconds);
            DestroyLocalFire();
            ContractsBootstrap.Log?.LogInfo("[MoonContracts.Cult] Phase 4 reached. Seraphim enemy summoned.");
        }

        private static void SpawnSeraphimSpectacle(out SeraphimSummonTiming timing)
        {
            timing = default;
            if (!ContractAssetLoader.SeraphimAssetsReady)
            {
                ContractsBootstrap.Log?.LogWarning("[MoonContracts.Cult] Seraphim assets missing; ceremony completed without the enemy summon.");
                return;
            }

            GameObject prefab = ContractAssetLoader.SeraphimPrefab;
            if (prefab == null)
                return;

            float scale = SeraphimEnemyAI.ResolveVisualScale();
            Vector3 start = ResolveSeraphimRiseStart(scale);
            // #1336: the Phase 3 pre-warm's body, built or not, stands in for the instantiate.
            SeraphimPrewarmStage prewarmed = SeraphimPrewarm.Consume();
            GameObject obj = _dormantSeraphimObject;
            _dormantSeraphimObject = null;
            _dormantSeraphim = null;
            timing.UsedDormant = obj != null;
            try
            {
                long stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (timing.UsedDormant)
                {
                    obj.transform.SetPositionAndRotation(start, _ritualRotation);
                }
                else
                {
                    // Instantiated here rather than through RoundManager.SpawnEnemyGameObject (which
                    // spawns inside the call) so scale, rise position and init are set before Spawn:
                    // NGO's spawn snapshot then hands every client the body already at size, and the
                    // prefab carries no NetworkTransform to override it.
                    obj = UnityEngine.Object.Instantiate(prefab, start, _ritualRotation);
                }
                obj.name = SeraphimObjectName;
                obj.transform.localScale = Vector3.one * scale;
                // The pre-warmed body's Awake and OnEnable run here, before InitializeServer, as an
                // instantiated body's ran inside Instantiate.
                if (timing.UsedDormant)
                    obj.SetActive(true);

                var seraphim = obj.GetComponent<SeraphimEnemyAI>();
                if (seraphim == null)
                    seraphim = obj.AddComponent<SeraphimEnemyAI>();

                if (seraphim.enemyType == null && ContractAssetLoader.SeraphimEnemyType != null)
                    seraphim.enemyType = ContractAssetLoader.SeraphimEnemyType;
                if (seraphim.agent == null)
                    seraphim.agent = obj.GetComponent<NavMeshAgent>();
                if (seraphim.creatureAnimator == null)
                    seraphim.creatureAnimator = obj.GetComponentInChildren<Animator>(true);
                timing.CreateMilliseconds = TakeSummonStepMilliseconds(ref stepStart);

                seraphim.InitializeServer(_ritualPoint, _ritualRotation);
                _spawnedSeraphim = seraphim;
                timing.InitMilliseconds = TakeSummonStepMilliseconds(ref stepStart);

                RegisterSpawnedObject(obj);
                NetworkObject networkObject = obj.GetComponent<NetworkObject>();
                if (IsServer() && networkObject != null && !networkObject.IsSpawned)
                    networkObject.Spawn(destroyWithScene: true);
                RegisterSpawnedEnemy(seraphim);
                timing.SpawnMilliseconds = TakeSummonStepMilliseconds(ref stepStart);

                seraphim.SyncInitialState();
                timing.SyncMilliseconds = TakeSummonStepMilliseconds(ref stepStart);
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Spawned Seraphim enemy at {start}; ritualPoint={_ritualPoint}; scale={scale}; prewarm={prewarmed}.");
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Cult] Seraphim summon failed after ceremony completion: {e}");
                if (obj != null)
                {
                    try
                    {
                        UnityEngine.Object.Destroy(obj);
                    }
                    catch
                    {
                    }
                }
            }
        }

        private const string SeraphimObjectName = "TheCongregation_Seraphim_Ophanim";

        // #1336: Phase 3 builds the Seraphim one stage per host frame - an inactive, unspawned body
        // and this peer's rise effects - so the summon frame only activates and spawns it. Every
        // teardown discards it; a summon without it instantiates as before.
        private static readonly SeraphimSummonPrewarm SeraphimPrewarm = new SeraphimSummonPrewarm();
        private static GameObject _dormantSeraphimObject;
        private static SeraphimEnemyAI _dormantSeraphim;

        /// <summary>Where the summon frame went (#1336), reported with the slow-summon warning.</summary>
        private struct SeraphimSummonTiming
        {
            internal bool UsedDormant;
            internal double CreateMilliseconds;
            internal double InitMilliseconds;
            internal double SpawnMilliseconds;
            internal double SyncMilliseconds;
        }

        private static Vector3 ResolveSeraphimRiseStart(float scale)
        {
            return _ritualPoint - Vector3.up * Mathf.Max(7f, scale * 1.05f);
        }

        private static double TakeSummonStepMilliseconds(ref long stepStart)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double milliseconds = (now - stepStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            stepStart = now;
            return milliseconds;
        }

        /// <summary>Host, once per frame from UpdateRuntime: runs one pre-warm stage, and drops the
        /// pre-warm once the ceremony has left Phase 3 without a summon (a stare inside Phase 3
        /// keeps it).</summary>
        private static void PumpSeraphimPrewarm()
        {
            if (!SeraphimPrewarm.IsBegun)
                return;
            if (!IsSeraphimPrewarmPhase())
            {
                DiscardSeraphimPrewarm("ceremony left Phase 3 without a summon");
                return;
            }
            if (!SeraphimPrewarm.IsPending)
                return;

            long stageStart = System.Diagnostics.Stopwatch.GetTimestamp();
            SeraphimPrewarmStage stage = SeraphimPrewarm.NextStage();
            bool kept;
            try
            {
                kept = RunSeraphimPrewarmStage(stage);
            }
            catch (Exception e)
            {
                kept = false;
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Cult] Seraphim prewarm stage {stage} failed; the summon instantiates instead: {e}");
            }

            MoonEscalationState.RecordRuntimeStep("Congregation.SeraphimPrewarm", stageStart, subStep: true);
            double stageMilliseconds = TakeSummonStepMilliseconds(ref stageStart);
            if (stageMilliseconds >= 10.0)
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Timing] Seraphim prewarm stage {stage} took {stageMilliseconds:0.00}ms");
            if (!kept)
                DiscardSeraphimPrewarm("prewarm stage failed");
        }

        private static bool IsSeraphimPrewarmPhase()
        {
            CultistRitualPhase phase = _phase == CultistRitualPhase.Stare ? _pausedRitualPhase : _phase;
            return _active && !_complete && !_ruined && phase == CultistRitualPhase.Phase3AllPray;
        }

        private static bool RunSeraphimPrewarmStage(SeraphimPrewarmStage stage)
        {
            switch (stage)
            {
                case SeraphimPrewarmStage.Instantiate:
                {
                    // One body per ceremony, however often Phase 3 is re-entered.
                    if (_dormantSeraphimObject != null)
                        return true;

                    GameObject prefab = ContractAssetLoader.SeraphimPrefab;
                    if (prefab == null)
                        return false;

                    Vector3 start = ResolveSeraphimRiseStart(SeraphimEnemyAI.ResolveVisualScale());
                    _dormantSeraphimObject = SeraphimEnemyAI.InstantiateInactive(prefab, start, _ritualRotation);
                    _dormantSeraphimObject.name = SeraphimObjectName;
                    _dormantSeraphim = _dormantSeraphimObject.GetComponent<SeraphimEnemyAI>();
                    if (_dormantSeraphim == null)
                        _dormantSeraphim = _dormantSeraphimObject.AddComponent<SeraphimEnemyAI>();
                    return true;
                }
                case SeraphimPrewarmStage.Build:
                    if (_dormantSeraphim == null)
                        return false;
                    _dormantSeraphim.PrepareDormantServer();
                    return true;
                case SeraphimPrewarmStage.Effects:
                    SeraphimEnemyAI.PrewarmRiseEffects(_ritualPoint, SeraphimEnemyAI.ResolveVisualScale(), SeraphimEnemyAI.ResolveRiseDuration());
                    return true;
                default:
                    return true;
            }
        }

        /// <summary>Drops the pre-warm: the never-activated body is destroyed - no Awake ran, so no
        /// OnDestroy runs and NGO never sees it - with this peer's pooled rise effects. Idempotent,
        /// and silent when nothing was pre-warmed.</summary>
        private static void DiscardSeraphimPrewarm(string reason)
        {
            bool hadPrewarm = SeraphimPrewarm.IsBegun || _dormantSeraphimObject != null;
            SeraphimPrewarm.Abort();
            if (_dormantSeraphimObject != null)
                UnityEngine.Object.Destroy(_dormantSeraphimObject);
            _dormantSeraphimObject = null;
            _dormantSeraphim = null;
            SeraphimEnemyAI.DiscardPrewarmedRiseEffects();
            if (hadPrewarm)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Seraphim prewarm discarded ({reason}).");
        }

        private static void BeginSeraphimCultistCleanup()
        {
            _seraphimCultistCleanupActive = false;
            _seraphimWhiteCultistsCleared = false;
            _seraphimFleeReleased = false;
            if (!ContractsBootstrap.CultSeraphimCullCultistsOnSpawn.Value)
                return;

            bool hasLivingCultist = false;
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist != null && !cultist.isEnemyDead)
                {
                    hasLivingCultist = true;
                }
            }

            if (!hasLivingCultist)
                return;

            _seraphimCultistCleanupActive = true;
        }

        internal static bool TryGetNextSeraphimCultistTarget(out CongregantAI cultist)
        {
            cultist = null;
            if (!_seraphimCultistCleanupActive || !ContractsBootstrap.CultSeraphimCullCultistsOnSpawn.Value)
                return false;

            PruneCultists();
            CongregantAI whiteCultist = FindLivingWhiteCultist();
            if (!_seraphimWhiteCultistsCleared)
            {
                if (whiteCultist != null)
                {
                    cultist = whiteCultist;
                    return true;
                }

                _seraphimWhiteCultistsCleared = true;
                ReleaseSeraphimFleeingCultists();
            }

            if (!_seraphimFleeReleased)
                ReleaseSeraphimFleeingCultists();
            else if (_fleeReleaseCursor < PendingFleeReleases.Count)
                DrainFleeReleases();
            else
                RetrySeraphimFleeingCultists();

            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI candidate = Cultists[i];
                if (candidate == null || candidate.isEnemyDead)
                    continue;

                cultist = candidate;
                return true;
            }

            _seraphimCultistCleanupActive = false;
            return false;
        }

        private static CongregantAI FindLivingWhiteCultist()
        {
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist != null && !cultist.isEnemyDead && cultist.IsWhiteCultist)
                    return cultist;
            }

            return null;
        }

        // WP-A5: the release used to hand every surviving cultist a flee order in one frame, and each
        // CongregantAI.PickFleeDestination costs up to ten NavMesh.SamplePosition plus
        // NavMesh.CalculatePath pairs. The release is not required to be simultaneous - the cultists
        // are reacting to the Seraphim killing the white cultist and each one visibly startles on its
        // own beat - so the orders are handed out a couple per frame from the drain below. The order
        // of release and the per-cultist direction fan are unchanged.
        private const int FleeReleasePerFrame = 2;
        private static readonly List<CongregantAI> PendingFleeReleases = new List<CongregantAI>();
        private static int _fleeReleaseCursor;
        private static int _fleeReleaseCount;
        private static int _lastFleeDrainFrame = -1;
        private static int _fleeRetryCursor;

        private static void ResetFleeReleaseQueue()
        {
            PendingFleeReleases.Clear();
            _fleeReleaseCursor = 0;
            _fleeReleaseCount = 0;
            _lastFleeDrainFrame = -1;
            _fleeRetryCursor = 0;
        }

        private static void ReleaseSeraphimFleeingCultists()
        {
            if (_seraphimFleeReleased)
                return;

            _seraphimFleeReleased = true;
            ResetFleeReleaseQueue();
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist != null && !cultist.isEnemyDead && !cultist.IsWhiteCultist)
                    PendingFleeReleases.Add(cultist);
            }

            if (PendingFleeReleases.Count == 0)
                return;

            _fleeReleaseCount = PendingFleeReleases.Count;
            DrainFleeReleases();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Seraphim killed the white cultist; releasing {_fleeReleaseCount} cultists to flee in separate directions, {FleeReleasePerFrame} per frame.");
        }

        /// <summary>Hands out at most <see cref="FleeReleasePerFrame"/> flee orders. Called from the
        /// server runtime tick and from the release itself, so the first pair still reacts on the
        /// frame the white cultist dies.</summary>
        private static void DrainFleeReleases()
        {
            if (_fleeReleaseCursor >= PendingFleeReleases.Count)
                return;
            // One pair per frame: the runtime tick and the Seraphim's target query can both reach here.
            if (_lastFleeDrainFrame == Time.frameCount)
                return;

            _lastFleeDrainFrame = Time.frameCount;
            long releaseStart = MoonEscalationState.RuntimeStepTimestamp();
            int released = 0;
            while (_fleeReleaseCursor < PendingFleeReleases.Count && released < FleeReleasePerFrame)
            {
                int index = _fleeReleaseCursor++;
                CongregantAI cultist = PendingFleeReleases[index];
                if (cultist == null || cultist.isEnemyDead)
                    continue;

                Vector3 direction = ResolveSeraphimFleeDirection(cultist, index, Mathf.Max(1, _fleeReleaseCount));
                cultist.BeginFleeServer(_ritualPoint, direction);
                released++;
            }

            if (released > 0)
                MoonEscalationState.RecordRuntimeStep("Congregation.CultistFleeRelease", releaseStart, subStep: true);

            if (_fleeReleaseCursor >= PendingFleeReleases.Count)
                PendingFleeReleases.Clear();
        }

        private static void RetrySeraphimFleeingCultists()
        {
            // Still bounded per pass: the retry re-issues orders for cultists whose first order did
            // not take, and each one costs the same navmesh work as the initial release. The cursor
            // rotates instead of restarting at zero, so a cultist whose BeginFleeServer never takes
            // (permanently unreachable navmesh, say) consumes one slot per sweep rather than the
            // whole per-pass budget forever, and every other cultist still gets its retry.
            if (Cultists.Count == 0)
            {
                _fleeRetryCursor = 0;
                return;
            }

            int retried = 0;
            int examined = 0;
            while (retried < FleeReleasePerFrame && examined < Cultists.Count)
            {
                if (_fleeRetryCursor >= Cultists.Count)
                    _fleeRetryCursor = 0;

                int index = _fleeRetryCursor++;
                examined++;

                CongregantAI cultist = Cultists[index];
                if (cultist == null || cultist.isEnemyDead || cultist.IsWhiteCultist || cultist.IsSeraphimExecutionLocked || cultist.IsFleeingFromSeraphim)
                    continue;

                Vector3 direction = ResolveSeraphimFleeDirection(cultist, index, Mathf.Max(1, Cultists.Count));
                cultist.BeginFleeServer(_ritualPoint, direction);
                retried++;
            }
        }

        private static Vector3 ResolveSeraphimFleeDirection(CongregantAI cultist, int index, int count)
        {
            float angleStep = count > 0 ? 360f / count : 360f;
            float angle = index * angleStep + UnityEngine.Random.Range(-18f, 18f);
            Vector3 spread = _ritualRotation * (Quaternion.Euler(0f, angle, 0f) * Vector3.forward);
            spread.y = 0f;

            Vector3 outward = cultist != null ? (cultist.transform.position - _ritualPoint).WithCultY(0f) : Vector3.zero;
            if (outward.sqrMagnitude < 0.25f)
                outward = spread;
            if (spread.sqrMagnitude < 0.25f)
                spread = UnityEngine.Random.insideUnitSphere.WithCultY(0f);

            Vector3 blended = Vector3.Slerp(outward.normalized, spread.normalized, 0.8f).WithCultY(0f);
            if (blended.sqrMagnitude < 0.25f)
                blended = spread.WithCultY(0f);
            return blended.sqrMagnitude > 0.25f ? blended.normalized : Vector3.forward;
        }

        private static bool FormationReady()
        {
            int living = 0, settled = 0;
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist == null || cultist.isEnemyDead) continue;
                living++;
                if (cultist.HasReachedRitualSpot && !cultist.IsAggroed) settled++;
            }
            return CongregationPlacementRules.Ready(living, settled, PendingCultistSpawns.Count != 0,
                _drummer == null || _drummer.HasReachedRitualSpot);
        }

        internal static bool CanUseAlternateSlot(CongregantAI actor, Vector3 slot)
        {
            if (!CongregationPlacementRules.Separated(slot, _drumPosition)
                || !CongregationPlacementRules.Separated(slot, _ritualPoint)
                || NavMesh.Raycast(slot, _ritualPoint, out _, NavMesh.AllAreas))
                return false;
            foreach (var other in Cultists)
                if (other != null && other != actor && !other.isEnemyDead
                    && !CongregationPlacementRules.Separated(slot, other.RitualSlot))
                    return false;
            return true;
        }

        private static void LogArrivalShortfall()
        {
            var seen = new bool[PendingRoles.Count];
            var line = new System.Text.StringBuilder();
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist == null)
                    continue;
                bool missing = cultist.TryGetArrivalShortfall(out int index, out float spotDistance, out string reason);
                if (index >= 0 && index < seen.Length)
                    seen[index] = true;
                if (missing)
                {
                    line.Append(line.Length > 0 ? ", " : string.Empty).Append('#').Append(index).Append(' ').Append(cultist.Role)
                        .Append(" (").Append(spotDistance.ToString("0.0")).Append(" m, ").Append(reason).Append(')');
                }
            }

            for (int index = 0; index < seen.Length; index++)
            {
                if (!seen[index])
                    line.Append(line.Length > 0 ? ", " : string.Empty).Append('#').Append(index).Append(' ').Append(PendingRoles[index]).Append(" (dead)");
            }

            if (line.Length > 0)
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Arrival timeout ({_arrivalTimeoutSeconds:0} s) dispersed the group. Missing from formation: {line}.");
        }

        private static void RuinCeremony(string reason)
        {
            _ruined = true;
            _active = false;
            PendingCultistSpawns.Clear();
            _phase = CultistRitualPhase.Ruined;
            StopDrummerServer();
            ClearGlancesServer();
            // A10-F3: disperse surviving congregants on a ruined ritual instead of leaving them
            // frozen around the extinguished fire.
            if (IsServer())
            {
                PruneCultists();
                for (int i = 0; i < Cultists.Count; i++)
                {
                    CongregantAI cultist = Cultists[i];
                    if (cultist == null || cultist.isEnemyDead)
                        continue;

                    Vector3 away = cultist.transform.position - _ritualPoint;
                    away.y = 0f;
                    if (away.sqrMagnitude < 0.25f)
                        away = cultist.transform.forward;
                    cultist.BeginFleeServer(_ritualPoint, away);
                }
            }
            SendStateToAll();
            // B6-F24: fade ceremony audio smoothly over 1.25 s on ruin instead of hard-cutting in 1 frame.
            BeginCeremonyAudioFadeOut(CeremonyRuinFadeSeconds);
            DestroyLocalFire();
            DiscardSeraphimPrewarm("ceremony ruined");
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts.Cult] Ceremony ruined: {reason}.");
        }

        // ---- #1702 S10b perception ---------------------------------------------------------------
        // Server, refreshed once per think tick: the eligible players, their camera points and their
        // held beams, shared by the alarm pass and the glance pass, plus the glance pass's
        // per-congregant distance, yaw and candidate flag for each of them. The arrays grow to the
        // player count once and are never shrunk; round reset drops the player references.
        private static PlayerControllerB[] _perceptionPlayers = Array.Empty<PlayerControllerB>();
        private static Vector3[] _perceptionCameraPoints = Array.Empty<Vector3>();
        private static HeldFlashlightBeam[] _perceptionBeams = Array.Empty<HeldFlashlightBeam>();
        private static bool[] _perceptionHasBeam = Array.Empty<bool>();
        private static float[] _glanceDistances = Array.Empty<float>();
        private static float[] _glanceYaws = Array.Empty<float>();
        private static bool[] _glanceCandidates = Array.Empty<bool>();
        private static int _perceptionPlayerCount;

        private static void ResetPerceptionScratch()
        {
            Array.Clear(_perceptionPlayers, 0, _perceptionPlayers.Length);
            Array.Clear(_perceptionHasBeam, 0, _perceptionHasBeam.Length);
            _perceptionPlayerCount = 0;
        }

        /// <summary>Server: snapshots the eligible players (<see cref="IsDetectablePlayer"/>), their
        /// camera points and, when <paramref name="resolveBeams"/>, each one's held beam.</summary>
        private static void RefreshPerceptionPlayers(bool resolveBeams)
        {
            _perceptionPlayerCount = 0;
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return;

            if (_perceptionPlayers.Length < players.Length)
            {
                _perceptionPlayers = new PlayerControllerB[players.Length];
                _perceptionCameraPoints = new Vector3[players.Length];
                _perceptionBeams = new HeldFlashlightBeam[players.Length];
                _perceptionHasBeam = new bool[players.Length];
                _glanceDistances = new float[players.Length];
                _glanceYaws = new float[players.Length];
                _glanceCandidates = new bool[players.Length];
            }

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (!IsDetectablePlayer(player))
                    continue;

                int slot = _perceptionPlayerCount++;
                _perceptionPlayers[slot] = player;
                _perceptionCameraPoints[slot] = CongregantAI.GetPlayerAimPoint(player);
                _perceptionHasBeam[slot] = resolveBeams
                    && FlashlightBeamAwareness.TryGetActiveHeldBeam(player, out _perceptionBeams[slot]);
            }
        }

        /// <summary>Server, one pass over the snapshot's players by living congregant: the first pair
        /// with an alarm cause, decided by <see cref="CongregantPerception.EvaluatePair"/> (sight,
        /// held light, sound) with <see cref="CongregantProbe"/> answering the line and hearing
        /// questions.</summary>
        private static bool TryDetectPlayer(out CongregantAI source, out PlayerControllerB detected, out CongregationAlarmCause cause)
        {
            source = null;
            detected = null;
            cause = CongregationAlarmCause.None;
            if (_perceptionPlayerCount == 0)
                return false;

            float closeRadius = Mathf.Max(0.5f, ContractsBootstrap.CultEscalationCloseDetectionRadius.Value);
            float soundRadius = Mathf.Max(closeRadius, ContractsBootstrap.CultEscalationSoundDetectionRadius.Value);

            for (int p = 0; p < _perceptionPlayerCount; p++)
            {
                PlayerControllerB player = _perceptionPlayers[p];
                PerceptionVector camera = FlashlightBeamAwareness.ToPerception(_perceptionCameraPoints[p]);
                bool hasBeam = _perceptionHasBeam[p];
                HeldFlashlightBeam beam = _perceptionBeams[p];
                PerceptionVector beamOrigin = FlashlightBeamAwareness.ToPerception(beam.Origin);
                PerceptionVector beamDirection = FlashlightBeamAwareness.ToPerception(beam.Direction);

                for (int i = 0; i < Cultists.Count; i++)
                {
                    CongregantAI cultist = Cultists[i];
                    if (cultist == null || cultist.isEnemyDead)
                        continue;

                    Transform root = cultist.transform;
                    var pair = new CongregantPerceptionPair(
                        FlashlightBeamAwareness.ToPerception(cultist.PerceptionHeadPoint),
                        FlashlightBeamAwareness.ToPerception(cultist.PerceptionChestPoint),
                        FlashlightBeamAwareness.ToPerception(cultist.PerceptionForward),
                        camera,
                        Vector3.Distance(root.position, player.transform.position),
                        closeRadius,
                        soundRadius,
                        hasBeam,
                        beamOrigin,
                        beamDirection,
                        beam.Range,
                        beam.HalfAngleDegrees);
                    var probe = new CongregantProbe(root, player, soundRadius);
                    CongregationAlarmCause pairCause = CongregantPerception.EvaluatePair(in pair, ref probe);
                    if (pairCause == CongregationAlarmCause.None)
                        continue;

                    source = cultist;
                    detected = player;
                    cause = pairCause;
                    return true;
                }
            }

            return false;
        }

        /// <summary>The engine half of <see cref="CongregantPerception.EvaluatePair"/> for one
        /// congregant/player pair: vanilla's two-way line test with the congregant's own colliders
        /// ignored, and the unchanged <see cref="PlayerIsMakingDetectableSound"/>.</summary>
        private readonly struct CongregantProbe : ICongregantPerceptionProbe
        {
            private readonly Transform _root;
            private readonly PlayerControllerB _player;
            private readonly float _soundRadius;

            internal CongregantProbe(Transform root, PlayerControllerB player, float soundRadius)
            {
                _root = root;
                _player = player;
                _soundRadius = soundRadius;
            }

            public bool IsLineClear(PerceptionVector from, PerceptionVector to) =>
                FlashlightBeamAwareness.IsLineClear(FlashlightBeamAwareness.ToVector3(from), FlashlightBeamAwareness.ToVector3(to), _root);

            public bool Hears(float rootDistance) => PlayerIsMakingDetectableSound(_player, rootDistance, _soundRadius);
        }

        /// <summary>Server, every ritual-phase think tick: each living congregant that may glance
        /// (<see cref="CongregantAI.CanGlanceServer"/>) keeps its current player while that one is
        /// still within the glance radius and yaw with a clear line from its head, else follows the
        /// nearest such player (<see cref="CongregantPerception.SelectGlanceTarget"/>, lines tested
        /// lazily). No such player clears the glance.</summary>
        private static void UpdateGlancesServer()
        {
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist == null || cultist.isEnemyDead)
                    continue;
                if (!cultist.CanGlanceServer)
                {
                    cultist.SetGlanceServer(null, 0);
                    continue;
                }

                Vector3 rootPosition = cultist.transform.position;
                PerceptionVector forward = FlashlightBeamAwareness.ToPerception(cultist.PerceptionForward);
                for (int p = 0; p < _perceptionPlayerCount; p++)
                {
                    Vector3 toCamera = _perceptionCameraPoints[p] - rootPosition;
                    float distance = Mathf.Sqrt(toCamera.x * toCamera.x + toCamera.z * toCamera.z);
                    float yaw = CongregantPerception.SignedYawDegrees(forward, FlashlightBeamAwareness.ToPerception(toCamera));
                    _glanceDistances[p] = distance;
                    _glanceYaws[p] = yaw;
                    _glanceCandidates[p] = CongregantPerception.IsGlanceCandidate(distance, yaw);
                }

                var probe = new GlanceProbe(cultist.PerceptionHeadPoint, cultist.transform, cultist.GlancePlayerServer);
                int chosen = CongregantPerception.SelectGlanceTarget(ref probe);
                if (chosen < 0)
                {
                    cultist.SetGlanceServer(null, 0);
                    continue;
                }

                cultist.SetGlanceServer(_perceptionPlayers[chosen], CongregantPerception.QuantizeGlance(_glanceYaws[chosen], cultist.GlanceStepServer));
            }
        }

        /// <summary>The engine half of <see cref="CongregantPerception.SelectGlanceTarget"/> for one
        /// congregant: the snapshot players with this tick's glance scratch, and vanilla's two-way
        /// line test from its head with its own colliders ignored.</summary>
        private readonly struct GlanceProbe : ICongregantGlanceProbe
        {
            private readonly Vector3 _head;
            private readonly Transform _root;
            private readonly PlayerControllerB _current;

            internal GlanceProbe(Vector3 head, Transform root, PlayerControllerB current)
            {
                _head = head;
                _root = root;
                _current = current;
            }

            public int Count => _perceptionPlayerCount;
            public bool IsCandidate(int index) => _glanceCandidates[index];
            public float Distance(int index) => _glanceDistances[index];
            public ulong ClientId(int index) => _perceptionPlayers[index].playerClientId;
            public bool IsCurrent(int index) => _current != null && _perceptionPlayers[index] == _current;
            public bool IsLineClear(int index) =>
                FlashlightBeamAwareness.IsLineClear(_head, _perceptionCameraPoints[index], _root);
        }

        /// <summary>Server: ends every living congregant's glance (ruin, departure reset).</summary>
        private static void ClearGlancesServer()
        {
            if (!IsServer())
                return;
            for (int i = 0; i < Cultists.Count; i++)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist != null && !cultist.isEnemyDead)
                    cultist.SetGlanceServer(null, 0);
            }
        }

        private static bool PlayerIsMakingDetectableSound(PlayerControllerB player, float distance, float soundRadius)
        {
            if (player == null)
                return false;

            if (PlayerIsSpeaking(player))
                return true;

            float speed = GetPlayerHorizontalSpeed(player);
            if (speed < 0.55f)
                return false;

            if (player.isCrouching)
                return distance <= Mathf.Min(soundRadius, soundRadius * 0.45f) && speed > 1.25f;

            if (player.isSprinting || speed > 4.8f)
                return true;

            return speed > 1.0f;
        }

        private static float GetPlayerHorizontalSpeed(PlayerControllerB player)
        {
            if (player == null)
                return 0f;

            // A10-F2: CharacterController.velocity is only populated for the local owner; on the
            // host, remote clients have velocity == 0 because they are transform-interpolated, so
            // measure horizontal speed from position deltas over elapsed sample time for remotes.
            if (player.IsOwner && player.thisController != null)
            {
                Vector3 velocity = player.thisController.velocity;
                velocity.y = 0f;
                return velocity.magnitude;
            }

            ulong id = player.actualClientId;
            Vector3 current = player.transform.position;
            float now = Time.time;
            if (!LastPlayerPositions.TryGetValue(id, out PlayerPositionSample previous))
            {
                LastPlayerPositions[id] = new PlayerPositionSample { Position = current, Time = now };
                return 0f;
            }

            float elapsed = now - previous.Time;
            LastPlayerPositions[id] = new PlayerPositionSample { Position = current, Time = now };
            if (elapsed < 0.005f || elapsed > 2.0f)
                return 0f;

            Vector3 delta = current - previous.Position;
            delta.y = 0f;
            return delta.magnitude / elapsed;
        }

        private static bool PlayerIsSpeaking(PlayerControllerB player)
        {
            if (player == null)
                return false;

            try
            {
                if (!_voicePlayerStateFieldResolved)
                {
                    _voicePlayerStateField = typeof(PlayerControllerB).GetField(
                        "voicePlayerState",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    _voicePlayerStateFieldResolved = true;
                }
                object state = _voicePlayerStateField?.GetValue(player);
                if (state == null)
                    return false;

                Type type = state.GetType();
                if (!VoiceSpeakingAccessors.TryGetValue(type, out Func<object, bool> accessor))
                {
                    accessor = ResolveVoiceSpeakingAccessor(type);
                    VoiceSpeakingAccessors[type] = accessor;
                }
                return accessor != null && accessor(state);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Resolves the voice state's speaking flag once per concrete state type (the
        /// detection tick used to run the member lookup, and allocate its name array, per player per
        /// tick). Same accessor shape as <c>BlacksiteSoldierAI.ResolveVoiceSpeakingAccessor</c>: a
        /// compiled expression, falling back to a reflection read when compilation throws.</summary>
        private static Func<object, bool> ResolveVoiceSpeakingAccessor(Type stateType)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            PropertyInfo property = null;
            FieldInfo field = null;
            for (int i = 0; i < VoiceSpeakingMemberNames.Length; i++)
            {
                string memberName = VoiceSpeakingMemberNames[i];
                property = stateType.GetProperty(memberName, flags);
                if (property != null && property.PropertyType == typeof(bool) && property.GetIndexParameters().Length == 0)
                    break;
                property = null;

                field = stateType.GetField(memberName, flags);
                if (field != null && field.FieldType == typeof(bool))
                    break;
                field = null;
            }

            if (property == null && field == null)
                return null;

            try
            {
                var state = System.Linq.Expressions.Expression.Parameter(typeof(object), "state");
                var typedState = System.Linq.Expressions.Expression.Convert(state, stateType);
                System.Linq.Expressions.Expression read = property != null
                    ? System.Linq.Expressions.Expression.Property(typedState, property)
                    : System.Linq.Expressions.Expression.Field(typedState, field);
                return System.Linq.Expressions.Expression
                    .Lambda<Func<object, bool>>(read, state)
                    .Compile();
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogDebug(
                    $"[MoonContracts.Cult] Voice speaking accessor compile failed for {stateType.FullName}, using reflection: {e.Message}");
                if (property != null)
                    return s => (bool)property.GetValue(s);
                return s => (bool)field.GetValue(s);
            }
        }

        private static PlayerControllerB ResolveDetectedPlayer()
        {
            if (IsDetectablePlayer(_detectedPlayer))
                return _detectedPlayer;

            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null)
                return null;

            foreach (PlayerControllerB player in players)
            {
                if (player != null && player.actualClientId == _detectedClientId && IsDetectablePlayer(player))
                    return player;
            }

            foreach (PlayerControllerB player in players)
            {
                if (IsDetectablePlayer(player))
                    return player;
            }

            return null;
        }

        /// <summary>Server: the field half of vanilla EnemyAI.PlayerIsTargetable for an outdoor
        /// enemy with cannotBeInShip (no EnemyAI instance here), plus the host's mob-ignore switch.</summary>
        private static bool IsDetectablePlayer(PlayerControllerB player)
        {
            return player != null
                && player.isPlayerControlled
                && !player.isPlayerDead
                && !player.isInsideFactory
                && !player.isInHangarShipRoom
                && player.inAnimationWithEnemy == null
                && !MobIgnoreBridge.IsIgnored(player);
        }

        // ---- Sliced ritual placement job (WP-A5) -------------------------------------------------
        // The trigger frame used to run the whole search: every outside AI node through
        // NavMesh.SamplePosition with an O(n^2) dedupe, 56 radial samples with the same dedupe, then
        // nine footprint samples plus an allocating OverlapSphere and a lower-cased collider name per
        // surviving candidate, with a LogDebug interpolation per rejection. 41.71ms in one frame.
        // The work is unchanged in kind; it is now spread over frames under a millisecond budget,
        // the dedupe is a spatial hash, the overlap query is non-allocating, collider names are
        // compared without allocating, and the per-rejection log is one summary line.
        private const double RitualPlacementSliceBudgetMilliseconds = 2.0;
        private const float RitualCandidateCellSize = 8f;
        private const int RitualRadialSteps = 14;
        private static readonly float[] RitualRadialRadii = { 42f, 55f, 68f, 82f };
        private static readonly List<CultistRole> PendingRoles = new List<CultistRole>();
        private static readonly List<Vector3> PlacementCandidates = new List<Vector3>();
        private static readonly Dictionary<long, List<int>> PlacementGrid = new Dictionary<long, List<int>>();
        private static readonly Collider[] RitualClearanceBuffer = new Collider[512];
        private static bool _ritualClearanceOverflowLogged;
        private static bool _placementJobActive;
        private static int _placementStage;
        private static GameObject[] _placementNodes;
        private static int _placementNodeCursor;
        private static int _placementRadialCursor;
        private static int _placementScoreCursor;
        private static int _placementRejections;
        private static string _placementLastBlocker = "none";
        private static Vector3 _placementShip;
        private static Vector3 _placementMain;
        // #1702 D2: the reachability proof's two ends, snapped onto the NavMesh: the ground outside
        // the ship door and the main entrance. A site is ranked only with a complete path from both.
        private const float NavAnchorSampleRadius = 6f;
        private static Vector3 _placementShipNav;
        private static Vector3 _placementMainNav;
        // #1702 D5: the flood plane projected past the ceremony; -infinity off a flooded moon.
        private static float _placementFloodPlane = float.NegativeInfinity;
        // #1702 D2/D3: the best path-proven sites by score, RitualRankedSiteSpacing apart; the site
        // plan walks them in order.
        private const int RitualRankedSiteCount = 3;
        private const int RitualMaxSiteAttempts = 3;
        private const float RitualRankedSiteSpacing = 12f;
        private static readonly Vector3[] RankedSites = new Vector3[RitualRankedSiteCount];
        private static readonly float[] RankedSiteScores = new float[RitualRankedSiteCount];
        private static int _rankedSiteCount;
        private static int _siteAttempts;
        private static string _sitePlanFailures;
        private static SitePlan _sitePlan;
        private static IEnumerator _sitePlanJob;
        private static long _planSliceStart;
        private static float _placementBaseAngle;

        /// <summary>Drops the sweep, the ranked sites and any site plan in flight. Runs at round
        /// reset, on a skip and once a plan commits.</summary>
        private static void ResetRitualPlacementJob()
        {
            ClearPlacementSearch();
            _rankedSiteCount = 0;
            _siteAttempts = 0;
            _sitePlanFailures = null;
            (_sitePlanJob as IDisposable)?.Dispose();
            _sitePlanJob = null;
            _sitePlan = null;
        }

        /// <summary>Clears the sweep's working state; the ranked sites survive it for the plan.</summary>
        private static void ClearPlacementSearch()
        {
            _placementJobActive = false;
            _placementStage = 0;
            _placementNodes = null;
            _placementNodeCursor = 0;
            _placementRadialCursor = 0;
            _placementScoreCursor = 0;
            _placementRejections = 0;
            _placementLastBlocker = "none";
            PlacementCandidates.Clear();
            PlacementGrid.Clear();
        }

        /// <summary>False, with the reason, when either reachability anchor has no NavMesh near it
        /// (#1702 D2); the round is then skipped.</summary>
        private static bool BeginRitualPlacementJob(out string failure)
        {
            ResetRitualPlacementJob();
            if (_spawnPath == null)
                _spawnPath = new NavMeshPath();
            _placementShip = StartOfRound.Instance?.elevatorTransform != null
                ? StartOfRound.Instance.elevatorTransform.position
                : Vector3.zero;
            _placementMain = FindOutsideMainEntrancePosition();
            if (!TryResolveShipNavAnchor(out _placementShipNav))
            {
                failure = $"no NavMesh within {NavAnchorSampleRadius:0} m of the ship's outside door";
                return false;
            }

            if (!TrySampleNavMesh(_placementMain, NavAnchorSampleRadius, out _placementMainNav))
            {
                failure = $"no NavMesh within {NavAnchorSampleRadius:0} m of the main entrance at {_placementMain}";
                return false;
            }

            _placementFloodPlane = ProjectedFloodPlane();
            _placementJobActive = true;

            _placementNodes = RoundManager.Instance?.outsideAINodes;
            if (_placementNodes == null || _placementNodes.Length == 0)
                _placementNodes = GameObject.FindGameObjectsWithTag("OutsideAINode");

            Vector3 baseDirection = (_placementShip - _placementMain).WithCultY(0f);
            if (baseDirection.sqrMagnitude < 4f)
                baseDirection = Vector3.forward;
            baseDirection.Normalize();
            _placementBaseAngle = Mathf.Atan2(baseDirection.z, baseDirection.x);
            failure = null;
            return true;
        }

        /// <summary>#1702 D2: vanilla's own outside-node-to-ship path test (GiantKiwiAI) ends at
        /// <c>outsideDoorPosition</c>, so the ship end of the proof is that point, snapped. The
        /// outside respawn point and the ship itself stand in when it is missing.</summary>
        private static bool TryResolveShipNavAnchor(out Vector3 anchor)
        {
            anchor = Vector3.zero;
            StartOfRound start = StartOfRound.Instance;
            if (start == null)
                return false;
            Transform door = start.outsideDoorPosition != null ? start.outsideDoorPosition
                : start.outsideShipSpawnPosition != null ? start.outsideShipSpawnPosition
                : start.elevatorTransform;
            return door != null && TrySampleNavMesh(door.position, NavAnchorSampleRadius, out anchor);
        }

        // #1702 D5: on a flooded moon a site the water reaches before the ceremony can end is
        // dropped. The plane is BlacksiteHazardPolicy's transcription of vanilla FloodWeather
        // (read-only), projected past the longest arrival timeout plus a five-minute ceremony.
        private const float FloodProjectionSeconds = CongregationProgress.MaxArrivalTimeoutSeconds + 300f;

        private static float ProjectedFloodPlane()
        {
            TimeOfDay time = TimeOfDay.Instance;
            if (time == null || !IsFloodedWeather(time.currentLevelWeather))
                return float.NegativeInfinity;
            return BlacksiteRetrieval.BlacksiteHazardPolicy.FloodPlaneHeight(time.currentWeatherVariable, time.currentWeatherVariable2,
                time.globalTime + FloodProjectionSeconds * time.globalTimeSpeedMultiplier);
        }

        // A16->A10: match CongregationWeatherGate by checking WeatherRegistry's resolved weather
        // name in addition to the vanilla Flooded enum value.
        private static bool IsFloodedWeather(LevelWeatherType weather)
        {
            if (weather == LevelWeatherType.Flooded)
                return true;

            string registryName = Y4NGZCompany.Core.Compatibility.WeatherChangeAlerts.TryGetRegistryName(weather);
            return !string.IsNullOrWhiteSpace(registryName)
                && registryName.IndexOf("Flood", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Returns false while the job still owes work. When it returns true the sweep is
        /// finished and cleared; <see cref="RankedSites"/> holds what it found.</summary>
        private static bool AdvanceRitualPlacementJob()
        {
            long sliceStart = System.Diagnostics.Stopwatch.GetTimestamp();
            int radialTotal = RitualRadialRadii.Length * RitualRadialSteps;

            while (_placementStage < 3)
            {
                if (_placementStage == 0)
                {
                    int nodeCount = _placementNodes != null ? _placementNodes.Length : 0;
                    while (_placementNodeCursor < nodeCount)
                    {
                        GameObject node = _placementNodes[_placementNodeCursor++];
                        // #1702 D2: a point with no NavMesh near it is no candidate.
                        if (node != null && TrySampleNavMesh(node.transform.position, 16f, out Vector3 sampled))
                            TryAddPlacementCandidate(sampled, 6f);
                        if (RitualSliceExhausted(sliceStart))
                            return false;
                    }

                    _placementStage = 1;
                }
                else if (_placementStage == 1)
                {
                    while (_placementRadialCursor < radialTotal)
                    {
                        int index = _placementRadialCursor++;
                        float radius = RitualRadialRadii[index / RitualRadialSteps];
                        int step = index % RitualRadialSteps;
                        float angle = _placementBaseAngle + (step * (360f / RitualRadialSteps) * Mathf.Deg2Rad);
                        Vector3 offset = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * radius;
                        if (TrySampleNavMesh(_placementMain + offset, 28f, out Vector3 sampled))
                            TryAddPlacementCandidate(sampled, 7f);
                        if (RitualSliceExhausted(sliceStart))
                            return false;
                    }

                    _placementStage = 2;
                }
                else
                {
                    while (_placementScoreCursor < PlacementCandidates.Count)
                    {
                        // A candidate can cost both anchor paths; one that would overrun this
                        // frame's path budget waits for the next frame.
                        if (PathChecksLeftThisFrame() < 2)
                            return false;
                        ScoreRitualCandidate(PlacementCandidates[_placementScoreCursor++]);
                        if (RitualSliceExhausted(sliceStart))
                            return false;
                    }

                    _placementStage = 3;
                }
            }

            if (_placementRejections > 0)
            {
                ContractsBootstrap.Log?.LogDebug(
                    $"[MoonContracts.Cult] Ritual placement rejected {_placementRejections} of {PlacementCandidates.Count} candidate(s); last blocker={_placementLastBlocker}; {_rankedSiteCount} reachable site(s) ranked.");
            }

            ClearPlacementSearch();
            return true;
        }

        private static bool RitualSliceExhausted(long sliceStart)
        {
            double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - sliceStart) * 1000.0
                             / System.Diagnostics.Stopwatch.Frequency;
            return elapsed >= RitualPlacementSliceBudgetMilliseconds;
        }

        private static void ScoreRitualCandidate(Vector3 candidate)
        {
            float shipDistance = HorizontalDistance(candidate, _placementShip);
            float mainDistance = HorizontalDistance(candidate, _placementMain);
            if (shipDistance < 28f || mainDistance < 35f || mainDistance > 120f)
                return;

            if (candidate.y < _placementFloodPlane)
            {
                _placementRejections++;
                _placementLastBlocker = "projected flood";
                return;
            }

            Quaternion candidateRotation = GetRitualRotation(candidate, _placementMain, _placementShip);
            if (!HasRitualClearance(candidate, candidateRotation, out string blocker))
            {
                _placementRejections++;
                _placementLastBlocker = blocker;
                return;
            }

            const float desiredMainDistance = 62f;
            float score = 100f
                - Mathf.Abs(mainDistance - desiredMainDistance) * 1.5f
                + Mathf.Min(shipDistance, 90f) * 0.18f
                + UnityEngine.Random.Range(0f, 12f);
            // #1702 D2: only a candidate that would enter the ranked list pays for the path proofs.
            if (!CanRankSite(candidate, score))
                return;
            if (!TryMeasureBudgetedPath(_placementShipNav, candidate, out _))
            {
                _placementRejections++;
                _placementLastBlocker = "no complete path from the ship";
                return;
            }

            if (!TryMeasureBudgetedPath(_placementMainNav, candidate, out _))
            {
                _placementRejections++;
                _placementLastBlocker = "no complete path from the main entrance";
                return;
            }

            RankSite(candidate, score);
        }

        /// <summary>A candidate can enter the ranked list when no ranked site within
        /// <see cref="RitualRankedSiteSpacing"/> scores at least as well and the list has room or the
        /// candidate beats its worst entry.</summary>
        private static bool CanRankSite(Vector3 candidate, float score)
        {
            for (int i = 0; i < _rankedSiteCount; i++)
            {
                if (RankedSiteScores[i] >= score && HorizontalDistance(RankedSites[i], candidate) < RitualRankedSiteSpacing)
                    return false;
            }

            return _rankedSiteCount < RitualRankedSiteCount || score > RankedSiteScores[_rankedSiteCount - 1];
        }

        /// <summary>Inserts a path-proven site in score order, dropping the lower-scored ranked sites
        /// it stands too close to and, when the list is full, the worst one.</summary>
        private static void RankSite(Vector3 site, float score)
        {
            int kept = 0;
            for (int i = 0; i < _rankedSiteCount; i++)
            {
                if (HorizontalDistance(RankedSites[i], site) < RitualRankedSiteSpacing)
                    continue;
                RankedSites[kept] = RankedSites[i];
                RankedSiteScores[kept] = RankedSiteScores[i];
                kept++;
            }

            int at = Mathf.Min(kept, RitualRankedSiteCount - 1);
            while (at > 0 && RankedSiteScores[at - 1] < score)
            {
                RankedSites[at] = RankedSites[at - 1];
                RankedSiteScores[at] = RankedSiteScores[at - 1];
                at--;
            }

            RankedSites[at] = site;
            RankedSiteScores[at] = score;
            _rankedSiteCount = Mathf.Min(kept + 1, RitualRankedSiteCount);
        }

        /// <summary>Spatial-hash replacement for the O(n^2) "further than minDistance from every
        /// existing candidate" scan. The cell size is the largest minimum distance used, so the 3x3
        /// neighbourhood around a point always contains every candidate that could reject it.</summary>
        private static bool TryAddPlacementCandidate(Vector3 candidate, float minDistance)
        {
            int cellX = Mathf.FloorToInt(candidate.x / RitualCandidateCellSize);
            int cellZ = Mathf.FloorToInt(candidate.z / RitualCandidateCellSize);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!PlacementGrid.TryGetValue(PlacementCellKey(cellX + dx, cellZ + dz), out List<int> neighbours))
                        continue;
                    for (int i = 0; i < neighbours.Count; i++)
                    {
                        if (HorizontalDistance(PlacementCandidates[neighbours[i]], candidate) <= minDistance)
                            return false;
                    }
                }
            }

            long key = PlacementCellKey(cellX, cellZ);
            if (!PlacementGrid.TryGetValue(key, out List<int> bucket))
            {
                bucket = new List<int>(4);
                PlacementGrid[key] = bucket;
            }

            bucket.Add(PlacementCandidates.Count);
            PlacementCandidates.Add(candidate);
            return true;
        }

        private static long PlacementCellKey(int cellX, int cellZ)
        {
            return ((long)cellX << 32) ^ (uint)cellZ;
        }

        private static bool HasRitualClearance(Vector3 position, Quaternion rotation, out string blocker)
        {
            blocker = "navmesh";
            if (!HasStableRitualFootprint(position, rotation))
                return false;

            int hitCount = Physics.OverlapSphereNonAlloc(
                position + Vector3.up * 1.75f,
                6.2f,
                RitualClearanceBuffer,
                ~0,
                QueryTriggerInteraction.Ignore);
            // A full buffer means the query was truncated and a blocker may be among the hits that
            // were dropped, so the site is rejected rather than cleared on incomplete evidence.
            if (hitCount >= RitualClearanceBuffer.Length)
            {
                if (!_ritualClearanceOverflowLogged)
                {
                    _ritualClearanceOverflowLogged = true;
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.Cult] The Congregation ritual clearance overlap filled its "
                        + $"{RitualClearanceBuffer.Length}-collider buffer at {position}; the candidate is "
                        + "rejected as unverifiable. If the escalation fails to place on this moon, this is why.");
                }

                blocker = "overlap buffer full";
                return false;
            }

            for (int i = 0; i < hitCount; i++)
            {
                Collider collider = RitualClearanceBuffer[i];
                if (collider == null || collider.isTrigger || collider is TerrainCollider)
                    continue;
                Bounds bounds = collider.bounds;
                if (bounds.max.y <= position.y + 1.15f)
                    continue;

                if (ColliderNameContains(collider, "terrain", "ground", "floor"))
                    continue;

                if (ColliderNameContains(collider, "tree", "branch", "rock", "wall", "house", "facility", "entrance", "building", "fence", "pipe", "stair", "catwalk"))
                {
                    blocker = FormatColliderName(collider);
                    return false;
                }

                if (bounds.size.y > 2.5f || bounds.size.x > 4.2f || bounds.size.z > 4.2f)
                {
                    blocker = FormatColliderName(collider);
                    return false;
                }
            }

            blocker = "none";
            return true;
        }

        private static bool HasStableRitualFootprint(Vector3 position, Quaternion rotation)
        {
            Vector3[] samples =
            {
                Vector3.zero,
                new Vector3(4f, 0f, 0f),
                new Vector3(-4f, 0f, 0f),
                new Vector3(0f, 0f, 4f),
                new Vector3(0f, 0f, -4f),
                new Vector3(6f, 0f, 5f),
                new Vector3(-6f, 0f, 5f),
                new Vector3(6f, 0f, -5f),
                new Vector3(-6f, 0f, -5f),
            };

            int valid = 0;
            foreach (Vector3 sample in samples)
            {
                Vector3 world = position + rotation * sample;
                if (!NavMesh.SamplePosition(world, out NavMeshHit hit, 4.5f, NavMesh.AllAreas))
                    continue;
                if (Mathf.Abs(hit.position.y - position.y) > 1.8f)
                    continue;
                valid++;
            }

            return valid >= 7;
        }

        private struct SpawnTier
        {
            internal float Min;
            internal float Max;
            internal bool Hidden;

            internal SpawnTier(float min, float max, bool hidden)
            {
                Min = min;
                Max = max;
                Hidden = hidden;
            }
        }

        // #845 D far spawn tiers, now for the congregation's one approach node (#1702 D4): far and
        // hidden first, then relax visibility, then 30-60 m (hidden first). The old 17-30 m ring
        // fallback is gone: a site with no approach node fails its plan.
        private static readonly SpawnTier[] SpawnTiers =
        {
            new SpawnTier(FarSpawnMinDistance, FarSpawnMaxDistance, true),
            new SpawnTier(FarSpawnMinDistance, FarSpawnMaxDistance, false),
            new SpawnTier(NearSpawnMinDistance, FarSpawnMinDistance, true),
            new SpawnTier(NearSpawnMinDistance, FarSpawnMinDistance, false),
        };

        // Created by BeginRitualPlacementJob before the first path proof; TryMeasureCompletePath
        // relies on it.
        private static NavMeshPath _spawnPath;
        private static readonly Vector3[] SpawnPathCorners = new Vector3[64];

        // ---- #1702 site plan (D2-D4) -------------------------------------------------------------
        // The sweep ranks up to RitualRankedSiteCount sites that the ship and the main entrance both
        // reach. D3 retry: the plan walks that list in score order, one site per attempt and at most
        // RitualMaxSiteAttempts a round; the sweep is never re-run, and ranked sites stand
        // RitualRankedSiteSpacing apart so a retry is new ground. A site's plan validates the drum,
        // the drummer spot (only when the roster has a Black congregant) and every ring spot
        // (snapped onto the NavMesh, accepted by
        // CongregationPlacementRules, complete path to the site), then picks ONE approach node and
        // proves a complete path from every congregant's slot around it to that congregant's own
        // spot. Nothing reaches the ceremony statics until a whole plan succeeds. Every CalculatePath
        // of the sweep and the plan counts against CongregationPathChecksPerFrame (the old trigger
        // frame ran up to ~40 of them); the rest of the plan shares the sweep's 2 ms slice.
        private const int CongregationPathChecksPerFrame = 8;
        private const float RingSpotSampleRadius = 6f;
        private const float GroupSpawnRadius = 2.5f;
        private const float GroupSpawnSpacing = 1.6f;
        private const float GroupSpawnMinSeparation = 1f;
        private const float GroupSpawnSampleRadius = 1.5f;
        private const int GroupSpawnSlotAttempts = 3;
        private static int _pathCheckFrame = -1;
        private static int _pathChecksThisFrame;

        /// <summary>One ranked site's plan, filled by <see cref="BuildSitePlan"/>. Nothing in it
        /// reaches the ceremony statics until it has <see cref="Succeeded"/>.</summary>
        private sealed class SitePlan
        {
            internal readonly Vector3 Site;
            internal readonly Vector3 RitualPoint;
            internal readonly Quaternion RitualRotation;
            internal readonly Vector3[] Spots;
            internal readonly Vector3[] Spawns;
            internal Vector3 DrumPosition;
            internal float DrumYaw;
            internal Vector3 DrumSpot;
            internal Vector3 DrummerFacePoint;
            internal int DrummerIndex = -1;
            internal int ApproachTier = -1;
            internal Vector3 ApproachNode;
            internal int CandidateNodes;
            internal float LongestPath;
            internal bool Succeeded;
            internal string Failure;

            internal SitePlan(Vector3 site, Quaternion ritualRotation, int count)
            {
                Site = site;
                RitualPoint = site + Vector3.up * 0.05f;
                RitualRotation = ritualRotation;
                Spots = new Vector3[count];
                Spawns = new Vector3[count];
            }
        }

        private static void BeginNextSitePlan()
        {
            Vector3 site = RankedSites[_siteAttempts++];
            _sitePlan = new SitePlan(site, GetRitualRotation(site, _placementMain, _placementShip), PendingRoles.Count);
            _sitePlanJob = BuildSitePlan(_sitePlan, PendingRoles);
        }

        /// <summary>Runs this frame's slice of the site plan. True when the plan has finished,
        /// successful or not; <paramref name="plan"/> is then its result.</summary>
        private static bool AdvanceSitePlan(out SitePlan plan)
        {
            plan = _sitePlan;
            _planSliceStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_sitePlanJob.MoveNext())
                return false;

            _sitePlanJob = null;
            _sitePlan = null;
            return true;
        }

        /// <summary>Server, over frames: fills <paramref name="plan"/> for its site. The drum stands
        /// behind the fire relative to the ritual rotation, outside the ring, with its +Z facing away
        /// from the fire; the drummer's spot is the measured offset in the drum frame (#845 D). The
        /// first black congregant by index drums and the ring is laid out for everyone else. Leaves
        /// <see cref="SitePlan.Failure"/> set on the first check that fails.</summary>
        private static IEnumerator BuildSitePlan(SitePlan plan, List<CultistRole> roles)
        {
            int count = roles.Count;
            float siteHeight = plan.Site.y;
            Quaternion yawRotation = Quaternion.Euler(0f, plan.RitualRotation.eulerAngles.y, 0f);
            Quaternion drumRotation = yawRotation * Quaternion.Euler(0f, 180f, 0f);
            plan.DrumYaw = drumRotation.eulerAngles.y;
            Vector3 drumIdeal = plan.RitualPoint + yawRotation * new Vector3(0f, 0f, -DrumBehindFireMeters);
            if (!TrySnapRitualSpot(drumIdeal, DrumSampleRadius, siteHeight, out plan.DrumPosition, out string failure))
            {
                plan.Failure = "the drum " + failure;
                yield break;
            }

            while (PlanMustYield())
                yield return null;
            if (!TryMeasureBudgetedPath(plan.DrumPosition, plan.Site, out _))
            {
                plan.Failure = "the drum has no complete path to the site";
                yield break;
            }

            // #1702: no Black congregant, no drummer spot to validate.
            plan.DrummerIndex = roles.IndexOf(CultistRole.Black);
            if (plan.DrummerIndex >= 0)
            {
                Vector3 drumSpotIdeal = plan.DrumPosition + drumRotation * DrummerOffsetInDrumFrame;
                if (!TrySnapRitualSpot(drumSpotIdeal, DrummerSpotSampleRadius, siteHeight, out plan.DrumSpot, out failure))
                {
                    plan.Failure = "the drummer spot " + failure;
                    yield break;
                }

                if (Vector3.Distance(plan.DrumSpot, drumSpotIdeal) > CongregationPlacementRules.MaxDrumSeatError
                    || NavMesh.Raycast(plan.DrumSpot, plan.DrumPosition, out _, NavMesh.AllAreas))
                {
                    plan.Failure = "drummer cannot reach the drumhead from the sampled seat";
                    yield break;
                }
                while (PlanMustYield())
                    yield return null;
                if (!TryMeasureBudgetedPath(plan.DrumSpot, plan.Site, out _))
                {
                    plan.Failure = "the drummer spot has no complete path to the site";
                    yield break;
                }

                plan.DrummerFacePoint = plan.DrumSpot + drumRotation * new Vector3(0f, 0f, -2f);
            }

            int ringTotal = plan.DrummerIndex >= 0 ? count - 1 : count;
            int ringIndex = 0;
            for (int i = 0; i < count; i++)
            {
                if (i == plan.DrummerIndex)
                {
                    plan.Spots[i] = plan.DrumSpot;
                    continue;
                }

                Vector3 ideal = plan.RitualPoint + GetRitualSpotOffset(plan.RitualRotation, ringIndex++, ringTotal, roles[i]);
                if (!TrySnapRitualSpot(ideal, RingSpotSampleRadius, siteHeight, out plan.Spots[i], out failure))
                {
                    plan.Failure = $"ring spot {i} " + failure;
                    yield break;
                }

                while (PlanMustYield())
                    yield return null;
                Vector3 spot = plan.Spots[i];
                if (!CongregationPlacementRules.Separated(spot, plan.DrumPosition)
                    || !CongregationPlacementRules.Separated(spot, plan.RitualPoint)
                    || (plan.DrummerIndex >= 0 && !CongregationPlacementRules.Separated(spot, plan.DrumSpot))
                    || NavMesh.Raycast(spot, plan.Site, out _, NavMesh.AllAreas))
                {
                    plan.Failure = $"ring spot {i} is crowded or separated from the fire";
                    yield break;
                }
                for (int previous = 0; previous < i; previous++)
                    if (!CongregationPlacementRules.Separated(spot, plan.Spots[previous]))
                    {
                        plan.Failure = $"ring spots {i} and {previous} overlap";
                        yield break;
                    }
                if (!TryMeasureBudgetedPath(plan.Spots[i], plan.Site, out _))
                {
                    plan.Failure = $"ring spot {i} has no complete path to the site";
                    yield break;
                }
            }

            // D4 approach nodes: outside AI nodes 30-150 m from the site, snapped and shuffled so the
            // congregation does not always come from the same side. Visibility is cached per node.
            var nodes = new List<Vector3>();
            GameObject[] aiNodes = RoundManager.Instance != null ? RoundManager.Instance.outsideAINodes : null;
            for (int n = 0; aiNodes != null && n < aiNodes.Length; n++)
            {
                if (RitualSliceExhausted(_planSliceStart))
                    yield return null;
                GameObject node = aiNodes[n];
                if (node == null)
                    continue;
                float distance = HorizontalDistance(node.transform.position, plan.Site);
                if (distance < NearSpawnMinDistance - 4f || distance > FarSpawnMaxDistance + 4f)
                    continue;
                if (TrySampleNavMesh(node.transform.position, 4f, out Vector3 sampled))
                    nodes.Add(sampled);
            }

            for (int i = nodes.Count - 1; i > 0; i--)
            {
                int j = UnityEngine.Random.Range(0, i + 1);
                Vector3 swap = nodes[i];
                nodes[i] = nodes[j];
                nodes[j] = swap;
            }

            plan.CandidateNodes = nodes.Count;
            var visibility = new sbyte[nodes.Count]; // 0 unknown, 1 hidden, 2 visible
            var pathFailed = new bool[nodes.Count];  // a path proof already failed at this node
            for (int tier = 0; tier < SpawnTiers.Length; tier++)
            {
                SpawnTier spawnTier = SpawnTiers[tier];
                int tried = 0;
                for (int n = 0; n < nodes.Count && tried < SpawnApproachNodesPerTier; n++)
                {
                    Vector3 node = nodes[n];
                    float distance = HorizontalDistance(node, plan.Site);
                    if (pathFailed[n] || distance < spawnTier.Min || distance > spawnTier.Max)
                        continue;
                    if (RitualSliceExhausted(_planSliceStart))
                        yield return null;
                    if (spawnTier.Hidden)
                    {
                        if (visibility[n] == 0)
                            visibility[n] = IsSpawnVisibleToAnyPlayer(node) ? (sbyte)2 : (sbyte)1;
                        if (visibility[n] == 2)
                            continue;
                    }

                    tried++;
                    // The cheap gate: a node that cannot reach the site never gets slots.
                    while (PlanMustYield())
                        yield return null;
                    if (!TryMeasureBudgetedPath(node, plan.Site, out _))
                    {
                        pathFailed[n] = true;
                        continue;
                    }

                    if (!TryPlaceGroupSpawns(node, spawnTier.Hidden, plan.Spawns))
                        continue;

                    float longest = 0f;
                    bool reachable = true;
                    for (int i = 0; i < count && reachable; i++)
                    {
                        while (PlanMustYield())
                            yield return null;
                        reachable = TryMeasureBudgetedPath(plan.Spawns[i], plan.Spots[i], out float length);
                        longest = Mathf.Max(longest, length);
                    }

                    if (!reachable)
                    {
                        pathFailed[n] = true;
                        continue;
                    }

                    plan.ApproachTier = tier;
                    plan.ApproachNode = node;
                    plan.LongestPath = longest;
                    plan.Succeeded = true;
                    yield break;
                }
            }

            plan.Failure = nodes.Count == 0
                ? $"no outside AI node {NearSpawnMinDistance:0}-{FarSpawnMaxDistance:0} m from the site"
                : $"no approach node among {nodes.Count} gives every congregant a complete path to its spot";
        }

        /// <summary>#1702 D2: snaps a ritual spot onto the NavMesh and applies
        /// <see cref="CongregationPlacementRules.EvaluateSpot"/> against its ideal point and the site
        /// height; <paramref name="failure"/> says why not.</summary>
        private static bool TrySnapRitualSpot(Vector3 ideal, float sampleRadius, float siteHeight, out Vector3 snapped, out string failure)
        {
            if (!TrySampleNavMesh(ideal, sampleRadius, out snapped))
            {
                failure = $"has no NavMesh within {sampleRadius:0.0} m";
                return false;
            }

            switch (CongregationPlacementRules.EvaluateSpot(ideal, snapped, siteHeight))
            {
                case RitualSpotVerdict.TooFarFromIdeal:
                    failure = $"snapped {Vector3.Distance(ideal, snapped):0.00} m from its ideal point";
                    return false;
                case RitualSpotVerdict.TooFarFromSiteHeight:
                    failure = $"stands {Mathf.Abs(snapped.y - siteHeight):0.00} m off the site height";
                    return false;
                default:
                    failure = null;
                    return true;
            }
        }

        /// <summary>#1702 D4: the congregation's slots on a circle around one approach node, a few
        /// metres apart so they walk in together: each snapped onto the NavMesh, at least
        /// <see cref="GroupSpawnMinSeparation"/> from the others and, for a hidden tier, out of every
        /// living player's sight. A slot that fails tries a wider radius at a half-step offset. False
        /// when a congregant has no slot.</summary>
        private static bool TryPlaceGroupSpawns(Vector3 node, bool hidden, Vector3[] slots)
        {
            int count = slots.Length;
            float step = 360f / Mathf.Max(1, count);
            float radius = Mathf.Max(GroupSpawnRadius, count * GroupSpawnSpacing / (2f * Mathf.PI));
            float baseAngle = UnityEngine.Random.Range(0f, 360f);
            for (int i = 0; i < count; i++)
            {
                bool placed = false;
                for (int attempt = 0; attempt < GroupSpawnSlotAttempts && !placed; attempt++)
                {
                    float angle = (baseAngle + (i + attempt * 0.5f) * step) * Mathf.Deg2Rad;
                    Vector3 ideal = node + new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * (radius * (1f + 0.5f * attempt));
                    if (!TrySampleNavMesh(ideal, GroupSpawnSampleRadius, out Vector3 slot)
                        || IsNearPlacedSlot(slots, i, slot)
                        || (hidden && IsSpawnVisibleToAnyPlayer(slot)))
                        continue;
                    slots[i] = slot;
                    placed = true;
                }

                if (!placed)
                    return false;
            }

            return true;
        }

        private static bool IsNearPlacedSlot(Vector3[] slots, int placed, Vector3 position)
        {
            for (int i = 0; i < placed; i++)
            {
                if (HorizontalDistance(slots[i], position) < GroupSpawnMinSeparation)
                    return true;
            }

            return false;
        }

        private static bool PlanMustYield()
        {
            return PathChecksLeftThisFrame() < 1 || RitualSliceExhausted(_planSliceStart);
        }

        private static int PathChecksLeftThisFrame()
        {
            if (_pathCheckFrame != Time.frameCount)
            {
                _pathCheckFrame = Time.frameCount;
                _pathChecksThisFrame = 0;
            }

            return CongregationPathChecksPerFrame - _pathChecksThisFrame;
        }

        /// <summary>One counted CalculatePath; callers check <see cref="PathChecksLeftThisFrame"/>
        /// first.</summary>
        private static bool TryMeasureBudgetedPath(Vector3 from, Vector3 to, out float length)
        {
            _pathChecksThisFrame++;
            return TryMeasureCompletePath(from, to, out length);
        }

        private static bool TryMeasureCompletePath(Vector3 from, Vector3 to, out float length)
        {
            length = 0f;
            _spawnPath.ClearCorners();
            if (!NavMesh.CalculatePath(from, to, NavMesh.AllAreas, _spawnPath) || _spawnPath.status != NavMeshPathStatus.PathComplete)
                return false;

            int corners = _spawnPath.GetCornersNonAlloc(SpawnPathCorners);
            Vector3[] points = SpawnPathCorners;
            if (corners >= SpawnPathCorners.Length)
            {
                points = _spawnPath.corners;
                corners = points.Length;
            }
            for (int c = 1; c < corners; c++)
                length += Vector3.Distance(points[c - 1], points[c]);
            return true;
        }

        /// <summary>A living player outdoors within <see cref="SpawnVisibilityRange"/> whose camera
        /// has an unblocked line to the candidate's head height sees it; farther than that, or
        /// behind cover, the congregant can appear there without popping in.</summary>
        private static bool IsSpawnVisibleToAnyPlayer(Vector3 candidate)
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return false;

            Vector3 head = candidate + Vector3.up * SpawnHeadHeight;
            int mask = round.collidersAndRoomMaskAndDefault;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player == null || !player.isPlayerControlled || player.isPlayerDead || player.isInsideFactory || player.gameplayCamera == null)
                    continue;

                Vector3 eye = player.gameplayCamera.transform.position;
                if (Vector3.Distance(eye, head) > SpawnVisibilityRange)
                    continue;
                if (!Physics.Linecast(eye, head, mask, QueryTriggerInteraction.Ignore))
                    return true;
            }

            return false;
        }

        private static Vector3 GetRitualSpotOffset(Quaternion rotation, int index, int total, CultistRole role)
        {
            float radius = role == CultistRole.White ? 2.35f : 3.65f;
            float angle = total <= 0 ? 0f : (index * 360f / total) + (role == CultistRole.White ? 0f : 18f);
            // Dense custom rosters need staggered radii. Round an odd count up
            // so the first and last slots cannot pinch together at the seam.
            if (total >= 10)
            {
                int slots = total + (total & 1);
                angle = (index + 0.5f) * 360f / slots;
                radius = (index & 1) == 0 ? 2.35f : 3.65f;
            }
            Vector3 local = Quaternion.Euler(0f, angle, 0f) * Vector3.forward * radius;
            return rotation * local;
        }

        private static Quaternion GetRitualRotation(Vector3 position, Vector3 main, Vector3 ship)
        {
            Vector3 look = (main - position).WithCultY(0f);
            if (look.sqrMagnitude < 1f)
                look = (ship - position).WithCultY(0f);
            return look.sqrMagnitude > 0.01f
                ? Quaternion.LookRotation(look.normalized, Vector3.up)
                : Quaternion.identity;
        }

        private static Quaternion LookRotationToward(Vector3 from, Vector3 to)
        {
            Vector3 look = (to - from).WithCultY(0f);
            return look.sqrMagnitude > 0.01f
                ? Quaternion.LookRotation(look.normalized, Vector3.up)
                : Quaternion.identity;
        }

        private static void CreateLocalFire(Vector3 position)
        {
            if (_localFireObject != null)
                return;

            _localFireObject = new GameObject("TheCongregation_RitualFire_Local");
            _localFireObject.transform.position = position;

            GameObject pitPrefab = CongregationPropsAssets.RitualFirePit;
            if (pitPrefab != null)
            {
                GameObject pit = UnityEngine.Object.Instantiate(pitPrefab, _localFireObject.transform);
                pit.name = CongregationPropsAssets.RitualFirePitName;
                pit.transform.localPosition = Vector3.zero;
                pit.transform.localRotation = Quaternion.identity;
                pit.transform.localScale = Vector3.one;
            }

            CreateRitualFlames(_localFireObject.transform);

            Light light = EnsureRitualFireLight(_localFireObject.transform);

            CultRitualFireFlicker flicker = _localFireObject.AddComponent<CultRitualFireFlicker>();
            flicker.Initialize(light);
            UpdateLocalCeremonyAudio();
        }

        private static void CreateRitualFlames(Transform parent)
        {
            Material material = ResolveRitualFlameMaterial();
            if (material == null)
                return;

            var obj = new GameObject("RitualFlames");
            obj.SetActive(false);
            obj.transform.SetParent(parent, false);
            obj.transform.localPosition = new Vector3(0f, 0.6f, 0f);
            ParticleSystem flames = obj.AddComponent<ParticleSystem>();
            var main = flames.main;
            main.playOnAwake = false;
            main.loop = true;
            main.prewarm = true;
            main.duration = 2f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(1.45f, 1.65f);
            main.startSpeed = 0f;
            main.startSize3D = true;
            main.startSizeX = new ParticleSystem.MinMaxCurve(0.55f, 0.75f);
            main.startSizeY = new ParticleSystem.MinMaxCurve(0.8f, 1.2f);
            main.startSizeZ = 1f;
            main.startRotation = 0f;
            main.startColor = Color.white;
            main.gravityModifier = 0f;
            main.maxParticles = 3;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;

            var emission = flames.emission;
            emission.rateOverTime = 2f;
            var shape = flames.shape;
            shape.shapeType = ParticleSystemShapeType.Circle;
            shape.radius = 0.22f;
            shape.rotation = new Vector3(-90f, 0f, 0f);

            // Flame03-hollow_16x4 is actually a 16 x 5 sheet; use the fireplace's 50 fps.
            var sheet = flames.textureSheetAnimation;
            sheet.enabled = true;
            sheet.mode = ParticleSystemAnimationMode.Grid;
            sheet.numTilesX = 16;
            sheet.numTilesY = 5;
            sheet.animation = ParticleSystemAnimationType.WholeSheet;
            sheet.timeMode = ParticleSystemAnimationTimeMode.FPS;
            sheet.fps = 50f;

            var renderer = obj.GetComponent<ParticleSystemRenderer>();
            renderer.renderMode = ParticleSystemRenderMode.VerticalBillboard;
            renderer.allowRoll = false;
            renderer.maxParticleSize = 1f;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.sharedMaterial = material;
            obj.SetActive(true);
            flames.Play(withChildren: false);
        }

        private static Material ResolveRitualFlameMaterial()
        {
            if (_ritualFlameMaterialResolved)
                return _ritualFlameMaterial;
            _ritualFlameMaterialResolved = true;

            StartOfRound start = StartOfRound.Instance;
            _ritualFlameMaterial = FindRitualFlameMaterial(start != null ? start.explosionPrefab : null);
            // Read prefab renderers only: instantiating an explosion or landmine can cause damage.
            if (_ritualFlameMaterial == null && start != null && start.levels != null)
            {
                for (int i = 0; i < start.levels.Length && _ritualFlameMaterial == null; i++)
                {
                    SelectableLevel level = start.levels[i];
                    if (level == null || level.spawnableMapObjects == null)
                        continue;
                    for (int j = 0; j < level.spawnableMapObjects.Length && _ritualFlameMaterial == null; j++)
                    {
                        GameObject prefab = level.spawnableMapObjects[j]?.prefabToSpawn;
                        if (prefab != null && prefab.GetComponentInChildren<Landmine>(true) != null)
                            _ritualFlameMaterial = FindRitualFlameMaterial(prefab);
                    }
                }
            }

            if (_ritualFlameMaterial == null)
                ContractsBootstrap.Log?.LogWarning("[MoonContracts.Cult] Vanilla LingeringFire FlameMaterial is unavailable; ritual flames are skipped, keeping the optional pit and light.");
            return _ritualFlameMaterial;
        }

        private static Material FindRitualFlameMaterial(GameObject prefab)
        {
            if (prefab == null)
                return null;
            foreach (ParticleSystemRenderer renderer in prefab.GetComponentsInChildren<ParticleSystemRenderer>(true))
            {
                if (renderer == null || !string.Equals(renderer.gameObject.name, "LingeringFire", StringComparison.Ordinal))
                    continue;
                Material material = renderer.sharedMaterial;
                if (material != null && string.Equals(material.name, "FlameMaterial", StringComparison.Ordinal))
                    return material;
            }

            return null;
        }

        private static Light EnsureRitualFireLight(Transform parent)
        {
            Transform lightTransform = parent != null ? parent.Find("RitualFireLight") : null;
            GameObject lightObject = lightTransform != null ? lightTransform.gameObject : new GameObject("RitualFireLight");
            if (parent != null && lightObject.transform.parent != parent)
                lightObject.transform.SetParent(parent, false);
            lightObject.transform.localPosition = new Vector3(0f, 1.1f, 0f);
            lightObject.transform.localRotation = Quaternion.identity;
            lightObject.transform.localScale = Vector3.one;

            Light light = lightObject.GetComponent<Light>();
            if (light == null)
                light = lightObject.AddComponent<Light>();
            light.enabled = true;
            light.type = LightType.Point;
            light.range = RitualFireLightRange;
            light.intensity = RitualFireLightBaseIntensity;
            light.color = new Color(1f, 0.42f, 0.12f, 1f);
            // The ritual fire needs no shadow map; a shadowed point light re-renders six cube faces.
            light.shadows = LightShadows.None;
            light.renderMode = LightRenderMode.ForcePixel;
            return light;
        }

        private static void DestroyLocalFire()
        {
            DestroyLocalDrum();
            if (_localFireObject == null)
                return;
            UnityEngine.Object.Destroy(_localFireObject);
            _localFireObject = null;
        }

        private static void UpdateLocalCeremonyAudio()
        {
            UpdateDetectionSuspenseFade();
            UpdateCeremonyAudioFadeOut();

            if (!CanPlayLocalChants && _ceremonyFadeDuration <= 0f)
                StopLocalChants();
            bool live = _active && !_complete && !_ruined && _ritualPoint != Vector3.zero;
            // #845 D: the drum stands at the site from the moment it is known, before the first
            // congregant arrives; it goes with the fire.
            if (live && _localDrumObject == null)
                CreateLocalDrum();

            if (live && _ceremonyStarted && _localFireObject == null)
            {
                // WP-A5: one of the three candidate owners of the measured 75.98ms idle pass. The
                // sub-step names it (or clears it) in the existing slow-pass breakdown.
                long fireStart = MoonEscalationState.RuntimeStepTimestamp();
                CreateLocalFire(_ritualPoint);
                MoonEscalationState.RecordRuntimeStep("Congregation.CreateLocalFire", fireStart, subStep: true);
            }

            if (!live || !_ceremonyStarted || _ceremonyStartServerTime < 0d || _localDrumObject == null)
                return;

            double now = ServerNow();
            UpdateCeremonyLoops(now);
            UpdateDrummerPhaseLock(now);
        }

        private static void BeginCeremonyAudioFadeOut(float durationSeconds)
        {
            if (durationSeconds <= 0.05f)
            {
                StopLocalCeremonyAudio();
                return;
            }

            _ceremonyFadeStartTime = Time.time;
            _ceremonyFadeDuration = durationSeconds;
            _ceremonyFadeStartBlowsVolume = _blowsSource != null ? _blowsSource.volume : 0f;
            _ceremonyFadeStartDrumVolume = _drumSource != null ? _drumSource.volume : 0f;
            _ceremonyFadeStartChantVolume = CongregationAudioMix.ChantVolumeFor(1);
            if (_detectionSuspenseSource != null && _detectionSuspenseSource.isPlaying)
            {
                _detectionSuspenseFadeStartTime = Time.time;
                _detectionSuspenseStopTime = Time.time + durationSeconds;
            }
        }

        private static void UpdateCeremonyAudioFadeOut()
        {
            if (_ceremonyFadeDuration <= 0f)
                return;

            float t = Mathf.Clamp01((Time.time - _ceremonyFadeStartTime) / _ceremonyFadeDuration);
            float scale = 1f - t;
            if (_blowsSource != null && _blowsSource.isPlaying)
                _blowsSource.volume = _ceremonyFadeStartBlowsVolume * scale;
            if (_drumSource != null && _drumSource.isPlaying)
                _drumSource.volume = _ceremonyFadeStartDrumVolume * scale;
            for (CongregantAI actor = CongregantAI.LocalChantActors; actor != null; actor = actor.NextLocalChantActor)
            {
                if (actor.IsChantScheduled)
                    actor.SetChantVolume(_ceremonyFadeStartChantVolume * scale);
            }

            if (t >= 1f)
            {
                _ceremonyFadeDuration = 0f;
                StopCeremonySources();
            }
        }

        private static void StopLocalCeremonyAudio()
        {
            _ceremonyFadeDuration = 0f;
            StopCeremonySources();
            StopDetectionSuspense();
        }

        // ---- #845 D local drum and ceremony audio (every peer, no RPC) ------------------------------

        /// <summary>Builds the local drum from the synced position and yaw: an empty
        /// <c>CongregationDrum</c> with a <c>Visual</c> child for the prop mesh, the blows and drum
        /// sources and one OccludeAudio so facility walls muffle both.</summary>
        private static void CreateLocalDrum()
        {
            _localDrumObject = new GameObject("CongregationDrum");
            _localDrumObject.transform.SetPositionAndRotation(_drumPosition, Quaternion.Euler(0f, _drumYaw, 0f));
            var visual = new GameObject("Visual");
            visual.transform.SetParent(_localDrumObject.transform, false);
            // #845 C: the sidecar drum (pivot at the base centre, +Y up, +Z to the drummer); an
            // absent prop leaves the drum invisible.
            GameObject drumPrefab = CongregationPropsAssets.Drum;
            if (drumPrefab != null)
            {
                GameObject drumMesh = UnityEngine.Object.Instantiate(drumPrefab, visual.transform, false);
                drumMesh.transform.localPosition = Vector3.zero;
                drumMesh.transform.localRotation = Quaternion.identity;
                drumMesh.transform.localScale = Vector3.one;
                foreach (Collider collider in drumMesh.GetComponentsInChildren<Collider>(true))
                    UnityEngine.Object.Destroy(collider);
            }

            // Server agents walk around the drum by local avoidance (no carving; clients run no
            // agents), and players collide with it on every peer.
            NavMeshObstacle obstacle = _localDrumObject.AddComponent<NavMeshObstacle>();
            obstacle.shape = NavMeshObstacleShape.Capsule;
            obstacle.radius = DrumObstacleRadius;
            obstacle.height = DrumObstacleHeight;
            obstacle.center = new Vector3(0f, DrumObstacleHeight * 0.5f, 0f);
            obstacle.carving = false;
            var blocker = new GameObject("Collision");
            int collidersLayer = LayerMask.NameToLayer("Colliders");
            blocker.layer = collidersLayer >= 0 ? collidersLayer : 11;
            blocker.transform.SetParent(_localDrumObject.transform, false);
            BoxCollider blockerCollider = blocker.AddComponent<BoxCollider>();
            blockerCollider.size = DrumBlockerSize;
            blockerCollider.center = new Vector3(0f, DrumBlockerSize.y * 0.5f, 0f);

            _blowsSource = AddCeremonySource(CongregationPropsAssets.Blows, false, CongregationAudioMix.Horn);
            _drumSource = AddCeremonySource(CongregationPropsAssets.DrumLoop, true, CongregationAudioMix.Drum);
            // Added after the sources: OccludeAudio requires an AudioSource on its object.
            OccludeAudio occlude = _localDrumObject.AddComponent<OccludeAudio>();
            occlude.useReverb = true;

            _localBlowsHandled = false;
            _localDrumRun = -1d;
            _localDrumAudibleAt = 0d;
            _localDrummerInDrumState = false;
            _nextDrumPhaseResyncTime = 0f;
        }

        private static AudioSource AddCeremonySource(AudioClip clip, bool loop, CongregationAudioProfile profile)
        {
            AudioSource source = _localDrumObject.AddComponent<AudioSource>();
            ConfigureCeremonySource(source, clip, loop, profile);
            return source;
        }

        /// <summary>Shared spatial mix for the horn, drum and chant (#1336). Custom rolloff ignores
        /// minDistance, so none is set.</summary>
        internal static void ConfigureCeremonySource(AudioSource source, AudioClip clip, bool loop, CongregationAudioProfile profile)
        {
            source.clip = clip;
            source.playOnAwake = false;
            source.loop = loop;
            source.spatialBlend = 1f;
            source.rolloffMode = AudioRolloffMode.Custom;
            source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, BuildRolloffCurve(profile));
            source.maxDistance = profile.MaxDistance;
            source.volume = profile.Volume;
            source.priority = CeremonySourcePriority;
            source.dopplerLevel = 0f;
            var group = ContractSpatialAudio.ResolveMixerGroup();
            if (group != null)
                source.outputAudioMixerGroup = group;
        }

        private static AnimationCurve BuildRolloffCurve(CongregationAudioProfile profile)
        {
            var keys = new Keyframe[profile.KeyCount];
            for (int i = 0; i < keys.Length; i++)
                keys[i] = new Keyframe(profile.KeyTime(i), profile.KeyValue(i), profile.InTangent(i), profile.OutTangent(i));
            return new AnimationCurve(keys);
        }

        private static void DestroyLocalDrum()
        {
            StopLocalChants();
            if (_localDrumObject != null)
                UnityEngine.Object.Destroy(_localDrumObject);
            _localDrumObject = null;
            _blowsSource = null;
            _drumSource = null;
            _localBlowsHandled = false;
            _localDrumRun = -1d;
            _localDrummer = null;
            _localDrummerId = 0UL;
            _localDrummerInDrumState = false;
        }

        private static void StopCeremonySources()
        {
            if (_blowsSource != null)
                _blowsSource.Stop();
            if (_drumSource != null)
                _drumSource.Stop();
            StopLocalChants();
        }

        internal static bool CanPlayLocalChants => _active && !_complete && !_ruined && _ceremonyStarted
            && _ceremonyStartServerTime >= 0d && IsRoundRuntimeActive();

        // _isDrummer is server-only until the actor starts drumming. The ceremony message already
        // names its object while it is still walking, on clients as well as the host.
        internal static bool IsLocalChantDrummer(CongregantAI actor)
            => _hasDrummer && actor.NetworkObject != null
                && actor.NetworkObject.NetworkObjectId == _drummerNetworkObjectId;

        private static void StopLocalChants()
        {
            for (CongregantAI actor = CongregantAI.LocalChantActors; actor != null; actor = actor.NextLocalChantActor)
                actor.DestroyLocalChant();
            _localChantRun = -1d;
            _localChantDspOrigin = 0d;
        }

        /// <summary>The ceremony audio sequence from the synced server clock: the blows once at
        /// t = 0 (not after they end), then drum and congregant chants on one DSP instant at
        /// t = 11.6 s. Late joiners use the current offset; subsequent singers on that peer use
        /// the same immutable DSP/sample origin. The drum keeps its tempo-integrated clock.</summary>
        private static void UpdateCeremonyLoops(double now)
        {
            float fastTempo = ContractsBootstrap.CultCeremonyDrumSpeedUpTempo.Value;
            float rampSeconds = ContractsBootstrap.CultCeremonyDrumSpeedUpRampSeconds.Value;
            double elapsed = now - _ceremonyStartServerTime;
            if (!_localBlowsHandled && elapsed >= 0d)
            {
                _localBlowsHandled = true;
                if (elapsed < CongregationProgress.BlowsSeconds && _blowsSource != null && _blowsSource.clip != null)
                {
                    _blowsSource.timeSamples = ClipOffsetSamples(_blowsSource.clip, elapsed);
                    _blowsSource.Play();
                }
            }

            if (_localChantRun >= 0d && _localChantRun != _ceremonyStartServerTime)
                StopLocalChants();
            double chantStart = _ceremonyStartServerTime + CongregationProgress.LoopEntrySeconds;
            bool chantDue = false;
            for (CongregantAI actor = CongregantAI.LocalChantActors; actor != null; actor = actor.NextLocalChantActor)
            {
                actor.StopChantIfIneligible();
                chantDue |= actor.NeedsLocalChant;
            }
            chantDue &= _localChantRun == _ceremonyStartServerTime || now >= chantStart - LoopScheduleWindowSeconds;
            bool drumDue = _drumActive && _drumLoopStartServerTime >= 0d && _localDrumRun != _drumLoopStartServerTime
                && now >= _drumLoopStartServerTime - LoopScheduleWindowSeconds;
            if (chantDue || drumDue)
            {
                // Preserve the drum's scheduled entry. All initial singers use this same DSP
                // instant, even on a late join; later singers join that established sample grid.
                double startAt = now + LoopScheduleLeadSeconds;
                if (chantDue && _localChantRun != _ceremonyStartServerTime)
                    startAt = Math.Max(startAt, chantStart);
                if (drumDue)
                    startAt = Math.Max(startAt, _drumLoopStartServerTime);
                double dspStart = AudioSettings.dspTime + (startAt - now);

                if (chantDue)
                {
                    AudioClip chant = CongregationPropsAssets.TribalLoop;
                    if (chant != null && chant.samples > 0)
                    {
                        double chantDspStart = dspStart;
                        long samples;
                        if (_localChantRun != _ceremonyStartServerTime)
                        {
                            _localChantRun = _ceremonyStartServerTime;
                            samples = (long)Math.Round((startAt - chantStart) * chant.frequency);
                            _localChantDspOrigin = dspStart - samples / (double)chant.frequency;
                        }
                        else
                        {
                            // A singer may arrive while the first batch is still scheduled ahead.
                            // It must wait for that same entry, never seek a negative sample offset.
                            samples = (long)Math.Ceiling(Math.Max(0d, dspStart - _localChantDspOrigin) * chant.frequency);
                            chantDspStart = _localChantDspOrigin + samples / (double)chant.frequency;
                        }
                        int offset = (int)(samples % chant.samples);
                        for (CongregantAI actor = CongregantAI.LocalChantActors; actor != null; actor = actor.NextLocalChantActor)
                            actor.ScheduleLocalChant(chant, chantDspStart, offset);
                    }
                }

                if (drumDue)
                {
                    _localDrumRun = _drumLoopStartServerTime;
                    _localDrumAudibleAt = startAt;
                    _localDrummerInDrumState = false;
                    _nextDrumPhaseResyncTime = 0f;
                    if (_drumSource != null && _drumSource.clip != null)
                    {
                        double content = CongregationProgress.DrumContentSeconds(_drumLoopStartServerTime, startAt, _tempoRampStartServerTime, fastTempo, rampSeconds);
                        _drumSource.pitch = CongregationProgress.DrumTempoAt(startAt, _tempoRampStartServerTime, fastTempo, rampSeconds);
                        _drumSource.timeSamples = ClipOffsetSamples(_drumSource.clip, content);
                        _drumSource.PlayScheduled(dspStart);
                    }
                }
            }

            // #1336 choir cap: coherent singers add, so the per-singer level falls with their count.
            int singers = 0;
            for (CongregantAI actor = CongregantAI.LocalChantActors; actor != null; actor = actor.NextLocalChantActor)
            {
                if (actor.IsChantScheduled)
                    singers++;
            }
            float chantVolume = CongregationAudioMix.ChantVolumeFor(singers);
            for (CongregantAI actor = CongregantAI.LocalChantActors; actor != null; actor = actor.NextLocalChantActor)
            {
                if (actor.IsChantScheduled)
                    actor.SetChantVolume(chantVolume);
            }

            // The drummer died: the drum stops on every peer; the other congregants keep chanting.
            if (!_drumActive && _localDrumRun >= 0d)
            {
                _localDrumRun = -1d;
                if (_drumSource != null)
                    _drumSource.Stop();
            }

            // Speed-up: drum pitch only, ramped the same way on every peer from the synced start.
            if (_drumSource != null && _localDrumRun >= 0d)
                _drumSource.pitch = CongregationProgress.DrumTempoAt(now, _tempoRampStartServerTime, fastTempo, rampSeconds);
        }

        /// <summary>Locks the drummer's DrumSwing to the audible drum: on entering the Drumming
        /// state and every <see cref="DrumPhaseResyncSeconds"/> after, from the drum source's content
        /// time (timeSamples already include the pitch). The tempo scales its AttackSpeed.</summary>
        private static void UpdateDrummerPhaseLock(double now)
        {
            CongregantAI drummer = ResolveLocalDrummer();
            if (drummer == null)
                return;

            drummer.SetDrumTempo(CongregationProgress.DrumTempoAt(now, _tempoRampStartServerTime,
                ContractsBootstrap.CultCeremonyDrumSpeedUpTempo.Value, ContractsBootstrap.CultCeremonyDrumSpeedUpRampSeconds.Value));

            bool inDrumState = drummer.IsInDrummingState;
            bool entered = inDrumState && !_localDrummerInDrumState;
            _localDrummerInDrumState = inDrumState;
            bool audible = _localDrumRun >= 0d && now >= _localDrumAudibleAt
                && _drumSource != null && _drumSource.clip != null && _drumSource.isPlaying;
            if (!audible || (!entered && Time.time < _nextDrumPhaseResyncTime))
                return;

            double audioTime = _drumSource.timeSamples / (double)_drumSource.clip.frequency;
            if (drummer.AlignDrumPhase(audioTime))
                _nextDrumPhaseResyncTime = Time.time + DrumPhaseResyncSeconds;
        }

        /// <summary>The drummer named in the last state message, resolved once per object id.</summary>
        private static CongregantAI ResolveLocalDrummer()
        {
            if (!_hasDrummer)
            {
                _localDrummer = null;
                return null;
            }

            if (_localDrummer != null && _localDrummerId == _drummerNetworkObjectId)
                return _localDrummer.isEnemyDead ? null : _localDrummer;

            _localDrummer = null;
            _localDrummerId = _drummerNetworkObjectId;
            _localDrummerInDrumState = false;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && manager.SpawnManager != null
                && manager.SpawnManager.SpawnedObjects.TryGetValue(_drummerNetworkObjectId, out NetworkObject networkObject)
                && networkObject != null)
                _localDrummer = networkObject.GetComponent<CongregantAI>();
            return _localDrummer;
        }

        private static int ClipOffsetSamples(AudioClip clip, double seconds)
        {
            if (clip.samples <= 0 || seconds <= 0d)
                return 0;
            long samples = (long)Math.Round(seconds * clip.frequency) % clip.samples;
            return (int)samples;
        }

        private static double ServerNow()
        {
            NetworkManager manager = NetworkManager.Singleton;
            return manager != null && manager.IsListening ? manager.ServerTime.Time : Time.timeAsDouble;
        }

        private static void PlayDetectionSuspense()
        {
            AudioClip clip = ContractAssetLoader.CultistDetectionSuspenseClip;
            if (clip == null)
                return;

            if (_detectionSuspenseSource == null)
            {
                GameObject obj = new GameObject("TheCongregation_DetectionSuspense_Local");
                UnityEngine.Object.DontDestroyOnLoad(obj);
                _detectionSuspenseSource = obj.AddComponent<AudioSource>();
                _detectionSuspenseSource.playOnAwake = false;
                // A10-F8 / B6-F24: spatialize detection suspense at the ritual site instead of
                // broadcasting globally in 2D to players inside the facility or across the map.
                _detectionSuspenseSource.spatialBlend = 1f;
                _detectionSuspenseSource.rolloffMode = AudioRolloffMode.Linear;
                _detectionSuspenseSource.minDistance = 14f;
                _detectionSuspenseSource.maxDistance = 85f;
                _detectionSuspenseSource.priority = 64;
            }

            if (_ritualPoint != Vector3.zero)
                _detectionSuspenseSource.transform.position = _ritualPoint;

            _detectionSuspenseSource.Stop();
            _detectionSuspenseSource.clip = clip;
            _detectionSuspenseSource.loop = clip.length < DetectionSuspenseHoldSeconds;
            _detectionSuspenseSource.volume = DetectionSuspenseVolume;
            _detectionSuspenseSource.Play();
            _detectionSuspenseFadeStartTime = Time.time + DetectionSuspenseHoldSeconds;
            _detectionSuspenseStopTime = _detectionSuspenseFadeStartTime + DetectionSuspenseFadeSeconds;
        }

        private static void UpdateDetectionSuspenseFade()
        {
            if (_detectionSuspenseSource == null || !_detectionSuspenseSource.isPlaying || _detectionSuspenseStopTime <= 0f)
                return;

            if (Time.time < _detectionSuspenseFadeStartTime)
                return;

            float fadeProgress = Mathf.InverseLerp(_detectionSuspenseFadeStartTime, _detectionSuspenseStopTime, Time.time);
            _detectionSuspenseSource.volume = Mathf.Lerp(DetectionSuspenseVolume, 0f, fadeProgress);
            if (Time.time >= _detectionSuspenseStopTime)
                StopDetectionSuspense();
        }

        private static void StopDetectionSuspense()
        {
            if (_detectionSuspenseSource != null)
            {
                _detectionSuspenseSource.Stop();
                _detectionSuspenseSource.clip = null;
                _detectionSuspenseSource.volume = 0f;
            }

            _detectionSuspenseFadeStartTime = 0f;
            _detectionSuspenseStopTime = 0f;
        }

        private sealed class CultRitualFireFlicker : MonoBehaviour
        {
            private Light _light;
            private float _seed;

            internal void Initialize(Light light)
            {
                _light = light;
                _seed = UnityEngine.Random.Range(0f, 100f);
            }

            private void Update()
            {
                float time = Time.time + _seed;
                if (_light != null)
                {
                    float noise = Mathf.PerlinNoise(_seed, Time.time * 4.25f);
                    _light.intensity = RitualFireLightBaseIntensity
                        + noise * RitualFireLightFlickerIntensity
                        + Mathf.Sin(time * 8.5f) * 0.45f;
                }
            }
        }

        private static void SpawnNetworkObject(GameObject obj)
        {
            if (obj == null || !IsServer())
                return;

            NetworkObject networkObject = obj.GetComponent<NetworkObject>();
            if (networkObject == null || networkObject.IsSpawned)
                return;

            try
            {
                networkObject.Spawn();
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.Cult] Network spawn failed for {obj.name}: {e.Message}");
            }
        }

        private static void RegisterSpawnedObject(GameObject obj)
        {
            if (obj != null && !SpawnedObjects.Contains(obj))
                SpawnedObjects.Add(obj);
        }

        private static void RegisterSpawnedEnemy(EnemyAI enemy)
        {
            if (enemy == null || RoundManager.Instance == null || RoundManager.Instance.SpawnedEnemies == null)
                return;

            if (!RoundManager.Instance.SpawnedEnemies.Contains(enemy))
                RoundManager.Instance.SpawnedEnemies.Add(enemy);
        }

        /// <summary>Retires one spawned object. A live <see cref="NetworkObject"/> may only be
        /// retired by the server; destroying one on a client desyncs Netcode, and the server's
        /// despawn already removes it there.</summary>
        private static void RetireSpawnedObject(GameObject obj)
        {
            if (obj == null)
                return;

            NetworkObject networkObject = obj.GetComponent<NetworkObject>();
            bool networkOwned = networkObject != null && networkObject.IsSpawned;
            if (networkOwned && !IsServer())
                return;

            try
            {
                if (networkOwned)
                    networkObject.Despawn(destroy: true);
                else
                    UnityEngine.Object.Destroy(obj);
            }
            catch
            {
                UnityEngine.Object.Destroy(obj);
            }
        }

        private static void DespawnSpawnedObjects()
        {
            for (int i = SpawnedObjects.Count - 1; i >= 0; i--)
            {
                GameObject obj = SpawnedObjects[i];
                if (obj == null)
                    continue;

                UnregisterSpawnedEnemy(obj);
                RetireSpawnedObject(obj);
            }

            SpawnedObjects.Clear();
        }

        private static void UnregisterSpawnedEnemy(GameObject obj)
        {
            if (obj == null || RoundManager.Instance == null || RoundManager.Instance.SpawnedEnemies == null)
                return;

            EnemyAI enemy = obj.GetComponent<EnemyAI>() ?? obj.GetComponentInChildren<EnemyAI>();
            if (enemy != null)
                RoundManager.Instance.SpawnedEnemies.Remove(enemy);
        }

        private static void PruneCultists()
        {
            for (int i = Cultists.Count - 1; i >= 0; i--)
            {
                CongregantAI cultist = Cultists[i];
                if (cultist == null)
                {
                    Cultists.RemoveAt(i);
                    continue;
                }
                if (cultist.isEnemyDead)
                    Cultists.RemoveAt(i);
            }
        }

        private static void EnsureNetworkHandlers()
        {
            NetworkManager manager = NetworkManager.Singleton;

            // #716/G2: attach/detach and flush before the registration latch's early return, so the
            // late-join subscription tracks the singleton every tick rather than only on the pass
            // that (re)registers the handler.
            _lateJoinResync.Sync(manager);

            if (manager == null || manager.CustomMessagingManager == null || !manager.IsListening)
                return;

            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (_networkHandlersRegistered && ReferenceEquals(_registeredMessaging, messaging))
                return;

            if (_networkHandlersRegistered && _registeredMessaging != null)
            {
                try
                {
                    _registeredMessaging.UnregisterNamedMessageHandler(MsgState);
                }
                catch
                {
                }
            }

            try
            {
                messaging.RegisterNamedMessageHandler(MsgState, OnReceiveState);
                _registeredMessaging = messaging;
                _networkHandlersRegistered = true;
                ContractsBootstrap.Log?.LogDebug("[MoonContracts.Cult] Network message handlers registered.");
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts.Cult] Network handler registration skipped: {e.Message}");
            }
        }

        private static void SendStateToAll()
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.CustomMessagingManager == null || !manager.IsServer)
                return;

            var writer = new FastBufferWriter(128, Allocator.Temp);
            try
            {
                WriteState(ref writer);
                manager.CustomMessagingManager.SendNamedMessageToAll(MsgState, writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>#716/G2: the same payload aimed at one late joiner. See
        /// <see cref="EscalationLateJoinResync"/> for why this is targeted and retried.</summary>
        private static void SendStateToClient(ulong clientId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.CustomMessagingManager == null || !manager.IsServer)
                return;

            // The cultists' own state RPC is sent on change only, so a joiner is brought up to date
            // on this same retried late-join schedule. Every cultist body still in the scene is
            // asked, dead ones included (Cultists holds only the living), so a joiner sees the dead
            // lying dead.
            for (int i = 0; i < SpawnedObjects.Count; i++)
            {
                GameObject obj = SpawnedObjects[i];
                CongregantAI cultist = obj != null ? obj.GetComponent<CongregantAI>() : null;
                if (cultist != null)
                    cultist.RequestStateResend();
            }

            // The Seraphim's rise parameters and locked animation are one-shot RPCs; the joiner gets
            // both again, targeted, on the same schedule.
            if (_spawnedSeraphim != null)
                _spawnedSeraphim.ResendStateToClient(clientId);

            var writer = new FastBufferWriter(128, Allocator.Temp);
            try
            {
                WriteState(ref writer);
                manager.CustomMessagingManager.SendNamedMessage(MsgState, clientId, writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>Single definition of the state payload so the broadcast and the late-join
        /// resend can never drift apart from <see cref="OnReceiveState"/>'s read order.</summary>
        private static void WriteState(ref FastBufferWriter writer)
        {
            writer.WriteValueSafe(_active);
            writer.WriteValueSafe(_complete);
            writer.WriteValueSafe(_ruined);
            writer.WriteValueSafe(_ceremonyStarted);
            writer.WriteValueSafe(_detectionTriggered);
            writer.WriteValueSafe((int)_phase);
            writer.WriteValueSafe(_cultistsKilled);
            writer.WriteValueSafe(_cultistsTotal);
            writer.WriteValueSafe(_ritualPoint);
            // #845 D, appended so the earlier fields keep their order.
            writer.WriteValueSafe(_progressPercent);
            writer.WriteValueSafe(_drumPosition);
            writer.WriteValueSafe(_drumYaw);
            writer.WriteValueSafe(_ceremonyStartServerTime);
            writer.WriteValueSafe(_drumActive);
            writer.WriteValueSafe(_drumLoopStartServerTime);
            writer.WriteValueSafe(_tempoRampStartServerTime);
            writer.WriteValueSafe(_hasDrummer);
            writer.WriteValueSafe(_drummerNetworkObjectId);
            writer.WriteValueSafe(_seraphimSlain);
        }

        private static void OnReceiveState(ulong senderClientId, FastBufferReader reader)
        {
            if (!IsServerMessage(senderClientId))
                return;

            try
            {
                bool wasCeremonyStarted = _ceremonyStarted;
                CultistRitualPhase previousPhase = _phase;
                reader.ReadValueSafe(out _active);
                reader.ReadValueSafe(out _complete);
                reader.ReadValueSafe(out _ruined);
                reader.ReadValueSafe(out _ceremonyStarted);
                reader.ReadValueSafe(out _detectionTriggered);
                reader.ReadValueSafe(out int phase);
                reader.ReadValueSafe(out _cultistsKilled);
                reader.ReadValueSafe(out _cultistsTotal);
                reader.ReadValueSafe(out _ritualPoint);
                reader.ReadValueSafe(out _progressPercent);
                reader.ReadValueSafe(out _drumPosition);
                reader.ReadValueSafe(out _drumYaw);
                reader.ReadValueSafe(out _ceremonyStartServerTime);
                reader.ReadValueSafe(out _drumActive);
                reader.ReadValueSafe(out _drumLoopStartServerTime);
                reader.ReadValueSafe(out _tempoRampStartServerTime);
                reader.ReadValueSafe(out _hasDrummer);
                reader.ReadValueSafe(out _drummerNetworkObjectId);
                if (reader.TryBeginRead(sizeof(bool)))
                    reader.ReadValue(out _seraphimSlain);
                else
                    _seraphimSlain = false;
                _phase = (CultistRitualPhase)phase;

                if (_active && _ceremonyStarted && !wasCeremonyStarted)
                    CreateLocalFire(_ritualPoint);
                if (_active && _phase == CultistRitualPhase.Stare && previousPhase != CultistRitualPhase.Stare)
                    PlayDetectionSuspense();
                if (!_active)
                    DestroyLocalFire();
                UpdateLocalCeremonyAudio();
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts.Cult] Failed reading state message: {e.Message}");
            }
        }

        internal static bool IsRitualPhase(CultistRitualPhase phase)
        {
            return phase == CultistRitualPhase.Phase1Idle
                || phase == CultistRitualPhase.Phase2RedPray
                || phase == CultistRitualPhase.Phase3AllPray;
        }

        private static bool TrySampleNavMesh(Vector3 origin, float maxDistance, out Vector3 position)
        {
            if (NavMesh.SamplePosition(origin, out NavMeshHit hit, maxDistance, NavMesh.AllAreas))
            {
                position = hit.position;
                return true;
            }

            position = default;
            return false;
        }

        /// <summary>Cached for the round: entrances do not move once the dungeon is generated, and the
        /// placement job asked for this inside its candidate loop (WP-A5). Cleared by
        /// <see cref="ResetRunState"/>.</summary>
        private static bool _cachedOutsideMainValid;
        private static Vector3 _cachedOutsideMain;

        private static Vector3 FindOutsideMainEntrancePosition()
        {
            if (_cachedOutsideMainValid)
                return _cachedOutsideMain;

            Vector3 resolved = ResolveOutsideMainEntrancePosition();
            _cachedOutsideMain = resolved;
            _cachedOutsideMainValid = true;
            return resolved;
        }

        private static Vector3 ResolveOutsideMainEntrancePosition()
        {
            EntranceTeleport best = null;
            foreach (EntranceTeleport entrance in Y4NGZCore.Moons.RoundEntranceCache.GetOrScan())
            {
                if (entrance != null && entrance.entranceId == 0 && entrance.isEntranceToBuilding)
                {
                    best = entrance;
                    break;
                }
            }
            if (best != null)
                return best.entrancePoint != null ? best.entrancePoint.position : best.transform.position;

            try
            {
                return RoundManager.FindMainEntrancePosition();
            }
            catch
            {
                return StartOfRound.Instance?.elevatorTransform != null ? StartOfRound.Instance.elevatorTransform.position : Vector3.zero;
            }
        }

        private static bool IsRoundRuntimeActive()
        {
            var start = StartOfRound.Instance;
            return start != null
                && !start.inShipPhase
                && !start.shipIsLeaving
                && start.shipHasLanded;
        }

        private static bool IsServer()
        {
            return RoundManager.Instance != null && RoundManager.Instance.IsServer;
        }

        private static bool IsServerMessage(ulong senderClientId)
        {
            return senderClientId == NetworkManager.ServerClientId;
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        /// <summary>Allocation-free replacement for the old
        /// <c>FormatColliderName(collider).ToLowerInvariant().Contains(token)</c>: the tokens cannot
        /// span the "parent/object" separator, so testing each name part case-insensitively is the
        /// same predicate without the two strings per collider.</summary>
        private static bool ColliderNameContains(Collider collider, params string[] tokens)
        {
            if (collider == null)
                return false;

            GameObject obj = collider.gameObject;
            string objectName = obj != null ? obj.name : collider.name;
            Transform parent = collider.transform != null ? collider.transform.parent : null;
            string parentName = parent != null ? parent.name : null;

            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i];
                if (objectName != null && objectName.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                if (parentName != null && parentName.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        private static string FormatColliderName(Collider collider)
        {
            if (collider == null)
                return "unknown";
            string objectName = collider.gameObject != null ? collider.gameObject.name : collider.name;
            string parentName = collider.transform != null && collider.transform.parent != null ? collider.transform.parent.name : string.Empty;
            return string.IsNullOrWhiteSpace(parentName) ? objectName : $"{parentName}/{objectName}";
        }
    }
}
