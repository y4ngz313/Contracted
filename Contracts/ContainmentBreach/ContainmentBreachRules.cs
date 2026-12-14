using System;

namespace Y4NGZCompany.Contracts.ContainmentBreach
{
    /// <summary>
    /// Host-replicated lifecycle phase for a Containment Breach contract.
    /// </summary>
    internal enum ContainmentBreachPhase : byte
    {
        Idle = 0,
        Countdown = 1,
        LockedDown = 2,
        Completed = 3,
        Failed = 4,
        Withdrawn = 5,
    }

    internal enum WaveStart { Wait, Begin, Withdraw }

    /// <summary>
    /// Pure rules for Containment Breach wave progression, wipe-unlock failure, and lockdown-breaking
    /// enemy exclusions. Headless so regression tests can verify them without Unity.
    /// </summary>
    internal static class ContainmentBreachRules
    {
        /// <summary>
        /// Default comma-separated indoor enemies that break a sealed-door lockdown (invulnerable
        /// or uncounterable inside a locked building). Matched case-insensitively against both
        /// <c>EnemyType.enemyName</c> and prefab name.
        /// </summary>
        internal const string DefaultExcludedWaveEnemies =
            "Jester, Spring, Girl, DressGirl, ClaySurgeon, Blob, RedLocustBees, DocileLocustBees";

        internal const float SpawnWindowSeconds = 8f;
        internal const float WarningSeconds = 10f;
        internal const float MinimumDistance = 8f;
        internal const float MaximumRoute = 65f;

        internal static int WarningStage(float remaining) => remaining <= 1f ? 3 : remaining <= 3f ? 2 : 1;

        internal static bool SafeVent(bool occupied, float nearestDistance, bool visible) =>
            !occupied && nearestDistance >= MinimumDistance && !visible;

        internal static bool UsableRoute(bool complete, float length, int waveSeconds) =>
            complete && length >= MinimumDistance && length <= Math.Min(MaximumRoute, waveSeconds * 2f);

        internal static WaveStart StartDecision(bool playerInside, bool spawned, float now, float deadline)
        {
            if (playerInside && spawned) return WaveStart.Begin;
            return now >= deadline ? WaveStart.Withdraw : WaveStart.Wait;
        }

        // Host progress stops exactly at the end of a confirmed wave. Prediction cannot
        // check a row before the host does, or move a host-confirmed row backwards.
        internal static float Advance(float progress, float elapsed, int confirmedWave, int duration, bool predicting = false)
        {
            float limit = confirmedWave * duration - (predicting ? 0.1f : 0f);
            return Math.Max(progress, Math.Min(progress + elapsed, limit));
        }

        internal static bool AcceptSnapshot(ContainmentBreachPhase previous, int priorWave,
            ContainmentBreachPhase phase, int wave, int total, int duration, float seconds)
        {
            if (phase < previous || phase > ContainmentBreachPhase.Withdrawn || wave < priorWave || wave > total
                || total < 1 || total > 8 || duration < 15 || duration > 300
                || float.IsNaN(seconds) || float.IsInfinity(seconds) || seconds < 0)
                return false;
            if (previous >= ContainmentBreachPhase.Completed && phase != previous) return false;
            // Older v1 hosts accumulate a full last frame and may overshoot the final second.
            // Rejecting that terminal snapshot could leave a client's gates latched.
            if (phase == ContainmentBreachPhase.Completed) return wave == total && seconds >= total * duration;
            if (seconds > wave * duration) return false;
            if (phase <= ContainmentBreachPhase.Countdown) return wave == 0;
            return phase == ContainmentBreachPhase.Withdrawn || (wave > 0 && seconds >= (wave - 1) * duration);
        }

        /// <summary>
        /// Target wave index (1..<paramref name="totalWaves"/>) for the accumulated
        /// <paramref name="insideSeconds"/>. Aligning wave spawns with inside-progress prevents
        /// wall-clock waves from stacking up while the countdown timer is paused.
        /// </summary>
        internal static int TargetWaveForInsideProgress(float insideSeconds, int waveDurationSeconds, int totalWaves)
        {
            if (totalWaves <= 0)
                return 0;

            int duration = Math.Max(1, waveDurationSeconds);
            float clampedSeconds = insideSeconds < 0f ? 0f : insideSeconds;
            int wave = (int)(clampedSeconds / duration) + 1;
            if (wave < 1)
                return 1;
            return wave > totalWaves ? totalWaves : wave;
        }

        /// <summary>
        /// Whether an active lockdown has lost every living player inside the facility and should
        /// release the gates as a failed breach instead of sealing entrances for the rest of the day.
        /// </summary>
        internal static bool ShouldFailOnInteriorWipe(bool lockedDown, bool completed, bool failed, bool anyPlayerInside)
        {
            return lockedDown && !completed && !failed && !anyPlayerInside;
        }

        /// <summary>
        /// Whether a late joiner receiving an initial host snapshot should suppress historical
        /// entry/countdown/wave announcements and snap straight to the replicated phase.
        /// </summary>
        internal static bool ShouldSuppressLateJoinReplay(bool hadPriorSync, ContainmentBreachPhase incomingPhase)
        {
            return !hadPriorSync && incomingPhase >= ContainmentBreachPhase.LockedDown;
        }

        /// <summary>
        /// Whether an indoor enemy matches any entry in the configured exclusion list. Matches
        /// against both <paramref name="enemyName"/> and <paramref name="prefabName"/>, ignoring
        /// case, spaces, underscores, and hyphens so both "Clay Surgeon" and "ClaySurgeon" match.
        /// </summary>
        internal static bool IsEnemyExcluded(string enemyName, string prefabName, string configuredExclusions)
        {
            if (string.IsNullOrWhiteSpace(configuredExclusions))
                return false;

            string normEnemy = NormalizeToken(enemyName);
            string normPrefab = NormalizeToken(prefabName);
            if (normEnemy.Length == 0 && normPrefab.Length == 0)
                return false;

            string[] tokens = configuredExclusions.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string normToken = NormalizeToken(tokens[i]);
                if (normToken.Length == 0)
                    continue;

                if (normEnemy.Length > 0 && string.Equals(normEnemy, normToken, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (normPrefab.Length > 0 && string.Equals(normPrefab, normToken, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static string NormalizeToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            char[] buffer = new char[value.Length];
            int count = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (char.IsLetterOrDigit(ch))
                    buffer[count++] = char.ToLowerInvariant(ch);
            }

            return count == 0 ? string.Empty : new string(buffer, 0, count);
        }
    }
}
