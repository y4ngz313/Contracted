namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>#1433 S4: how much of one soldier's presentation this peer refreshes.</summary>
    internal enum BlacksiteSoldierLodTier { Near, Mid, Far }

    /// <summary>
    /// #1433 S4: one soldier's presentation tier on this peer. Local and never replicated: every peer
    /// measures from its own camera, so two peers may hold the same soldier in different tiers.
    /// </summary>
    internal struct BlacksiteSoldierLodState
    {
        internal BlacksiteSoldierLodTier Tier;
        /// <summary>When the soldier was last seen outside the Near band; negative while it is seen or
        /// inside the Near band, so the unseen clock only runs where it can matter.</summary>
        internal float UnseenSince;
        /// <summary>The frame of the last tier change; that frame presents everything.</summary>
        internal int LastChangeFrame;
        /// <summary>The tier left on the last change; the change frame snaps only when it was Far (or on the
        /// first Step, which counts as leaving Far: nothing has been presented yet).</summary>
        internal BlacksiteSoldierLodTier PreviousTier;
        /// <summary>The visibility the last Step saw; a visible Far soldier keeps a slow animator cadence.</summary>
        internal bool Visible;
        /// <summary>The camera distance the last Step saw; an unseen Far soldier within
        /// <see cref="BlacksiteSoldierLodPolicy.FarAudibleMetres"/> keeps the same slow cadence, since its footsteps
        /// come from animation events on the locomotion clips those parameter writes drive.</summary>
        internal float Distance;
        internal bool Initialised;
    }

    /// <summary>#1433 S4: what one soldier presents on this peer this frame.</summary>
    internal readonly struct BlacksiteSoldierLodFrame
    {
        /// <summary>Animator parameter writes, the locomotion clock and the two state nudges (rest idle
        /// variant, planted fire release).</summary>
        internal readonly bool AnimatorWrites;
        /// <summary>Write damped floats and aim weights straight to their targets, so a soldier coming back
        /// from Far (where nothing, or only a slow trickle, was presented) lands on the authoritative pose
        /// instead of blending from a stale one.</summary>
        internal readonly bool Snap;
        internal readonly bool AimPose;
        internal readonly bool HelmetPose;
        internal readonly bool Equipment;
        /// <summary>The host AI tick. True in every tier on every frame: the tier is local presentation and
        /// the host's decisions, motors and replicated writes never wait for it.</summary>
        internal readonly bool HostAuthorityTick;

        internal BlacksiteSoldierLodFrame(bool animatorWrites, bool snap, bool aimPose, bool helmetPose, bool equipment,
            bool hostAuthorityTick)
        {
            AnimatorWrites = animatorWrites;
            Snap = snap;
            AimPose = aimPose;
            HelmetPose = helmetPose;
            Equipment = equipment;
            HostAuthorityTick = hostAuthorityTick;
        }
    }

    /// <summary>
    /// #1433 S4: the per-soldier presentation LOD. Every peer animates every soldier: six soldiers cost
    /// 0.38 ms each per frame in <c>BlacksiteSoldierAI.Update</c> on every peer, with no distance gate,
    /// and most of it is presentation nobody can see - animator parameter writes, the aim pose layer
    /// weights, the helmet light pose and the equipment writer. Each soldier picks Near, Mid or Far from
    /// the local camera distance and whether any of its renderers is visible, with hysteresis at both
    /// band edges, and that tier throttles only this peer's presentation. A Far soldier that is still
    /// rendered, or unseen but within <see cref="BlacksiteSoldierLodPolicy.FarAudibleMetres"/>, keeps its
    /// animator parameters and aim pose on a slow cadence: in view it never freezes, and out of view its
    /// locomotion clips keep firing the footstep animation events a listener behind a wall hears. An
    /// unseen Far soldier beyond that presents none. The frame of a tier change presents everything, and
    /// snaps only when leaving Far: Near and Mid were presented recently enough to blend, damped.
    ///
    /// NOT gated by the tier: the host AI tick (<see cref="BlacksiteSoldierLodFrame.HostAuthorityTick"/>),
    /// every replicated write (role speed, turn angle, pose flags, baton phase), the velocity sample and
    /// the stance owner, and the footstep audio tick with its 0.7 s fallback step (the host raises
    /// monster noise from it). The step events themselves ride the locomotion clips, which is why the
    /// audible band above keeps their parameters fed.
    /// On the server-authority peer the host's own fire gate and baton hit window read the aim
    /// pose and the animator state these writes drive, so there <see cref="ForServerAuthority"/> keeps
    /// them at full rate and only the helmet light pose follows the tier.
    /// </summary>
    internal static class BlacksiteSoldierLodPolicy
    {
        // Distances in metres, measured from the active camera to the soldier.
        internal const float NearEnter = 18f;
        internal const float NearLeave = 22f;
        internal const float FarEnter = 60f;
        internal const float FarLeave = 52f;
        // An unseen soldier beyond the Near band drops to Far after this long, so a glance away or a
        // soldier briefly behind a pillar does not cost a snap on every turn of the head.
        internal const float UnseenFarSeconds = .5f;
        // Mid presents every MidInterval frames, staggered by member index so a squad spreads the work.
        internal const int MidInterval = 2;
        internal const int MidHelmetInterval = MidInterval * 4;
        internal const int FarHelmetInterval = 30;
        internal const int FarEquipmentInterval = 10;
        // A Far soldier that is still rendered writes its animator and aim pose every FarVisibleInterval
        // frames, so a distant visible squad keeps moving instead of freezing mid-stride.
        internal const int FarVisibleInterval = 6;
        // An unseen Far soldier within this distance still writes its animator and aim pose every
        // FarVisibleInterval frames: its footstep animation events must keep the locomotion clip's cadence
        // for a listener who hears it through a wall. Beyond it an unseen soldier presents no animation.
        internal const float FarAudibleMetres = 40f;

        /// <summary>Every presentation pass at full rate, damped as usual: Near, the frame of a change that
        /// did not leave Far, the server-authority overlay's animation half, and what a soldier presents
        /// before its first tier step.</summary>
        internal static readonly BlacksiteSoldierLodFrame Full = new BlacksiteSoldierLodFrame(
            animatorWrites: true, snap: false, aimPose: true, helmetPose: true, equipment: true, hostAuthorityTick: true);

        /// <summary>Everything, snapped: the frame a soldier leaves Far, and its first Step.</summary>
        private static readonly BlacksiteSoldierLodFrame Entry = new BlacksiteSoldierLodFrame(
            animatorWrites: true, snap: true, aimPose: true, helmetPose: true, equipment: true, hostAuthorityTick: true);

        /// <summary>
        /// Steps the tier. Near inside the Near band whatever the visibility (a soldier at arm's length
        /// behind the camera still casts shadows and is one turn away). Far beyond the Far band, or unseen
        /// beyond the Near band for <see cref="UnseenFarSeconds"/>. Mid otherwise. The band a soldier
        /// leaves by is the wider one (hysteresis); leaving Far is immediate on the Step that sees it. A
        /// change records the tier left (<see cref="BlacksiteSoldierLodState.PreviousTier"/>); the first
        /// Step records Far, since nothing has been presented yet. Every Step records the visibility and the distance.
        /// </summary>
        internal static BlacksiteSoldierLodTier Step(ref BlacksiteSoldierLodState s, float distance, bool visible, float time, int frame)
        {
            bool first = !s.Initialised;
            BlacksiteSoldierLodTier current = s.Tier;
            BlacksiteSoldierLodTier next;
            if (distance <= (!first && current == BlacksiteSoldierLodTier.Near ? NearLeave : NearEnter))
            {
                s.UnseenSince = -1f;
                next = BlacksiteSoldierLodTier.Near;
            }
            else
            {
                if (visible) s.UnseenSince = -1f;
                else if (first || s.UnseenSince < 0f) s.UnseenSince = time;
                bool unseenLong = !visible && time - s.UnseenSince >= UnseenFarSeconds;
                bool beyondFar = distance > (!first && current == BlacksiteSoldierLodTier.Far ? FarLeave : FarEnter);
                next = beyondFar || unseenLong ? BlacksiteSoldierLodTier.Far : BlacksiteSoldierLodTier.Mid;
            }
            s.Visible = visible;
            s.Distance = distance;
            if (first || next != current)
            {
                s.PreviousTier = first ? BlacksiteSoldierLodTier.Far : current;
                s.Tier = next;
                s.LastChangeFrame = frame;
                s.Initialised = true;
            }
            return next;
        }

        /// <summary>
        /// The frame's budget. The change frame presents everything, with <see cref="BlacksiteSoldierLodFrame.Snap"/>
        /// only when the tier left was Far (and before the first Step); a Near/Mid change damps as usual.
        /// Near: everything, every frame. Mid: animator, aim pose and equipment every
        /// <see cref="MidInterval"/> frames (<paramref name="phase"/>, the member index, staggers them), the
        /// helmet every fourth of those. Far: animator writes and aim pose every <see cref="FarVisibleInterval"/>
        /// frames while visible or within <see cref="FarAudibleMetres"/> (footsteps ride the locomotion clips),
        /// never while unseen beyond it; the helmet every <see cref="FarHelmetInterval"/> frames
        /// and the equipment every <see cref="FarEquipmentInterval"/>.
        /// </summary>
        internal static BlacksiteSoldierLodFrame Budget(in BlacksiteSoldierLodState s, int frame, int phase)
        {
            if (!s.Initialised)
                return Entry;
            if (frame == s.LastChangeFrame)
                return s.PreviousTier == BlacksiteSoldierLodTier.Far ? Entry : Full;
            int slot = frame + phase;
            switch (s.Tier)
            {
                case BlacksiteSoldierLodTier.Near:
                    return Full;
                case BlacksiteSoldierLodTier.Mid:
                {
                    bool due = slot % MidInterval == 0;
                    return new BlacksiteSoldierLodFrame(animatorWrites: due, snap: false, aimPose: due,
                        helmetPose: slot % MidHelmetInterval == 0, equipment: due, hostAuthorityTick: true);
                }
                default:
                {
                    bool animate = (s.Visible || s.Distance <= FarAudibleMetres) && slot % FarVisibleInterval == 0;
                    return new BlacksiteSoldierLodFrame(animatorWrites: animate, snap: false, aimPose: animate,
                        helmetPose: slot % FarHelmetInterval == 0, equipment: slot % FarEquipmentInterval == 0,
                        hostAuthorityTick: true);
                }
            }
        }

        /// <summary>
        /// The server-authority overlay. The host's fire gate reads the aim pose weights and the animator
        /// state the parameter writes drive (BlacksiteSoldierAI.GetCombatAimReadiness), its baton hit window
        /// reads the swing the equipment writer plays, and the equipment writer stows the replicated baton
        /// phase; none of that may depend on where the host's camera is. So the host keeps animator writes,
        /// aim pose and equipment every frame, damped as usual (never snapped), and only the helmet light
        /// pose follows the tier.
        /// </summary>
        internal static BlacksiteSoldierLodFrame ForServerAuthority(in BlacksiteSoldierLodFrame frame)
            => new BlacksiteSoldierLodFrame(animatorWrites: true, snap: false, aimPose: true,
                helmetPose: frame.HelmetPose, equipment: true, hostAuthorityTick: frame.HostAuthorityTick);
    }
}
