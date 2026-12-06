using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Aiursoft.LicenseServer.Entities;

public enum LicenseCodeStatus
{
    InStock = 0,
    Issued = 1,
    Revoked = 2,
    Refunded = 3
}

public enum LicenseIssueChannel
{
    None = 0,
    Website = 1,
    Paddle = 2,
    Taobao = 3,
    Amazon = 4,
    Gift = 5,
    Internal = 6
}

public class LicenseCode
{
    [Key]
    public int Id { get; set; }

    [MaxLength(32)]
    public string Code { get; set; } = string.Empty;

    public long Hash64 { get; set; }

    [MaxLength(64)]
    public string ProductEdition { get; set; } = "anduinos-pro-2";

    public LicenseCodeStatus Status { get; set; } = LicenseCodeStatus.InStock;

    public LicenseIssueChannel Channel { get; set; } = LicenseIssueChannel.None;

    public int MaxActiveDevices { get; set; } = 7;

    public int MaxLifetimeDevices { get; set; } = 45;

    [MaxLength(450)]
    public string? OwnerUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(OwnerUserId))]
    public User? OwnerUser { get; set; }

    public DateTime? BoundAtUtc { get; set; }

    public DateTime? IssuedAtUtc { get; set; }

    [MaxLength(450)]
    public string? IssuedByUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(IssuedByUserId))]
    public User? IssuedByUser { get; set; }

    [MaxLength(256)]
    public string? RecipientNote { get; set; }

    [MaxLength(128)]
    public string? ExternalOrderId { get; set; }

    public int? CommerceOrderId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(CommerceOrderId))]
    public CommerceOrder? CommerceOrder { get; set; }

    [MaxLength(500)]
    public string? IssueReason { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    [MaxLength(500)]
    public string? RevokedReason { get; set; }

    public DateTime? FirstActivatedAtUtc { get; set; }

    public DateTime? SupportStartAtUtc { get; set; }

    public DateTime? SupportExpiresAtUtc { get; set; }

    [InverseProperty(nameof(LicenseActivation.LicenseCode))]
    public ICollection<LicenseActivation> Activations { get; init; } = new List<LicenseActivation>();

    [InverseProperty(nameof(LicenseAuditLog.LicenseCode))]
    public ICollection<LicenseAuditLog> AuditLogs { get; init; } = new List<LicenseAuditLog>();
}
