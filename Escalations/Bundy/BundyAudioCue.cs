namespace Y4NGZCompany.Escalations.Bundy
{
    public enum BundyAudioCue
    {
        Punch = 0,
        Grunt = 1,
        Throw = 2,
        Dialogue = 4,
        ChainsawBasicAttack = 5,
        ChainsawFinisherDamage = 6,
        ChainsawIdle = 7,
        ChainsawRev = 8,
        ChainsawWallImpact = 10,
        Hurt = 11,
        Reaction = 12,
        Search = 13,
        Spot = 14,
        FinisherVocal = 15,
        AttackVocal = 16,
        ChainsawRunningLoop = 17,
        PlayerHit = 18,
        Rant = 19,
        KnockdownScream = 20,
        KnockdownRecover = 21,
        // #1746 SP4: 3, 9 and 22-24 were the footstep cues (the generic and boots_linoleum steps and
        // the #209 per-surface pools). Footsteps now play vanilla's surface clips locally on every
        // client, so those ids are retired; never renumber or reuse them, cue ids cross the network.
        // Issue #210. Layered UNDER a PlayerHit, offset past that clip's measured peak.
        Blood = 25,
        // #293. The authored cord-yank -> sputter -> catch -> rev-climb sequence. The running loop
        // defers its audible start to this clip's measured tail and enters at FULL pitch under it —
        // the clip ends at running RPM, so the seam hides in the settle. Replaces the generic
        // ChainsawRev as the pull-start cue (the rev stays for per-swing/acquire blips).
        ChainsawPullStart = 26,
        // #296. Engine-free air/chain swipe fired per swing, detected and played CLIENT-LOCALLY
        // (like the taunt stomps) so each listener's whoosh lands on the arc they can see. The
        // doppler component of the swing comes from the engine layers' pitch, not from this clip —
        // a second motor tone sweeping over the loop reads as a different saw (Lawson, 2026-08-05).
        SawWhoosh = 27,
        // #323. The three phases of the finisher gore soundtrack, assembled at runtime from the
        // paired-action clock rather than baked per variant: the blade ENTERING the body, the
        // sustained bed while it is INSIDE, and the pull-OUT. Cues exist for the shuffle bag and
        // per-clip cooldown only — playback is fully client-local off the paired-finisher
        // begin/release ClientRpcs, so these ids never cross the wire.
        FinisherGoreImpact = 28,
        FinisherGoreDuration = 29,
        FinisherGoreRemove = 30,
        // The door saw sounds: the kick, the door breaking away and the door landing. They raise no
        // audible noise (BundyAudioNoiseRules).
        DoorKick = 31,
        DoorBreakaway = 32,
        DoorLand = 33,
    }
}
