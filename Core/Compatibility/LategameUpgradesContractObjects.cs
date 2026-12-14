using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts.Lgu;
using Y4NGZCompany.Experience.Scan;
using Y4NGZCompany.Facility.Interior.Placement;

namespace Y4NGZCompany.Core.Compatibility
{
    /// <summary>The five map objects Lategame Upgrades spawns for its own contracts.</summary>
    internal enum LguContractObject
    {
        Laptop,
        Nest,
        Scavenger,
        Pentagram,
        Device,
    }

    /// <summary>
    /// #804. Reflection-only reader for the state of Lategame Upgrades' contract objects, plus
    /// the Harmony postfixes that latch their progress.
    ///
    /// The design rests on one fact about LGU: every progress transition it has is announced by
    /// a <c>ClientRpc</c>, and a ClientRpc body executes on every peer. A postfix on each one
    /// therefore latches the same progress on every machine, so Contracted derives its
    /// objectives locally and adds no networking, no NetworkBehaviour and no weavable file. The
    /// one gap that leaves is a late joiner, who missed the RPCs; the assignment snapshot
    /// carries a compact progress payload for exactly that case (see
    /// <see cref="LguContractRuntime"/>).
    ///
    /// Everything is optional. A member that does not resolve costs its own objective's detail
    /// and nothing else, and the assignment bridge in <see cref="LategameUpgradesCompat"/> is
    /// never stood down by anything here. Postfix parameters are <c>object</c> or the
    /// game-side <c>Component</c>, never an LGU type, so no signature names MoreShipUpgrades.
    /// </summary>
    internal static class LategameUpgradesContractObjects
    {
        private const string LogPrefix = "[MoonContracts.LGU]";

        /// <summary>How long a failed scan is trusted before another one is allowed. The scan walks
        /// the spawned network objects, so it must not run every frame while the object has not
        /// spawned yet.</summary>
        private const float RescanIntervalSeconds = 1f;

        private static bool _resolved;
        private static bool _applied;

        private static Type _dataPcType;
        private static Type _nestType;
        private static Type _scavengerType;
        private static Type _pentagramType;
        private static Type _deviceType;
        private static Type _contractObjectType;
        private static FieldInfo _contractObjectContractTypeField;
        private static FieldInfo _contractObjectSetPositionField;
        private static Type _contractManagerType;
        private static PropertyInfo _contractManagerInstanceProperty;
        private static FieldInfo _contractManagerContractTypeField;
        private static FieldInfo _contractManagerContractLevelField;

        private static FieldInfo _currentRitualField;
        private static FieldInfo _demonInstructionsField;
        private static FieldInfo _bombTimerField;

        private static PropertyInfo _upgradeBusInstance;
        private static PropertyInfo _pluginConfiguration;
        private static PropertyInfo _contractsConfiguration;
        private static PropertyInfo _exterminationConfiguration;
        private static PropertyInfo _amountSpawns;

        private static readonly Component[] Cached = new Component[5];
        private static readonly float[] NextScanAt = new float[5];

        /// <summary>Cached spawn count; LGU's own value is a synced config entry that cannot
        /// change mid-round, so one successful read per session is enough.</summary>
        private static int _exterminationSpawnCount = -1;

        /// <summary>Rate limit for the spawn-count read, on the same clock as the object scans.
        /// The lookup is a five-hop reflection chain and the objective list asks for it once a
        /// frame, so a session where <c>UpgradeBus.Instance</c> is null - LGU absent, or not yet
        /// awake - must not re-run it every frame for the rest of the round.</summary>
        private static float _nextExterminationScanAt;

