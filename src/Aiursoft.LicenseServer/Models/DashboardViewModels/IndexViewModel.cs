using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.DashboardViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Dashboard";
    }

    public bool IsSignedIn { get; set; }
    public string UserDisplayName { get; set; } = string.Empty;
    public bool CanReadAllLicenses { get; set; }
    public List<LicenseCode> Licenses { get; set; } = [];
    public List<LicenseActivation> ActiveDevices { get; set; } = [];
    public int TotalActiveDevices { get; set; }
    public int TotalDeviceSlots { get; set; }
    public AccountSupportSummary SupportSummary { get; set; } = new(false, null, 0);
}
