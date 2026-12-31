using System.Text.RegularExpressions;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.LicenseServer.Tests.BrowserTests;

[TestClass]
public class MySupportCreateUiTests : BrowserTestBase
{
    protected override string[] ServerArguments =>
    [
        "AppSettings:AuthProvider=Local",
        "applicationName=Aiursoft.LicenseServer"
    ];

    [TestMethod]
    public async Task TechnicalSupportCreatePageShowsAccurateUploadCopyInEnglishAndChinese()
    {
        var captureDir = Environment.GetEnvironmentVariable("CAPTURE_UI_DIR");
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            Directory.CreateDirectory(captureDir);
        }

        await Server!.CopyAvatarFileAsync();

        using (var scope = Server!.Services.CreateScope())
        {
            var poolService = scope.ServiceProvider.GetRequiredService<LicensePoolService>();
            await poolService.EnsurePoolInitializedAsync();

            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var cache = scope.ServiceProvider.GetRequiredService<IMemoryCache>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

            var projectLogoSetting = await db.GlobalSettings.FirstOrDefaultAsync(s => s.Key == SettingsMap.ProjectLogo);
            if (projectLogoSetting != null)
            {
                db.GlobalSettings.Remove(projectLogoSetting);
                cache.Remove($"global-setting-{SettingsMap.ProjectLogo}");
            }

            admin.AvatarRelativePath = User.DefaultAvatarPath;
            var priorOwnedLicenses = await db.LicenseCodes.Where(l => l.OwnerUserId == admin.Id).ToListAsync();
            foreach (var prior in priorOwnedLicenses)
            {
                prior.OwnerUserId = null;
            }
            await db.SaveChangesAsync();

            var issued = await licenseService.IssueNextCodeAsync(
                channel: LicenseIssueChannel.Website,
                issuedByUserId: admin.Id,
                ownerUserId: admin.Id,
                recipientNote: "Anduin Personal",
                externalOrderId: "ORD-2026-8848",
                issueReason: "Personal Pro license",
                maxActiveDevices: 7,
                maxLifetimeDevices: 45,
                ipAddress: "127.0.0.1");

            var act = await licenseService.ActivateAsync(
                issued.Code,
                "fp-thinkpad-02",
                "board-thinkpad-02",
                "Lenovo ThinkPad X1 Carbon Gen 12",
                "thinkpad-x1",
                "127.0.0.1");
            Assert.IsTrue(act.Success);
        }

        var pageErrors = new List<string>();
        var consoleErrors = new List<string>();
        var failedRequests = new List<string>();

        Page.PageError += (_, err) => pageErrors.Add(err);
        Page.Console += (_, msg) =>
        {
            if (msg.Type == "error" && !msg.Location.Contains("/favicon.ico", StringComparison.OrdinalIgnoreCase))
            {
                consoleErrors.Add($"{msg.Text} ({msg.Location})");
            }
        };
        Page.Response += (_, resp) =>
        {
            var path = new Uri(resp.Url).AbsolutePath;
            if (resp.Status >= 400 && !path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
            {
                failedRequests.Add($"{resp.Status} {resp.Url}");
            }
        };

        await Page.SetViewportSizeAsync(1440, 900);

        // Sign in as admin with active Pro license
        var manageResp = await Page.GotoAsync("/Manage/Index", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        Assert.IsNotNull(manageResp);
        Assert.IsTrue(manageResp.Ok);
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));
        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));

        // 1. Verify en-US rendering
        var setEnResp = await Page.APIRequest.PostAsync("/Culture/Set", new()
        {
            DataString = "culture=en-US&returnUrl=%2FMySupport%2FCreate",
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" },
            MaxRedirects = 0
        });
        Assert.AreEqual(302, setEnResp.Status);
        var enResp = await Page.GotoAsync("/MySupport/Create", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        Assert.IsNotNull(enResp);
        Assert.IsTrue(enResp.Ok);
        await Expect(Page.GetByText("Private upload over HTTPS with time-limited access links (up to 25 MB). Supports screenshots, log files, PDFs, and ZIP/TAR archives.")).ToBeVisibleAsync();
        await Expect(Page.GetByText("Encrypted private upload")).ToHaveCountAsync(0);
        var enOverflow = await Page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        Assert.IsTrue(enOverflow <= 2, $"MySupport/Create en-US horizontal overflow: {enOverflow}px");
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(captureDir, "after-en-US.png"),
                FullPage = true
            });
            await Page.Locator("form .mb-4").Last.ScreenshotAsync(new LocatorScreenshotOptions
            {
                Path = Path.Combine(captureDir, "after-en-US-attachment.png")
            });
        }

        // 2. Verify zh-CN rendering
        var setZhResp = await Page.APIRequest.PostAsync("/Culture/Set", new()
        {
            DataString = "culture=zh-CN&returnUrl=%2FMySupport%2FCreate",
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" },
            MaxRedirects = 0
        });
        Assert.AreEqual(302, setZhResp.Status);
        var zhResp = await Page.GotoAsync("/MySupport/Create", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        Assert.IsNotNull(zhResp);
        Assert.IsTrue(zhResp.Ok);
        await Expect(Page.GetByText("通过 HTTPS 私有上传并使用限时访问链接（最大 25 MB）。支持截图、日志文件、PDF 及 ZIP/TAR 压缩包。")).ToBeVisibleAsync();
        await Expect(Page.GetByText("加密私有上传")).ToHaveCountAsync(0);
        var zhOverflow = await Page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        Assert.IsTrue(zhOverflow <= 2, $"MySupport/Create zh-CN horizontal overflow: {zhOverflow}px");
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(captureDir, "after-zh-CN.png"),
                FullPage = true
            });
            await Page.Locator("form .mb-4").Last.ScreenshotAsync(new LocatorScreenshotOptions
            {
                Path = Path.Combine(captureDir, "after-zh-CN-attachment.png")
            });
        }

        Assert.AreEqual(0, pageErrors.Count, $"Uncaught page errors: {string.Join("; ", pageErrors)}");
        Assert.AreEqual(0, consoleErrors.Count, $"Console errors: {string.Join("; ", consoleErrors)}");
        Assert.AreEqual(0, failedRequests.Count, $"Failed network requests: {string.Join("; ", failedRequests)}");
    }
}
