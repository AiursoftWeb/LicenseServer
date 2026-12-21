using System.Globalization;
using System.Net;
using System.Text;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class PreviewLicenseDisabledTests : TestBase
{
    private const string PreviewCode = "11111-11111-11111-11111";

    private async Task EnsurePoolReadyAsync()
    {
        using var scope = Server!.Services.CreateScope();
        var poolService = scope.ServiceProvider.GetRequiredService<LicensePoolService>();
        await poolService.EnsurePoolInitializedAsync();
    }

    private async Task<HttpResponseMessage> PostJsonAsync(string url, object body)
    {
        var json = JsonConvert.SerializeObject(body);
        return await Http.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));
    }

    [TestMethod]
    public async Task PreviewCodeReturnsPreviewEndedByDefaultAndStandardIssues100YearExpiry()
    {
        await EnsurePoolReadyAsync();

        var precheck = await PostJsonAsync("/api/pro/precheck", new
        {
            code = PreviewCode,
            hw_fingerprint_hash = "hw-disabled-1"
        });
        Assert.AreEqual(HttpStatusCode.OK, precheck.StatusCode);
        var preJson = JObject.Parse(await precheck.Content.ReadAsStringAsync());
        Assert.IsFalse(preJson["valid"]!.Value<bool>());
        Assert.IsFalse(preJson["eligible"]!.Value<bool>());
        Assert.IsTrue(preJson["is_preview"]!.Value<bool>());
        Assert.AreEqual(LicenseErrorCodes.PreviewEnded, preJson["error_code"]!.Value<string>());
        Assert.Contains("www.anduinos.com/pro", preJson["message"]!.Value<string>()!);

        var activate = await PostJsonAsync("/api/pro/activate", new
        {
            code = PreviewCode,
            hw_fingerprint_hash = "hw-disabled-1",
            board_model_hash = "board-disabled-1",
            motherboard_model = "Test Board",
            hostname = "test-host"
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, activate.StatusCode);
        var actJson = JObject.Parse(await activate.Content.ReadAsStringAsync());
        Assert.IsFalse(actJson["success"]!.Value<bool>());
        Assert.AreEqual(LicenseErrorCodes.PreviewEnded, actJson["error_code"]!.Value<string>());

        // Standard paid/issued activation keeps schema_version=1 and sets expires_at ~100 years ahead
        string issuedCode;
        using (var scope = Server!.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var issued = await svc.IssueNextCodeAsync(LicenseIssueChannel.Website, null, issueReason: "Standard 100y check");
            issuedCode = issued.Code;
        }

        var stdAct = await PostJsonAsync("/api/pro/activate", new
        {
            code = issuedCode,
            hw_fingerprint_hash = "hw-std-100y",
            board_model_hash = "board-std-100y",
            motherboard_model = "ASUSTeK ProArt",
            hostname = "std-host"
        });
        Assert.AreEqual(HttpStatusCode.OK, stdAct.StatusCode);
        var stdJson = JObject.Parse(await stdAct.Content.ReadAsStringAsync());
        Assert.IsTrue(stdJson["success"]!.Value<bool>());
        Assert.IsFalse(stdJson["is_preview"]!.Value<bool>());

        var payloadB64 = stdJson["license_signed"]!["payload"]!.Value<string>()!;
        var decoded = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payloadB64)));
        Assert.AreEqual(1, decoded["schema_version"]!.Value<int>());
        Assert.AreEqual("standard", decoded["license_type"]!.Value<string>());

        var activatedAt = DateTime.Parse(decoded["activated_at"]!.Value<string>()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
        var expiresAt = DateTime.Parse(decoded["expires_at"]!.Value<string>()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
        var spanDays = (expiresAt - activatedAt).TotalDays;
        Assert.IsTrue(spanDays is > 36500 and < 36600, $"Expected ~100 years expiry, got {spanDays:F1} days.");
    }
}

[TestClass]
public class PreviewLicenseEnabledTests : TestBase
{
    private const string PreviewCode = "11111-11111-11111-11111";

    protected override string[] ServerArguments =>
    [
        "LicensePool:AllowPreviewActivationCode=true",
        "LicensePool:PreviewDurationDays=30"
    ];

