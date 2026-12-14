using System;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using GameNetcodeStuff;
using HarmonyLib;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts.Payload
{
    /// <summary>
    /// Soft-dependency bridge for seechela "First Person View" (FPV). FPV shows the local body in first
    /// person, hides the vanilla arms and shifts the gameplay camera every frame; while the local player
    /// pushes a cart the cart owns that camera (its third-person orbit) and those arms (its first-person
    /// grip IK), so FPV has to stand down. FPV's couch seat already has the stand-down
    /// state: body hidden, vanilla arms shown, head, visor and camera shift restored. The same three
    /// patches LethalCCTV applies for its seats put a pushing local player into it:
    ///
    ///   LocalBodyViewController.IsCouch  -> true while the local player pushes
    ///   FirstPersonBody.SetFpArmsEnabled -> the cart's arms: shown in its first person, hidden in its third
    ///   ShiftState.Reset                 -> skipped while pushing, so FPV resumes the shift it had at the
    ///                                       grab instead of popping the camera after the release
    ///
    /// Each patch acts only while the local player pushes (<see cref="PayloadCartController.TryGetLocalPushView"/>)
    /// and otherwise leaves FPV's result, arguments and flow untouched, so it composes with LethalCCTV's
    /// patches on the same methods. No target is public API, so each is resolved by name. Either of the
    /// first two missing patches nothing (one warning) and a failed patch unpatches both; a missing Reset
    /// only lets the camera shift on release (one warning). The patches go in at plugin load: IsCouch is
    /// small enough for Mono to inline into FPV's per-frame tick, and a patch only reaches callers
    /// compiled after it. Contracted's soft BepInDependency on FPV makes it chainload first.
    /// </summary>
    internal static class PayloadFirstPersonViewCompat
    {
        internal const string PluginGuid = "com.seeya.firstpersonview";

        private const string ControllerTypeName = "FirstPersonView.LocalBodyViewController";
        private const string CouchMethodName = "IsCouch";
        private const string BodyTypeName = "FirstPersonView.FirstPersonBody";
        private const string ArmsMethodName = "SetFpArmsEnabled";
        private const string ShiftTypeName = "FirstPersonView.ShiftState";
        private const string ShiftResetMethodName = "Reset";

        private static bool _installAttempted;
        private static Harmony _harmony;

        /// <summary>Patches FPV once. Does nothing when FPV is not installed.</summary>
        internal static void Install()
        {
            if (_installAttempted)
                return;
            _installAttempted = true;

            if (!Chainloader.PluginInfos.TryGetValue(PluginGuid, out PluginInfo info))
                return;

            try
            {
                Assembly assembly = info.Instance != null ? info.Instance.GetType().Assembly : null;
                if (assembly == null)
                {
                    LogUnavailable("the plugin instance is not loaded yet");
                    return;
                }

                MethodInfo couch = ResolveStatic(assembly, ControllerTypeName, CouchMethodName, typeof(bool), typeof(PlayerControllerB));
                MethodInfo arms = ResolveStatic(assembly, BodyTypeName, ArmsMethodName, typeof(void), typeof(PlayerControllerB), typeof(bool));
                if (couch == null || arms == null)
                {
                    LogUnavailable(couch == null
                        ? ControllerTypeName + "." + CouchMethodName + "(PlayerControllerB) was not found"
                        : BodyTypeName + "." + ArmsMethodName + "(PlayerControllerB, bool) was not found");
                    return;
                }

                _harmony = new Harmony(ContractsBootstrap.PLUGIN_GUID + ".payloadpush.firstpersonview");
                _harmony.Patch(couch, postfix: new HarmonyMethod(PatchMethod(nameof(CouchPostfix))));
                _harmony.Patch(arms, prefix: new HarmonyMethod(PatchMethod(nameof(ArmsPrefix))));
                PatchCameraHold(assembly);
                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.Payload.FirstPersonView] First Person View {info.Metadata.Version} cart stand-down patched.");
            }
            catch (Exception ex)
            {
                // A half-applied pair would show the cart's arms while FPV still shifts the camera.
                try { _harmony?.UnpatchSelf(); } catch { }
                _harmony = null;
                LogUnavailable($"patch failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        internal static void Unpatch()
        {
            try { _harmony?.UnpatchSelf(); }
            catch { }
            _harmony = null;
            _installAttempted = false;
        }

        // Optional: without it the stand-down holds and only the release moves the camera.
        private static void PatchCameraHold(Assembly assembly)
        {
            try
            {
                MethodInfo reset = assembly.GetType(ShiftTypeName, throwOnError: false)?.GetMethod(
                    ShiftResetMethodName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null);
                if (reset == null)
                {
                    LogCameraHoldUnavailable(ShiftTypeName + "." + ShiftResetMethodName + "() was not found");
                    return;
                }

                _harmony.Patch(reset, prefix: new HarmonyMethod(PatchMethod(nameof(ShiftResetPrefix))));
            }
            catch (Exception ex)
            {
                LogCameraHoldUnavailable($"patch failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static MethodInfo PatchMethod(string name)
        {
            return typeof(PayloadFirstPersonViewCompat).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        }

        private static MethodInfo ResolveStatic(Assembly assembly, string typeName, string methodName, Type returnType, params Type[] parameterTypes)
        {
            MethodInfo method = assembly.GetType(typeName, throwOnError: false)?.GetMethod(
                methodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                binder: null,
                types: parameterTypes,
                modifiers: null);
            return method != null && method.ReturnType == returnType ? method : null;
        }

        private static void LogUnavailable(string reason)
        {
            ContractsBootstrap.Log?.LogWarning(
                "[MoonContracts.Payload.FirstPersonView] First Person View cart stand-down unavailable: " + reason +
                ". While you push a cart First Person View keeps shifting the camera and hiding the cart's hands.");
        }

        private static void LogCameraHoldUnavailable(string reason)
        {
            ContractsBootstrap.Log?.LogWarning(
                "[MoonContracts.Payload.FirstPersonView] First Person View camera hold unavailable: " + reason +
                ". The camera shifts slightly when you let go of a cart.");
        }

        // Parameters are bound by position so a renamed FPV parameter cannot break the patch.
        private static void CouchPostfix(PlayerControllerB __0, ref bool __result)
        {
            if (PayloadCartController.TryGetLocalPushView(__0, out _))
                __result = true;
        }

        private static void ArmsPrefix(PlayerControllerB __0, ref bool __1)
        {
            if (PayloadCartController.TryGetLocalPushView(__0, out bool firstPerson))
                __1 = firstPerson;
        }

        // False skips FPV's reset, so its camera shift survives the push.
        private static bool ShiftResetPrefix()
        {
            GameNetworkManager manager = GameNetworkManager.Instance;
            return !PayloadCartController.TryGetLocalPushView(manager != null ? manager.localPlayerController : null, out _);
        }
    }
}
