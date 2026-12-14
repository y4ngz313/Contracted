using System.Collections.Generic;
using UnityEngine;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        private const float SalvageScrapCacheTtlSeconds = 0.5f;
        private static int _salvageKnownTotalValue;
        private static int _cachedShipScrapValue;
        private static int _cachedInteriorScrapValue;
        private static float _salvageScrapCacheUntil = -1f;

        internal static void InvalidateSalvageScrapCache()
        {
            _salvageScrapCacheUntil = -1f;
            _cachedShipScrapValue = 0;
            _cachedInteriorScrapValue = 0;
        }

        private static void EnsureSalvageScrapCache()
        {
            float now = Time.unscaledTime;
            if (now < _salvageScrapCacheUntil)
                return;

            // A15-F1: collapse three 4 Hz FindObjectsOfType<GrabbableObject>() scans into one
            // shared sweep cached for 0.5 s.
            int ship = 0;
            int interior = 0;
            var scrap = UnityEngine.Object.FindObjectsOfType<GrabbableObject>();
            for (int i = 0; i < scrap.Length; i++)
            {
                GrabbableObject item = scrap[i];
                if (item == null || item.itemProperties == null || !item.itemProperties.isScrap)
                    continue;
                int value = Mathf.Max(0, item.scrapValue);
                if (item.isInShipRoom || item.isInElevator)
                    ship += value;
                else if (item.isInFactory)
                    interior += value;
            }

            _cachedShipScrapValue = ship;
            _cachedInteriorScrapValue = interior;
            _salvageScrapCacheUntil = now + SalvageScrapCacheTtlSeconds;
        }

        internal static int GetShipScrapValue()
        {
            EnsureSalvageScrapCache();
            return _cachedShipScrapValue;
        }

        internal static int GetKnownSalvageTotalValue()
        {
            EnsureSalvageScrapCache();
            int observedTotal = Mathf.Max(0, _cachedShipScrapValue + _cachedInteriorScrapValue);
            _salvageKnownTotalValue = Mathf.Max(_salvageKnownTotalValue, observedTotal);
            return Mathf.Max(1, _salvageKnownTotalValue);
        }

        // The Salvage card and its objectives follow the host's no-contract verdict
        // (IsNoContractLevel), so a client shows Salvage exactly where the host does.
        internal static bool CurrentLevelSupportsSalvageContract()
        {
            SelectableLevel level = StartOfRound.Instance?.currentLevel;
            return level != null && !IsNoContractLevel(level);
        }

        private static List<MoonContractObjective> GetSalvageObjectives()
        {
            if (!CurrentLevelSupportsSalvageContract())
                return new List<MoonContractObjective>();

            EnsureSalvageScrapCache();
            int shipValue = _cachedShipScrapValue;
            int total = GetKnownSalvageTotalValue();

            return new List<MoonContractObjective>
            {
                new MoonContractObjective(
                    "Collect the scrap",
                    shipValue,
                    total,
                    kind: MoonContractObjectiveKind.Status,
                    key: "salvage.remaining")
            };
        }
    }
}
