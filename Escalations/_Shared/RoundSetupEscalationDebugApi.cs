// Reflection contract: Y4NGZDebugTools finds this class and its methods by name. Do not rename
// them or change their parameters or return types.
using System;
using System.Globalization;
using UnityEngine;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Core;

namespace Y4NGZCompany.Escalations._Shared
{
    /// <summary>
    /// Host-only debug entry points that force a round's escalation: Stranger, Congregation or
    /// BlacksiteRetrieval. A forced kind wins over chance, weights, timers, the config switches, the
    /// moon-name list and the Congregation weather ban, and is refused only when it cannot run. Armed
    /// in orbit, while the ship leaves or after the round ended, it replaces the next landing's roll;
    /// armed during a round, it applies at once. A one-shot belongs to the next landing; a sticky kind
    /// stays until Clear or the lobby ends. Changing calls answer <c>ok: </c> or <c>refused: </c> and
    /// one sentence; <see cref="ListKinds"/> and <see cref="GetStateJson"/> work on every peer and
    /// change nothing.
    /// </summary>
    public static class RoundSetupEscalationDebugApi
    {
        /// <summary>One line per kind, judged for the current moon and round:
        /// <c>kind|true or false|reason when false</c>.</summary>
        public static string[] ListKinds()
        {
            try
            {
                RuntimeEscalationKind[] kinds = EscalationForceRule.ForceableKinds;
                var lines = new string[kinds.Length];
                for (int i = 0; i < kinds.Length; i++)
                {
                    string refusal = MoonEscalationState.GetDebugForceRefusal(kinds[i]);
                    lines[i] = $"{kinds[i]}|{(refusal == null ? "true" : "false")}|{refusal}";
                }

                return lines;
            }
            catch (Exception ex)
            {
                return new[] { RoundSetupDebugReply.InternalError(nameof(ListKinds), ex) };
            }
        }

        /// <summary>
        /// Forces <paramref name="kind"/> to start <paramref name="delaySeconds"/> after it is applied
        /// (below 0: a delay from the kind's own range). In orbit, while the ship leaves or after the
        /// round ended it waits for the next landing's roll (during a landing's load, the landing after
        /// that one); during a round it applies now, and a sticky kind also stays armed for later landings.
        /// </summary>
        public static string Arm(string kind, float delaySeconds, bool sticky)
        {
            try
            {
                StartOfRound start = StartOfRound.Instance;
                string refusal = RoundSetupDebugReply.AuthorityRefusal(start);
                if (refusal != null)
                    return refusal;
                if (!EscalationForceRule.TryParseKind(kind, out RuntimeEscalationKind forced))
                    return RoundSetupDebugReply.Refused(UnknownKind(kind));

                if (EscalationForceRule.ArmStores(MoonEscalationState.DebugForcePhase(start)))
                {
                    MoonEscalationState.ArmedDebugForce.Set((forced, delaySeconds), sticky);
                    string landing = start.inShipPhase && start.beganLoadingNewLevel
                        ? "the landing after this one"
                        : "the next landing";
                    string delay = delaySeconds >= 0f
                        ? $"starts {delaySeconds.ToString("0.#", CultureInfo.InvariantCulture)} s after the escalation roll"
                        : "starts after a delay from its own range";
                    return RoundSetupDebugReply.Ok($"{EscalationForceRule.Title(forced)} is armed for "
                        + (sticky ? $"every landing from {landing} until cleared" : landing) + $" and {delay}.");
                }

                refusal = MoonEscalationState.ApplyDebugForce(forced, delaySeconds);
                if (refusal != null)
                    return RoundSetupDebugReply.Refused(refusal);
                if (sticky)
                    MoonEscalationState.ArmedDebugForce.Set((forced, delaySeconds), sticky: true);
                return RoundSetupDebugReply.Ok(ForcedThisRound(forced)
                    + (sticky ? "; it stays armed for every later landing until cleared." : "."));
            }
            catch (Exception ex)
            {
                return RoundSetupDebugReply.InternalError(nameof(Arm), ex);
            }
        }

        /// <summary>Forces <paramref name="kind"/> into the running round with no delay.</summary>
        public static string FireNow(string kind)
        {
            try
            {
                StartOfRound start = StartOfRound.Instance;
                string refusal = RoundSetupDebugReply.AuthorityRefusal(start);
                if (refusal != null)
                    return refusal;
                if (!EscalationForceRule.TryParseKind(kind, out RuntimeEscalationKind forced))
                    return RoundSetupDebugReply.Refused(UnknownKind(kind));

                refusal = EscalationForceRule.FireNowRefusal(MoonEscalationState.DebugForcePhase(start))
                    ?? MoonEscalationState.ApplyDebugForce(forced, 0f);
                return refusal != null
                    ? RoundSetupDebugReply.Refused(refusal)
                    : RoundSetupDebugReply.Ok(ForcedThisRound(forced) + ".");
            }
            catch (Exception ex)
            {
                return RoundSetupDebugReply.InternalError(nameof(FireNow), ex);
            }
        }

