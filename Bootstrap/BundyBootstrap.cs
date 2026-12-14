using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Y4NGZCompany.Escalations.Bundy;
using Y4NGZCompany.Experience.Scan;
using Y4NGZCompany.Escalations.Bundy.AI;
using LethalLib.Modules;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZCompany.Bootstrap
{
    public static class BundyPlugin
    {
        internal static ManualLogSource Log;
        internal static BundyConfig ModConfig;
        internal static AssetBundle ModAssets;
        // Resolved via reflection by MoonEscalationState (The Stranger) — keep the field name stable.
        internal static EnemyType ChainsawEnemyType;

        // The Stranger's scan node reads this header and carries no sub line. The ScanNodes
        // native check reads both by reflection.
        private const string StrangerScanHeader = "The Stranger";
        private const string StrangerScanSubText = "";

        internal static void Initialize(
            ConfigFile config,
            ManualLogSource logger,
            GameObject hostGameObject,
            Harmony harmony)
        {
            Log = logger;
            Y4NGZCore.Diagnostics.ModuleLog.Bundy = logger;

            // Forced-critical windows normally expire from the owning
            // Bundy's Update; the host outlives every Bundy instance, so this is the backstop
            // that frees a player whose Bundy died or despawned mid-window. Registered as the
            // first thing this bootstrap does, so everything below can throw without losing the backstop.
            Y4NGZCore.Lifecycle.ModuleTickRegistry.RegisterTick(
                Y4NGZCore.Lifecycle.ModuleHarmonyIds.Contracted,
                Y4NGZCore.Lifecycle.ModuleTickOrder.BundyForcedCriticalBackstop,
                "BundyForcedCriticalFinisherBackstop",
                Y4NGZCompany.Escalations.Bundy.AI.BundyAIBase.TickForcedCriticalFinisherBackstop);

            try
            {
                ModConfig = new BundyConfig(config);

                // The finisher collision suppressor's round-boundary reset.
                // Isolated for the same reason
                // as the patches below: losing it leaks ignored collider pairs across a round, not
                // the enemy registration.
                TryPatch(harmony, typeof(Escalations.Bundy.BundyFinisherRoundLifecyclePatches),
                    "[Bundy] Finisher round-lifecycle patch failed to apply; suppressed collider "
                    + "pairs will not be cleared at a round boundary.");

                // Isolated: this one hooks a vanilla ClientRpc, so a signature drift in a future game
                // build must not take the bundle load and enemy registration below down with it.
                TryPatch(harmony, typeof(BundyTeleporterRevealPatch),
                    "[Bundy] Teleporter reveal patch failed to apply; the ship teleporter will stay a "
                    + "silent escape from the Stranger hunt.");

                // Isolated for the same reason: losing this one costs the spike-trap interaction,
                // not the enemy registration. Without it a slam instakills Bundy into a frozen
                // walking corpse.
                TryPatch(harmony, typeof(BundySpikeTrapPatch),
                    "[Bundy] Spike trap patch failed to apply; a spike roof trap slam will instakill "
                    + "Bundy into a frozen corpse instead of knocking him down.");

                // Isolated because this targets v81's explicit IHittable implementation.
                // Signature drift must cost only Bundy's cosmetic damage blood, not enemy registration.
                TryPatch(harmony, typeof(BundyDamageBloodPatch),
                    "[Bundy] Damage-blood patch failed to apply; hits will still deal damage but "
                    + "will not mark Bundy's body.");
                // Registered one class at a time and individually guarded: these hook seven
                // separate vanilla types, and a signature drift in any one of them must cost exactly
                // that event rather than the rest of the bus. A missing hook degrades his hearing;
                // a thrown exception here would cost the enemy registration below.
                TryPatchWorldNoiseHook(harmony, typeof(BundyBreakerNoisePatch), "breaker levers");
                TryPatchWorldNoiseHook(harmony, typeof(BundyBigDoorNoisePatch), "big doors");
                TryPatchWorldNoiseHook(harmony, typeof(BundyShipHornNoisePatch), "ship horn");
                TryPatchWorldNoiseHook(harmony, typeof(BundyTurretNoisePatch), "turret fire");
                TryPatchWorldNoiseHook(harmony, typeof(BundyTerminalNoisePatch), "terminal");
                TryPatchWorldNoiseHook(harmony, typeof(BundyScanPingNoisePatch), "scan ping");
                TryPatchWorldNoiseHook(harmony, typeof(BundyWalkieNoisePatch), "walkie");

                BundyVictimInteractionsBridge.TryInitialize();
                BundyVictimInteractionsBridge.TryRegisterVictimPack();
                // Registration usually defers here (the Interactions API initializes
                // after this plugin), in which case the retry inside IsAvailable performs the real
                // registration and preloads from there. Preload is idempotent and no-ops until the
                // pack is in, so calling it on both seams guarantees the first finisher of a
                // session never pays for a synchronous bundle load that can stall into a T-pose.
                BundyVictimInteractionsBridge.TryPreloadVictimInteractions();

                // Every Bundy bundle is opened, hashed and address-checked here, before
                // any catalogue or registration reads it. A refused set has already logged its one
                // error and unloaded itself; Bundy stays unregistered.
                if (!BundyAssetSet.Load()) return;
                ModAssets = BundyAssetSet.MainBundle;

                BundyPairedActionCatalog.Register(ModAssets);
                BundyAudioCatalog.Register(ModAssets);

                RegisterChainsaw(BundyAssetSet.ChainsawPrefab);

                // Optional effects sidecar and portal bundle: loaded after the required set, and never part of registration.
                BundySawFxAssets.Load();
                BundyPortalAssets.Load();
                BundyPortalPresenter.Subscribe();
                Y4NGZCore.Modules.Bundy.BundySummonRegistry.Register(
                    Y4NGZCompany.Escalations._Shared.MoonEscalationState.SummonProvider);
                Y4NGZCore.Lifecycle.ModuleTickRegistry.RegisterTeardown(
                    Y4NGZCore.Lifecycle.ModuleHarmonyIds.Contracted,
                    Y4NGZCore.Lifecycle.ModuleTeardownOrder.GameplayHudSurfaces,
                    "BundySummonRegistry",
                    () => Y4NGZCore.Modules.Bundy.BundySummonRegistry.Unregister(
                        Y4NGZCompany.Escalations._Shared.MoonEscalationState.SummonProvider));
                BundyPossessionDriver.Register();
                Y4NGZCore.Lifecycle.ModuleTickRegistry.RegisterTeardown(
                    Y4NGZCore.Lifecycle.ModuleHarmonyIds.Contracted,
                    Y4NGZCore.Lifecycle.ModuleTeardownOrder.GameplayHudSurfaces,
                    "BundyPossessionDriver",
                    BundyPossessionDriver.Unregister);
                TryPatch(harmony, typeof(BundySawChopMarkRoundPatches),
                    "[Bundy] Chop mark round-clear patch failed to apply; saw chop marks will fade out "
                    + "on their own but will not be cleared at a round boundary.");

                // The kicked-off door leaves: the host's message to every client and its late-join replay, and
                // the round boundaries that clear the loose copies.
                Y4NGZCore.Lifecycle.ModuleTickRegistry.RegisterTick(
                    Y4NGZCore.Lifecycle.ModuleHarmonyIds.Contracted,
                    Y4NGZCore.Lifecycle.ModuleTickOrder.BundyForcedCriticalBackstop,
                    "BundyDoorBreakaway",
                    Y4NGZCompany.Escalations.Bundy.AI.BundyDoorBreakaway.Tick);
                TryPatch(harmony, typeof(Y4NGZCompany.Escalations.Bundy.AI.BundyDoorBreakawayRoundPatches),
                    "[Bundy] Door leaf copy round-clear patch failed to apply; kicked-off door leaves will not be "
                    + "cleared at a round boundary.");

                Log.LogInfo($"{BundyPluginInfo.PLUGIN_NAME} v{BundyPluginInfo.PLUGIN_VERSION} scaffold loaded.");
            }
            catch (Exception e)
            {
                Log.LogError($"[{BundyPluginInfo.PLUGIN_NAME}] Initialization failed: {e}");
            }
        }

        // One world-noise hook, patched in isolation. Every one of these targets a vanilla
        // type we do not control, so the failure mode that matters is a future game build renaming a
        // method: that must cost the one event and log why, not throw out of Initialize.
        private static void TryPatchWorldNoiseHook(Harmony harmony, Type patchType, string what)
        {
            TryPatch(harmony, patchType,
                $"[Bundy] World-noise hook for {what} failed to apply; that event will not reach "
                + "his perception.");
        }

        // Patches one class in isolation: a failure logs `failure` and the exception message as a
        // warning and never reaches the caller.
        private static void TryPatch(Harmony harmony, Type patchType, string failure)
        {
            try
            {
                harmony.PatchAll(patchType);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"{failure} {ex.Message}");
            }
        }

        // BundyAssetSet has already proved the prefab carries NetworkObject and BundyAIChainsaw.
        private static void RegisterChainsaw(GameObject prefab)
        {
            PreparePrefab<BundyAIChainsaw>(prefab, StrangerScanHeader, StrangerScanSubText, "BundyChainsaw");

            EnsureChainsawAccuRigSkinGuard(prefab);
            EnsureChainsawFacialController(prefab);
            EnsureChainsawHandIK(prefab);
            EnsureChainsawPropSpin(prefab);
            EnsureChainsawRumble(prefab);
            EnsureChainsawBladeHitbox(prefab);

            ChainsawEnemyType = CreateEnemyType(prefab, "BundyChainsaw");
            var ai = prefab.GetComponent<BundyAIChainsaw>();
            ai.enemyType = ChainsawEnemyType;

            TerminalNode node = CreateTerminalNode(
                "The Stranger",
                "The Stranger\n\nDanger level: Unknown\n\nA masked figure with a chainsaw who hunts crews on contract moons. Do not let him corner you.\n\n");
            TerminalKeyword keyword = CreateTerminalKeyword("stranger", node);

            // Spawn weight is hard-clamped to 0: a vanilla-spawned Bundy has no escalation targeting
            // (no Stranger assignment and no fallback targeter), so he would idle
            // forever. The LethalLib registration itself is kept for its network-prefab registration.
            RegisterEnemy(ChainsawEnemyType, 0, node, keyword, "Bundy Chainsaw");
        }

        private static void PreparePrefab<TAI>(GameObject prefab, string scanHeader, string scanSubText, string hashKey)
            where TAI : BundyAIBase
        {
            AssignUniqueNetworkHash(prefab, hashKey);

            TAI ai = prefab.GetComponent<TAI>();
            WireEnemyAIFields(prefab, ai);
            EnsureBehaviourStates(ai);
            EnsureScanNode(prefab, scanHeader, scanSubText);
            EnsureEnemyCollision(prefab, ai);

            DumpPrefabComponents(prefab);
        }

        // Wiring diagnostic: dump every component on the root and the Visual (animator) GameObject
        // of the patched prefab. Search: "BundyComponentDump"
        internal static bool DebugLogsEnabled => ModConfig?.DebugLogs?.Value ?? false;

        // Routine wire-up receipts are success paths, so they go through the Bundy log gate as info.
        private static void LogWireUpReceipt(string message)
        {
            if (BundyLogGate.Allows(BundyLogCategory.Core, 1))
                Log.LogInfo(message);
        }

        private static void DumpPrefabComponents(GameObject prefab)
        {
            if (!DebugLogsEnabled)
                return;

            try
            {
                DumpComponents("root:" + prefab.name, prefab);

                Animator animator = prefab.GetComponent<Animator>() ?? prefab.GetComponentInChildren<Animator>(true);
                if (animator != null && animator.gameObject != prefab)
                    DumpComponents("visual:" + animator.gameObject.name, animator.gameObject);
                else if (animator == null)
                    Log.LogWarning($"BundyComponentDump prefab '{prefab.name}' has NO Animator (no Visual to dump).");
            }
            catch (Exception e)
            {
                Log.LogWarning($"BundyComponentDump exception for '{prefab?.name}': {e.GetType().Name}: {e.Message}");
            }
        }

        private static void DumpComponents(string label, GameObject go)
        {
            var sb = new StringBuilder();
            sb.Append("BundyComponentDump [").Append(label).Append("] activeSelf=").Append(go.activeSelf).Append(": ");
            Component[] comps = go.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(comps[i] != null ? comps[i].GetType().Name : "<missing-script>");
            }
            Log.LogWarning(sb.ToString());
        }

        private static void EnsureBehaviourStates(BundyAIBase ai)
        {
            ai.enemyBehaviourStates = BundyAIBase.CreateSafeBehaviourStates();
            ai.currentBehaviourStateIndex = BundyAIBase.BehaviourStateIdle;
            ai.previousBehaviourStateIndex = BundyAIBase.BehaviourStateIdle;
            ai.currentBehaviourState = ai.enemyBehaviourStates[BundyAIBase.BehaviourStateIdle];
        }

        private static void WireEnemyAIFields(GameObject prefab, EnemyAI ai)
        {
            Animator animator = prefab.GetComponent<Animator>() ?? prefab.GetComponentInChildren<Animator>(true);
            if (animator != null)
            {
                ai.creatureAnimator = animator;
                if (ai is BundyAIBase bundyAi)
                    EnsureAnimationEventForwarder(animator, bundyAi);
            }
            else Log.LogWarning($"[Bundy] Prefab '{prefab.name}' has no Animator.");

            NavMeshAgent navAgent = prefab.GetComponent<NavMeshAgent>() ?? prefab.GetComponentInChildren<NavMeshAgent>(true);
            if (navAgent != null) ai.agent = navAgent;
            else Log.LogWarning($"[Bundy] Prefab '{prefab.name}' has no NavMeshAgent.");

            AudioSource sfx = FindAudioSource(prefab, "CreatureSFX");
            if (sfx != null) ai.creatureSFX = sfx;
            else Log.LogWarning($"[Bundy] Prefab '{prefab.name}' has no CreatureSFX AudioSource.");

            AudioSource voice = FindAudioSource(prefab, "CreatureVoice") ?? FindAudioSource(prefab, "Footsteps");
            if (voice != null) ai.creatureVoice = voice;
            else Log.LogWarning($"[Bundy] Prefab '{prefab.name}' has no CreatureVoice/Footsteps AudioSource.");

            Transform eye = prefab.transform.Find("EyeTransform");
            if (eye == null)
            {
                var eyeGo = new GameObject("EyeTransform");
                eyeGo.transform.SetParent(prefab.transform, false);
                eyeGo.transform.localPosition = new Vector3(0f, 1.6f, 0.15f);
                eye = eyeGo.transform;
                Log.LogWarning($"[Bundy] Created missing EyeTransform on prefab '{prefab.name}'.");
            }
            ai.eye = eye;
        }

        private static void EnsureEnemyCollision(GameObject prefab, EnemyAI ai)
        {
            int enemyLayer = LayerMask.NameToLayer("Enemies");
            if (enemyLayer >= 0)
                prefab.layer = enemyLayer;
            else
                Log.LogWarning("[Bundy] Layer 'Enemies' was not found; leaving root collision layer unchanged.");

            TrySetTag(prefab, "Enemy");

            CapsuleCollider body = prefab.GetComponent<CapsuleCollider>();
            if (body == null)
                body = prefab.AddComponent<CapsuleCollider>();

            body.isTrigger = false;
            body.direction = 1;
            body.center = new Vector3(0f, 1.0f, 0f);
            body.radius = 0.38f;
            body.height = 2.0f;

            Transform collision = prefab.transform.Find("Collision");
            if (collision == null)
            {
                GameObject go = new GameObject("Collision");
                go.transform.SetParent(prefab.transform, false);
                collision = go.transform;
                Log.LogWarning($"[Bundy] Created missing EnemyAICollisionDetect hitbox on prefab '{prefab.name}'.");
            }

            if (enemyLayer >= 0)
                collision.gameObject.layer = enemyLayer;
            TrySetTag(collision.gameObject, "Enemy");

            CapsuleCollider hitbox = collision.GetComponent<CapsuleCollider>();
            if (hitbox == null)
                hitbox = collision.gameObject.AddComponent<CapsuleCollider>();

            hitbox.isTrigger = true;
            hitbox.direction = 1;
            hitbox.center = new Vector3(0f, 1.05f, 0f);
            hitbox.radius = 0.72f;
            hitbox.height = 2.15f;

            EnemyAICollisionDetect detect = collision.GetComponent<EnemyAICollisionDetect>();
            if (detect == null)
                detect = collision.gameObject.AddComponent<EnemyAICollisionDetect>();

            detect.mainScript = ai;
            detect.alwaysAllowHitting = true;
            detect.canCollideWithEnemies = false;
            detect.onlyCollideWhenGrounded = false;
        }

        private static void TrySetTag(GameObject gameObject, string tag)
        {
            try
            {
                gameObject.tag = tag;
            }
            catch (UnityException)
            {
                Log.LogWarning($"[Bundy] Tag '{tag}' was not found; leaving '{gameObject.name}' tag unchanged.");
            }
        }

        private static void EnsureAnimationEventForwarder(Animator animator, BundyAIBase ai)
        {
            if (animator == null || ai == null)
                return;

            var forwarder = animator.GetComponent<BundyAnimationEventForwarder>();
            if (forwarder == null)
            {
                animator.gameObject.AddComponent<BundyAnimationEventForwarder>();
                Log.LogInfo($"[Bundy] Added AnimationEvent forwarder to '{animator.gameObject.name}'.");
            }
        }

        private static void EnsureChainsawHandIK(GameObject prefab)
        {
            Animator animator = prefab.GetComponent<Animator>() ?? prefab.GetComponentInChildren<Animator>(true);
            Transform target = FindChildRecursive(prefab.transform, "BundyChainsaw_RightHandIKTarget");
            Transform prop = FindChildRecursive(prefab.transform, "BundyProp_Chainsaw");
            if (animator == null || target == null)
            {
                Log.LogWarning(
                    $"[Bundy] Chainsaw hand IK skipped for '{prefab.name}': " +
                    $"animator={(animator != null ? animator.name : "<missing>")}, " +
                    $"target={(target != null ? target.name : "<missing>")}.");
                return;
            }

            RepairChainsawHandIKTarget(prefab, target);

            var ik = animator.GetComponent<BundyChainsawHandIK>();
            bool existed = ik != null;
            if (ik == null)
            {
                ik = animator.gameObject.AddComponent<BundyChainsawHandIK>();
            }

            ik.animator = animator;
            ik.rightHandTarget = target;
            ik.chainsawProp = prop;
            Transform canonicalArmature = FindChildRecursive(animator.transform, "Armature");
            bool canonicalGenericRig = (animator.avatar == null || !animator.avatar.isHuman) &&
                canonicalArmature != null &&
                FindChildRecursive(canonicalArmature, "upperarm_r") != null &&
                FindChildRecursive(canonicalArmature, "lowerarm_r") != null &&
                FindChildRecursive(canonicalArmature, "hand_r") != null;
            // Baked clips own two-hand chainsaw grip; keep constant runtime two-bone override
            // disabled by default so it never fights spine-space authored poles.
            bool solverDisabled = ModConfig?.ChainsawDisableGenericGripSolver?.Value ?? false;
            bool enableTwoBoneGrip = canonicalGenericRig && !solverDisabled && BundyHandIkPolicy.DefaultGenericTwoBoneGripEnabled;
            ik.overrideAnimatedRightHandTarget = enableTwoBoneGrip;
            ik.rightHandTargetLocalAnchor = new Vector3(0.0689f, 0.1238f, -0.2321f);
            ik.genericTwoBoneGrip = enableTwoBoneGrip;
            ik.disableBasicAttackIK = BundyHandIkPolicy.DisableBasicAttackIk;
            ik.rightHandPositionWeight = BundyHandIkPolicy.DefaultLocomotionPositionWeight;
            ik.rightHandRotationWeight = 0f;
            ik.basicAttackPositionWeight = BundyHandIkPolicy.DefaultBasicAttackPositionWeight;
            ik.basicAttackRotationWeight = 0f;
            ik.basicAttackPeakPositionWeight = BundyHandIkPolicy.DefaultBasicAttackPeakPositionWeight;
            ik.basicAttackPeakRotationWeight = 0f;
            ik.basicAttackBlendSeconds = 0.12f;
            ik.stateGatedIK = true;
            ik.CaptureRestPoseFromRig();

            LogWireUpReceipt(
                $"[Bundy] Chainsaw hand IK wired for '{prefab.name}': animator='{animator.name}', " +
                $"target='{GetRelativePath(prefab.transform, target)}', componentExisted={existed}, stateGated={ik.stateGatedIK}, " +
                $"prop='{(prop != null ? GetRelativePath(prefab.transform, prop) : "<missing>")}', " +
                $"locoWeights=({ik.rightHandPositionWeight:F2},{ik.rightHandRotationWeight:F2}), " +
                $"attackWeights=({ik.basicAttackPositionWeight:F2},{ik.basicAttackRotationWeight:F2}), " +
                $"attackPeak=({ik.basicAttackPeakPositionWeight:F2},{ik.basicAttackPeakRotationWeight:F2}), attackBlend={ik.basicAttackBlendSeconds:F2}s, " +
                $"disableBasicAttackIK={ik.disableBasicAttackIK} " +
                $"(canonicalGeneric={canonicalGenericRig}, solverDisabled={solverDisabled}), " +
                $"genericTwoBone={ik.genericTwoBoneGrip}, targetAnchor={ik.rightHandTargetLocalAnchor}.");
        }

        private static void EnsureChainsawFacialController(GameObject prefab)
        {
            if (prefab == null)
                return;

            // AssetBundle MonoBehaviours resolve by assembly identity. The Unity
            // proof project's serialized BundyLipsync therefore becomes a missing
            // script in-game; always add the controller from this production DLL.
            BundyLipsync face = prefab.GetComponent<BundyLipsync>();
            bool existed = face != null;
            if (face == null)
                face = prefab.AddComponent<BundyLipsync>();

            face.autoBlink = true;
            face.animateVisemes = true;
            // #2210 D4: Head, lower Teeth, and Tongue carry standalone anatomical Jaw_Open
            // blendshapes; retire CC_Base_JawRoot rotation and sample pre-computed viseme
            // tracks strictly synced to voiceSource.isPlaying + voiceSource.time.
            face.driveJawBone = false;
            face.maxJaw = 1f;
            face.envelopeExponent = 0.75f;
            face.speechFloor = 0.06f;
            face.attackSpeed = 32f;
            face.releaseSpeed = 16f;
            face.firstBlinkDelaySeconds = 1.25f;
            face.blinkCloseSeconds = 0.14f;
            face.blinkOpenSeconds = 0.20f;
            face.blinkIntervalMin = 2.5f;
            face.blinkIntervalMax = 5f;
            face.RebuildBindings();
            LogWireUpReceipt(
                $"[Bundy] CC5 facial controller wired from production assembly for '{prefab.name}': " +
                $"componentExisted={existed}, resolved={face.IsResolved}, renderers={face.BoundRendererCount}, " +
                $"channels={face.BoundChannelCount}, jawTargets={face.GetBoundTargetCount("Jaw_Open")}, " +
                $"blinkTargets=({face.GetBoundTargetCount("Eye_Blink_L")},{face.GetBoundTargetCount("Eye_Blink_R")}), " +
                $"voice='{(face.voiceSource != null ? face.voiceSource.name : "<missing>")}'.");
        }

        private static void EnsureChainsawBladeHitbox(GameObject prefab)
        {
            var ai = prefab.GetComponent<BundyAIBase>();
            Transform prop = FindChildRecursive(prefab.transform, "BundyProp_Chainsaw");
            if (ai == null || prop == null)
            {
                Log.LogWarning(
                    $"[Bundy] Chainsaw blade hitbox skipped for '{prefab.name}': " +
                    $"ai={(ai != null)}, prop={(prop != null ? GetRelativePath(prefab.transform, prop) : "<missing>")}.");
                return;
            }

            Transform bladeRoot = FindChainsawBladeRoot(prop);
            var hitbox = bladeRoot.GetComponent<BundyChainsawBladeHitbox>();
            bool existed = hitbox != null;
            if (hitbox == null)
                hitbox = bladeRoot.gameObject.AddComponent<BundyChainsawBladeHitbox>();

            hitbox.Configure(ai, bladeRoot);
            hitbox.radius = 0.24f;
            hitbox.padding = 0.1f;
            hitbox.segmentTrimFraction = 0.08f;
            LogWireUpReceipt(
                $"[Bundy] Chainsaw blade hitbox wired for '{prefab.name}': " +
                $"prop='{GetRelativePath(prefab.transform, prop)}', bladeRoot='{GetRelativePath(prefab.transform, bladeRoot)}', componentExisted={existed}, " +
                $"radius={hitbox.radius:F2}, padding={hitbox.padding:F2}, trim={hitbox.segmentTrimFraction:F2}.");
        }

        private static void EnsureChainsawPropSpin(GameObject prefab)
        {
            Transform prop = FindChildRecursive(prefab.transform, "BundyProp_Chainsaw");
            Transform custom = prop != null ? FindChildRecursive(prop, "BundyCustomChainsaw_Animated") : null;
            Animator animator = custom != null ? custom.GetComponent<Animator>() ?? custom.GetComponentInChildren<Animator>(true) : null;
            if (prop == null || custom == null || animator == null)
            {
                Log.LogWarning(
                    $"[Bundy] Chainsaw prop spin skipped for '{prefab.name}': " +
                    $"prop={(prop != null ? GetRelativePath(prefab.transform, prop) : "<missing>")}, " +
                    $"custom={(custom != null ? GetRelativePath(prefab.transform, custom) : "<missing>")}, animator={(animator != null)}.");
                return;
            }

            var spin = prop.GetComponent<BundyChainsawPropSpin>();
            bool existed = spin != null;
            if (spin == null)
                spin = prop.gameObject.AddComponent<BundyChainsawPropSpin>();

            spin.propAnimator = animator;
            spin.startStopped = true;
            spin.spinSpeed = 1f;
            spin.spinStateName = "Anim_Chainsaw_On";

            LogWireUpReceipt(
                $"[Bundy] Chainsaw prop spin wired for '{prefab.name}': " +
                $"prop='{GetRelativePath(prefab.transform, prop)}', custom='{GetRelativePath(prefab.transform, custom)}', " +
                $"animator='{animator.name}', componentExisted={existed}, state='{spin.spinStateName}'.");
        }

        // Cosmetic engine vibration. Sits on the prop itself, alongside BundyChainsawPropSpin — the two
        // do not conflict: spin drives the Animator on the BundyCustomChainsaw_Animated CHILD (the
        // blade-chain loop) and never touches the prop transform, while the rumble only ever writes the
        // prop's localRotation.
        private static void EnsureChainsawRumble(GameObject prefab)
        {
            Transform prop = FindChildRecursive(prefab.transform, "BundyProp_Chainsaw");
            if (prop == null)
            {
                Log.LogWarning($"[Bundy] Chainsaw rumble skipped for '{prefab.name}': BundyProp_Chainsaw not found.");
                return;
            }

            var rumble = prop.GetComponent<BundyChainsawRumble>();
            bool existed = rumble != null;
            if (rumble == null)
                rumble = prop.gameObject.AddComponent<BundyChainsawRumble>();

            rumble.prop = prop;
            rumble.bladeAxis = BundyChainsawRumble.DefaultBladeAxis;

            LogWireUpReceipt(
                $"[Bundy] Chainsaw rumble wired for '{prefab.name}': " +
                $"prop='{GetRelativePath(prefab.transform, prop)}', componentExisted={existed}, " +
                $"axis={rumble.bladeAxis}, " +
                $"enabled={ModConfig?.ChainsawRumbleEnabled?.Value}, " +
                $"freq={ModConfig?.ChainsawRumbleFrequencyHz?.Value}Hz, " +
                $"amplitude={ModConfig?.ChainsawRumbleAmplitudeDegrees?.Value}deg, " +
                $"revGain={ModConfig?.ChainsawRumbleRevGain?.Value}.");
        }

        private static Transform FindChainsawBladeRoot(Transform prop)
        {
            if (prop == null)
                return null;

            string[] exactNames =
            {
                "ChainsawBlade",
                "Chainsaw_Blade",
                "Blade",
                "Bar",
                "Chain",
                "ChainsawMesh",
                "Chainsaw_mesh",
            };

            for (int i = 0; i < exactNames.Length; i++)
            {
                Transform match = FindChildRecursive(prop, exactNames[i]);
                if (match != null)
                    return match;
            }

            Transform containsMatch = FindChildNameContaining(prop, "blade") ??
                FindChildNameContaining(prop, "bar") ??
                FindChildNameContaining(prop, "chain") ??
                FindChildNameContaining(prop, "saw");
            return containsMatch ?? prop;
        }

        private static Transform FindChildNameContaining(Transform parent, string needle)
        {
            if (parent == null || string.IsNullOrEmpty(needle))
                return null;

            foreach (Transform child in parent)
            {
                if (child.name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                    return child;

                Transform nested = FindChildNameContaining(child, needle);
                if (nested != null)
                    return nested;
            }

            return null;
        }

        private static void RepairChainsawHandIKTarget(GameObject prefab, Transform target)
        {
            if (prefab == null || target == null || target.parent == null)
                return;

            Transform parent = target.parent;
            Vector3 before = target.localPosition;
            // The baked source clips carry a centimetre-space target at
            // (0.7925, 0.6808, -0.4218). Dividing by the prop's 100 scale still
            // left it 1.6-1.9 m from the canonical hand. This anchor is the real
            // hand position captured in prop space from Chainsaw_Idle and is also
            // stable in Chainsaw_WalkForward (within 2 mm).
            Vector3 repaired = new Vector3(0.0689f, 0.1238f, -0.2321f);
            target.localPosition = repaired;
            LogWireUpReceipt(
                $"[Bundy] Repaired chainsaw hand IK target for '{prefab.name}': parent='{parent.name}', " +
                $"localPosition {before} -> {repaired} (canonical idle grip anchor).");
        }

        private static void EnsureChainsawAccuRigSkinGuard(GameObject prefab)
        {
            Transform visual = FindChildRecursive(prefab.transform, "Visual");
            if (visual == null)
            {
                Log.LogWarning($"[Bundy] AccuRig skin guard skipped for '{prefab.name}': missing Visual child.");
                return;
            }

            if (FindChildRecursive(visual, "CC_Base_Hip") == null && FindChildRecursive(visual, "CC_Base_Pelvis") == null)
            {
                Log.LogInfo($"[Bundy] AccuRig skin guard skipped for '{prefab.name}': Visual is not an AccuRig hierarchy.");
                return;
            }

            Transform canonicalArmature = FindChildRecursive(visual, "Armature");
            if (canonicalArmature != null &&
                FindChildRecursive(canonicalArmature, "pelvis") != null &&
                FindChildRecursive(canonicalArmature, "hand_l") != null &&
                FindChildRecursive(canonicalArmature, "hand_r") != null)
            {
                Log.LogInfo(
                    $"[Bundy] AccuRig skin guard skipped for '{prefab.name}': the live body uses the canonical " +
                    "Armature/pelvis/hand_l/hand_r rig; CC_Base bones belong only to the nested facial proof.");
                return;
            }

            var guard = visual.GetComponent<BundyAccuRigSkinGuard>();
            bool existed = guard != null;
            if (guard == null)
                guard = visual.gameObject.AddComponent<BundyAccuRigSkinGuard>();

            guard.PinHipTranslation = ModConfig?.ChainsawPinAccuRigHipTranslation?.Value ?? true;
            guard.ConfigurePrefabVisual();
            LogWireUpReceipt(
                $"[Bundy] AccuRig skin guard wired for '{prefab.name}': visual='{GetRelativePath(prefab.transform, visual)}', " +
                $"componentExisted={existed}, pinHipTranslation={guard.PinHipTranslation}. It pins the AccuRig FBX basis after Animator updates to prevent exploded skinned meshes.");
        }

        private static AudioSource FindAudioSource(GameObject prefab, string childName)
        {
            Transform child = prefab.transform.Find(childName);
            return child != null ? child.GetComponent<AudioSource>() : null;
        }

        private static Transform FindChildRecursive(Transform parent, string childName)
        {
            if (parent == null)
                return null;

            foreach (Transform child in parent)
            {
                if (child.name == childName)
                    return child;

                Transform nested = FindChildRecursive(child, childName);
                if (nested != null)
                    return nested;
            }

            return null;
        }

        private static string GetRelativePath(Transform root, Transform target)
        {
            if (root == null || target == null)
                return "<null>";
            if (root == target)
                return "<root>";

            var names = new Stack<string>();
            for (Transform current = target; current != null && current != root; current = current.parent)
                names.Push(current.name);

            return names.Count > 0 ? string.Join("/", names.ToArray()) : target.name;
        }

        private static void EnsureScanNode(GameObject prefab, string headerText, string subText)
        {
            Transform scanNode = prefab.transform.Find("ScanNode");
            if (scanNode == null)
            {
                var go = new GameObject("ScanNode");
                go.transform.SetParent(prefab.transform, false);
                go.transform.localPosition = new Vector3(0f, 1.5f, 0f);

                TrySetTag(go, "DoNotSet");

                scanNode = go.transform;
                Log.LogWarning($"[Bundy] Created missing ScanNode on prefab '{prefab.name}'.");
            }

            if (scanNode.GetComponent<Collider>() == null)
            {
                var box = scanNode.gameObject.AddComponent<BoxCollider>();
                box.isTrigger = true;
                box.size = new Vector3(0.6f, 0.6f, 0.6f);
            }

            // Vanilla HUDManager reads the scan hit through RaycastHit.transform, which is the attached
            // Rigidbody's transform. The prefab root ships a kinematic Rigidbody, so without a body of its
            // own the hit resolves to the root, which has no ScanNodeProperties, and the node is rejected.
            Rigidbody scanBody = scanNode.GetComponent<Rigidbody>();
            if (scanBody == null) scanBody = scanNode.gameObject.AddComponent<Rigidbody>();
            scanBody.isKinematic = true;
            scanBody.useGravity = false;

            var props = scanNode.GetComponent<ScanNodeProperties>();
            if (props == null) props = scanNode.gameObject.AddComponent<ScanNodeProperties>();

            ScanNodePolicy.Apply(props, ScanNodeRole.Enemy, ScanNodePolicy.Danger, headerText, subText);
        }

        private static EnemyType CreateEnemyType(GameObject prefab, string enemyName)
        {
            var enemyType = ScriptableObject.CreateInstance<EnemyType>();
            enemyType.enemyName = enemyName;
            enemyType.enemyPrefab = prefab;
            enemyType.PowerLevel = 3f;
            enemyType.DiversityPowerLevel = 1;
            enemyType.MaxCount = 1;
            enemyType.canDie = true;
            enemyType.canBeStunned = true;
            enemyType.canBeDestroyed = true;
            enemyType.stunTimeMultiplier = 1f;
            enemyType.stunGameDifficultyMultiplier = 1f;
            enemyType.destroyOnDeath = false;
            enemyType.doorSpeedMultiplier = 1f;
            enemyType.isOutsideEnemy = true;
            enemyType.isDaytimeEnemy = false;
            enemyType.normalizedTimeInDayToLeave = 1f;
            enemyType.probabilityCurve = new AnimationCurve(
                new Keyframe(0f, 1f), new Keyframe(1f, 1f));
            enemyType.numberSpawnedFalloff = new AnimationCurve(
                new Keyframe(0f, 1f), new Keyframe(1f, 1f));
            return enemyType;
        }

        private static TerminalNode CreateTerminalNode(string creatureName, string displayText)
        {
            var node = ScriptableObject.CreateInstance<TerminalNode>();
            node.displayText = displayText;
            node.creatureName = creatureName;
            node.maxCharactersToType = 35;
            node.clearPreviousText = true;
            return node;
        }

        private static TerminalKeyword CreateTerminalKeyword(string word, TerminalNode node)
        {
            var keyword = ScriptableObject.CreateInstance<TerminalKeyword>();
            keyword.word = word;
            keyword.isVerb = false;
            keyword.specialKeywordResult = node;
            return keyword;
        }

        private static void RegisterEnemy(EnemyType enemyType, int spawnWeight, TerminalNode node, TerminalKeyword keyword, string label)
        {
            LethalLib.Modules.NetworkPrefabs.RegisterNetworkPrefab(enemyType.enemyPrefab);

            Enemies.RegisterEnemy(
                enemyType,
                spawnWeight,
                Levels.LevelTypes.All,
                Enemies.SpawnType.Outside,
                node,
                keyword
            );

            Log.LogInfo($"[Bundy] Registered {label}: spawnWeight={spawnWeight}, levels=All, spawnType=Outside.");
        }

        private static void AssignUniqueNetworkHash(GameObject prefab, string hashKey)
        {
            try
            {
                var netObj = prefab.GetComponent<NetworkObject>();
                if (netObj == null) return;

                byte[] bytes = MD5.Create().ComputeHash(
                    Encoding.UTF8.GetBytes(BundyPluginInfo.PLUGIN_GUID + "." + hashKey));
                uint hash = BitConverter.ToUInt32(bytes, 0);

                var prop = typeof(NetworkObject).GetProperty("GlobalObjectIdHash",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (prop != null && prop.CanWrite)
                {
                    prop.SetValue(netObj, hash);
                }
                else
                {
                    var field = typeof(NetworkObject).GetField("GlobalObjectIdHash",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (field != null) field.SetValue(netObj, hash);
                    else Log.LogWarning($"[Bundy] Could not locate NetworkObject.GlobalObjectIdHash on '{prefab.name}'.");
                }

                Log.LogInfo($"[Bundy] {prefab.name} NetworkObject GlobalObjectIdHash = {hash}");
            }
            catch (Exception e)
            {
                Log.LogError($"[Bundy] AssignUniqueNetworkHash failed for '{prefab.name}': {e}");
            }
        }
    }
}