        /// <summary>
        /// The live LGU object of this kind, or null. Cheap on the hot path: the cached
        /// component is returned straight away while it is alive, and a miss re-scans at most
        /// once a second. Callers must gate on being landed with the matching contract active;
        /// this method does not, because it has no opinion about which contract is running.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static Component FindActiveObject(LguContractObject kind)
        {
            int slot = (int)kind;
            Component cached = Cached[slot];
            if (cached != null)
                return cached;

            float now = Time.realtimeSinceStartup;
            if (now < NextScanAt[slot])
                return null;
            NextScanAt[slot] = now + RescanIntervalSeconds;

            Type type = ResolveObjectType(kind);
            if (type == null)
                return null;

            try
            {
                // Every LGU contract object is a spawned NetworkBehaviour, so a spawned network
                // object holds the live instance.
                Component component = SpawnedNetworkSearch.FindFirst(type);
                if (component != null)
                {
                    Cache(kind, component);
                    return component;
                }
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Could not scan for LGU's {kind}: {e.Message}");
            }

            return null;
        }

        /// <summary>#1197. The cached live object of this kind, or null. Never scans: the pity
        /// timer reads at its own cadence and must not add a scan; the
        /// runtime's per-frame locate tracking is what keeps this cache filled.</summary>
        internal static Component GetCachedObject(LguContractObject kind)
        {
            Component cached = Cached[(int)kind];
            return cached != null ? cached : null;
        }

        /// <summary>Records a component an LGU RPC already handed us, so the next objective
        /// pass needs no scan at all and the card can move on the frame LGU announced it.</summary>
        internal static void Seed(LguContractObject kind, Component instance)
        {
            if (instance != null)
                Cache(kind, instance);
        }

        /// <summary>Caches a live object; a newly cached object other than the pentagram gets the
        /// contract objective scan range once.</summary>
        private static void Cache(LguContractObject kind, Component instance)
        {
            int slot = (int)kind;
            if (Cached[slot] == instance)
                return;

            Cached[slot] = instance;
            if (kind != LguContractObject.Pentagram)
                ApplyObjectiveScanRange(instance);
        }

        /// <summary>Gives the scan node LGU's bundle puts under its contract object the contract objective
        /// range and line of sight; LGU's header, sub text and node type stay.</summary>
        internal static void ApplyObjectiveScanRange(Component contractObject)
        {
            if (contractObject == null)
                return;

            ScanNodePolicy.ApplyRange(contractObject.GetComponentInChildren<ScanNodeProperties>(true), ScanNodeRole.Objective);
        }

        /// <summary>Drops every cached component and re-arms the scans. Called from the
        /// contract run reset; a stale component from the previous round would otherwise be a
        /// destroyed Unity object that reads as null only through the overloaded operator.</summary>
        internal static void ResetRunState()
        {
            for (int i = 0; i < Cached.Length; i++)
            {
                Cached[i] = null;
                NextScanAt[i] = 0f;
            }

            _nextExterminationScanAt = 0f;
        }

        /// <summary>
        /// Ritual items still to be placed on <paramref name="pentagram"/>, or -1 when the
        /// list is unreadable. A count of zero is ambiguous and this method cannot resolve it:
        /// LGU fills <c>currentRitual</c> only in <c>SyncAltarClientRpc</c>'s execute stage, so
        /// an empty list is either a finished ritual or a peer that never received that RPC.
        /// The caller disambiguates with a local-observation latch it sets only when one of
        /// those RPCs has executed on this peer and shown the list populated
        /// (<c>LguProgressRules</c>); a zero read before that means "unknown".
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int GetRitualRemaining(Component pentagram)
        {
            EnsureResolved();
            if (pentagram == null || _currentRitualField == null)
                return -1;

            try
            {
                return _currentRitualField.GetValue(pentagram) is IList ritual ? ritual.Count : -1;
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Could not read the outstanding ritual items: {e.Message}");
                return -1;
            }
        }

