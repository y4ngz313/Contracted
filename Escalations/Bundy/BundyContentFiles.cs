using System;
using System.IO;
using System.Linq;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Assets;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// #2194: finds a Stranger data file that Y4NGZContent ships. Data only: Contracted has no code
    /// dependency on Content and works without it.
    /// </summary>
    internal static class BundyContentFiles
    {
        // Thunderstore managers install Y4NGZContent under one of these plugin folders.
        private static readonly string[] s_contentFolders = { "Y4NGZ313-Y4NGZContent", "y4ngz313-Y4NGZContent", "Y4NGZContent" };

        /// <summary>The file's full path, or null when it is not installed.</summary>
        internal static string Find(string fileName)
        {
            string direct = PluginAssets.FindFile(typeof(BundyContentFiles).Assembly, fileName, s_contentFolders, probePluginRoot: true);
            if (!string.IsNullOrEmpty(direct))
                return direct;

            // Mod managers differ in how they nest a package's files; the names are unique.
            try
            {
                string root = BepInEx.Paths.PluginPath;
                if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                    return Directory.GetFiles(root, fileName, SearchOption.AllDirectories)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            }
            catch (Exception e)
            {
                BundyPlugin.Log?.LogWarning($"[Bundy] Search for {fileName} failed: {e.Message}");
            }

            return null;
        }
    }
}
