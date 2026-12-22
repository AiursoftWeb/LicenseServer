using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.BuyViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Buy AnduinOS 2 Pro";
    }

    public bool IsSignedIn { get; set; }

    public bool PaddleCheckoutEnabled { get; set; }

    public bool PaddleIsSandbox { get; set; }

    public bool SandboxRestrictedForPublic { get; set; }

    public string PaddleEnvironmentName { get; set; } = "Sandbox";

    public string? PaddleClientToken { get; set; }

    public string? PaddleProPriceId { get; set; }

    public string? PaddleLocale { get; set; }

    public bool ShowMobileWeChatPayHint { get; set; }

    public string? CurrentUserId { get; set; }

    public string? CurrentUserBindToken { get; set; }

    public string? CurrentUserEmail { get; set; }

    public string InitialClaimToken { get; set; } = string.Empty;

    public bool AutoOpenCheckout { get; set; }
}
