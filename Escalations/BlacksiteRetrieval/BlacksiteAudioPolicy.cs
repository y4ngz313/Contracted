using System.Collections.Generic;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Escalations._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>
    /// #929. Every gain and range the Blacksite squad's own audio uses, with the measurement each
    /// one is derived from. Nothing here is a taste multiplier: a Blacksite source is either
    /// presented at the level it used to be presented at (the baton cues, which changed routing but
    /// not intent) or at a measured ceiling (the rifle shot, which was quiet because its clips sat
    /// below full scale and nothing scaled them).
    /// </summary>
    internal static class BlacksiteAudioPolicy
    {
        // ---- The reference distance ---------------------------------------------------------
        // Two metres. It is BlacksiteCombatPolicy.BatonAttackRange (2.17 m) rounded down, so it is
        // the distance a baton hit actually happens at, and it is the near field that
        // ContractSpatialAudio.ApplyFacilityCarryProfile already uses for every contract prop.
        internal const float ReferenceDistance = 2f;

        // ---- Baton cue and loop ranges (unchanged from the pre-#929 sources) ----------------
        internal const float BatonCueMaxDistance = 15f;
        internal const float BatonLoopMaxDistance = 8f;
        internal const float BatonCueMinDistance = 2f;
        internal const float BatonLoopMinDistance = 1.5f;

        // ---- The baton cue's near-field plateau (#929, 2026-09-15 playtest) --------------------
        // Three metres of FULL gain before the carry fade starts.
        //
        // AudioRolloffMode.Custom evaluates its curve over distance/maxDistance and ignores
        // minDistance entirely (ContractSpatialAudio.ApplyCarryProfileCore), so BatonCueMinDistance
        // above bought the cue nothing: on a 15 m source the shared carry shape is already at 0.50
        // gain by 1.5 m and 0.30 by 3.75 m - the whole melee envelope sits on the steepest part of
        // the curve, which is why the 2026-09-15 host could not hear a baton land in front of him.
        //
        // Three metres is the reach, not a taste value. BlacksiteEngagementGeometry's widest body
        // profile is the Giant row at MaxReach 2.97 m; every other row (Humanoid 2.17 m, crawler
        // 2.07 m) is inside it, so an accepted contact is BY CONSTRUCTION within 2.97 m of the
        // emitter on the soldier. Rounded up to 3.00 m so the whole envelope, and the listener
        // standing at the far edge of it, is on the plateau rather than on the fade. As a fraction
        // of BatonCueMaxDistance this is 3/15 = 0.20, well inside the 0.6 ceiling
        // BuildNearFieldCarryFalloffCurve clamps to, and the far tail keeps its authored shape
        // because the remaining span is compressed rather than flattened.
        //
        // This applies to the WHOLE cue source, not only to the hit, and that is intended. Every clip
        // BlacksiteBatonEffects._cues plays - PowerOn and PowerOff (Power), Impact (Impact), Swing and
        // the embedded draw and stow cues (#1262 P6; the soldier's baton-phase writer in
        // BlacksiteSoldierAI.Equipment.cs) - is a weapon event happening in a soldier's hand at the
        // reach measured above, none of them a room sound. Splitting Impact
        // onto its own source to give only it the plateau would also split the filter chain: the
        // file's own note records that OccludeAudio and the low-pass/reverb filters it drives are
        // per GameObject, so two sources are two occlusion solves for one event at one point, and
        // the #988 S2.3 audit that counts one Impact per accepted contact per peer would be
        // counting across two emitters. The loop keeps the facility profile on its own object.
        internal const float BatonCueNearFieldPlateau = 3f;

        // ---- The carry curve at the reference distance ---------------------------------------
        // ContractSpatialAudio.BuildCarryFalloffCurve is normalised over [0, maxDistance], so its
        // value at 2 m depends on the source's own range. Evaluated (and asserted in
        // BlacksiteWeaponAudioChecks against the real curve):
        //   cue  2/15 = 0.13333 -> 0.427517
        //   loop 2/8  = 0.25000 -> 0.300000 (a keyframe, exactly)
        // Unity's Linear rolloff, which both sources used before #929, over the same 2 m from the
        // engine default minDistance of 1: cue (15-2)/(15-1) = 0.928571, loop (8-2)/(8-1) = 0.857143.
        internal const float BatonCueCarryAtReference = 0.427517f;
        internal const float BatonLoopCarryAtReference = 0.3f;

        // ---- Baton cue gain -------------------------------------------------------------------
        // Pre-#929: AudioSource.volume 0.55 on Linear rolloff. The requirement is that the NEW hit
        // reads at least as loud at 2 m as the old zap did, so the gain is the level ratio the
        // routing change costs, times the loudness ratio between the two clips:
        //
        //   0.55 * (0.928571 / 0.427517) * 10^((-22.0 - -21.0)/20) = 0.55 * 2.171891 * 0.891251
        //                                                          = 1.0646
        //
        // -22.0 LUFS is the S2.3 zap's integrated loudness, -21.0 LUFS the new hit's, both measured
        // with ffmpeg loudnorm on the source wavs (docs/assets/26-blacksite-equipment-sidecar.md). AudioSource.volume is
        // clamped to 1 by the engine, so the derived 1.0646 lands on 1.0 and the cue is presented
        // 0.54 dB below the old level at 2 m - inside the roughly 1 dB just-noticeable difference,
        // and recovered several times over by the reverb send and the held far tail the carry
        // profile adds. Recorded here rather than rounded away: the profile costs more near-field
        // level on a 15 m source than the source gain can give back.
        //
        // #929 round 2 (2026-09-15): the gain is UNCHANGED at the engine ceiling. The gain was never
        // the defect - the curve was, and BatonCueNearFieldPlateau above is the whole fix. What that
        // costs is stated rather than hidden: the presented level at the 2 m reference goes from
        // 1.0 x 0.427517 = 0.4275 to 1.0 x 1.0, i.e. +7.4 dB of curve, leaving the cue 5.8 dB above
        // the pre-#929 zap's own 0.55 x 0.928571 = 0.5107 (6.8 dB once the new clip's extra 1.0 LU
        // of content is counted). That is deliberate and it is the CURVE's number, not a taste
        // multiplier: equal presentation on the plateau would be a gain of 0.4551, and the
        // 2026-09-15 host reported a baton landing in front of him as inaudible. Every derivation
        // above still holds unchanged - only the distance the curve is evaluated on moved.
        internal const float BatonCueVolume = 1f;

        // ---- Baton loop gain ------------------------------------------------------------------
        // Same rule, no clip change: 0.16 * (0.857143 / 0.300000) = 0.457143. The electric hum is
        // presented at exactly the level it was, on the new curve.
        internal const float BatonLoopVolume = 0.457f;

        // ---- Weapon carry range ---------------------------------------------------------------
        // 36 m is WhistleblowerEnemyAI.ConfigureSpatialAudio's voice range: a human shout that has
        // to stay trackable across a facility. An unsuppressed rifle report is never quieter than a
        // shout, so 36 m is a floor and not a target. When vanilla's own ShotgunItem prefab can be
        // read during catalog preparation, its gunShootAudio range is the game's own answer for a gun going off
        // indoors and wins outright; BlacksiteSoldierAI logs which of the two it used.
        internal const float WeaponVoiceCarryFloor = 36f;
        internal const float WeaponSourceMinDistance = 2f;
        internal const float WeaponSourceSpread = 25f;
        internal const int WeaponSourcePriority = 96;

        internal static float ResolveWeaponMaxDistance(float vanillaGunMaxDistance)
            => vanillaGunMaxDistance > 0f
                ? Mathf.Max(WeaponVoiceCarryFloor, vanillaGunMaxDistance)
                : WeaponVoiceCarryFloor;

        // ---- The shot ceiling -----------------------------------------------------------------
        // -1.0 dBFS. The same headroom the #929 baton clips were mastered to: 16-bit PCM and Unity's
        // ADPCM import both rail at 0 dBFS, an ADPCM reconstruction can overshoot its input, and a
        // sample peak at full scale hides inter-sample peaks above it. One decibel is the
        // conventional margin that keeps both off the rail.
        internal const float ShotPeakCeilingDb = -1f;
        internal static readonly float ShotPeakCeiling = Mathf.Pow(10f, ShotPeakCeilingDb / 20f); // 0.891251

        // A clip whose peak is already within this of the ceiling is played as it is: copying it
        // would cost memory and a decode for a gain change below audibility.
        private const float ShotGainDeadband = 0.02f;

        private static readonly Dictionary<AudioClip, AudioClip> ScaledShots = new Dictionary<AudioClip, AudioClip>();
        private static readonly HashSet<AudioClip> Unscalable = new HashSet<AudioClip>();

        // The bridge may hand out the same mutable array or a fresh array with the same clips.
        // Snapshot its ordered clip identities, and publish our own read-only-by-convention result.
        // Only one MX16A4 clip set is current on this peer; both arrays expire at round reset.
        private static AudioClip[] _hostedShotSources;
        private static AudioClip[] _hostedShots;
        private static AudioClip[] _pendingShotSources;
        private static AudioClip[] _pendingShots;
        private static int _nextShot;
        // #1788 R5: the current variation between its frame units: whether its load was asked for,
        // and the PCM its measure unit read, with the gain, waiting for its scale unit.
        private static bool _pendingLoadIssued;
        private static float[] _pendingSamples;
        private static float _pendingGain;
        private static BlacksitePreparationUnit _hostedUnit = BlacksitePreparationUnit.None;
        private static readonly HostedShotWork HostedShotUnits = new HostedShotWork();
        private static float _nextHostedProbeAt;

        // Only scalars survive rounds. Catalog identity (not a retained Unity object) invalidates
        // the session reference; a bootstrap miss remains retryable until a populated catalog exists.
        private static int _vanillaGunCatalogId;
        private static bool _vanillaGunResolved;
        private static float _vanillaGunRange;
        private static string _vanillaGunName = "none";

        internal static void ResetRunState()
        {
            // Bundle clips and their scaled copies both belong to the previous round's asset
            // lifetime; a cached copy of a destroyed clip is a destroyed Unity object.
            ScaledShots.Clear();
            Unscalable.Clear();
            _hostedShotSources = null;
            _hostedShots = null;
            _pendingShotSources = null;
            _pendingShots = null;
            StartPendingShot(0);
            _nextHostedProbeAt = 0f;
            BlacksitePreparationLane.Shared.ResetRound();
        }

        /// <summary>
        /// Runs before the host-only escalation branch, so scheduled clients and late joiners
        /// prepare locally too. #1788 R5: every piece is a unit of the Audio owner in
        /// <see cref="BlacksitePreparationLane"/>, so it never shares a frame with a prewarm unit:
        /// the bridge probe (every 1.5 seconds between sets), then each variation's load, measure
        /// and scale, a set in flight continuing on the sources it started from.
        /// </summary>
        internal static void PrepareRuntimeAudio(bool prepareHostedShots)
        {
            PrepareVanillaGunRange();
            if (!prepareHostedShots)
                return;
            int frame = Time.frameCount;
            if (_pendingShotSources != null)
            {
                if (PrepareHostedShotsStep(_pendingShotSources, frame))
                    _nextHostedProbeAt = Time.unscaledTime + 1.5f;
                return;
            }
            if (Time.unscaledTime < _nextHostedProbeAt)
                return;
            BlacksitePreparationLane lane = BlacksitePreparationLane.Shared;
            if (!lane.TryAdmit(BlacksitePreparationOwner.Audio, BlacksitePreparationUnit.AudioProbe, frame))
                return;

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            AudioClip[] sources;
            bool probed;
            using (new MoonContractTimingScope("Soldier.Audio.Prepare.HostedBridge"))
                probed = BlacksiteUpgradesWeaponBridge.TryGetFireClips(out sources);
            lane.Charge(BlacksitePreparationUnit.AudioProbe, frame, ContractRuntimeFrameBudget.ElapsedMilliseconds(start));
            if (!probed)
            {
                _nextHostedProbeAt = Time.unscaledTime + 1.5f;
                return;
            }
            bool complete = PrepareHostedShotsStep(sources, frame);
            _nextHostedProbeAt = complete ? Time.unscaledTime + 1.5f : 0f;
        }

        internal static bool TryGetPreparedHostedShots(AudioClip[] sources, out AudioClip[] shots)
        {
            shots = null;
            if (sources == null)
                return false;
            if (sources.Length == 0)
            {
                shots = System.Array.Empty<AudioClip>();
                return true;
            }
            if (!SameShotSources(_hostedShotSources, sources))
                return false;
            shots = _hostedShots;
            return true;
        }

        /// <summary>
        /// #1788 R5: <paramref name="frame"/>'s hosted-shot units through the preparation lane: none
        /// when the frame is the prewarm's or deferred, else the next unit and more while their
        /// measured cost fits. True once the whole set is published; an incomplete set never is.
        /// </summary>
        internal static bool PrepareHostedShotsStep(AudioClip[] sources, int frame)
        {
            if (TryGetPreparedHostedShots(sources, out _))
                return true;
            if (sources == null)
                return false;
            EnsurePendingShots(sources);
            BlacksitePreparationLane.Shared.Advance(BlacksitePreparationOwner.Audio, HostedShotUnits, frame);
            SettlePendingShots();
            if (_nextShot < _pendingShots.Length)
                return false;
            PublishPendingShots();
            return true;
        }

        /// <summary>Shared per-round MX16A4 shots. Callers must never modify the returned array.</summary>
        internal static AudioClip[] NormalizedHostedShots(AudioClip[] sources)
        {
            if (TryGetPreparedHostedShots(sources, out AudioClip[] shots))
                return shots;
            if (sources == null)
                return null;
            // A late join or attachment before staged preparation completes must still get the
            // complete, ceiling-capped set. Only this exceptional path pays synchronous PCM work,
            // and it says so: a staged set already in flight keeps what its units finished.
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            bool staged = SameShotSources(_pendingShotSources, sources);
            int prepared = staged ? _nextShot : 0;
            using (new MoonContractTimingScope("Soldier.Audio.HostedShots.SynchronousFallback"))
            {
                EnsurePendingShots(sources);
                for (SettlePendingShots(); _nextShot < _pendingShots.Length; SettlePendingShots())
                {
                    if (_pendingSamples != null)
                        ScalePendingShot();
                    else
                        CompletePendingShot(NormalizedShot(_pendingShotSources[_nextShot]));
                }
                PublishPendingShots();
            }
            ContractsBootstrap.Log?.LogInfo(
                $"[MoonContracts.Blacksite] Hosted MX16A4 shots normalised synchronously ("
                + (staged ? "attached before staged preparation finished" : "attached before staged preparation started")
                + $"): {sources.Length - prepared} of {sources.Length} variation(s) in {ContractRuntimeFrameBudget.ElapsedMilliseconds(start):0.00}ms.");
            return _hostedShots;
        }

        private static bool SameShotSources(AudioClip[] snapshot, AudioClip[] sources)
        {
            if (snapshot == null || snapshot.Length != sources.Length)
                return false;
            for (int i = 0; i < sources.Length; i++)
                if (!ReferenceEquals(snapshot[i], sources[i]))
                    return false;
            return true;
        }

        private static void EnsurePendingShots(AudioClip[] sources)
        {
            if (SameShotSources(_pendingShotSources, sources))
                return;
            _pendingShotSources = (AudioClip[])sources.Clone();
            _pendingShots = new AudioClip[sources.Length];
            StartPendingShot(0);
        }

        private static void PublishPendingShots()
        {
            _hostedShotSources = _pendingShotSources;
            _hostedShots = _pendingShots;
            _pendingShotSources = null;
            _pendingShots = null;
            StartPendingShot(0);
        }

        private static void StartPendingShot(int index)
        {
            _nextShot = index;
            _pendingLoadIssued = false;
            _pendingSamples = null;
        }

        private static void CompletePendingShot(AudioClip shot)
        {
            _pendingShots[_nextShot] = shot;
            StartPendingShot(_nextShot + 1);
        }

        /// <summary>Resolves, without a unit, every next variation that needs no PCM work: a missing one, a cached copy, a known unscalable clip.</summary>
        private static void SettlePendingShots()
        {
            if (_pendingShots == null)
                return;
            while (_nextShot < _pendingShots.Length && _pendingSamples == null)
            {
                AudioClip source = _pendingShotSources[_nextShot];
                if (source == null)
                {
                    CompletePendingShot(null);
                    continue;
                }
                if (!TryCachedShot(source, out AudioClip shot))
                    return;
                CompletePendingShot(shot);
            }
        }

        /// <summary>The hosted set's units as the lane drives them.</summary>
        private sealed class HostedShotWork : IBlacksitePreparationWork
        {
            public BlacksitePreparationUnit NextUnit() => _hostedUnit = NextHostedUnit();

            public double RunNextUnit() => RunHostedUnit(_hostedUnit);
        }

        private static BlacksitePreparationUnit NextHostedUnit()
        {
            SettlePendingShots();
            if (_pendingShots == null || _nextShot >= _pendingShots.Length)
                return BlacksitePreparationUnit.None;
            if (_pendingSamples != null)
                return BlacksitePreparationUnit.AudioScale;
            AudioClip source = _pendingShotSources[_nextShot];
            if (!_pendingLoadIssued && source.loadState == AudioDataLoadState.Unloaded)
                return BlacksitePreparationUnit.AudioLoad;
            // Asynchronous decoding is transient, not an unscalable source. Keep this slot pending
            // until PCM is available; attachment retains its synchronous fallback.
            return source.loadState == AudioDataLoadState.Loading
                ? BlacksitePreparationUnit.None
                : BlacksitePreparationUnit.AudioMeasure;
        }

        private static double RunHostedUnit(BlacksitePreparationUnit unit)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            switch (unit)
            {
                case BlacksitePreparationUnit.AudioLoad:
                    using (new MoonContractTimingScope("Soldier.Audio.Prepare.HostedClip.Load"))
                        _pendingShotSources[_nextShot].LoadAudioData();
                    _pendingLoadIssued = true;
                    break;
                case BlacksitePreparationUnit.AudioMeasure:
                    using (new MoonContractTimingScope("Soldier.Audio.Prepare.HostedClip.Measure"))
                        MeasurePendingShot();
                    break;
                case BlacksitePreparationUnit.AudioScale:
                    using (new MoonContractTimingScope("Soldier.Audio.Prepare.HostedClip.Scale"))
                        ScalePendingShot();
                    break;
            }
            return ContractRuntimeFrameBudget.ElapsedMilliseconds(start);
        }

        private static void MeasurePendingShot()
        {
            AudioClip source = _pendingShotSources[_nextShot];
            if (!MeasureShot(source, out float[] samples, out float gain))
            {
                CompletePendingShot(source);
                return;
            }
            _pendingSamples = samples;
            _pendingGain = gain;
        }

        private static void ScalePendingShot()
        {
            AudioClip source = _pendingShotSources[_nextShot];
            float[] samples = _pendingSamples;
            _pendingSamples = null;
            // A source destroyed since its measure unit is a missing variation, as NormalizedShot(null) is.
            CompletePendingShot(source == null ? null : ScaledCopy(source, samples, _pendingGain));
        }

        /// <summary>A clip already decided this round: its cached scaled copy, or the clip itself when it is known unscalable.</summary>
        private static bool TryCachedShot(AudioClip clip, out AudioClip shot)
        {
            if (ScaledShots.TryGetValue(clip, out shot))
            {
                if (shot != null)
                    return true;
                ScaledShots.Remove(clip);
            }
            shot = clip;
            return Unscalable.Contains(clip);
        }

        /// <summary>
        /// Reads a clip's PCM once and decides its gain from the linear sample peak. False, with the
        /// clip recorded unscalable (played as authored), when it cannot be read (a streaming or
        /// still-loading clip), is silent, or already sits within the deadband of the ceiling; true
        /// hands the read samples to <see cref="ScaledCopy"/> so the clip is never read twice.
        /// </summary>
        private static bool MeasureShot(AudioClip clip, out float[] samples, out float gain)
        {
            gain = 1f;
            samples = ReadSamples(clip);
            if (samples == null)
            {
                Unscalable.Add(clip);
                return false;
            }

            float peak = 0f;
            double sum = 0d;
            for (int i = 0; i < samples.Length; i++)
            {
                float magnitude = samples[i] < 0f ? -samples[i] : samples[i];
                if (magnitude > peak) peak = magnitude;
                sum += (double)samples[i] * samples[i];
            }
            float rms = samples.Length > 0 ? (float)System.Math.Sqrt(sum / samples.Length) : 0f;
            if (peak <= 0.0001f)
            {
                Unscalable.Add(clip);
                samples = null;
                return false;
            }

            gain = ShotPeakCeiling / peak;
            LogShotMeasurement(clip, peak, rms, gain);
            if (Mathf.Abs(gain - 1f) <= ShotGainDeadband)
            {
                Unscalable.Add(clip);
                samples = null;
                return false;
            }
            return true;
        }

        private static float[] ReadSamples(AudioClip clip)
        {
            if (clip == null || clip.samples <= 0 || clip.channels <= 0)
                return null;
            if (clip.loadState != AudioDataLoadState.Loaded && !clip.LoadAudioData())
                return null;
            var data = new float[clip.samples * clip.channels];
            return clip.GetData(data, 0) ? data : null;
        }

        /// <summary>The scaled copy of <paramref name="clip"/> from its measured samples (scaled in place), cached per source clip.</summary>
        private static AudioClip ScaledCopy(AudioClip clip, float[] data, float gain)
        {
            for (int i = 0; i < data.Length; i++)
                data[i] = Mathf.Clamp(data[i] * gain, -ShotPeakCeiling, ShotPeakCeiling);

            var scaled = AudioClip.Create(clip.name + " (#929 -1dBFS)", clip.samples, clip.channels, clip.frequency, stream: false);
            scaled.SetData(data, 0);
            ScaledShots[clip] = scaled;
            return scaled;
        }

        /// <summary>
        /// #929. The shot clip, pre-scaled so its peak sits on the -1 dBFS ceiling, cached per
        /// source clip. This is what makes the rifle louder without a blanket PlayOneShot
        /// multiplier: the gain is exactly the distance between where the authored clip's own peak
        /// sits and the ceiling, measured, and it never places a peak above the ceiling.
        /// </summary>
        internal static AudioClip NormalizedShot(AudioClip clip)
        {
            if (clip == null)
                return null;
            if (TryCachedShot(clip, out AudioClip shot))
                return shot;
            return MeasureShot(clip, out float[] samples, out float gain) ? ScaledCopy(clip, samples, gain) : clip;
        }

        private static void LogShotMeasurement(AudioClip clip, float peak, float rms, float gain)
        {
            if (!BlacksiteDiagnostics.Enabled)
                return;
            BlacksiteDiagnostics.Log(
                "Audio",
                $"event=shotClip, clip={clip.name}, channels={clip.channels}, frequency={clip.frequency}, "
                + $"samples={clip.samples}, peak={Db(peak):0.00}, rms={Db(rms):0.00}, gain={Db(gain):+0.00;-0.00}, "
                + $"scaledPeak={Db(peak * gain):0.00}, ceiling={ShotPeakCeilingDb:0.00}");
        }

        private static float Db(float amplitude) => amplitude <= 0f ? -999f : 20f * Mathf.Log10(amplitude);

        /// <summary>
        /// Route the soldier's weapon source onto the facility carry path and report, in one line,
        /// what the prefab serialized before and what the profile left behind. Returns the
        /// propagation driver the caller must Tick.
        /// </summary>
        internal static ContractAudioPropagation ConfigureWeaponSource(AudioSource source, int memberIndex)
        {
            if (source == null)
                return null;

            using var timing = new MoonContractTimingScope("Soldier.Audio.ConfigureWeaponSource");
            float vanillaReference = _vanillaGunRange;
            string vanillaName = _vanillaGunName;
            float maxDistance = ResolveWeaponMaxDistance(vanillaReference);

            string mixerBefore = source.outputAudioMixerGroup != null ? source.outputAudioMixerGroup.name : "none";
            AudioRolloffMode rolloffBefore = source.rolloffMode;
            float minBefore = source.minDistance, maxBefore = source.maxDistance, volumeBefore = source.volume;
            bool occludeBefore = source.GetComponent<OccludeAudio>() != null;

            ContractAudioPropagation propagation = ContractSpatialAudio.ApplyFacilityCarryProfile(
                source, maxDistance, WeaponSourceMinDistance, WeaponSourceSpread, WeaponSourcePriority);

            if (!BlacksiteDiagnostics.Enabled)
                return propagation;

            OccludeAudio occlude = source.GetComponent<OccludeAudio>();
            BlacksiteDiagnostics.Log(
                "Audio",
                $"event=weaponSource, member={memberIndex}, "
                + $"mixerBefore={mixerBefore}, rolloffBefore={rolloffBefore}, minBefore={minBefore:0.00}, maxBefore={maxBefore:0.00}, volumeBefore={volumeBefore:0.00}, occludeBefore={occludeBefore}, "
                + $"mixerAfter={(source.outputAudioMixerGroup != null ? source.outputAudioMixerGroup.name : "none")}, rolloffAfter={source.rolloffMode}, "
                + $"minAfter={source.minDistance:0.00}, maxAfter={source.maxDistance:0.00}, volumeAfter={source.volume:0.00}, "
                + $"reverb={(occlude != null && occlude.useReverb)}, vanillaGun={vanillaName}, vanillaGunMax={vanillaReference:0.00}, floor={WeaponVoiceCarryFloor:0.00}");
            return propagation;
        }

        /// <summary>
        /// Resolve the vanilla gun's reference from the loaded catalog before soldier stow. The
        /// global scan is a once-per-catalog fallback, never a weapon-source configuration step.
        /// </summary>
        internal static void PrepareVanillaGunRange()
        {
            var catalog = StartOfRound.Instance?.allItemsList;
            if (catalog == null || catalog.itemsList == null || catalog.itemsList.Count == 0)
                return;
            int catalogId = catalog.GetInstanceID();
            if (_vanillaGunResolved && _vanillaGunCatalogId == catalogId)
                return;

            using var timing = new MoonContractTimingScope("Soldier.Audio.Prepare.VanillaGunLookup");
            _vanillaGunName = "none";
            _vanillaGunRange = 0f;
            using (new MoonContractTimingScope("Soldier.Audio.Prepare.VanillaGunCatalog"))
            {
                for (int i = 0; i < catalog.itemsList.Count; i++)
                {
                    Item item = catalog.itemsList[i];
                    if (item == null || item.spawnPrefab == null)
                        continue;
                    ShotgunItem shotgun = item.spawnPrefab.GetComponent<ShotgunItem>();
                    if (shotgun == null || shotgun.gunShootAudio == null)
                        continue;
                    _vanillaGunName = shotgun.name;
                    _vanillaGunRange = shotgun.gunShootAudio.maxDistance;
                    break;
                }
            }
            if (_vanillaGunName == "none")
            {
                using var fallbackTiming = new MoonContractTimingScope("Soldier.Audio.Prepare.VanillaGunFallbackScan");
                ShotgunItem[] shotguns = Resources.FindObjectsOfTypeAll<ShotgunItem>();
                if (shotguns != null)
                {
                    for (int i = 0; i < shotguns.Length; i++)
                    {
                        ShotgunItem shotgun = shotguns[i];
                        if (shotgun == null || shotgun.gunShootAudio == null)
                            continue;
                        _vanillaGunName = shotgun.name;
                        _vanillaGunRange = shotgun.gunShootAudio.maxDistance;
                        break;
                    }
                }
            }
            _vanillaGunCatalogId = catalogId;
            _vanillaGunResolved = true;
        }
    }
}