        /// <summary>
        /// Resolves the demon LGU's altar named. <paramref name="index"/> is the argument
        /// <c>SyncAltarClientRpc</c> carried; LGU itself resolves it as the nth key of
        /// <c>DemonInstructions</c>, so this does the same and reads the item count off the
        /// same entry rather than assuming one.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryGetDemon(int index, out string name, out int itemCount)
        {
            name = null;
            itemCount = LategameUpgradesMembers.DefaultRitualItemCount;
            EnsureResolved();
            if (index < 0 || _demonInstructionsField == null)
                return false;

            try
            {
                if (!(_demonInstructionsField.GetValue(null) is IDictionary instructions))
                    return false;

                int position = 0;
                foreach (DictionaryEntry entry in instructions)
                {
                    if (position++ != index)
                        continue;

                    name = entry.Key as string;
                    if (entry.Value is ICollection items && items.Count > 0)
                        itemCount = items.Count;
                    return !string.IsNullOrEmpty(name);
                }
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Could not read LGU's demon table: {e.Message}");
            }

            return false;
        }

        /// <summary>Seconds left on the device's own countdown, or -1 when it is unreadable.
        /// The timer is local to each peer - LGU never replicates it - so every machine renders
        /// its own copy, which is also the copy that detonates the device on that machine.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static float GetBombTimerSeconds(Component device)
        {
            EnsureResolved();
            if (device == null || _bombTimerField == null)
                return -1f;

            try
            {
                object value = _bombTimerField.GetValue(device);
                return value is float seconds ? seconds : -1f;
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Could not read the device countdown: {e.Message}");
                return -1f;
            }
        }

        /// <summary>Hoarding bugs an extermination contract releases, from LGU's own synced
        /// config, falling back to its shipped default.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int GetExterminationSpawnCount()
        {
            if (_exterminationSpawnCount > 0)
                return _exterminationSpawnCount;

            float now = Time.realtimeSinceStartup;
            if (now < _nextExterminationScanAt)
                return LategameUpgradesMembers.DefaultExterminationSpawnCount;
            _nextExterminationScanAt = now + RescanIntervalSeconds;

            EnsureResolved();
            int resolved = -1;
            try
            {
                if (_upgradeBusInstance != null
                    && _pluginConfiguration != null
                    && _contractsConfiguration != null
                    && _exterminationConfiguration != null
                    && _amountSpawns != null)
                {
                    object bus = _upgradeBusInstance.GetValue(null);
                    object configuration = bus == null ? null : _pluginConfiguration.GetValue(bus);
                    object contracts = configuration == null ? null : _contractsConfiguration.GetValue(configuration);
                    object extermination = contracts == null ? null : _exterminationConfiguration.GetValue(contracts);
                    object entry = extermination == null ? null : _amountSpawns.GetValue(extermination);

                    // SyncedEntry<int> is CSync's type, not LGU's, so its Value is read by shape
                    // rather than declared in the member table the regression suite proves.
                    PropertyInfo value = entry?.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
                    if (value?.GetValue(entry) is int amount && amount > 0)
                        resolved = amount;
                }
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"{LogPrefix} Could not read LGU's hoarding-bug spawn count; using {LategameUpgradesMembers.DefaultExterminationSpawnCount}: {e.Message}");
            }

            // Only a real answer is cached. UpgradeBus is a MonoBehaviour whose Instance is set
            // in Awake, so an early call can legitimately find nothing; caching the fallback
            // there would freeze a wrong bug count in for the rest of the session.
            if (resolved <= 0)
                return LategameUpgradesMembers.DefaultExterminationSpawnCount;

            _exterminationSpawnCount = resolved;
            return resolved;
        }

