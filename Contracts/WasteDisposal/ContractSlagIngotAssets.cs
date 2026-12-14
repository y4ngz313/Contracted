using System.IO;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations._Shared;
using Y4NGZCompany.Contracts._Shared;
namespace Y4NGZCompany.Contracts.WasteDisposal
{
    internal static class ContractSlagIngotAssets
    {
        internal const string FileName = "y4ngz-slag-ingot.bundle";
        private static bool _attempted;
        private static AssetBundle _bundle;

        /// <summary>Whether the bundle is loaded now; loads nothing.</summary>
        internal static bool BundleLoaded => _bundle != null;

        /// <summary>Whether a load has been tried; loads nothing.</summary>
        internal static bool LoadAttempted => _attempted;
        private static GameObject _visual;
        private static Sprite _icon;

        internal static GameObject Visual { get { Load(); return _visual; } }
        internal static Sprite Icon { get { Load(); return _icon; } }

        private static void Load()
        {
            if (_attempted)
                return;
            _attempted = true;
            string path = Path.Combine(Path.GetDirectoryName(typeof(ContractAssetLoader).Assembly.Location), FileName);
            if (File.Exists(path))
                _bundle = AssetBundle.LoadFromFile(path);
            if (_bundle != null)
            {
                _visual = _bundle.LoadAsset<GameObject>("ContractSlagIngot");
                _icon = _bundle.LoadAsset<Sprite>("ContractSlagIngot_Icon");
            }
            if (_visual == null || _icon == null)
                ContractsBootstrap.Log?.LogWarning("[WasteDisposal.Ingot] " + FileName + " missing or incomplete; burns are disabled rather than consuming scrap without an ingot.");
        }
    }
}
