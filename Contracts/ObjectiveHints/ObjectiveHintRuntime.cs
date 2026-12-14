using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.ObjectiveHints
{
    /// <summary>
    /// #1197. The objective pity timer's Unity side, ticked last in the contract runtime's
    /// <c>RoundManager.Update</c> chain on every peer. Everything here is local to this client and
    /// nothing is sent: it reads the local player, samples the current contract's locate row four
    /// times a second through <see cref="MoonContractState.CollectLocateTargets"/>, feeds
    /// <see cref="ContractPityTimer"/> a <see cref="ContractPityReading"/>, and while a pity window
    /// is open holds the card word's <see cref="ContractHudWordPulse"/> request and the window's
    /// outline (the halo pops in when the window opens and holds for it; no blink). It also
    /// ticks the two one-shot cues, the locate-completion glint (<see cref="ObjectiveGlintRuntime"/>)
    /// and the first-sight outline (<see cref="FirstSightOutlineRuntime"/>, #1684 S11), clears the scan
    /// reveal's outlines (<see cref="ObjectiveScanRevealRuntime"/>) once they are switched off, and ticks the
    /// outline driver's envelopes (<see cref="ObjectiveHintOutlines.Tick"/>), which cost one check each while
    /// idle. The scan reveal reads the last sample (<see cref="CopyUnfoundTargets"/>).
    ///
    /// <para>Idle cost is a config read, a few player-field reads and a few reference compares per
    /// frame; the row is only sampled while the local player is alive inside the facility. The
    /// window closes when it runs out, when the objective is found, finished or changes, and when
    /// the player dies, starts spectating or leaves the facility; its outline then fades. When the
    /// local player or its gameplay camera is replaced or destroyed, when the hint is disabled, and
    /// on every run reset, the window closes and its outline is removed at once.</para>
    /// </summary>
    internal static class ObjectiveHintRuntime
    {
        private const float SampleIntervalSeconds = 0.25f;

        private static readonly ContractPityTimer Timer = new ContractPityTimer();
        private static readonly List<Component> Targets = new List<Component>(8);
        private static readonly List<Vector3> TargetPositions = new List<Vector3>(8);
        private static readonly List<Component> PreviousLocateTargets = new List<Component>(8);
        private static readonly List<Component> LocatedTargets = new List<Component>(8);
        private static readonly List<Component> WindowTargets = new List<Component>(8);
        private static readonly List<Vector3> WindowPositions = new List<Vector3>(8);

        private static float _nextSampleAt;
        /// <summary>Last sample's row key and found progress, found or not, to see progress.</summary>
        private static string _trackedRowKey;
        private static int _trackedFoundCount;
        private static bool _trackedRowUnfound;
        private static bool _glintFailureLogged;
        private static bool _firstSightOutlineFailureLogged;

        /// <summary>The local player the timer is counting for; another player starts over.</summary>
        private static PlayerControllerB _timerPlayer;

        private static bool _windowOpen;
        private static int _windowSerial;
        private static string _pulseKey;
        private static float _windowOpenedAt;
        private static float _pulseUntil;
        /// <summary>The gameplay camera the open window's outline is on; null for a word-only window.</summary>
        private static Camera _windowCamera;
        /// <summary>A word-only pity window still owns the targets it opened for.</summary>
        internal static bool IsPityBlinkActiveForTarget(Component target)
        {
            if (!_windowOpen || target == null)
                return false;
            Transform root = target.transform;
            for (int i = 0; i < WindowTargets.Count; i++)
            {
                Component windowTarget = WindowTargets[i];
                if (windowTarget != null && (ReferenceEquals(target, windowTarget)
                    || root.IsChildOf(windowTarget.transform)
                    || windowTarget.transform.IsChildOf(root)))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Adds the targets of the last sample while its locate row is unfound and the local player it counted
        /// for is inside the facility, the only place it samples; nothing otherwise. At most one sample
        /// interval old.
        /// </summary>
        internal static void CopyUnfoundTargets(List<Component> into)
        {
            PlayerControllerB player = _timerPlayer;
            if (_trackedRowUnfound && player != null && player.isInsideFactory)
                into.AddRange(Targets);
        }

        internal static void UpdateRuntime()
        {
            float now = Time.unscaledTime;
            // This frame's outline envelopes; faded targets come down.
            ObjectiveHintOutlines.Tick(now);
            bool hintsEnabled = ContractsBootstrap.ObjectiveHintsEnabled != null
                && ContractsBootstrap.ObjectiveHintsEnabled.Value;
            if (!hintsEnabled)
            {
                TickGlint(null, false);
                TickFirstSightOutline(null, false);
                if (_windowOpen || Timer.Phase != ContractPityTimerPhase.Idle)
                    ResetHints();
                // A window that already closed may still be fading, and a scan reveal may be up; disabling
                // removes both at once.
                ObjectiveHintOutlines.Clear(ObjectiveOutlineOwner.Pity);
                ObjectiveHintOutlines.Clear(ObjectiveOutlineOwner.Reveal);
                ObjectiveHintChevronHud.DestroyImmediate();
                return;
            }

            GameNetworkManager network = GameNetworkManager.Instance;
            // A destroyed player reads as none (Unity's == null), so its replacement or its loss is a change.
            PlayerControllerB local = network != null && network.localPlayerController != null ? network.localPlayerController : null;
            if (!ReferenceEquals(local, _timerPlayer))
            {
                // A different local player, or ours is gone: nothing counted or shown for the old
                // one carries over, but a sighting already consumed this round remains consumed.
                ResetHints();
                _timerPlayer = local;
            }

            bool alive = local != null && local.isPlayerControlled && !local.isPlayerDead;
            bool inside = alive && local.isInsideFactory;
            Camera camera = alive ? local.gameplayCamera : null;
            TickGlint(camera, ContractsBootstrap.ObjectiveFirstSightGlintEnabled != null
                && ContractsBootstrap.ObjectiveFirstSightGlintEnabled.Value && alive);
            TickFirstSightOutline(camera, ContractsBootstrap.ObjectiveFirstSightOutlineEnabled != null
                && ContractsBootstrap.ObjectiveFirstSightOutlineEnabled.Value && alive);
            ObjectiveHintOutlines.ClearUnlessShowingOn(ObjectiveOutlineOwner.Reveal, camera, alive);

            if (_windowOpen && !(_windowCamera is null)
                && (_windowCamera == null || local == null || local.gameplayCamera != _windowCamera))
            {
                // The camera the outline is on was replaced or destroyed: close and remove at once,
                // and let a fresh count decide.
                CloseWindow();
                Timer.Reset();
            }

            ContractPityReading reading = ContractPityReading.NotSampled;
            string key = null;
            bool progressed = false;
            if (inside && now >= _nextSampleAt)
            {
                _nextSampleAt = now + SampleIntervalSeconds;
                reading = Sample(out key, out progressed, camera);
            }

            var input = new ContractPityTimerInput
            {
                DeltaSeconds = Time.unscaledDeltaTime,
                Enabled = true,
                LocalPlayerAlive = alive,
                LocalPlayerInside = inside,
                Reading = reading,
                ObjectiveKey = key,
                ObjectiveFound = progressed,
            };
            var settings = new ContractPityTimerSettings(
                ContractsBootstrap.ObjectiveHintDelaySeconds.Value,
                ContractsBootstrap.ObjectiveHintBlinkSeconds.Value,
                ContractsBootstrap.ObjectiveHintRepeatSeconds.Value);

            if (Timer.Tick(input, settings) != ContractPityTimerPhase.Blinking)
            {
                if (_windowOpen)
                    FinishWindow(now);
                return;
            }

            if (!_windowOpen || Timer.BlinkSerial != _windowSerial)
                OpenWindow(local, now);
            else if (reading != ContractPityReading.NotSampled)
            {
                // The card clears every pulse request when it hides; re-assert it on each sample,
                // and keep the window's world positions synchronized with remaining unfound targets.
                ContractHudWordPulse.Begin(_pulseKey, _pulseUntil);
                SyncOpenWindowTargets(camera, now);
            }

            if (_windowOpen && alive && inside && camera != null)
                ObjectiveHintChevronHud.Tick(camera, WindowPositions, WindowTargets, now, _windowOpenedAt, _pulseUntil);
            else
                ObjectiveHintChevronHud.HideImmediate();
        }

        /// <summary>Round reset, disconnect and lobby change: close presentation and forget round sightings.</summary>
        internal static void ResetRunState()
        {
            ResetHints();
            ObjectiveHintChevronHud.DestroyImmediate();
            ObjectiveGlintRuntime.ResetRunState();
            FirstSightOutlineRuntime.ResetRunState();
            ObjectiveHintOutlines.Clear(ObjectiveOutlineOwner.Reveal);
        }

        private static void ResetHints()
        {
            CloseWindow();
            Timer.Reset();
            Targets.Clear();
            TargetPositions.Clear();
            PreviousLocateTargets.Clear();
            LocatedTargets.Clear();
            _nextSampleAt = 0f;
            _trackedRowKey = null;
            _trackedFoundCount = 0;
            _trackedRowUnfound = false;
            _timerPlayer = null;
        }

        /// <summary>
        /// One read of the locate row. No row, or a found, captured, finished or failed one, is
        /// <see cref="ContractPityReading.NoObjective"/>, which resets the timer; an unfound row reads
        /// inside or outside by its targets.
        /// </summary>
        private static ContractPityReading Sample(out string key, out bool progressed, Camera camera)
        {
            key = null;
            progressed = false;
            // A dungeon-reference compare on every sample, so a new dungeon is picked up even while
            // the player never leaves the facility. The only allocation is a buffer growth for a
            // dungeon with more than 256 tiles (or more than any before it this session), once per
            // such dungeon.
            MoonContractState.PrepareLocateTileBounds();
            if (!MoonContractState.CollectLocateTargets(Targets, TargetPositions, out string rowKey, out bool rowFound, out int foundCount))
            {
                _trackedRowKey = null;
                _trackedFoundCount = 0;
                _trackedRowUnfound = false;
                PreviousLocateTargets.Clear();
                LocatedTargets.Clear();
                return ContractPityReading.NoObjective;
            }

            bool sameRow = _trackedRowKey != null
                && string.Equals(rowKey, _trackedRowKey, StringComparison.Ordinal);
            if (!sameRow || !_trackedRowUnfound)
                LocatedTargets.Clear();

            // Progress while the row remains unfound restarts pity, but is not a completion cue.
            progressed = sameRow && foundCount > _trackedFoundCount;
            bool completed = ObjectiveGlintTransition.IsCompleted(_trackedRowKey, _trackedRowUnfound,
                _trackedFoundCount, rowKey, rowFound, foundCount);
            if (completed)
            {
                // The collector returns only unfound entries: retain all previously inside targets
                // that became found, including those from this row's earlier partial progress.
                RememberLocatedTargets(true, foundCount - _trackedFoundCount);
                for (int i = 0; i < LocatedTargets.Count; i++)
                {
                    Component target = LocatedTargets[i];
                    if (target != null && target.gameObject.activeInHierarchy)
                        TryShowGlint(target, camera);
                }
            }
            else if (progressed && !rowFound)
            {
                // A partial breaker count is not itself a cue. Retain only prior same-row
                // targets that stopped being unfound, so they can cue at completion.
                RememberLocatedTargets(false, foundCount - _trackedFoundCount);
            }

            _trackedRowKey = rowKey;
            _trackedFoundCount = foundCount;
            _trackedRowUnfound = !rowFound;
            PreviousLocateTargets.Clear();
            if (rowFound)
            {
                LocatedTargets.Clear();
                return ContractPityReading.NoObjective;
            }

            // Keep references before the next collector call clears Targets, including multiple
            // still-unfound breaker boxes on the same Blackout row.
            PreviousLocateTargets.AddRange(Targets);
            key = rowKey;
            return (Targets.Count > 0 || TargetPositions.Count > 0)
                ? ContractPityReading.TargetInside
                : ContractPityReading.TargetOutside;
        }

        private static void RememberLocatedTargets(bool allFound, int progressDelta)
        {
            int removed = 0;
            for (int i = 0; i < PreviousLocateTargets.Count; i++)
            {
                Component previous = PreviousLocateTargets[i];
                if (previous != null && !Targets.Contains(previous))
                    removed++;
            }
            // More disappearances than found progress may include a target that simply left.
            if (!allFound && removed > progressDelta)
                return;

            for (int i = 0; i < PreviousLocateTargets.Count; i++)
            {
                Component previous = PreviousLocateTargets[i];
                if (previous != null && previous.gameObject.activeInHierarchy
                    && !Targets.Contains(previous) && !LocatedTargets.Contains(previous))
                    LocatedTargets.Add(previous);
            }
        }

        private static void OpenWindow(PlayerControllerB local, float now)
        {
            // A new window while one is open: its outline carries over, so Show below only moves the
            // hold of the targets both windows share and lets the others fade.
            if (_windowOpen)
                EndWindow();
            WindowTargets.Clear();
            WindowTargets.AddRange(Targets);
            WindowPositions.Clear();
            WindowPositions.AddRange(TargetPositions);
            // A just-opened pity window owns even a word-only target and takes precedence over
            // any still-running locate-completion glint or first-sight outline on its current
            // unfound targets. The first-sight requests on them end and fade; the pity outline
            // then takes their renderers over at their current level, so a renderer never
            // carries both.
            try
            {
                ObjectiveGlintRuntime.CancelTargets(WindowTargets);
            }
            catch (Exception e)
            {
                LogGlintFailure(e);
            }
            try
            {
                FirstSightOutlineRuntime.CancelTargets(WindowTargets, now);
            }
            catch (Exception e)
            {
                LogFirstSightOutlineFailure(e);
            }

            _windowOpen = true;
            _windowSerial = Timer.BlinkSerial;
            _pulseKey = Timer.Key;
            _windowOpenedAt = now;
            _pulseUntil = now + Timer.BlinkRemaining;
            ContractHudWordPulse.Begin(_pulseKey, _pulseUntil);
            ContractHudAudio.Play(ContractHudAudioKind.PityBlink);
            // Word/chevron only when Show returns false (shaders missing, no camera, or a meshless Survey room).
            Camera camera = local != null ? local.gameplayCamera : null;
            _windowCamera = ObjectiveHintOutlines.Show(ObjectiveOutlineOwner.Pity, camera, Targets, now, _pulseUntil) ? camera : null;
        }

        private static void SyncOpenWindowTargets(Camera camera, float now)
        {
            WindowTargets.Clear();
            WindowTargets.AddRange(Targets);
            WindowPositions.Clear();
            WindowPositions.AddRange(TargetPositions);
            if (Targets.Count > 0 && camera != null)
                _windowCamera = ObjectiveHintOutlines.Show(ObjectiveOutlineOwner.Pity, camera, Targets, now, _pulseUntil) ? camera : _windowCamera;
        }

        private static void TickGlint(Camera camera, bool enabled)
        {
            try
            {
                ObjectiveGlintRuntime.Tick(camera, enabled);
            }
            catch (Exception e)
            {
                LogGlintFailure(e);
            }
        }

        private static void TickFirstSightOutline(Camera camera, bool enabled)
        {
            try
            {
                ObjectiveHintOutlines.ClearUnlessShowingOn(ObjectiveOutlineOwner.FirstSight, camera, enabled);
            }
            catch (Exception e)
            {
                LogFirstSightOutlineFailure(e);
            }
        }

        private static void TryShowGlint(Component target, Camera camera)
        {
            try
            {
                ObjectiveGlintRuntime.TryShow(target, camera, IsPityBlinkActiveForTarget(target));
            }
            catch (Exception e)
            {
                LogGlintFailure(e);
            }
        }

        private static void LogGlintFailure(Exception e)
        {
            if (_glintFailureLogged)
                return;
            _glintFailureLogged = true;
            ContractsBootstrap.Log?.LogWarning($"[MoonContracts] Objective glint failed: {e}");
        }

        private static void LogFirstSightOutlineFailure(Exception e)
        {
            if (_firstSightOutlineFailureLogged)
                return;
            _firstSightOutlineFailureLogged = true;
            ContractsBootstrap.Log?.LogWarning($"[MoonContracts] First-sight outline failed: {e}");
        }

        /// <summary>Round reset, a replaced player or camera, disabled hints: the window closes and its
        /// outline is removed at once.</summary>
        private static void CloseWindow()
        {
            EndWindow();
            ObjectiveHintOutlines.Clear(ObjectiveOutlineOwner.Pity);
        }

        /// <summary>The window ran out, or its objective or a gate ended it: the outline fades.</summary>
        private static void FinishWindow(float now)
        {
            EndWindow();
            ObjectiveHintOutlines.Release(ObjectiveOutlineOwner.Pity, now);
        }

        private static void EndWindow()
        {
            if (_pulseKey != null)
                ContractHudWordPulse.End(_pulseKey);
            _pulseKey = null;
            _windowOpen = false;
            _windowOpenedAt = 0f;
            _windowCamera = null;
            WindowTargets.Clear();
            WindowPositions.Clear();
            ObjectiveHintChevronHud.HideImmediate();
        }
    }
}
