using System.ComponentModel.DataAnnotations;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.LicensesViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "License Management";
    }

    public LicensePoolState? PoolState { get; set; }

    public bool IsInitializing { get; set; }

    public bool HashIndexLoaded { get; set; }

    public int HashIndexCount { get; set; }

    public long HashIndexMemoryBytes { get; set; }

    public int InStockCount { get; set; }

    public int IssuedCount { get; set; }

    public int RevokedOrRefundedCount { get; set; }

    public int ActiveDevicesCount { get; set; }

    public int PreviewDevicesCount { get; set; }

    public int ActivePreviewDevicesCount { get; set; }

    public List<LicenseCode> Licenses { get; set; } = [];

    public string? SearchQuery { get; set; }

    public LicenseCodeStatus? StatusFilter { get; set; }

    public int CurrentPage { get; set; } = 1;

    public int PageSize { get; set; } = 50;

    public int FilteredCount { get; set; }

    public int TotalPages => Math.Max(1, (int)Math.Ceiling((double)FilteredCount / Math.Max(1, PageSize)));

    public bool CanIssueLicenses { get; set; }

    public bool CanManageLimitsAndStatus { get; set; }

    public string? NewlyIssuedCodeDisplay { get; set; }

    public int? NewlyIssuedLicenseId { get; set; }

    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; set; }

    [Display(Name = "Channel")]
    public LicenseIssueChannel IssueChannel { get; set; } = LicenseIssueChannel.Gift;

    [Display(Name = "External Order ID")]
    [MaxLength(128)]
    public string? ExternalOrderId { get; set; }

    [Display(Name = "Recipient Note")]
    [MaxLength(256)]
    public string? RecipientNote { get; set; }

    [Display(Name = "Issue Reason")]
    [MaxLength(500)]
    public string? IssueReason { get; set; }

    [Display(Name = "Max Active Devices")]
    [Range(1, 1000)]
    public int MaxActiveDevices { get; set; } = 7;

    [Display(Name = "Max Lifetime Devices")]
    [Range(1, 10000)]
    public int MaxLifetimeDevices { get; set; } = 45;
}
