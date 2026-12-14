using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        internal void PresentMagazineStateNetworked(bool visible)
        {
            SetMagazinePresentation(visible);
            if (NetworkObject != null && NetworkObject.IsSpawned && IsServerAuthority())
                SetMagazinePresentationClientRpc(visible);
        }

        [ClientRpc]
        private void SetMagazinePresentationClientRpc(bool visible)
        {
            if (IsServerAuthority())
                return;
            SetMagazinePresentation(visible);
        }

        private void SetMagazinePresentation(bool visible)
        {
            ResolveAttachmentAnchors();
            if (_magazineVisual != null && _magazineVisual.gameObject.activeSelf != visible)
                _magazineVisual.gameObject.SetActive(visible);
        }

        internal void PresentAuthoritativeShot(
            Vector3 origin,
            Vector3 endPoint,
            bool burst,
            bool firstInBurst,
            BlacksiteShotImpactKind impactKind)
        {
            PlayShot(burst, firstInBurst);
            PlayShotTracerLocal(origin, endPoint, impactKind);
            if (NetworkObject != null && NetworkObject.IsSpawned && IsServerAuthority())
                PlayShotTracerClientRpc(origin, endPoint, (byte)impactKind);
        }

        private void PlayShot(bool burst, bool firstInBurst)
        {
            int index = 0;
            if (!burst && ContractAssetLoader.BlacksiteGunshotSingleClips.Length > 0)
                index = UnityEngine.Random.Range(0, ContractAssetLoader.BlacksiteGunshotSingleClips.Length);
            // The cue always goes out. Whether it is *heard* is decided per peer inside
            // PlayAudioCueLocal, because only that peer knows whether its own copy of this soldier
            // ended up carrying a hosted MX16A4 with its own fire audio. Deciding it here would use
            // the server's install to silence - or double - the shot for everybody else.
            if (!burst || firstInBurst)
            {
                PlayAudioCueNetworked(
                    burst ? BlacksiteAudioCue.BurstShot : BlacksiteAudioCue.SingleShot,
                    index,
                    burst ? 0.95f : 0.9f,
                    UnityEngine.Random.Range(0.96f, 1.04f));
            }
            PlayMuzzleFlashLocal(burst);
            if (NetworkObject != null && NetworkObject.IsSpawned && IsServerAuthority())
                PlayMuzzleFlashClientRpc(burst);
        }

        [ClientRpc]
        private void PlayShotTracerClientRpc(Vector3 origin, Vector3 endPoint, byte impactKind)
        {
            if (IsServerAuthority())
                return;
            PlayShotTracerLocal(origin, endPoint, (BlacksiteShotImpactKind)impactKind);
        }

        private void PlayShotTracerLocal(Vector3 origin, Vector3 endPoint, BlacksiteShotImpactKind impactKind)
        {
            _aimPose?.PresentShot();
            var tracer = new GameObject("BlacksiteAuthoritativeTracer");
            var line = tracer.AddComponent<LineRenderer>();
            line.positionCount = 2;
            line.SetPosition(0, origin);
            line.SetPosition(1, endPoint);
            line.startWidth = 0.018f;
            line.endWidth = 0.006f;
            Color color = impactKind == BlacksiteShotImpactKind.World
                ? new Color(1f, 0.62f, 0.22f, 0.92f)
                : new Color(1f, 0.92f, 0.62f, 0.95f);
            line.startColor = color;
            line.endColor = new Color(color.r, color.g, color.b, 0.12f);
            Shader shader = Shader.Find("Sprites/Default");
            if (shader != null)
            {
                var material = new Material(shader) { color = color };
                line.sharedMaterial = material;
                Destroy(material, 0.2f);
            }
            Destroy(tracer, 0.075f);
            PlayHostedImpactLocal(origin, endPoint, impactKind);
        }

        /// <summary>
        /// The hosted weapon's surface burst, bullet hole and impact clip, on every peer that
        /// saw the tracer. The rig's bound BlacksiteImpactEffect particle is never
        /// played on any path, so nothing here replaces an existing effect.
        ///
        /// The shot resolution is server-side and only its end point is replicated, and the effects
        /// API needs the struck collider to pick a surface family. Rather than widen the RPC for a
        /// cosmetic, each peer re-acquires the contact with one short ray into the end point: the
        /// tracer already costs a GameObject and a material per round, so a single 0.4m raycast is
        /// well inside the budget this path was built with.
        /// </summary>
        private void PlayHostedImpactLocal(Vector3 origin, Vector3 endPoint, BlacksiteShotImpactKind impactKind)
        {
            if (_weaponVisual == null || !_weaponVisual.HasModel)
                return;
            // Only a round that actually struck the world or a monster leaves a mark. A hit on a
            // crewmate - or one the friendly-fire guard suppressed - must not paint a bullet hole and
            // a surface burst on a player.
            if (impactKind != BlacksiteShotImpactKind.World && impactKind != BlacksiteShotImpactKind.Enemy)
                return;

            Vector3 direction = endPoint - origin;
            if (direction.sqrMagnitude < 1e-6f)
                return;
            direction.Normalize();

            Vector3 probeStart = endPoint - direction * HostedImpactProbeBack;
            BlacksiteHitchTracer.CountPhysicsQuery();
            if (!Physics.Raycast(
                    probeStart,
                    direction,
                    out RaycastHit hit,
                    HostedImpactProbeBack * 2f,
                    GetHostedImpactProbeMask(),
                    QueryTriggerInteraction.Ignore))
            {
                return;
            }

            BlacksiteUpgradesWeaponBridge.PlayImpact(endPoint, hit.normal, hit.collider);
        }

        /// <summary>
        /// Layers the impact probe is allowed to find: the world surfaces every other raycast in this
        /// mod uses, plus Enemies so a monster hit still resolves to the body that took it. Anything
        /// else - players, triggers, scan nodes - is either already excluded by
        /// <see cref="PlayHostedImpactLocal"/>'s kind gate or is not a surface worth marking.
        /// </summary>
        private static int GetHostedImpactProbeMask()
        {
            if (_hostedImpactProbeMask != 0)
                return _hostedImpactProbeMask;

            int world = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;
            int enemyLayer = LayerMask.NameToLayer("Enemies");
            if (enemyLayer >= 0)
                world |= 1 << enemyLayer;

            _hostedImpactProbeMask = world;
            return world;
        }

        private static int _hostedImpactProbeMask;

        [ClientRpc]
        private void PlayMuzzleFlashClientRpc(bool burst)
        {
            if (IsServerAuthority())
                return;
            PlayMuzzleFlashLocal(burst);
        }

        private void PlayMuzzleFlashLocal(bool burst)
        {
            AttachMuzzleEffects();
            bool hosted = PlayHostedShotEffectsLocal();

            // The dynamic light stays either way: it is what makes a shot read on the walls and on
            // the soldier himself, which the weapon's own particle burst does not do.
            if (_muzzleLight != null)
            {
                _muzzleLight.range = burst ? 4.2f : 3.2f;
                _muzzleLight.intensity = burst ? 4.2f : 3.1f;
                _muzzleLightOffTime = Time.time + (burst ? 0.14f : 0.055f);
            }

            // The authored quad is the stand-in for a flash the soldier has no model for; a hosted
            // weapon draws its own, and showing both reads as two guns firing.
            if (!hosted && _muzzleFlashRenderer != null)
            {
                Transform flash = _muzzleFlashRenderer.transform;
                SetWorldScale(flash, Vector3.one * (burst ? 0.09f : 0.06f));
                _muzzleFlashRenderer.enabled = true;
                _muzzleVisualOffTime = Time.time + (burst ? 0.12f : 0.05f);
            }
        }

        /// <summary>
        /// Draw and play the hosted MX16A4's own shot, locally on this peer. Returns whether it
        /// drew a muzzle flash, which is what suppresses the authored stand-in quad.
        /// </summary>
        private bool PlayHostedShotEffectsLocal()
        {
            if (_weaponVisual == null || !_weaponVisual.HasModel)
                return false;

            // The bore is the aim here: the muzzle anchor sits on the model's real barrel and the body
            // turns to face the target before the shot commits, so muzzle-forward is the shot vector.
            // The shot's own direction is not available on the flash path - the muzzle-flash ClientRpc
            // carries no endpoint and arrives ahead of the tracer one that does.
            Vector3 forward = _muzzleAnchor != null ? _muzzleAnchor.forward : transform.forward;
            bool flashed = _weaponVisual.PlayMuzzleFlash(forward);

            AudioClip fireClip = _weaponVisual.NextFireClip();
            if (fireClip != null && _audioSource != null)
            {
                // The shared weapon source is left detuned by the built-in cue path, which pitches it
                // per shot; the hosted clips are authored at pitch and must not inherit that.
                // The hosted clips are normalized to the -1 dBFS ceiling at install, so the
                // presented volume is 1.0 here for the same reason the built-in cue's is.
                _audioSource.pitch = 1f;
                _audioSource.PlayOneShot(fireClip, 1f);
            }

            // Only a flash that actually drew suppresses the authored stand-in quad - a bridge call
            // that threw, or a pack that went inert mid-session, must fall back rather than show
            // nothing.
            return flashed;
        }

        private static void SetWorldScale(Transform transform, Vector3 worldScale)
        {
            if (transform == null)
                return;

            Vector3 parentScale = transform.parent != null ? transform.parent.lossyScale : Vector3.one;
            transform.localScale = new Vector3(
                SafeScale(worldScale.x, parentScale.x),
                SafeScale(worldScale.y, parentScale.y),
                SafeScale(worldScale.z, parentScale.z));
        }

        private static float SafeScale(float desired, float parentScale)
        {
            float scale = Mathf.Abs(parentScale);
            return scale > 0.0001f ? desired / scale : desired;
        }

        internal void ApplyAuthoritativePlayerDamage(PlayerControllerB victim, int damage, CauseOfDeath causeOfDeath)
        {
            if (damage <= 0 || !IsPlayerCombatEligible(victim))
                return;

            // PlayerControllerB.DamagePlayer is victim-owner-only (it early-returns unless IsOwner),
            // so the server announces the hit and only the owning client invokes vanilla damage.
            if (!IsServerAuthority())
                return;

            int playerIndex = GetPlayerIndex(victim);
            if (playerIndex < 0)
                return;

            if (NetworkObject == null || !NetworkObject.IsSpawned)
            {
                if (victim.IsOwner)
                    DamageOwnedVictim(victim, damage, causeOfDeath);
                return;
            }

            ApplyAuthoritativePlayerDamageClientRpc(
                playerIndex,
                damage,
                (int)causeOfDeath,
                ++_playerDamageSerial);
        }

        [ClientRpc]
        private void ApplyAuthoritativePlayerDamageClientRpc(int playerIndex, int damage, int causeOfDeath, int serial)
        {
            if (serial <= _lastAppliedPlayerDamageSerial)
                return;
            _lastAppliedPlayerDamageSerial = serial;

            PlayerControllerB victim = ResolvePlayerByIndex(playerIndex);
            if (!IsPlayerCombatEligible(victim) || !victim.IsOwner)
                return;

            DamageOwnedVictim(victim, damage, (CauseOfDeath)causeOfDeath);
        }

        /// <summary>
        /// The one place a soldier hit becomes vanilla damage, reached only on the victim's
        /// own client and only after the serial and owner checks. A gunshot passes through that
        /// player's own Bullet Resistance here, exactly once: the host chose the hit and its raw
        /// damage, but only this client knows the rank. The baton and anything else pass through
        /// unchanged.
        /// </summary>
        private static void DamageOwnedVictim(PlayerControllerB victim, int damage, CauseOfDeath causeOfDeath)
        {
            bool gunshot = causeOfDeath == CauseOfDeath.Gunshots;
            int applied = BlacksiteCombatPolicy.VictimOwnedPlayerDamage(
                damage,
                gunshot,
                gunshot ? BlacksiteUpgradesWeaponBridge.IncomingFirearmResistanceOrNull() : null);
            if (applied > 0)
                victim.DamagePlayer(applied, hasDamageSFX: true, callRPC: true, causeOfDeath);
        }

        private static int GetPlayerIndex(PlayerControllerB player)
        {
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null || player == null)
                return -1;

            for (int i = 0; i < players.Length; i++)
            {
                if (players[i] == player)
                    return i;
            }

            return -1;
        }

        private static PlayerControllerB ResolvePlayerByIndex(int playerIndex)
        {
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null || playerIndex < 0 || playerIndex >= players.Length)
                return null;
            return players[playerIndex];
        }

        private float _lastCombatHitPoseAt = float.NegativeInfinity;
        private void PresentRifleHit(bool hardStun, float now)
        {
            // Nor while a Masked holds him (HeldStill).
            if (_guardTraversalActive || HeldStill) return; // No cosmetic flinch in the rifle's own Jump or on the rope; health, recoil audio and stun still process.
            bool engaged = (_poseFlags.Value & AimingPoseFlag) != 0 || (_combatController?.HasCombatIntent ?? false);
            if (!BlacksiteCombatPolicy.AllowHitPose(hardStun, engaged, now, _lastCombatHitPoseAt)) return;
            _lastCombatHitPoseAt = now;
            TryTrigger(HitHash); // Health, recoil audio and real stun still process every damage event.
        }
    }
}
