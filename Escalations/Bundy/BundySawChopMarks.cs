using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// The chop marks every Stranger's saw leaves on static geometry: one ring of
    /// <see cref="BundySawChopMarkRules.Cap"/> reused oldest first, fading out at the end of their life.
    /// Every peer decides its own marks (<see cref="BundySawChopMarkSpacing"/>) and anchors each with its own ray
    /// from the contact the server sent, so a surface that is not static here (a body, an item, a door) gets
    /// none. Marks are never parented to a Stranger and clear at the round boundaries. One ticker object in the
    /// active scene fades them whether or not any Stranger is alive; it is recreated by the next placement
    /// after its scene unloads and rests while no mark is live.
    /// </summary>
    internal static class BundySawChopMarks
    {
        private const float AnchorRayStartMetres = 0.05f;
        private const float AnchorRayLengthMetres = 0.15f;
        private const float SurfaceOffsetMetres = 0.004f;

        private sealed class Mark
        {
            public GameObject Prefab;
            public GameObject Root;
            public Renderer Renderer;
            public float AuthoredAlpha;
            public float AppliedAlpha;
            public float PlacedAt;
            public bool Live;
        }

        private static readonly Mark[] Marks = new Mark[BundySawChopMarkRules.Cap];
        private static readonly int AlphaIntensityId = Shader.PropertyToID("_AlphaIntensity");
        private static readonly MaterialPropertyBlock Block = new MaterialPropertyBlock();
        private static int _placedCount;
        private static Ticker _ticker;

        /// <summary>
        /// Places a mark where the saw's contact at <paramref name="point"/> meets static geometry; false when
        /// there is no mark prefab for the material, no surface within reach, or the surface is not static.
        /// </summary>
        internal static bool TryPlace(BundySawContactMaterial material, Vector3 point, Vector3 normal, Vector3 strike)
        {
            GameObject prefab = BundySawFxAssets.ChopMark(material, _placedCount);
            if (prefab == null || StartOfRound.Instance == null || normal.sqrMagnitude < 0.0001f)
                return false;

            normal.Normalize();
            if (!Physics.Raycast(
                    point + normal * AnchorRayStartMetres,
                    -normal,
                    out RaycastHit hit,
                    AnchorRayLengthMetres,
                    StartOfRound.Instance.collidersAndRoomMaskAndDefault,
                    QueryTriggerInteraction.Ignore) ||
                !IsStaticSurface(hit.collider))
                return false;

            int slot = BundySawChopMarkRules.Slot(_placedCount++);
            Mark mark = Marks[slot];
            if (mark == null)
                Marks[slot] = mark = new Mark();

            if (mark.Prefab != prefab || mark.Root == null)
            {
                if (mark.Root != null)
                    Object.Destroy(mark.Root);
                if (!Instantiate(mark, prefab, slot))
                    return false;
            }

            mark.Root.transform.SetPositionAndRotation(
                hit.point + hit.normal * SurfaceOffsetMetres,
                Quaternion.LookRotation(hit.normal, strike.sqrMagnitude > 0.0001f ? strike : Vector3.up));
            mark.PlacedAt = Time.time;
            mark.Live = true;
            mark.AppliedAlpha = float.NaN;
            mark.Root.SetActive(true);
            ApplyAlpha(mark, 1f);
            if (_ticker == null)
                _ticker = new GameObject("StrangerSawChopMarkTicker").AddComponent<Ticker>();
            _ticker.enabled = true;
            return true;
        }

        // Fades the live marks and retires the expired ones; false when none is live afterwards.
        private static bool Tick(float now)
        {
            bool anyLive = false;
            for (int slot = 0; slot < Marks.Length; slot++)
            {
                Mark mark = Marks[slot];
                if (mark == null || !mark.Live)
                    continue;

                if (mark.Root == null)
                {
                    mark.Live = false;
                    continue;
                }

                float age = now - mark.PlacedAt;
                if (age >= BundySawChopMarkRules.LifetimeSeconds)
                {
                    mark.Live = false;
                    mark.Root.SetActive(false);
                    continue;
                }

                anyLive = true;
                ApplyAlpha(mark, BundySawChopMarkRules.Alpha(age));
            }

            return anyLive;
        }

        /// <summary>Destroys every mark: a round boundary or a disconnect.</summary>
        internal static void ClearAll()
        {
            for (int slot = 0; slot < Marks.Length; slot++)
            {
                Mark mark = Marks[slot];
                Marks[slot] = null;
                if (mark != null && mark.Root != null)
                    Object.Destroy(mark.Root);
            }

            _placedCount = 0;
        }

        private static bool Instantiate(Mark mark, GameObject prefab, int slot)
        {
            GameObject root = Object.Instantiate(prefab);
            root.name = $"StrangerSawChopMark_{slot}";
            Renderer renderer = root.GetComponentInChildren<Renderer>(true);
            if (renderer == null)
            {
                Object.Destroy(root);
                mark.Prefab = null;
                mark.Root = null;
                return false;
            }

            root.SetActive(false);
            mark.Prefab = prefab;
            mark.Root = root;
            mark.Renderer = renderer;
            Material material = renderer.sharedMaterial;
            mark.AuthoredAlpha = material != null && material.HasProperty(AlphaIntensityId) ? material.GetFloat(AlphaIntensityId) : 1f;
            mark.Live = false;
            return true;
        }

        private static void ApplyAlpha(Mark mark, float alpha)
        {
            if (alpha == mark.AppliedAlpha)
                return;

            mark.AppliedAlpha = alpha;
            Block.SetFloat(AlphaIntensityId, mark.AuthoredAlpha * alpha);
            mark.Renderer.SetPropertyBlock(Block);
        }

        // Marks sit only on static geometry; this is a few marks a second, never per frame.
        private static bool IsStaticSurface(Collider collider)
        {
            return collider.attachedRigidbody == null &&
                collider.GetComponentInParent<GrabbableObject>() == null &&
                collider.GetComponentInParent<EnemyAI>() == null &&
                collider.GetComponentInParent<PlayerControllerB>() == null &&
                collider.GetComponentInParent<Turret>() == null &&
                collider.GetComponentInParent<Landmine>() == null &&
                collider.GetComponentInParent<SpikeRoofTrap>() == null &&
                collider.GetComponentInParent<DoorLock>() == null &&
                collider.GetComponentInParent<AnimatedObjectTrigger>() == null;
        }

        private sealed class Ticker : MonoBehaviour
        {
            private void Update()
            {
                if (!Tick(Time.time))
                    enabled = false;
            }
        }
    }

    /// <summary>The round boundaries that clear the chop marks, the same four every per-round subsystem patches.</summary>
    [HarmonyPatch]
    internal static class BundySawChopMarkRoundPatches
    {
        [HarmonyPatch(typeof(StartOfRound), "SetShipReadyToLand")]
        [HarmonyPostfix]
        private static void OnSetShipReadyToLand() => BundySawChopMarks.ClearAll();

        [HarmonyPatch(typeof(StartOfRound), "ShipLeave")]
        [HarmonyPostfix]
        private static void OnShipLeave() => BundySawChopMarks.ClearAll();

        [HarmonyPatch(typeof(StartOfRound), "EndOfGameClientRpc")]
        [HarmonyPostfix]
        private static void OnEndOfGame() => BundySawChopMarks.ClearAll();

        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
        [HarmonyPostfix]
        private static void OnDisconnect() => BundySawChopMarks.ClearAll();
    }
}
