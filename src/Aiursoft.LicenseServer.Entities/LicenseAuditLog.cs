using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Aiursoft.LicenseServer.Entities;

public class LicenseAuditLog
{
    [Key]
    public int Id { get; set; }

    public int LicenseCodeId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(LicenseCodeId))]
    public LicenseCode LicenseCode { get; set; } = null!;

    [MaxLength(64)]
    public string Action { get; set; } = string.Empty;

    [MaxLength(450)]
    public string? ActorUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ActorUserId))]
    public User? ActorUser { get; set; }

    [MaxLength(1000)]
    public string Detail { get; set; } = string.Empty;

    [MaxLength(64)]
    public string? IpAddress { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
