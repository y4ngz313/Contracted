using System;

namespace Y4NGZCompany.Contracts._Shared
{
    internal readonly struct ContractLocateStamp : IEquatable<ContractLocateStamp>
    {
        internal readonly int RoundSeed;
        internal readonly int LevelId;
        internal readonly MoonContractType Contract;

        internal ContractLocateStamp(int roundSeed, int levelId, MoonContractType contract)
        {
            RoundSeed = roundSeed;
            LevelId = levelId;
            Contract = contract;
        }

        internal bool IsValid => Contract != MoonContractType.None && LevelId >= 0;

        public bool Equals(ContractLocateStamp other)
        {
            return RoundSeed == other.RoundSeed
                && LevelId == other.LevelId
                && Contract == other.Contract;
        }

        public override bool Equals(object obj) => obj is ContractLocateStamp other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = RoundSeed;
                hash = (hash * 397) ^ LevelId;
                hash = (hash * 397) ^ (int)Contract;
                return hash;
            }
        }
    }

    /// <summary>
    /// #2226 D3 (revising #1197): Unity-free rules for objective locate latching (frustum + unobstructed
    /// LOS or direct scan/interaction, never blind 3D distance through walls/floors), crew-wide bitmask
    /// sync, and the recurring <c>[Objective Hints]</c> defaults (90 s initial, 40 s repeat, 8 s hold).
    /// Linked directly by <c>ContractHudPresentationRegression</c>.
    /// </summary>
    internal static class ContractObjectiveLocateRules
    {
        internal const float DefaultSightRangeMeters = 28f;
        internal const int MaxLocateSlots = 32;
        internal const float ClientReportResendSeconds = 1.0f;

        internal const float DefaultHintDelaySeconds = 90f;
        internal const float DefaultHintBlinkSeconds = 8f;
        internal const float DefaultHintRepeatSeconds = 40f;

        /// <summary>
        /// True when an unlocated objective target may latch located on this peer:
        /// either (b) direct scan / interaction / objective progress, OR (a) alive controlled player
        /// inside the facility with gameplay camera, within sight range, inside camera frustum, and
        /// unobstructed <c>Physics.Linecast</c> line-of-sight. Standing close behind a solid wall or on
        /// another floor never latches.
        /// </summary>
        internal static bool QualifiesLocate(
            bool directScanOrInteraction,
            bool playerAliveAndControlled,
            bool playerInsideFactory,
            bool hasGameplayCamera,
            float sqrDistanceToTarget,
            float maxSightRangeMeters,
            bool insideCameraFrustum,
            bool unobstructedLineOfSight)
        {
            if (directScanOrInteraction)
                return true;

            if (!playerAliveAndControlled || !playerInsideFactory || !hasGameplayCamera)
                return false;

            if (float.IsNaN(sqrDistanceToTarget) || float.IsInfinity(sqrDistanceToTarget) || sqrDistanceToTarget < 0f)
                return false;

            if (float.IsNaN(maxSightRangeMeters) || float.IsInfinity(maxSightRangeMeters) || maxSightRangeMeters <= 0f)
                return false;

            if (sqrDistanceToTarget > maxSightRangeMeters * maxSightRangeMeters)
                return false;

            return insideCameraFrustum && unobstructedLineOfSight;
        }

        internal static bool IsValidSlot(int slot) => slot >= 0 && slot < MaxLocateSlots;

        internal static uint SlotBit(int slot) => IsValidSlot(slot) ? (1u << slot) : 0u;

        internal static bool IsSlotLocated(uint locatedMask, int slot)
            => IsValidSlot(slot) && (locatedMask & (1u << slot)) != 0u;

        internal static bool MatchesRound(in ContractLocateStamp incoming, in ContractLocateStamp active)
            => active.IsValid && incoming.Equals(active);

        internal static bool TryMergeLocateMask(
            in ContractLocateStamp active,
            in ContractLocateStamp incoming,
            uint currentMask,
            uint incomingMask,
            out uint mergedMask)
        {
            if (!MatchesRound(in incoming, in active) || incomingMask == 0u)
            {
                mergedMask = currentMask;
                return false;
            }

            mergedMask = currentMask | incomingMask;
            return mergedMask != currentMask;
        }

        /// <summary>
        /// Selects <paramref name="collidersAndRoomMaskAndDefault"/> first so closed Default-layer doors block
        /// through-door locate, falling back to <paramref name="collidersAndRoomMask"/> and then
        /// <paramref name="fallbackMask"/> when synthetic fixtures leave the masks at 0.
        /// </summary>
        internal static int ResolveLinecastMask(int collidersAndRoomMaskAndDefault, int collidersAndRoomMask, int fallbackMask)
        {
            if (collidersAndRoomMaskAndDefault != 0)
                return collidersAndRoomMaskAndDefault;
            if (collidersAndRoomMask != 0)
                return collidersAndRoomMask;
            return fallbackMask;
        }

        /// <summary>
        /// Reconciles a client's optimistic/pending locate masks against an authoritative host snapshot for the
        /// active round: clears both confirmed bits and any already-sent bits that the host rejected/ignored so
        /// a mismatched slot never resends 1/s, while retaining newly queued bits that have not been sent yet.
        /// </summary>
        internal static void ReconcileClientSnapshot(
            uint hostMask,
            ref uint crewLocatedMask,
            ref uint pendingClientMask,
            ref uint lastSentClientMask)
        {
            uint acknowledgedOrRejected = hostMask | lastSentClientMask;
            pendingClientMask &= ~acknowledgedOrRejected;
            lastSentClientMask &= ~acknowledgedOrRejected;
            crewLocatedMask = hostMask | pendingClientMask;
        }

        internal static bool SupportsCrewLocateContract(MoonContractType contract)
        {
            switch (contract)
            {
                case MoonContractType.WasteDisposal:
                case MoonContractType.PestControl:
                case MoonContractType.BlackoutAudit:
                case MoonContractType.LguDataRetrieval:
                case MoonContractType.LguExtermination:
                case MoonContractType.LguExtraction:
                case MoonContractType.LguExorcism:
                case MoonContractType.LguDefusal:
                case MoonContractType.ShadowRaid:
                case MoonContractType.Survey:
                    return true;
                default:
                    return false;
            }
        }
    }
}
