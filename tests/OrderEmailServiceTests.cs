using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Commerce;

namespace Aiursoft.LicenseServer.Tests;

[TestClass]
public class OrderEmailServiceTests
{
    [TestMethod]
    public void ClaimToken_HashAndVerify_ShouldEnforceLengthAndConstantTimeMatch()
    {
        Assert.IsNull(PaddleWebhookService.ComputeClaimTokenHash(null));
        Assert.IsNull(PaddleWebhookService.ComputeClaimTokenHash(""));
        Assert.IsNull(PaddleWebhookService.ComputeClaimTokenHash("too-short-token"));

        const string token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var hash = PaddleWebhookService.ComputeClaimTokenHash(token);
        Assert.IsNotNull(hash);
        Assert.AreEqual(64, hash.Length);
        Assert.IsTrue(PaddleWebhookService.VerifyClaimToken(hash, token));
        Assert.IsFalse(PaddleWebhookService.VerifyClaimToken(hash, token + "x"));
        Assert.IsFalse(PaddleWebhookService.VerifyClaimToken(hash, "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"));
        Assert.IsFalse(PaddleWebhookService.VerifyClaimToken(null, token));
    }

    [TestMethod]
    public void BuildFulfillmentEmail_ForGuestSandboxOrder_IncludesCodeSandboxNoticeAndNoAccountGuidance()
    {
        var order = new CommerceOrder
        {
            Id = 42,
            Environment = CommerceEnvironment.Sandbox,
            Channel = LicenseIssueChannel.Paddle,
            ProviderTransactionId = "txn_01guest_test",
            ProviderInvoiceNumber = "INV-2026-999",
            CustomerEmail = "guest@example.com",
            Quantity = 1,
            TotalMinor = 2900,
            CurrencyCode = "USD",
            SellerParty = "Paddle",
            OurLegalEntity = "AIURSOFT LIMITED",
            UserId = null
        };

        var codes = new List<LicenseCode>
        {
            new()
            {
                Id = 1,
                Code = "ABCDE12345FGHIJ67890",
                Status = LicenseCodeStatus.Issued,
                SupportExpiresAtUtc = new DateTime(2027, 12, 6, 0, 0, 0, DateTimeKind.Utc)
            }
        };

        var email = OrderEmailService.BuildFulfillmentEmail(order, codes, "https://licenses.anduinos.com");

        Assert.AreEqual("guest@example.com", email.ToAddress);
        Assert.Contains("[Sandbox Test]", email.Subject);
        Assert.Contains("ABCDE-12345-FGHIJ-67890", email.TextBody);
        Assert.Contains("ABCDE-12345-FGHIJ-67890", email.HtmlBody);
        Assert.Contains("txn_01guest_test", email.TextBody);
        Assert.Contains("INV-2026-999", email.HtmlBody);
        Assert.Contains("No account required", email.HtmlBody);
        Assert.Contains("Redeem Activation Code", email.HtmlBody);
        Assert.Contains("Paddle", email.HtmlBody);
        Assert.Contains("AIURSOFT LIMITED", email.HtmlBody);
    }

    [TestMethod]
    public void BuildFulfillmentEmail_ForLiveSignedInOrder_OmitsSandboxNoticeAndShowsLinkedAccountMessage()
    {
        var order = new CommerceOrder
        {
            Id = 43,
            Environment = CommerceEnvironment.Live,
            Channel = LicenseIssueChannel.Paddle,
            ProviderTransactionId = "txn_01live_test",
            CustomerEmail = "buyer@example.com",
            Quantity = 1,
            TotalMinor = 2900,
            CurrencyCode = "USD",
            SellerParty = "Paddle",
            OurLegalEntity = "AIURSOFT LIMITED",
            UserId = "user-123"
        };

        var codes = new List<LicenseCode>
        {
            new()
            {
                Id = 2,
                Code = "98765ZYXWV43210TSRQP",
                Status = LicenseCodeStatus.Issued,
                SupportExpiresAtUtc = new DateTime(2027, 12, 6, 0, 0, 0, DateTimeKind.Utc)
            }
        };

        var email = OrderEmailService.BuildFulfillmentEmail(order, codes, "https://licenses.anduinos.com");

        Assert.AreEqual("Your AnduinOS 2 Pro Activation Code", email.Subject);
        Assert.DoesNotContain("SANDBOX", email.TextBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("98765-ZYXWV-43210-TSRQP", email.HtmlBody);
        Assert.Contains("Linked to your Aiursoft account", email.HtmlBody);
    }

    [TestMethod]
    public void SmtpSettings_IsConfigured_ValidatesRequiredFields()
    {
        var configured = new SmtpSettings(
            Enabled: true,
            Host: "mail.aiursoft.com",
            Port: 587,
            EnableSsl: true,
            Username: "service@aiursoft.com",
            Password: "secret",
            FromAddress: "service@aiursoft.com",
            FromDisplayName: "AnduinOS License Center");
        Assert.IsTrue(configured.IsConfigured);

        var disabled = configured with { Enabled = false };
        Assert.IsFalse(disabled.IsConfigured);

        var missingHost = configured with { Host = "" };
        Assert.IsFalse(missingHost.IsConfigured);

        var missingPasswordWithUsername = configured with { Password = "" };
        Assert.IsFalse(missingPasswordWithUsername.IsConfigured);

        var unauthenticatedRelay = configured with { Username = "", Password = "" };
        Assert.IsTrue(unauthenticatedRelay.IsConfigured);
    }
}
