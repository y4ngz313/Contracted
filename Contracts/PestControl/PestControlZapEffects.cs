using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// #1702 S7, #1878 D. Draws the pest zap on the LOCAL machine from the authored
    /// <c>PestControlZapKit</c> in <c>lgucontracts.bundle</c> (doc 35, "Zap kit"): four arcs from the
    /// winch heads into the creature, crackle and sparks where they land, a flickering blue light, a
    /// black-and-white strobe on the creature, and in the last third the body shrinking to nothing
    /// while an ash pile grows where it stood. Timing comes from <see cref="PestControlZapTimeline"/>;
    /// the host decides who is zapped and removes the creature when the window ends.
    ///
    /// Added lazily to the preview on the first zap and torn down with it. Every clone is a child of
    /// the preview root (never of a <c>Winch&lt;i&gt;</c> host: authored hosts carry scale 100), so the
    /// round reset that despawns the trap removes its ash piles too. Arcs and impacts are pooled;
    /// one ash pile is cloned per creature and stays until the preview goes. Nothing is built in
    /// code: a kit missing from the bundle (or missing a part) logs one warning per session and the
    /// zap only shrinks the body, so the host's kill and despawn still land on time. The component
    /// disables itself while nothing is zapping, so an idle cage costs no Update.
    /// </summary>
    internal sealed class PestControlZapEffects : MonoBehaviour
    {
        private const int ArcPoints = 9;
        private const float ArcJitterMeters = 0.14f;
        private const float ArcEndSpread = 0.6f;
        private const float SurgeGlowBoost = 2.2f;
        private const float GlowSurgeBoost = 2.5f;
        private const float FallbackCentreHeight = 0.8f;
        private const float FallbackBodyRadius = 0.4f;
        private const float MinBodyRadius = 0.15f;
        private const float MaxBodyRadius = 1.2f;
        private const float MinEmitRadius = 0.05f;
        private const int CracklePerTick = 1;
        private const int CracklePerSurge = 3;
        private const int SparksPerTick = 1;
        private const int SparksPerSurge = 6;
        private const int PuffCount = 10;
        private const int EmberBurst = 14;
        private const float MinPileGrowth = 0.02f;
        private const float MinAshFallBox = 0.2f;
        // A contact box narrower than this (a modded prefab's zero-size placeholder) is no measure of the body.
        private const float MinContactFootprint = 0.05f;
        private const float FloorProbeExtraMeters = 1.5f;
        // Visible deck top above the preview root (doc 35, platform tile); the deck's collider is lower.
        private const float DeckTopMeters = 0.015f;
        private const string LogPrefix = "[MoonContracts.PestControl]";
        private const string KitName = "PestControlZapKit";
        private const string EmissiveMapName = "_EmissiveColorMap";

        private static readonly int EmissiveMapStId = Shader.PropertyToID("_EmissiveColorMap_ST");
        private static readonly int EmissiveColorId = Shader.PropertyToID("_EmissiveColor");

        private static MaterialPropertyBlock _block;
        private static ZapKit _kit;
        private static GameObject _kitSource;
        private static bool _kitChecked;
        private static bool _kitWarned;
        private static int _mapRadarLayer = -2;

        /// <summary>The parts of the authored kit, found once per kit by their exact names.</summary>
        private sealed class ZapKit
        {
            internal GameObject Arc;
            internal Color ArcEmission;
            internal int ArcFrames;
            internal GameObject Impact;
            internal GameObject AshPile;
            internal float PileMeshDiameter;
            internal Material FlashWhite;
            internal Material FlashBlack;
        }

        private sealed class ArcView
        {
            internal GameObject Root;
            internal LineRenderer Line;
        }

        private sealed class ImpactView
        {
            internal GameObject Root;
            internal ParticleSystem Crackle;
            internal ParticleSystem Sparks;
            internal Light Glow;
            internal HDAdditionalLightData GlowData;
        }

        /// <summary>One creature's ash pile. Cloned at its first zap, shown as the collapse starts.</summary>
        private sealed class AshPileView
        {
            internal int BodyId;
            internal GameObject Root;
            internal Transform Mound;
            internal ParticleSystem Puff;
            internal ParticleSystem Fall;
            internal ParticleSystem Embers;
            internal float Diameter;
            internal float MoundScale;
            internal float Growth;
            internal bool Shown;
        }

        /// <summary>
        /// One zap in flight. Recycled, so after the first zap a zap allocates only when it starts (the
        /// material capture, a new creature's pile clone, the start Info line) and once when its pile
        /// shows (that Info line); every other frame of the window allocates nothing.
        /// </summary>
        private sealed class ZapSlot
        {
            internal readonly PestControlZapRun<ArcView> Run = new PestControlZapRun<ArcView>();
            internal readonly PestControlZapFlash Flash = new PestControlZapFlash();
            internal ZapKit Kit;
            internal ImpactView Impact;
            internal AshPileView Pile;
            internal Transform Body;
            internal int BodyId;
            internal Vector3 LocalCentre;
            internal Vector3 InitialScale;
            internal Vector3 BodySize;
            internal bool SizeFromContacts;
            internal float BoundsMinY;
            internal float Radius;
            internal float NextJitterAt;
            internal int JitterSeed;
            internal int SurgesFired;
            internal int AshEmitted;
        }

        private readonly List<ZapSlot> _active = new List<ZapSlot>(2);
        private readonly List<ZapSlot> _spare = new List<ZapSlot>(2);
        private readonly List<AshPileView> _piles = new List<AshPileView>(4);
        private readonly List<Renderer> _renderers = new List<Renderer>(16);
        private readonly List<EnemyAICollisionDetect> _contacts = new List<EnemyAICollisionDetect>(4);
        private readonly List<Collider> _contactColliders = new List<Collider>(4);
        private readonly Vector3[] _points = new Vector3[ArcPoints];
        private readonly Vector3[] _origins = new Vector3[PestControlZapTimeline.BeamsPerZap];
        private readonly Vector3[] _ends = new Vector3[PestControlZapTimeline.BeamsPerZap];
        private readonly RaycastHit[] _floorHits = new RaycastHit[8];

        private PestControlTrapPreview _preview;
        private PestControlZapPool<ArcView> _arcs;
        private PestControlZapPool<ImpactView> _impacts;
        private int _zapSerial;

        internal void Initialize(PestControlTrapPreview preview)
        {
            _preview = preview;
            _arcs = new PestControlZapPool<ArcView>(CreateArc, ShowArc, HideArc);
            _impacts = new PestControlZapPool<ImpactView>(CreateImpact, ShowImpact, HideImpact);
            enabled = false;
        }

        /// <summary>
        /// Starts a zap on <paramref name="body"/>. <paramref name="centre"/> is the body's world
        /// centre at the start. A body already being zapped restarts rather than stacking a second.
        /// </summary>
        internal bool Play(Transform body, float durationSeconds, out Vector3 centre)
        {
            centre = Vector3.zero;
            if (body == null || _arcs == null || _preview == null)
                return false;

            StopBody(body);
            ZapKit kit = ResolveKit();

            ZapSlot slot = _spare.Count > 0 ? TakeSpare() : new ZapSlot();
            ResolveBodyBounds(body, out centre, out float radius, out Vector3 size, out float minY);
            slot.Kit = kit;
            slot.Body = body;
            slot.BodyId = body.GetInstanceID();
            slot.InitialScale = body.localScale;
            slot.LocalCentre = body.InverseTransformPoint(centre);
            slot.SizeFromContacts = TryContactSize(body, out Vector3 contactSize);
            slot.BodySize = slot.SizeFromContacts ? contactSize : size;
            slot.BoundsMinY = minY;
            slot.Radius = radius;
            slot.NextJitterAt = 0f;
            slot.JitterSeed = ++_zapSerial * 7919;
            slot.SurgesFired = 0;
            slot.AshEmitted = 0;

            float now = Time.time;
            slot.Run.Begin(_arcs, now, durationSeconds);
            if (kit != null)
            {
                slot.Impact = _impacts.Acquire();
                slot.Flash.Begin(body, kit.FlashWhite, kit.FlashBlack, _renderers, MapRadarLayer());
                slot.Pile = PileFor(slot, kit);
            }

            LogZapStart(slot);
            _active.Add(slot);

            // Draw the first frame and the opening surge now rather than on the next Update.
            if (!UpdateSlot(slot, now))
                Recycle(_active.Count - 1);

            enabled = _active.Count > 0;
            return true;
        }

        /// <summary>
        /// Ends every zap, giving each strobing creature its own materials back, and forgets the
        /// pools and piles. Called when the preview goes away; the clones die with its root.
        /// </summary>
        internal void StopAll()
        {
            for (int i = _active.Count - 1; i >= 0; i--)
                Recycle(i);

            if (_arcs != null)
                _arcs.Clear();
            if (_impacts != null)
                _impacts.Clear();
            _piles.Clear();
            enabled = false;
        }

        private void Update()
        {
            float now = Time.time;
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                if (!UpdateSlot(_active[i], now))
                    Recycle(i);
            }

            if (_active.Count == 0)
                enabled = false;
        }

        private void OnDestroy()
        {
            StopAll();
        }

        /// <summary>Advances one zap; false once it is over (window ended or body destroyed).</summary>
        private bool UpdateSlot(ZapSlot slot, float now)
        {
            Transform body = slot.Body;
            bool bodyGone = body == null;
            if (!slot.Run.Tick(_arcs, now, bodyGone))
            {
                FinishSlot(slot, now - slot.Run.StartTime, bodyGone);
                return false;
            }

            float t = now - slot.Run.StartTime;
            float duration = slot.Run.Duration;
            float scale = PestControlZapTimeline.ScaleFactor(t, duration);
            body.localScale = slot.InitialScale * scale;

            // Stored body-local, so the aim point shrinks with the body.
            Vector3 centre = body.TransformPoint(slot.LocalCentre);
            float radius = Mathf.Max(MinEmitRadius, slot.Radius * scale);

            bool tick = now >= slot.NextJitterAt;
            if (tick)
            {
                slot.NextJitterAt = now + PestControlZapTimeline.JitterIntervalSeconds;
                slot.JitterSeed++;
            }

            int surges = PestControlZapTimeline.SurgesBy(t, duration);
            bool surgeOnset = slot.SurgesFired < surges;
            slot.SurgesFired = surges;
            bool surging = PestControlZapTimeline.IsSurging(t, duration);

            slot.Flash.Apply(PestControlZapTimeline.IsFlashWhite(t, duration));
            int arcs = DrawArcs(slot, centre, radius, surging);
            DriveImpact(slot, centre, arcs, surging, tick, surgeOnset);
            if (slot.Pile != null)
                DrivePile(slot, t, duration, centre, scale, tick);

            return true;
        }

        /// <summary>
        /// The window ended or the body went: the strobe restores, the body is held at the floor
        /// scale until the host's kill or despawn reaches this machine, and the pile ends full size
        /// (shown now if a long frame skipped the whole collapse).
        /// </summary>
        private void FinishSlot(ZapSlot slot, float t, bool bodyGone)
        {
            slot.Flash.Restore();
            AshPileView pile = slot.Pile;
            if (bodyGone)
            {
                if (pile != null && pile.Shown)
                    GrowPile(pile, 1f);
                return;
            }

            Transform body = slot.Body;
            body.localScale = slot.InitialScale * PestControlZapTimeline.MinScale;
            if (pile == null)
                return;

            Vector3 centre = body.TransformPoint(slot.LocalCentre);
            if (!pile.Shown)
                ShowPile(slot, centre);
            GrowPile(pile, 1f);
            EmitAshOwed(slot, t);
        }

        // ------------------------------------------------------------- arcs and impact

        /// <summary>Lays out every arc of the zap and returns how many drew; their ends land in <c>_ends</c>.</summary>
        private int DrawArcs(ZapSlot slot, Vector3 centre, float radius, bool surging)
        {
            _preview.GetZapBeamOrigins(_origins);
            int last = ArcPoints - 1;
            int drawn = 0;
            for (int b = 0; b < slot.Run.BeamCount; b++)
            {
                ArcView arc = slot.Run.Beam(b);
                if (arc == null)
                    continue;

                int seed = slot.JitterSeed * 31 + b * 977;
                Vector3 origin = _origins[b];
                Vector3 end = centre + new Vector3(Hash(seed, 1), Hash(seed, 2), Hash(seed, 3)) * (radius * ArcEndSpread);
                Vector3 axis = end - origin;
                float length = axis.magnitude;
                Vector3 direction = length > 0.0001f ? axis / length : Vector3.down;
                Vector3 side = Vector3.Cross(direction, Vector3.up);
                if (side.sqrMagnitude < 0.0001f)
                    side = Vector3.Cross(direction, Vector3.right);
                side.Normalize();
                Vector3 normal = Vector3.Cross(side, direction);

                _points[0] = origin;
                _points[last] = end;
                for (int p = 1; p < last; p++)
                {
                    float u = p / (float)last;
                    float envelope = Mathf.Sin(u * Mathf.PI) * ArcJitterMeters;
                    _points[p] = origin + axis * u
                                 + side * (Hash(seed, 10 + p * 2) * envelope)
                                 + normal * (Hash(seed, 11 + p * 2) * envelope);
                }

                arc.Line.SetPositions(_points);
                _ends[drawn++] = end;

                // Each arc shows one authored frame (an atlas row) and changes it every jitter tick;
                // the four arcs of a zap never share a row. The width stays the authored width.
                int frames = slot.Kit.ArcFrames;
                int row = (slot.JitterSeed + b * 2) % frames;
                float glow = (0.8f + 0.2f * Hash(seed, 7)) * (surging ? SurgeGlowBoost : 1f);
                _block.Clear();
                _block.SetVector(EmissiveMapStId, new Vector4(1f, 1f / frames, 0f, (frames - 1 - row) / (float)frames));
                _block.SetColor(EmissiveColorId, slot.Kit.ArcEmission * glow);
                arc.Line.SetPropertyBlock(_block);
            }

            return drawn;
        }

        /// <summary>
        /// Crackle and sparks where the arcs land, re-fired every jitter tick and in a burst at each
        /// surge, and the impact light flickering on the body's centre through its dimmer.
        /// </summary>
        private void DriveImpact(ZapSlot slot, Vector3 centre, int ends, bool surging, bool tick, bool surgeOnset)
        {
            ImpactView impact = slot.Impact;
            if (impact == null)
                return;

            impact.Root.transform.position = centre;
            if (impact.GlowData != null)
            {
                float flicker = 0.55f + 0.45f * Mathf.Abs(Hash(slot.JitterSeed, 41));
                impact.GlowData.lightDimmer = flicker * (surging ? GlowSurgeBoost : 1f);
            }

            if (!tick && !surgeOnset)
                return;

            int crackle = (tick ? CracklePerTick : 0) + (surgeOnset ? CracklePerSurge : 0);
            int sparks = (tick ? SparksPerTick : 0) + (surgeOnset ? SparksPerSurge : 0);
            for (int i = 0; i < ends; i++)
            {
                EmitAt(impact.Crackle, _ends[i], crackle, false);
                EmitAt(impact.Sparks, _ends[i], sparks, true);
            }
        }

        // ------------------------------------------------------------- ash pile

        /// <summary>This creature's pile: the one an earlier zap made, else a new hidden clone.</summary>
        private AshPileView PileFor(ZapSlot slot, ZapKit kit)
        {
            for (int i = 0; i < _piles.Count; i++)
            {
                if (_piles[i].BodyId == slot.BodyId && _piles[i].Root != null)
                    return _piles[i];
            }

            GameObject root = Instantiate(kit.AshPile, transform, false);
            root.name = "PestZapAshPile";
            root.SetActive(false);
            Transform t = root.transform;
            float diameter = PestControlZapTimeline.AshPileDiameter(Mathf.Max(slot.BodySize.x, slot.BodySize.z));
            float rootScale = Mathf.Max(0.0001f, transform.lossyScale.x);
            var pile = new AshPileView
            {
                BodyId = slot.BodyId,
                Root = root,
                Mound = t.Find("Mound"),
                Puff = t.Find("AshPuff").GetComponent<ParticleSystem>(),
                Fall = t.Find("AshFall").GetComponent<ParticleSystem>(),
                Embers = t.Find("Embers").GetComponent<ParticleSystem>(),
                Diameter = diameter,
                MoundScale = diameter / (kit.PileMeshDiameter * rootScale)
            };
            pile.Mound.localScale = Vector3.one * (pile.MoundScale * MinPileGrowth);
            _piles.Add(pile);
            return pile;
        }

        private void DrivePile(ZapSlot slot, float t, float duration, Vector3 centre, float scale, bool tick)
        {
            AshPileView pile = slot.Pile;
            if (t < PestControlZapTimeline.ScaleOutStart(duration))
                return;

            if (!pile.Shown)
                ShowPile(slot, centre);

            GrowPile(pile, PestControlZapTimeline.AshPileGrowth(t, duration));

            // Flakes fall off what is left of the body: a square box (the pile's random yaw cannot turn an
            // oblong one off the creature), no wider than PestControlZapTimeline.AshFallMaxWidth.
            pile.Fall.transform.position = centre;
            ParticleSystem.ShapeModule fallShape = pile.Fall.shape;
            float fallWidth = Mathf.Min(Mathf.Max(slot.BodySize.x, slot.BodySize.z) * scale, PestControlZapTimeline.AshFallMaxWidth);
            fallShape.scale = Vector3.Max(new Vector3(fallWidth, slot.BodySize.y * scale, fallWidth), Vector3.one * MinAshFallBox);
            EmitAshOwed(slot, t);
            if (tick)
                pile.Embers.Emit(1);
        }

        /// <summary>
        /// Puts the pile on the floor under the body's centre and shows it: the highest floor hit
        /// below the centre that is not the creature itself, lifted to the deck top inside the cage;
        /// with no hit, the bottom of the body's bounds.
        /// </summary>
        private void ShowPile(ZapSlot slot, Vector3 centre)
        {
            AshPileView pile = slot.Pile;
            pile.Shown = true;
            Vector3 floor = FindFloor(slot, centre, out string source);
            float yaw = (Hash(slot.BodyId, 3) + 1f) * 180f;
            pile.Root.transform.SetPositionAndRotation(floor, Quaternion.Euler(0f, yaw, 0f));
            pile.Root.SetActive(true);

            ParticleSystem.ShapeModule puffShape = pile.Puff.shape;
            puffShape.radius = pile.Diameter * 0.35f;
            ParticleSystem.ShapeModule emberShape = pile.Embers.shape;
            emberShape.radius = pile.Diameter * 0.3f;
            pile.Fall.transform.position = centre;
            pile.Puff.Emit(PuffCount);
            pile.Embers.Emit(EmberBurst);

            ContractsBootstrap.Log?.LogInfo(string.Format(
                CultureInfo.InvariantCulture,
                "{0} PEST_ZAP_FX ash pile enemy='{1}' diameter={2:0.00} floor=({3:0.00},{4:0.00},{5:0.00}) source={6}",
                LogPrefix,
                slot.Body != null ? slot.Body.name : "<gone>",
                pile.Diameter,
                floor.x, floor.y, floor.z,
                source));
        }

        private static void GrowPile(AshPileView pile, float growth)
        {
            // Never shrinks: a re-zap of a creature whose pile already grew keeps it full.
            pile.Growth = Mathf.Max(pile.Growth, growth);
            pile.Mound.localScale = Vector3.one * (pile.MoundScale * Mathf.Max(MinPileGrowth, pile.Growth));
        }

        /// <summary>Releases the flakes <see cref="PestControlZapTimeline.AshEmittedBy"/> owes by <paramref name="t"/>.</summary>
        private static void EmitAshOwed(ZapSlot slot, float t)
        {
            int owed = PestControlZapTimeline.AshEmittedBy(t, slot.Run.Duration);
            if (owed <= slot.AshEmitted)
                return;

            slot.Pile.Fall.Emit(owed - slot.AshEmitted);
            slot.AshEmitted = owed;
        }

        private Vector3 FindFloor(ZapSlot slot, Vector3 centre, out string source)
        {
            float reach = Mathf.Max(0f, centre.y - slot.BoundsMinY) + FloorProbeExtraMeters;
            int count = Physics.RaycastNonAlloc(
                centre, Vector3.down, _floorHits, reach, PestControlCageSite.FacilityMask, QueryTriggerInteraction.Ignore);
            bool found = false;
            float y = slot.BoundsMinY;
            for (int i = 0; i < count; i++)
            {
                Collider collider = _floorHits[i].collider;
                if (collider == null || (slot.Body != null && collider.transform.IsChildOf(slot.Body)))
                    continue;
                if (!found || _floorHits[i].point.y > y)
                {
                    y = _floorHits[i].point.y;
                    found = true;
                }
            }

            source = found ? "raycast" : "bounds";
            Vector3 local = transform.InverseTransformPoint(new Vector3(centre.x, y, centre.z));
            float half = _preview.FootprintMeters * 0.5f;
            if (found && Mathf.Abs(local.x) <= half && Mathf.Abs(local.z) <= half)
            {
                float deck = transform.TransformPoint(new Vector3(local.x, DeckTopMeters, local.z)).y;
                if (deck > y)
                {
                    y = deck;
                    source = "deck";
                }
            }

            return new Vector3(centre.x, y, centre.z);
        }

        // ------------------------------------------------------------- diagnostics

        /// <summary>One Info line per zap per peer: the kit state, the arcs drawn, the strobe and the pile size.</summary>
        private void LogZapStart(ZapSlot slot)
        {
            int arcs = 0;
            for (int b = 0; b < slot.Run.BeamCount; b++)
            {
                if (slot.Run.Beam(b) != null)
                    arcs++;
            }

            Vector3 centre = slot.Body.TransformPoint(slot.LocalCentre);
            Vector3 scale = slot.InitialScale;
            ContractsBootstrap.Log?.LogInfo(string.Format(
                CultureInfo.InvariantCulture,
                "{0} PEST_ZAP_FX enemy='{1}' kit={2} origins={3} arcs={4} strobeRenderers={5} strobeHz={6:0.0} " +
                "bodyCentre=({7:0.00},{8:0.00},{9:0.00}) bodyRadius={10:0.00} footprint={11:0.00} footprintFrom={12} " +
                "pileDiameter={13:0.00} scale=({14:0.###},{15:0.###},{16:0.###})",
                LogPrefix,
                slot.Body.name,
                slot.Kit != null ? "authored" : "missing",
                OriginSource(),
                arcs,
                slot.Flash.RendererCount,
                PestControlZapTimeline.ElectrocuteFlashHz,
                centre.x, centre.y, centre.z,
                slot.Radius,
                Mathf.Max(slot.BodySize.x, slot.BodySize.z),
                slot.SizeFromContacts ? "contacts" : "renderers",
                slot.Pile != null ? slot.Pile.Diameter : 0f,
                scale.x, scale.y, scale.z));
        }

        /// <summary>
        /// "winch" when <see cref="PestControlTrapPreview.GetZapBeamOrigins"/> filled <c>_origins</c> from the
        /// winch heads, "corners" when it fell back to the cage's four top corners (same corner formula).
        /// </summary>
        private string OriginSource()
        {
            _preview.GetZapBeamOrigins(_origins);
            float half = _preview.FootprintMeters * 0.5f;
            float top = _preview.RestBottomMeters + _preview.CageHeightMeters;
            for (int i = 0; i < _origins.Length; i++)
            {
                float x = i < 2 ? half : -half;
                float z = i % 2 == 0 ? half : -half;
                Vector3 corner = _preview.transform.TransformPoint(new Vector3(x, top, z));
                if ((corner - _origins[i]).sqrMagnitude > 0.000001f)
                    return "winch";
            }

            return "corners";
        }

        // ------------------------------------------------------------- bookkeeping

        private void StopBody(Transform body)
        {
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                if (_active[i].Body == body)
                    Recycle(i);
            }
        }

        private void Recycle(int index)
        {
            ZapSlot slot = _active[index];
            slot.Run.End(_arcs);
            if (slot.Impact != null)
            {
                _impacts.Release(slot.Impact);
                slot.Impact = null;
            }

            slot.Flash.Restore();
            slot.Body = null;
            slot.Pile = null;
            slot.Kit = null;
            _active.RemoveAt(index);
            _spare.Add(slot);
        }

        private ZapSlot TakeSpare()
        {
            int last = _spare.Count - 1;
            ZapSlot slot = _spare[last];
            _spare.RemoveAt(last);
            return slot;
        }

        /// <summary>
        /// The combined bounds of the body's visible meshes: centre, a rough radius for spreading the
        /// arc ends, the bottom, and the size the pile and the falling ash use when the creature has no
        /// contact collider (<see cref="TryContactSize"/>). Skips particle/line renderers and the radar
        /// dot, which would drag the bounds off the creature. Falls back to 0.8 m above the body's origin.
        /// </summary>
        private void ResolveBodyBounds(Transform body, out Vector3 centre, out float radius, out Vector3 size, out float minY)
        {
            int radar = MapRadarLayer();
            _renderers.Clear();
            body.GetComponentsInChildren(true, _renderers);
            bool found = false;
            Bounds bounds = default;
            for (int i = 0; i < _renderers.Count; i++)
            {
                Renderer renderer = _renderers[i];
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                    continue;
                if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer))
                    continue;
                if (radar >= 0 && renderer.gameObject.layer == radar)
                    continue;

                Bounds rendererBounds = renderer.bounds;
                if (rendererBounds.size.sqrMagnitude <= 0f)
                    continue;

                if (found)
                {
                    bounds.Encapsulate(rendererBounds);
                }
                else
                {
                    bounds = rendererBounds;
                    found = true;
                }
            }

            _renderers.Clear();
            if (found)
            {
                Vector3 extents = bounds.extents;
                centre = bounds.center;
                radius = Mathf.Clamp((extents.x + extents.y + extents.z) / 3f, MinBodyRadius, MaxBodyRadius);
                size = bounds.size;
                minY = bounds.min.y;
                return;
            }

            centre = body.position + Vector3.up * FallbackCentreHeight;
            radius = FallbackBodyRadius;
            size = Vector3.one * (FallbackBodyRadius * 2f);
            minY = body.position.y;
        }

        /// <summary>
        /// #1878 D3. The creature's size as the game measures its body: the colliders a player or a
        /// weapon touches (each <see cref="EnemyAICollisionDetect"/> under it), boxed in the creature's
        /// own frame so a turned creature reads the same. Render bounds are no measure of the body:
        /// vanilla skinned meshes carry authored bounds several times the creature (in game a hoarding
        /// bug read 3.7 m across and a thumper 6.1 m) and scan-node and sheet meshes are renderers too.
        /// False when the creature has no enabled contact collider, or its contact box is under
        /// <see cref="MinContactFootprint"/> wide and deep: the renderer bounds size it then.
        /// </summary>
        private bool TryContactSize(Transform body, out Vector3 size)
        {
            size = Vector3.zero;
            _contacts.Clear();
            body.GetComponentsInChildren(true, _contacts);
            Quaternion toBody = Quaternion.Inverse(body.rotation);
            Vector3 origin = body.position;
            Vector3 lo = Vector3.zero;
            Vector3 hi = Vector3.zero;
            bool found = false;
            for (int i = 0; i < _contacts.Count; i++)
            {
                EnemyAICollisionDetect contact = _contacts[i];
                if (contact == null || !contact.gameObject.activeInHierarchy)
                    continue;

                _contactColliders.Clear();
                contact.GetComponents(_contactColliders);
                for (int c = 0; c < _contactColliders.Count; c++)
                {
                    Collider collider = _contactColliders[c];
                    if (collider == null || !collider.enabled)
                        continue;

                    ColliderBox(collider, out Vector3 centre, out Vector3 half, out bool local);
                    for (int corner = 0; corner < 8; corner++)
                    {
                        Vector3 point = centre + new Vector3(
                            (corner & 1) == 0 ? -half.x : half.x,
                            (corner & 2) == 0 ? -half.y : half.y,
                            (corner & 4) == 0 ? -half.z : half.z);
                        if (local)
                            point = collider.transform.TransformPoint(point);

                        Vector3 inBody = toBody * (point - origin);
                        lo = found ? Vector3.Min(lo, inBody) : inBody;
                        hi = found ? Vector3.Max(hi, inBody) : inBody;
                        found = true;
                    }
                }
            }

            _contacts.Clear();
            _contactColliders.Clear();
            if (!found)
                return false;

            size = hi - lo;
            return Mathf.Max(size.x, size.z) >= MinContactFootprint;
        }

        /// <summary>
        /// A collider's box: centre and half extents in its own transform's space (<paramref name="local"/>
        /// true), or, for a shape with no local box (a mesh collider), its world bounds.
        /// </summary>
        private static void ColliderBox(Collider collider, out Vector3 centre, out Vector3 half, out bool local)
        {
            local = true;
            switch (collider)
            {
                case BoxCollider box:
                    centre = box.center;
                    half = box.size * 0.5f;
                    return;
                case CapsuleCollider capsule:
                    centre = capsule.center;
                    half = Vector3.one * capsule.radius;
                    half[capsule.direction] = Mathf.Max(capsule.radius, capsule.height * 0.5f);
                    return;
                case SphereCollider sphere:
                    centre = sphere.center;
                    half = Vector3.one * sphere.radius;
                    return;
                default:
                    Bounds bounds = collider.bounds;
                    centre = bounds.center;
                    half = bounds.extents;
                    local = false;
                    return;
            }
        }

        private static int MapRadarLayer()
        {
            if (_mapRadarLayer == -2)
                _mapRadarLayer = LayerMask.NameToLayer("MapRadar");
            return _mapRadarLayer;
        }

        private static void EmitAt(ParticleSystem system, Vector3 position, int count, bool applyShape)
        {
            if (system == null || count <= 0)
                return;

            var emit = new ParticleSystem.EmitParams { position = position, applyShapeToPosition = applyShape };
            system.Emit(emit, count);
        }

        /// <summary>Deterministic value in [-1, 1] for a jitter seed, so a re-roll needs no stored offsets.</summary>
        private static float Hash(int seed, int salt)
        {
            unchecked
            {
                uint h = (uint)seed * 0x9E3779B1u ^ (uint)salt * 0x85EBCA77u;
                h ^= h >> 15;
                h *= 0x2C1B3C6Du;
                h ^= h >> 12;
                h *= 0x297A2D39u;
                h ^= h >> 15;
                return (h & 0xFFFFFF) / 8388607.5f - 1f;
            }
        }

        // ------------------------------------------------------------- kit

        /// <summary>
        /// The authored kit from <see cref="ContractAssetLoader.PestControlZapKitPrefab"/>, resolved
        /// once per kit. Null when it is absent or incomplete; the first such zap of the session logs
        /// one warning naming what is missing.
        /// </summary>
        private static ZapKit ResolveKit()
        {
            GameObject source = ContractAssetLoader.PestControlZapKitPrefab;
            if (_kitChecked && ReferenceEquals(source, _kitSource))
                return _kit;

            _kitChecked = true;
            _kitSource = source;
            _kit = TryResolveKit(source, out string problem);
            if (_kit != null)
            {
                if (_block == null)
                    _block = new MaterialPropertyBlock();
            }
            else if (!_kitWarned)
            {
                _kitWarned = true;
                ContractsBootstrap.Log?.LogWarning(
                    LogPrefix + " PEST_ZAP_FX zap art unavailable: " + problem +
                    "; zaps draw no arcs, strobe or ash pile, and the kill and despawn still run on time");
            }

            return _kit;
        }

        private static ZapKit TryResolveKit(GameObject source, out string problem)
        {
            if (source == null)
            {
                problem = KitName + " is not in lgucontracts.bundle";
                return null;
            }

            Transform root = source.transform;
            LineRenderer line = Part<LineRenderer>(root, "Arc");
            Transform impact = root.Find("Impact");
            Transform pile = root.Find("AshPile");
            Material white = Part<MeshRenderer>(root, "FlashWhite")?.sharedMaterial;
            Material black = Part<MeshRenderer>(root, "FlashBlack")?.sharedMaterial;
            MeshFilter mound = pile != null ? pile.Find("Mound")?.GetComponentInChildren<MeshFilter>(true) : null;

            problem = null;
            if (line == null || line.sharedMaterial == null)
                problem = "Arc";
            else if (impact == null || Part<ParticleSystem>(impact, "Crackle") == null || Part<ParticleSystem>(impact, "Sparks") == null
                     || Part<Light>(impact, "Glow") == null)
                problem = "Impact (Crackle, Sparks, Glow)";
            else if (mound == null || mound.sharedMesh == null || Part<ParticleSystem>(pile, "AshPuff") == null
                     || Part<ParticleSystem>(pile, "AshFall") == null || Part<ParticleSystem>(pile, "Embers") == null)
                problem = "AshPile (Mound, AshPuff, AshFall, Embers)";
            else if (white == null || black == null)
                problem = "FlashWhite/FlashBlack materials";

            if (problem != null)
            {
                problem = KitName + " has no usable " + problem;
                return null;
            }

            Material arcMaterial = line.sharedMaterial;
            // The builder shows the atlas's top row by scaling V to 1/rows; the row count follows from it.
            float rowScale = arcMaterial.HasProperty(EmissiveMapName) ? arcMaterial.GetTextureScale(EmissiveMapName).y : 1f;
            int frames = rowScale > 0f ? Mathf.Max(1, Mathf.RoundToInt(1f / rowScale)) : 1;

            // The mound mesh's width as the kit shows it (the FBX node's rotation and scale applied).
            Transform meshNode = mound.transform;
            Vector3 meshSize = Vector3.Scale(mound.sharedMesh.bounds.size, meshNode.localScale);
            meshSize = meshNode.localRotation * meshSize;
            float meshDiameter = Mathf.Max(Mathf.Abs(meshSize.x), Mathf.Abs(meshSize.z));

            return new ZapKit
            {
                Arc = line.gameObject,
                ArcEmission = arcMaterial.HasProperty(EmissiveColorId) ? arcMaterial.GetColor(EmissiveColorId) : Color.white,
                ArcFrames = frames,
                Impact = impact.gameObject,
                AshPile = pile.gameObject,
                PileMeshDiameter = meshDiameter > 0.01f ? meshDiameter : 1f,
                FlashWhite = white,
                FlashBlack = black
            };
        }

        private static T Part<T>(Transform parent, string name) where T : Component
        {
            Transform child = parent.Find(name);
            return child != null ? child.GetComponent<T>() : null;
        }

        private ArcView CreateArc()
        {
            ZapKit kit = ResolveKit();
            if (kit == null)
                return null;

            GameObject root = Instantiate(kit.Arc, transform, false);
            root.name = "PestZapArc";
            LineRenderer line = root.GetComponent<LineRenderer>();
            line.positionCount = ArcPoints;
            return new ArcView { Root = root, Line = line };
        }

        private static void ShowArc(ArcView arc)
        {
            if (arc != null && arc.Root != null)
                arc.Root.SetActive(true);
        }

        private static void HideArc(ArcView arc)
        {
            if (arc != null && arc.Root != null)
                arc.Root.SetActive(false);
        }

        private ImpactView CreateImpact()
        {
            ZapKit kit = ResolveKit();
            if (kit == null)
                return null;

            GameObject root = Instantiate(kit.Impact, transform, false);
            root.name = "PestZapImpact";
            Light glow = Part<Light>(root.transform, "Glow");
            return new ImpactView
            {
                Root = root,
                Crackle = Part<ParticleSystem>(root.transform, "Crackle"),
                Sparks = Part<ParticleSystem>(root.transform, "Sparks"),
                Glow = glow,
                GlowData = glow != null ? glow.GetComponent<HDAdditionalLightData>() : null
            };
        }

        private static void ShowImpact(ImpactView impact)
        {
            if (impact == null || impact.Root == null)
                return;

            impact.Root.SetActive(true);
            if (impact.Glow != null)
                impact.Glow.enabled = true;
        }

        /// <summary>The light goes out at once; crackle and sparks already in flight finish their short lives.</summary>
        private static void HideImpact(ImpactView impact)
        {
            if (impact != null && impact.Glow != null)
                impact.Glow.enabled = false;
        }
    }
}