        /// <summary>
        /// Attaches one postfix per LGU progress ClientRpc. Applied by hand, like the shop
        /// suppression: the targets live in a foreign assembly and cannot be named in a
        /// <c>[HarmonyPatch]</c> attribute without taking a compile reference on it.
        /// </summary>
        internal static void ApplyProgressPatches(Harmony harmony)
        {
            if (_applied || harmony == null || !LategameUpgradesCompat.IsLoaded)
                return;

            _applied = true;
            EnsureResolved();

            Patch(harmony, _dataPcType, LategameUpgradesMembers.InitiateGameClientRpcMethod, nameof(InitiateGame_Postfix));
            Patch(harmony, _dataPcType, LategameUpgradesMembers.ExitGameClientRpcMethod, nameof(ExitGame_Postfix));
            Patch(harmony, _nestType, LategameUpgradesMembers.DisableNestClientRpcMethod, nameof(DisableNest_Postfix));
            Patch(harmony, _scavengerType, LategameUpgradesMembers.HealScavClientRpcMethod, nameof(HealScav_Postfix));
            Patch(harmony, _pentagramType, LategameUpgradesMembers.SyncAltarClientRpcMethod, nameof(SyncAltar_Postfix));
            Patch(harmony, _pentagramType, LategameUpgradesMembers.SyncCurrentRitualClientRpcMethod, nameof(SyncCurrentRitual_Postfix));
            Patch(harmony, _pentagramType, LategameUpgradesMembers.FailRitualClientRpcMethod, nameof(FailRitual_Postfix));
            Patch(harmony, _deviceType, LategameUpgradesMembers.SyncBombDetailsClientRpcMethod, nameof(SyncBombDetails_Postfix));
            Patch(harmony, _deviceType, LategameUpgradesMembers.BombStateChangeClientRpcMethod, nameof(BombStateChange_Postfix));
            PatchPrefix(harmony, _contractObjectType, LategameUpgradesMembers.ContractObjectStartMethod, nameof(ContractObjectStart_Prefix));
        }

