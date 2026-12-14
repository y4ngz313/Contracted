using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>What <c>BundyAssetSet</c> found for one shipped Bundy bundle file.</summary>
internal sealed class BundyBundleFacts
{
    internal string FileName;
    internal bool FilePresent;
    // From the assembly's build-time metadata; empty when the build recorded none.
    internal string ExpectedSha256;
    // Empty when the file could not be read.
    internal string ActualSha256;
    internal bool Opened;
}

/// <summary>Everything the plugin-start Bundy asset check observed, fed to <see cref="BundyAssetValidation.Evaluate"/>.</summary>
internal sealed class BundyAssetFacts
{
    internal BundyBundleFacts MainBundle;
    internal BundyBundleFacts EmployeeBundle;
    internal BundyBundleFacts SackBundle;
    internal bool ChainsawPrefabFound;
    internal bool ChainsawHasNetworkObject;
    internal bool ChainsawHasAI;
    internal bool AltBloodMaterialFound;
    // Looked up in bundy.bundle first, then in the matching sidecar.
    internal bool EmployeePrefabFound;
    internal bool SackPrefabFound;
}

internal sealed class BundyAssetVerdict
{
    internal BundyAssetVerdict(IReadOnlyList<string> failures)
    {
        Failures = failures;
        ErrorMessage = failures.Count == 0
            ? string.Empty
            : $"Bundy asset set rejected ({failures.Count} failure(s)); the Stranger is not registered: "
                + string.Join("; ", failures) + ".";
    }

    internal bool Accepted => Failures.Count == 0;
    internal IReadOnlyList<string> Failures { get; }
    internal string ErrorMessage { get; }
}

/// <summary>
/// #1746 SP8: the accept/refuse rule for Bundy's three shipped bundles. Pure: the Unity adapter
/// <c>BundyAssetSet</c> gathers the facts, this decides. Every file must be present, carry
/// the SHA-256 this build recorded and open; every address the runtime needs must resolve. A
/// failure that follows from an earlier one (an address in a bundle that did not open) is not
/// repeated, so the combined message names each root cause once.
/// </summary>
internal static class BundyAssetValidation
{
    internal const string MainBundleFileName = "bundy.bundle";
    internal const string EmployeeBundleFileName = "y4ngz-stranger-employee.bundle";
    internal const string SackBundleFileName = "y4ngz-bundy-sack.bundle";
    internal const string ChainsawPrefabName = "BundyChainsaw";
    internal const string AltBloodMaterialName = "ChainsawMatAltBlood";
    internal const string EmployeePrefabName = "Y4NGZ_StrangerEmployee";
    internal const string SackPrefabName = "Y4NGZ_StrangerSack";
    // The sack sidecar's container holds the full asset path, lowercased by Unity.
    internal const string SackPrefabAssetPathSuffix = "/y4ngz_strangersack.prefab";

    internal static BundyAssetVerdict Evaluate(BundyAssetFacts facts)
    {
        if (facts == null) throw new ArgumentNullException(nameof(facts));
        if (facts.MainBundle == null || facts.EmployeeBundle == null || facts.SackBundle == null)
            throw new ArgumentException("Facts for all three Bundy bundles are required.", nameof(facts));

        var failures = new List<string>();
        CheckBundle(facts.MainBundle, failures);
        CheckBundle(facts.EmployeeBundle, failures);
        CheckBundle(facts.SackBundle, failures);

        if (facts.MainBundle.Opened)
        {
            if (!facts.ChainsawPrefabFound)
                failures.Add($"prefab '{ChainsawPrefabName}' is not in {MainBundleFileName}");
            else
            {
                if (!facts.ChainsawHasNetworkObject)
                    failures.Add($"prefab '{ChainsawPrefabName}' is missing NetworkObject");
                if (!facts.ChainsawHasAI)
                    failures.Add($"prefab '{ChainsawPrefabName}' is missing BundyAIChainsaw; {MainBundleFileName} must author it");
            }

            if (!facts.AltBloodMaterialFound)
                failures.Add($"material '{AltBloodMaterialName}' is not in {MainBundleFileName}");
        }

        // The sidecar is each prefab's shipped home; when it did not open, that failure is the cause.
        if (facts.EmployeeBundle.Opened && !facts.EmployeePrefabFound)
            failures.Add($"prefab '{EmployeePrefabName}' is in neither {MainBundleFileName} nor {EmployeeBundleFileName}");

        if (facts.SackBundle.Opened && !facts.SackPrefabFound)
            failures.Add($"prefab '{SackPrefabName}' is in neither {MainBundleFileName} nor {SackBundleFileName}");

        return new BundyAssetVerdict(failures);
    }

    private static void CheckBundle(BundyBundleFacts bundle, List<string> failures)
    {
        if (!bundle.FilePresent)
        {
            failures.Add($"{bundle.FileName} is missing beside the plugin");
            return;
        }

        if (string.IsNullOrEmpty(bundle.ExpectedSha256))
            failures.Add($"{bundle.FileName}: this build carries no expected SHA-256");
        else if (string.IsNullOrEmpty(bundle.ActualSha256))
            failures.Add($"{bundle.FileName} could not be read to verify its SHA-256");
        else if (!string.Equals(bundle.ActualSha256, bundle.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            failures.Add($"stale bundle {bundle.FileName}: SHA-256 {bundle.ActualSha256}, this build expects {bundle.ExpectedSha256}");

        if (!bundle.Opened)
            failures.Add($"{bundle.FileName} could not be opened as an AssetBundle");
    }
}
