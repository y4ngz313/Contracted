using System;
using System.Reflection;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCore.Interop;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// #1840: soft bridge onto <c>Y4NGZUpgrades.Patches.CourierDroneApi</c> (Y4NGZUpgrades#782), which
    /// lets a Blacksite soldier see, shoot and destroy the Courier Drone when that pack is installed.
    ///
    /// Reflection for the reason <see cref="BlacksiteUpgradesWeaponBridge"/> gives: Y4NGZUpgrades
    /// declares this plugin a dependency, so we load FIRST. A <c>BepInDependency</c> would be a cycle,
    /// an assembly reference would make the pack mandatory, and a probe in <c>Awake</c> would answer
    /// "absent" for a pack that is about to load. Detection is lazy at gameplay time: the first call
    /// with the pack absent latches the bridge inert, and every member then answers neutrally - no
    /// drone, nothing targetable, no hitbox, no damage applied, no attack mark.
    ///
    /// The lookup, the protocol read, the binding and the neutral calls are
    /// <see cref="BlacksiteCourierDroneLink"/>'s (Unity-free, so a plain .NET suite drives it); this
    /// class adds only the clock, the frame number, the plugin probe and the log.
    ///
    /// Host only by use. The callers are the squad's perception pass and the server combat tick, both
    /// of which exist only on the host. One drone exists per lobby and the host simulates its own copy
    /// of it, so these answers are the host's own drone; <see cref="TryDamage"/> is the pack's
    /// host-authoritative damage path and refuses on a client.
    /// </summary>
    internal static class BlacksiteCourierDroneBridge
    {
        private static readonly BlacksiteCourierDroneLink Link = new BlacksiteCourierDroneLink(LogInfo, LogWarning);
        private static readonly Func<bool> PackPresent = IsPackPresent;
        private static readonly Func<Assembly[]> LoadedAssemblies = AppDomain.CurrentDomain.GetAssemblies;

        /// <summary>True once the bridge has given up for the session: the pack is absent or incompatible.</summary>
        internal static bool IsPermanentlyInert => Link.IsPermanentlyInert;

        /// <summary>
        /// The drone this frame: its visual's world position, whether it is inside the facility, and
        /// its health. False, with zero outs, when there is no live drone or the pack is absent.
        /// Cached per <see cref="Time.frameCount"/>.
        /// </summary>
        internal static bool TryGetDrone(out Vector3 position, out bool inside, out int health, out int maxHealth)
        {
            Resolve();
            return Link.TryGetDrone(Time.frameCount, out position, out inside, out health, out maxHealth);
        }

        /// <summary>The drone can take damage this frame (spawned, active, alive). Cached per frame.</summary>
        internal static bool IsTargetable()
        {
            Resolve();
            return Link.IsTargetable(Time.frameCount);
        }

        /// <summary>
        /// The drone's trigger hitbox (layer MapRadar), or null. Its world position is the body
        /// centre. Cached per frame.
        /// </summary>
        internal static Transform HitboxOrNull()
        {
            Resolve();
            return Link.HitboxOrNull(Time.frameCount);
        }

        /// <summary>Where a rifle aims at the drone: the hitbox centre, else the drone's own position.</summary>
        internal static bool TryGetAimPoint(out Vector3 aimPoint)
        {
            Transform hitbox = HitboxOrNull();
            if (hitbox != null)
            {
                aimPoint = hitbox.position;
                return true;
            }
            return TryGetDrone(out aimPoint, out _, out _, out _);
        }

        /// <summary>
        /// Host: one hit through the pack's own damage path, with <paramref name="source"/> as the
        /// attacker its flame answers. True when the damage was applied.
        /// </summary>
        internal static bool TryDamage(int damage, EnemyAI source)
        {
            Resolve();
            return Link.TryDamage(damage, source);
        }

        /// <summary>The drone's own attack mark on <paramref name="enemy"/> (host data, about 8 s).</summary>
        internal static bool HasRecentlyAttacked(EnemyAI enemy)
        {
            Resolve();
            return Link.HasRecentlyAttacked(enemy);
        }

        private static bool Resolve()
            => Link.IsBound
                || (!Link.IsPermanentlyInert && Link.Resolve(Time.realtimeSinceStartup, PackPresent, LoadedAssemblies));

        // IsLoaded latches at its own type-init, which another plugin's Awake can reach before
        // Y4NGZUpgrades chainloads, so the plugin table is asked too (HotbarUpgradesSlotBridge).
        // BlacksiteCourierDroneLink.Resolve latches the link inert on the first absent answer, so
        // a pack that loads after that first ask is not found; asking at gameplay time, after the
        // chainloader has finished, is what keeps that first answer right.
        private static bool IsPackPresent()
            => Y4NGZUpgradesCompat.IsLoaded || PluginPresence.IsLoaded(Y4NGZUpgradesCompat.PLUGIN_GUID, ContractsBootstrap.Log);

        private static void LogInfo(string line) => ContractsBootstrap.Log?.LogInfo(line);

        private static void LogWarning(string line) => ContractsBootstrap.Log?.LogWarning(line);
    }
}
