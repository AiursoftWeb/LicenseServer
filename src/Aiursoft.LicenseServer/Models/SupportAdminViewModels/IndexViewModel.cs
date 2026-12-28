using Aiursoft.LicenseServer.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.SupportAdminViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Support Queue";
    }

    public List<SupportTicket> Tickets { get; set; } = [];

    public SupportTicketStatus? StatusFilter { get; set; }

    public SupportTicketCategory? CategoryFilter { get; set; }

    public SupportTicketPriority? PriorityFilter { get; set; }

    public bool EscalatedOnly { get; set; }

    public string? SearchQuery { get; set; }

    public int OpenCount { get; set; }

    public int EscalatedCount { get; set; }

    public int UrgentOpenCount { get; set; }

    public int WaitingCustomerCount { get; set; }

    public double EscalationHours { get; set; } = 8;

    public bool AlertCenterConfigured { get; set; }

    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; set; }
}
