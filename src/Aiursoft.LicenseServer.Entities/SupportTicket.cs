using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Aiursoft.LicenseServer.Entities;

public enum SupportTicketCategory
{
    Technical = 0,
    BillingAndAccount = 1
}

public enum SupportTicketPriority
{
    Standard = 0,
    Urgent = 1
}

public enum SupportTicketStatus
{
    Open = 0,
    InProgress = 1,
    WaitingForCustomer = 2,
    Resolved = 3,
    Closed = 4
}

public class SupportTicket
{
    public const string Sev1 = "sev1";
    public const string Sev2 = "sev2";
    public const string Sev3 = "sev3";

    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(32)]
    public string TicketNumber { get; set; } = string.Empty;

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    [JsonIgnore]
    [ForeignKey(nameof(UserId))]
    public User? User { get; set; }

    public int? LicenseActivationId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(LicenseActivationId))]
    public LicenseActivation? LicenseActivation { get; set; }

    public SupportTicketCategory Category { get; set; } = SupportTicketCategory.Technical;

    public SupportTicketPriority Priority { get; set; } = SupportTicketPriority.Standard;

    public SupportTicketStatus Status { get; set; } = SupportTicketStatus.Open;

    [Required]
    [MaxLength(200)]
    public string Subject { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? SystemVersion { get; set; }

    [MaxLength(128)]
    public string? OrderTransactionId { get; set; }

    [MaxLength(256)]
    public string? CheckoutEmail { get; set; }

    [MaxLength(64)]
    public string? DeviceOrCodeHint { get; set; }

    [MaxLength(16)]
    public string? CustomerLocale { get; set; }

    [MaxLength(450)]
    public string? AssignedToUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(AssignedToUserId))]
    public User? AssignedToUser { get; set; }

    public DateTime SupportYearStartUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? FirstAgentReplyAtUtc { get; set; }

    /// <summary>
    /// Timestamp when the ticket entered a state waiting for support staff attention
    /// (initial creation or customer follow-up). Cleared once staff responds or moves
    /// the ticket out of Open.
    /// </summary>
    public DateTime? AwaitingSupportSinceUtc { get; set; }

    [Required]
    [MaxLength(16)]
    public string AlertCenterLevel { get; set; } = Sev3;

    public bool IsEscalated { get; set; }

    public DateTime? EscalatedAtUtc { get; set; }

    public Guid? AlertCenterIncidentId { get; set; }

    public Guid? AlertCenterReportId { get; set; }

    public DateTime? AlertCenterLastSyncedAtUtc { get; set; }

    [MaxLength(500)]
    public string? AlertCenterLastError { get; set; }

    public DateTime? ResolvedAtUtc { get; set; }

    public DateTime? ClosedAtUtc { get; set; }

    [InverseProperty(nameof(SupportTicketMessage.SupportTicket))]
    public ICollection<SupportTicketMessage> Messages { get; init; } = new List<SupportTicketMessage>();

    public static string GetInitialSeverity(SupportTicketPriority priority) =>
        priority == SupportTicketPriority.Urgent ? Sev2 : Sev3;

    public static string GetInitialSeverity(SupportTicketCategory category, SupportTicketPriority priority) =>
        category == SupportTicketCategory.BillingAndAccount ? Sev3 : GetInitialSeverity(priority);

    public static string GetEscalatedSeverity(SupportTicketPriority priority) =>
        priority == SupportTicketPriority.Urgent ? Sev1 : Sev2;
}
