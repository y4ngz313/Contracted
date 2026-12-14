namespace Y4NGZCompany.Contracts.Survey
{
    /// <summary>What a survey beacon guides toward.</summary>
    internal enum SurveyGuide
    {
        /// <summary>No target: the arrow is off and the ring breathes.</summary>
        None,
        /// <summary>The exterior main entrance, while the beacon is outside.</summary>
        Entrance,
        /// <summary>The site the beacon holds, else the nearest open site while the beacon is inside.</summary>
        Site,
    }

    /// <summary>
    /// The survey beacon's guidance decision, read from the beacon's placed state and vanilla's
    /// per-item inside flag, and where a client's copy takes that flag from instead of vanilla. Pure,
    /// so a test can run it without the game.
    /// </summary>
    internal static class SurveyGuidanceRule
    {
        /// <summary>A grounded beacon shows the site arrow out to this multiple of the site radius.</summary>
        private const float GroundedSiteArrowRadiusScale = 1.35f;

        internal const float FloorTolerance = 1.25f;
        internal const float MinRadius = 3f;
        internal const float MaxRadius = 9f;
        internal const float SelectionBias = 2f;
        internal const float ScanWindowSeconds = 15f;
        internal const int MaxEmptyPasses = 3;

        internal static bool WithinSite(float horizontal, float height, float radius) =>
            horizontal <= radius && System.Math.Abs(height) <= FloorTolerance;

        internal static bool Separate(float horizontal, float height, float sumOfRadii) =>
            System.Math.Abs(height) > 2f * FloorTolerance || horizontal > sumOfRadii;

        internal static bool ValidSite(float x, float y, float z, float radius) =>
            Finite(x) && Finite(y) && Finite(z) && radius >= MinRadius && radius <= MaxRadius;

        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool CanClaim(bool host, bool open, bool grounded, int armedSite, int currentSite,
            float elapsed) => host && open && armedSite >= 0 && armedSite == currentSite
                && ShouldCompleteArming(grounded, true, elapsed);

        internal static bool ScanExpired(int emptyPasses, float elapsed) =>
            emptyPasses >= MaxEmptyPasses || elapsed >= ScanWindowSeconds;


        /// <summary>
        /// A placed beacon keeps its own site. Outside, the beacon guides to the main entrance, also
        /// after every site is planted, and never to a site. Inside, it guides to an open site.
        /// </summary>
        internal static SurveyGuide Choose(bool placed, bool inFactory, bool entranceKnown, bool openSiteAvailable)
        {
            if (placed)
                return SurveyGuide.Site;
            if (!inFactory)
                return entranceKnown ? SurveyGuide.Entrance : SurveyGuide.None;
            return openSiteAvailable ? SurveyGuide.Site : SurveyGuide.None;
        }

        /// <summary>
        /// The entrance arrow shows at any distance, held or grounded. The site arrow shows while
        /// anyone holds the beacon, or on the floor near the site.
        /// </summary>
        internal static bool ShowArrow(SurveyGuide guide, bool anyHeld, float flatDistance, float radius)
        {
            switch (guide)
            {
                case SurveyGuide.Entrance:
                    return true;
                case SurveyGuide.Site:
                    return anyHeld || flatDistance <= radius * GroundedSiteArrowRadiusScale;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The inside flag a beacon copy this peer met on joining takes, once this peer's survey sites
        /// exist. Vanilla gives that copy none: it keeps the prefab's outside, and vanilla's sync of a
        /// copy already in a player's hands runs no grab. The holder's own flag cannot stand in, since
        /// a joiner learns a remote player's flag only when that player next uses an entrance. So the
        /// flag is where the beacon is: a carried copy is where its carrier holds it, else where it lies.
        /// </summary>
        internal static bool JoinedCopyInFactory(bool carried, bool carrierInside, bool liesInside)
        {
            return carried ? carrierInside : liesInside;
        }

        /// <summary>
        /// Grace window a dropped beacon rests in an open site before locking permanently, so an
        /// accidental drop can be picked back up without burning the beacon.
        /// </summary>
        internal const float ArmingGraceSeconds = 1.0f;

        /// <summary>
        /// Whether a beacon resting in a survey site has finished its arming grace window and should
        /// permanently deploy.
        /// </summary>
        internal static bool ShouldCompleteArming(bool atRest, bool inTargetSite, float elapsedAtRestSeconds)
        {
            return atRest && inTargetSite && elapsedAtRestSeconds >= ArmingGraceSeconds;
        }

        /// <summary>
        /// Whether a beacon another player grabs takes its inside flag from where that player holds it,
        /// rather than vanilla's copy of the grabber's own flag. Only a client: the host knows every
        /// player's flag, a joiner never learns it for a player already indoors. Never the grabber's own
        /// peer, whose flag is its own. Only once this peer's survey sites, and so its dungeon, exist.
        /// </summary>
        internal static bool RemoteGrabTakesWhereItIs(bool isServer, bool grabberIsLocal, bool sitesReady)
        {
            return !isServer && !grabberIsLocal && sitesReady;
        }
    }
}
