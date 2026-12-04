using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.MySupportViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "My Support Tickets";
    }

    public List<SupportTicket> Tickets { get; set; } = [];

    public SupportQuotaSummary Quota { get; set; } = new(
        false,
        null,
        null,
        null,
        0,
        SupportTicketService.AnnualUrgentQuota,
        0,
        SupportTicketService.AnnualStandardQuota);

    public double EscalationHours { get; set; } = 8;

    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; set; }
}
