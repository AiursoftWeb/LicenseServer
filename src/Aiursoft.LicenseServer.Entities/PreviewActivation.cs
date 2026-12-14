using System.ComponentModel.DataAnnotations;

namespace Aiursoft.LicenseServer.Entities;

public class PreviewActivation
{
    [Key]
    public int Id { get; set; }

    [MaxLength(128)]
    public string HardwareFingerprintHash { get; set; } = string.Empty;

    [MaxLength(128)]
    public string BoardModelHash { get; set; } = string.Empty;

    [MaxLength(256)]
    public string MotherboardModel { get; set; } = string.Empty;

    [MaxLength(256)]
    public string Hostname { get; set; } = string.Empty;

    [MaxLength(64)]
    public string LastIpAddress { get; set; } = string.Empty;

    public int ActivationCount { get; set; } = 1;

    public DateTime FirstActivatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime LastActivatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAtUtc { get; set; }
}
