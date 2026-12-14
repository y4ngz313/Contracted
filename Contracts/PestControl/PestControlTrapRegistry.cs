using System;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// Registers the Pest Control trap network prefab. Unlike the Shadow Raid drill this prefab
    /// carries NO art: the trap's geometry is built at runtime on every peer from the replicated
    /// footprint and lever pose, so the prefab is just a NetworkObject plus
    /// <see cref="PestControlTrapController"/>. Keeping it empty is also what makes the prefab
    /// hash stable without a bundle dependency.
    /// </summary>
    internal static class PestControlTrapRegistry
    {
        private const string PrefabName = "LGU_PestControlTrap";

        private static bool _registrationAttempted;

        internal static GameObject Prefab { get; private set; }

        internal static bool Registered { get; private set; }

        internal static bool Register()
        {
            if (Registered && Prefab != null)
                return true;
            if (_registrationAttempted)
                return Prefab != null;

            _registrationAttempted = true;

            try
            {
                GameObject root = ContractAssetLoader.CreateHiddenPrefabRoot(PrefabName);

                ContractItemPrefabBuilder.AddNetworkObject(root, "PestControl", PrefabName);

                root.AddComponent<PestControlTrapController>();

                Prefab = root;
                DawnLibCompat.RegisterNetworkPrefab(Prefab);
                Registered = true;
                ContractsBootstrap.Log?.LogInfo("[MoonContracts.PestControl] Registered the Pest Control trap network prefab.");
                ContractAssetLoader.LogRegisteredPrefab("[MoonContracts.PestControl]", Prefab, registered: true);
                return true;
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogError($"[MoonContracts.PestControl] Failed to register the Pest Control trap prefab: {e}");
                if (Prefab != null)
                    UnityEngine.Object.DestroyImmediate(Prefab);
                Prefab = null;
                return false;
            }
        }

        /// <summary>
        /// Host-only. Spawns the trap at a resolved placement and returns its controller.
        /// <paramref name="capturesRequired"/> is the host's capture count, replicated on the trap
        /// with the placement's validated lever pose.
        /// </summary>
        internal static PestControlTrapController TrySpawn(PestControlTrapPlacement placement, int capturesRequired)
        {
            if (placement == null || !placement.IsSpawnReady)
            {
                string rejection = placement == null
                    ? "placement-null"
                    : placement.BuildProductionValiditySummary(requireReservation: true);
                ContractsBootstrap.Log?.LogWarning(
                    $"[MoonContracts.PestControl] Trap spawn refused: {rejection}.");
                return null;
            }

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer)
            {
                ContractsBootstrap.Log?.LogWarning("[MoonContracts.PestControl] Trap spawn refused: not the server.");
                return null;
            }

            if (!Register() || Prefab == null)
                return null;

            GameObject instance = UnityEngine.Object.Instantiate(
                Prefab,
                placement.Center,
                Quaternion.Euler(0f, placement.Yaw, 0f));
            instance.name = PrefabName + "_Spawned";
            instance.hideFlags = HideFlags.None;
            instance.SetActive(true);

            NetworkObject networkObject = instance.GetComponent<NetworkObject>();
            var controller = instance.GetComponent<PestControlTrapController>();
            if (networkObject == null || controller == null)
            {
                ContractsBootstrap.Log?.LogError("[MoonContracts.PestControl] Trap prefab is missing its NetworkObject or controller; the trap would exist on the host only. Aborting spawn.");
                UnityEngine.Object.Destroy(instance);
                return null;
            }

            // Staged before Spawn and written in the controller's OnNetworkSpawn, which runs before
            // the spawn message is built, so every client and late joiner receives the footprint, the
            // capture count and the host's validated lever pose in the spawn payload. No peer
            // solves its own lever: the host's placer solved it once, against the host's world.
            controller.ServerPrepare(
                placement.FootprintMeters,
                placement.CeilingClearanceMeters,
                capturesRequired,
                placement.LeverPosition,
                placement.LeverRotation.eulerAngles.y);
            networkObject.Spawn(true);

            Vector3 lever = controller.LeverPosition;
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] PEST_TRAP_SPAWN id={networkObject.NetworkObjectId} " +
                $"center=({placement.Center.x:0.0},{placement.Center.y:0.0},{placement.Center.z:0.0}) " +
                $"footprint={placement.FootprintMeters:0.00}m yaw={placement.Yaw:0.0} " +
                $"capturesRequired={controller.CapturesRequired} " +
                $"lever=({lever.x:0.00},{lever.y:0.00},{lever.z:0.00}) leverYaw={controller.LeverYaw:0.0}");
            return controller;
        }

        internal static bool TryDespawn(PestControlTrapController controller)
        {
            if (controller == null)
                return false;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer)
                return false;

            NetworkObject networkObject = controller.NetworkObject;
            if (networkObject == null || !networkObject.IsSpawned)
                return false;

            networkObject.Despawn(true);
            return true;
        }
    }
}
