using System;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    /// <summary>#1788 R5: the two owners of Blacksite's peer-local first-use preparation.</summary>
    internal enum BlacksitePreparationOwner
    {
        /// <summary>BlacksiteAudioPolicy: the hosted-weapon bridge probe and each hosted shot's load, measure and scale.</summary>
        Audio,

        /// <summary>BlacksiteRuntimePrewarm: the ship's shader staging, the controller's events, the voice clips, method compilation.</summary>
        Prewarm,
    }

    /// <summary>#1788 R5: one indivisible preparation unit. Each kind is priced on its own measured cost.</summary>
    internal enum BlacksitePreparationUnit
    {
        None = -1,
        AudioProbe,
        AudioLoad,
        AudioMeasure,
        AudioScale,
        ShipCollect,
        ShipWarm,
        Controller,
        VoiceClip,
        Compile,
    }

    /// <summary>#1788 R5: an owner's queue of units, as <see cref="BlacksitePreparationLane.Advance"/> drives it.</summary>
    internal interface IBlacksitePreparationWork
    {
        /// <summary>The kind of the unit that would run now, or None when nothing can run this frame.</summary>
        BlacksitePreparationUnit NextUnit();

        /// <summary>Runs the unit <see cref="NextUnit"/> just named and returns its measured milliseconds.</summary>
        double RunNextUnit();
    }

    /// <summary>
    /// #1788 R5: the frame lane Blacksite's first-use preparation runs in. Live evidence: one
    /// MoonEscalationState.UpdateRuntime pass of 59.97 ms was Blacksite.AudioPreparation 28.24 ms (the
    /// bridge probe and one hosted clip's normalisation) plus Blacksite.Prewarm.ShipMaterials 27.51 ms
    /// (one WarmUp of 18 variants), both in one frame, both on frames the shared budget had admitted.
    ///
    /// The rules, all here so the regression suite drives the real ones:
    /// 1. One owner per frame: the owner whose unit opens a frame holds it to the end, and the other
    ///    owner runs nothing in it, claim or not. With both owners asking, frames alternate between them.
    /// 2. A frame's first unit is admitted through <see cref="ContractFrameDeferral"/> against the
    ///    shared <see cref="ContractRuntimeFrameBudget"/>: deferred on a spent frame, never starved.
    /// 3. A later unit in the same frame is admitted only when its kind's last measured cost (the
    ///    decayed maximum BlacksiteLandingSearch prices its legs with) fits in what the frame's
    ///    <see cref="SliceMilliseconds"/> and the shared budget have left; a kind never measured waits
    ///    for the next frame's first unit.
    /// 4. Every unit charges the shared budget with its measured milliseconds the moment it ends, so
    ///    the steps after it in the same frame see it; <see cref="UnchargedPassMilliseconds"/> keeps
    ///    the enclosing pass from charging those milliseconds a second time.
    /// 5. A claim (the spawned ship's call) is never deferred: in a frame no unit has run in yet it
    ///    runs its first unit whatever the budget holds. In a frame its own owner already ran units in,
    ///    the frame has advanced, and a claim adds units only on rule 3's measured admission; in a frame
    ///    the other owner opened (rule 1) it runs nothing. Either way it is recorded and keeps the
    ///    other owner out of the next frame, so claims made on consecutive frames advance every one of
    ///    them after the first.
    /// 6. No unclaimed unit opens a frame through the HoldThrough boundary. MoonContractRuntimePatch
    ///    holds the landed edge through its contract transition at landed + 2 (#716/A4), so the
    ///    bridge probe, hosted clip decode and ship staging start after vanilla's landing burst.
    ///    These refusals do not spend the deferral escape.
    ///
    /// Pure BCL, free of UnityEngine; single-threaded on the Unity main thread.
    /// </summary>
    internal sealed class BlacksitePreparationLane
    {
        /// <summary>What a frame's units may spend together; the first unit of a frame always runs whole, so a dearer unit owns its frame alone.</summary>
        internal const double SliceMilliseconds = 1.5;

        /// <summary>Per unit run, a kind's price falls to this fraction of its last price unless the unit cost more.</summary>
        internal const double CostDecay = 0.8;

        internal static readonly BlacksitePreparationLane Shared = new BlacksitePreparationLane(ContractRuntimeFrameBudget.Shared);

        private const int NoFrame = int.MinValue;
        private const int UnitKinds = (int)BlacksitePreparationUnit.Compile + 1;

        private readonly ContractRuntimeFrameBudget _budget;
        private readonly ContractFrameDeferral _deferral = new ContractFrameDeferral();
        private readonly double[] _cost = new double[UnitKinds];
        private readonly bool[] _priced = new bool[UnitKinds];
        private readonly int[] _asked = { NoFrame, NoFrame };
        private readonly int[] _claimed = { NoFrame, NoFrame };
        private int _frame = NoFrame;
        private int _heldThrough = NoFrame;
        private BlacksitePreparationOwner _owner;
        private double _frameSpent;

        internal BlacksitePreparationLane(ContractRuntimeFrameBudget budget)
        {
            _budget = budget;
        }

        /// <summary>Every millisecond this lane's units have charged to the budget, ever; a pass reads it before and after.</summary>
        internal double ChargedMilliseconds { get; private set; }

        /// <summary>Distinct frames the lane has been refused since a frame was last admitted.</summary>
        internal int DeferredFrames => _deferral.DeferredFrames;

        /// <summary>The owner holding <paramref name="frame"/>, or null when no unit ran in it.</summary>
        internal BlacksitePreparationOwner? FrameOwner(int frame)
            => frame == _frame ? _owner : (BlacksitePreparationOwner?)null;

        /// <summary>Holds unclaimed first units through this frame without shortening an existing hold.</summary>
        internal void HoldThrough(int lastHeldFrame) => _heldThrough = Math.Max(_heldThrough, lastHeldFrame);

        /// <summary>
        /// Runs <paramref name="work"/>'s units for <paramref name="owner"/> in <paramref name="frame"/>:
        /// the first one when the lane admits it (or always, for a <paramref name="claim"/>), then each
        /// next one while it is admitted. Each unit is charged as it ends. Returns the units run.
        /// </summary>
        internal int Advance(BlacksitePreparationOwner owner, IBlacksitePreparationWork work, int frame, bool claim = false)
        {
            BlacksitePreparationUnit unit = work.NextUnit();
            if (unit == BlacksitePreparationUnit.None)
                return 0;
            if (claim ? !Claim(owner, unit, frame) : !TryAdmit(owner, unit, frame))
                return 0;

            int units = 0;
            do
            {
                Charge(unit, frame, work.RunNextUnit());
                units++;
                unit = work.NextUnit();
            }
            while (unit != BlacksitePreparationUnit.None && TryAdmit(owner, unit, frame));
            return units;
        }

        /// <summary>True = run one <paramref name="unit"/> for <paramref name="owner"/> now, then <see cref="Charge"/> it.</summary>
        internal bool TryAdmit(BlacksitePreparationOwner owner, BlacksitePreparationUnit unit, int frame)
        {
            int self = (int)owner;
            _asked[self] = frame;
            if (frame == _frame)
                return Fits(owner, unit, frame);
            if (frame <= _heldThrough)
                return false;
            if (Yields(self, 1 - self, frame))
                return false;
            if (!_deferral.TryRun(_budget, frame))
                return false;
            Open(owner, frame);
            return true;
        }

        /// <summary>
        /// Rule 5: records <paramref name="owner"/>'s claim on <paramref name="frame"/>. True = run its
        /// next <paramref name="unit"/> now: whatever the budget holds when no unit has run in the frame
        /// yet, on rule 3's measured admission when the owner already ran units in it, and never in a
        /// frame the other owner opened (rule 1). The claim keeps the other owner out of the next frame.
        /// </summary>
        internal bool Claim(BlacksitePreparationOwner owner, BlacksitePreparationUnit unit, int frame)
        {
            int self = (int)owner;
            _asked[self] = _claimed[self] = frame;
            _deferral.Reset();
            if (frame == _frame)
                return Fits(owner, unit, frame);
            Open(owner, frame);
            return true;
        }

        /// <summary>
        /// A unit after the first in a frame (an open frame has run at least one unit): rule 1, the frame
        /// is its opener's; rule 3, the kind's measured cost fits the slice and the shared budget.
        /// </summary>
        private bool Fits(BlacksitePreparationOwner owner, BlacksitePreparationUnit unit, int frame)
        {
            if (owner != _owner)
                return false;
            int kind = (int)unit;
            double cost = _cost[kind];
            return _priced[kind]
                && _frameSpent + cost < SliceMilliseconds
                && _budget.Spent(frame) + cost < ContractRuntimeFrameBudget.FrameBudgetMilliseconds;
        }

        /// <summary>Rule 4: prices <paramref name="unit"/>'s kind and charges its milliseconds to the shared budget now.</summary>
        internal void Charge(BlacksitePreparationUnit unit, int frame, double milliseconds)
        {
            if (milliseconds < 0.0)
                milliseconds = 0.0;
            int kind = (int)unit;
            _cost[kind] = _priced[kind] ? Math.Max(milliseconds, _cost[kind] * CostDecay) : milliseconds;
            _priced[kind] = true;
            if (frame == _frame)
                _frameSpent += milliseconds;
            _budget.Charge(frame, milliseconds);
            ChargedMilliseconds += milliseconds;
        }

        /// <summary>A pass's measured milliseconds less what this lane charged since <paramref name="chargedAtPassStart"/>: the rest the pass still owes the budget.</summary>
        internal double UnchargedPassMilliseconds(double chargedAtPassStart, double passMilliseconds)
            => Math.Max(0.0, passMilliseconds - (ChargedMilliseconds - chargedAtPassStart));

        /// <summary>Round reset: deferral, frame ownership, turns and claims start over; measured prices are kept.</summary>
        internal void ResetRound()
        {
            // Keep the hold: the landed edge is recorded after round reset; a past frame holds nothing.
            _deferral.Reset();
            _frame = NoFrame;
            _frameSpent = 0.0;
            for (int i = 0; i < _asked.Length; i++)
                _asked[i] = _claimed[i] = NoFrame;
        }

        /// <summary>
        /// Rule 1's turn-taking for a frame nobody opened yet. An owner asking now yields when the other
        /// owner claimed within the last frame, or when it held the last opened frame and the other
        /// owner asked within the last frame. Asking every frame while work is pending is what makes
        /// the stamps a pending signal; an owner that stopped asking stops holding the other back
        /// after one frame.
        /// </summary>
        private bool Yields(int self, int other, int frame)
        {
            if (_claimed[other] >= frame - 1)
                return true;
            if (_claimed[self] >= frame - 1)
                return false;
            return _frame != NoFrame && (int)_owner == self && _asked[other] >= frame - 1;
        }

        private void Open(BlacksitePreparationOwner owner, int frame)
        {
            _frame = frame;
            _owner = owner;
            _frameSpent = 0.0;
        }
    }

    /// <summary>#1788 R5: the ship prefab's shader staging, in order.</summary>
    internal enum BlacksiteShipMaterialStage
    {
        /// <summary>Renderers and their materials into one variant collection, a bounded batch per unit.</summary>
        Collect,

        /// <summary>The collection's variants, <see cref="BlacksiteShipMaterialStaging.VariantsPerWarmUnit"/> per unit.</summary>
        Warm,

        /// <summary>Warmed, abandoned after a failure, or nothing to warm.</summary>
        Done,
    }

    /// <summary>
    /// #1788 R5: stage 0 of BlacksiteRuntimePrewarm as a state machine, keyed by the ship prefab's
    /// identity: Collect, then Warm, then Done. A different prefab restarts it from its first unit; a
    /// round reset restarts only an incomplete staging, so a warmed prefab stays warmed. The caller
    /// owns the Unity objects and discards them whenever <see cref="Track"/> or
    /// <see cref="ResetRound"/> reports a restart.
    /// </summary>
    internal sealed class BlacksiteShipMaterialStaging
    {
        /// <summary>A Collect unit stops after the renderer that brings its visited materials to this many.</summary>
        internal const int MaterialsPerCollectUnit = 16;

        /// <summary>The variants one Warm unit asks ShaderVariantCollection.WarmUpProgressively for.</summary>
        internal const int VariantsPerWarmUnit = 1;

        private object _prefab;
        private bool _tracking;
        private int _variants, _warmed, _lastFrame;

        internal BlacksiteShipMaterialStage Stage { get; private set; } = BlacksiteShipMaterialStage.Done;

        /// <summary>Renderers collected so far: the next Collect unit starts here.</summary>
        internal int Cursor { get; private set; }

        internal int Units { get; private set; }
        internal int Frames { get; private set; }
        internal double TotalMilliseconds { get; private set; }
        internal double MaxUnitMilliseconds { get; private set; }

        /// <summary>Follows the loaded prefab (null: none); true when the staging restarted and the caller's partial work must go.</summary>
        internal bool Track(object prefab)
        {
            if (_tracking && ReferenceEquals(prefab, _prefab))
                return false;
            _tracking = true;
            _prefab = prefab;
            Restart(prefab == null ? BlacksiteShipMaterialStage.Done : BlacksiteShipMaterialStage.Collect);
            return true;
        }

        /// <summary>True when <paramref name="prefab"/> is the tracked prefab and its staging is done.</summary>
        internal bool IsDone(object prefab)
            => _tracking && ReferenceEquals(prefab, _prefab) && Stage == BlacksiteShipMaterialStage.Done;

        /// <summary>A Collect unit consumed <paramref name="renderers"/>; the last one moves the staging to Warm, or to Done with no variant.</summary>
        internal void Collected(int renderers, int totalRenderers, int variants)
        {
            if (Stage != BlacksiteShipMaterialStage.Collect)
                return;
            Cursor += renderers;
            if (Cursor < totalRenderers)
                return;
            _variants = variants;
            Stage = variants > 0 ? BlacksiteShipMaterialStage.Warm : BlacksiteShipMaterialStage.Done;
        }

        /// <summary>A Warm unit ran; done when Unity reports the collection warmed or every variant was asked for.</summary>
        internal void Warmed(bool complete)
        {
            if (Stage != BlacksiteShipMaterialStage.Warm)
                return;
            _warmed += VariantsPerWarmUnit;
            if (complete || _warmed >= _variants)
                Stage = BlacksiteShipMaterialStage.Done;
        }

        /// <summary>A unit failed: this prefab is not retried, as the single WarmUp it replaces was not.</summary>
        internal void Abandon()
        {
            if (_tracking)
                Stage = BlacksiteShipMaterialStage.Done;
        }

        internal void RecordUnit(int frame, double milliseconds)
        {
            if (Units == 0 || frame != _lastFrame)
                Frames++;
            _lastFrame = frame;
            Units++;
            TotalMilliseconds += milliseconds;
            if (milliseconds > MaxUnitMilliseconds)
                MaxUnitMilliseconds = milliseconds;
        }

        /// <summary>Round reset: true when an incomplete staging was dropped (it restarts from its first unit); a done one stays done.</summary>
        internal bool ResetRound()
        {
            if (!_tracking || Stage == BlacksiteShipMaterialStage.Done)
                return false;
            _tracking = false;
            _prefab = null;
            Restart(BlacksiteShipMaterialStage.Done);
            return true;
        }

        private void Restart(BlacksiteShipMaterialStage stage)
        {
            Stage = stage;
            Cursor = 0;
            _variants = _warmed = _lastFrame = 0;
            Units = Frames = 0;
            TotalMilliseconds = MaxUnitMilliseconds = 0.0;
        }
    }
}
