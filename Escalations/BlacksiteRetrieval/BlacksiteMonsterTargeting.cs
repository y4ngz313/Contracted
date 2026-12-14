using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    // Compatibility facade retained for the existing round and soldier call sites. The lease
    // (BlacksiteVanillaMonsters) drives every monster motor; the registry keeps the passive-acquire
    // ledger of the native IVisibleThreat consumers.
    internal static class BlacksiteMonsterTargeting
    {
        internal static void Reset()
        {
            BlacksiteVanillaMonsters.Reset();
            BlacksiteMonsterCombatAdapterRegistry.Reset();
        }

        internal static void ForceAggro(EnemyAI enemy, BlacksiteSoldierAI soldier, float seconds)
        {
            if (BlacksiteMonsterCapabilities.For(enemy).LeasedMotor) BlacksiteVanillaMonsters.ForceAggro(enemy, soldier);
            else BlacksiteMonsterCombatAdapterRegistry.ForceAggro(enemy, soldier, seconds);
        }

        internal static void SignalSoldierThreat(BlacksiteSoldierAI soldier, float radius, float seconds)
        {
            // Native listeners (including Eyeless Dog) receive the gunshot at its audible origin.
            if (BlacksiteVanillaMonsters.Authority() && BlacksiteVanillaMonsters.Living(soldier))
                RoundManager.Instance?.PlayAudibleNoise(soldier.transform.position, radius, 1f);
            BlacksiteMonsterCombatAdapterRegistry.SignalSoldierThreat(soldier, radius, seconds);
        }

        internal static void UpdateRuntime()
        {
            using (new MoonContractTimingScope("Blacksite.Monsters.Vanilla"))
                BlacksiteVanillaMonsters.UpdateRuntime();
            using (new MoonContractTimingScope("Blacksite.Monsters.Adapters"))
                BlacksiteMonsterCombatAdapterRegistry.UpdateRuntime();
        }

        /// <summary>A member died (KillEnemy, host): a leased squad hunter passes to a teammate, the
        /// passive ledger and the sapsucker let go of him.</summary>
        internal static void NotifySoldierUnavailable(BlacksiteSoldierAI soldier)
        {
            BlacksiteVanillaMonsters.NotifySoldierUnavailable(soldier);
            BlacksiteMonsterCombatAdapterRegistry.NotifySoldierUnavailable(soldier);
        }

        /// <summary>Y4NGZMonsters#346: a modded predator took this member (host): every lease and passive-ledger
        /// target on him is released; neither side takes him again while he is held.</summary>
        internal static void NotifySoldierHeld(BlacksiteSoldierAI soldier)
        {
            BlacksiteVanillaMonsters.NotifySoldierHeld(soldier);
            BlacksiteMonsterCombatAdapterRegistry.NotifySoldierHeld(soldier);
        }
    }
}
