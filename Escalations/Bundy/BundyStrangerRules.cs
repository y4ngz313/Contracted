namespace Y4NGZCompany.Escalations.Bundy
{
    // #2194: pure presentation rules, Unity-free so the headless fixture compiles them.
    internal static class BundyStrangerRules
    {
        // The vanilla-friendly Stranger is what a player gets when they ask for it, and also when
        // the realistic body is not installed: there is then nothing else to show or to voice.
        // The saved setting is never rewritten, so "off" works again once the body is installed.
        internal static bool VanillaFriendlyEffective(bool configured, bool realisticBodyAvailable) =>
            configured || !realisticBodyAvailable;

        // True when a saved "off" cannot be honoured on this machine.
        internal static bool SavedChoiceOverridden(bool configured, bool realisticBodyAvailable) =>
            !configured && !realisticBodyAvailable;
    }
}
