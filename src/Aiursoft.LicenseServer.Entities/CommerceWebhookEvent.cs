using System.ComponentModel.DataAnnotations;

namespace Aiursoft.LicenseServer.Entities;

public enum WebhookEventStatus
{
    Received = 0,
    Processed = 1,
    Ignored = 2,
    Failed = 3
}

public class CommerceWebhookEvent
{
    [Key]
    public int Id { get; set; }

    public CommerceEnvironment Environment { get; set; } = CommerceEnvironment.Sandbox;

    public LicenseIssueChannel Channel { get; set; } = LicenseIssueChannel.Paddle;

    [MaxLength(128)]
    public string EventId { get; set; } = string.Empty;

    [MaxLength(128)]
    public string EventType { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? NotificationId { get; set; }

    [MaxLength(128)]
    public string? ProviderTransactionId { get; set; }

    [MaxLength(128)]
    public string? ProviderAdjustmentId { get; set; }

    public DateTime? OccurredAtUtc { get; set; }

    public DateTime ReceivedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? ProcessedAtUtc { get; set; }

    public WebhookEventStatus Status { get; set; } = WebhookEventStatus.Received;

    [MaxLength(1000)]
    public string? ProcessingNote { get; set; }

    public string RawPayload { get; set; } = string.Empty;
}
