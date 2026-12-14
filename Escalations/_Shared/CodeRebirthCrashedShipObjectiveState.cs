using System;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Interop;
namespace Y4NGZCompany.Escalations._Shared
{
    internal static class CodeRebirthCrashedShipObjectiveState
    {
        private const string CrashShipTypeName = "CodeRebirth.src.Content.Maps.OxydeCrashingShip";
        private const string TargetBackingFieldName = "<_target>k__BackingField";
        private const float SearchRadius = 14f;
        private const float TypeLookupRetrySeconds = 10f;

        private static Type _crashShipType;
        private static FieldInfo _targetField;
        private static float _nextTypeLookupTime;
        private const int MaxTypeLookupAttempts = 3;
        private static int _typeLookupAttempts;
        private static bool _typeLookupAbandoned;
        private static bool _impactPatchInstalled;
        private static bool _impactPatchFailed;
        private static Harmony _impactHarmony;
        private static bool _active;
        private static bool _searched;
        private static bool _hasKnownPosition;
        private static Vector3 _lastKnownPosition;
        // The impacted ship, which the card's scan pin is parented to.
        private static Transform _shipRoot;

        internal static bool IsActive => _active;
        /// <summary>The wreck was searched this round (the report's optional-objective count).</summary>
        internal static bool IsSearched => _searched;
        internal static string ActiveTitle => "CRASHED SHIP";

        internal static void ResetRunState()
        {
            // Per round, not per session: three assembly walks at the start of a round is cheap, and
            // a session-permanent latch would miss a CodeRebirth loaded between rounds.
            _typeLookupAttempts = 0;
            _typeLookupAbandoned = false;
            _nextTypeLookupTime = 0f;
            _active = false;
            _searched = false;
            _hasKnownPosition = false;
            _lastKnownPosition = Vector3.zero;
            _shipRoot = null;
        }

        internal static void UpdateRuntime()
        {
            // Runs only while a round is live: a session without CodeRebirth would otherwise walk
            // every loaded assembly every 10 seconds, in orbit included. The type lookup latches
            // off after a couple of early misses.
            if (!IsRoundRuntimeActive())
                return;

            EnsureImpactPatch();

            if (_active && !_searched)
                UpdateSearchState();
        }

        private static void EnsureImpactPatch()
        {
            if (_impactPatchInstalled || _impactPatchFailed)
                return;

            Type type = GetCrashShipType();
            if (type == null)
                return;

            MethodInfo onImpact = FindMethodInHierarchy(type, "OnImpact");
            MethodInfo postfix = AccessTools.Method(typeof(CodeRebirthCrashedShipObjectiveState), nameof(OxydeCrashingShipOnImpactPostfix));
            if (onImpact == null || postfix == null)
            {
                _impactPatchFailed = true;
                ContractsBootstrap.Log?.LogWarning("[MoonContracts.CodeRebirth] Could not patch OxydeCrashingShip.OnImpact; crashed ship objective disabled.");
                return;
            }

            try
            {
                _impactHarmony = new Harmony(ContractsBootstrap.PLUGIN_GUID + ".coderebirth.crashedship");
                _impactHarmony.Patch(onImpact, postfix: new HarmonyMethod(postfix));
                _impactPatchInstalled = true;
                ContractsBootstrap.Log?.LogInfo("[MoonContracts.CodeRebirth] Patched OxydeCrashingShip.OnImpact for crashed ship objectives.");
            }
            catch (Exception e)
            {
                _impactPatchFailed = true;
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts.CodeRebirth] Failed to patch OxydeCrashingShip.OnImpact; crashed ship objective disabled: {e.Message}");
            }
        }

        internal static void Unpatch()
        {
            try { _impactHarmony?.UnpatchSelf(); }
            catch { }
            _impactHarmony = null;
            _impactPatchInstalled = false;
            _impactPatchFailed = false;
        }

        internal static List<MoonContractObjective> GetActiveObjectives()
        {
            var objectives = new List<MoonContractObjective>(1);
            ReadObjectives(objectives);
            return objectives;
        }

        /// <summary>The wreck the card's scan pin marks, and the search point to mark on it: false
        /// until an impact this round left a live ship with a known position.</summary>
        internal static bool TryGetPinSubject(out Transform root, out Vector3 point)
        {
            root = _shipRoot;
            point = _lastKnownPosition;
            return root != null && _hasKnownPosition;
        }

        /// <summary>The same row written into the caller's list (cleared first), so the card
        /// section's poll reuses one buffer. The row stays readable, complete, after the search.</summary>
        internal static void ReadObjectives(List<MoonContractObjective> objectives)
        {
            objectives.Clear();
            objectives.Add(new MoonContractObjective(SideObjectiveLocalPolicy.CrashedShipSearchText, _searched ? 1 : 0, 1, key: "crashship.search"));
        }

        private static void OxydeCrashingShipOnImpactPostfix(object __instance)
        {
            NotifyCrashShipImpacted(__instance as UnityEngine.Object);
        }

