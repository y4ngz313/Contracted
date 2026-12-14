using Y4NGZCore.Modules.Hud;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Whether the HUD hides while the performance report shows: Y4NGZUI's <c>[Hide HUD] During Landing, Takeoff And
    /// Report</c>, read through Core's <see cref="TransitAndReportHudHideSignal"/> at each use, so a change applies on the
    /// next report frame. Without Y4NGZUI nothing publishes and it reads true, the setting's default. Client-local.
    /// </summary>
    internal static class ContractReportHudSetting
    {
        internal static bool HidesHud => TransitAndReportHudHideSignal.Hide;
    }
}
