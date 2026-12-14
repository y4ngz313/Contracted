using HarmonyLib;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The round boundaries <see cref="ContractEffectRuntime"/> takes as Harmony patches; its
    /// session start, saved-values reset and run reset come from Core's round events
    /// (<c>ContractsBootstrap.SubscribeRoundEvents</c>). Every hook here runs on every peer;
    /// the runtime gates each one to the host itself.
    /// </summary>
    [HarmonyPatch]
    internal static class ContractEffectPatches
    {
        /// <summary>
        /// Back in orbit: vanilla has set <c>inShipPhase</c> and autosaved, and Ship Systems' grant
        /// gate can pass, so owed credits, upgrades and credit penalties are retried here. What
        /// this pays reaches the save with vanilla's next save of the game values.
        /// </summary>
        [HarmonyPatch(typeof(StartOfRound), "SetShipReadyToLand")]
        [HarmonyPostfix]
        private static void AfterShipReadyToLand()
        {
            ContractEffectRuntime.OnShipReadyToLand();
        }

        /// <summary>
        /// Every vanilla save of the game values: <c>StartOfRound.AutoSaveShipData</c> (from
        /// <c>SetShipReadyToLand</c>) and <c>GameNetworkManager.Disconnect</c>, both through
        /// <c>SaveGame</c>. The owed ledger is written only here, alongside the group credits.
        /// </summary>
        [HarmonyPatch(typeof(GameNetworkManager), "SaveGameValues")]
        [HarmonyPostfix]
        private static void AfterSaveGameValues(GameNetworkManager __instance)
        {
            ContractEffectRuntime.OnGameValuesSaved(__instance);
        }

        /// <summary>
        /// Runs after vanilla's own <c>SaveGame</c> in <c>Disconnect</c>, so the session's ledger
        /// is dropped only once that save had its chance to write it.
        /// </summary>
        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
        [HarmonyPostfix]
        private static void AfterDisconnect()
        {
            ContractEffectRuntime.OnDisconnect();
        }
    }
}
