using System.Net;
using System.Text;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.MyLicensesViewModels;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class CertificateGraphicsTests
{
    [TestMethod]
    public void TestCertificateGraphicsGeneratorsProduceValidSvg()
    {
        var barcode = CertificateGraphicsService.GenerateCode128BSvg("A7K9M-2P4XQ-8N3VR-6T0E7");
        Assert.Contains("<svg", barcode);
        Assert.Contains("viewBox=", barcode);
        Assert.Contains("<path fill=\"currentColor\" d=\"M", barcode);

        var qr = CertificateGraphicsService.GenerateQrCodeSvg("https://licenses.anduinos.com/Benefits");
        Assert.Contains("<svg", qr);
        Assert.Contains("viewBox=\"0 0 33 33\"", qr); // Version 3 (29x29) + 2-module quiet zone on each side
        Assert.Contains("shape-rendering=\"crispEdges\"", qr);
        Assert.Contains("<path fill=\"currentColor\" d=\"M", qr);
    }

    [TestMethod]
    public void TestDisplayCertificateSequenceIsStrictlyMonotonicAndDeterministic()
    {
        // Default scale=1, offset=0 is exact identity
        Assert.AreEqual(1L, CertificateViewModel.ComputeDisplayCertificateSequence(1, 1.0m, 0, ""));
        Assert.AreEqual(42L, CertificateViewModel.ComputeDisplayCertificateSequence(42, 1.0m, 0, ""));

        // Scaled sequence (e.g. 3.3x with offset and secret salt) is strictly increasing, deterministic, and jittered
        long prev = 0;
        var seenGaps = new HashSet<long>();
        for (var n = 1; n <= 5000; n++)
        {
            var val = CertificateViewModel.ComputeDisplayCertificateSequence(n, 3.3m, 10, "secret-salt-2026");
            var valAgain = CertificateViewModel.ComputeDisplayCertificateSequence(n, 3.3m, 10, "secret-salt-2026");
            Assert.AreEqual(val, valAgain);
            Assert.IsGreaterThan(prev, val, $"Expected strictly increasing sequence at n={n}: prev={prev}, val={val}");
            if (n > 1)
            {
                seenGaps.Add(val - prev);
            }
            prev = val;
        }

        // Consecutive gaps vary unpredictably rather than staying constant
        Assert.IsGreaterThanOrEqualTo(4, seenGaps.Count);
        // Scale ratio stays tightly centered around 3.3x
        var ratio = (prev - 10) / 5000.0;
        Assert.IsTrue(ratio is >= 3.25 and <= 3.35, $"Unexpected average ratio: {ratio}");
    }
}

[TestClass]
public class LicenseCertificateTests : TestBase
{
    private const string TestWebhookSecret = "pdl_ntfset_cert_secret_123456789";
    private const string TestApiKey = "pdl_live_apikey_cert_123456789";
    private const string TestClientToken = "live_cert_client_token_abc";
    private const string TestProPriceId = "pri_01cert_pro_29usd";

    protected override string[] ServerArguments =>
    [
        $"applicationName={typeof(Startup).Assembly.GetName().Name}",
        "GlobalSettings:Paddle_Enabled=True",
        "GlobalSettings:Paddle_Environment=Live",
        $"GlobalSettings:Paddle_ClientToken={TestClientToken}",
        $"GlobalSettings:Paddle_ApiKey={TestApiKey}",
        $"GlobalSettings:Paddle_WebhookSecret={TestWebhookSecret}",
        $"GlobalSettings:Paddle_ProPriceId={TestProPriceId}"
    ];

    protected override async Task PrepareServerAsync(IHost server)
    {
        var poolService = server.Services.GetRequiredService<LicensePoolService>();
        await poolService.EnsurePoolInitializedAsync();
    }

    [TestCleanup]
    public override async Task CleanServer()
    {
        // Reset records touched in the shared InMemory EF database so downstream test classes start clean.
        if (Server != null)
        {
            using var scope = Server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var touchedCodes = await db.LicenseCodes
                .Where(c => c.Status != LicenseCodeStatus.InStock)
                .ToListAsync();
            foreach (var code in touchedCodes)
            {
                code.Status = LicenseCodeStatus.InStock;
                code.Channel = LicenseIssueChannel.None;
                code.OwnerUserId = null;
                code.IssuedByUserId = null;
                code.BoundAtUtc = null;
                code.IssuedAtUtc = null;
                code.RecipientNote = null;
                code.ExternalOrderId = null;
                code.CommerceOrderId = null;
                code.IssueReason = null;
                code.RevokedAtUtc = null;
                code.RevokedReason = null;
                code.FirstActivatedAtUtc = null;
                code.SupportStartAtUtc = null;
                code.SupportExpiresAtUtc = null;
            }

            db.CommerceWebhookEvents.RemoveRange(await db.CommerceWebhookEvents.ToListAsync());
            db.CommerceOrders.RemoveRange(await db.CommerceOrders.ToListAsync());
            db.LicenseAuditLogs.RemoveRange(await db.LicenseAuditLogs.ToListAsync());
            await db.SaveChangesAsync();
        }

        await base.CleanServer();
    }

