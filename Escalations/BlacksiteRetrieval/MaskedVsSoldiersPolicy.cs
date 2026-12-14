namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>#1702 S9, #1788 S3: what the host does next with one Masked's grab on one soldier (<see cref="MaskedVsSoldiersPolicy.NextStep"/>).</summary>
    internal enum MaskedGrabStep : byte
    {
        /// <summary>Keep holding: the turn is not due yet.</summary>
        Hold,
        /// <summary>End the hold without a turn: the Masked was stunned or died first (the living soldier goes back
        /// to his squad), or the soldier died of something else (his ordinary death stands).</summary>
        Release,
        /// <summary>#1788 S3, the kill moment: one attempt to turn the soldier into a vanilla Masked where he stands.
        /// Whether he turns or the attempt aborts, the attempt ends the grab.</summary>
        Convert,
        /// <summary>Nothing left to do: the soldier despawned or the hold ended elsewhere.</summary>
        Forget,
    }

    /// <summary>
    /// #1702 S9: the pure decisions of the Masked-versus-soldier rule (<see cref="MaskedVsSoldiers"/>). No Unity
    /// call and no scene: every input is a value the caller read, so a native fixture can drive each rule
    /// directly. Vanilla numbers are cited against the v81 MaskedPlayerEnemy decompile.
    /// </summary>
    internal static class MaskedVsSoldiersPolicy
    {
        /// <summary>The state-0 player sight rule (CheckLineOfSightForClosestPlayer's defaults, MaskedPlayerEnemy.cs:515), applied to a soldier's head.</summary>
        internal const float SightWidth = 45f;
        internal const int SightRange = 60;
        internal const float SightProximity = -1f;

        /// <summary>killAnimation(): the mask glows 0.3 s in (MaskedPlayerEnemy.cs:1701-1702).</summary>
        internal const float GlowDelaySeconds = .3f;
        /// <summary>killAnimation(): the flood particle and the second clip 1.2 s later (MaskedPlayerEnemy.cs:1703-1706).</summary>
        internal const float FloodDelaySeconds = GlowDelaySeconds + 1.2f;
        /// <summary>killAnimation(): KillPlayer 1.5 s after that (MaskedPlayerEnemy.cs:1707-1712), and vanilla spawns its
        /// mimic in the same coroutine step (:1712-1717). #1788 S3: the soldier's turn is due at this moment.</summary>
        internal const float KillDelaySeconds = FloodDelaySeconds + 1.5f;

        /// <summary>The victim stands where vanilla walks the Masked to: 0.7 m along the victim's ray (MaskedPlayerEnemy.cs:1670).</summary>
        internal const float HoldDistance = .7f;

        /// <summary>OnCollideWithPlayer refuses a grab for 1.75 s after the Masked used an entrance (MaskedPlayerEnemy.cs:1540).</summary>
        internal const float EntranceGraceSeconds = 1.75f;

        /// <summary>
        /// How long one suppressed DoAIInterval (another prefix returned false, e.g. the ship battery route) keeps the
        /// Masked off soldier leases. Vanilla never moves a Masked off the server's ownership, and neither does the lease
        /// (BlacksiteVanillaMonsters.Release skips the handback for a Masked), so the host sees every 0.2 s interval:
        /// each suppressed one refreshes the window and the first one that runs clears it. The window
        /// only has to bridge the gap between intervals and a hitch.
        /// </summary>
        internal const float RouteSuppressionHoldSeconds = 1f;

        /// <summary>Vanilla is chasing a player: behaviour state 1 with a target (MaskedPlayerEnemy.cs:617-690).</summary>
        internal static bool ChasingPlayer(int behaviourState, bool hasTargetPlayer) => behaviourState == 1 && hasTargetPlayer;

        /// <summary>The last suppressed interval was <paramref name="sinceSuppressed"/> seconds ago and still counts.</summary>
        internal static bool RouteSuppressed(float sinceSuppressed) => sinceSuppressed >= 0f && sinceSuppressed <= RouteSuppressionHoldSeconds;

        /// <summary>
        /// The Masked may take a soldier lease at all (its sight rule is the other half): no player chase, no kill
        /// animation, no soldier in its hands, no suppressed route. Player priority over soldiers is the lease's own.
        /// </summary>
        internal static bool MayHunt(bool chasingPlayer, bool inKillAnimation, bool holding, bool routeSuppressed)
            => !chasingPlayer && !inKillAnimation && !holding && !routeSuppressed;

        /// <summary>
        /// The Masked's own contact gate on a soldier, on top of the shared Contact gates (stun, a player in its
        /// hands, the capture re-arm): vanilla OnCollideWithPlayer's (MaskedPlayerEnemy.cs:1540-1542: not in or
        /// starting a kill, enabled, out of the entrance grace) plus one hold at a time.
        /// </summary>
        internal static bool MayGrab(bool holding, bool inKillAnimation, bool inSpecialAnimation, bool enemyEnabled, float sinceEntrance)
            => !holding && !inKillAnimation && !inSpecialAnimation && enemyEnabled && sinceEntrance >= EntranceGraceSeconds;

        /// <summary>Every peer: this Masked shows its kill pose - the replicated hold names it, it is alive and not stunned, and no vanilla player kill owns it.</summary>
        internal static bool Presents(bool heldByIt, bool captorDead, bool captorStunned, bool nativePlayerKill)
            => heldByIt && !captorDead && !captorStunned && !nativePlayerKill;

        /// <summary>Every peer: the kill presentation's stage <paramref name="sincePresented"/> seconds in - 0 none, 1 mask glow, 2 flood and clip.</summary>
        internal static int PresentationStage(float sincePresented)
            => sincePresented >= FloodDelaySeconds ? 2 : sincePresented >= GlowDelaySeconds ? 1 : 0;

        internal static bool KillDue(float sinceGrab) => sinceGrab >= KillDelaySeconds;

        /// <summary>One Masked per turned soldier, and none while the live Masked of that type already reach its MaxCount.</summary>
        internal static bool SpawnAllowed(bool alreadySpawnedForSoldier, int liveMaskedOfType, int maxCount)
            => !alreadySpawnedForSoldier && liveMaskedOfType < maxCount;

        /// <summary>
        /// The host's next step for one grab. A hold that ended elsewhere (round reset, the prey seam's safety net)
        /// or a despawned soldier leaves nothing to do. A stunned or dead Masked, or a soldier who died of something
        /// else, ends the hold; otherwise the turn is due at <see cref="KillDelaySeconds"/>. #1788 S3: a Convert
        /// attempt ends the grab whether it turns the soldier or aborts, so no step follows it.
        /// </summary>
        internal static MaskedGrabStep NextStep(bool soldierGone, bool holdStands, bool captorAlive, bool captorStunned,
            bool soldierDead, float sinceGrab)
        {
            if (soldierGone || !holdStands) return MaskedGrabStep.Forget;
            if (!captorAlive || captorStunned || soldierDead) return MaskedGrabStep.Release;
            return KillDue(sinceGrab) ? MaskedGrabStep.Convert : MaskedGrabStep.Hold;
        }
    }
}