    private async Task EnsurePoolReadyAsync()
    {
        using var scope = Server!.Services.CreateScope();
        var poolService = scope.ServiceProvider.GetRequiredService<LicensePoolService>();
        await poolService.EnsurePoolInitializedAsync();
    }

    private async Task<HttpResponseMessage> PostJsonAsync(string url, object body)
    {
        var json = JsonConvert.SerializeObject(body);
        return await Http.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));
    }

    [TestMethod]
    public async Task FullPreviewLifecycleEnforces30DayWindowPerDeviceWithoutTouchingStockOrSupport()
    {
        await EnsurePoolReadyAsync();

        int inStockBefore;
        int standardActivationsBefore;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            inStockBefore = await db.LicenseCodes.CountAsync(c => c.Status == LicenseCodeStatus.InStock);
            standardActivationsBefore = await db.LicenseActivations.CountAsync();
        }

        // 1. Precheck fresh device (including Crockford I/L -> 1 normalization)
        var precheck = await PostJsonAsync("/api/pro/precheck", new
        {
            code = "iiiii-lllll-11111-11111",
            hw_fingerprint_hash = "hw-preview-1"
        });
        Assert.AreEqual(HttpStatusCode.OK, precheck.StatusCode);
        var preJson = JObject.Parse(await precheck.Content.ReadAsStringAsync());
        Assert.IsTrue(preJson["valid"]!.Value<bool>());
        Assert.IsTrue(preJson["eligible"]!.Value<bool>());
        Assert.IsTrue(preJson["is_preview"]!.Value<bool>());
        Assert.IsFalse(preJson["already_activated"]!.Value<bool>());

        // 2. Activate fresh device -> schema_version=2, 30-day expiry, valid Ed25519 signature
        var act1 = await PostJsonAsync("/api/pro/activate", new
        {
            code = PreviewCode,
            hw_fingerprint_hash = "hw-preview-1",
            board_model_hash = "board-preview-1",
            motherboard_model = "Lenovo ThinkPad X1",
            hostname = "preview-laptop"
        });
        Assert.AreEqual(HttpStatusCode.OK, act1.StatusCode);
        var act1Json = JObject.Parse(await act1.Content.ReadAsStringAsync());
        Assert.IsTrue(act1Json["success"]!.Value<bool>());
        Assert.IsTrue(act1Json["is_preview"]!.Value<bool>());

        var payloadB64 = act1Json["license_signed"]!["payload"]!.Value<string>()!;
        var sigB64 = act1Json["license_signed"]!["signature"]!.Value<string>()!;
        var payloadRaw = Encoding.UTF8.GetString(Convert.FromBase64String(payloadB64));
        var decoded = JObject.Parse(payloadRaw);
        Assert.AreEqual(2, decoded["schema_version"]!.Value<int>());
        Assert.AreEqual("preview", decoded["license_type"]!.Value<string>());
        Assert.AreEqual("1111", decoded["license_code_suffix"]!.Value<string>());
        Assert.IsTrue(decoded["license_id"]!.Value<int>() > 0);

        string firstActivatedRaw;
        string firstExpiresRaw;
        using (var firstDoc = System.Text.Json.JsonDocument.Parse(payloadRaw))
        {
            firstActivatedRaw = firstDoc.RootElement.GetProperty("activated_at").GetString()!;
            firstExpiresRaw = firstDoc.RootElement.GetProperty("expires_at").GetString()!;
            Assert.EndsWith("Z", firstActivatedRaw, StringComparison.Ordinal);
            Assert.EndsWith("Z", firstExpiresRaw, StringComparison.Ordinal);
        }
        var activatedAt = DateTime.Parse(firstActivatedRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var firstExpiresAt = DateTime.Parse(firstExpiresRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        Assert.IsTrue(Math.Abs((firstExpiresAt - activatedAt).TotalDays - 30.0) < 0.01);

        // Verify via /api/pro/verify
        var verifyResp = await PostJsonAsync("/api/pro/verify", new { payload = payloadB64, signature = sigB64 });
        Assert.AreEqual(HttpStatusCode.OK, verifyResp.StatusCode);
        var verifyJson = JObject.Parse(await verifyResp.Content.ReadAsStringAsync());
        Assert.IsTrue(verifyJson["valid"]!.Value<bool>());
        Assert.Contains("Preview", verifyJson["message"]!.Value<string>()!);

        // Stock licenses and standard activations remain completely untouched
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(inStockBefore, await db.LicenseCodes.CountAsync(c => c.Status == LicenseCodeStatus.InStock));
            Assert.AreEqual(standardActivationsBefore, await db.LicenseActivations.CountAsync());
            Assert.IsTrue(await db.PreviewActivations.AnyAsync(p => p.HardwareFingerprintHash == "hw-preview-1"));
        }

        // 3. Re-activating same hardware (case-insensitive) within 30 days keeps the exact same expiry
        // Simulate real MySQL/SQLite returning DateTimeKind.Unspecified from DB
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var rec = await db.PreviewActivations.SingleAsync(p => p.HardwareFingerprintHash == "hw-preview-1");
            rec.ExpiresAtUtc = DateTime.SpecifyKind(rec.ExpiresAtUtc, DateTimeKind.Unspecified);
            await db.SaveChangesAsync();
        }

        var reactivate = await PostJsonAsync("/api/pro/activate", new
        {
            code = PreviewCode,
            hw_fingerprint_hash = "HW-PREVIEW-1",
            board_model_hash = "board-preview-1",
            motherboard_model = new string('M', 400),
            hostname = new string('H', 400)
        });
        Assert.AreEqual(HttpStatusCode.OK, reactivate.StatusCode);
        var reactRaw = await reactivate.Content.ReadAsStringAsync();
        using (var doc = System.Text.Json.JsonDocument.Parse(reactRaw))
        {
            var wireExpiresAt = doc.RootElement.GetProperty("expires_at").GetString()!;
            Assert.EndsWith("Z", wireExpiresAt, StringComparison.Ordinal);
        }
        var reactJson = JObject.Parse(reactRaw);
        var reactPayloadRaw = Encoding.UTF8.GetString(Convert.FromBase64String(reactJson["license_signed"]!["payload"]!.Value<string>()!));
        string reactExpiresRaw;
        using (var payloadDoc = System.Text.Json.JsonDocument.Parse(reactPayloadRaw))
        {
            reactExpiresRaw = payloadDoc.RootElement.GetProperty("expires_at").GetString()!;
            Assert.EndsWith("Z", reactExpiresRaw, StringComparison.Ordinal);
        }
        var secondExpiresAt = DateTime.Parse(reactExpiresRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        Assert.AreEqual(firstExpiresAt, secondExpiresAt, "Re-activation on the same device must not extend the 30-day preview expiry.");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var rec = await db.PreviewActivations.SingleAsync(p => p.HardwareFingerprintHash == "hw-preview-1");
            Assert.AreEqual(2, rec.ActivationCount);
            Assert.AreEqual(256, rec.MotherboardModel.Length);
            Assert.AreEqual(256, rec.Hostname.Length);
        }

        // Oversized hardware fingerprint hash (>128) is cleanly rejected with 400 INVALID_REQUEST (never MySQL 500)
        var oversizedResp = await PostJsonAsync("/api/pro/activate", new
        {
            code = PreviewCode,
            hw_fingerprint_hash = new string('x', 200),
            board_model_hash = "board-preview-1",
            motherboard_model = "Board",
            hostname = "host"
        });
        Assert.AreEqual(HttpStatusCode.BadRequest, oversizedResp.StatusCode);
        Assert.AreEqual(LicenseErrorCodes.InvalidRequest,
            JObject.Parse(await oversizedResp.Content.ReadAsStringAsync())["error_code"]!.Value<string>());

        // 4. Another device activates independently without sharing a device cap
        var act2 = await PostJsonAsync("/api/pro/activate", new
        {
            code = PreviewCode,
            hw_fingerprint_hash = "hw-preview-2",
            board_model_hash = "board-preview-2",
            motherboard_model = "Dell XPS 13",
            hostname = "preview-xps"
        });
        Assert.AreEqual(HttpStatusCode.OK, act2.StatusCode);

        // 5. After 30-day expiry passes on hw-preview-1, both precheck and activate return PREVIEW_ALREADY_USED
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var rec = await db.PreviewActivations.SingleAsync(p => p.HardwareFingerprintHash == "hw-preview-1");
            rec.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        var expiredPrecheck = await PostJsonAsync("/api/pro/precheck", new
        {
            code = PreviewCode,
            hw_fingerprint_hash = "hw-preview-1"
        });
        Assert.AreEqual(HttpStatusCode.OK, expiredPrecheck.StatusCode);
        var expPreJson = JObject.Parse(await expiredPrecheck.Content.ReadAsStringAsync());
        Assert.IsFalse(expPreJson["eligible"]!.Value<bool>());
        Assert.AreEqual(LicenseErrorCodes.PreviewAlreadyUsed, expPreJson["error_code"]!.Value<string>());

        var expiredActivate = await PostJsonAsync("/api/pro/activate", new
        {
            code = PreviewCode,
            hw_fingerprint_hash = "hw-preview-1",
            board_model_hash = "board-preview-1",
            motherboard_model = "Lenovo ThinkPad X1",
            hostname = "preview-laptop"
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, expiredActivate.StatusCode);
        Assert.AreEqual(LicenseErrorCodes.PreviewAlreadyUsed,
            JObject.Parse(await expiredActivate.Content.ReadAsStringAsync())["error_code"]!.Value<string>());

        // 6. Preview code cannot be redeemed into an account for official support
        await RegisterAndLoginAsync();
        var redeemResp = await PostForm("/MyLicenses/Redeem", new Dictionary<string, string>
        {
            { "redeemCodeInput", PreviewCode }
        }, tokenUrl: "/MyLicenses");
        AssertRedirect(redeemResp, "/MyLicenses");
        var myLicensesHtml = WebUtility.HtmlDecode(
            await (await Http.GetAsync("/MyLicenses")).Content.ReadAsStringAsync());
        Assert.Contains("Preview codes can only be entered directly during AnduinOS setup or in About AnduinOS", myLicensesHtml);

        // 7. Non-admin user is denied access to /Licenses/Preview
        var nonAdminPreviewResp = await Http.GetAsync("/Licenses/Preview");
        Assert.AreEqual(HttpStatusCode.Redirect, nonAdminPreviewResp.StatusCode);

        // 8. Admin can view /Licenses/Preview read-only dashboard with KPI stats, search, and status filter
        await LoginAsAdmin();
        var licensesIndexHtml = await (await Http.GetAsync("/Licenses")).Content.ReadAsStringAsync();
        Assert.Contains("/Licenses/Preview", licensesIndexHtml);

        var previewAllResp = await Http.GetAsync("/Licenses/Preview");
        Assert.AreEqual(HttpStatusCode.OK, previewAllResp.StatusCode);
        var previewAllHtml = await previewAllResp.Content.ReadAsStringAsync();
        Assert.Contains("Preview Activations", previewAllHtml);
        Assert.Contains("11111-11111-11111-11111", previewAllHtml);
        Assert.Contains("preview-xps", previewAllHtml);
        Assert.Contains("Dell XPS 13", previewAllHtml);
        Assert.Contains("hw-preview-1", previewAllHtml);

        var activeOnlyHtml = await (await Http.GetAsync("/Licenses/Preview?statusFilter=active")).Content.ReadAsStringAsync();
        Assert.Contains("preview-xps", activeOnlyHtml);
        Assert.DoesNotContain("hw-preview-1", activeOnlyHtml);

        var expiredOnlyHtml = await (await Http.GetAsync("/Licenses/Preview?statusFilter=expired")).Content.ReadAsStringAsync();
        Assert.Contains("hw-preview-1", expiredOnlyHtml);
        Assert.DoesNotContain("preview-xps", expiredOnlyHtml);

        var searchHtml = await (await Http.GetAsync("/Licenses/Preview?searchQuery=Dell")).Content.ReadAsStringAsync();
        Assert.Contains("preview-xps", searchHtml);
        Assert.DoesNotContain("hw-preview-1", searchHtml);
    }
}
