using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Facility.Interior;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// Runtime composition for the visual-only Blender art kit. Physics and interaction remain
    /// code-owned so the bundle can be absent or replaced without changing network behaviour.
    /// </summary>
    internal static partial class PestControlTrapAssembler
    {
        private static readonly string[] RequiredArtParts =
        {
            "PestTrap_Rail",
            "PestTrap_Stile",
            "PestTrap_MeshPanel",
            "PestTrap_Post",
            "PestTrap_PostBase",
            "PestTrap_WinchHead",
            "PestTrap_WinchControlBox",
            "PestTrap_PlatformTile",
            "PestTrap_PlatformEdge",
            "PestTrap_RopeEye",
            "PestTrap_LeverBase",
            "PestTrap_LeverArm",
            "PestTrap_CeilingLampMount",
            "PestTrap_CeilingLampHead"
        };

        /// <summary>
        /// Fractions of the lamp ring radius to probe for a ceiling, outermost first. The ring
        /// itself overhangs the fence, so the inner samples are the fallback that keeps a lamp
        /// attached to geometry the placement check already proved exists over the platform.
        /// </summary>
        private static readonly float[] CeilingProbeInsets = { 1f, 0.82f, 0.64f, 0.45f, 0.25f, 0f };
        private const float CeilingLampMaxRayMeters = 16f;
        private const float CeilingLampLumens = 2400f;
        private const float CeilingLampInnerSpotPercent = 58f;
        private const float CeilingLampSpotAngle = 66f;

        private static bool _loggedMissingArtKit;
        private static bool _loggedAuthoredFailure;
        private static bool _loggedOpenCeilingLamp;

        private static bool TryBuildAuthored(
            GameObject root,
            Vector3 center,
            float yaw,
            float side,
            float panelHeight,
            float restBottom,
            float postHeight,
            float ceilingClearance,
            bool interactive,
            bool withLever,
            Vector3 leverPosition,
            float leverYaw,
            out PestControlTrapPreview preview)
        {
            preview = null;
            GameObject artKit = ContractAssetLoader.PestControlTrapArtKitPrefab;
            if (artKit == null)
            {
                if (!_loggedMissingArtKit)
                {
                    _loggedMissingArtKit = true;
                    ContractsBootstrap.Log?.LogWarning(
                        "[MoonContracts.PestControl] Authored trap art is unavailable; using primitive visuals.");
                }
                return false;
            }

            var parts = new Dictionary<string, Transform>(StringComparer.Ordinal);
            for (int i = 0; i < RequiredArtParts.Length; i++)
            {
                Transform part = FindArtPart(artKit.transform, RequiredArtParts[i]);
                if (part == null)
                {
                    if (!_loggedAuthoredFailure)
                    {
                        _loggedAuthoredFailure = true;
                        ContractsBootstrap.Log?.LogWarning(
                            $"[MoonContracts.PestControl] Art kit is missing {RequiredArtParts[i]}; using primitive visuals.");
                    }
                    return false;
                }
                parts.Add(RequiredArtParts[i], part);
            }

            var authoredRoot = new GameObject("AuthoredVisuals");
            authoredRoot.transform.SetParent(root.transform, false);
            GameObject externalLights = null;
            // #716: from here on CloneArtPart only places host transforms; the ~150 template
            // instantiations are queued and drained under a per-frame budget below.
            BeginDeferredArtParts();
            var keptColliders = new HashSet<Collider>();
            try
            {
                float fenceSide = Mathf.Max(1f, side - FenceInsetMeters);
                float halfFence = fenceSide * 0.5f;
                int panelsPerSide = Mathf.Max(1, Mathf.RoundToInt(fenceSide / TargetPanelWidth));

                CloneArtPart(
                    parts["PestTrap_PlatformTile"], authoredRoot.transform, "Platform",
                    Vector3.zero, Quaternion.identity, new Vector3(side, side, 1f), new Vector2(side, side));
                if (interactive)
                    keptColliders.Add(BuildAuthoredPlatformCollider(authoredRoot.transform, side));

                BuildAuthoredPlatformEdges(parts, authoredRoot.transform, side);

                var fence = new GameObject("FenceAssembly");
                fence.transform.SetParent(authoredRoot.transform, false);
                fence.transform.localPosition = new Vector3(0f, restBottom, 0f);
                var sealColliders = new List<Collider>(4);
                var sealObstacles = new List<NavMeshObstacle>(4);
                BuildAuthoredFenceSide(parts, fence.transform, "North", new Vector3(0f, 0f, halfFence), 0f, fenceSide, panelHeight, panelsPerSide, interactive, sealColliders, sealObstacles);
                BuildAuthoredFenceSide(parts, fence.transform, "South", new Vector3(0f, 0f, -halfFence), 180f, fenceSide, panelHeight, panelsPerSide, interactive, sealColliders, sealObstacles);
                BuildAuthoredFenceSide(parts, fence.transform, "East", new Vector3(halfFence, 0f, 0f), 90f, fenceSide, panelHeight, panelsPerSide, interactive, sealColliders, sealObstacles);
                BuildAuthoredFenceSide(parts, fence.transform, "West", new Vector3(-halfFence, 0f, 0f), 270f, fenceSide, panelHeight, panelsPerSide, interactive, sealColliders, sealObstacles);

                var ropes = new LineRenderer[4];
                var ropeAnchors = new Transform[4];
                var corners = new[]
                {
                    new Vector2(halfFence, halfFence),
                    new Vector2(halfFence, -halfFence),
                    new Vector2(-halfFence, halfFence),
                    new Vector2(-halfFence, -halfFence)
                };
                for (int i = 0; i < corners.Length; i++)
                {
                    Vector3 postLocal = new Vector3(corners[i].x, 0f, corners[i].y);
                    Vector3 inward = -postLocal.normalized;
                    Quaternion inwardRotation = Quaternion.LookRotation(-inward, Vector3.up);
                    CloneArtPart(parts["PestTrap_PostBase"], authoredRoot.transform, "PostBase" + i,
                        postLocal, inwardRotation, Vector3.one, Vector2.one);
                    CloneArtPart(parts["PestTrap_Post"], authoredRoot.transform, "Post" + i,
                        postLocal, inwardRotation, new Vector3(1f, 1f, postHeight), new Vector2(1f, postHeight));
                    Transform pulley = CloneArtPart(parts["PestTrap_WinchHead"], authoredRoot.transform, "Winch" + i,
                        postLocal + Vector3.up * postHeight, inwardRotation, Vector3.one, Vector2.one);
                    CloneArtPart(parts["PestTrap_WinchControlBox"], authoredRoot.transform, "WinchControl" + i,
                        postLocal + Vector3.up * Mathf.Max(0.8f, postHeight - 0.8f), inwardRotation, Vector3.one, Vector2.one);

                    Transform anchor = CloneArtPart(parts["PestTrap_RopeEye"], fence.transform, "RopeAnchor" + i,
                        new Vector3(corners[i].x, panelHeight, corners[i].y), inwardRotation, Vector3.one, Vector2.one);
                    ropeAnchors[i] = anchor;
                    ropes[i] = BuildAuthoredRope(authoredRoot.transform, "Rope" + i, pulley.position, anchor.position);
                }

                // The lever goes at the pose it was given, never one solved here; see BuildLever.
                InteractTrigger trigger = null;
                Transform leverArm = null;
                if (withLever)
                {
                    var lever = new GameObject("Lever");
                    lever.transform.SetParent(authoredRoot.transform, true);
                    lever.transform.SetPositionAndRotation(leverPosition, Quaternion.Euler(0f, leverYaw, 0f));
                    CloneArtPart(parts["PestTrap_LeverBase"], lever.transform, "LeverBase",
                        Vector3.zero, Quaternion.identity, Vector3.one, Vector2.one);
                    leverArm = new GameObject("LeverArmPivot").transform;
                    leverArm.SetParent(lever.transform, false);
                    leverArm.localPosition = new Vector3(0f, LeverAxleHeight, 0f);
                    CloneArtPart(parts["PestTrap_LeverArm"], leverArm, "LeverArm",
                        Vector3.zero, Quaternion.identity, Vector3.one, Vector2.one);

                    if (interactive)
                    {
                        trigger = BuildLeverTrigger(lever.transform);
                        BuildLeverScanNode(lever.transform);
                        // The lever's art parts are still empty hosts at this point, so everything this
                        // walk finds is code-owned: the interact box and the scan sphere. Collecting it
                        // here is what lets the post-drain sweep destroy the art kit's colliders wholesale.
                        foreach (Collider leverCollider in lever.GetComponentsInChildren<Collider>(true))
                            keptColliders.Add(leverCollider);
                    }
                }

                if (interactive)
                {
                    for (int i = 0; i < sealColliders.Count; i++)
                        keptColliders.Add(sealColliders[i]);
                }

                externalLights = BuildAuthoredCeilingLights(parts, center, yaw, side, halfFence, postHeight, ceilingClearance);

                preview = root.AddComponent<PestControlTrapPreview>();
                preview.Initialize(fence.transform, ropes, ropeAnchors, sealColliders, sealObstacles, trigger, restBottom, leverArm);
                preview.RegisterLighting(externalLights != null ? externalLights.transform : null);
                preview.FootprintMeters = side;
                preview.CageHeightMeters = panelHeight;
                preview.RestBottomMeters = restBottom;
                preview.PanelsPerSide = panelsPerSide;
                if (withLever)
                    preview.LeverPosition = leverPosition;

                List<DeferredArtPart> queued = TakeDeferredArtParts();
                if (queued != null && queued.Count > 0)
                {
                    preview.BeginDeferredAssembly();
                    preview.StartCoroutine(DrainDeferredArtParts(
                        queued, preview, authoredRoot, externalLights, keptColliders));
                }

                ContractsBootstrap.Log?.LogInfo(
                    $"[MoonContracts.PestControl] Authored trap visual assembled: side={side:0.00}m panels={panelsPerSide} " +
                    $"deferredParts={(queued != null ? queued.Count : 0)}.");
                return true;
            }
            catch (Exception e)
            {
                CancelDeferredArtParts();
                if (externalLights != null)
                    UnityEngine.Object.Destroy(externalLights);
                UnityEngine.Object.Destroy(authoredRoot);
                if (!_loggedAuthoredFailure)
                {
                    _loggedAuthoredFailure = true;
                    ContractsBootstrap.Log?.LogWarning(
                        $"[MoonContracts.PestControl] Authored trap assembly failed; using primitive visuals: {e.Message}");
                }
                preview = null;
                return false;
            }
        }

        /// <summary>
        /// Standable deck collision. This deliberately does NOT live on the cloned art part.
        ///
        /// Every PestTrap_* part carries the FBX's own Lcl Scaling of 100 (Blender exported with
        /// Apply Transform off, and the importer keeps it because the mesh is authored at 0.01 —
        /// the pair cancels out, which is why the VISUAL is correctly sized). A BoxCollider's
        /// size is a local-space number multiplied by that same lossy scale, so authoring it in
        /// metres on the part produced a 100x box: at a 6 m footprint, a 600 x 600 x 10 m slab
        /// that swallowed the entire interior and could only be crossed with noclip.
        ///
        /// A plain unit-scale child keeps the collider honest, the way the fence seal boxes
        /// already do. The deck's pivot is its TOP face at the trap origin (the tile mesh spans
        /// local Z -0.10..0), so the box hangs below y=0 to match the geometry rather than
        /// sitting a full thickness above it.
        /// </summary>
        private static BoxCollider BuildAuthoredPlatformCollider(Transform parent, float side)
        {
            var host = new GameObject("PlatformCollision");
            host.transform.SetParent(parent, false);

            var collider = host.AddComponent<BoxCollider>();
            collider.center = new Vector3(0f, -PlatformThickness * 0.5f, 0f);
            collider.size = new Vector3(side, PlatformThickness, side);
            collider.isTrigger = false;
            return collider;
        }

        private static void BuildAuthoredPlatformEdges(Dictionary<string, Transform> parts, Transform parent, float side)
        {
            float half = side * 0.5f;
            CloneArtPart(parts["PestTrap_PlatformEdge"], parent, "PlatformEdgeNorth", new Vector3(0f, 0f, half), Quaternion.identity, new Vector3(side, 1f, 1f), new Vector2(side, 1f));
            CloneArtPart(parts["PestTrap_PlatformEdge"], parent, "PlatformEdgeSouth", new Vector3(0f, 0f, -half), Quaternion.Euler(0f, 180f, 0f), new Vector3(side, 1f, 1f), new Vector2(side, 1f));
            CloneArtPart(parts["PestTrap_PlatformEdge"], parent, "PlatformEdgeEast", new Vector3(half, 0f, 0f), Quaternion.Euler(0f, 90f, 0f), new Vector3(side, 1f, 1f), new Vector2(side, 1f));
            CloneArtPart(parts["PestTrap_PlatformEdge"], parent, "PlatformEdgeWest", new Vector3(-half, 0f, 0f), Quaternion.Euler(0f, 270f, 0f), new Vector3(side, 1f, 1f), new Vector2(side, 1f));
        }

        private static void BuildAuthoredFenceSide(
            Dictionary<string, Transform> parts,
            Transform fenceRoot,
            string sideName,
            Vector3 localCenter,
            float yaw,
            float side,
            float panelHeight,
            int panelsPerSide,
            bool interactive,
            List<Collider> sealColliders,
            List<NavMeshObstacle> sealObstacles)
        {
            var sideRoot = new GameObject("Fence" + sideName);
            sideRoot.transform.SetParent(fenceRoot, false);
            sideRoot.transform.localPosition = localCenter;
            sideRoot.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
            float panelWidth = side / panelsPerSide;
            for (int panel = 0; panel < panelsPerSide; panel++)
            {
                float x = -side * 0.5f + panelWidth * (panel + 0.5f);
                CloneArtPart(parts["PestTrap_MeshPanel"], sideRoot.transform, "MeshPanel" + panel,
                    new Vector3(x, 0f, 0f), Quaternion.identity,
                    new Vector3(panelWidth, 1f, panelHeight), new Vector2(panelWidth, panelHeight));
                CloneArtPart(parts["PestTrap_Rail"], sideRoot.transform, "RailBottom" + panel,
                    new Vector3(x, 0f, 0f), Quaternion.identity,
                    new Vector3(panelWidth, 1f, 1f), new Vector2(panelWidth, 1f));
                CloneArtPart(parts["PestTrap_Rail"], sideRoot.transform, "RailMiddle" + panel,
                    new Vector3(x, panelHeight * 0.5f, 0f), Quaternion.identity,
                    new Vector3(panelWidth, 1f, 1f), new Vector2(panelWidth, 1f));
                CloneArtPart(parts["PestTrap_Rail"], sideRoot.transform, "RailTop" + panel,
                    new Vector3(x, panelHeight, 0f), Quaternion.identity,
                    new Vector3(panelWidth, 1f, 1f), new Vector2(panelWidth, 1f));
            }
            for (int stile = 0; stile <= panelsPerSide; stile++)
            {
                float x = -side * 0.5f + panelWidth * stile;
                CloneArtPart(parts["PestTrap_Stile"], sideRoot.transform, "Stile" + stile,
                    new Vector3(x, 0f, 0f), Quaternion.identity,
                    new Vector3(1f, 1f, panelHeight), new Vector2(1f, panelHeight));
            }

            if (!interactive)
                return;
            var collider = sideRoot.AddComponent<BoxCollider>();
            collider.center = new Vector3(0f, panelHeight * 0.5f, 0f);
            collider.size = new Vector3(side, panelHeight, PanelDepth + 0.12f);
            collider.enabled = false;
            sealColliders.Add(collider);
            NavMeshObstacle obstacle = AddSealObstacle(sideRoot, side, panelHeight);
            if (obstacle != null)
                sealObstacles.Add(obstacle);
        }

        private static LineRenderer BuildAuthoredRope(Transform parent, string name, Vector3 start, Vector3 end)
        {
            var ropeObject = new GameObject(name);
            ropeObject.transform.SetParent(parent, false);
            var line = ropeObject.AddComponent<LineRenderer>();
            line.useWorldSpace = true;
            line.positionCount = 2;
            line.widthMultiplier = 0.035f;
            line.numCapVertices = 2;
            line.alignment = LineAlignment.View;
            line.shadowCastingMode = ShadowCastingMode.Off;
            line.receiveShadows = false;
            line.startColor = RopeColor;
            line.endColor = RopeColor;
            line.sharedMaterial = GetRopeMaterial();
            line.SetPosition(0, start);
            line.SetPosition(1, end);
            return line;
        }

        private static GameObject BuildAuthoredCeilingLights(
            Dictionary<string, Transform> parts,
            Vector3 center,
            float yaw,
            float side,
            float halfFence,
            float postHeight,
            float ceilingClearance)
        {
            var root = new GameObject("PestControlTrapCeilingLights");
            Quaternion rotation = Quaternion.Euler(0f, yaw, 0f);
            Vector3[] axes = { rotation * Vector3.forward, rotation * Vector3.back, rotation * Vector3.right, rotation * Vector3.left };
            Vector3[] gantryCornerDirs =
            {
                rotation * new Vector3(halfFence, 0f, halfFence),
                rotation * new Vector3(-halfFence, 0f, -halfFence),
                rotation * new Vector3(halfFence, 0f, -halfFence),
                rotation * new Vector3(-halfFence, 0f, halfFence)
            };
            float ring = side * 0.5f + CeilingLampOutsetMeters;
            StartOfRound start = StartOfRound.Instance;
            int mask = start != null ? start.collidersAndRoomMaskAndDefault : ~0;
            int expandedMask = mask | (1 << 0);
            float minCeilingY = center.y + Mathf.Max(3.0f, PestControlTrapPlacer.MinCeilingMeters - 0.5f);

            int ceilingMounted = 0;
            int gantryFallback = 0;
            for (int i = 0; i < axes.Length; i++)
            {
                // Walk the ceiling probe inward toward the platform center until it strikes a real
                // downward-facing ceiling above the gantry headroom. If the standard room mask misses
                // on a modded interior whose ceiling sits on Default, retry with Default included.
                Vector3 mount = Vector3.zero;
                Vector3 ceilingNormal = Vector3.down;
                bool mounted = TryProbeCeilingMount(center, axes[i], ring, minCeilingY, mask, out mount, out ceilingNormal)
                    || (expandedMask != mask && TryProbeCeilingMount(center, axes[i], ring, minCeilingY, expandedMask, out mount, out ceilingNormal));

                var fixture = new GameObject("CeilingLamp" + i);
                fixture.transform.SetParent(root.transform, false);

                Vector3 headPosition;
                if (mounted)
                {
                    ceilingMounted++;
                    fixture.transform.position = mount;
                    // Align mount flush to sloped ceilings while staying upright on flat ceilings.
                    if (ceilingNormal.y < -0.45f && ceilingNormal.y > -0.995f)
                        fixture.transform.up = -ceilingNormal;
                    CloneArtPart(parts["PestTrap_CeilingLampMount"], fixture.transform, "Mount", Vector3.zero, Quaternion.identity, Vector3.one, Vector2.one);
                    headPosition = mount + ceilingNormal * 0.28f;
                }
                else
                {
                    gantryFallback++;
                    // Open-ceiling / tall-atrium room: mount the lamp head onto the cage's own corner
                    // post cap so there is never an invisible floating spotlight hanging in midair.
                    Vector3 postTop = center + gantryCornerDirs[i] + Vector3.up * (postHeight + 0.14f);
                    fixture.transform.position = postTop;
                    headPosition = postTop;
                    if (!_loggedOpenCeilingLamp)
                    {
                        _loggedOpenCeilingLamp = true;
                        ContractsBootstrap.Log?.LogInfo(
                            "[MoonContracts.PestControl] No ceiling within 16m above a trap lamp spoke; mounting lamp head on gantry post.");
                    }
                }

                Vector3 toCenter = center + Vector3.up * 0.35f - headPosition;
                bool aimable = toCenter.sqrMagnitude > 1e-4f;
                Vector3 aim = aimable ? toCenter.normalized : Vector3.down;

                // The authored head emits from its Trap_LampGlass lens down the mesh's local -Z,
                // and the kit's FBX carries the Blender-to-Y-up conversion as a -90 degree X
                // rotation on each part, which CloneArtPart composes in. Pre-rotating -90 degrees
                // about X maps the head's -Y onto LookRotation's +Z so the lens tracks the aim.
                Quaternion headWorldRotation = aimable
                    ? Quaternion.LookRotation(aim, Vector3.up) * Quaternion.Euler(-90f, 0f, 0f)
                    : Quaternion.identity;
                Quaternion headRotation = Quaternion.Inverse(fixture.transform.rotation) * headWorldRotation;
                CloneArtPart(parts["PestTrap_CeilingLampHead"], fixture.transform, "Head",
                    fixture.transform.InverseTransformPoint(headPosition), headRotation, Vector3.one, Vector2.one);

                var lightObject = new GameObject("SpotLight");
                lightObject.transform.SetParent(fixture.transform, false);
                lightObject.transform.position = headPosition + aim * 0.08f;
                lightObject.transform.rotation = aimable
                    ? Quaternion.LookRotation(aim, Vector3.up)
                    : Quaternion.Euler(90f, 0f, 0f);
                // Configure HDRP physical spotlight units (Lumens); a bare Light without
                // HDAdditionalLightData renders nearly pitch-black in Lethal Company's HDRP.
                HDAdditionalLightData hdLight = lightObject.AddHDLight(HDLightTypeAndShape.ConeSpot);
                Light light = lightObject.GetComponent<Light>();
                float throwHeight = Mathf.Max(PestControlTrapPlacer.MinCeilingMeters, headPosition.y - center.y);
                if (light != null)
                {
                    light.color = new Color(1f, 0.83f, 0.58f);
                    light.range = Mathf.Max(9f, throwHeight + 4f);
                    light.spotAngle = CeilingLampSpotAngle;
                    light.shadows = LightShadows.None;
                }
                if (hdLight != null)
                {
                    hdLight.SetIntensity(CeilingLampLumens, LightUnit.Lumen);
                    hdLight.innerSpotPercent = CeilingLampInnerSpotPercent;
                    hdLight.affectsVolumetric = true;
                    hdLight.volumetricDimmer = 0.35f;
                }
            }

            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.PestControl] Ceiling lights built: ceilingMounted={ceilingMounted}/{axes.Length}, " +
                $"gantryFallback={gantryFallback}/{axes.Length}, lumens={CeilingLampLumens:0}.");
            return root;
        }

        private static bool TryProbeCeilingMount(
            Vector3 center,
            Vector3 axis,
            float ring,
            float minCeilingY,
            int mask,
            out Vector3 mountPoint,
            out Vector3 ceilingNormal)
        {
            mountPoint = Vector3.zero;
            ceilingNormal = Vector3.down;
            for (int p = 0; p < CeilingProbeInsets.Length; p++)
            {
                Vector3 probe = center + axis * (ring * CeilingProbeInsets[p]);
                InteriorAnchorService.RecordPhysicsQuery();
                if (!Physics.Raycast(probe + Vector3.up * 0.25f, Vector3.up, out RaycastHit hit, CeilingLampMaxRayMeters, mask, QueryTriggerInteraction.Ignore))
                    continue;
                if (hit.normal.y > -0.45f || hit.point.y < minCeilingY)
                    continue;

                mountPoint = hit.point;
                ceilingNormal = hit.normal.normalized;
                return true;
            }
            return false;
        }

        /// <summary>
        /// #716. Always creates the part's host transform immediately - carrying the exact pose,
        /// rotation and scale the single-object clone used to carry - and defers only the template
        /// instantiation when a build queue is open (see
        /// <c>PestControlTrapAssembler.Deferred.cs</c>). Callers get a usable transform back on the
        /// build frame either way, so rope endpoints, parenting and the fence hierarchy are final
        /// before the meshes exist.
        /// </summary>
        private static Transform CloneArtPart(
            Transform template,
            Transform parent,
            string name,
            Vector3 localPosition,
            Quaternion localRotation,
            Vector3 scale,
            Vector2 tiling)
        {
            var host = new GameObject(name);
            host.transform.SetParent(parent, false);
            host.transform.localPosition = localPosition;
            host.transform.localRotation = localRotation * template.localRotation;
            host.transform.localScale = Vector3.Scale(template.localScale, scale);

            var part = new DeferredArtPart(template, host.transform, name, tiling);
            if (_deferredParts != null)
            {
                _deferredParts.Add(part);
                return host.transform;
            }

            InstantiateDeferredArtPart(part);
            StripArtKitColliders(host, null);
            return host.transform;
        }

        private static void ApplyAuthoredTiling(GameObject instance, Vector2 tiling)
        {
            var block = new MaterialPropertyBlock();
            block.SetVector("_BaseColorMap_ST", new Vector4(tiling.x, tiling.y, 0f, 0f));
            block.SetVector("_MainTex_ST", new Vector4(tiling.x, tiling.y, 0f, 0f));
            block.SetVector("_NormalMap_ST", new Vector4(tiling.x, tiling.y, 0f, 0f));
            block.SetVector("_BumpMap_ST", new Vector4(tiling.x, tiling.y, 0f, 0f));
            foreach (Renderer renderer in instance.GetComponentsInChildren<Renderer>(true))
                renderer.SetPropertyBlock(block);
        }

        private static Transform FindArtPart(Transform root, string name)
        {
            if (root == null)
                return null;
            if (string.Equals(root.name, name, StringComparison.Ordinal))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindArtPart(root.GetChild(i), name);
                if (found != null)
                    return found;
            }
            return null;
        }
    }
}
