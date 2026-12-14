using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;

namespace Y4NGZCompany.Escalations.Bundy
{
    /// <summary>
    /// #1746 SP8: opens, hashes and checks all three Bundy bundles once at plugin start, so no spawn
    /// ever opens a bundle. The expected SHA-256 values are embedded by Y4NGZCompany.csproj as
    /// AssemblyMetadata. <see cref="BundyAssetValidation"/> decides; a refused set is unloaded and
    /// leaves Bundy unregistered behind exactly one error line.
    /// </summary>
    internal static class BundyAssetSet
    {
        internal const string MainBundleShaKey = "BundyBundleSha256";
        internal const string EmployeeBundleShaKey = "BundyEmployeeBundleSha256";
        internal const string SackBundleShaKey = "BundySackBundleSha256";
        private const int HashReadBufferBytes = 1 << 16;

        /// <summary>True only when every validation passed.</summary>
        internal static bool Ready { get; private set; }
        internal static AssetBundle MainBundle { get; private set; }
        internal static GameObject ChainsawPrefab { get; private set; }
        internal static GameObject EmployeePrefab { get; private set; }
        internal static GameObject SackPrefab { get; private set; }
        /// <summary>Wall time of the plugin-start open, hash and address checks of all three bundles.</summary>
        internal static double LoadMilliseconds { get; private set; }

        internal static bool Load()
        {
            Stopwatch clock = Stopwatch.StartNew();
            string directory = Path.GetDirectoryName(typeof(BundyAssetSet).Assembly.Location);
            IEnumerable<AssemblyMetadataAttribute> metadata =
                typeof(BundyAssetSet).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();

            // Opened handles are tracked from the moment each LoadFromFile returns until the set is
            // committed, so any later exception or refusal can release every one of them.
            AssetBundle main = null;
            AssetBundle employee = null;
            AssetBundle sack = null;
            string employeeSource = null;
            string sackSource = null;
            string failure = null;
            try
            {
                var facts = new BundyAssetFacts();
                facts.MainBundle = Inspect(directory, BundyAssetValidation.MainBundleFileName,
                    ExpectedSha256(metadata, MainBundleShaKey), out main);
                facts.EmployeeBundle = Inspect(directory, BundyAssetValidation.EmployeeBundleFileName,
                    ExpectedSha256(metadata, EmployeeBundleShaKey), out employee);
                facts.SackBundle = Inspect(directory, BundyAssetValidation.SackBundleFileName,
                    ExpectedSha256(metadata, SackBundleShaKey), out sack);

                GameObject chainsaw = main != null ? main.LoadAsset<GameObject>(BundyAssetValidation.ChainsawPrefabName) : null;
                facts.ChainsawPrefabFound = chainsaw != null;
                facts.ChainsawHasNetworkObject = chainsaw != null && chainsaw.GetComponent<NetworkObject>() != null;
                facts.ChainsawHasAI = chainsaw != null && chainsaw.GetComponent<BundyAIChainsaw>() != null;
                // Loaded, not just listed: the first finisher's blood swap then finds it already in memory.
                facts.AltBloodMaterialFound = main != null
                    && main.LoadAsset<Material>(BundyAssetValidation.AltBloodMaterialName) != null;

                GameObject employeePrefab = LoadByName(main, employee, BundyAssetValidation.EmployeePrefabName,
                    BundyAssetValidation.EmployeeBundleFileName, out employeeSource);
                GameObject sackPrefab = LoadByName(main, sack, BundyAssetValidation.SackPrefabName,
                    BundyAssetValidation.SackBundleFileName, out sackSource);
                if (sackPrefab == null && sack != null)
                    sackPrefab = LoadByAssetPath(sack, BundyAssetValidation.SackPrefabAssetPathSuffix);
                facts.EmployeePrefabFound = employeePrefab != null;
                facts.SackPrefabFound = sackPrefab != null;

                BundyAssetVerdict verdict = BundyAssetValidation.Evaluate(facts);
                LoadMilliseconds = clock.Elapsed.TotalMilliseconds;
                if (!verdict.Accepted)
                {
                    failure = verdict.ErrorMessage;
                }
                else
                {
                    // The sidecars stay loaded for the session, like the main bundle; nothing references them
                    // again because both prefabs are already resolved.
                    MainBundle = main;
                    ChainsawPrefab = chainsaw;
                    EmployeePrefab = employeePrefab;
                    SackPrefab = sackPrefab;
                    Ready = true;
                    bool? realisticBody = BundyStrangerEmployeeRig.HasOriginalBody(chainsaw, employeePrefab, out string bodyFailure);
                    if (realisticBody == null)
                        BundyPlugin.Log.LogWarning("[Bundy] Could not tell whether the original body is installed; assuming it is: " + bodyFailure);
                    // A rig without its own body takes the realistic skin from Y4NGZContent when that is installed.
                    bool separateSkin = realisticBody == false && BundyRealisticSkin.TryLoad(chainsaw);
                    BundyStrangerSack.SetRealisticBodyAvailable((realisticBody ?? true) || separateSkin);
                    BundyPlugin.Log.LogInfo(
                        $"[Bundy] Original body installed: {(realisticBody.HasValue ? realisticBody.Value.ToString() : "unknown")}" +
                        $"{(separateSkin ? " (separate skin bundle: True)" : "")}.");
                    BundyPlugin.Log.LogInfo(
                        $"[Bundy] Asset set validated in {LoadMilliseconds:F0} ms: " +
                        $"{facts.MainBundle.FileName} {Short(facts.MainBundle.ActualSha256)}, " +
                        $"{facts.EmployeeBundle.FileName} {Short(facts.EmployeeBundle.ActualSha256)}, " +
                        $"{facts.SackBundle.FileName} {Short(facts.SackBundle.ActualSha256)}; " +
                        $"employee prefab from {employeeSource}, sack prefab from {sackSource}.");
                    return true;
                }
            }
            catch (Exception e)
            {
                LoadMilliseconds = clock.Elapsed.TotalMilliseconds;
                failure = "Bundy asset set rejected (1 failure(s)); the Stranger is not registered: "
                    + $"loading threw {e.GetType().Name}: {e.Message}.";
            }

            // Reached only when the set was refused or threw: nothing is committed, every opened handle
            // is released on its own so one failing Unload does not skip the rest.
            Ready = false;
            MainBundle = null;
            ChainsawPrefab = null;
            EmployeePrefab = null;
            SackPrefab = null;
            string unloadFailures = string.Concat(Unload(main), Unload(employee), Unload(sack));
            BundyPlugin.Log.LogError(
                $"[Bundy] {failure} Plugin directory: '{directory}'; checked in {LoadMilliseconds:F0} ms.{unloadFailures}");
            return false;
        }

