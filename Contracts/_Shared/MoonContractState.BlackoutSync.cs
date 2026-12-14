using System;
using System.Collections.Generic;
using System.Linq;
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
        private const float BlackoutUnresolvedWarnSeconds = 30f;
        /// <summary>Realtime this round's first Blackout zone snapshot with an unresolved breaker arrived; negative when none is waiting.</summary>
        private static float _blackoutUnresolvedSince = -1f;

        // Blackout zone membership and restore state are computed host-side and
        // pushed over the same weave-free named-message channel as assignments;
        // clients only ever apply. Light writes stay local: MaintainBlackoutPowerOff
        // re-applies zone power every ~1s on every machine once the flags agree.
        private static void SendBlackoutZoneSnapshot()
        {
            if (BlackoutBreakerZones.Count == 0 && !_blackoutCompleted)
                return;
            CustomMessagingManager manager = NetworkManager.Singleton?.CustomMessagingManager;
            if (manager == null || NetworkManager.Singleton?.IsServer != true)
                return;

            using (var writer = new FastBufferWriter(
                sizeof(byte) + sizeof(int) + BlackoutBreakerZones.Count * (sizeof(ulong) + sizeof(byte)), Allocator.Temp))
            {
                writer.WriteValueSafe(_blackoutCompleted ? (byte)1 : (byte)0);
                writer.WriteValueSafe(BlackoutBreakerZones.Count);
                foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
                {
                    NetworkObject networkObject = zone?.Breaker != null
                        ? zone.Breaker.GetComponentInParent<NetworkObject>()
                        : null;
                    writer.WriteValueSafe(networkObject != null ? networkObject.NetworkObjectId : 0UL);
                    writer.WriteValueSafe(zone != null && zone.Restored ? (byte)1 : (byte)0);
                }
                manager.SendNamedMessageToAll(BlackoutZoneSnapshotMessage, writer);
            }
        }

        /// <summary>
        /// A client waiting a moment for the host's breakers to replicate is healthy. The first
        /// unresolved snapshot of the round starts a clock; one Warning per round follows once the
        /// wait passes <see cref="BlackoutUnresolvedWarnSeconds"/>. Nothing is built before that.
        /// </summary>
        private static void NoteBlackoutZonesUnresolved(List<BreakerBox> breakers)
        {
            float now = Time.realtimeSinceStartup;
            if (_blackoutUnresolvedSince < 0f)
            {
                _blackoutUnresolvedSince = now;
                return;
            }

            if (now - _blackoutUnresolvedSince < BlackoutUnresolvedWarnSeconds || !LogGate.Once("Contracted.Blackout.zonesUnresolved"))
                return;

            int unresolved = 0;
            for (int i = 0; i < breakers.Count; i++)
            {
                if (breakers[i] == null)
                    unresolved++;
            }

            ContractsBootstrap.Log?.LogWarning(
                $"[MoonContracts.Blackout] {unresolved} of {breakers.Count} Blackout breaker(s) are still not replicated {now - _blackoutUnresolvedSince:0}s after the host's first zone snapshot "
                + $"({GetCurrentContractDebugContext()}); Blackout zones are not shown on this client; check that this client runs the same Contracted version as the host.");
        }

        private static void OnBlackoutZoneSnapshot(ulong senderClientId, FastBufferReader reader)
        {
            if (senderClientId != NetworkManager.ServerClientId) return;
            if (NetworkManager.Singleton?.IsServer == true) return;

            reader.ReadValueSafe(out byte completedFlag);
            reader.ReadValueSafe(out int count);
            if (count < 0 || count > 16) return;

            var spawned = NetworkManager.Singleton?.SpawnManager?.SpawnedObjects;
            var breakers = new List<BreakerBox>(count);
            var restoredFlags = new List<bool>(count);
            bool resolvedAll = true;
            for (int i = 0; i < count; i++)
            {
                reader.ReadValueSafe(out ulong networkObjectId);
                reader.ReadValueSafe(out byte restoredFlag);
                BreakerBox breaker = null;
                if (networkObjectId != 0UL && spawned != null
                    && spawned.TryGetValue(networkObjectId, out NetworkObject networkObject)
                    && networkObject != null)
                {
                    breaker = networkObject.GetComponentInChildren<BreakerBox>(true);
                }
                if (breaker == null)
                    resolvedAll = false;
                breakers.Add(breaker);
                restoredFlags.Add(restoredFlag != 0);
            }

            if (completedFlag != 0)
            {
                if (!_blackoutCompleted)
                    CompleteBlackoutAudit("host zone snapshot");
                return;
            }

            if (count == 0 || GetCurrentContract() != MoonContractType.BlackoutAudit
                || _blackoutCompleted || _blackoutUnsupportedThisRound)
                return;
            // A breaker the host knows about has not replicated here yet; the next
            // periodic snapshot retries rather than building a diverged zone list.
            if (!resolvedAll)
            {
                NoteBlackoutZonesUnresolved(breakers);
                return;
            }
            _blackoutUnresolvedSince = -1f;

            bool matches = BlackoutBreakerZones.Count == count;
            if (matches)
            {
                for (int i = 0; i < count; i++)
                {
                    if (!ReferenceEquals(BlackoutBreakerZones[i].Breaker, breakers[i]))
                    {
                        matches = false;
                        break;
                    }
                }
            }

            if (!matches)
            {
                // The rebuild runs the same sliced fixture build the host-side init
                // uses, so a mismatching client pays the same metered cost instead of a
                // second full Light-versus-every-tile sweep in one frame. The restore flags
                // ride along with the request and are applied when the build lands.
                _blackoutSnapshotRebuildBreakers = breakers;
                _blackoutSnapshotRebuildRestored = restoredFlags;
                PumpBlackoutSnapshotRebuild();
                return;
            }

            bool restoredChanged = false;
            List<BlackoutBreakerZone> newlyRestored = null;
            for (int i = 0; i < BlackoutBreakerZones.Count && i < restoredFlags.Count; i++)
            {
                if (BlackoutBreakerZones[i].Restored != restoredFlags[i])
                {
                    BlackoutBreakerZones[i].Restored = restoredFlags[i];
                    restoredChanged = true;
                    if (restoredFlags[i])
                        (newlyRestored ??= new List<BlackoutBreakerZone>()).Add(BlackoutBreakerZones[i]);
                }
            }

            if (restoredChanged || !matches)
            {
                ApplyBlackoutZonePowerState();
                // Clients see the restore only through this snapshot, so the
                // power-on flicker has to start here or they never get one.
                if (newlyRestored != null && !_blackoutCompleted)
                {
                    foreach (BlackoutBreakerZone zone in newlyRestored)
                        BeginBlackoutRestoreFlicker(zone);
                }
                MarkBlackoutZoneStateDirty(1.25f);
                if (restoredChanged)
                    ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout zone restore flags applied from host snapshot: {BlackoutBreakerZones.Count(z => z.Restored)}/{BlackoutBreakerZones.Count} restored.");
            }
        }

        // A client zone rebuild parked until the sliced fixture build finishes.
        private static List<BreakerBox> _blackoutSnapshotRebuildBreakers;
        private static List<bool> _blackoutSnapshotRebuildRestored;

        private static bool IsBlackoutSnapshotRebuildPending => _blackoutSnapshotRebuildBreakers != null;

        private static void ClearBlackoutSnapshotRebuild()
        {
            _blackoutSnapshotRebuildBreakers = null;
            _blackoutSnapshotRebuildRestored = null;
        }

        /// <summary>Advances a parked client zone rebuild by one slice. Returns true while the
        /// rebuild owns the fixture build, so the normal init pass stands aside.</summary>
        private static bool PumpBlackoutSnapshotRebuild()
        {
            if (!IsBlackoutSnapshotRebuildPending)
                return false;

            List<BreakerBox> breakers = _blackoutSnapshotRebuildBreakers;
            if (_blackoutCompleted || _blackoutUnsupportedThisRound
                || GetCurrentContract() != MoonContractType.BlackoutAudit
                || breakers.Count == 0
                || breakers.Any(breaker => breaker == null))
            {
                // A breaker despawned mid-rebuild, or the contract moved on: drop the request
                // rather than registering a diverged zone list. The next snapshot retries.
                ResetBlackoutFixtureBuild();
                ClearBlackoutSnapshotRebuild();
                return false;
            }

            // The rebuild takes the zones over from this client's own init. A client that
            // was waiting for this snapshot has already swept its fixtures and registered nothing,
            // so the zones are registered on that fixture list instead of sweeping a second time.
            LogBlackoutInitTiming("superseded by host snapshot rebuild");
            bool sweptFixturesReady = _blackoutAwaitingHostBreakers
                && !IsBlackoutFixtureBuildInProgress
                && BlackoutPoweredFixtures.Count > 0;
            _blackoutAwaitingHostBreakers = false;
            if (!sweptFixturesReady)
            {
                if (!IsBlackoutFixtureBuildInProgress)
                    ClearBlackoutZoneState(destroySpawnedBreakers: false);

                switch (PumpBlackoutPoweredFixtureBuild())
                {
                    case BlackoutFixtureBuildResult.Pending:
                        return true;
                    case BlackoutFixtureBuildResult.Failed:
                        ClearBlackoutSnapshotRebuild();
                        return false;
                }
            }

            List<bool> restoredFlags = _blackoutSnapshotRebuildRestored;
            ClearBlackoutSnapshotRebuild();

            for (int i = 0; i < breakers.Count; i++)
                RegisterBlackoutBreakerZone(breakers[i], i, spawnedByBlackout: false);
            AssignBlackoutFixturesToZones();
            BlackoutInitMeter.NoteWorkInFrame(Time.frameCount);
            // This client's first zone set of the round. A box flipped here before the host
            // committed kept its local lever count (vanilla's counter is not networked), while the
            // host commit switched its own boxes back off; every zone the snapshot does not mark
            // restored gets the host's reset too, so the objective reads that derive restores from
            // the lever count agree with the host.
            bool firstZoneSet = !_blackoutInitialized;
            _blackoutInitialized = true;
            _blackoutBreaker = BlackoutBreakerZones.Count > 0 ? BlackoutBreakerZones[0].Breaker : null;

            for (int i = 0; i < BlackoutBreakerZones.Count && restoredFlags != null && i < restoredFlags.Count; i++)
                BlackoutBreakerZones[i].Restored = restoredFlags[i];

            if (firstZoneSet)
            {
                foreach (BlackoutBreakerZone zone in BlackoutBreakerZones)
                {
                    if (zone.Restored || zone.Breaker == null)
                        continue;

                    try
                    {
                        SwitchBlackoutBreakerOff(zone.Breaker);
                    }
                    catch (Exception e)
                    {
                        WarnBlackoutBreakerSwitchFailed(zone.Breaker, "zone rebuild", e);
                    }
                }
            }

            ApplyBlackoutZonePowerState(allowImmediateDistressAttach: false);
            MarkBlackoutZoneStateDirty(1.25f);
            ContractsBootstrap.Log?.LogInfo($"[MoonContracts] Blackout zones rebuilt from host snapshot ({breakers.Count} zone(s), {BlackoutPoweredFixtures.Count} fixture(s)).");
            return false;
        }
    }
}
