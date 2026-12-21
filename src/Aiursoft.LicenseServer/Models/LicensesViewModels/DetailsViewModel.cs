using System.ComponentModel.DataAnnotations;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.LicensesViewModels;

public class DetailsViewModel : UiStackLayoutViewModel
{
    public DetailsViewModel()
    {
        PageTitle = "License Details";
    }

    public required LicenseCode License { get; set; }

    public bool CanManageLimitsAndStatus { get; set; }

    public bool CanIssueLicenses { get; set; }

    [Display(Name = "Status")]
    public LicenseCodeStatus EditStatus { get; set; }

    [Display(Name = "Max Active Devices")]
    [Range(1, 1000)]
    public int EditMaxActiveDevices { get; set; } = 7;

    [Display(Name = "Max Lifetime Devices")]
    [Range(1, 10000)]
    public int EditMaxLifetimeDevices { get; set; } = 45;

    [Display(Name = "Change Reason")]
    [MaxLength(500)]
    public string? EditReason { get; set; }

    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; set; }
}
