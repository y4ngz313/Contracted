using System;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Experience.UITheme;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Modules;

namespace Y4NGZCompany.Contracts._Shared
{
    // The config owns these client-local values; Y4NGZUI is an optional host.
    internal static class ContractHudSettingsRows
    {
        private const string CapabilityId = "y4ngz.ui.hud-settings";
        private const string Section = "Contracts";
        private static readonly string[] ContractCardOptions = { "Always", "Never", "Fade after 15 s" };
        private static bool _installed;
        private static IHudSettingsHost _registeredHost;

        internal static void Install()
        {
            if (_installed) return;
            _installed = true;
            ModuleCapabilityRegistry.CapabilityRegistered += OnCapabilityRegistered;
            TryRegister();
        }

        private static void OnCapabilityRegistered(string capabilityId)
        {
            if (string.Equals(capabilityId, CapabilityId, StringComparison.Ordinal))
                TryRegister();
        }

        private static void TryRegister()
        {
            if (ContractsBootstrap.ContractCardDisplay == null ||
                ContractsBootstrap.ContractCardStyleConfig == null)
                return;
            if (!ModuleCapabilityRegistry.TryGet(CapabilityId, out IHudSettingsHost host) ||
                ReferenceEquals(host, _registeredHost))
                return;

            try
            {
                host.Register(Section, new HudSettingsDropdown(
                    "y4ngz.contracted.contract-card",
                    "Contract card",
                    "Always keeps the contract card on screen; Never hides it; Fade after 15 s fades it 15 s after its last update.",
                    ContractCardOptions,
                    (int)(ContractCardMode)ContractsBootstrap.ContractCardDisplay.DefaultValue,
                    ReadContractCard,
                    CommitContractCard));
                // Vanilla theme only; theme packages draw their own card, and so does Immersive's frame while it can draw.
                host.Register(Section, new HudSettingsDropdown(
                    "y4ngz.contracted.card-style",
                    "Contract card style",
                    "Framed draws a full frame around the contract card; Minimal draws a rule under its title; Bracket draws a bracket along its right edge.",
                    ContractCardStyleSettings.Options,
                    (int)ContractCardStyleSettings.Default,
                    ReadCardStyle,
                    CommitCardStyle,
                    PreviewCardStyle)
                {
                    VisibleForThemes = new[] { HudTheme.Vanilla },
                    YieldsToImmersive = true
                });
                _registeredHost = host;
            }
            catch (Exception ex)
            {
                if (LogGate.Once("Contracted.HudSettings.registerFailed", LogScope.Session))
                {
                    ContractsBootstrap.Log?.LogWarning(
                        $"[Contracts] Registering the Contracted rows with the Y4NGZUI HUD settings page failed: {ex.Message}; " +
                        "the contract card options are missing from that page and keep their config values; check that the Y4NGZUI version matches this Contracted build.");
                }
            }
        }

        private static int ReadContractCard()
        {
            int index = (int)ContractsBootstrap.ContractCardDisplay.Value;
            return index >= 0 && index < ContractCardOptions.Length ? index : 0;
        }

        private static void CommitContractCard(int index)
        {
            if (index >= 0 && index < ContractCardOptions.Length)
                ContractsBootstrap.ContractCardDisplay.Value = (ContractCardMode)index;
        }

        private static int ReadCardStyle()
            => (int)ContractCardStyleSettings.Normalize((int)ContractsBootstrap.ContractCardStyleConfig.Value);

        private static void CommitCardStyle(int index)
        {
            ContractsBootstrap.ContractCardStyleConfig.Value = ContractCardStyleSettings.Normalize(index);
            ContractCardStyleSettings.ClearPreview();
        }

        // Never writes the config; the host previews Read() on Discard and close, which clears the preview.
        private static void PreviewCardStyle(int index)
            => ContractCardStyleSettings.SetPreview(index, ContractsBootstrap.ContractCardStyleConfig.Value);
    }
}
