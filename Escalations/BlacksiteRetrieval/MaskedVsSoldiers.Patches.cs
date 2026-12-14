using HarmonyLib;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// #1702 S9: the two MaskedPlayerEnemy hooks MaskedVsSoldiers needs. The lease's own interval gate is
    /// BlacksiteVanillaStrategyPatches' (the Masked row is LeasedMotor); its Update is deliberately not gated.
    /// </summary>
    [HarmonyPatch]
    internal static class MaskedVsSoldiersPatches
    {
        // Every peer: the turned soldier's look (#1788 S3), then the kill pose from the soldier's replicated hold, after
        // vanilla's own Update. The look runs first: MaskedVsSoldiers.AfterUpdate returns early once no soldier lives.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(MaskedPlayerEnemy), nameof(MaskedPlayerEnemy.Update))]
        private static void AfterUpdate(MaskedPlayerEnemy __instance)
        {
            MaskedSoldierLook.AfterMaskedUpdate(__instance);
            MaskedVsSoldiers.AfterUpdate(__instance);
        }

        // The owner, after every interval. HarmonyX hands a postfix __runOriginal (false when any prefix, e.g.
        // ShipSystems' battery route, skipped the original), so the route wins without naming its types.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(MaskedPlayerEnemy), nameof(MaskedPlayerEnemy.DoAIInterval))]
        private static void AfterInterval(MaskedPlayerEnemy __instance, bool __runOriginal) => MaskedVsSoldiers.AfterInterval(__instance, __runOriginal);
    }
}
