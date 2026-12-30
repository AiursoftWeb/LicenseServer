using System.ComponentModel.DataAnnotations;

namespace Aiursoft.LicenseServer.Entities;

/// <summary>
/// Post-refund feedback submitted through a single-use refund link.
/// This table stores feedback without order ID, user ID, billing email, or IP address fields.
/// </summary>
public class RefundFeedback
{
    [Key]
    public int Id { get; set; }

    public DateTime SubmittedAtUtc { get; set; } = DateTime.UtcNow;

    [MaxLength(16)]
    public string? Locale { get; set; }

    [MaxLength(500)]
    public string ReasonTags { get; set; } = string.Empty;

    [MaxLength(5000)]
    public string Comment { get; set; } = string.Empty;

    [MaxLength(256)]
    public string? OptionalContactEmail { get; set; }
}
