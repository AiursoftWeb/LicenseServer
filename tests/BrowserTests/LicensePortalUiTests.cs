using System.Text.RegularExpressions;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Playwright;
using Newtonsoft.Json;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.LicenseServer.Tests.BrowserTests;

[TestClass]
public class LicensePortalUiTests : BrowserTestBase
{
    [TestMethod]
    public async Task ConsumerAndAdminPortalUiWorksEndToEnd()
    {
        var captureDir = Environment.GetEnvironmentVariable("CAPTURE_UI_DIR");
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            Directory.CreateDirectory(captureDir);
        }

        await Server!.CopyAvatarFileAsync();

        // Seed pool, issue one license, activate 3 realistic devices, and bind to admin user
        int licenseId;
        string formattedCode;
        using (var scope = Server!.Services.CreateScope())
        {
            var poolService = scope.ServiceProvider.GetRequiredService<LicensePoolService>();
            await poolService.EnsurePoolInitializedAsync();

            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var cache = scope.ServiceProvider.GetRequiredService<IMemoryCache>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

            // Isolate from earlier tests in the shared InMemory database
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

            licenseId = issued.Id;
            formattedCode = LicenseCodeFormatter.FormatDisplay(issued.Code);

            var sampleDevices = new[]
            {
                ("fp-studio-01", "board-studio-01", "ASUSTeK COMPUTER INC. ProArt X870E-CREATOR WIFI", "proart-studio", "Studio Workstation"),
                ("fp-thinkpad-02", "board-thinkpad-02", "Lenovo ThinkPad X1 Carbon Gen 12", "thinkpad-x1", "Work ThinkPad"),
                ("fp-vm-03", "board-vm-03", "QEMU Standard PC (Q35 + ICH9, 2009)", "anduinos-sandbox", "Dev Sandbox VM")
            };

            foreach (var (fp, boardHash, board, host, nick) in sampleDevices)
            {
                var act = await licenseService.ActivateAsync(issued.Code, fp, boardHash, board, host, "127.0.0.1");
                Assert.IsTrue(act.Success);
                var row = await db.LicenseActivations.SingleAsync(a => a.LicenseCodeId == licenseId && a.HardwareFingerprintHash == fp);
                await licenseService.RenameDeviceAsync(licenseId, row.Id, nick, admin.Id, allowAnyOwner: true);
            }
        }

