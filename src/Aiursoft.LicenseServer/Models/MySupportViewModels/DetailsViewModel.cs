using System.ComponentModel.DataAnnotations;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.MySupportViewModels;

public class DetailsViewModel : UiStackLayoutViewModel
{
    public DetailsViewModel()
    {
        PageTitle = "Support Ticket Details";
    }

    public required SupportTicket Ticket { get; set; }

    public List<SupportTicketMessage> PublicMessages { get; set; } = [];

    public double EscalationHours { get; set; } = 8;

    [Required(ErrorMessage = "The {0} is required.")]
    [MaxLength(8000, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Reply")]
    public string ReplyContent { get; set; } = string.Empty;

    [MaxLength(300)]
    [Display(Name = "Attachment (Optional)")]
    public string? AttachmentPath { get; set; }

    public string UploadSubfolder { get; set; } = SupportTicketService.AttachmentSubfolder;

    public string? StatusMessage { get; set; }

    public string? ErrorMessage { get; set; }
}