        private static BundyBundleFacts Inspect(string directory, string fileName, string expectedSha256, out AssetBundle bundle)
        {
            bundle = null;
            string path = string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, fileName);
            var facts = new BundyBundleFacts
            {
                FileName = fileName,
                FilePresent = path != null && File.Exists(path),
                ExpectedSha256 = expectedSha256,
                ActualSha256 = string.Empty,
            };
            if (!facts.FilePresent)
                return facts;

            facts.ActualSha256 = ComputeSha256(path);
            bundle = AssetBundle.LoadFromFile(path);
            facts.Opened = bundle != null;
            return facts;
        }

        // bundy.bundle first, so a main bundle that carries the asset makes the sidecar copy redundant.
        private static GameObject LoadByName(AssetBundle main, AssetBundle sidecar, string prefabName, string sidecarFileName, out string source)
        {
            GameObject prefab = main != null ? main.LoadAsset<GameObject>(prefabName) : null;
            if (prefab != null)
            {
                source = BundyAssetValidation.MainBundleFileName;
                return prefab;
            }

            source = sidecarFileName;
            return sidecar != null ? sidecar.LoadAsset<GameObject>(prefabName) : null;
        }

        private static GameObject LoadByAssetPath(AssetBundle bundle, string assetPathSuffix)
        {
            foreach (string assetName in bundle.GetAllAssetNames())
            {
                if (assetName.EndsWith(assetPathSuffix, StringComparison.OrdinalIgnoreCase))
                    return bundle.LoadAsset<GameObject>(assetName);
            }
            return null;
        }

        private static string ExpectedSha256(IEnumerable<AssemblyMetadataAttribute> metadata, string key)
        {
            foreach (AssemblyMetadataAttribute entry in metadata)
            {
                if (string.Equals(entry.Key, key, StringComparison.Ordinal))
                    return entry.Value ?? string.Empty;
            }
            return string.Empty;
        }

        // Empty when the file cannot be read; the policy reports that as its own failure.
        private static string ComputeSha256(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, HashReadBufferBytes))
                using (SHA256 sha256 = SHA256.Create())
                    return BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }

        private static string Short(string sha256) => sha256.Length > 12 ? sha256.Substring(0, 12) : sha256;

        // Empty when the handle was absent or unloaded; otherwise the failure, for the single error line.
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
                return $" Unloading a bundle threw {e.GetType().Name}: {e.Message}.";
            }
        }
    }
}
