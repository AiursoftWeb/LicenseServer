using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Aiursoft.LicenseServer.Entities;

public class OrderClaimChallenge
{
    [Key]
    public int Id { get; set; }

    public int CommerceOrderId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(CommerceOrderId))]
    public CommerceOrder? CommerceOrder { get; set; }

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    [JsonIgnore]
    [ForeignKey(nameof(UserId))]
    public User? User { get; set; }

    [Required]
    [MaxLength(256)]
    public string TargetEmail { get; set; } = string.Empty;

    [Required]
    [MaxLength(32)]
    public string CodeSalt { get; set; } = string.Empty;

    [Required]
    [MaxLength(64)]
    public string CodeHash { get; set; } = string.Empty;

    public int AttemptCount { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? ConsumedAtUtc { get; set; }
}
