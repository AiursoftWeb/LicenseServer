using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
[DoNotParallelize]
public partial class GuestOrderClaimTests : TestBase
{
    private sealed class FakeSmtpSettingsProvider : ISmtpSettingsProvider
    {
        public Task<SmtpSettings> GetAsync() => Task.FromResult(new SmtpSettings(
            Enabled: true,
            Host: "smtp.test.local",
            Port: 587,
            EnableSsl: true,
            Username: "u",
            Password: "p",
            FromAddress: "service@aiursoft.com",
            FromDisplayName: "AnduinOS License Center"));
    }

    private sealed class RecordingSmtpTransport : ISmtpEmailTransport
    {
        public List<EmailMessagePayload> Sent { get; } = [];

        public Task SendAsync(SmtpSettings settings, EmailMessagePayload payload, CancellationToken cancellationToken = default)
        {
            Sent.Add(payload);
            return Task.CompletedTask;
        }
    }

    private static GuestOrderClaimService BuildClaimService(
        IServiceProvider sp,
        RecordingSmtpTransport transport)
    {
        var db = sp.GetRequiredService<TemplateDbContext>();
        var globalSettings = sp.GetRequiredService<GlobalSettingsService>();
        var factory = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }),
            NullLoggerFactory.Instance);
        var localizer = new StringLocalizer<OrderEmailService>(factory);
        var emailService = new OrderEmailService(
            new FakeSmtpSettingsProvider(),
            transport,
            globalSettings,
            localizer,
            NullLogger<OrderEmailService>.Instance);
        return new GuestOrderClaimService(db, emailService, NullLogger<GuestOrderClaimService>.Instance);
    }

    private readonly List<int> _touchedLicenseIds = [];
    private readonly List<int> _createdOrderIds = [];
    private readonly List<string> _createdUserIds = [];

    [TestCleanup]
    public override async Task CleanServer()
    {
        if (Server != null)
        {
            using var scope = Server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            if (_createdOrderIds.Count > 0)
            {
                var challenges = await db.OrderClaimChallenges
                    .Where(c => _createdOrderIds.Contains(c.CommerceOrderId))
                    .ToListAsync();
                db.OrderClaimChallenges.RemoveRange(challenges);

                var dismissals = await db.UserDismissedOrderClaims
                    .Where(d => _createdOrderIds.Contains(d.CommerceOrderId))
                    .ToListAsync();
                db.UserDismissedOrderClaims.RemoveRange(dismissals);
            }

            if (_touchedLicenseIds.Count > 0)
            {
                var activations = await db.LicenseActivations
                    .Where(a => _touchedLicenseIds.Contains(a.LicenseCodeId))
                    .ToListAsync();
                db.LicenseActivations.RemoveRange(activations);

                var logs = await db.LicenseAuditLogs
                    .Where(l => _touchedLicenseIds.Contains(l.LicenseCodeId))
                    .ToListAsync();
                db.LicenseAuditLogs.RemoveRange(logs);

                var licenses = await db.LicenseCodes
                    .Where(c => _touchedLicenseIds.Contains(c.Id))
                    .ToListAsync();
                foreach (var lic in licenses)
                {
                    lic.Status = LicenseCodeStatus.InStock;
                    lic.Channel = LicenseIssueChannel.None;
                    lic.CommerceOrderId = null;
                    lic.OwnerUserId = null;
                    lic.IssuedAtUtc = null;
                    lic.IssuedByUserId = null;
                    lic.BoundAtUtc = null;
                    lic.SupportStartAtUtc = null;
                    lic.SupportExpiresAtUtc = null;
                    lic.RevokedAtUtc = null;
                    lic.RevokedReason = null;
                    lic.RecipientNote = null;
                    lic.ExternalOrderId = null;
                    lic.IssueReason = null;
                }
            }

            if (_createdOrderIds.Count > 0)
            {
                var orders = await db.CommerceOrders
                    .Where(o => _createdOrderIds.Contains(o.Id))
                    .ToListAsync();
                db.CommerceOrders.RemoveRange(orders);
            }

            if (_createdUserIds.Count > 0)
            {
                var users = await db.Users
                    .Where(u => _createdUserIds.Contains(u.Id))
                    .ToListAsync();
                db.Users.RemoveRange(users);
            }

            await db.SaveChangesAsync();
        }

        _touchedLicenseIds.Clear();
        _createdOrderIds.Clear();
        _createdUserIds.Clear();
        await base.CleanServer();
    }

    private async Task<(User User, CommerceOrder Order, LicenseCode License, string RawClaimToken, string RawEmailToken)> SeedGuestOrderAsync(
        IServiceProvider sp,
        string tag,
        string customerEmail,
        string? payerEmail,
        string accountEmail,
        CommerceEnvironment env = CommerceEnvironment.Live,
        CommerceOrderStatus status = CommerceOrderStatus.Fulfilled,
        bool withActiveDevice = false)
    {
        var db = sp.GetRequiredService<TemplateDbContext>();
        var userManager = sp.GetRequiredService<UserManager<User>>();
        var licenseService = sp.GetRequiredService<LicenseManagementService>();
        var now = DateTime.UtcNow;

        var user = new User
        {
            UserName = $"claim-{tag}-{Guid.NewGuid():N}"[..24],
            DisplayName = $"Buyer {tag}",
            Email = accountEmail,
            EmailConfirmed = false
        };
        var createRes = await userManager.CreateAsync(user, "Test@123456!");
        Assert.IsTrue(createRes.Succeeded, string.Join(", ", createRes.Errors.Select(e => e.Description)));
        _createdUserIds.Add(user.Id);

        var rawClaimToken = RandomNumberGenerator.GetHexString(64, lowercase: true);
        var rawEmailToken = RandomNumberGenerator.GetHexString(64, lowercase: true);
        var order = new CommerceOrder
        {
            Environment = env,
            Channel = LicenseIssueChannel.Paddle,
            ChannelAccount = "global",
            ProviderTransactionId = $"txn_claim_{tag}_{Guid.NewGuid():N}"[..28],
            ProductEdition = "anduinos-pro-2",
            Quantity = 1,
            UserId = null,
            CustomerEmail = customerEmail,
            PayerEmail = payerEmail,
            CustomerLocale = "fr-FR",
            CurrencyCode = "USD",
            TotalMinor = 2900,
            Status = status,
            ClaimTokenHash = PaddleWebhookService.ComputeClaimTokenHash(rawClaimToken),
            EmailClaimTokenHash = PaddleWebhookService.ComputeClaimTokenHash(rawEmailToken),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            PaidAtUtc = now,
            FulfilledAtUtc = now
        };
        db.CommerceOrders.Add(order);
        await db.SaveChangesAsync();
        _createdOrderIds.Add(order.Id);

        var license = await licenseService.IssueNextCodeAsync(
            channel: LicenseIssueChannel.Paddle,
            issuedByUserId: null,
            commerceOrderId: order.Id);
        _touchedLicenseIds.Add(license.Id);

        if (status == CommerceOrderStatus.Refunded)
        {
            license.Status = LicenseCodeStatus.Refunded;
            await db.SaveChangesAsync();
        }

        if (withActiveDevice)
        {
            db.LicenseActivations.Add(new LicenseActivation
            {
                LicenseCodeId = license.Id,
                HardwareFingerprintHash = $"fp-{Guid.NewGuid():N}",
                BoardModelHash = $"bm-{Guid.NewGuid():N}",
                MotherboardModel = "Surface Go 2",
                Hostname = "portable05",
                IsActive = true,
                FirstActivatedAtUtc = now,
                LastActivatedAtUtc = now
            });
            await db.SaveChangesAsync();
        }

        return (user, order, license, rawClaimToken, rawEmailToken);
    }

    private static string ExtractSixDigitOtp(string textBody)
    {
        var match = SixDigitOtpRegex().Match(textBody);
        Assert.IsTrue(match.Success, $"Could not find 6-digit OTP in email body:\n{textBody}");
        return match.Value;
    }

    [TestMethod]
    public void ExtractPayerEmail_PrefersCapturedPayPalEmail()
    {
        var payload = JObject.Parse("""
            {
              "payments": [
                {
                  "status": "error",
                  "method_details": { "paypal": { "email": "failed.attempt@example.com" } }
                },
                {
                  "status": "captured",
                  "method_details": { "paypal": { "email": "virginio.luison@gmail.com" } }
                }
              ]
            }
            """);

        Assert.AreEqual("virginio.luison@gmail.com", PaddleWebhookService.ExtractPayerEmail(payload));

        var cardOnly = JObject.Parse("""
            {
              "payments": [
                { "status": "captured", "method_details": { "type": "card" } }
              ]
            }
            """);
        Assert.IsNull(PaddleWebhookService.ExtractPayerEmail(cardOnly));
    }

    [TestMethod]
    public async Task LuisonFlow_PayerEmailAutoDiscovery_RequiresOtpAndBindsAtomically()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<TemplateDbContext>();
        var transport = new RecordingSmtpTransport();
        var service = BuildClaimService(sp, transport);

        var (user, order, license, _, _) = await SeedGuestOrderAsync(
            sp,
            tag: "luison",
            customerEmail: "maluiluison@gmail.com",
            payerEmail: "virginio.luison@gmail.com",
            accountEmail: "Virginio.luison@gmail.com",
            withActiveDevice: true);

        // 1. Auto-discovery matches case-insensitively on PayerEmail and masks email (never leaks code).
        var matches = await service.FindEmailMatchedUnclaimedOrdersAsync(user, includeSandbox: false);
        Assert.HasCount(1, matches);
        Assert.AreEqual(order.Id, matches[0].OrderId);
        Assert.IsTrue(matches[0].MatchedViaPayerEmail);
        Assert.AreEqual(1, matches[0].ActiveDeviceCount);
        Assert.AreEqual("v***@gmail.com", matches[0].MaskedEmail);

        // 2. OTP is sent to matched PayerEmail (even though CustomerEmail differs).
        var t0 = DateTime.UtcNow;
        var sendRes = await service.SendClaimOtpAsync(
            user, order.Id, claimToken: null, uiLocale: "fr-FR", includeSandbox: false, nowUtc: t0);
        Assert.IsTrue(sendRes.Success);
        Assert.AreEqual(ClaimOperationStatus.OtpSent, sendRes.Status);
        Assert.HasCount(1, transport.Sent);
        Assert.AreEqual("virginio.luison@gmail.com", transport.Sent[0].ToAddress);
        Assert.AreEqual("fr-FR", transport.Sent[0].CultureName);
        var otp = ExtractSixDigitOtp(transport.Sent[0].TextBody);

        // 3. Verify binds order + license + device atomically and invalidates BOTH token hashes.
        var verifyRes = await service.VerifyClaimOtpAndBindAsync(
            user, order.Id, otp, "127.0.0.1", includeSandbox: false, nowUtc: t0.AddSeconds(30));
        Assert.IsTrue(verifyRes.Success);
        Assert.AreEqual(ClaimOperationStatus.Bound, verifyRes.Status);
        Assert.AreEqual(1, verifyRes.BoundLicenseCount);

        var reloadedOrder = await db.CommerceOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        var reloadedLicense = await db.LicenseCodes.AsNoTracking().SingleAsync(c => c.Id == license.Id);
        Assert.AreEqual(user.Id, reloadedOrder.UserId);
        Assert.IsNull(reloadedOrder.ClaimTokenHash);
        Assert.IsNull(reloadedOrder.EmailClaimTokenHash);
        Assert.AreEqual(user.Id, reloadedLicense.OwnerUserId);
        Assert.IsNotNull(reloadedLicense.BoundAtUtc);
        Assert.IsTrue(await db.LicenseAuditLogs.AnyAsync(l => l.LicenseCodeId == license.Id && l.Action == "ClaimedViaOtp"));
    }

    [TestMethod]
    public async Task BorrowedPcAndOtpLimits_ZeroTheft_MaskedOnlyAndLockout()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<TemplateDbContext>();
        var userManager = sp.GetRequiredService<UserManager<User>>();
        var transport = new RecordingSmtpTransport();
        var service = BuildClaimService(sp, transport);

        var (_, order, _, rawClaimToken, _) = await SeedGuestOrderAsync(
            sp,
            tag: "borrow",
            customerEmail: "owner.buyer@example.com",
            payerEmail: null,
            accountEmail: "real.owner@example.com");

        var thief = new User
        {
            UserName = $"thief-{Guid.NewGuid():N}"[..20],
            DisplayName = "PC Owner",
            Email = "pc.owner@example.net"
        };
        Assert.IsTrue((await userManager.CreateAsync(thief, "Test@123456!")).Succeeded);
        _createdUserIds.Add(thief.Id);

        // Thief opens /MyLicenses on the borrowed PC and submits localStorage hint.
        var inspect = await service.InspectLocalHintsAsync(
            thief,
            [new LocalOrderHintInput(order.ProviderTransactionId, rawClaimToken)],
            includeSandbox: false);
        Assert.HasCount(1, inspect.Hints);
        Assert.AreEqual("o***@example.com", inspect.Hints[0].MaskedEmail);
        Assert.IsFalse(inspect.Hints[0].AlreadyMatchedByUserEmail);

        // OTP goes ONLY to original buyer's email — never thief's account email.
        var t0 = DateTime.UtcNow;
        var sendRes = await service.SendClaimOtpAsync(thief, order.Id, rawClaimToken, "en-US", includeSandbox: false, nowUtc: t0);
        Assert.IsTrue(sendRes.Success);
        Assert.AreEqual("owner.buyer@example.com", transport.Sent[0].ToAddress);
        var realOtp = ExtractSixDigitOtp(transport.Sent[0].TextBody);

        // Cooldown blocks immediate resend.
        var cooldownRes = await service.SendClaimOtpAsync(thief, order.Id, rawClaimToken, "en-US", includeSandbox: false, nowUtc: t0.AddSeconds(15));
        Assert.IsFalse(cooldownRes.Success);
        Assert.AreEqual(ClaimOperationStatus.CooldownActive, cooldownRes.Status);

        // 5 wrong guesses lock out the challenge (even the real OTP won't work after lockout).
        var wrongOtp = realOtp == "000000" ? "111111" : "000000";
        for (var i = 0; i < 4; i++)
        {
            var bad = await service.VerifyClaimOtpAndBindAsync(thief, order.Id, wrongOtp, "1.2.3.4", includeSandbox: false, nowUtc: t0.AddSeconds(20 + i));
            Assert.IsFalse(bad.Success);
            Assert.AreEqual(ClaimOperationStatus.InvalidOtp, bad.Status);
            Assert.AreEqual(4 - i, bad.AttemptsRemaining);
        }

        var fifth = await service.VerifyClaimOtpAndBindAsync(thief, order.Id, wrongOtp, "1.2.3.4", includeSandbox: false, nowUtc: t0.AddSeconds(25));
        Assert.IsFalse(fifth.Success);
        Assert.AreEqual(ClaimOperationStatus.OtpLocked, fifth.Status);

        var afterLock = await service.VerifyClaimOtpAndBindAsync(thief, order.Id, realOtp, "1.2.3.4", includeSandbox: false, nowUtc: t0.AddSeconds(26));
        Assert.IsFalse(afterLock.Success);

        // Order remains completely unbound.
        var stillUnbound = await db.CommerceOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.IsNull(stillUnbound.UserId);

        // Hourly rate limit enforces max 5 sends per hour.
        for (var n = 1; n < 5; n++)
        {
            var ok = await service.SendClaimOtpAsync(thief, order.Id, rawClaimToken, "en-US", includeSandbox: false, nowUtc: t0.AddMinutes(n * 2));
            Assert.IsTrue(ok.Success);
        }

        var rateLimited = await service.SendClaimOtpAsync(thief, order.Id, rawClaimToken, "en-US", includeSandbox: false, nowUtc: t0.AddMinutes(12));
        Assert.IsFalse(rateLimited.Success);
        Assert.AreEqual(ClaimOperationStatus.RateLimitExceeded, rateLimited.Status);
    }

    [TestMethod]
    public async Task OtpExpiry_Dismiss_AndRefundedHintStale()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var transport = new RecordingSmtpTransport();
        var service = BuildClaimService(sp, transport);

        var (user, order, _, rawClaimToken, _) = await SeedGuestOrderAsync(
            sp,
            tag: "expiry",
            customerEmail: "exp.buyer@example.com",
            payerEmail: null,
            accountEmail: "exp.buyer@example.com");

        var t0 = DateTime.UtcNow;
        var sendRes = await service.SendClaimOtpAsync(user, order.Id, null, "zh-CN", includeSandbox: false, nowUtc: t0);
        Assert.IsTrue(sendRes.Success);
        var otp = ExtractSixDigitOtp(transport.Sent[0].TextBody);

        // Expired after 10 minutes.
        var expiredRes = await service.VerifyClaimOtpAndBindAsync(user, order.Id, otp, "127.0.0.1", includeSandbox: false, nowUtc: t0.AddMinutes(11));
        Assert.IsFalse(expiredRes.Success);
        Assert.AreEqual(ClaimOperationStatus.OtpExpired, expiredRes.Status);

        // Dismiss hides the order permanently for this user.
        var dismissRes = await service.DismissOrderClaimAsync(user, order.Id, includeSandbox: false);
        Assert.IsTrue(dismissRes.Success);
        Assert.IsEmpty(await service.FindEmailMatchedUnclaimedOrdersAsync(user, includeSandbox: false));

        var inspectAfterDismiss = await service.InspectLocalHintsAsync(
            user,
            [new LocalOrderHintInput(order.ProviderTransactionId, rawClaimToken)],
            includeSandbox: false);
        Assert.IsEmpty(inspectAfterDismiss.Hints);
        Assert.Contains(order.ProviderTransactionId, inspectAfterDismiss.StaleTransactionIds);

        // Refunded order is also marked stale.
        var (user2, refundedOrder, _, refundedToken, _) = await SeedGuestOrderAsync(
            sp,
            tag: "refunded",
            customerEmail: "ref@example.com",
            payerEmail: null,
            accountEmail: "ref@example.com",
            status: CommerceOrderStatus.Refunded);
        var inspectRefunded = await service.InspectLocalHintsAsync(
            user2,
            [new LocalOrderHintInput(refundedOrder.ProviderTransactionId, refundedToken)],
            includeSandbox: false);
        Assert.IsEmpty(inspectRefunded.Hints);
        Assert.Contains(refundedOrder.ProviderTransactionId, inspectRefunded.StaleTransactionIds);
    }

    [TestMethod]
    public async Task SignedEmailClaimLink_GetDoesNotBind_PostBindsAndInvalidatesReplay()
    {
        await RegisterAndLoginAsync();

        int orderId;
        string rawEmailToken;
        string rawClaimToken;
        string txId;
        using (var scope = Server!.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.OrderByDescending(u => u.CreationTime).FirstAsync();
            var seeded = await SeedGuestOrderAsync(
                sp,
                tag: "emaillink",
                customerEmail: user.Email!,
                payerEmail: null,
                accountEmail: "other-placeholder@example.com");
            // Remove placeholder user; use the logged-in user for this test.
            var placeholder = seeded.User;
            _createdUserIds.Remove(placeholder.Id);
            db.Users.Remove(placeholder);
            await db.SaveChangesAsync();
            orderId = seeded.Order.Id;
            rawEmailToken = seeded.RawEmailToken;
            rawClaimToken = seeded.RawClaimToken;
            txId = seeded.Order.ProviderTransactionId;
        }

        // 1. GET renders confirmation modal WITHOUT binding.
        var getUrl = $"/MyLicenses?emailClaim={orderId}.{rawEmailToken}";
        var getResp = await Http.GetAsync(getUrl);
        Assert.AreEqual(HttpStatusCode.OK, getResp.StatusCode);
        var getHtml = await getResp.Content.ReadAsStringAsync();
        Assert.Contains("emailClaimConfirmModal", getHtml);
        Assert.Contains("Link Order to My Account", getHtml);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.IsNull((await db.CommerceOrders.AsNoTracking().SingleAsync(o => o.Id == orderId)).UserId);
        }

        // 2. POST binds order atomically and clears both token hashes.
        var postResp = await PostForm("/MyLicenses/ClaimByEmailToken", new Dictionary<string, string>
        {
            ["orderId"] = orderId.ToString(),
            ["token"] = rawEmailToken
        }, tokenUrl: getUrl);
        Assert.AreEqual(HttpStatusCode.Found, postResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var claimed = await db.CommerceOrders.AsNoTracking().SingleAsync(o => o.Id == orderId);
            Assert.IsNotNull(claimed.UserId);
            Assert.IsNull(claimed.ClaimTokenHash);
            Assert.IsNull(claimed.EmailClaimTokenHash);
        }

        // 3. Replaying local hint now marks it stale.
        var csrfToken = await GetAntiCsrfToken("/MyLicenses");
        var hintReq = new HttpRequestMessage(HttpMethod.Post, "/MyLicenses/InspectLocalHints")
        {
            Content = JsonContent.Create(new
            {
                hints = new[] { new { transactionId = txId, claimToken = rawClaimToken } }
            })
        };
        hintReq.Headers.Add("RequestVerificationToken", csrfToken);
        var hintResp = await Http.SendAsync(hintReq);
        Assert.AreEqual(HttpStatusCode.OK, hintResp.StatusCode);
        var hintJson = JObject.Parse(await hintResp.Content.ReadAsStringAsync());
        Assert.IsEmpty(hintJson["hints"]!);
        Assert.Contains(txId, hintJson["staleTransactionIds"]!.Select(x => x.Value<string>()));
    }

    [TestMethod]
    public async Task ManualRedeemCode_AlsoBindsSingleLicenseGuestOrderAndClearsTokens()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<TemplateDbContext>();
        var licenseService = sp.GetRequiredService<LicenseManagementService>();

        var (user, order, license, _, _) = await SeedGuestOrderAsync(
            sp,
            tag: "manualredeem",
            customerEmail: "manual@example.com",
            payerEmail: null,
            accountEmail: "manual@example.com");

        var redeemResult = await licenseService.RedeemCodeAsync(license.Code, user.Id, "127.0.0.1");
        Assert.IsTrue(redeemResult.Success);
        Assert.AreEqual(LicenseRedeemStatus.Redeemed, redeemResult.Status);

        var reloadedOrder = await db.CommerceOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.AreEqual(user.Id, reloadedOrder.UserId);
        Assert.IsNull(reloadedOrder.ClaimTokenHash);
        Assert.IsNull(reloadedOrder.EmailClaimTokenHash);
    }

    [GeneratedRegex(@"\b\d{6}\b")]
    private static partial Regex SixDigitOtpRegex();
}
