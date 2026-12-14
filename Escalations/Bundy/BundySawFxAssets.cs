using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// The Stranger's saw effects sidecar: contact particles, chop marks, exhaust and engine glow. Optional:
    /// absent, unpinned, stale or incomplete, it logs one warning and <see cref="Ready"/> stays false, and the
    /// Stranger runs without those effects. Opened, hash-checked and address-checked once at plugin start.
    /// </summary>
    internal static class BundySawFxAssets
    {
        internal const string BundleFileName = "y4ngz-stranger-saw-fx.bundle";
        internal const string BundleShaKey = "BundySawFxBundleSha256";
        private const int HashReadBufferBytes = 1 << 16;
        private const int ContactCount = 3;
        private const int ChopMarkFirst = ContactCount;
        private const int ExhaustIndex = 9;
        private const int GlowIndex = 10;

        // Contact Metal, Concrete, Wood; chop marks Default, Metal, Wood with variants 01 and 02; exhaust; glow.
        private static readonly string[] AddressNames =
        {
            "StrangerSaw_Contact_Metal",
            "StrangerSaw_Contact_Concrete",
            "StrangerSaw_Contact_Wood",
            "StrangerSaw_ChopMark_Default_01",
            "StrangerSaw_ChopMark_Default_02",
            "StrangerSaw_ChopMark_Metal_01",
            "StrangerSaw_ChopMark_Metal_02",
            "StrangerSaw_ChopMark_Wood_01",
            "StrangerSaw_ChopMark_Wood_02",
            "StrangerSaw_Exhaust",
            "StrangerSaw_EngineGlow",
        };

        private static readonly GameObject[] Prefabs = new GameObject[AddressNames.Length];
        private static bool _attempted;

        /// <summary>True only when the bundle passed every check and every address loaded.</summary>
        internal static bool Ready { get; private set; }

        internal static GameObject Exhaust => Ready ? Prefabs[ExhaustIndex] : null;
        internal static GameObject EngineGlow => Ready ? Prefabs[GlowIndex] : null;

        /// <summary>The contact particle prefab of a Metal, Concrete or Wood contact; null for any other material.</summary>
        internal static GameObject Contact(BundySawContactMaterial material)
        {
            int index = (int)material - (int)BundySawContactMaterial.Metal;
            return Ready && index >= 0 && index < ContactCount ? Prefabs[index] : null;
        }

        /// <summary>The chop mark prefab of a Metal, Concrete or Wood contact; <paramref name="variant"/> 0 or 1.</summary>
        internal static GameObject ChopMark(BundySawContactMaterial material, int variant)
        {
            int set;
            switch (material)
            {
                case BundySawContactMaterial.Concrete: set = 0; break;
                case BundySawContactMaterial.Metal: set = 1; break;
                case BundySawContactMaterial.Wood: set = 2; break;
                default: return null;
            }

            return Ready ? Prefabs[ChopMarkFirst + set * 2 + (variant & 1)] : null;
        }

        internal static void Load()
        {
            if (_attempted)
                return;
            _attempted = true;

            AssetBundle bundle = null;
            string actual = string.Empty;
            string failure;
            try
            {
                string directory = Path.GetDirectoryName(typeof(BundySawFxAssets).Assembly.Location);
                string path = string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, BundleFileName);
                if (path == null || !File.Exists(path))
                {
                    BundyPlugin.Log.LogWarning(
                        $"[Bundy] {BundleFileName} not found; the Stranger runs without saw contact particles, chop marks, exhaust or engine glow.");
                    return;
                }

                failure = Open(path, ref bundle, out actual);
            }
            catch (Exception e)
            {
                failure = $"{e.GetType().Name}: {e.Message}";
            }

            if (failure == null)
            {
                Ready = true;
                BundyPlugin.Log.LogInfo($"[Bundy] {BundleFileName} loaded: {AddressNames.Length} addresses, SHA-256 {actual}.");
                return;
            }

            Array.Clear(Prefabs, 0, Prefabs.Length);
            BundyPlugin.Log.LogWarning(
                $"[Bundy] {BundleFileName} rejected ({failure}){Unload(bundle)}; the Stranger runs without saw contact particles, chop marks, exhaust or engine glow.");
        }

        // Null when the bundle passed every check and every address loaded; otherwise the reason.
        private static string Open(string path, ref AssetBundle bundle, out string actual)
        {
            actual = string.Empty;
            string expected = ExpectedSha256();
            if (expected.Length == 0)
                return "this build carries no expected SHA-256";

            actual = ComputeSha256(path);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                return $"stale bundle: SHA-256 {actual}, this build expects {expected}";

            bundle = AssetBundle.LoadFromFile(path);
            if (bundle == null)
                return "could not be opened as an AssetBundle";

            for (int i = 0; i < AddressNames.Length; i++)
                Prefabs[i] = bundle.LoadAsset<GameObject>(AddressNames[i]);

            string missing = string.Join(", ", AddressNames.Where((_, i) => Prefabs[i] == null));
            return missing.Length > 0 ? $"missing addresses: {missing}" : null;
        }

        // Empty when there was nothing to unload or it unloaded; otherwise the failure, for the single warning.
        private static string Unload(AssetBundle bundle)
        {
            if (bundle == null)
                return string.Empty;
            try
            {
                bundle.Unload(true);
                return string.Empty;
            }
            catch (Exception e)
            {
                return $" (unloading it threw {e.GetType().Name}: {e.Message})";
            }
        }

        private static string ExpectedSha256()
        {
            foreach (AssemblyMetadataAttribute entry in typeof(BundySawFxAssets).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (string.Equals(entry.Key, BundleShaKey, StringComparison.Ordinal))
                    return entry.Value ?? string.Empty;
            }

            return string.Empty;
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, HashReadBufferBytes))
            using (SHA256 sha256 = SHA256.Create())
                return BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty);
        }
    }
}
