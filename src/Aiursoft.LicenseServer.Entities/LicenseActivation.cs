using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Aiursoft.LicenseServer.Entities;

public class LicenseActivation
{
    [Key]
    public int Id { get; set; }

    public int LicenseCodeId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(LicenseCodeId))]
    public LicenseCode LicenseCode { get; set; } = null!;

    [MaxLength(128)]
    public string HardwareFingerprintHash { get; set; } = string.Empty;

    [MaxLength(128)]
    public string BoardModelHash { get; set; } = string.Empty;

    [MaxLength(256)]
    public string MotherboardModel { get; set; } = string.Empty;

    [MaxLength(256)]
    public string Hostname { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? Nickname { get; set; }

    [MaxLength(64)]
    public string LastIpAddress { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;

    public DateTime FirstActivatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime LastActivatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? DeletedAtUtc { get; set; }
}
