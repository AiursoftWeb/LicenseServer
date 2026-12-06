using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.CommerceAdminViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Commerce & Orders";
    }

    public PaddleSettings PaddleSettings { get; set; } = new(false, CommerceEnvironment.Sandbox, string.Empty, string.Empty, string.Empty, string.Empty);

    public List<CommerceOrder> Orders { get; set; } = [];

    public List<CommerceWebhookEvent> WebhookEvents { get; set; } = [];

    public int FulfilledOrdersCount { get; set; }

    public int RefundedOrdersCount { get; set; }

    public int FailedOrdersCount { get; set; }

    public int WebhookEventsCount { get; set; }

    public CommerceEnvironment? EnvironmentFilter { get; set; }

    public CommerceOrderStatus? StatusFilter { get; set; }

    public string? SearchQuery { get; set; }

    public bool CanIssueLicenses { get; set; }

    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; set; }
}
