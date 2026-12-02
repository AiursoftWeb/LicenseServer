using System.ComponentModel.DataAnnotations;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.MyLicensesViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "My Devices & Licenses";
    }

    public List<LicenseCode> Licenses { get; set; } = [];

    public AccountSupportSummary SupportSummary { get; set; } = new(false, null, 0);

    [Display(Name = "Activation Code")]
    [MaxLength(64)]
    public string? RedeemCodeInput { get; set; }

    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; set; }
}