    [TestMethod]
    public async Task TestOwnerCertificateAuthorizationAndRevocation()
    {
        await LoginAsAdmin();

        LicenseCode activeLicense;
        LicenseCode refundedLicense;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.SingleAsync(u => u.UserName == "admin");

            activeLicense = await licenseService.IssueNextCodeAsync(
                channel: LicenseIssueChannel.Website,
                issuedByUserId: admin.Id,
                ownerUserId: admin.Id,
                recipientNote: "Anduin Xue",
                externalOrderId: "ORD-CERT-001",
                issueReason: "Test active COA",
                ipAddress: "127.0.0.1");

            refundedLicense = await licenseService.IssueNextCodeAsync(
                channel: LicenseIssueChannel.Paddle,
                issuedByUserId: admin.Id,
                ownerUserId: admin.Id,
                recipientNote: "Anduin Xue",
                externalOrderId: "ORD-CERT-002",
                issueReason: "Test refunded COA",
                ipAddress: "127.0.0.1");

            var entityToRefund = await db.LicenseCodes.SingleAsync(c => c.Id == refundedLicense.Id);
            entityToRefund.Status = LicenseCodeStatus.Refunded;
            await db.SaveChangesAsync();
        }

        // 1. MyLicenses page shows Certificate button for active license, NOT for refunded license
        var myLicensesHtml = await (await Http.GetAsync("/MyLicenses")).Content.ReadAsStringAsync();
        Assert.Contains($"/MyLicenses/Certificate/{activeLicense.Id}", myLicensesHtml);
        Assert.DoesNotContain($"/MyLicenses/Certificate/{refundedLicense.Id}", myLicensesHtml);

        // 2. Owner can view Certificate of Authenticity for active license
        var certResp = await Http.GetAsync($"/MyLicenses/Certificate/{activeLicense.Id}");
        Assert.AreEqual(HttpStatusCode.OK, certResp.StatusCode);
        var certHtml = await certResp.Content.ReadAsStringAsync();
        var formattedKey = LicenseCodeFormatter.FormatDisplay(activeLicense.Code);
        Assert.Contains("Certificate of Authenticity", certHtml);
        Assert.Contains($"AOS2-{activeLicense.Id:D6}", certHtml);
        Assert.Contains(formattedKey, certHtml);
        Assert.Contains("coa-barcode-svg", certHtml);
        Assert.Contains("coa-qr-svg", certHtml);
        Assert.Contains("https://www.anduinos.com/#download-links", certHtml);
        Assert.Contains("https://licenses.anduinos.com/Benefits", certHtml);
        Assert.Contains("licenses.anduinos.com/Benefits", certHtml);
        Assert.Contains("Pro Benefits & Portal", certHtml);
        Assert.DoesNotContain("https://licenses.anduinos.com/MyLicenses?redeem=true", certHtml);
        Assert.Contains("70mm", certHtml);
        Assert.Contains("not a tax invoice", certHtml);
        Assert.Contains("GPLv3", certHtml);
        Assert.DoesNotContain("coaShareSafeToggle", certHtml);

        // 3. Refunded license cannot render a genuine certificate
        var refundedResp = await Http.GetAsync($"/MyLicenses/Certificate/{refundedLicense.Id}");
        Assert.AreEqual(HttpStatusCode.NotFound, refundedResp.StatusCode);

