using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.BenefitsViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Pro Benefits";
    }

    public bool IsSignedIn { get; set; }
    public string UserDisplayName { get; set; } = string.Empty;
    public bool HasActiveProLicense { get; set; }
    public int ActiveLicensesCount { get; set; }
    public int TotalActiveDevices { get; set; }
    public int TotalDeviceSlots { get; set; }
    public int? FirstActiveLicenseId { get; set; }
    public AccountSupportSummary SupportSummary { get; set; } = new(false, null, 0);
    public bool PaddleCheckoutEnabled { get; set; }
}