        /// <summary>Drops the armed kind and this round's force. A forced kind that has not started is
        /// unscheduled; one that started keeps running, and a finished or failed one stays as it is.</summary>
        public static string Clear()
        {
            try
            {
                string refusal = RoundSetupDebugReply.AuthorityRefusal(StartOfRound.Instance);
                if (refusal != null)
                    return refusal;

                bool hadArmed = MoonEscalationState.ArmedDebugForce.IsSet;
                MoonEscalationState.ArmedDebugForce.Clear();
                RuntimeEscalationKind? forced = MoonEscalationState.ClearDebugForcedRound(out EscalationKindStatus status, out bool failed);
                if (forced == null)
                    return RoundSetupDebugReply.Ok(hadArmed ? "Cleared the armed escalation." : "No escalation was armed or forced.");

                string armed = hadArmed ? "Cleared the armed escalation; " : string.Empty;
                string title = EscalationForceRule.Title(forced.Value);
                string outcome = status.Finished ? $"{title} already finished this round."
                    : status.Running ? $"{title} already started this round and keeps running."
                    : failed ? $"{title} failed to start this round and its force is cleared."
                    : $"{title} had not started and is unscheduled, so this round runs no escalation.";
                return RoundSetupDebugReply.Ok(armed + outcome);
            }
            catch (Exception ex)
            {
                return RoundSetupDebugReply.InternalError(nameof(Clear), ex);
            }
        }

        /// <summary>One line of JSON: the host's armed kind, this round's force and its last refusal,
        /// and the round's escalation stage.</summary>
        public static string GetStateJson()
        {
            try
            {
                StartOfRound start = StartOfRound.Instance;
                bool host = NetRole.IsServerOrHost(start);
                string lastRefusal = MoonEscalationState.DebugForceLastRefusal;
                var root = new Y4NGZJsonObject();
                root.SetString("authority", host ? "host" : "client");
                root.Set("armed", host ? BuildArmedJson() : null);
                root.Set("forcedThisRound", host ? new Y4NGZJsonString(MoonEscalationState.DebugForcedKind?.ToString() ?? "none") : null);
                root.Set("lastRefusal", host && lastRefusal != null ? new Y4NGZJsonString(lastRefusal) : null);
                root.Set("current", start != null ? BuildCurrentJson(host) : null);
                return Y4NGZJson.Write(root, prettyPrint: false);
            }
            catch (Exception ex)
            {
                return RoundSetupDebugReply.InternalError(nameof(GetStateJson), ex);
            }
        }

        private static Y4NGZJsonObject BuildArmedJson()
        {
            var slot = MoonEscalationState.ArmedDebugForce;
            if (!slot.IsSet)
                return null;

            var armed = new Y4NGZJsonObject();
            armed.SetString("kind", slot.Value.Kind.ToString());
            armed.SetFloat("delaySeconds", slot.Value.DelaySeconds);
            armed.SetBool("sticky", slot.Sticky);
            armed.SetString("landing", slot.BoundToLanding ? "this" : "next");
            return armed;
        }

        private static Y4NGZJsonObject BuildCurrentJson(bool host)
        {
            string stage = MoonEscalationState.DescribeDebugStage(host, out RuntimeEscalationKind kind, out float? startsIn);
            var current = new Y4NGZJsonObject();
            current.SetString("kind", kind.ToString());
            current.SetString("stage", stage);
            if (startsIn.HasValue)
                current.SetFloat("startsInSeconds", Mathf.Round(startsIn.Value * 10f) / 10f);
            else
                current.Set("startsInSeconds", null);
            return current;
        }

        /// <summary>"The Stranger is forced this round and starts in 30 s", without the full stop.</summary>
        private static string ForcedThisRound(RuntimeEscalationKind kind)
        {
            MoonEscalationState.DescribeDebugStage(host: true, out _, out float? startsIn);
            string text = $"{EscalationForceRule.Title(kind)} is forced this round";
            if (startsIn.HasValue)
                return text + $" and starts in {startsIn.Value.ToString("0", CultureInfo.InvariantCulture)} s";
            return kind == RuntimeEscalationKind.BlacksiteRetrieval ? text + " and starts once the payload cart spawns" : text;
        }

        private static string UnknownKind(string kind)
            => $"No escalation kind is named '{kind?.Trim()}'; use Stranger, Congregation or BlacksiteRetrieval.";
    }
}
