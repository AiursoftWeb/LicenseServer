using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Aiursoft.LicenseServer.Entities;

public class SupportTicketMessage
{
    [Key]
    public int Id { get; set; }

    public int SupportTicketId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(SupportTicketId))]
    public SupportTicket? SupportTicket { get; set; }

    [MaxLength(450)]
    public string? AuthorUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(AuthorUserId))]
    public User? AuthorUser { get; set; }

    [Required]
    [MaxLength(256)]
    public string AuthorDisplayNameSnapshot { get; set; } = string.Empty;

    public bool IsFromStaff { get; set; }

    public bool IsInternalNote { get; set; }

    [Required]
    [MaxLength(8000)]
    public string Content { get; set; } = string.Empty;

    [MaxLength(300)]
    public string? AttachmentPath { get; set; }

    [MaxLength(256)]
    public string? AttachmentFileName { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
