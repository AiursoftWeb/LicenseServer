using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Aiursoft.LicenseServer.Entities;

public enum CommerceEnvironment
{
    Sandbox = 0,
    Live = 1
}

public enum CommerceOrderStatus
{
    Pending = 0,
    Paid = 1,
    Fulfilled = 2,
    PartiallyRefunded = 3,
    Refunded = 4,
    Canceled = 5,
    FulfillmentFailed = 6
}

public class CommerceOrder
{
    [Key]
    public int Id { get; set; }

    public CommerceEnvironment Environment { get; set; } = CommerceEnvironment.Sandbox;

    public LicenseIssueChannel Channel { get; set; } = LicenseIssueChannel.Paddle;

    [MaxLength(64)]
    public string ChannelAccount { get; set; } = string.Empty;

    [MaxLength(64)]
    public string SalesOfferCode { get; set; } = "GLOBAL_PADDLE_PRO_2";

    [MaxLength(128)]
    public string SellerParty { get; set; } = "Paddle";

    [MaxLength(128)]
    public string OurLegalEntity { get; set; } = "AIURSOFT LIMITED";

    [MaxLength(128)]
    public string ProviderTransactionId { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? ProviderCustomerId { get; set; }

    [MaxLength(128)]
    public string? ProviderPriceId { get; set; }

    [MaxLength(128)]
    public string? ProviderInvoiceNumber { get; set; }

    [MaxLength(64)]
    public string ProductEdition { get; set; } = "anduinos-pro-2";

    public int Quantity { get; set; } = 1;

    [MaxLength(450)]
    public string? UserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(UserId))]
    public User? User { get; set; }

    [MaxLength(256)]
    public string? CustomerEmail { get; set; }

    [MaxLength(256)]
    public string? PayerEmail { get; set; }

    [MaxLength(16)]
    public string? BillingCountry { get; set; }

    [MaxLength(16)]
    public string? CustomerLocale { get; set; }

    [MaxLength(16)]
    public string CurrencyCode { get; set; } = "USD";

    public long SubtotalMinor { get; set; }

    public long DiscountMinor { get; set; }

    public long TaxMinor { get; set; }

    public long TotalMinor { get; set; }

    public long? FeeMinor { get; set; }

    public long? EarningsMinor { get; set; }

    public long RefundedMinor { get; set; }

    public CommerceOrderStatus Status { get; set; } = CommerceOrderStatus.Pending;

    [MaxLength(128)]
    public string? LastAdjustmentId { get; set; }

    [MaxLength(128)]
    public string? LastEventId { get; set; }

    [MaxLength(64)]
    public string? ClaimTokenHash { get; set; }

    [MaxLength(64)]
    public string? EmailClaimTokenHash { get; set; }

    [MaxLength(64)]
    public string? RefundFeedbackTokenHash { get; set; }

    public DateTime? RefundFeedbackTokenExpiresAtUtc { get; set; }

    public DateTime? RefundFeedbackSubmittedAtUtc { get; set; }

    public DateTime? RefundApologyEmailSentAtUtc { get; set; }

    [MaxLength(500)]
    public string? RefundApologyEmailError { get; set; }

    public DateTime? DeliveryEmailSentAtUtc { get; set; }

    [MaxLength(500)]
    public string? DeliveryEmailError { get; set; }

    [MaxLength(500)]
    public string? FulfillmentError { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? PaidAtUtc { get; set; }

    public DateTime? FulfilledAtUtc { get; set; }

    public DateTime? RefundedAtUtc { get; set; }

    [InverseProperty(nameof(LicenseCode.CommerceOrder))]
    public ICollection<LicenseCode> LicenseCodes { get; init; } = new List<LicenseCode>();
}
