using System;
using System.Collections.Generic;
using System.Linq;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.BlackoutAudit;
using Y4NGZCore.Diagnostics;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private static bool _blackoutPowerForced;
        private static bool _blackoutForceInProgress;
        private static float _blackoutNextPowerForceTime;

        private static float _blackoutZoneEnforceUntil;
        private static float _blackoutNextAmbientPulseTime;
        private static float _blackoutAmbientPulseEndTime;
        private static int _blackoutAmbientPulseZoneIndex = -1;

        private static readonly Dictionary<Light, BlackoutNightVisionState> BlackoutSuppressedNightVision =
            new Dictionary<Light, BlackoutNightVisionState>();
        // The NightVision sweep is cursor-sliced across RoundManager.Update passes instead of
        // walking all 32 player slots in one frame; the end state is the same, only the per-frame
        // cost is bounded.
        private const int BlackoutNightVisionSlotsPerPass = 4;
        private static int _blackoutNightVisionSweepCursor;

        private static int GetBlackoutAmbientFlickerIntervalSecondsForCurrentMoon()
        {
            return Mathf.Clamp(ContractsBootstrap.BlackoutBalance.ForRisk(GetCurrentRiskTier()).AmbientFlickerIntervalSeconds.Value, 20, 180);
        }

        // A restored zone powers first and replays the Flicker stagger a beat later on every
        // machine: vanilla only ever flickers lights that are already lit
        // (RoundManager.FlickerPoweredLights walks the animators in four staggered batches 50 ms
        // apart), and clients restoring off the host snapshot get no trigger from the host.
        private const float BlackoutRestoreFlickerDelaySeconds = 0.2f;
        private const float BlackoutRestoreFlickerBatchSeconds = 0.05f;
        private const int BlackoutRestoreFlickerBatches = 4;
        private static readonly List<int> _blackoutRestoreFlickerZones = new List<int>();
        private static float _blackoutRestoreFlickerNextTime;
        private static int _blackoutRestoreFlickerBatch;

        private static void BeginBlackoutRestoreFlicker(BlackoutBreakerZone zone)
        {
            if (zone == null || zone.Fixtures.Count == 0 || _blackoutRestoreFlickerZones.Contains(zone.Index))
                return;

            if (_blackoutRestoreFlickerZones.Count == 0)
            {
                _blackoutRestoreFlickerBatch = 0;
                _blackoutRestoreFlickerNextTime = Time.time + BlackoutRestoreFlickerDelaySeconds;
            }

            _blackoutRestoreFlickerZones.Add(zone.Index);
        }

        private static void ClearBlackoutRestoreFlicker()
        {
            _blackoutRestoreFlickerZones.Clear();
            _blackoutRestoreFlickerBatch = 0;
            _blackoutRestoreFlickerNextTime = 0f;
        }

        private static void PumpBlackoutRestoreFlicker()
        {
            if (_blackoutRestoreFlickerZones.Count == 0 || Time.time < _blackoutRestoreFlickerNextTime)
                return;

            int batch = _blackoutRestoreFlickerBatch;
            foreach (int zoneIndex in _blackoutRestoreFlickerZones)
            {
                BlackoutBreakerZone zone = BlackoutBreakerZones.FirstOrDefault(z => z != null && z.Index == zoneIndex);
                if (zone == null)
                    continue;

                // Same slicing as vanilla: batch n covers the fixtures from the previous
                // batch's end up to count / (batches - n), so the last batch reaches the end.
                int count = zone.Fixtures.Count;
                int from = batch == 0 ? 0 : count / (BlackoutRestoreFlickerBatches - batch + 1);
                int to = count / (BlackoutRestoreFlickerBatches - batch);
                for (int i = from; i < to && i < count; i++)
                {
                    Animator animator = zone.Fixtures[i]?.Animator;
                    if (animator != null)
                        animator.SetTrigger("Flicker");
                }
            }

            _blackoutRestoreFlickerBatch++;
            if (_blackoutRestoreFlickerBatch >= BlackoutRestoreFlickerBatches)
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts] Blackout restore flicker played for zone(s) {string.Join(", ", _blackoutRestoreFlickerZones.Select(i => i + 1))}.");
                ClearBlackoutRestoreFlicker();
                return;
            }

            _blackoutRestoreFlickerNextTime = Time.time + BlackoutRestoreFlickerBatchSeconds;
        }

        private static void MarkBlackoutZoneStateDirty(float seconds = 0.75f)
        {
            _blackoutZoneEnforceUntil = Mathf.Max(_blackoutZoneEnforceUntil, Time.time + Mathf.Max(0.1f, seconds));
            _blackoutNextPowerForceTime = 0f;
        }

        private static void ScheduleNextBlackoutAmbientFlicker()
        {
            if (BlackoutBreakerZones.Count == 0)
                return;

            int total = Mathf.Max(1, BlackoutBreakerZones.Count);
            int restored = BlackoutBreakerZones.Count(zone => zone.Restored);
            float progress = Mathf.Clamp01((float)restored / total);
            float interval = GetBlackoutAmbientFlickerIntervalSecondsForCurrentMoon();
            interval *= Mathf.Lerp(1f, 0.65f, progress);
            interval *= UnityEngine.Random.Range(0.9f, 1.1f);
            _blackoutNextAmbientPulseTime = Time.time + Mathf.Max(20f, interval);
        }

        // Surge stutter pattern in seconds from pulse start: lit, dark, lit,
        // dark, lit-until-end. Three visible strikes inside two seconds, so a player who
        // glances up during any of them sees the wing try to come back.
        private static readonly float[] BlackoutSurgePatternEdges = { 0.22f, 0.34f, 0.80f, 0.95f };
        private static float _blackoutAmbientPulseStartTime;
        private const float BlackoutSurgePlayerBiasRadius = 14f;
        private const float BlackoutSurgePlayerBiasChance = 0.75f;

        private static bool IsBlackoutSurgeLit(float elapsed)
        {
            // Segment index 0 lit, 1 dark, 2 lit, 3 dark, 4 lit.
            int segment = 0;
            for (int i = 0; i < BlackoutSurgePatternEdges.Length; i++)
            {
                if (elapsed >= BlackoutSurgePatternEdges[i])
                    segment = i + 1;
            }

            return (segment & 1) == 0;
        }

        /// <summary>
        /// Host-only scheduling, so host and clients surge the same zones at the same times.
        /// Clients only expire the pulse the host told them about.
        /// </summary>
        private static void UpdateBlackoutAmbientFlicker()
        {
            if (BlackoutBreakerZones.Count == 0 || _blackoutCompleted)
                return;
            if (RoundManager.Instance != null && RoundManager.Instance.powerOffPermanently)
                return;

            float now = Time.time;
            if (_blackoutAmbientPulseZoneIndex >= 0)
            {
                if (now >= _blackoutAmbientPulseEndTime)
                {
                    _blackoutAmbientPulseZoneIndex = -1;
                    ApplyBlackoutZonePowerState();
                }
                return;
            }

            if (NetworkManager.Singleton?.IsServer != true)
                return;

            if (now < _blackoutNextAmbientPulseTime)
                return;

            var darkZones = BlackoutBreakerZones.Where(zone => !zone.Restored && zone.Fixtures.Count > 0).ToList();
            if (darkZones.Count == 0)
                return;

            // Bias toward a wing with a player in it: the surge is meant to be seen, and a
            // pulse in an empty wing is a log line and nothing else.
            BlackoutBreakerZone zone = null;
            if (UnityEngine.Random.value < BlackoutSurgePlayerBiasChance)
            {
                var occupied = darkZones.Where(IsBlackoutZoneOccupied).ToList();
                if (occupied.Count > 0)
                    zone = occupied[UnityEngine.Random.Range(0, occupied.Count)];
            }
            zone ??= darkZones[UnityEngine.Random.Range(0, darkZones.Count)];

            float duration = UnityEngine.Random.Range(1.4f, 2.2f);
            BeginBlackoutSurge(zone.Index, duration, "host schedule");
            SendBlackoutSurge(zone.Index, duration);
            ScheduleNextBlackoutAmbientFlicker();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout ambient surge pulsed zone {zone.Index + 1}/{BlackoutBreakerZones.Count} ({zone.Fixtures.Count} fixture(s)) for {duration:0.##}s; next window ~{_blackoutNextAmbientPulseTime - now:0}s.");
        }

        private static bool IsBlackoutZoneOccupied(BlackoutBreakerZone zone)
        {
            var players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null || zone == null)
                return false;

            float radiusSq = BlackoutSurgePlayerBiasRadius * BlackoutSurgePlayerBiasRadius;
            foreach (var player in players)
            {
                if (player == null || !player.isPlayerControlled || player.isPlayerDead || !player.isInsideFactory)
                    continue;

                Vector3 position = player.transform.position;
                foreach (BlackoutPoweredFixture fixture in zone.Fixtures)
                {
                    if ((fixture.Position - position).sqrMagnitude <= radiusSq)
                        return true;
                }
            }

            return false;
        }

        /// <summary>Starts a surge locally: same call on the host after scheduling and on a
        /// client after the message lands. The zone's fixtures get the animator flicker and
        /// the breaker plays its switch clip as the audible cue.</summary>
        private static void BeginBlackoutSurge(int zoneIndex, float duration, string source)
        {
            BlackoutBreakerZone zone = BlackoutBreakerZones.FirstOrDefault(z => z != null && z.Index == zoneIndex);
            if (zone == null || zone.Restored || _blackoutCompleted)
                return;

            float now = Time.time;
            _blackoutAmbientPulseZoneIndex = zone.Index;
            _blackoutAmbientPulseStartTime = now;
            _blackoutAmbientPulseEndTime = now + Mathf.Clamp(duration, 0.5f, 4f);
            TriggerBlackoutZoneFlicker(zone);
            ApplyBlackoutZonePowerState();
            MarkBlackoutZoneStateDirty(duration + 0.2f);

            BreakerBox breaker = zone.Breaker;
            if (breaker != null && breaker.thisAudioSource != null)
            {
                // B6-F19: play an electrical arc/surge cue instead of reusing the lever switch clack.
                AudioClip surgeClip = BlackoutBreakerDistressEffect.ResolveElectricalSparkClip() ?? breaker.switchPowerSFX;
                if (surgeClip != null)
                    breaker.thisAudioSource.PlayOneShot(surgeClip, 0.85f);
            }

            if (!string.Equals(source, "host schedule", StringComparison.Ordinal))
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts] Blackout ambient surge applied from {source}: zone {zone.Index + 1}/{BlackoutBreakerZones.Count} for {duration:0.##}s.");
        }

        private static void SendBlackoutSurge(int zoneIndex, float duration)
        {
            CustomMessagingManager manager = NetworkManager.Singleton?.CustomMessagingManager;
            if (manager == null || NetworkManager.Singleton?.IsServer != true)
                return;

            using (var writer = new FastBufferWriter(sizeof(int) + sizeof(float), Allocator.Temp))
            {
                writer.WriteValueSafe(zoneIndex);
                writer.WriteValueSafe(duration);
                manager.SendNamedMessageToAll(BlackoutSurgeMessage, writer);
            }
        }

        private static void OnBlackoutSurge(ulong senderClientId, FastBufferReader reader)
        {
            if (senderClientId != NetworkManager.ServerClientId) return;
            if (NetworkManager.Singleton?.IsServer == true) return;

            reader.ReadValueSafe(out int zoneIndex);
            reader.ReadValueSafe(out float duration);
            if (GetCurrentContract() != MoonContractType.BlackoutAudit || _blackoutUnsupportedThisRound)
                return;

            BeginBlackoutSurge(zoneIndex, duration, "host surge message");
        }

        private static void MaintainBlackoutPlayerNightVisionOff()
        {
            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController
                ?? StartOfRound.Instance?.localPlayerController;

            // The local player is swept every pass: its NightVision is the one light
            // that would visibly defeat the blackout on this machine, so it never waits
            // for its slot in the sliced walk below.
            if (localPlayer != null)
                SuppressBlackoutNightVision(localPlayer.nightVision);

            var players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null || players.Length == 0)
            {
                _blackoutNightVisionSweepCursor = 0;
                return;
            }

            // The remaining slots are walked a few per pass with a wrapping
            // cursor instead of all 32 in the audit's first frame. The cursor keeps
            // wrapping while the audit runs, so every slot is still swept (and
            // re-swept for players who join or respawn) within a handful of frames.
            int slots = Mathf.Min(BlackoutNightVisionSlotsPerPass, players.Length);
            for (int i = 0; i < slots; i++)
            {
                if (_blackoutNightVisionSweepCursor >= players.Length)
                    _blackoutNightVisionSweepCursor = 0;

                PlayerControllerB player = players[_blackoutNightVisionSweepCursor++];
                if (player == null || player == localPlayer)
                    continue;

                SuppressBlackoutNightVision(player.nightVision);
            }
        }

        private static void SuppressBlackoutNightVision(Light nightVision)
        {
            if (nightVision == null)
                return;

            if (!BlackoutSuppressedNightVision.ContainsKey(nightVision))
            {
                BlackoutSuppressedNightVision[nightVision] = new BlackoutNightVisionState(nightVision);
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Blackout Audit suppressed player NightVision light '{GetTransformPath(nightVision.transform)}' (intensity={nightVision.intensity:0.###}, range={nightVision.range:0.###}, enabled={nightVision.enabled}).");
            }

            nightVision.enabled = false;
            nightVision.intensity = 0f;
            nightVision.range = 0f;
        }

        private static void RestoreBlackoutPlayerNightVision()
        {
            if (BlackoutSuppressedNightVision.Count == 0)
                return;

            int restored = 0;
            foreach (var pair in BlackoutSuppressedNightVision.ToList())
            {
                Light light = pair.Key;
                if (light == null)
                    continue;

                BlackoutNightVisionState state = pair.Value;
                light.intensity = state.Intensity;
                light.range = state.Range;
                light.enabled = state.Enabled;
                restored++;
            }

            BlackoutSuppressedNightVision.Clear();
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout Audit restored {restored} player NightVision light(s).");
        }

        private static void MaintainBlackoutPowerOff()
        {
            if (BlackoutBreakerZones.Count > 0)
            {
                float now = Time.time;
                if (now < _blackoutNextPowerForceTime && now >= _blackoutZoneEnforceUntil)
                    return;

                ApplyBlackoutZonePowerState(allowImmediateDistressAttach: false);
                _blackoutPowerForced = true;
                _blackoutNextPowerForceTime = now + (now < _blackoutZoneEnforceUntil ? 0.1f : 1f);
                return;
            }

            if (Time.time < _blackoutNextPowerForceTime)
                return;

            ForceBlackoutPowerOff(playEffects: !_blackoutPowerForced, syncBreaker: !_blackoutPowerForced);
            _blackoutPowerForced = true;
            _blackoutNextPowerForceTime = Time.time + 1f;
        }

        internal static void ForceCurrentBlackoutPowerOff(string reason, bool validateSupport = true)
        {
            MoonContractType currentContract = GetCurrentContract();
            if (currentContract != MoonContractType.BlackoutAudit)
            {
                ClearInactiveBlackoutState($"blackout force skipped during {reason}; active contract is {currentContract}");
                return;
            }

            if (_blackoutCompleted || _blackoutUnsupportedThisRound)
                return;
            if (validateSupport && !IsBlackoutRuntimeSupported())
                return;

            if (BlackoutBreakerZones.Count > 0)
            {
                ApplyBlackoutZonePowerState();
                MarkBlackoutZoneStateDirty();
                _blackoutPowerForced = true;
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout zone power re-applied ({reason}): {GetCurrentContractDebugContext()}.");
                return;
            }

            ForceBlackoutPowerOff(playEffects: false, syncBreaker: !_blackoutPowerForced);
            _blackoutPowerForced = true;
            _blackoutNextPowerForceTime = Time.time + 1f;
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout power forced off ({reason}): {GetCurrentContractDebugContext()}.");
        }

        internal static void LogInteriorPowerState(string reason)
        {
            try
            {
                var round = RoundManager.Instance;
                if (round == null)
                    return;

                int poweredLights = 0;
                int enabledLights = 0;
                if (round.allPoweredLights != null)
                {
                    poweredLights = round.allPoweredLights.Count;
                    for (int i = 0; i < round.allPoweredLights.Count; i++)
                    {
                        Light light = round.allPoweredLights[i];
                        if (light != null && light.enabled)
                            enabledLights++;
                    }
                }

                // Light.enabled stays true when vanilla darkens the interior through
                // the fixture animators' "on" bool, so an enabled-light count alone cannot
                // tell dark-via-animator apart from lit. Count the animator state too.
                int poweredAnimators = 0;
                int animatorsOn = 0;
                if (round.allPoweredLightsAnimators != null)
                {
                    poweredAnimators = round.allPoweredLightsAnimators.Count;
                    for (int i = 0; i < round.allPoweredLightsAnimators.Count; i++)
                    {
                        Animator animator = round.allPoweredLightsAnimators[i];
                        if (animator == null)
                            continue;

                        if (animator.GetBool("on"))
                            animatorsOn++;
                    }
                }

                BreakerBox breaker = UnityEngine.Object.FindObjectOfType<BreakerBox>();
                string breakerState = breaker != null
                    ? $"breakerOn={breaker.isPowerOn}, leversOff={breaker.leversSwitchedOff}"
                    : "breaker=<none>";

                string flowName = "<unknown>";
                try
                {
                    flowName = round.dungeonGenerator?.Generator?.DungeonFlow?.name ?? "<unknown>";
                }
                catch
                {
                }

                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts] Interior power audit ({reason}): {GetCurrentContractDebugContext()}, flow='{flowName}', poweredLights={enabledLights}/{poweredLights}, poweredAnimatorsOn={animatorsOn}/{poweredAnimators}, {breakerState}.");
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogDebug($"[MoonContracts] Interior power audit skipped ({reason}): {e.Message}");
            }
        }

        private static void ForceBlackoutPowerOff(bool playEffects, bool syncBreaker, bool allowImmediateDistressAttach = true)
        {
            if (_blackoutForceInProgress)
                return;

            _blackoutForceInProgress = true;
            try
            {
                if (syncBreaker)
                {
                    IEnumerable<BreakerBox> breakers = BlackoutBreakerZones.Count > 0
                        ? BlackoutBreakerZones.Select(zone => zone.Breaker)
                        : new[] { UnityEngine.Object.FindObjectOfType<BreakerBox>() };
                    foreach (BreakerBox breaker in breakers)
                    {
                        if (breaker == null)
                            continue;

                        _blackoutBreaker = breaker;
                        try
                        {
                            SwitchBlackoutBreakerOff(breaker);
                            BlackoutBreakerZone zone = FindBlackoutBreakerZone(breaker);
                            if (zone != null)
                                zone.Restored = false;
                        }
                        catch (Exception e)
                        {
                            WarnBlackoutBreakerSwitchFailed(breaker, "init", e);
                        }
                    }
                }

                var round = RoundManager.Instance;
                if (round == null)
                    return;

                EnsurePoweredLightListsRefreshed(round);

                if (playEffects && round.IsServer)
                    round.SwitchPower(on: false);
                else if (playEffects)
                    round.TurnOnAllLights(on: false);

                SetPoweredLightAnimators(on: false);
                SetPoweredLights(on: false);
                if (BlackoutBreakerZones.Count > 0)
                    ApplyBlackoutZonePowerState(allowImmediateDistressAttach);

                if (playEffects)
                    round.FlickerLights(flickerFlashlights: true);
            }
            finally
            {
                _blackoutForceInProgress = false;
            }
        }

        /// <summary>Puts a breaker box back to the audit's starting state: levers down, power off.
        /// The host's commit runs it on every zone box, and a client runs it on every box its
        /// first host snapshot does not mark restored.</summary>
        private static void SwitchBlackoutBreakerOff(BreakerBox breaker)
        {
            if (breaker.breakerSwitches != null && breaker.breakerSwitches.Length > 3)
            {
                breaker.SetSwitchesOff();
                breaker.leversSwitchedOff = Mathf.Max(1, breaker.leversSwitchedOff);
            }
            else if (breaker.breakerSwitches != null && breaker.breakerSwitches.Length > 0)
            {
                // A3-F14: vanilla SetSwitchesOff assumes >3 levers and skips smaller modded boxes.
                // Manually flip all available switches down so leversSwitchedOff matches actual levers.
                int switchedDown = 0;
                for (int i = 0; i < breaker.breakerSwitches.Length; i++)
                {
                    Animator sw = breaker.breakerSwitches[i];
                    if (sw == null)
                        continue;

                    AnimatedObjectTrigger trigger = sw.GetComponent<AnimatedObjectTrigger>();
                    if (trigger != null)
                        trigger.SetBoolOnClientOnly(false);
                    else
                        sw.SetBool("turnedLeft", false);
                    switchedDown++;
                }

                breaker.leversSwitchedOff = Mathf.Max(1, switchedDown);
            }
            else
            {
                breaker.leversSwitchedOff = Mathf.Max(1, breaker.leversSwitchedOff);
            }

            breaker.isPowerOn = false;
        }

        /// <summary>One Warning per round per stage when a breaker box's levers cannot be reset.</summary>
        private static void WarnBlackoutBreakerSwitchFailed(BreakerBox breaker, string stage, Exception e)
        {
            if (!LogGate.Once("Contracted.Blackout.breakerSwitch." + stage))
                return;

            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts] Breaker box '{(breaker != null ? breaker.name : "<null>")}' lever reset threw {e.GetType().Name} during {stage}: {e.Message}; "
                + "that box keeps its prefab lever and power state, so the Blackout lever count can be wrong; check the interior's breaker box prefab for missing lever animators.");
        }

        private static void RestoreBlackoutPower(string source = null)
        {
            _blackoutPowerForced = false;
            _blackoutNextPowerForceTime = 0f;
            _blackoutZoneEnforceUntil = 0f;
            _blackoutAmbientPulseZoneIndex = -1;
            RestoreBlackoutPlayerNightVision();

            IEnumerable<BreakerBox> breakers = BlackoutBreakerZones.Count > 0
                ? BlackoutBreakerZones.Select(zone => zone.Breaker)
                : new[] { UnityEngine.Object.FindObjectOfType<BreakerBox>() };
            foreach (BreakerBox breaker in breakers)
            {
                if (breaker == null)
                    continue;
                breaker.leversSwitchedOff = 0;
                breaker.isPowerOn = true;
                if (breaker.breakerBoxHum != null && !breaker.breakerBoxHum.isPlaying)
                    breaker.breakerBoxHum.Play();
            }
            foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
            {
                zone.Restored = true;
                UpdateBlackoutBreakerDistressEffect(zone, distressed: false);
            }

            var round = RoundManager.Instance;
            if (round == null)
                return;

            // A3-F3: respect vanilla apparatus pull (powerOffPermanently); do not relight the
            // facility when power has been permanently disconnected, while still clearing distress
            // effects and restoring player night vision.
            if (round.powerOffPermanently)
            {
                ApplyBlackoutZonePowerState();
                if (!string.IsNullOrWhiteSpace(source))
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout Audit completed via {source} while facility power is permanently off (apparatus pulled); leaving interior lights dark.");
                return;
            }

            if (round.IsServer)
                round.SwitchPower(on: true);
            else
                round.TurnOnAllLights(on: true);

            SetPoweredLightAnimators(on: true);
            SetPoweredLights(on: true);
            // A3-F4: also relight untagged BlackoutPoweredFixtures that Blackout dimmed directly
            // and are not part of RoundManager.allPoweredLights.
            for (int i = 0; i < BlackoutPoweredFixtures.Count; i++)
                SetBlackoutFixturePowered(BlackoutPoweredFixtures[i], true);
            round.FlickerLights(flickerFlashlights: true);
            if (!string.IsNullOrWhiteSpace(source))
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout Audit restored full facility power via {source}.");
        }
    }
}
