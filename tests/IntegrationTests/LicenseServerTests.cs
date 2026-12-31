using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class LicenseServerTests : TestBase
{
    private const string HashPrefix = "AnduinOS-Pro-2:";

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
    public async Task PoolAutoInitializationAndArchiveEndpointsWork()
    {
        await EnsurePoolReadyAsync();

        // Check DB state & in-memory hash index singleton
        string sampleCode;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var state = await db.LicensePoolStates.FirstOrDefaultAsync();
            Assert.IsNotNull(state);
            Assert.IsTrue(state.Initiated);
            Assert.AreEqual(100, state.TotalCodes);
            Assert.AreEqual(100, await db.LicenseCodes.CountAsync());
            sampleCode = await db.LicenseCodes.Select(c => c.Code).FirstAsync();

            var hashIndex = scope.ServiceProvider.GetRequiredService<LicenseHashIndexService>();
            Assert.IsTrue(hashIndex.IsLoaded);
            Assert.AreEqual(100, hashIndex.Count);
            Assert.AreEqual(100 * sizeof(ulong), hashIndex.MemoryBytes);
            Assert.IsTrue(hashIndex.ContainsCode(sampleCode));
            Assert.IsFalse(hashIndex.ContainsCode("00000000000000000000"));
        }

        // Fetch /archive/licenses.bin
        var binResponse = await Http.GetAsync("/archive/licenses.bin");
        Assert.AreEqual(HttpStatusCode.OK, binResponse.StatusCode);
        var binBytes = await binResponse.Content.ReadAsByteArrayAsync();
        Assert.AreEqual(100 * 8, binBytes.Length);
        var etag = binResponse.Headers.ETag?.Tag;
        Assert.IsFalse(string.IsNullOrWhiteSpace(etag));

        // Verify strict ascending order and binary search hit/miss
        var hashes = new ulong[100];
        for (var i = 0; i < 100; i++)
        {
            hashes[i] = BinaryPrimitives.ReadUInt64BigEndian(binBytes.AsSpan(i * 8, 8));
            if (i > 0)
            {
                Assert.IsTrue(hashes[i - 1] < hashes[i], "licenses.bin must be strictly sorted ascending.");
            }
        }

        var sampleHash = LicenseCodeFormatter.ComputeHash64(HashPrefix, sampleCode);
        Assert.IsTrue(Array.BinarySearch(hashes, sampleHash) >= 0, "Sample code hash must exist in licenses.bin.");

        var bogusHash = LicenseCodeFormatter.ComputeHash64(HashPrefix, "00000000000000000000");
        Assert.IsTrue(Array.BinarySearch(hashes, bogusHash) < 0, "Bogus code hash should not exist in licenses.bin.");

        // Verify warm-boot reload from licenses.bin and self-healing on corrupt disk archive
        using (var scope = Server!.Services.CreateScope())
        {
            var poolService = scope.ServiceProvider.GetRequiredService<LicensePoolService>();
            var hashIndex = scope.ServiceProvider.GetRequiredService<LicenseHashIndexService>();

            hashIndex.Clear();
            Assert.IsFalse(hashIndex.IsLoaded);
            await poolService.EnsurePoolInitializedAsync();
            Assert.IsTrue(hashIndex.IsLoaded);
            Assert.AreEqual(100, hashIndex.Count);
            Assert.IsTrue(hashIndex.ContainsCode(sampleCode));

            // Corrupt licenses.bin on disk -> EnsurePoolInitializedAsync must detect SHA-256 mismatch and rebuild from DB
            await File.WriteAllBytesAsync(poolService.GetLicensesBinPath(), [1, 2, 3, 4]);
            hashIndex.Clear();
            await poolService.EnsurePoolInitializedAsync();
            Assert.IsTrue(hashIndex.IsLoaded);
            Assert.AreEqual(100, hashIndex.Count);
            Assert.IsTrue(hashIndex.ContainsCode(sampleCode));
        }

        // Verify ETag 304 Not Modified
        using var conditionalReq = new HttpRequestMessage(HttpMethod.Get, "/archive/licenses.bin");
        conditionalReq.Headers.TryAddWithoutValidation("If-None-Match", etag);
        var notModified = await Http.SendAsync(conditionalReq);
        Assert.AreEqual(HttpStatusCode.NotModified, notModified.StatusCode);

        // Verify /archive/licenses.bin.sig + /archive/pro-public.key Ed25519 signature
        var sigJson = JObject.Parse(await (await Http.GetAsync("/archive/licenses.bin.sig")).Content.ReadAsStringAsync());
        var pubJson = JObject.Parse(await (await Http.GetAsync("/archive/pro-public.key")).Content.ReadAsStringAsync());

        var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(binBytes));
        Assert.AreEqual(sigJson["sha256"]!.Value<string>(), actualSha256);
        var messageBytes = Encoding.UTF8.GetBytes($"anduinos-pro-2:v1:{actualSha256}");
        var signing = GetService<LicenseSigningService>();
        Assert.IsTrue(signing.VerifyData(
            messageBytes,
            sigJson["signature"]!.Value<string>()!,
            pubJson["public_key_base64"]!.Value<string>()!));
    }

    [TestMethod]
    public async Task FullLicenseIssueActivateVerifyLimitsAndRevokeLifecycle()
    {
        await EnsurePoolReadyAsync();

        // 0. Bogus syntactically valid code is fast-rejected by the in-memory hash index
        var bogusPrecheck = await PostJsonAsync("/api/pro/precheck", new { code = "00000-00000-00000-00000", hw_fingerprint_hash = "hw-1" });
        Assert.AreEqual(HttpStatusCode.OK, bogusPrecheck.StatusCode);
        var bogusPrecheckJson = JObject.Parse(await bogusPrecheck.Content.ReadAsStringAsync());
        Assert.IsFalse(bogusPrecheckJson["valid"]!.Value<bool>());
        Assert.AreEqual(LicenseErrorCodes.InvalidCode, bogusPrecheckJson["error_code"]!.Value<string>());

        var bogusActivate = await PostJsonAsync("/api/pro/activate", new
        {
            code = "00000-00000-00000-00000",
            hw_fingerprint_hash = "hw-1",
            board_model_hash = "board-1",
            motherboard_model = "ASUSTeK ProArt X870E",
            hostname = "host-1"
        });
        Assert.AreEqual(HttpStatusCode.BadRequest, bogusActivate.StatusCode);
        Assert.AreEqual(LicenseErrorCodes.InvalidCode,
            JObject.Parse(await bogusActivate.Content.ReadAsStringAsync())["error_code"]!.Value<string>());

        // 1. InStock code cannot be activated or precheck-eligible
        string inStockCode;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            inStockCode = await db.LicenseCodes
                .Where(c => c.Status == LicenseCodeStatus.InStock)
                .Select(c => c.Code)
                .FirstAsync();
        }

        var inStockPrecheck = await PostJsonAsync("/api/pro/precheck", new { code = inStockCode, hw_fingerprint_hash = "hw-1" });
        Assert.AreEqual(HttpStatusCode.OK, inStockPrecheck.StatusCode);
        var inStockPrecheckJson = JObject.Parse(await inStockPrecheck.Content.ReadAsStringAsync());
        Assert.IsTrue(inStockPrecheckJson["valid"]!.Value<bool>());
        Assert.IsFalse(inStockPrecheckJson["eligible"]!.Value<bool>());
        Assert.AreEqual(LicenseErrorCodes.NotIssued, inStockPrecheckJson["error_code"]!.Value<string>());

        var inStockActivate = await PostJsonAsync("/api/pro/activate", new
        {
            code = inStockCode,
            hw_fingerprint_hash = "hw-1",
            board_model_hash = "board-1",
            motherboard_model = "ASUSTeK ProArt X870E",
            hostname = "host-1"
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, inStockActivate.StatusCode);

        // 2. Admin issues a license via UI form
        await LoginAsAdmin();
        var issueResp = await PostForm("/Licenses/Issue", new Dictionary<string, string>
        {
            { "issueChannel", ((int)LicenseIssueChannel.Gift).ToString() },
            { "externalOrderId", "GIFT-2026-001" },
            { "recipientNote", "Early Tester" },
            { "issueReason", "Wave 1 smoke test" },
            { "maxActiveDevices", "7" },
            { "maxLifetimeDevices", "45" }
        }, tokenUrl: "/Licenses");
        AssertRedirect(issueResp, "/Licenses");

        int licenseId;
        string issuedCode;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var issued = await db.LicenseCodes.SingleAsync(c => c.Status == LicenseCodeStatus.Issued);
            licenseId = issued.Id;
            issuedCode = issued.Code;
            Assert.AreEqual("GIFT-2026-001", issued.ExternalOrderId);
            // Gift channel does NOT start 1-year support until first bind or activation!
            Assert.IsNull(issued.SupportStartAtUtc);
        }

        // 3. Precheck issued code (with display hyphens & lowercase to verify Crockford normalization)
        var messyCode = LicenseCodeFormatter.FormatDisplay(issuedCode).ToLowerInvariant();
        var precheckResp = await PostJsonAsync("/api/pro/precheck", new { code = messyCode, hw_fingerprint_hash = "hw-dev-1" });
        Assert.AreEqual(HttpStatusCode.OK, precheckResp.StatusCode);
        var precheckJson = JObject.Parse(await precheckResp.Content.ReadAsStringAsync());
        Assert.IsTrue(precheckJson["valid"]!.Value<bool>());
        Assert.IsTrue(precheckJson["eligible"]!.Value<bool>());
        Assert.AreEqual(0, precheckJson["active_devices"]!.Value<int>());

        // 4. Activate device #1 and verify Ed25519 signed envelope
        var activate1 = await PostJsonAsync("/api/pro/activate", new
        {
            code = messyCode,
            hw_fingerprint_hash = "hw-dev-1",
            board_model_hash = "board-hash-1",
            motherboard_model = "ASUSTeK ProArt X870E",
            hostname = "workstation-1"
        });
        Assert.AreEqual(HttpStatusCode.OK, activate1.StatusCode);
        var act1Json = JObject.Parse(await activate1.Content.ReadAsStringAsync());
        Assert.IsTrue(act1Json["success"]!.Value<bool>());
        Assert.AreEqual(1, act1Json["active_devices"]!.Value<int>());

        var envelopePayload = act1Json["license_signed"]!["payload"]!.Value<string>()!;
        var envelopeSignature = act1Json["license_signed"]!["signature"]!.Value<string>()!;
        var decodedPayloadJson = Encoding.UTF8.GetString(Convert.FromBase64String(envelopePayload));
        Assert.DoesNotContain(issuedCode, decodedPayloadJson, "Plaintext activation code MUST NOT appear in license-signed.json.");
        Assert.Contains(issuedCode[^4..], decodedPayloadJson);

        // Verify via /api/pro/verify
        var verifyOk = await PostJsonAsync("/api/pro/verify", new { payload = envelopePayload, signature = envelopeSignature });
        Assert.AreEqual(HttpStatusCode.OK, verifyOk.StatusCode);
        var verifyOkJson = JObject.Parse(await verifyOk.Content.ReadAsStringAsync());
        Assert.IsTrue(verifyOkJson["valid"]!.Value<bool>());

        // Tampered signature must fail verify
        var badSig = Convert.FromBase64String(envelopeSignature);
        badSig[0] ^= 0x5A;
        var verifyBad = await PostJsonAsync("/api/pro/verify", new { payload = envelopePayload, signature = Convert.ToBase64String(badSig) });
        var verifyBadJson = JObject.Parse(await verifyBad.Content.ReadAsStringAsync());
        Assert.IsFalse(verifyBadJson["valid"]!.Value<bool>());

        // First activation should have started 1-year support window on Gift license
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var lic = await db.LicenseCodes.SingleAsync(c => c.Id == licenseId);
            Assert.IsNotNull(lic.FirstActivatedAtUtc);
            Assert.IsNotNull(lic.SupportStartAtUtc);
            Assert.IsNotNull(lic.SupportExpiresAtUtc);
        }

        // 5. Idempotent re-activation on device #1 keeps active_devices == 1
        var reactivate1 = await PostJsonAsync("/api/pro/activate", new
        {
            code = issuedCode,
            hw_fingerprint_hash = "hw-dev-1",
            board_model_hash = "board-hash-1",
            motherboard_model = "ASUSTeK ProArt X870E",
            hostname = "workstation-1-renamed"
        });
        Assert.AreEqual(HttpStatusCode.OK, reactivate1.StatusCode);
        Assert.AreEqual(1, JObject.Parse(await reactivate1.Content.ReadAsStringAsync())["active_devices"]!.Value<int>());

        // 6. Activate devices #2..#7, then device #8 hits 409 ACTIVE_LIMIT_REACHED
        for (var i = 2; i <= 7; i++)
        {
            var resp = await PostJsonAsync("/api/pro/activate", new
            {
                code = issuedCode,
                hw_fingerprint_hash = $"hw-dev-{i}",
                board_model_hash = $"board-{i}",
                motherboard_model = $"Board {i}",
                hostname = $"host-{i}"
            });
            Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
            Assert.AreEqual(i, JObject.Parse(await resp.Content.ReadAsStringAsync())["active_devices"]!.Value<int>());
        }

        var act8Blocked = await PostJsonAsync("/api/pro/activate", new
        {
            code = issuedCode,
            hw_fingerprint_hash = "hw-dev-8",
            board_model_hash = "board-8",
            motherboard_model = "Board 8",
            hostname = "host-8"
        });
        Assert.AreEqual(HttpStatusCode.Conflict, act8Blocked.StatusCode);
        Assert.AreEqual(LicenseErrorCodes.ActiveLimitReached,
            JObject.Parse(await act8Blocked.Content.ReadAsStringAsync())["error_code"]!.Value<string>());

        // 7. Regular user binds the code, renames device #1, deletes device #1, then device #1 re-installs without double-counting lifetime cap
        var logoffResp = await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/");
        Assert.AreEqual(HttpStatusCode.Found, logoffResp.StatusCode);
        await RegisterAndLoginAsync();

        var redeemResp = await PostForm("/MyLicenses/Redeem", new Dictionary<string, string>
        {
            { "redeemCodeInput", messyCode }
        }, tokenUrl: "/MyLicenses");
        AssertRedirect(redeemResp, "/MyLicenses");

        int dev1ActivationId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var dev1 = await db.LicenseActivations.SingleAsync(a => a.LicenseCodeId == licenseId && a.HardwareFingerprintHash == "hw-dev-1");
            dev1ActivationId = dev1.Id;
        }

        var renameResp = await PostForm("/MyLicenses/RenameDevice", new Dictionary<string, string>
        {
            { "licenseId", licenseId.ToString() },
            { "activationId", dev1ActivationId.ToString() },
            { "nickname", "My Primary Laptop" }
        }, tokenUrl: "/MyLicenses");
        AssertRedirect(renameResp, "/MyLicenses");

        var removeResp = await PostForm("/MyLicenses/RemoveDevice", new Dictionary<string, string>
        {
            { "licenseId", licenseId.ToString() },
            { "activationId", dev1ActivationId.ToString() }
        }, tokenUrl: "/MyLicenses");
        AssertRedirect(removeResp, "/MyLicenses");

        // Reinstall old device #1 -> re-occupies slot 7/7, DISTINCT lifetime count stays 7!
        var reinstallDev1 = await PostJsonAsync("/api/pro/activate", new
        {
            code = issuedCode,
            hw_fingerprint_hash = "hw-dev-1",
            board_model_hash = "board-hash-1",
            motherboard_model = "ASUSTeK ProArt X870E",
            hostname = "workstation-1-reinstalled"
        });
        Assert.AreEqual(HttpStatusCode.OK, reinstallDev1.StatusCode);
        Assert.AreEqual(7, JObject.Parse(await reinstallDev1.Content.ReadAsStringAsync())["active_devices"]!.Value<int>());

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var totalDistinct = await db.LicenseActivations.CountAsync(a => a.LicenseCodeId == licenseId);
            Assert.AreEqual(7, totalDistinct, "Reinstalling a deleted device must reuse its row and not double-count lifetime distinct hardware.");
        }

        // 8. Admin sets MaxActive=8, MaxLifetime=8: device #8 succeeds (lifetime=8); remove device #1 so active=7 (<8), then device #9 hits 409 LIFETIME_LIMIT_REACHED
        await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/");
        await LoginAsAdmin();

        var updateControl = await PostForm($"/Licenses/UpdateControl/{licenseId}", new Dictionary<string, string>
        {
            { "editStatus", ((int)LicenseCodeStatus.Issued).ToString() },
            { "editMaxActiveDevices", "8" },
            { "editMaxLifetimeDevices", "8" },
            { "editReason", "Test lifetime anti-abuse cap" }
        }, tokenUrl: $"/Licenses/Details/{licenseId}");
        AssertRedirect(updateControl, $"/Licenses/Details/{licenseId}");

        var act8Ok = await PostJsonAsync("/api/pro/activate", new
        {
            code = issuedCode,
            hw_fingerprint_hash = "hw-dev-8",
            board_model_hash = "board-8",
            motherboard_model = "Board 8",
            hostname = "host-8"
        });
        Assert.AreEqual(HttpStatusCode.OK, act8Ok.StatusCode);

        // Free 1 active slot so active=7 < 8, while distinct lifetime count stays 8 == MaxLifetimeDevices
        var adminRemoveDev1 = await PostForm($"/Licenses/RemoveDevice/{licenseId}", new Dictionary<string, string>
        {
            { "activationId", dev1ActivationId.ToString() }
        }, tokenUrl: $"/Licenses/Details/{licenseId}");
        AssertRedirect(adminRemoveDev1, $"/Licenses/Details/{licenseId}");

        var act9Blocked = await PostJsonAsync("/api/pro/activate", new
        {
            code = issuedCode,
            hw_fingerprint_hash = "hw-dev-9",
            board_model_hash = "board-9",
            motherboard_model = "Board 9",
            hostname = "host-9"
        });
        Assert.AreEqual(HttpStatusCode.Conflict, act9Blocked.StatusCode);
        Assert.AreEqual(LicenseErrorCodes.LifetimeLimitReached,
            JObject.Parse(await act9Blocked.Content.ReadAsStringAsync())["error_code"]!.Value<string>());

        // 9. Admin resets all bound devices & revokes license -> subsequent activation returns 403 REVOKED
        var resetResp = await PostForm($"/Licenses/ResetDevices/{licenseId}", new Dictionary<string, string>(), tokenUrl: $"/Licenses/Details/{licenseId}");
        AssertRedirect(resetResp, $"/Licenses/Details/{licenseId}");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(0, await db.LicenseActivations.CountAsync(a => a.LicenseCodeId == licenseId && a.IsActive));
        }

        var revokeResp = await PostForm($"/Licenses/UpdateControl/{licenseId}", new Dictionary<string, string>
        {
            { "editStatus", ((int)LicenseCodeStatus.Revoked).ToString() },
            { "editMaxActiveDevices", "7" },
            { "editMaxLifetimeDevices", "45" },
            { "editReason", "Chargeback / abuse revocation" }
        }, tokenUrl: $"/Licenses/Details/{licenseId}");
        AssertRedirect(revokeResp, $"/Licenses/Details/{licenseId}");

        var actAfterRevoke = await PostJsonAsync("/api/pro/activate", new
        {
            code = issuedCode,
            hw_fingerprint_hash = "hw-dev-1",
            board_model_hash = "board-hash-1",
            motherboard_model = "ASUSTeK ProArt X870E",
            hostname = "workstation-1"
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, actAfterRevoke.StatusCode);
        Assert.AreEqual(LicenseErrorCodes.Revoked,
            JObject.Parse(await actAfterRevoke.Content.ReadAsStringAsync())["error_code"]!.Value<string>());
    }

    [TestMethod]
    public async Task RbacAndInteractiveVerifyPageWork()
    {
        await EnsurePoolReadyAsync();

        // Anonymous users redirected to login on /Licenses, /Licenses/Verify, and /MyLicenses
        Assert.AreEqual(HttpStatusCode.Found, (await Http.GetAsync("/Licenses")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Found, (await Http.GetAsync("/Licenses/Verify")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Found, (await Http.GetAsync("/MyLicenses")).StatusCode);

        // Regular user cannot access admin /Licenses or /Licenses/Verify, and /MyLicenses stays consumer-friendly
        await RegisterAndLoginAsync();

        var licensesResp = await Http.GetAsync("/Licenses");
        Assert.AreEqual(HttpStatusCode.Redirect, licensesResp.StatusCode);
        Assert.Contains("Code403", licensesResp.Headers.Location?.OriginalString ?? string.Empty);

        var regularVerifyResp = await Http.GetAsync("/Licenses/Verify");
        Assert.AreEqual(HttpStatusCode.Redirect, regularVerifyResp.StatusCode);
        Assert.Contains("Code403", regularVerifyResp.Headers.Location?.OriginalString ?? string.Empty);

        var myLicensesResp = await Http.GetAsync("/MyLicenses");
        Assert.AreEqual(HttpStatusCode.OK, myLicensesResp.StatusCode);
        var myLicensesHtml = await myLicensesResp.Content.ReadAsStringAsync();
        Assert.Contains("My Devices", myLicensesHtml);
        Assert.DoesNotContain("Ed25519", myLicensesHtml);
        Assert.DoesNotContain("Fingerprint", myLicensesHtml);
        Assert.DoesNotContain("Test Activate", myLicensesHtml);

        // Admin CAN access /Licenses (with cryptographic artifacts) and /Licenses/Verify workbench
        await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/");
        await LoginAsAdmin();

        var adminLicensesResp = await Http.GetAsync("/Licenses");
        Assert.AreEqual(HttpStatusCode.OK, adminLicensesResp.StatusCode);
        var adminLicensesHtml = await adminLicensesResp.Content.ReadAsStringAsync();
        Assert.Contains("/archive/pro-public.key", adminLicensesHtml);
        Assert.Contains("/archive/licenses.bin", adminLicensesHtml);
        Assert.Contains("Ed25519", adminLicensesHtml);

        var verifyGetResp = await Http.GetAsync("/Licenses/Verify");
        Assert.AreEqual(HttpStatusCode.OK, verifyGetResp.StatusCode);

        var verifyPostResp = await PostForm("/Licenses/Verify", new Dictionary<string, string>
        {
            { "ActivationCode", "00000-00000-00000-00000" },
            { "HwFingerprintHash", "demo-hw" },
            { "actionType", "precheck" }
        }, tokenUrl: "/Licenses/Verify");
        Assert.AreEqual(HttpStatusCode.OK, verifyPostResp.StatusCode);
    }

    [TestMethod]
    public async Task AdminLicensesIndexServerSidePaginationWorks()
    {
        await EnsurePoolReadyAsync();
        await LoginAsAdmin();

        const string tag = "PAGETEST-TAG-2026";
        var issuedIds = new List<int>();
        var issuedDisplayCodes = new List<string>();

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
                var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

                for (var i = 0; i < 28; i++)
                {
                    var code = await licenseService.IssueNextCodeAsync(
                        LicenseIssueChannel.Gift,
                        issuedByUserId: admin.Id,
                        recipientNote: $"Friend {i:D2}",
                        issueReason: tag,
                        maxActiveDevices: 7,
                        maxLifetimeDevices: 45);
                    Assert.IsNotNull(code);
                    issuedIds.Add(code.Id);
                    issuedDisplayCodes.Add(LicenseCodeFormatter.FormatDisplay(code.Code));
                }
            }

            // Page 1 (25 items)
            var p1Resp = await Http.GetAsync($"/Licenses?searchQuery={tag}&pageSize=25&page=1");
            Assert.AreEqual(HttpStatusCode.OK, p1Resp.StatusCode);
            var p1Html = await p1Resp.Content.ReadAsStringAsync();
            Assert.Contains("1–25 / 28", p1Html);
            Assert.Contains("Page 1 / 2", p1Html);

            // Page 2 (remaining 3 items)
            var p2Resp = await Http.GetAsync($"/Licenses?searchQuery={tag}&pageSize=25&page=2");
            Assert.AreEqual(HttpStatusCode.OK, p2Resp.StatusCode);
            var p2Html = await p2Resp.Content.ReadAsStringAsync();
            Assert.Contains("26–28 / 28", p2Html);
            Assert.Contains("Page 2 / 2", p2Html);

            var p1Matches = issuedDisplayCodes.Where(c => p1Html.Contains(c, StringComparison.Ordinal)).ToHashSet();
            var p2Matches = issuedDisplayCodes.Where(c => p2Html.Contains(c, StringComparison.Ordinal)).ToHashSet();
            Assert.HasCount(25, p1Matches);
            Assert.HasCount(3, p2Matches);
            Assert.IsEmpty(p1Matches.Intersect(p2Matches).ToList());

            // Out-of-range page clamps cleanly to last page
            var p999Resp = await Http.GetAsync($"/Licenses?searchQuery={tag}&pageSize=25&page=999");
            Assert.AreEqual(HttpStatusCode.OK, p999Resp.StatusCode);
            var p999Html = await p999Resp.Content.ReadAsStringAsync();
            Assert.Contains("26–28 / 28", p999Html);

            // InStock filter pagination works across pages
            var stockP1Html = await (await Http.GetAsync("/Licenses?statusFilter=InStock&pageSize=25&page=1")).Content.ReadAsStringAsync();
            var stockP2Html = await (await Http.GetAsync("/Licenses?statusFilter=InStock&pageSize=25&page=2")).Content.ReadAsStringAsync();
            Assert.Contains("1–25 /", stockP1Html);
            Assert.Contains("26–50 /", stockP2Html);
        }
        finally
        {
            if (issuedIds.Count > 0)
            {
                using var scope = Server!.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var rows = await db.LicenseCodes.Where(c => issuedIds.Contains(c.Id)).ToListAsync();
                foreach (var row in rows)
                {
                    row.Status = LicenseCodeStatus.InStock;
                    row.IssuedAtUtc = null;
                    row.IssuedByUserId = null;
                    row.RecipientNote = null;
                    row.IssueReason = null;
                    row.ExternalOrderId = null;
                    row.OwnerUserId = null;
                    row.BoundAtUtc = null;
                }
                await db.SaveChangesAsync();
            }
        }
    }

    [TestMethod]
    public async Task ConsumerPortalLocalizationInChineseWorks()
    {
        await EnsurePoolReadyAsync();
        await RegisterAndLoginAsync();

        string issuedDisplayCode;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var user = await db.Users.OrderByDescending(u => u.CreationTime).FirstAsync();
            var issued = await licenseService.IssueNextCodeAsync(
                LicenseIssueChannel.Website,
                issuedByUserId: user.Id,
                ownerUserId: user.Id,
                recipientNote: "Chinese i18n test",
                ipAddress: "127.0.0.1");
            issuedDisplayCode = LicenseCodeFormatter.FormatDisplay(issued.Code);

            var duplicateResult = await licenseService.RedeemCodeAsync(issuedDisplayCode, user.Id, "127.0.0.1");
            Assert.IsTrue(duplicateResult.Success);
            Assert.AreEqual(LicenseRedeemStatus.AlreadyBoundToCurrentUser, duplicateResult.Status);
        }

        try
        {
            var setZh = await Http.PostAsync("/Culture/Set", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["culture"] = "zh-CN",
                ["returnUrl"] = "/MyLicenses"
            }));
            Assert.AreEqual(HttpStatusCode.Found, setZh.StatusCode);

            var redeemResp = await PostForm("/MyLicenses/Redeem", new Dictionary<string, string>
            {
                { "redeemCodeInput", issuedDisplayCode }
            }, tokenUrl: "/MyLicenses");
            AssertRedirect(redeemResp, "/MyLicenses");

            var html = WebUtility.HtmlDecode(
                await (await Http.GetAsync("/MyLicenses")).Content.ReadAsStringAsync());
            Assert.Contains("此激活码已绑定到您的账户。", html);
            Assert.DoesNotContain("This activation code is already bound to your account.", html);
            Assert.DoesNotContain(">Remove Device<", html);
            Assert.DoesNotContain("system settings", html);
            Assert.Contains("About AnduinOS", html);

            var zhCn = new System.Globalization.CultureInfo("zh-CN");
            var viewRm = new System.Resources.ResourceManager(
                "Aiursoft.LicenseServer.Resources.Views.MyLicenses.Index",
                typeof(Startup).Assembly);
            string GetZhCn(string key) => viewRm.GetString(key, zhCn) ?? string.Empty;
            Assert.AreEqual("移除设备", GetZhCn("Remove device"));
            Assert.AreEqual("已完成", GetZhCn("Completed"));
            Assert.Contains(
                "关于 AnduinOS",
                GetZhCn("Enter this activation code during AnduinOS 2 Pro setup or in About AnduinOS. Your computer will appear here automatically."));

            var createSupportHtml = WebUtility.HtmlDecode(
                await (await Http.GetAsync("/MySupport/Create")).Content.ReadAsStringAsync());
            Assert.DoesNotContain("Sev1", createSupportHtml);
            Assert.DoesNotContain("Sev2", createSupportHtml);
            Assert.DoesNotContain("Sev3", createSupportHtml);
        }
        finally
        {
            await Http.PostAsync("/Culture/Set", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["culture"] = "en-US",
                ["returnUrl"] = "/"
            }));
        }
    }

    [TestMethod]
    public async Task AdminCanBindTransferUnbindAndRevokeReplaceLicense()
    {
        await EnsurePoolReadyAsync();

        // Create two regular customer accounts
        await RegisterAndLoginAsync();
        string userAId;
        string userAEmail;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var userA = await db.Users.OrderByDescending(u => u.CreationTime).FirstAsync();
            userAId = userA.Id;
            userAEmail = userA.Email!;
        }

        await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/");
        await RegisterAndLoginAsync();
        string userBId;
        string userBEmail;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var userB = await db.Users.OrderByDescending(u => u.CreationTime).FirstAsync();
            userBId = userB.Id;
            userBEmail = userB.Email!;
        }

        // Issue an unbound Gift license as admin via service
        int originalLicenseId;
        string originalCode;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");
            var issued = await licenseService.IssueNextCodeAsync(
                LicenseIssueChannel.Gift,
                issuedByUserId: admin.Id,
                ownerUserId: null,
                recipientNote: "Support escalation test",
                externalOrderId: "SUP-ORD-999",
                issueReason: "Testing support ownership control",
                maxActiveDevices: 9,
                maxLifetimeDevices: 50,
                ipAddress: "127.0.0.1");
            originalLicenseId = issued.Id;
            originalCode = issued.Code;
        }

        // Non-admin regular user (User B) cannot invoke admin ownership or replace endpoints
        var forbiddenBind = await PostForm($"/Licenses/BindOwner/{originalLicenseId}", new Dictionary<string, string>
        {
            { "targetUserIdentifier", userBEmail }
        }, tokenUrl: "/MyLicenses");
        Assert.AreEqual(HttpStatusCode.Redirect, forbiddenBind.StatusCode);
        Assert.Contains("Code403", forbiddenBind.Headers.Location?.OriginalString ?? string.Empty);

        var forbiddenReplace = await PostForm($"/Licenses/RevokeAndReplace/{originalLicenseId}", new Dictionary<string, string>
        {
            { "replaceReason", "Unauthorized" }
        }, tokenUrl: "/MyLicenses");
        Assert.AreEqual(HttpStatusCode.Redirect, forbiddenReplace.StatusCode);
        Assert.Contains("Code403", forbiddenReplace.Headers.Location?.OriginalString ?? string.Empty);

        // Log in as Admin and exercise Bind -> Transfer -> Unbind -> Bind -> RevokeAndReplace
        await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/");
        await LoginAsAdmin();

        // 1. Unknown user fails cleanly with ErrorMessage
        var badBindResp = await PostForm($"/Licenses/BindOwner/{originalLicenseId}", new Dictionary<string, string>
        {
            { "targetUserIdentifier", "nobody-exists@example.invalid" },
            { "ownerReason", "Typo check" }
        }, tokenUrl: $"/Licenses/Details/{originalLicenseId}");
        AssertRedirect(badBindResp, $"/Licenses/Details/{originalLicenseId}");
        var badBindHtml = await (await Http.GetAsync($"/Licenses/Details/{originalLicenseId}")).Content.ReadAsStringAsync();
        Assert.Contains("No user account matched", badBindHtml);

        // 2. Bind unbound license to User A
        var bindAResp = await PostForm($"/Licenses/BindOwner/{originalLicenseId}", new Dictionary<string, string>
        {
            { "targetUserIdentifier", userAEmail },
            { "ownerReason", "Ticket #1001 bind" }
        }, tokenUrl: $"/Licenses/Details/{originalLicenseId}");
        AssertRedirect(bindAResp, $"/Licenses/Details/{originalLicenseId}");

        DateTime initialSupportStart;
        DateTime initialSupportExpiry;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var lic = await db.LicenseCodes.Include(c => c.AuditLogs).SingleAsync(c => c.Id == originalLicenseId);
            Assert.AreEqual(userAId, lic.OwnerUserId);
            Assert.IsNotNull(lic.SupportStartAtUtc);
            Assert.IsNotNull(lic.SupportExpiresAtUtc);
            initialSupportStart = lic.SupportStartAtUtc.Value;
            initialSupportExpiry = lic.SupportExpiresAtUtc.Value;
            Assert.IsTrue(lic.AuditLogs.Any(l => l.Action == "OwnerBound" && l.Detail.Contains("Ticket #1001 bind")));
        }

        // 3. Transfer license from User A to User B (preserving support window)
        var transferBResp = await PostForm($"/Licenses/BindOwner/{originalLicenseId}", new Dictionary<string, string>
        {
            { "targetUserIdentifier", userBEmail },
            { "ownerReason", "Ticket #1002 wrong account" }
        }, tokenUrl: $"/Licenses/Details/{originalLicenseId}");
        AssertRedirect(transferBResp, $"/Licenses/Details/{originalLicenseId}");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var lic = await db.LicenseCodes.Include(c => c.AuditLogs).SingleAsync(c => c.Id == originalLicenseId);
            Assert.AreEqual(userBId, lic.OwnerUserId);
            Assert.AreEqual(initialSupportStart, lic.SupportStartAtUtc);
            Assert.AreEqual(initialSupportExpiry, lic.SupportExpiresAtUtc);
            Assert.IsTrue(lic.AuditLogs.Any(l => l.Action == "OwnerTransferred" && l.Detail.Contains("Ticket #1002 wrong account")));
        }

        // 4. Unbind license from User B (preserving support window)
        var unbindResp = await PostForm($"/Licenses/UnbindOwner/{originalLicenseId}", new Dictionary<string, string>
        {
            { "ownerReason", "Ticket #1003 release" }
        }, tokenUrl: $"/Licenses/Details/{originalLicenseId}");
        AssertRedirect(unbindResp, $"/Licenses/Details/{originalLicenseId}");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var lic = await db.LicenseCodes.Include(c => c.AuditLogs).SingleAsync(c => c.Id == originalLicenseId);
            Assert.IsNull(lic.OwnerUserId);
            Assert.IsNull(lic.BoundAtUtc);
            Assert.AreEqual(initialSupportStart, lic.SupportStartAtUtc);
            Assert.AreEqual(initialSupportExpiry, lic.SupportExpiresAtUtc);
            Assert.IsTrue(lic.AuditLogs.Any(l => l.Action == "OwnerUnbound" && l.Detail.Contains("Ticket #1003 release")));
        }

        // Re-bind to User A, activate a device on the old code, then Revoke & Issue Replacement
        var rebindAResp = await PostForm($"/Licenses/BindOwner/{originalLicenseId}", new Dictionary<string, string>
        {
            { "targetUserIdentifier", userAEmail },
            { "ownerReason", "Re-bind before replacement" }
        }, tokenUrl: $"/Licenses/Details/{originalLicenseId}");
        AssertRedirect(rebindAResp, $"/Licenses/Details/{originalLicenseId}");

        var oldActResp = await PostJsonAsync("/api/pro/activate", new
        {
            code = originalCode,
            hw_fingerprint_hash = "hw-revoked-old-device-1",
            board_model_hash = "board-revoked-old-1",
            motherboard_model = "ASUSTeK UX5406SA",
            hostname = "leaked-pc"
        });
        Assert.AreEqual(HttpStatusCode.OK, oldActResp.StatusCode);

        // 5. Revoke & Replace
        var replaceResp = await PostForm($"/Licenses/RevokeAndReplace/{originalLicenseId}", new Dictionary<string, string>
        {
            { "replaceReason", "Ticket #1004 key leaked publicly" }
        }, tokenUrl: $"/Licenses/Details/{originalLicenseId}");
        Assert.AreEqual(HttpStatusCode.Redirect, replaceResp.StatusCode);
        var replaceLocation = replaceResp.Headers.Location?.OriginalString ?? string.Empty;
        Assert.Contains("/Licenses/Details/", replaceLocation);
        var replacementLicenseId = int.Parse(replaceLocation.Split('/').Last(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.AreNotEqual(originalLicenseId, replacementLicenseId);

        string replacementCode;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var oldLic = await db.LicenseCodes.Include(c => c.AuditLogs).SingleAsync(c => c.Id == originalLicenseId);
            var newLic = await db.LicenseCodes.Include(c => c.AuditLogs).SingleAsync(c => c.Id == replacementLicenseId);

            Assert.AreEqual(LicenseCodeStatus.Revoked, oldLic.Status);
            Assert.IsNotNull(oldLic.RevokedAtUtc);
            Assert.IsTrue(oldLic.AuditLogs.Any(l => l.Action == "RevokedAndReplaced"));

            Assert.AreEqual(LicenseCodeStatus.Issued, newLic.Status);
            Assert.AreEqual(userAId, newLic.OwnerUserId);
            Assert.AreEqual("SUP-ORD-999", newLic.ExternalOrderId);
            Assert.AreEqual(9, newLic.MaxActiveDevices);
            Assert.AreEqual(50, newLic.MaxLifetimeDevices);
            Assert.AreEqual(initialSupportStart, newLic.SupportStartAtUtc);
            Assert.AreEqual(initialSupportExpiry, newLic.SupportExpiresAtUtc);
            Assert.IsTrue(newLic.AuditLogs.Any(l => l.Action == "IssuedAsReplacement"));
            replacementCode = newLic.Code;
        }

        // Old code precheck is REVOKED; replacement code precheck is eligible!
        var oldPrecheck = await PostJsonAsync("/api/pro/precheck", new { code = originalCode });
        var oldPrecheckJson = JObject.Parse(await oldPrecheck.Content.ReadAsStringAsync());
        Assert.IsFalse(oldPrecheckJson["eligible"]!.Value<bool>());
        Assert.AreEqual(LicenseErrorCodes.Revoked, oldPrecheckJson["error_code"]!.Value<string>());

        var newPrecheck = await PostJsonAsync("/api/pro/precheck", new { code = replacementCode });
        var newPrecheckJson = JObject.Parse(await newPrecheck.Content.ReadAsStringAsync());
        Assert.IsTrue(newPrecheckJson["eligible"]!.Value<bool>());

        // 6. Verify User A's Dashboard, MyLicenses, and MySupport do NOT count the revoked key's old device as an active slot
        await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/");
        var loginA = await PostForm("/Account/Login", new Dictionary<string, string>
        {
            { "EmailOrUserName", userAEmail },
            { "Password", "Test-Password-123" }
        }, tokenUrl: "/Account/Login");
        AssertRedirect(loginA, "/Dashboard/Index");

        var userADashHtml = WebUtility.HtmlDecode(await (await Http.GetAsync("/Dashboard/Index")).Content.ReadAsStringAsync());
        Assert.Contains("9 device slots available", userADashHtml);
        Assert.DoesNotContain("leaked-pc", userADashHtml);

        var userALicHtml = WebUtility.HtmlDecode(await (await Http.GetAsync("/MyLicenses")).Content.ReadAsStringAsync());
        Assert.Contains("9 slots available", userALicHtml);

        var userASupportHtml = WebUtility.HtmlDecode(await (await Http.GetAsync("/MySupport/Create")).Content.ReadAsStringAsync());
        Assert.DoesNotContain("leaked-pc", userASupportHtml);

        // Replacement (Issued) card appears BEFORE the old Revoked card on /MyLicenses
        var newCardIdx = userALicHtml.IndexOf($"id=\"license-card-{replacementLicenseId}\"", StringComparison.Ordinal);
        var oldCardIdx = userALicHtml.IndexOf($"id=\"license-card-{originalLicenseId}\"", StringComparison.Ordinal);
        Assert.IsTrue(newCardIdx >= 0 && oldCardIdx >= 0 && newCardIdx < oldCardIdx,
            "Active replacement license card should appear before historical revoked license card.");
    }

    [TestMethod]
    public async Task HumanIntuitionInvariantsPreventStockRecyclingAndConfusingRevokedUi()
    {
        await EnsurePoolReadyAsync();

        // Create a customer with a single refunded license (0 devices) and a second revoked license (1 device)
        await RegisterAndLoginAsync();
        string customerId;
        string customerEmail;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.OrderByDescending(u => u.CreationTime).FirstAsync();
            customerId = user.Id;
            customerEmail = user.Email!;
        }

        int refundedLicenseId;
        int revokedLicenseId;
        int revokedActivationId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

            var lic1 = await licenseService.IssueNextCodeAsync(
                LicenseIssueChannel.Website, admin.Id, customerId, "Refund test", ipAddress: "127.0.0.1");
            refundedLicenseId = lic1.Id;
            await licenseService.UpdateLicenseControlAsync(
                refundedLicenseId, LicenseCodeStatus.Refunded, 7, 45, "Customer refunded", admin.Id, "127.0.0.1");

            var lic2 = await licenseService.IssueNextCodeAsync(
                LicenseIssueChannel.Gift, admin.Id, customerId, "Revoke test", ipAddress: "127.0.0.1");
            revokedLicenseId = lic2.Id;
            var act = await licenseService.ActivateAsync(lic2.Code, "fp-rev-lock-1", "bm-rev-lock-1", "ThinkPad T14", "rev-pc", "127.0.0.1");
            Assert.IsTrue(act.Success);
            revokedActivationId = (await db.LicenseActivations.SingleAsync(a => a.LicenseCodeId == revokedLicenseId)).Id;
            await licenseService.UpdateLicenseControlAsync(
                revokedLicenseId, LicenseCodeStatus.Revoked, 7, 45, "Abuse revocation", admin.Id, "127.0.0.1");
        }

        // 1. Customer with ONLY Refunded/Revoked licenses must NOT see "Ready for Your First Computer" on Dashboard or MyLicenses
        var dashHtml = WebUtility.HtmlDecode(await (await Http.GetAsync("/Dashboard/Index")).Content.ReadAsStringAsync());
        Assert.DoesNotContain("Ready for Your First Computer", dashHtml);

        var myLicHtml = WebUtility.HtmlDecode(await (await Http.GetAsync("/MyLicenses")).Content.ReadAsStringAsync());
        Assert.DoesNotContain("Ready for Your First Computer", myLicHtml);
        Assert.Contains("This license has been refunded and can no longer be used for new activations.", myLicHtml);

        // 2. Regular customer CANNOT mutate devices on a Revoked license via crafted POST
        var craftedRename = await PostForm("/MyLicenses/RenameDevice", new Dictionary<string, string>
        {
            { "licenseId", revokedLicenseId.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            { "activationId", revokedActivationId.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            { "nickname", "Hacked Name" }
        }, tokenUrl: "/MyLicenses");
        AssertRedirect(craftedRename, "/MyLicenses");

        var craftedRemove = await PostForm("/MyLicenses/RemoveDevice", new Dictionary<string, string>
        {
            { "licenseId", revokedLicenseId.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            { "activationId", revokedActivationId.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        }, tokenUrl: "/MyLicenses");
        AssertRedirect(craftedRemove, "/MyLicenses");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var actRow = await db.LicenseActivations.SingleAsync(a => a.Id == revokedActivationId);
            Assert.IsTrue(actRow.IsActive, "Regular user must not be able to remove a device on a revoked license.");
            Assert.IsNull(actRow.Nickname, "Regular user must not be able to rename a device on a revoked license.");
        }

        // 3. Admin checks: cannot recycle back to InStock, cannot bind Revoked/Refunded, CAN unbind Revoked, and sees RevokedReason
        await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/");
        await LoginAsAdmin();

        var detailsHtml = WebUtility.HtmlDecode(await (await Http.GetAsync($"/Licenses/Details/{revokedLicenseId}")).Content.ReadAsStringAsync());
        Assert.Contains("Abuse revocation", detailsHtml);
        Assert.DoesNotContain("value=\"InStock\"", detailsHtml);

        // Returning an issued/revoked code back to InStock must be rejected server-side too
        var recycleResp = await PostForm($"/Licenses/UpdateControl/{revokedLicenseId}", new Dictionary<string, string>
        {
            { "editStatus", nameof(LicenseCodeStatus.InStock) },
            { "editMaxActiveDevices", "7" },
            { "editMaxLifetimeDevices", "45" },
            { "editReason", "Accidental stock return" }
        }, tokenUrl: $"/Licenses/Details/{revokedLicenseId}");
        AssertRedirect(recycleResp, $"/Licenses/Details/{revokedLicenseId}");
        var afterRecycleHtml = WebUtility.HtmlDecode(await (await Http.GetAsync($"/Licenses/Details/{revokedLicenseId}")).Content.ReadAsStringAsync());
        Assert.Contains("cannot be returned to stock", afterRecycleHtml);

        // Admin cannot bind a Revoked license to a user
        var bindRevokedResp = await PostForm($"/Licenses/BindOwner/{revokedLicenseId}", new Dictionary<string, string>
        {
            { "targetUserIdentifier", customerEmail },
            { "ownerReason", "Should fail" }
        }, tokenUrl: $"/Licenses/Details/{revokedLicenseId}");
        AssertRedirect(bindRevokedResp, $"/Licenses/Details/{revokedLicenseId}");
        var afterBindRevokedHtml = WebUtility.HtmlDecode(await (await Http.GetAsync($"/Licenses/Details/{revokedLicenseId}")).Content.ReadAsStringAsync());
        Assert.Contains("Only an active issued license can be bound or transferred", afterBindRevokedHtml);

        // Admin CAN still unbind a Revoked license to clear it from a customer's account
        var unbindRevokedResp = await PostForm($"/Licenses/UnbindOwner/{revokedLicenseId}", new Dictionary<string, string>
        {
            { "ownerReason", "Clear dead license from customer view" }
        }, tokenUrl: $"/Licenses/Details/{revokedLicenseId}");
        AssertRedirect(unbindRevokedResp, $"/Licenses/Details/{revokedLicenseId}");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var lic = await db.LicenseCodes.SingleAsync(c => c.Id == revokedLicenseId);
            Assert.AreEqual(LicenseCodeStatus.Revoked, lic.Status);
            Assert.IsNull(lic.OwnerUserId);
        }
    }

    [TestMethod]
    public async Task ConcurrentActivationRequests_EnforceMaxActiveDevicesLimitStrictly()
    {
        string issuedCode;
        int licenseId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");
            var lic = await licenseService.IssueNextCodeAsync(
                LicenseIssueChannel.Website,
                admin.Id,
                recipientNote: "Concurrency race test",
                maxActiveDevices: 7,
                maxLifetimeDevices: 45,
                ipAddress: "127.0.0.1");
            issuedCode = lic.Code;
            licenseId = lic.Id;
        }

        // Fire 16 parallel activation requests with 16 unique hardware fingerprints against a 7-device license.
        const int totalRequests = 16;
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, totalRequests)
            .Select(i => Task.Run(async () =>
            {
                await startGate.Task;
                using var scope = Server!.Services.CreateScope();
                var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
                return await licenseService.ActivateAsync(
                    rawCode: issuedCode,
                    hardwareFingerprintHash: $"fp-race-concurrent-{i:D2}-{Guid.NewGuid():N}",
                    boardModelHash: $"bm-race-{i:D2}",
                    motherboardModel: $"TestBoard-{i:D2}",
                    hostname: $"race-host-{i:D2}",
                    ipAddress: "127.0.0.1");
            }))
            .ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        var succeeded = results.Where(r => r.Success).ToList();
        var limitRejected = results.Where(r => !r.Success && r.ErrorCode == LicenseErrorCodes.ActiveLimitReached).ToList();

        Assert.HasCount(7, succeeded, $"Expected exactly 7 concurrent activations to succeed, got {succeeded.Count}.");
        Assert.HasCount(totalRequests - 7, limitRejected, "All remaining concurrent activations must fail with ACTIVE_LIMIT_REACHED.");
        Assert.IsTrue(succeeded.All(r => r.Envelope != null), "Every successful activation must return a signed license envelope.");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var activeRows = await db.LicenseActivations.CountAsync(a => a.LicenseCodeId == licenseId && a.IsActive);
            var totalRows = await db.LicenseActivations.CountAsync(a => a.LicenseCodeId == licenseId);
            Assert.AreEqual(7, activeRows, "Database must record strictly 7 active device slots.");
            Assert.AreEqual(7, totalRows, "Database must not insert extra activation rows beyond the active limit.");
        }
    }

    [TestMethod]
    public async Task ConcurrentRedeemRequests_OnlyOneUserWinsOwnership_AndIssueClampsDeviceLimits()
    {
        string unboundCode;
        int licenseId;
        var contestantUserIds = new List<string>();

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

            // Verify IssueNextCodeAsync clamps unreasonable device limits and guarantees MaxLifetimeDevices >= MaxActiveDevices.
            var clampedLic = await licenseService.IssueNextCodeAsync(
                LicenseIssueChannel.Gift,
                admin.Id,
                recipientNote: "Limit clamp check",
                maxActiveDevices: 5000,
                maxLifetimeDevices: 3,
                ipAddress: "127.0.0.1");
            Assert.AreEqual(1000, clampedLic.MaxActiveDevices);
            Assert.AreEqual(1000, clampedLic.MaxLifetimeDevices);
            unboundCode = clampedLic.Code;
            licenseId = clampedLic.Id;

            for (var i = 0; i < 8; i++)
            {
                var email = $"redeem-race-{i}-{Guid.NewGuid():N}@aiursoft.test";
                var user = new User { UserName = email, Email = email, DisplayName = $"Racer {i}" };
                var create = await userManager.CreateAsync(user, "Test-Password-123!");
                Assert.IsTrue(create.Succeeded);
                contestantUserIds.Add(user.Id);
            }
        }

        // Fire 8 concurrent redemption attempts from 8 distinct users against the same unbound code.
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = contestantUserIds
            .Select(uid => Task.Run(async () =>
            {
                await startGate.Task;
                using var scope = Server!.Services.CreateScope();
                var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
                var res = await licenseService.RedeemCodeAsync(unboundCode, uid, "127.0.0.1");
                return (UserId: uid, Result: res);
            }))
            .ToArray();

        startGate.SetResult();
        var outcomes = await Task.WhenAll(tasks);

        var winners = outcomes.Where(o => o.Result.Success && o.Result.Status == LicenseRedeemStatus.Redeemed).ToList();
        var losers = outcomes.Where(o => !o.Result.Success && o.Result.Status == LicenseRedeemStatus.AlreadyBoundToAnotherAccount).ToList();

        Assert.HasCount(1, winners, "Exactly one user must win concurrent redemption of an unbound code.");
        Assert.HasCount(contestantUserIds.Count - 1, losers, "All other concurrent redeemers must get AlreadyBoundToAnotherAccount.");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var lic = await db.LicenseCodes.SingleAsync(c => c.Id == licenseId);
            Assert.AreEqual(winners[0].UserId, lic.OwnerUserId, "Persisted owner must match the sole winning redeemer.");

            var redeemLogs = await db.LicenseAuditLogs.CountAsync(
                l => l.LicenseCodeId == licenseId && l.Action == "Redeemed");
            Assert.AreEqual(1, redeemLogs, "Exactly one Redeemed audit entry must be written.");
        }
    }
}
