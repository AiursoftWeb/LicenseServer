using System.ComponentModel.DataAnnotations;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.MySupportViewModels;

public class CreateViewModel : UiStackLayoutViewModel
{
    public CreateViewModel()
    {
        PageTitle = "New Support Ticket";
    }

    [Display(Name = "Ticket Type")]
    public SupportTicketCategory Category { get; set; } = SupportTicketCategory.Technical;

    [Required(ErrorMessage = "The {0} is required.")]
    [MaxLength(200, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Subject")]
    public string Subject { get; set; } = string.Empty;

    [Display(Name = "Priority")]
    public SupportTicketPriority Priority { get; set; } = SupportTicketPriority.Standard;

    [Display(Name = "Affected Device (Optional)")]
    public int? LicenseActivationId { get; set; }

    [MaxLength(128, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "AnduinOS Version (Optional)")]
    public string? SystemVersion { get; set; }

    [MaxLength(128, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Order / Transaction ID (Optional)")]
    public string? OrderTransactionId { get; set; }

    [MaxLength(256, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Checkout or PayPal Email (Optional)")]
    public string? CheckoutEmail { get; set; }

    [MaxLength(64, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Device ID or Last 4 of Activation Code (Optional)")]
    public string? DeviceOrCodeHint { get; set; }

    [Required(ErrorMessage = "The {0} is required.")]
    [MaxLength(8000, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Problem Description")]
    public string Content { get; set; } = string.Empty;

    [MaxLength(300)]
    [Display(Name = "Attachment (Optional)")]
    public string? AttachmentPath { get; set; }

    public SupportQuotaSummary Quota { get; set; } = new(
        false,
        null,
        null,
        null,
        0,
        SupportTicketService.AnnualUrgentQuota,
        0,
        SupportTicketService.AnnualStandardQuota);

    public List<LicenseActivation> Devices { get; set; } = [];

    public double EscalationHours { get; set; } = 8;

    public string UploadSubfolder { get; set; } = SupportTicketService.AttachmentSubfolder;

    public string? ErrorMessage { get; set; }
}
