using System;
using System.Reflection;
using GameNetcodeStuff;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Contracts.Payload
{
    /// <summary>Optional, client-local body ownership; Better Armory loads after Contracted.</summary>
    internal static class PayloadArmoryBodyClaim
    {
        private const string OwnerId = "Contracted.PayloadCart";
        private const string ApiTypeFullName = "Y4NGZUpgrades.Weapons.ArmoryPresentationApi";

        private static bool _resolved;
        private static bool _failureLogged;
        private static Action<PlayerControllerB, string> _claim;
        private static Action<PlayerControllerB, string> _release;
        private static readonly System.Collections.Generic.Dictionary<PlayerControllerB, object>
            InteractionsClaims = new System.Collections.Generic.Dictionary<PlayerControllerB, object>();

        internal static bool TryClaim(PlayerControllerB player)
        {
            if (player == null)
                return false;

            bool claimed = false;
            if (!InteractionsClaims.ContainsKey(player) &&
                Y4NGZCore.Interop.InteractionsBridge.TryClaimPlayerBody(
                    player, OwnerId, "StationOrMovement", out object apiClaim, out _))
            {
                InteractionsClaims[player] = apiClaim;
                claimed = true;
            }

            if (!Resolve())
                return claimed;

            try
            {
                _claim(player, OwnerId);
                return true;
            }
            catch (Exception error)
            {
                WarnOnce("ClaimPlayerBody", error);
                return claimed;
            }
        }

        internal static void Release(PlayerControllerB player)
        {
            if (ReferenceEquals(player, null))
                return;

            if (InteractionsClaims.TryGetValue(player, out object apiClaim))
            {
                InteractionsClaims.Remove(player);
                Y4NGZCore.Interop.InteractionsBridge.TryReleasePlayerBody(apiClaim);
            }

            if (_release == null)
                return;

            try
            {
                _release(player, OwnerId);
            }
            catch (Exception error)
            {
                WarnOnce("ReleasePlayerBody", error);
            }
        }

        private static bool Resolve()
        {
            if (_resolved)
                return _claim != null;

            // First use is a push, never Awake: Company chainloads before Better Armory.
            _resolved = true;
            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    if (assemblies[i].GetName().Name != "BetterArmory")
                        continue;

                    Type api = assemblies[i].GetType(ApiTypeFullName, throwOnError: false);
                    Type[] parameters = { typeof(PlayerControllerB), typeof(string) };
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.ExactBinding;
                    MethodInfo claim = api?.GetMethod("ClaimPlayerBody", flags,
                        binder: null, types: parameters, modifiers: null);
                    MethodInfo release = api?.GetMethod("ReleasePlayerBody", flags,
                        binder: null, types: parameters, modifiers: null);
                    if (claim != null && release != null
                        && claim.ReturnType == typeof(void) && release.ReturnType == typeof(void))
                    {
                        var claimCall = (Action<PlayerControllerB, string>)Delegate.CreateDelegate(typeof(Action<PlayerControllerB, string>), claim);
                        var releaseCall = (Action<PlayerControllerB, string>)Delegate.CreateDelegate(typeof(Action<PlayerControllerB, string>), release);
                        _claim = claimCall;
                        _release = releaseCall;
                        return true;
                    }
                    break;
                }

                ModuleLog.Contracts.LogInfo(
                    "[MoonContracts.Payload] Better Armory body ownership is unavailable (absent or older version); payload body claims are disabled.");
            }
            catch (Exception error)
            {
                WarnOnce("resolve body ownership", error);
            }
            return false;
        }

        private static void WarnOnce(string operation, Exception error)
        {
            if (_failureLogged)
                return;
            _failureLogged = true;
            ModuleLog.Contracts.LogWarning($"[MoonContracts.Payload] Better Armory {operation} failed: {error}. Logged once.");
        }
    }
}
