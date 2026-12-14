using UnityEngine;
using Y4NGZCompany.Contracts._Shared;

namespace Y4NGZCompany.Contracts.ShadowRaid
{
    // Pre-rendered from the authored models; cached sprites need no runtime camera or bundle.
    internal static class ShadowRaidItemIcons
    {
        private static Sprite _drill;
        private static Sprite _drive;
        internal static Sprite Drill => _drill != null ? _drill : (_drill = Load("ShadowRaidDrill"));
        internal static Sprite HardDrive => _drive != null ? _drive : (_drive = Load("BlacksiteHardDrive"));

        private static Sprite Load(string name) =>
            EmbeddedSprites.Load("ShadowRaidIcons." + name + ".png", name + "Icon", FilterMode.Bilinear);
    }
}
