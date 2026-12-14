using UnityEngine;

using Y4NGZCompany.Bootstrap;
namespace Y4NGZCompany.Contracts._Shared
{
    internal static partial class MoonContractState
    {
        /// <summary>Vanilla's powered-light animator bool. Hashed once so the 1 Hz zone
        /// re-apply does not pay a string lookup per fixture.</summary>
        private static readonly int BlackoutFixturePoweredParameter = Animator.StringToHash("on");

        /// <summary>Latched once an interior is confirmed to expose powered
        /// lights with no powered-light animators, so RefreshLightsList is not re-entered
        /// on every pass for the rest of the round.</summary>
        private static bool _poweredLightAnimatorsAbsentThisRound;

        private static void SetPoweredLightAnimators(bool on)
        {
            var round = RoundManager.Instance;
            if (round?.allPoweredLightsAnimators == null)
                return;

            foreach (var animator in round.allPoweredLightsAnimators)
            {
                if (animator != null)
                    animator.SetBool("on", on);
            }
        }

        /// <summary>Refreshes vanilla's powered-light lists when they are empty,
        /// at most once per round on interiors that simply have no powered-light animators:
        /// re-entering <c>RefreshLightsList</c> on every Blackout pass would run its Harmony postfix
        /// (<c>ForceCurrentBlackoutPowerOff</c> plus <c>LogInteriorPowerState</c>) once per frame.</summary>
        private static void EnsurePoweredLightListsRefreshed(RoundManager round)
        {
            if (round == null)
                return;

            bool animatorsEmpty = round.allPoweredLightsAnimators == null || round.allPoweredLightsAnimators.Count == 0;
            bool lightsEmpty = round.allPoweredLights == null || round.allPoweredLights.Count == 0;
            if (!animatorsEmpty && !lightsEmpty)
                return;
            if (_poweredLightAnimatorsAbsentThisRound)
                return;

            round.RefreshLightsList();

            // Latch only once the refresh has actually produced lights. Both lists empty
            // means the dungeon is not built yet, and a later refresh can still fill them.
            animatorsEmpty = round.allPoweredLightsAnimators == null || round.allPoweredLightsAnimators.Count == 0;
            int lightCount = round.allPoweredLights != null ? round.allPoweredLights.Count : 0;
            if (!animatorsEmpty || lightCount == 0)
                return;

            _poweredLightAnimatorsAbsentThisRound = true;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts] Interior exposes {lightCount} powered light(s) with no powered-light animators; suppressing further RefreshLightsList calls for this round.");
        }

        private static void SetPoweredLights(bool on)
        {
            var round = RoundManager.Instance;
            if (round?.allPoweredLights == null)
                return;

            foreach (var light in round.allPoweredLights)
            {
                if (light != null)
                    light.enabled = on;
            }
        }
    }
}