        private static void PatchPrefix(Harmony harmony, Type declaring, string method, string prefixName)
        {
            if (declaring == null)
                return;

            MethodInfo target = AccessTools.Method(declaring, method);
            if (target == null)
                return;

            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(AccessTools.Method(typeof(LategameUpgradesContractObjects), prefixName)));
                ContractsBootstrap.Log?.LogInfo($"{LogPrefix} Placement prefix attached to {declaring.Name}.{method}.");
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Could not patch placement prefix {declaring.Name}.{method}: {e.Message}");
            }
        }

        /// <summary>
        /// Host-only prefix on LGU's <c>ContractObject.Start()</c>: when the spawned object matches
        /// the active LGU contract and is one of LGU's five primary contract objectives, places it
        /// via Y4NGZCore's shared room/wall placement engine and claims its footprint in
        /// <see cref="FixtureReservationRegistry"/>, then clears <c>SetPosition</c> so LGU skips
        /// its random EnemyVent teleport while still running Exterminator bug spawning at the new
        /// room pose. Falls back transparently to LGU's native placement on any failure.
        /// </summary>
        private static void ContractObjectStart_Prefix(Component __instance)
        {
            Guard(() => TryPlaceLguContractObject(__instance), "LGU contract objective placement");
        }

        private static void TryPlaceLguContractObject(Component instance)
        {
            if (instance == null
                || _contractObjectSetPositionField == null
                || _contractObjectContractTypeField == null
                || _contractManagerInstanceProperty == null
                || _contractManagerContractTypeField == null
                || _contractManagerContractLevelField == null)
                return;

            if (!(instance is NetworkBehaviour nb) || !nb.IsServer)
                return;

            if (instance.TryGetComponent<GrabbableObject>(out GrabbableObject shipCheck)
                && (shipCheck.isInShipRoom || shipCheck.isInElevator))
                return;

            object manager = _contractManagerInstanceProperty.GetValue(null);
            if (manager == null)
                return;

            string activeType = _contractManagerContractTypeField.GetValue(manager) as string;
            string activeLevel = _contractManagerContractLevelField.GetValue(manager) as string;
            string objectContractType = _contractObjectContractTypeField.GetValue(instance) as string;
            string currentPlanet = StartOfRound.Instance?.currentLevel?.PlanetName;

            if (string.IsNullOrEmpty(objectContractType)
                || !string.Equals(activeType, objectContractType, StringComparison.Ordinal)
                || !string.Equals(activeLevel, currentPlanet, StringComparison.Ordinal))
                return;

            InteriorPlacementRequest request = BuildLguPlacementRequest(instance, objectContractType);
            if (request == null)
                return;

            if (!InteriorPlacementService.TryBuildPlan(request, out InteriorPlacementPlan plan) || plan == null)
            {
                ContractsBootstrap.Log?.LogWarning(
                    $"{LogPrefix} Y4NGZCore placement fell back to LGU native placement for '{objectContractType}'.");
                return;
            }

            Vector3 position = plan.Pose.Position;
            Quaternion rotation = plan.Pose.Rotation;
            instance.transform.SetPositionAndRotation(position, rotation);

            if (shipCheck != null)
            {
                shipCheck.startFallingPosition = position;
                shipCheck.targetFloorPosition = position;
                shipCheck.hasHitGround = true;
            }

            FixtureReservationRegistry.TryReserve(
                "lgu:" + objectContractType.ToLowerInvariant(),
                "LguContractPlacement",
                request.Footprint,
                position,
                rotation,
                out _,
                out _);

            _contractObjectSetPositionField.SetValue(instance, false);
            ContractsBootstrap.Log?.LogInfo(
                $"{LogPrefix} Placed LGU '{objectContractType}' objective via Y4NGZCore in tile '{plan.Pose.TileName}' " +
                $"({plan.Pose.Source}) at ({position.x:0.00},{position.y:0.00},{position.z:0.00}).");
        }

        private static bool HasComponentOfType(Component host, Type componentType)
            => host != null && componentType != null && host.GetComponent(componentType) != null;

        private static InteriorPlacementRequest BuildLguPlacementRequest(Component instance, string contractType)
        {
            // ContractObject subclasses (DataRetrievalContract, DefusalContract, ExorcismContract,
            // ExterminatorContract, ExtractionContract) sit on the same GameObject as the primary
            // objective behaviour (DataPCScript, BombDefusalScript, PentagramScript, BugNestScript,
            // ExtractPlayerScript). Secondary items (e.g., Medkit, ritual candles) lack these
            // components and are intentionally left alone.
            if (HasComponentOfType(instance, _dataPcType) || HasComponentOfType(instance, _deviceType))
            {
                // Laptop and Defusal bomb read best against a real room wall rather than beside a hallway vent.
                var footprint = new FixtureFootprint(
                    Vector3.forward, Vector3.back, Vector3.up,
                    new Vector3(0.95f, 1.1f, 0.8f),
                    0.45f, 0f, 0.85f, 1.0f);
                return new InteriorPlacementRequest
                {
                    Role = InteriorPlacementRole.VaultWallOrFloorSafe,
                    Footprint = footprint,
                    MinEntranceDistance = 24f,
                    AllowEntranceRoom = false,
                    DisallowHallway = true,
                    HardDisallowHallway = true,
                    PreferDeadEndRoom = true,
                    RequireWallContact = true,
                    RequireStructuralWallPatch = true,
                    RequireDoorwayApproachPath = true,
                    RequireFloorContact = true,
                    RequireBodyClearance = true,
                    RequireReachableInteractionPoint = true,
                    DebugLabel = "LGU:" + contractType,
                };
            }

            if (HasComponentOfType(instance, _pentagramType))
            {
                // Exorcism pentagram needs open room floor space so players can place ritual items cleanly around it.
                var footprint = new FixtureFootprint(
                    Vector3.forward, Vector3.back, Vector3.up,
                    new Vector3(2.4f, 2.0f, 2.4f),
                    0f, 0f, 0.8f, 1.0f);
                return new InteriorPlacementRequest
                {
                    Role = InteriorPlacementRole.FreeStandingFloorProp,
                    Footprint = footprint,
                    FreeStandingClearanceRadiusMeters = 0.85f,
                    MinTileAreaSquareMeters = 36f,
                    MinEntranceDistance = 28f,
                    AllowEntranceRoom = false,
                    DisallowHallway = true,
                    HardDisallowHallway = true,
                    PreferDeadEndRoom = true,
                    RequireWallContact = false,
                    RequireFloorContact = true,
                    RequireBodyClearance = true,
                    RequireReachableInteractionPoint = true,
                    DebugLabel = "LGU:" + contractType,
                };
            }

            bool isNest = HasComponentOfType(instance, _nestType);
            bool isScavenger = HasComponentOfType(instance, _scavengerType);
            if (isNest || isScavenger)
            {
                // Extermination bug nest (+ spawned hoarding bugs) and Extraction scavenger sit cleanly on room floor.
                var footprint = new FixtureFootprint(
                    Vector3.forward, Vector3.back, Vector3.up,
                    new Vector3(1.4f, 1.8f, 1.4f),
                    0f, 0f, 0.8f, 1.0f);
                return new InteriorPlacementRequest
                {
                    Role = InteriorPlacementRole.FreeStandingFloorProp,
                    Footprint = footprint,
                    FreeStandingClearanceRadiusMeters = 0.75f,
                    MinTileAreaSquareMeters = 28f,
                    MinEntranceDistance = 24f,
                    AllowEntranceRoom = false,
                    DisallowHallway = true,
                    HardDisallowHallway = true,
                    PreferDeadEndRoom = isScavenger,
                    RequireWallContact = false,
                    RequireFloorContact = true,
                    RequireBodyClearance = true,
                    RequireReachableInteractionPoint = true,
                    DebugLabel = "LGU:" + contractType,
                };
            }

            return null;
        }

        private static void Patch(Harmony harmony, Type declaring, string method, string postfixName)
        {
            if (declaring == null)
                return;

            MethodInfo target = AccessTools.Method(declaring, method);
            if (target == null)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} {declaring.Name}.{method} did not resolve; that objective will not update.");
                return;
            }

            try
            {
                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(LategameUpgradesContractObjects), postfixName)));
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Could not patch {declaring.Name}.{method}: {e.Message}");
            }
        }

        // Every postfix below runs inside an LGU ClientRpc body, which netcode invokes twice on
        // the host: once to send and once to execute. The runtime's latches are all idempotent
        // "set once" writes, so a doubled call is harmless and no send/execute test is needed.

        private static void InitiateGame_Postfix(Component __instance)
        {
            Guard(() => LguContractRuntime.NotifyLaptopOpened(__instance), "data-retrieval login screen");
        }

        private static void ExitGame_Postfix(Component __instance, bool succeeded)
        {
            Guard(() => LguContractRuntime.NotifyLaptopExited(__instance, succeeded), "data-retrieval exit");
        }

        private static void DisableNest_Postfix()
        {
            Guard(LguContractRuntime.NotifyNestDestroyed, "nest destroyed");
        }

        private static void HealScav_Postfix(Component __instance)
        {
            Guard(() => LguContractRuntime.NotifyScavengerHealed(__instance), "scavenger treated");
        }

        private static void SyncAltar_Postfix(Component __instance, int index)
        {
            Guard(() => LguContractRuntime.NotifyDemonChosen(__instance, index), "altar demon");
        }

        private static void SyncCurrentRitual_Postfix(Component __instance)
        {
            Guard(() => LguContractRuntime.NotifyRitualItemPlaced(__instance), "ritual item placed");
        }

        private static void FailRitual_Postfix()
        {
            Guard(LguContractRuntime.NotifyRitualFailed, "ritual failed");
        }

        private static void SyncBombDetails_Postfix(Component __instance, string serial)
        {
            Guard(() => LguContractRuntime.NotifyDeviceDetails(__instance, serial), "device details");
        }

        private static void BombStateChange_Postfix(Component __instance)
        {
            Guard(() => LguContractRuntime.NotifyDeviceWireCut(__instance), "device wire cut");
        }

        /// <summary>A throw out of a postfix would surface as an LGU exception in the player's
        /// log and, worse, could abort the rest of the RPC chain. Nothing Contracted derives
        /// for its own HUD is worth that, so every latch is wrapped.</summary>
        private static void Guard(Action action, string what)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Objective latch failed ({what}): {e.Message}");
            }
        }

        private static Type ResolveObjectType(LguContractObject kind)
        {
            EnsureResolved();
            switch (kind)
            {
                case LguContractObject.Laptop:
                    return _dataPcType;
                case LguContractObject.Nest:
                    return _nestType;
                case LguContractObject.Scavenger:
                    return _scavengerType;
                case LguContractObject.Pentagram:
                    return _pentagramType;
                case LguContractObject.Device:
                    return _deviceType;
                default:
                    return null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EnsureResolved()
        {
            if (_resolved)
                return;

            _resolved = true;
            if (!LategameUpgradesCompat.IsLoaded)
                return;

            var missing = new List<string>();
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(LategameUpgradesCompat.PluginGuid, out var info)
                    || info?.Instance == null)
                    return;

                Assembly assembly = info.Instance.GetType().Assembly;
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic;

                _dataPcType = Resolve(assembly, LategameUpgradesMembers.DataPcType, missing);
                _nestType = Resolve(assembly, LategameUpgradesMembers.BugNestType, missing);
                _scavengerType = Resolve(assembly, LategameUpgradesMembers.ExtractPlayerType, missing);
                _pentagramType = Resolve(assembly, LategameUpgradesMembers.PentagramType, missing);
                _deviceType = Resolve(assembly, LategameUpgradesMembers.BombDefusalType, missing);
                _contractObjectType = Resolve(assembly, LategameUpgradesMembers.ContractObjectType, missing);
                if (_contractObjectType != null)
                {
                    _contractObjectContractTypeField = _contractObjectType.GetField(LategameUpgradesMembers.ContractObjectContractTypeField, Any | BindingFlags.Instance);
                    _contractObjectSetPositionField = _contractObjectType.GetField(LategameUpgradesMembers.ContractObjectSetPositionField, Any | BindingFlags.Instance);
                    Require(missing, _contractObjectContractTypeField, LategameUpgradesMembers.ContractObjectType, LategameUpgradesMembers.ContractObjectContractTypeField);
                    Require(missing, _contractObjectSetPositionField, LategameUpgradesMembers.ContractObjectType, LategameUpgradesMembers.ContractObjectSetPositionField);
                }

                _contractManagerType = Resolve(assembly, LategameUpgradesMembers.ContractManagerType, missing);
                if (_contractManagerType != null)
                {
                    _contractManagerInstanceProperty = _contractManagerType.GetProperty(LategameUpgradesMembers.InstanceProperty, Any | BindingFlags.Static);
                    _contractManagerContractTypeField = _contractManagerType.GetField(LategameUpgradesMembers.ContractTypeField, Any | BindingFlags.Instance);
                    _contractManagerContractLevelField = _contractManagerType.GetField(LategameUpgradesMembers.ContractLevelField, Any | BindingFlags.Instance);
                }

                if (_pentagramType != null)
                {
                    _currentRitualField = _pentagramType.GetField(LategameUpgradesMembers.CurrentRitualField, Any | BindingFlags.Instance);
                    _demonInstructionsField = _pentagramType.GetField(LategameUpgradesMembers.DemonInstructionsField, Any | BindingFlags.Static);
                    Require(missing, _currentRitualField, LategameUpgradesMembers.PentagramType, LategameUpgradesMembers.CurrentRitualField);
                    Require(missing, _demonInstructionsField, LategameUpgradesMembers.PentagramType, LategameUpgradesMembers.DemonInstructionsField);
                }

                if (_deviceType != null)
                {
                    _bombTimerField = _deviceType.GetField(LategameUpgradesMembers.BombTimerField, Any | BindingFlags.Instance);
                    Require(missing, _bombTimerField, LategameUpgradesMembers.BombDefusalType, LategameUpgradesMembers.BombTimerField);
                }

                Type upgradeBus = Resolve(assembly, LategameUpgradesMembers.UpgradeBusType, missing);
                Type contracts = Resolve(assembly, LategameUpgradesMembers.ContractsConfigurationType, missing);
                Type extermination = Resolve(assembly, LategameUpgradesMembers.ExterminationConfigurationType, missing);
                Type configuration = Resolve(assembly, LategameUpgradesMembers.LategameConfigurationType, missing);

                if (upgradeBus != null)
                {
                    _upgradeBusInstance = upgradeBus.GetProperty(LategameUpgradesMembers.UpgradeBusInstanceProperty, Any | BindingFlags.Static);
                    _pluginConfiguration = upgradeBus.GetProperty(LategameUpgradesMembers.PluginConfigurationProperty, Any | BindingFlags.Instance);
                    Require(missing, _upgradeBusInstance, LategameUpgradesMembers.UpgradeBusType, LategameUpgradesMembers.UpgradeBusInstanceProperty);
                    Require(missing, _pluginConfiguration, LategameUpgradesMembers.UpgradeBusType, LategameUpgradesMembers.PluginConfigurationProperty);
                }

                if (configuration != null)
                {
                    _contractsConfiguration = configuration.GetProperty(LategameUpgradesMembers.ContractsConfigurationProperty, Any | BindingFlags.Instance);
                    Require(missing, _contractsConfiguration, LategameUpgradesMembers.LategameConfigurationType, LategameUpgradesMembers.ContractsConfigurationProperty);
                }

                if (contracts != null)
                {
                    _exterminationConfiguration = contracts.GetProperty(LategameUpgradesMembers.ExterminationConfigurationProperty, Any | BindingFlags.Instance);
                    Require(missing, _exterminationConfiguration, LategameUpgradesMembers.ContractsConfigurationType, LategameUpgradesMembers.ExterminationConfigurationProperty);
                }

                if (extermination != null)
                {
                    _amountSpawns = extermination.GetProperty(LategameUpgradesMembers.AmountSpawnsProperty, Any | BindingFlags.Instance);
                    Require(missing, _amountSpawns, LategameUpgradesMembers.ExterminationConfigurationType, LategameUpgradesMembers.AmountSpawnsProperty);
                }
            }
            catch (Exception e)
            {
                ContractsBootstrap.Log?.LogWarning($"{LogPrefix} Resolving LGU's contract objects failed; their objectives will stay blank: {e.Message}");
                return;
            }

            if (missing.Count == 0)
                return;

            var message = new StringBuilder();
            message.Append(LogPrefix).Append(" Lategame Upgrades is present but ").Append(missing.Count)
                .Append(missing.Count == 1 ? " objective member did not resolve" : " objective members did not resolve")
                .Append(" (the contract still plays; its card loses that detail): ");
            message.Append(string.Join(", ", missing.ToArray()));
            message.Append(". Verified against MoreShipUpgrades ").Append(LategameUpgradesMembers.VerifiedAgainstVersion).Append('.');
            ContractsBootstrap.Log?.LogWarning(message.ToString());
        }

        private static Type Resolve(Assembly assembly, string fullName, List<string> missing)
        {
            Type type = assembly.GetType(fullName, throwOnError: false);
            if (type == null)
                missing.Add(fullName);
            return type;
        }

        private static void Require(List<string> missing, object handle, string declaringType, string member)
        {
            if (handle == null)
                missing.Add(declaringType + "." + member);
        }
    }
}
