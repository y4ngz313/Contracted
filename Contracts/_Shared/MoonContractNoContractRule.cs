namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// #1760 W14-B. A moon that never takes a contract (Core's special-moon rule, or Contracted's
    /// fixed Company/Gordion/Shutter/Liquidation names) shows <see cref="Label"/> where an ordinary
    /// moon without a contract shows Salvage, and none of Salvage's texts. Only a None assignment is
    /// hidden: a real assignment always shows, whatever the verdict.
    ///
    /// <para>The verdict is the host's. Desk sightings and the Special Moons list are peer-local, so
    /// the host computes it fresh for every row of the assignment snapshot and carries it in the
    /// row's flags byte beside the lock bit. Pure BCL, so ContractCatalogRegression runs it.</para>
    /// </summary>
    internal static class MoonContractNoContractRule
    {
        /// <summary>What every surface prints in place of a contract name on a no-contract moon.</summary>
        internal const string Label = "-";

        /// <summary>Snapshot row flag: the assignment is locked (the moon was routed to).</summary>
        internal const byte LockedFlag = 1;

        /// <summary>Snapshot row flag: the host's verdict that the moon never takes a contract.</summary>
        internal const byte NoContractFlag = 2;

        /// <summary>The no-contract presentation: <see cref="Label"/> for both names, every other text empty.</summary>
        internal static readonly MoonContractDefinition NoContract = new MoonContractDefinition(
            Label, Label, string.Empty, string.Empty, string.Empty);

        /// <summary>True when the moon shows no contract: a None assignment on a no-contract moon.</summary>
        internal static bool Applies(MoonContractType contract, bool noContractLevel) =>
            contract == MoonContractType.None && noContractLevel;

        /// <summary><see cref="NoContract"/> when <see cref="Applies"/>, else the catalogue entry.</summary>
        internal static MoonContractDefinition Present(MoonContractType contract, bool noContractLevel) =>
            Applies(contract, noContractLevel) ? NoContract : MoonContractCatalog.Get(contract);

        /// <summary>
        /// A reward or penalty summary as a moon shows it: none on a moon that shows no contract and none on a
        /// challenge file, where nothing is paid in either direction.
        /// </summary>
        internal static string EffectSummary(bool showsNoContract, bool challengeFile, string summary) =>
            showsNoContract || challengeFile ? string.Empty : summary;

        internal static byte EncodeRowFlags(bool locked, bool noContract) =>
            (byte)((locked ? LockedFlag : 0) | (noContract ? NoContractFlag : 0));

        internal static bool IsLocked(byte rowFlags) => (rowFlags & LockedFlag) != 0;

        internal static bool IsNoContract(byte rowFlags) => (rowFlags & NoContractFlag) != 0;
    }
}
