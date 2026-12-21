using System.ComponentModel.DataAnnotations;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.SupportAdminViewModels;

public class DetailsViewModel : UiStackLayoutViewModel
{
    public DetailsViewModel()
    {
        PageTitle = "Manage Support Ticket";
    }

    public required SupportTicket Ticket { get; set; }

    public List<SupportTicketMessage> AllMessages { get; set; } = [];

    public SupportQuotaSummary CustomerQuota { get; set; } = new(
        false,
        null,
        null,
        null,
        0,
        SupportTicketService.AnnualUrgentQuota,
        0,
        SupportTicketService.AnnualStandardQuota);

    public List<User> StaffCandidates { get; set; } = [];

    public string? AlertCenterIncidentUrl { get; set; }

    public bool AlertCenterConfigured { get; set; }

    public bool CanManage { get; set; }

    public double EscalationHours { get; set; } = 8;

    [Required(ErrorMessage = "The {0} is required.")]
    [MaxLength(8000, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Message")]
    public string ReplyContent { get; set; } = string.Empty;

    [Display(Name = "Internal Note (Visible to staff only)")]
    public bool IsInternalNote { get; set; }

    [Display(Name = "Set Status After Public Reply")]
    public SupportTicketStatus TargetStatus { get; set; } = SupportTicketStatus.WaitingForCustomer;

    [MaxLength(300)]
    [Display(Name = "Attachment (Optional)")]
    public string? AttachmentPath { get; set; }

    public string UploadSubfolder { get; set; } = SupportTicketService.AttachmentSubfolder;

    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; set; }
}