        private static void NotifyCrashShipImpacted(UnityEngine.Object crashShip)
        {
            if (!IsRoundRuntimeActive() || crashShip == null || !TryGetSearchPosition(crashShip, out Vector3 searchPosition))
                return;

            _lastKnownPosition = searchPosition;
            _hasKnownPosition = true;
            // TryGetSearchPosition accepts a Component only.
            _shipRoot = crashShip is Component component ? component.transform : null;
            if (!_active)
            {
                _active = true;
                ContractsBootstrap.Log?.LogInfo($"[MoonContracts.CodeRebirth] Crashed ship impact confirmed at {FormatVector(searchPosition)}; appended contract objective.");
            }

            UpdateSearchState();
        }

        private static Type GetCrashShipType()
        {
            if (_crashShipType != null)
                return _crashShipType;
            if (_typeLookupAbandoned)
                return null;
            if (Time.time < _nextTypeLookupTime)
                return null;

            // CodeRebirth is loaded before we ever run, so a miss means it is absent. A couple of
            // early retries cover a late-loading assembly; after that the probe latches off for the
            // rest of the round instead of walking the whole AppDomain every ten seconds forever.
            // ResetRunState re-arms it, so each round gets its own three probes.
            if (++_typeLookupAttempts > MaxTypeLookupAttempts)
            {
                _typeLookupAbandoned = true;
                ContractsBootstrap.Log?.LogDebug(
                    "[MoonContracts.CodeRebirth] OxydeCrashingShip not present after "
                    + MaxTypeLookupAttempts + " probes; crashed ship objective stays off for this round.");
                return null;
            }

            _nextTypeLookupTime = Time.time + TypeLookupRetrySeconds;
            Type type = TypeLookup.Find(CrashShipTypeName);
            if (type == null)
                return null;

            _crashShipType = type;
            _targetField = FindFieldInHierarchy(type, TargetBackingFieldName);
            return _crashShipType;
        }

        private static MethodInfo FindMethodInHierarchy(Type type, string methodName)
        {
            while (type != null)
            {
                MethodInfo method = type.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (method != null)
                    return method;
                type = type.BaseType;
            }

            return null;
        }

        private static FieldInfo FindFieldInHierarchy(Type type, string fieldName)
        {
            while (type != null)
            {
                FieldInfo field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
                if (field != null)
                    return field;
                type = type.BaseType;
            }

            return null;
        }

        private static bool TryGetSearchPosition(UnityEngine.Object crashShip, out Vector3 position)
        {
            position = Vector3.zero;
            if (!(crashShip is Component component) || component.transform == null)
                return false;

            Vector3 currentPosition = component.transform.position;
            if (IsCodeRebirthHiddenParkingPosition(currentPosition))
                return false;

            position = currentPosition;
            if (TryReadTargetPosition(crashShip, out Vector3 targetPosition) && targetPosition != Vector3.zero)
                position = targetPosition;

            return true;
        }

        private static bool TryReadTargetPosition(UnityEngine.Object crashShip, out Vector3 targetPosition)
        {
            targetPosition = Vector3.zero;
            if (_targetField == null)
                return false;

            try
            {
                object value = _targetField.GetValue(crashShip);
                if (value is Vector3 vector)
                {
                    targetPosition = vector;
                    return true;
                }
            }
            catch (Exception e)
            {
                if (LogGate.Once("Contracted.CodeRebirth.targetRead"))
                    ContractsBootstrap.Log?.LogWarning($"[MoonContracts.CodeRebirth] Could not read the crashed ship's target position; the ship's own position is used: {e.Message}");
                return false;
            }

            return false;
        }

        private static string FormatVector(Vector3 vector)
        {
            return $"({vector.x:0.##}, {vector.y:0.##}, {vector.z:0.##})";
        }

        private static bool IsCodeRebirthHiddenParkingPosition(Vector3 position)
        {
            return Mathf.Abs(position.x) > 5000f
                || Mathf.Abs(position.y) > 5000f
                || Mathf.Abs(position.z) > 5000f;
        }

        private static void UpdateSearchState()
        {
            // The impact postfix reaches here outside UpdateRuntime's live-round gate. An
            // impact in the departure window, after ShipLeave's reset cleared _searched, would
            // otherwise search again and the host would credit the wreck twice for one round.
            if (_searched || !_active || !_hasKnownPosition || !IsRoundRuntimeActive())
                return;

            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null)
                return;

            foreach (PlayerControllerB player in players)
            {
                if (player == null || !player.isPlayerControlled || player.isPlayerDead)
                    continue;
                if (Vector3.Distance(player.transform.position, _lastKnownPosition) > SearchRadius)
                    continue;

                _searched = true;
                ContractsBootstrap.Log?.LogInfo("[MoonContracts.CodeRebirth] Crashed ship search objective completed.");
                // Every peer runs this search; only the host credits it, once (the _searched
                // latch), to the player who reached the wreck.
                if (SideObjectiveNetwork.IsServer)
                {
                    ContractProgressionEvents.PublishSideObjectiveCompleted(
                        ContractProgressionEventIds.SideObjectiveSourceCrashedShip, "crashship", "Crashed Ship", 1,
                        ContractProgressionEvents.ResolveClientId(player));
                }
                return;
            }
        }

        private static bool IsRoundRuntimeActive()
        {
            StartOfRound start = StartOfRound.Instance;
            return start != null
                && start.shipHasLanded
                && !start.inShipPhase
                && !start.shipIsLeaving
                && !start.travellingToNewLevel;
        }
    }
}
