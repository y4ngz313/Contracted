using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>One room tile's measured shape, as the trap probe scores it.</summary>
    internal readonly struct PestControlTileFit
    {
        internal readonly string TileName;

        /// <summary>Side of the largest clear square in metres, before the rig clamp. 0 means the tile holds no square.</summary>
        internal readonly float SquareSideMeters;

        /// <summary>Fraction of the one-cell ring around the square that is clear (0-1).</summary>
        internal readonly float BorderClearFraction;

        /// <summary>True when the square is walled in on an opposite pair of sides.</summary>
        internal readonly bool PlugsOppositeWalls;

        internal readonly float MedianCeilingMeters;

        /// <summary>Clear cells over in-tile cells (0-1).</summary>
        internal readonly float ClearFraction;

        /// <summary>Tile bounds long-axis over short-axis.</summary>
        internal readonly float AspectRatio;

        /// <summary>NavMesh path distance from the nearest interior entrance (main door or fire exit).</summary>
        internal readonly float EntranceDistanceMeters;

        /// <summary>XZ distance to the nearest fixture claim. +Infinity or negative means no claim.</summary>
        internal readonly float NearestFixtureMeters;

        internal PestControlTileFit(
            string tileName,
            float squareSideMeters,
            float borderClearFraction = 0f,
            bool plugsOppositeWalls = false,
            float medianCeilingMeters = 0f,
            float clearFraction = 0f,
            float aspectRatio = 1f,
            float entranceDistanceMeters = 0f,
            float nearestFixtureMeters = float.PositiveInfinity)
        {
            TileName = tileName;
            SquareSideMeters = squareSideMeters;
            BorderClearFraction = borderClearFraction;
            PlugsOppositeWalls = plugsOppositeWalls;
            MedianCeilingMeters = medianCeilingMeters;
            ClearFraction = clearFraction;
            AspectRatio = aspectRatio;
            EntranceDistanceMeters = entranceDistanceMeters;
            NearestFixtureMeters = nearestFixtureMeters;
        }
    }

    /// <summary>What the scan order needs to know about a candidate tile before it is scanned.</summary>
    internal readonly struct PestControlScanCandidate
    {
        internal readonly string TileName;
        internal readonly float AreaSquareMeters;
        internal readonly float EntranceDistanceMeters;

        /// <summary>Caller's own handle (its candidate list index) so the sorted order maps back.</summary>
        internal readonly int Key;

        internal PestControlScanCandidate(string tileName, float areaSquareMeters, float entranceDistanceMeters, int key)
        {
            TileName = tileName;
            AreaSquareMeters = areaSquareMeters;
            EntranceDistanceMeters = entranceDistanceMeters;
            Key = key;
        }
    }

    /// <summary>
    /// Pure scoring and ordering rules of the Pest Control trap probe (#1702). No Unity types, so
    /// the regression project links this file and exercises the same formula the placer runs.
    /// There is no minimum entrance distance: every qualifying room tile competes, and distance
    /// from the entrances is only a small bonus.
    /// </summary>
    internal static class PestControlPlacementMath
    {
        /// <summary>Smallest square the rig fits in. Anything below is best-effort only.</summary>
        internal const float MinFootprintMeters = 3.0f;

        /// <summary>The rig never grows past this; a larger clear square scores as this side.</summary>
        internal const float MaxFootprintMeters = 6.0f;

        /// <summary>Tiles scanned per probe. Fixed so the frame budget stays what it was.</summary>
        internal const int MaxTilesScanned = 24;

        /// <summary>
        /// The shared clearance grid's cell size, mirrored because that type is not linkable
        /// here. The placer fails to compile if the two ever disagree.
        /// </summary>
        internal const float GridCellMeters = 0.5f;

        /// <summary>
        /// Engine A's fixture-separation radius, mirrored because the Core constant is not
        /// linkable here. The placer fails to compile if the two ever disagree.
        /// </summary>
        internal const float FixtureSeparationMeters = 25f;

        /// <summary>
        /// #1702 S16. Ranked sites the production resolver checks and finalises before it gives up
        /// and the contract falls back to Salvage. Each try costs a cage-volume overlap, the lever
        /// ladder on up to four sides and a NavMesh path per side that resolves, in a frame of its own.
        /// </summary>
        internal const int MaxSiteCandidates = 8;

        // --- tile scoring weights -------------------------------------------------
        // First-fit picked the nearest tile that merely cleared MIN_FOOTPRINT, which in practice
        // was a hallway-like transition tile the trap then plugged wall-to-wall. Every qualifying
        // tile is scanned and scored, and the best total wins.
        internal const float ScoreSquareSideWeight = 10.0f;
        internal const float ScoreBorderClearWeight = 12.0f;
        internal const float ScorePlugPenalty = 9.0f;
        internal const float ScoreCeilingWeight = 2.2f;
        internal const float ScoreOpennessWeight = 14.0f;
        internal const float ScoreAspectPenaltyWeight = 16.0f;

        /// <summary>
        /// Far-preference: a small bonus per metre of entrance path distance, saturating at
        /// <see cref="EntranceDistanceCapMeters"/>. It is deliberately tiny. The whole term tops
        /// out at 0.05 * 80 = 4.0, which is less than one grid cell of square side
        /// (<see cref="ScoreSquareSideWeight"/> * <see cref="GridCellMeters"/> = 5.0), so fit
        /// always dominates distance and a near room that fits best still wins.
        /// </summary>
        internal const float EntranceDistanceWeightPerMeter = 0.05f;

        /// <summary>Distance beyond which the far-preference bonus stops growing.</summary>
        internal const float EntranceDistanceCapMeters = 80f;

        /// <summary>
        /// Engine A's fixture-separation rule expressed in this probe's own vocabulary: a
        /// qualifying square whose center sits inside the shared separation radius of an
        /// existing registry claim (mainframe, stash, incinerator) is demoted per meter of
        /// shortfall, never vetoed. At the 25 m radius a square on top of a fixture loses ~37,
        /// less than the max square-side term but enough to lose to any comparable uncrowded square.
        /// </summary>
        internal const float ScoreFixtureCrowdingWeight = 1.5f;

        /// <summary>Tile bounds ratio above which the tile reads as a corridor rather than a room.</summary>
        internal const float HallwayAspectThreshold = 2.2f;

        internal static bool MeetsMinimum(float squareSideMeters)
        {
            return squareSideMeters >= MinFootprintMeters;
        }

        /// <summary>The far-preference bonus. A non-finite or negative distance earns nothing.</summary>
        internal static float EntranceScore(float entranceDistanceMeters)
        {
            if (float.IsNaN(entranceDistanceMeters) || float.IsInfinity(entranceDistanceMeters) || entranceDistanceMeters <= 0f)
                return 0f;

            return EntranceDistanceWeightPerMeter * Math.Min(entranceDistanceMeters, EntranceDistanceCapMeters);
        }

        /// <summary>Every score term except the entrance bonus.</summary>
        internal static float FitScore(in PestControlTileFit fit)
        {
            float side = Math.Min(fit.SquareSideMeters, MaxFootprintMeters);
            float total = ScoreSquareSideWeight * side
                          + ScoreBorderClearWeight * fit.BorderClearFraction
                          + ScoreCeilingWeight * fit.MedianCeilingMeters
                          + ScoreOpennessWeight * fit.ClearFraction;

            if (fit.PlugsOppositeWalls)
                total -= ScorePlugPenalty;

            if (fit.AspectRatio > HallwayAspectThreshold)
                total -= ScoreAspectPenaltyWeight * (fit.AspectRatio - HallwayAspectThreshold);

            // Written so NaN, negative and +Infinity all read as "no claim nearby".
            float nearest = fit.NearestFixtureMeters;
            if (nearest >= 0f && nearest < FixtureSeparationMeters)
                total -= ScoreFixtureCrowdingWeight * (FixtureSeparationMeters - nearest);

            return total;
        }

        internal static float Total(in PestControlTileFit fit)
        {
            return FitScore(in fit) + EntranceScore(fit.EntranceDistanceMeters);
        }

        /// <summary>
        /// Index of the qualifying fit with the highest total; ties go to the tile name that
        /// sorts first (ordinal). -1 when nothing meets the minimum. A fit with no square
        /// never wins, however well the rest of its terms score.
        /// </summary>
        internal static int SelectWinner(IReadOnlyList<PestControlTileFit> fits)
        {
            int winner = -1;
            float best = 0f;
            if (fits == null)
                return winner;

            for (int i = 0; i < fits.Count; i++)
            {
                PestControlTileFit fit = fits[i];
                if (!MeetsMinimum(fit.SquareSideMeters))
                    continue;

                float total = Total(in fit);
                if (winner < 0
                    || total > best
                    || total == best && string.CompareOrdinal(fit.TileName ?? string.Empty, fits[winner].TileName ?? string.Empty) < 0)
                {
                    winner = i;
                    best = total;
                }
            }

            return winner;
        }

        /// <summary>
        /// Orders candidates so the scan budget is spent on the biggest rooms first: area
        /// descending, then entrance distance ascending, then name. Distance never decides
        /// whether a room is scanned, so a far large room is reached before a near small one.
        /// </summary>
        internal static void OrderForScan(List<PestControlScanCandidate> candidates)
        {
            candidates?.Sort(CompareForScan);
        }

        private static int CompareForScan(PestControlScanCandidate a, PestControlScanCandidate b)
        {
            int byArea = b.AreaSquareMeters.CompareTo(a.AreaSquareMeters);
            if (byArea != 0)
                return byArea;

            int byDistance = a.EntranceDistanceMeters.CompareTo(b.EntranceDistanceMeters);
            if (byDistance != 0)
                return byDistance;

            return string.CompareOrdinal(a.TileName ?? string.Empty, b.TileName ?? string.Empty);
        }
    }
}
