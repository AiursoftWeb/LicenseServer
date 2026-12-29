using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Commerce;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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
    public void BuildFulfillmentEmail_ForGuestSandboxOrder_IncludesCodeSandboxNoticeAndEssentialLinks()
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
        Assert.Contains("https://docs.anduinos.com", email.HtmlBody);
        Assert.Contains("https://www.anduinos.com", email.TextBody);
        Assert.Contains("https://www.anduinos.com", email.HtmlBody);
        Assert.Contains("https://licenses.anduinos.com/Benefits", email.TextBody);
        Assert.Contains("https://licenses.anduinos.com/Benefits", email.HtmlBody);
        Assert.Contains("https://licenses.anduinos.com/MyLicenses?redeem=true", email.TextBody);
        Assert.Contains("https://licenses.anduinos.com/MyLicenses?redeem=true", email.HtmlBody);
        Assert.DoesNotContain("Linked to your Aiursoft account", email.HtmlBody);
        Assert.Contains("Paddle", email.HtmlBody);
        Assert.Contains("AIURSOFT LIMITED", email.HtmlBody);
        Assert.Contains("https://paddle.net/", email.TextBody);
        Assert.Contains("https://www.anduinos.com/terms.html", email.HtmlBody);
        Assert.Contains("https://www.anduinos.com/refund.html", email.HtmlBody);
    }

    [TestMethod]
    public void UserBindToken_ComputeAndVerify_ShouldEnforceConstantTimeHmacMatch()
    {
        const string secret = "pdl_ntfset_bind_token_test_secret";
        const string userId = "user-abc-123";

        Assert.IsNull(PaddleWebhookService.ComputeUserBindToken(null, secret));
        Assert.IsNull(PaddleWebhookService.ComputeUserBindToken(userId, ""));

        var token = PaddleWebhookService.ComputeUserBindToken(userId, secret);
        Assert.IsNotNull(token);
        Assert.AreEqual(64, token.Length);
        Assert.IsTrue(PaddleWebhookService.VerifyUserBindToken(userId, token, secret));
        Assert.IsFalse(PaddleWebhookService.VerifyUserBindToken("other-user", token, secret));
        Assert.IsFalse(PaddleWebhookService.VerifyUserBindToken(userId, token + "0", secret));
        Assert.IsFalse(PaddleWebhookService.VerifyUserBindToken(userId, token, "wrong-secret"));
    }

    [TestMethod]
    public void BuildFulfillmentEmail_ForLiveSignedInOrder_OmitsSandboxNoticeAndShowsLinkedAccountRow()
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
        Assert.Contains("https://licenses.anduinos.com/MyLicenses", email.TextBody);
        Assert.Contains("https://licenses.anduinos.com/MyLicenses", email.HtmlBody);
        Assert.DoesNotContain("https://licenses.anduinos.com/MyLicenses?redeem=true", email.TextBody);
        Assert.DoesNotContain("https://licenses.anduinos.com/MyLicenses?redeem=true", email.HtmlBody);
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

    [TestMethod]
    public void NormalizeLocale_ShouldMapSupportedTagsAndRejectInvalidInput()
    {
        Assert.AreEqual("zh-CN", OrderEmailService.NormalizeLocale("zh-CN"));
        Assert.AreEqual("zh-CN", OrderEmailService.NormalizeLocale("zh_Hans"));
        Assert.AreEqual("zh-CN", OrderEmailService.NormalizeLocale("zh-Hans-CN"));
        Assert.AreEqual("zh-HK", OrderEmailService.NormalizeLocale("zh-HK"));
        Assert.AreEqual("zh-TW", OrderEmailService.NormalizeLocale("zh-TW"));
        Assert.AreEqual("zh-TW", OrderEmailService.NormalizeLocale("zh-Hant"));
        Assert.AreEqual("ja-JP", OrderEmailService.NormalizeLocale("ja"));
        Assert.AreEqual("ja-JP", OrderEmailService.NormalizeLocale("ja-JP"));
        Assert.AreEqual("ar-SA", OrderEmailService.NormalizeLocale("ar"));
        Assert.AreEqual("pt-BR", OrderEmailService.NormalizeLocale("pt-BR"));
        Assert.AreEqual("pt-PT", OrderEmailService.NormalizeLocale("pt"));
        Assert.AreEqual("en-GB", OrderEmailService.NormalizeLocale("en-GB"));
        Assert.AreEqual("en-US", OrderEmailService.NormalizeLocale("en"));
        Assert.IsNull(OrderEmailService.NormalizeLocale(null));
        Assert.IsNull(OrderEmailService.NormalizeLocale(""));
        Assert.IsNull(OrderEmailService.NormalizeLocale("../../etc/passwd"));
        Assert.IsNull(OrderEmailService.NormalizeLocale("xx-ZZ"));
    }

    [TestMethod]
    public void BuildFulfillmentEmail_WithResxLocalizer_ShouldRenderLocalizedZhCnJaJpAndArSaRtl()
    {
        var factory = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }),
            NullLoggerFactory.Instance);
        var localizer = factory.Create(typeof(OrderEmailService));

        var codes = new List<LicenseCode>
        {
            new()
            {
                Id = 10,
                Code = "ABCDE12345FGHIJ67890",
                Status = LicenseCodeStatus.Issued,
                SupportExpiresAtUtc = new DateTime(2027, 12, 25, 0, 0, 0, DateTimeKind.Utc)
            }
        };

        CommerceOrder MakeOrder(string? locale, CommerceEnvironment env = CommerceEnvironment.Live) => new()
        {
            Id = 99,
            Environment = env,
            Channel = LicenseIssueChannel.Paddle,
            ProviderTransactionId = "txn_01i18n_test",
            CustomerEmail = "buyer@example.com",
            CustomerLocale = locale,
            Quantity = 1,
            TotalMinor = 2900,
            CurrencyCode = "USD",
            SellerParty = "Paddle",
            OurLegalEntity = "AIURSOFT LIMITED"
        };

        // 1. Simplified Chinese (zh-CN) with bound account (no mixed ASCII trailing period on CJK text)
        var zhOrder = MakeOrder("zh-CN");
        zhOrder.UserId = "user-zh-1";
        var zhEmail = OrderEmailService.BuildFulfillmentEmail(zhOrder, codes, "https://licenses.anduinos.com", localizer, "AnduinOS License Center");
        Assert.AreEqual("zh-CN", zhEmail.CultureName);
        Assert.AreEqual("AnduinOS 许可中心", zhEmail.FromDisplayName);
        Assert.AreEqual("您的 AnduinOS 2 Pro 激活码", zhEmail.Subject);
        Assert.Contains("<title>您的 AnduinOS 2 Pro 激活码</title>", zhEmail.HtmlBody);
        Assert.Contains("display:none;max-height:0;overflow:hidden;opacity:0;mso-hide:all;", zhEmail.HtmlBody);
        Assert.Contains("lang=\"zh-CN\" dir=\"ltr\"", zhEmail.HtmlBody);
        Assert.Contains("订单摘要", zhEmail.HtmlBody);
        Assert.Contains("安装指南", zhEmail.TextBody);
        Assert.Contains("账户: 已关联至您的 Aiursoft 账户", zhEmail.TextBody);
        Assert.DoesNotContain("账户: 已关联至您的 Aiursoft 账户.", zhEmail.TextBody);
        Assert.Contains("ABCDE-12345-FGHIJ-67890", zhEmail.HtmlBody);

        // Custom admin-configured FromDisplayName must be preserved verbatim
        var customFromEmail = OrderEmailService.BuildFulfillmentEmail(zhOrder, codes, "https://licenses.anduinos.com", localizer, "Custom Brand Support");
        Assert.AreEqual("Custom Brand Support", customFromEmail.FromDisplayName);

        // 2. Japanese (ja-JP) with Sandbox prefix
        var jaEmail = OrderEmailService.BuildFulfillmentEmail(MakeOrder("ja-JP", CommerceEnvironment.Sandbox), codes, "https://licenses.anduinos.com", localizer);
        Assert.AreEqual("ja-JP", jaEmail.CultureName);
        Assert.AreEqual("AnduinOS ライセンスセンター", jaEmail.FromDisplayName);
        Assert.AreEqual("[サンドボックステスト] AnduinOS 2 Pro アクティベーションコードのご案内", jaEmail.Subject);
        Assert.Contains("lang=\"ja-JP\" dir=\"ltr\"", jaEmail.HtmlBody);
        Assert.Contains("注文概要", jaEmail.HtmlBody);
        Assert.Contains("インストールガイド", jaEmail.TextBody);

        // 3. Arabic (ar-SA) with full RTL layout and right-anchored LTR code isolation
        var arEmail = OrderEmailService.BuildFulfillmentEmail(MakeOrder("ar-SA"), codes, "https://licenses.anduinos.com", localizer);
        Assert.AreEqual("ar-SA", arEmail.CultureName);
        Assert.AreEqual("مركز تراخيص AnduinOS", arEmail.FromDisplayName);
        Assert.AreEqual("رمز تفعيل AnduinOS 2 Pro الخاص بك", arEmail.Subject);
        Assert.Contains("lang=\"ar-SA\" dir=\"rtl\"", arEmail.HtmlBody);
        Assert.Contains("border-right:4px solid #175cd3", arEmail.HtmlBody);
        Assert.Contains("text-align:right;unicode-bidi:isolate;", arEmail.HtmlBody);
        Assert.Contains("dir=\"ltr\"", arEmail.HtmlBody);
        Assert.Contains("ملخص الطلب", arEmail.HtmlBody);
        Assert.Contains("ABCDE-12345-FGHIJ-67890", arEmail.HtmlBody);

        // 4. Multi-code (Quantity = 2) localized order in German uses plural subject/heading and renders both codes
        var deOrder = MakeOrder("de-DE");
        deOrder.Quantity = 2;
        var multiCodes = new List<LicenseCode>
        {
            codes[0],
            new()
            {
                Id = 11,
                Code = "98765ZYXWV43210TSRQP",
                Status = LicenseCodeStatus.Issued,
                SupportExpiresAtUtc = new DateTime(2027, 12, 25, 0, 0, 0, DateTimeKind.Utc)
            }
        };
        var deEmail = OrderEmailService.BuildFulfillmentEmail(deOrder, multiCodes, "https://licenses.anduinos.com", localizer);
        Assert.AreEqual("de-DE", deEmail.CultureName);
        Assert.AreEqual("AnduinOS Lizenz-Center", deEmail.FromDisplayName);
        Assert.AreEqual("Ihre Aktivierungscodes für AnduinOS 2 Pro", deEmail.Subject);
        Assert.Contains("Ihre Aktivierungscodes", deEmail.HtmlBody);
        Assert.Contains("ABCDE-12345-FGHIJ-67890", deEmail.HtmlBody);
        Assert.Contains("98765-ZYXWV-43210-TSRQP", deEmail.HtmlBody);

        // 5. Null / unknown locale cleanly falls back to English
        var enEmail = OrderEmailService.BuildFulfillmentEmail(MakeOrder(null), codes, "https://licenses.anduinos.com", localizer);
        Assert.AreEqual("en-US", enEmail.CultureName);
        Assert.AreEqual("AnduinOS License Center", enEmail.FromDisplayName);
        Assert.AreEqual("Your AnduinOS 2 Pro Activation Code", enEmail.Subject);
        Assert.Contains("lang=\"en-US\" dir=\"ltr\"", enEmail.HtmlBody);
        Assert.Contains("Order Summary", enEmail.HtmlBody);

        // 6. Guest order with signed emailClaimToken embeds ?emailClaim={orderId}.{token} and localized note
        const string signedToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var guestSignedEmail = OrderEmailService.BuildFulfillmentEmail(
            MakeOrder("fr-FR"),
            codes,
            "https://licenses.anduinos.com",
            localizer,
            emailClaimToken: signedToken);
        Assert.Contains($"https://licenses.anduinos.com/MyLicenses?emailClaim=99.{signedToken}", guestSignedEmail.HtmlBody);
        Assert.Contains($"https://licenses.anduinos.com/MyLicenses?emailClaim=99.{signedToken}", guestSignedEmail.TextBody);
        Assert.Contains("Acheté sans connexion", guestSignedEmail.TextBody);

        // 7. Localized 6-digit OTP emails render cleanly (including ar-SA RTL with dir="ltr" code)
        var zhOtp = OrderEmailService.BuildOrderClaimOtpEmail(
            "buyer@example.com", "482910", "anduinos-pro-2", new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc), "zh-CN", isSandbox: false, localizer);
        Assert.AreEqual("您的订单验证码", zhOtp.Subject);
        Assert.Contains("482910", zhOtp.HtmlBody);
        Assert.Contains("10 分钟", zhOtp.HtmlBody);

        var arOtp = OrderEmailService.BuildOrderClaimOtpEmail(
            "buyer@example.com", "739201", "anduinos-pro-2", new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc), "ar-SA", isSandbox: false, localizer);
        Assert.Contains("lang=\"ar-SA\" dir=\"rtl\"", arOtp.HtmlBody);
        Assert.Contains("border-right:4px solid #175cd3", arOtp.HtmlBody);
        Assert.Contains("dir=\"ltr\"", arOtp.HtmlBody);
        Assert.Contains("739201", arOtp.HtmlBody);
    }
}
