using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Bootstrap;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Core.Compatibility
{
    /// <summary>
    /// #1198. Read-only reflection bridge to the two Wesley types the Wesley's Moons trials are built
    /// on. Both ship in <c>WesleysInteriorTools.dll</c> (Wesley's Shenanigans), which Wesley's Moons
    /// depends on:
    /// <list type="bullet">
    /// <item><c>TrialObject</c>: the marker on every gated trial prop. The host despawns it when
    /// Wesley's [Trials] gates are off, so a live one means the trial runs this round.</item>
    /// <item><c>TriggerCounter</c>: an "(n/m)" counter; <c>TriggeredAmount</c> is raised by its own
    /// server RPC, so the host's value is the count every peer's hover tip shows.</item>
    /// </list>
    /// No compile-time reference or Wesley state writes. Reflected network-lifecycle postfixes
    /// maintain a local marker registry. A failure logs one warning and stands down only what
    /// failed: without the marker type there are no marker trials; without the counter members no
    /// counter probe resolves, which drops every trial with a counter step to reveal plus completion (0/1).
    /// </summary>
    internal static class WesleysTrialsCompat
    {
        private const string LogPrefix = "[MoonContracts.Trials]";
        private const string TrialObjectTypeName = "WesleysInteriorTools.Features.TrialObject";
        private const string TriggerCounterTypeName = "WesleysInteriorTools.Features.TriggerCounter";
        private const string VerifiedAgainstVersion = "WesleysInteriorTools 1.0.3 (Shenanigans 1.0.16), Wesley's Moons 7.0.13";

        private static bool _resolved;
        private static bool _usable;
        private static bool _countersUsable;
        private static bool _lifecyclePatchesApplied;
        private static bool _tracksSpawns;
        private static bool _seeded;
        private static bool _fallbackRefreshed;
        private static readonly List<Component> LiveTrialObjects = new List<Component>(32);
        private static readonly List<Component> SeedScratch = new List<Component>(32);

        private static Type _trialObjectType;
        private static Type _counterType;
        private static Func<object, int> _counterAmount;
        private static FieldInfo _counterEntries;

        /// <summary>Wesley's tools are loaded and the trial marker type resolved.</summary>
        internal static bool IsUsable
        {
            get
            {
                if (!_resolved)
                    EnsureResolved();
                return _usable;
            }
        }

        internal static void ResetSessionState()
        {
            LiveTrialObjects.Clear();
            SeedScratch.Clear();
            _seeded = false;
            _fallbackRefreshed = false;
            if (_resolved && _trialObjectType != null)
            {
                _usable = true;
                _countersUsable = _counterType != null && _counterAmount != null && _counterEntries != null;
            }
        }

        /// <summary>Observe only overrides declared by TrialObject, never NetworkBehaviour itself; also
        /// installs the interior side objective's RPC attribution patches, which only exist to be in
        /// place before the first Wesley RPC.</summary>
        internal static void ApplyLifecyclePatches(Harmony harmony)
        {
            WesleysInteriorToolsCompat.InstallAttributionIfLoaded();
            if (_lifecyclePatchesApplied || harmony == null || !IsUsable)
                return;

            _lifecyclePatchesApplied = true;
            _tracksSpawns = TryPatchLifecycle(harmony, "OnNetworkSpawn", nameof(OnNetworkSpawn_Postfix));
            TryPatchLifecycle(harmony, "OnNetworkDespawn", nameof(OnNetworkDespawn_Postfix));
        }

        private static bool TryPatchLifecycle(Harmony harmony, string method, string postfixName)
        {
            try
            {
                const BindingFlags DeclaredInstance = BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                MethodInfo target = _trialObjectType.GetMethod(method, DeclaredInstance, null, Type.EmptyTypes, null);
                if (target == null)
                    return false;

                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(WesleysTrialsCompat), postfixName)));
                return true;
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Could not patch TrialObject.{method}: {e.Message}");
                return false;
            }
        }

        private static void OnNetworkSpawn_Postfix(Component __instance)
        {
            if (__instance != null && !LiveTrialObjects.Contains(__instance))
                LiveTrialObjects.Add(__instance);
            // #1702: also the fallback scene seed's path, so a missing spawn patch still claims each marker.
            WesleyPropReservations.OnTrialObjectSpawned(__instance);
        }

        private static void OnNetworkDespawn_Postfix(Component __instance)
        {
            LiveTrialObjects.Remove(__instance);
            WesleyPropReservations.OnTrialObjectDespawned(__instance);
        }

        internal static void ResetRunState()
        {
            LiveTrialObjects.Clear();
            _seeded = false;
            _fallbackRefreshed = false;
        }

        /// <summary>Active, live markers from the round registry into the reused buffer. Seed once;
        /// without a spawn hook, allow one extra scene refresh on a missing/degraded trial retry.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void FindTrialObjects(List<Component> results, bool allowFallbackRefresh)
        {
            results.Clear();
            if (!IsUsable)
                return;

            if (!_seeded)
            {
                _seeded = true;
                using var timing = new MoonContractTimingScope("SideObjective.Trial.Seed");
                RefreshTrialObjects();
            }
            else if (allowFallbackRefresh && !_tracksSpawns && !_fallbackRefreshed)
            {
                _fallbackRefreshed = true;
                using var timing = new MoonContractTimingScope("SideObjective.Trial.Refresh");
                RefreshTrialObjects();
            }

            int liveCount = 0;
            for (int i = 0; i < LiveTrialObjects.Count; i++)
            {
                Component marker = LiveTrialObjects[i];
                if (marker == null)
                    continue;

                LiveTrialObjects[liveCount++] = marker;
                // Report only active markers but retain inactive ones:
                // activating a spawned object does not fire OnNetworkSpawn again.
                if (marker.gameObject.activeInHierarchy)
                    results.Add(marker);
            }

            if (liveCount < LiveTrialObjects.Count)
                LiveTrialObjects.RemoveRange(liveCount, LiveTrialObjects.Count - liveCount);
        }

        /// <summary>Claims the markers spawned before the lifecycle patch could see them. TrialObject is a
        /// NetworkBehaviour, so a marker that is not among the spawned network objects never ran its
        /// spawn and is inert.</summary>
        private static void RefreshTrialObjects()
        {
            try
            {
                using (new MoonContractTimingScope("SideObjective.Trial.SpawnedWalk"))
                    SpawnedNetworkSearch.FindAll(_trialObjectType, SeedScratch);
                for (int i = 0; i < SeedScratch.Count; i++)
                    OnNetworkSpawn_Postfix(SeedScratch[i]);
            }
            catch (Exception e)
            {
                _usable = false;
                LiveTrialObjects.Clear();
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Finding trial objects failed; trials stand down for this session: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                SeedScratch.Clear();
            }
        }

        /// <summary>The counter on <paramref name="transform"/>, or null.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static Component GetCounter(Transform transform)
        {
            if (!IsUsable || !_countersUsable || transform == null)
                return null;
            return transform.GetComponent(_counterType);
        }

        /// <summary>Host read: the count and the number of entries. False when unreadable.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryReadCounter(Component counter, out int amount, out int entries)
        {
            amount = 0;
            entries = 0;
            if (!_countersUsable || counter == null)
                return false;

            try
            {
                amount = _counterAmount(counter);
                entries = _counterEntries.GetValue(counter) is IList list ? list.Count : 0;
                return true;
            }
            catch (Exception e)
            {
                _countersUsable = false;
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Reading a trial counter failed; counter steps keep their last value this round, and trials found later fall back to reveal plus completion: {e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EnsureResolved()
        {
            if (_resolved)
                return;

            _resolved = true;
            if (!Chainloader.PluginInfos.TryGetValue(WesleysInteriorToolsCompat.PluginGuid, out var info) || info == null || info.Instance == null)
                return;

            var missing = new List<string>();
            try
            {
                Assembly assembly = info.Instance.GetType().Assembly;
                const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                _trialObjectType = assembly.GetType(TrialObjectTypeName, throwOnError: false);
                if (_trialObjectType == null || !typeof(NetworkBehaviour).IsAssignableFrom(_trialObjectType))
                {
                    missing.Add(TrialObjectTypeName);
                    _trialObjectType = null;
                }

                _counterType = assembly.GetType(TriggerCounterTypeName, throwOnError: false);
                if (_counterType == null || !typeof(Component).IsAssignableFrom(_counterType))
                {
                    missing.Add(TriggerCounterTypeName);
                    _counterType = null;
                }
                else
                {
                    FieldInfo amount = _counterType.GetField("TriggeredAmount", Instance);
                    _counterEntries = _counterType.GetField("InteractEntries", Instance);
                    if (amount == null || amount.FieldType != typeof(int))
                        missing.Add("TriggerCounter.TriggeredAmount");
                    else
                        _counterAmount = IntRef(amount);
                    if (_counterEntries == null)
                        missing.Add("TriggerCounter.InteractEntries");
                }

                _usable = _trialObjectType != null;
                _countersUsable = _counterAmount != null && _counterEntries != null;
            }
            catch (Exception e)
            {
                _usable = false;
                _countersUsable = false;
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Resolving Wesley's trial types failed; trials stay off: {e.Message}");
                return;
            }

            if (missing.Count > 0)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"{LogPrefix} Wesley's Interior Tools is present but {string.Join(", ", missing.ToArray())} did not resolve"
                    + (_usable ? " (trials run; a trial with a counter step falls back to reveal plus completion)" : " (trials stay off)")
                    + $". Verified against {VerifiedAgainstVersion}.");
            }
        }

        /// <summary>A non-boxing reader for one int field; a reflection read if the runtime cannot emit
        /// the field-ref delegate.</summary>
        private static Func<object, int> IntRef(FieldInfo field)
        {
            try
            {
                AccessTools.FieldRef<object, int> reference = AccessTools.FieldRefAccess<int>(field.DeclaringType, field.Name);
                return instance => reference(instance);
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogDebug($"{LogPrefix} No field-ref accessor for {field.Name}; reading it by reflection: {e.Message}");
                return instance => (int)field.GetValue(instance);
            }
        }
    }
}