        var pageErrors = new List<string>();
        var consoleErrors = new List<string>();
        var failedRequests = new List<string>();
        var loadedPortalAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Page.PageError += (_, err) => pageErrors.Add(err);
        Page.Console += (_, msg) =>
        {
            if (msg.Type == "error")
            {
                var location = msg.Location;
                if (!location.Contains("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                {
                    consoleErrors.Add($"{msg.Text} ({location})");
                }
            }
        };
        Page.Response += (_, resp) =>
        {
            var path = new Uri(resp.Url).AbsolutePath;
            if (resp.Status is >= 200 and < 400 &&
                (path == "/styles/license-portal.css" || path == "/scripts/license-portal.js"))
            {
                loadedPortalAssets.Add(path);
            }

            if (resp.Status >= 400 && !path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
            {
                failedRequests.Add($"{resp.Status} {resp.Url}");
            }
        };

        await Page.SetViewportSizeAsync(1440, 900);

        // 1. Consumer Landing Page
        await GotoOkAsync("/");
        await Expect(Page.Locator("#main-slogan")).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync("Home desktop");
        await MaybeShotAsync(captureDir, "01-home-desktop.png");

        // Mobile overflow check on Landing
        await Page.SetViewportSizeAsync(390, 844);
        await AssertNoHorizontalOverflowAsync("Home mobile");
        await Page.SetViewportSizeAsync(1440, 900);

        // 2. Sign in as admin (who also owns the personal license)
        await SignInAsAdminAsync();

        // 3. Consumer Personal Dashboard
        await GotoOkAsync("/Dashboard/Index");
        await Expect(Page.Locator("h1.display-4")).ToBeVisibleAsync();
        await Expect(Page.GetByText("Studio Workstation")).ToBeVisibleAsync();
        await Expect(Page.GetByText("Work ThinkPad")).ToBeVisibleAsync();
        await Expect(Page.GetByText("Dev Sandbox VM")).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync("Dashboard desktop");
        await MaybeShotAsync(captureDir, "02-dashboard-light.png");

        // 4. My Devices & Licenses — 3-Tab Layout (My Licenses / All Devices / Order History) + Code Reveal
        await GotoOkAsync("/MyLicenses");
        await Expect(Page.Locator("[data-lp-tab-pane='licenses']")).ToBeVisibleAsync();
        await Expect(Page.Locator("[data-lp-tab-pane='devices']")).ToBeHiddenAsync();
        await Expect(Page.Locator("[data-lp-tab-pane='orders']")).ToBeHiddenAsync();
        var iconSvgs = await Page.Locator(".lp-device-icon svg").CountAsync();
        Assert.IsTrue(iconSvgs >= 3, $"Expected Lucide SVGs inside .lp-device-icon, found {iconSvgs}");
        await AssertNoHorizontalOverflowAsync("MyLicenses licenses tab desktop");
        await MaybeShotAsync(captureDir, "03-mylicenses-licenses-light.png");

        // Code reveal/mask toggle
        var codeDisplay = Page.Locator("[data-lp-code-display]").First;
        await Expect(codeDisplay).ToContainTextAsync("****-****-****-");
        await Page.Locator("[data-lp-toggle-code]").First.ClickAsync();
        await Expect(codeDisplay).ToHaveTextAsync(formattedCode);
        await Page.Locator("[data-lp-toggle-code]").First.ClickAsync();
        await Expect(codeDisplay).ToContainTextAsync("****-****-****-");

        // Switch to All Devices List Tab & verify explicit License ownership chip
        await Page.Locator("[data-lp-tab='devices']").ClickAsync();
        await Expect(Page.Locator("[data-lp-tab-pane='devices']")).ToBeVisibleAsync();
        await Expect(Page.Locator("[data-lp-tab-pane='licenses']")).ToBeHiddenAsync();
        await Expect(Page.Locator("[data-lp-tab-pane='devices'] .lp-license-chip").First).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync("MyLicenses devices tab desktop");
        await MaybeShotAsync(captureDir, "04-mylicenses-devices-light.png");

        // Switch to Order History Tab
        await Page.Locator("[data-lp-tab='orders']").ClickAsync();
        await Expect(Page.Locator("[data-lp-tab-pane='orders']")).ToBeVisibleAsync();
        await Expect(Page.Locator("[data-lp-tab-pane='devices']")).ToBeHiddenAsync();

        // Click back to All Devices and test clicking the License ownership chip to jump to My Licenses
        await Page.Locator("[data-lp-tab='devices']").ClickAsync();
        await Page.Locator("[data-lp-tab-pane='devices'] .lp-license-chip").First.ClickAsync();
        await Expect(Page.Locator("[data-lp-tab-pane='licenses']")).ToBeVisibleAsync();

        // Capture Dark Mode screenshot of MyLicenses and verify dark theme applied
        await SwitchThemeAsync(dark: true);
        await GotoOkAsync("/MyLicenses");
        await Expect(Page.Locator("[data-lp-tab-pane='licenses']")).ToBeVisibleAsync();
        var isDarkApplied = await Page.EvaluateAsync<bool>(@"() => {
            const htmlTheme = document.documentElement.getAttribute('data-bs-theme') || document.documentElement.getAttribute('data-theme');
            const bodyTheme = document.body.getAttribute('data-bs-theme') || document.body.getAttribute('data-theme');
            return htmlTheme === 'dark' || bodyTheme === 'dark';
        }");
        Assert.IsTrue(isDarkApplied, "Expected dark theme attribute to be applied after switching theme.");
        await MaybeShotAsync(captureDir, "05-mylicenses-licenses-dark.png");
        await SwitchThemeAsync(dark: false);

        // Mobile overflow check on MyLicenses
        await Page.SetViewportSizeAsync(390, 844);
        await GotoOkAsync("/MyLicenses");
        await AssertNoHorizontalOverflowAsync("MyLicenses mobile");
        await Page.SetViewportSizeAsync(1440, 900);

        // 5. Rename device via modal
        await GotoOkAsync("/MyLicenses");
        var studioCard = Page.Locator(".lp-device-card").Filter(new() { HasText = "Studio Workstation" });
        await studioCard.Locator("[data-lp-rename-device]").ClickAsync();
        await Expect(Page.Locator("#renameDeviceModal")).ToBeVisibleAsync();
        await Page.Locator("#renameNicknameInput").FillAsync("Main Studio PC");
        await Page.Locator("#renameDeviceModal button[type='submit']").ClickAsync();
        await Expect(Page.Locator("[data-lp-tab-pane='licenses']").GetByText("Main Studio PC")).ToBeVisibleAsync();

        // 6. Remove device via confirmation modal
        var vmCard = Page.Locator(".lp-device-card").Filter(new() { HasText = "Dev Sandbox VM" });
        await vmCard.Locator("[data-lp-remove-device]").ClickAsync();
        await Expect(Page.Locator("#removeDeviceModal")).ToBeVisibleAsync();
        await Page.Locator("#removeDeviceModal button[type='submit']").ClickAsync();
        await Expect(Page.GetByText("2 / 7")).ToBeVisibleAsync();

        // 7. Admin License Pool & Details & Verify
        await GotoOkAsync("/Licenses");
        await Expect(Page.GetByText(formattedCode)).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync("Admin Licenses pool desktop");
        await MaybeShotAsync(captureDir, "06-admin-pool-light.png");

        await GotoOkAsync($"/Licenses/Details/{licenseId}");
        await Expect(Page.GetByText("Main Studio PC")).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync("Admin License details desktop");
        await MaybeShotAsync(captureDir, "07-admin-details-light.png");

        await GotoOkAsync($"/Licenses/Verify?code={Uri.EscapeDataString(formattedCode)}");
        await Expect(Page.GetByText("Verify & Activate Playground")).ToBeVisibleAsync();
        await AssertNoHorizontalOverflowAsync("Admin Verify desktop");

        Assert.IsTrue(loadedPortalAssets.Contains("/styles/license-portal.css"), "license-portal.css did not load with HTTP 2xx.");
        Assert.IsTrue(loadedPortalAssets.Contains("/scripts/license-portal.js"), "license-portal.js did not load with HTTP 2xx.");
        Assert.AreEqual(0, pageErrors.Count, $"Uncaught page errors: {string.Join("; ", pageErrors)}");
        Assert.AreEqual(0, consoleErrors.Count, $"Console errors: {string.Join("; ", consoleErrors)}");
        Assert.AreEqual(0, failedRequests.Count, $"Failed network requests: {string.Join("; ", failedRequests)}");
    }

    private async Task GotoOkAsync(string path)
    {
        var response = await Page.GotoAsync(path, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        Assert.IsNotNull(response);
        Assert.IsTrue(response.Ok, $"{path}: HTTP {response.Status}");
    }

    private async Task SignInAsAdminAsync()
    {
        await GotoOkAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));
        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));
    }

    private async Task SwitchThemeAsync(bool dark)
    {
        var payload = JsonConvert.SerializeObject(new { Theme = dark ? "dark" : "light" });
        var result = await Page.EvaluateAsync<int>(@"async (body) => {
            const resp = await fetch('/api/switch-theme', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body
            });
            return resp.status;
        }", payload);
        Assert.IsTrue(result is >= 200 and < 300, $"Switch theme failed with HTTP {result}");
    }

    private async Task AssertNoHorizontalOverflowAsync(string label)
    {
        var overflow = await Page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        Assert.IsTrue(overflow <= 2, $"{label} has horizontal overflow of {overflow}px");
    }

    private async Task MaybeShotAsync(string? dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }

        await Page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(dir, fileName),
            FullPage = true
        });
    }
}
