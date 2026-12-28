using System.ComponentModel.DataAnnotations;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Commerce;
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

    public List<CommerceOrder> Orders { get; set; } = [];

    public AccountSupportSummary SupportSummary { get; set; } = new(false, null, 0);

    public bool PaddleCheckoutEnabled { get; set; }

    public bool PaddleIsSandbox { get; set; }

    public string PaddleEnvironmentName { get; set; } = "Sandbox";

    public string? PaddleClientToken { get; set; }

    public string? PaddleProPriceId { get; set; }

    public string? PaddleLocale { get; set; }

    public string? CurrentUserId { get; set; }

    public string? CurrentUserBindToken { get; set; }

    public string? CurrentUserEmail { get; set; }

    public bool AutoOpenCheckout { get; set; }

    public bool AutoOpenRedeem { get; set; }

    public List<ClaimableOrderCandidate> EmailMatchedClaims { get; set; } = [];

    public PendingEmailClaimInfo? PendingEmailClaim { get; set; }

    public bool AutoOpenClaimModal { get; set; }

    [Display(Name = "Activation Code")]
    [MaxLength(64)]
    public string? RedeemCodeInput { get; set; }

    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; set; }
}
