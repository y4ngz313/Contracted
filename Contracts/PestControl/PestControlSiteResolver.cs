using System;
using System.Collections;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>#1702 S16. The check a candidate trap site failed, in the order the checks run.</summary>
    internal enum PestControlSiteStage
    {
        /// <summary>The candidate could not be loaded; an authored pose failed its footprint validation.</summary>
        Pose,

        /// <summary>The finished cage volume holds facility geometry.</summary>
        Volume,

        /// <summary>No side gives the lever floor, a clear operator stand and a path from the entrance.</summary>
        Lever,

        /// <summary>The lever pose, the lamp ring or the compound volume could not be finalized.</summary>
        Accessories,

        /// <summary>The compound claim was refused.</summary>
        Reservation
    }

    /// <summary>
    /// #1702 S16. Candidates and checks for <see cref="PestControlSiteResolver"/>. Production adapts
    /// the placer's authored poses, probe and physics checks; the headless regression drives a fake,
    /// so the decision is tested without Unity.
    /// </summary>
    internal interface IPestControlSiteSource<TSite> where TSite : class
    {
        /// <summary>Authored poses, tried in order before the probe runs.</summary>
        int AuthoredCount { get; }

        /// <summary>Ranks the procedural sites. Run once, and only when no authored pose was accepted; may yield frames.</summary>
        IEnumerator ScanRanked();

        /// <summary>Ranked sites, best first. Read after <see cref="ScanRanked"/> has finished.</summary>
        int RankedCount { get; }

        /// <summary>
        /// Makes the candidate current, with nothing an earlier candidate left behind. False rejects it
        /// at <see cref="PestControlSiteStage.Pose"/>; <paramref name="site"/> may still describe it for
        /// the rejection.
        /// </summary>
        bool TryLoad(bool authored, int index, out TSite site, out string failure);

        bool CheckVolume(TSite site, out string failure);

        /// <summary>May turn the site's yaw and set its lever pose.</summary>
        bool CheckLever(TSite site, out string failure);

        bool FinalizeAccessories(TSite site, out string failure);

        /// <summary>Claims the site's compound volume; asked only when the caller wants a reserved site.</summary>
        bool Reserve(TSite site, out string failure);

        /// <summary>
        /// Candidate <paramref name="index"/> of <paramref name="count"/> failed at
        /// <paramref name="stage"/>. <paramref name="site"/> is null when the load produced none.
        /// </summary>
        void Rejected(TSite site, bool authored, int index, int count, PestControlSiteStage stage, string failure);
    }

    /// <summary>
    /// #1702 S16. Decides the Pest Control trap site and what the contract does with it. No Unity
    /// types, so the regression project links this file and runs the same decision the host runs.
    /// </summary>
    internal static class PestControlSiteResolver
    {
        internal const string NoSiteReason = "no fully valid authored or procedural trap site was available";
        internal const string SpawnFailedReason = "the network trap prefab could not be spawned";

        /// <summary>
        /// Authored poses in order, then (only when none is accepted) the ranked scan and its first
        /// <paramref name="maxRanked"/> sites. Each candidate is loaded, then checked for its volume,
        /// its lever side, its accessories and, when <paramref name="reserve"/> is set, its claim; the
        /// first that passes every check is handed to <paramref name="done"/> with its source and
        /// index, and nothing after it is asked. When none passes, <paramref name="done"/> gets null.
        /// A rejected candidate ends the frame, so no frame validates more than one candidate.
        /// </summary>
        internal static IEnumerator Resolve<TSite>(
            IPestControlSiteSource<TSite> source,
            int maxRanked,
            bool reserve,
            Action<TSite, bool, int> done)
            where TSite : class
        {
            int authoredCount = source.AuthoredCount;
            for (int i = 0; i < authoredCount; i++)
            {
                TSite authored = TryAccept(source, true, i, authoredCount, reserve);
                if (authored != null)
                {
                    done?.Invoke(authored, true, i);
                    yield break;
                }

                yield return null;
            }

            IEnumerator scan = source.ScanRanked();
            while (scan.MoveNext())
                yield return scan.Current;

            int rankedCount = source.RankedCount;
            int limit = Math.Min(rankedCount, maxRanked);
            for (int i = 0; i < limit; i++)
            {
                TSite ranked = TryAccept(source, false, i, rankedCount, reserve);
                if (ranked != null)
                {
                    done?.Invoke(ranked, false, i);
                    yield break;
                }

                if (i + 1 < limit)
                    yield return null;
            }

            done?.Invoke(null, false, -1);
        }

        /// <summary>
        /// The contract's step after a resolution. No site withdraws the contract to Salvage with
        /// <see cref="NoSiteReason"/> and spawns nothing; a site whose spawn fails withdraws it with
        /// <see cref="SpawnFailedReason"/>. True only when the trap was spawned.
        /// </summary>
        internal static bool CompleteRound<TSite>(
            TSite resolved,
            Func<TSite, bool> trySpawn,
            Action<string> fallbackToSalvage)
            where TSite : class
        {
            if (resolved == null)
            {
                fallbackToSalvage?.Invoke(NoSiteReason);
                return false;
            }

            if (trySpawn != null && trySpawn(resolved))
                return true;

            fallbackToSalvage?.Invoke(SpawnFailedReason);
            return false;
        }

        /// <summary>One candidate through every check in order: the site when all pass, else null once the failed stage is reported.</summary>
        private static TSite TryAccept<TSite>(
            IPestControlSiteSource<TSite> source,
            bool authored,
            int index,
            int count,
            bool reserve)
            where TSite : class
        {
            PestControlSiteStage stage;
            if (!source.TryLoad(authored, index, out TSite site, out string failure) || site == null)
                stage = PestControlSiteStage.Pose;
            else if (!source.CheckVolume(site, out failure))
                stage = PestControlSiteStage.Volume;
            else if (!source.CheckLever(site, out failure))
                stage = PestControlSiteStage.Lever;
            else if (!source.FinalizeAccessories(site, out failure))
                stage = PestControlSiteStage.Accessories;
            else if (reserve && !source.Reserve(site, out failure))
                stage = PestControlSiteStage.Reservation;
            else
                return site;

            source.Rejected(site, authored, index, count, stage, failure);
            return null;
        }
    }
}
