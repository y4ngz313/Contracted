using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using UnityEngine;
using Y4NGZCompany.Assets;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Contracts.ObjectiveHints;
using Y4NGZCompany.Contracts.PestControl;
using Y4NGZCompany.Contracts.ShadowRaid;
using Y4NGZCompany.Contracts.WasteDisposal;
using Y4NGZCompany.Contracts.Whistleblower;
using Y4NGZCompany.Escalations.BlacksiteRetrieval;
using Y4NGZCompany.Escalations.Bundy;
using Y4NGZCompany.Escalations.Congregation;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Core
{
    /// <summary>
    /// What Contracted's load receipt reports: the state of every bundle the package ships and the
    /// optional mods it reaches without declaring them as soft dependencies. Every state is read from
    /// a loader's own flag, a file check or a scan of the bundles Unity already holds; nothing is
    /// loaded or registered here.
    /// </summary>
    internal static class ContractedLoadReceipt
    {
        internal const string Tag = "MoonContracts.Receipt";

        private const string PestLeverAnimationBundle = ContractedBundlePaths.PestLeverAnimation;
        private const string BundyVictimAnimationBundle = ContractedBundlePaths.BundyVictimAnimation;
        private const string LguContractsBundle = ContractedBundlePaths.LguContracts;
        private const string BlacksiteShipBundle = ContractedBundlePaths.BlacksiteShip;
        private const string CongregantsBundle = ContractedBundlePaths.Congregants;
        private const string SeraphimBundle = ContractedBundlePaths.Seraphim;

        // The names Unity reports as AssetBundle.name, read from each built file's header with
        // UnityPy (they are not the file names without extension, except by coincidence).
        private const string CongregationPropsInternalName = "y4ngz-congregation-props.bundle";
        private const string PestLeverInternalName = "y4ngzpestleveranimations";
        private const string BundyVictimInternalName = "y4ngz-bundy-victim-finishers";

        /// <summary>Optional mods Contracted reaches by reflection or assembly name without a soft dependency.</summary>
        internal static readonly string[] BridgedGuids =
        {
            "com.y4ngz.upgrades",
            "com.y4ngz.betterarmory",
            "com.y4ngz.interactions",
            "com.y4ngz.company.lethalcctv",
            "com.elitemastereric.coroner",
        };

        /// <summary>
        /// Called once by Core at print time. Missing: the file is in none of the folders its loader
        /// reads. Loaded: the loader holds it. Failed: the file is there and its loader already tried
        /// it without keeping it (the loader logged why). Later: the file is there and its loader has
        /// not tried it yet. Where a loader exposes no attempted flag the row reads Later; those are
        /// y4ngz-congregation-props.bundle and y4ngz-bundy-victim-finishers.animationbundle.
        /// </summary>
        internal static IEnumerable<KeyValuePair<string, BundleState>> Bundles()
        {
            string dir = Path.GetDirectoryName(typeof(ContractedLoadReceipt).Assembly.Location) ?? string.Empty;
            var bundles = new List<KeyValuePair<string, BundleState>>(16);

            // ContractAssetLoader.Load runs at Awake; every row it drives is attempted once it got past lgucontracts.bundle.
            bool loaderPastLgu = ContractAssetLoader.Bundle != null;

            bundles.Add(Row(LguContractsBundle,
                ContractAssetLoader.Bundle != null ? BundleState.Loaded
                : ContractAssetLoader.BundleFileExists ? BundleState.Failed : BundleState.Missing));
            bundles.Add(Row(WhistleblowerVisualAssets.FileName,
                InDir(dir, WhistleblowerVisualAssets.FileName, WhistleblowerVisualAssets.Ready, WhistleblowerVisualAssets.LoadAttempted)));
            bundles.Add(Row(BlacksiteShipBundle,
                InDir(dir, BlacksiteShipBundle, ContractAssetLoader.BlacksiteShipPrefab != null, loaderPastLgu)));
            bundles.Add(Row(CongregantsBundle,
                InDir(dir, CongregantsBundle, ContractAssetLoader.CultistAssetsReady, loaderPastLgu)));
            bundles.Add(Row(SeraphimBundle,
                InDir(dir, SeraphimBundle, ContractAssetLoader.SeraphimAssetsReady, ContractAssetLoader.SeraphimSidecarAttempted)));
            bundles.Add(Row(ShadowRaidSurfaceAssets.BundleName,
                InDir(dir, ShadowRaidSurfaceAssets.BundleName, ShadowRaidSurfaceAssets.BundleLoaded, ShadowRaidSurfaceAssets.LoadAttempted)));
            bundles.Add(Row(BlacksiteEquipmentAssets.FileName,
                InDir(dir, BlacksiteEquipmentAssets.FileName, BlacksiteEquipmentAssets.BundleLoaded, BlacksiteEquipmentAssets.LoadAttempted)));
            bundles.Add(Row(ContractSlagIngotAssets.FileName,
                InDir(dir, ContractSlagIngotAssets.FileName, ContractSlagIngotAssets.BundleLoaded, ContractSlagIngotAssets.LoadAttempted)));
            bundles.Add(Row(CompressedContractAudio.BundleFileName,
                InDir(dir, CompressedContractAudio.BundleFileName, CompressedContractAudio.BundleLoaded, CompressedContractAudio.LoadAttempted)));
            bundles.Add(Row(CongregationPropsAssets.FileName,
                InDir(dir, CongregationPropsAssets.FileName, IsHeldByUnity(CongregationPropsInternalName), false)));

            // BundyAssetSet.Load stamps LoadMilliseconds on every attempt, and BundySawFxAssets.Load
            // runs right after a set that validated, so a Ready set means the saw sidecar was tried.
            bool bundySetAttempted = BundyAssetSet.LoadMilliseconds > 0;
            bundles.Add(Row(BundyAssetValidation.MainBundleFileName,
                InDir(dir, BundyAssetValidation.MainBundleFileName, BundyAssetSet.Ready, bundySetAttempted)));
            bundles.Add(Row(BundyAssetValidation.EmployeeBundleFileName,
                InDir(dir, BundyAssetValidation.EmployeeBundleFileName, BundyAssetSet.Ready, bundySetAttempted)));
            bundles.Add(Row(BundyAssetValidation.SackBundleFileName,
                InDir(dir, BundyAssetValidation.SackBundleFileName, BundyAssetSet.Ready, bundySetAttempted)));
            bundles.Add(Row(BundySawFxAssets.BundleFileName,
                InDir(dir, BundySawFxAssets.BundleFileName, BundySawFxAssets.Ready, BundyAssetSet.Ready)));

            bundles.Add(Row(PestLeverAnimationBundle,
                AnimationBundle(dir, PestLeverAnimationBundle, PestLeverInternalName, PestControlLeverInteractionsBridge.PackDisabled)));
            bundles.Add(Row(BundyVictimAnimationBundle,
                AnimationBundle(dir, BundyVictimAnimationBundle, BundyVictimInternalName, false)));
            return bundles;
        }

        private static KeyValuePair<string, BundleState> Row(string file, BundleState state)
        {
            return new KeyValuePair<string, BundleState>(file, state);
        }

        private static BundleState InDir(string dir, string file, bool loaded, bool attempted)
        {
            if (loaded)
                return BundleState.Loaded;
            if (!File.Exists(Path.Combine(dir, file)))
                return BundleState.Missing;
            return attempted ? BundleState.Failed : BundleState.Later;
        }

        // The Interactions plugin loads these two, so the read-only signal is whether Unity already
        // holds a bundle of that internal name; the file is looked for in the folders the pack
        // bridges search.
        private static BundleState AnimationBundle(string dir, string file, string internalName, bool refused)
        {
            if (IsHeldByUnity(internalName))
                return BundleState.Loaded;

            string[] folders = ContractedBundlePaths.AnimationBundleFolders(dir);
            foreach (string folder in folders)
            {
                if (File.Exists(Path.Combine(folder, file)))
                    return refused ? BundleState.Failed : BundleState.Later;
            }

            return BundleState.Missing;
        }

        private static bool IsHeldByUnity(string internalName)
        {
            foreach (AssetBundle held in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (held != null && string.Equals(held.name, internalName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