        // 4. Another user cannot view admin's certificate (404, no info leak)
        await RegisterAndLoginAsync();
        var otherUserResp = await Http.GetAsync($"/MyLicenses/Certificate/{activeLicense.Id}");
        Assert.AreEqual(HttpStatusCode.NotFound, otherUserResp.StatusCode);
    }

    [TestMethod]
    public async Task TestGuestCheckoutCertificateFlow()
    {
        const string txId = "txn_01guestcerttest00001";
        const string claimToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        // Fulfill a guest Live Paddle order via signed webhook
        var payload = new
        {
            event_id = "evt_cert_guest_001",
            event_type = "transaction.completed",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_cert_guest_001",
            data = new
            {
                id = txId,
                status = "completed",
                customer_id = "ctm_01guestcert",
                currency_code = "USD",
                custom_data = new
                {
                    environment = "Live",
                    claim_token = claimToken
                },
                customer = new { email = "guest-cert@example.com" },
                items = new[]
                {
                    new { quantity = 1, price = new { id = TestProPriceId } }
                },
                details = new
                {
                    totals = new { subtotal = "2900", tax = "0", total = "2900", currency_code = "USD" }
                }
            }
        };

        var rawBody = JsonConvert.SerializeObject(payload);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sig = PaddleSignatureVerifier.ComputeSignatureHeader(rawBody, TestWebhookSecret, ts);
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/paddle"))
        {
            req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
            req.Headers.Add("Paddle-Signature", sig);
            var webhookResp = await Http.SendAsync(req);
            Assert.AreEqual(HttpStatusCode.OK, webhookResp.StatusCode);
        }

        // Fetch CSRF token from anonymous /Buy page
        var csrf = await GetAntiCsrfToken("/Buy");

        // 1. OrderStatus returns licenses array with id & code
        using var statusReq = new HttpRequestMessage(HttpMethod.Post, "/Buy/OrderStatus");
        statusReq.Headers.Add("RequestVerificationToken", csrf);
        statusReq.Content = new StringContent(
            JsonConvert.SerializeObject(new { transactionId = txId, claimToken }),
            Encoding.UTF8,
            "application/json");
        var statusResp = await Http.SendAsync(statusReq);
        Assert.AreEqual(HttpStatusCode.OK, statusResp.StatusCode);
        var statusJson = JObject.Parse(await statusResp.Content.ReadAsStringAsync());
        Assert.IsTrue(statusJson["fulfilled"]!.Value<bool>());
        var licensesArr = statusJson["licenses"] as JArray;
        Assert.IsNotNull(licensesArr);
        Assert.HasCount(1, licensesArr);
        var licenseId = licensesArr[0]["id"]!.Value<int>();
        var codeText = licensesArr[0]["code"]!.Value<string>()!;
        Assert.IsGreaterThan(0, licenseId);

        // 2. Guest with valid claimToken can POST /Buy/Certificate and receive COA HTML
        var certResp = await PostForm("/Buy/Certificate", new Dictionary<string, string>
        {
            ["TransactionId"] = txId,
            ["ClaimToken"] = claimToken,
            ["LicenseId"] = licenseId.ToString()
        }, tokenUrl: "/Buy");
        Assert.AreEqual(HttpStatusCode.OK, certResp.StatusCode);
        var certHtml = await certResp.Content.ReadAsStringAsync();
        Assert.Contains("Certificate of Authenticity", certHtml);
        Assert.Contains(codeText, certHtml);
        Assert.Contains("guest-cert@example.com", certHtml);
        Assert.Contains($"AOS2-{licenseId:D6}", certHtml);
        Assert.Contains("not a tax invoice", certHtml);
        Assert.Contains("GPLv3", certHtml);

        // 3. Guest with wrong claimToken gets 404
        var badClaimResp = await PostForm("/Buy/Certificate", new Dictionary<string, string>
        {
            ["TransactionId"] = txId,
            ["ClaimToken"] = "wrong-claim-token-that-is-long-enough-to-pass-length-check",
            ["LicenseId"] = licenseId.ToString()
        }, tokenUrl: "/Buy");
        Assert.AreEqual(HttpStatusCode.NotFound, badClaimResp.StatusCode);
    }

    [TestMethod]
    public async Task TestAdminCanPrintCertificateForUnboundGiftCodeAndNonAdminIsDenied()
    {
        await LoginAsAdmin();

        LicenseCode giftLicense;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.SingleAsync(u => u.UserName == "admin");

            giftLicense = await licenseService.IssueNextCodeAsync(
                channel: LicenseIssueChannel.Gift,
                issuedByUserId: admin.Id,
                ownerUserId: null,
                recipientNote: "Community Friend",
                issueReason: "Community giveaway",
                ipAddress: "127.0.0.1");
        }

        // 1. Admin sees Certificate link on both /Licenses and /Licenses/Details/{id}
        var poolHtml = await (await Http.GetAsync("/Licenses")).Content.ReadAsStringAsync();
        Assert.Contains($"/Licenses/Certificate/{giftLicense.Id}", poolHtml);

        var detailsHtml = await (await Http.GetAsync($"/Licenses/Details/{giftLicense.Id}")).Content.ReadAsStringAsync();
        Assert.Contains($"/Licenses/Certificate/{giftLicense.Id}", detailsHtml);

        // 2. Admin can open and print COA for the unbound gift code with RecipientNote as HolderName
        var certResp = await Http.GetAsync($"/Licenses/Certificate/{giftLicense.Id}");
        Assert.AreEqual(HttpStatusCode.OK, certResp.StatusCode);
        var certHtml = await certResp.Content.ReadAsStringAsync();
        Assert.Contains("Certificate of Authenticity", certHtml);
        Assert.Contains("Community Friend", certHtml);
        Assert.Contains(LicenseCodeFormatter.FormatDisplay(giftLicense.Code), certHtml);

        // 3. Non-admin user cannot access /Licenses/Certificate/{id}
        await RegisterAndLoginAsync();
        var deniedResp = await Http.GetAsync($"/Licenses/Certificate/{giftLicense.Id}");
        Assert.AreEqual(HttpStatusCode.Redirect, deniedResp.StatusCode);
    }

    [TestMethod]
    public async Task TestQrRedeemDeepLinkPreservesReturnUrlAndAutoOpensModal()
    {
        // 1. Anonymous visitor scanning QR (?redeem=true) is redirected to login with ReturnUrl preserved
        var anonResp = await Http.GetAsync("/MyLicenses?redeem=true");
        Assert.AreEqual(HttpStatusCode.Redirect, anonResp.StatusCode);
        var location = anonResp.Headers.Location?.OriginalString ?? string.Empty;
        Assert.Contains("ReturnUrl=%2FMyLicenses%3Fredeem%3Dtrue", location);

        // 2. Signed-in user visiting /MyLicenses?redeem=true gets data-lp-auto-open="true" on redeemCodeModal
        await LoginAsAdmin();
        var autoHtml = await (await Http.GetAsync("/MyLicenses?redeem=true")).Content.ReadAsStringAsync();
        Assert.Contains("id=\"redeemCodeModal\" data-lp-auto-open=\"true\"", autoHtml);

        // 3. Signed-in user visiting plain /MyLicenses does not auto-open the modal
        var normalHtml = await (await Http.GetAsync("/MyLicenses")).Content.ReadAsStringAsync();
        Assert.Contains("id=\"redeemCodeModal\" data-lp-auto-open=\"false\"", normalHtml);
    }

    [TestMethod]
    public async Task TestArabicCertificateRendersRtlDocumentWithLtrKeyIsolation()
    {
        await LoginAsAdmin();

        LicenseCode giftLicense;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.SingleAsync(u => u.UserName == "admin");

            giftLicense = await licenseService.IssueNextCodeAsync(
                channel: LicenseIssueChannel.Gift,
                issuedByUserId: admin.Id,
                ownerUserId: null,
                recipientNote: "Arabic RTL Holder",
                issueReason: "RTL COA test",
                ipAddress: "127.0.0.1");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, $"/Licenses/Certificate/{giftLicense.Id}");
        req.Headers.AcceptLanguage.ParseAdd("ar-SA");
        using var resp = await Http.SendAsync(req);
        Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);

        var html = await resp.Content.ReadAsStringAsync();
        Assert.Contains("<html lang=\"ar-SA\" dir=\"rtl\">", html, StringComparison.Ordinal);
        Assert.Contains("<div class=\"coa-key-display\" dir=\"ltr\">", html, StringComparison.Ordinal);
        Assert.Contains("<div class=\"coa-sticker\" dir=\"ltr\">", html, StringComparison.Ordinal);
        Assert.Contains("<bdi>Arabic RTL Holder</bdi>", html, StringComparison.Ordinal);
        Assert.Contains("<bdi>Anduin Xue</bdi>", html, StringComparison.Ordinal);
        Assert.Contains("شهادة الأصالة", html, StringComparison.Ordinal);
        Assert.Contains("شهادة أصالة AnduinOS 2 Pro", html, StringComparison.Ordinal);

        // Verify Hindi (hi-IN) renders lang="hi-IN" so CSS disables letter-spacing on Devanagari headings.
        using var hiReq = new HttpRequestMessage(HttpMethod.Get, $"/Licenses/Certificate/{giftLicense.Id}");
        hiReq.Headers.AcceptLanguage.ParseAdd("hi-IN");
        using var hiResp = await Http.SendAsync(hiReq);
        Assert.AreEqual(HttpStatusCode.OK, hiResp.StatusCode);
        var hiHtml = await hiResp.Content.ReadAsStringAsync();
        Assert.Contains("<html lang=\"hi-IN\" dir=\"ltr\">", hiHtml, StringComparison.Ordinal);
        Assert.Contains("प्रामाणिकता प्रमाण पत्र", hiHtml, StringComparison.Ordinal);
    }
}
