namespace Y4NGZCompany.Contracts.Whistleblower
{
    // #1702 V6: the addresses in y4ngz-whistleblower.bundle (docs/assets/40-whistleblower-vanilla-rig.md).
    // The prefab is the vanilla player rig at 1/1.576 of player size with the humanoid Animator on its root;
    // every clip below is a humanoid Mecanim clip baked against that prefab's WhistleblowerVanillaAvatar.
    internal static class WhistleblowerVanillaRigAssets
    {
        internal const string Prefab = "WhistleblowerVanillaRig";
        internal const string AvatarName = "WhistleblowerVanillaAvatar";

        // Custom clips authored on the vanilla rig.
        internal const string PunchLeft = "WhistleblowerVanilla_PunchLeft";
        internal const string PunchRight = "WhistleblowerVanilla_PunchRight";
        internal const string Evade = "WhistleblowerVanilla_Evade";
        internal const string Stumble = "WhistleblowerVanilla_Stumble";
        internal const string CrawlBackward = "WhistleblowerVanilla_CrawlBackward";
        internal const string GetUp = "WhistleblowerVanilla_GetUp";
        internal const string CombatIdle = "WhistleblowerVanilla_CombatIdle";

        // Vanilla player clips (the Masked death for Die) baked onto the avatar.
        internal const string Idle = "WhistleblowerVanilla_Idle1";
        internal const string Walk = "WhistleblowerVanilla_Walk";
        internal const string Sprint = "WhistleblowerVanilla_Sprint";
        internal const string Hurt = "WhistleblowerVanilla_Hurt1";
        internal const string Die = "WhistleblowerVanilla_Die";
    }
}
