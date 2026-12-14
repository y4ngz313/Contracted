using System;
using System.Reflection;
using BepInEx.Bootstrap;
using GameNetcodeStuff;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// The one call Bundy makes into Y4NGZAtmosphere (#393). Atmosphere is a soft
    /// dependency, so this type exists to keep its absence from being fatal.
    ///
    /// The external plugin is resolved once by name and called through a cached
    /// delegate. No compile-time Atmosphere reference or per-tick reflection is
    /// needed, and any binding or invocation failure disables the cue for the session.
    ///
    /// The cue this feeds is the escalation music tier. If this stops reaching
    /// CompanyAudioManager the tier never fires and nothing else reports the fault,
    /// so the resolution is logged once at first use.
    /// </summary>
    internal static class BundyAtmosphereBridge
    {
        private const string AtmosphereGuid = "com.y4ngz.atmosphere";
        private const string AtmosphereAssembly = "Y4NGZAtmosphere";
        private const string AudioManagerType = "Y4NGZCompany.Experience.Audio.CompanyAudioManager";

        private static bool _resolved;
        private static bool _available;
        private static Action<PlayerControllerB, float, bool> _reportStalker;

        /// <summary>True when Y4NGZAtmosphere is loaded and its audio layer is callable.</summary>
        internal static bool Available
        {
            get
            {
                if (!_resolved)
                    Resolve();

                return _available;
            }
        }

        /// <summary>
        /// Reports the stalker's range and hunt state to the escalation music layer.
        /// No-ops when Atmosphere is not installed.
        /// </summary>
        internal static void ReportStalker(PlayerControllerB target, float distance, bool hunting)
        {
            if (!Available)
                return;

            try
            {
                _reportStalker(target, distance, hunting);
            }
            catch (Exception ex)
            {
                Disable(ex);
            }
        }

        private static void Resolve()
        {
            _resolved = true;
            try
            {
                if (Chainloader.PluginInfos == null ||
                    !Chainloader.PluginInfos.ContainsKey(AtmosphereGuid))
                {
                    Plugin.Log?.LogInfo("[Bundy] Atmosphere absent: escalation music cue disabled.");
                    return;
                }

                Type manager = Type.GetType(AudioManagerType + ", " + AtmosphereAssembly, throwOnError: false);
                if (manager == null)
                {
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (!string.Equals(assembly.GetName().Name, AtmosphereAssembly, StringComparison.Ordinal))
                            continue;

                        manager = assembly.GetType(AudioManagerType, throwOnError: false);
                        break;
                    }
                }

                MethodInfo report = manager?.GetMethod(
                    "ReportStalker",
                    BindingFlags.Public | BindingFlags.Static | BindingFlags.ExactBinding,
                    binder: null,
                    types: new[] { typeof(PlayerControllerB), typeof(float), typeof(bool) },
                    modifiers: null);
                if (report == null || report.ReturnType != typeof(void))
                    throw new MissingMethodException(AudioManagerType, "ReportStalker(PlayerControllerB, float, bool)");

                _reportStalker = (Action<PlayerControllerB, float, bool>)report.CreateDelegate(
                    typeof(Action<PlayerControllerB, float, bool>));
                _available = true;
                Plugin.Log?.LogInfo("[Bundy] Atmosphere present: escalation music cue enabled.");
            }
            catch (Exception ex)
            {
                Disable(ex);
            }
        }

        private static void Disable(Exception ex)
        {
            _available = false;
            _reportStalker = null;
            Plugin.Log?.LogWarning($"[Bundy] Atmosphere stalker bridge failed; cue disabled for this session: {ex.Message}");
        }
    }
}
