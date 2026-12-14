using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Experience.Scan;

namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    /// <summary>
    /// The scan reveal's Unity side. On the local player's accepted scan press it requests a
    /// <see cref="ObjectiveOutlineOwner.Reveal"/> outline, held <see cref="ObjectiveScanRevealPolicy.HoldSeconds"/>,
    /// on each candidate <see cref="ObjectiveScanRevealPolicy.Reveals"/> places within the objective scan range
    /// and inside the scan tube. Candidates are the unfound targets of the locate row the pity timer last
    /// sampled (<see cref="ObjectiveHintRuntime.CopyUnfoundTargets"/>) and every sealed military cache
    /// (<see cref="MoonContractState.CopyObjectiveCaches"/>). Local to the scanning player: nothing is sent and
    /// nothing is marked found. Requires Objective Hints / Enabled; the hint runtime's frame removes the
    /// outlines when that is off, the player is gone or the camera changed.
    /// </summary>
    internal static class ObjectiveScanRevealRuntime
    {
        private static readonly List<Component> Candidates = new List<Component>(8);

        /// <summary>The <c>PingScan_performed</c> postfix, with <c>playerPingingScan</c> read before the original.</summary>
        internal static void OnScanPinged(HUDManager hud, float? pingBefore)
        {
            if (!ObjectiveScanRevealPolicy.Accepted(pingBefore, hud.playerPingingScan)
                || ContractsBootstrap.ObjectiveHintsEnabled == null || !ContractsBootstrap.ObjectiveHintsEnabled.Value)
                return;

            GameNetworkManager network = GameNetworkManager.Instance;
            PlayerControllerB local = network != null ? network.localPlayerController : null;
            if (local == null || !local.isPlayerControlled || local.isPlayerDead)
                return;
            Camera camera = local.gameplayCamera;
            if (camera == null || !camera.enabled)
                return;

            try
            {
                if (ObjectiveScanRevealPolicy.RevealsLocateRow(MoonContractState.GetCurrentContract()))
                    ObjectiveHintRuntime.CopyUnfoundTargets(Candidates);
                MoonContractState.CopyObjectiveCaches(Candidates);

                float now = Time.unscaledTime;
                float range = ScanNodePolicy.MaxRange(ScanNodeRole.Objective);
                Vector3 feet = local.transform.position;
                Transform eye = camera.transform;
                for (int i = 0; i < Candidates.Count; i++)
                {
                    Component target = Candidates[i];
                    if (target == null || !target.gameObject.activeInHierarchy)
                        continue;

                    Vector3 point = ContractObjectiveLocateSight.ResolveHintWorldPosition(target);
                    if (ObjectiveScanRevealPolicy.Reveals(feet, eye.position, eye.forward, point, range))
                        ObjectiveHintOutlines.Request(ObjectiveOutlineOwner.Reveal, camera, target, now, now + ObjectiveScanRevealPolicy.HoldSeconds);
                }
            }
            finally
            {
                Candidates.Clear();
            }
        }
    }

    /// <summary>
    /// The scan press, read on both sides and never blocked or changed: the prefix runs first, so it reads the
    /// ping timer before any other prefix; the postfix runs last, after the original or after a prefix that
    /// skipped it.
    /// </summary>
    [HarmonyPatch]
    internal static class ObjectiveScanRevealPatch
    {
        private static bool _failureLogged;

        [HarmonyPatch(typeof(HUDManager), "PingScan_performed")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(HUDManager __instance, out float? __state)
        {
            __state = __instance.playerPingingScan;
        }

        [HarmonyPatch(typeof(HUDManager), "PingScan_performed")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(HUDManager __instance, float? __state)
        {
            try
            {
                ObjectiveScanRevealRuntime.OnScanPinged(__instance, __state);
            }
            catch (Exception e)
            {
                if (_failureLogged)
                    return;
                _failureLogged = true;
                ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Scan reveal failed: {e}");
            }
        }
    }
}
