using System;
using System.IO;
using BepInEx;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Core
{
    /// <summary>
    /// Single source of truth for Contracted's shipped AssetBundle filenames and active plugin
    /// directory search order (NEW-28). Shared by <see cref="ContractedLoadReceipt"/> and bundle
    /// loaders so filenames never drift and retired pre-split folder probes stay gone.
    /// </summary>
    internal static class ContractedBundlePaths
    {
        internal const string LguContracts = "lgucontracts.bundle";
        internal const string BlacksiteShip = "blacksite-ship.bundle";
        internal const string Congregants = "y4ngz-congregants.bundle";
        internal const string Seraphim = "y4ngz-seraphim.bundle";
        internal const string PestLeverAnimation = "y4ngz-pestlever.animationbundle";
        internal const string BundyVictimAnimation = "y4ngz-bundy-victim-finishers.animationbundle";
        internal const string InteractionsAnimationFolder = "y4ngz-Y4NGZInteractions";

        internal static readonly string[] PackageFolderNames = { "Y4NGZ-Contracted", "y4ngz-Y4NGZCompany" };

        internal static string AssemblyDir =>
            Path.GetDirectoryName(typeof(ContractsBootstrap).Assembly.Location) ?? string.Empty;

        internal static string[] BundleCandidates(string fileName)
        {
            return new[]
            {
                Path.Combine(AssemblyDir, fileName),
                Path.Combine(Paths.PluginPath, "Y4NGZ-Contracted", fileName),
                Path.Combine(Paths.PluginPath, "y4ngz-Y4NGZCompany", fileName),
                Path.Combine(Paths.PluginPath, fileName),
            };
        }

        internal static string[] AnimationBundleFolders(string assemblyDir)
        {
            return new[]
            {
                assemblyDir ?? AssemblyDir,
                Path.Combine(Paths.PluginPath, "Y4NGZ-Contracted"),
                Path.Combine(Paths.PluginPath, "y4ngz-Y4NGZCompany"),
                Path.Combine(Paths.PluginPath, InteractionsAnimationFolder),
                Paths.PluginPath,
                AppDomain.CurrentDomain.BaseDirectory,
            };
        }
    }
}
