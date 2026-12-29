using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Aiursoft.LicenseServer.Entities;

public class UserDismissedOrderClaim
{
    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    [JsonIgnore]
    [ForeignKey(nameof(UserId))]
    public User? User { get; set; }

    public int CommerceOrderId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(CommerceOrderId))]
    public CommerceOrder? CommerceOrder { get; set; }

    public DateTime DismissedAtUtc { get; set; } = DateTime.UtcNow;
}
