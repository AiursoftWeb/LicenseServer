using System.Globalization;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class BenefitsControllerTests : TestBase
{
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
            db.LicenseActivations.RemoveRange(await db.LicenseActivations.ToListAsync());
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

            db.LicenseAuditLogs.RemoveRange(await db.LicenseAuditLogs.ToListAsync());
            await db.SaveChangesAsync();
        }

        await base.CleanServer();
    }

    [TestMethod]
    public async Task GetBenefitsAnonymousShowsGuestGuideAndAllSixPerks()
    {
        var response = await Http.GetAsync("/Benefits");
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync();

        // Guest preview experience (NOT active member experience)
        Assert.Contains("lp-benefits-hero-guest", html);
        Assert.Contains("Everything Included with AnduinOS 2 Pro", html);
        Assert.Contains("Included with Pro", html);
        Assert.DoesNotContain("lp-benefits-hero-pro", html);
        Assert.DoesNotContain("AnduinOS 2 Pro · Active Member", html);
        Assert.DoesNotContain("lp-benefit-card-unlocked", html);

        // All 6 real benefits & verified links
        Assert.Contains("https://www.anduinos.com/pro/offline-update-package", html);
        Assert.Contains("Offline Update Packages", html);
        Assert.Contains("pro-benefit-offline-updater.webp", html);
        Assert.Contains("Exclusive Pro Wallpapers", html);
        Assert.Contains("anduinos-wallpapers-pro", html);
        Assert.Contains("pro-wallpaper-nz-wakatipu.webp", html);
        Assert.Contains("pro-wallpaper-nz-pukaki.webp", html);
        Assert.Contains("pro-wallpaper-nz-milford.webp", html);
        Assert.Contains("1-Year Official Team Support", html);
        Assert.Contains("pro-benefit-support.webp", html);
        Assert.Contains("Full-Disk Encryption & Recovery", html);
        Assert.Contains("pro-benefit-encryption.webp", html);
        Assert.Contains("pro-benefit-recovery.webp", html);
        Assert.Contains("https://docs.anduinos.com/Applications/System/Rescue-Center/Rescue-Center.html", html);
        Assert.Contains("https://docs.anduinos.com/AnduinOS-Pro.html", html);
        Assert.Contains("Up to 7 Active Computers", html);
        Assert.Contains("pro-benefit-devices.webp", html);
        Assert.Contains("Certificate of Authenticity & Case Sticker", html);
        Assert.Contains("pro-benefit-certificate.webp", html);
        Assert.Contains("70×21mm", html);

        // Consumer page stays free of cryptographic/backend jargon
        Assert.DoesNotContain("Ed25519", html);
        Assert.DoesNotContain("BouncyCastle", html);
        Assert.DoesNotContain("SHA-256", html);
    }

    [TestMethod]
    public async Task GetBenefitsSignedInWithoutProLicenseShowsNonProRedeemView()
    {
        await RegisterAndLoginAsync();

        var response = await Http.GetAsync("/Benefits");
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("lp-benefits-hero-guest", html);
        Assert.Contains("benefitsRedeemCodeModal", html);
        Assert.Contains("Link Code to Print", html);
        Assert.DoesNotContain("lp-benefits-hero-pro", html);
        Assert.DoesNotContain("lp-benefit-card-unlocked", html);
    }

    [TestMethod]
    public async Task GetBenefitsSignedInWithActiveProLicenseShowsDistinctMemberExperience()
    {
        var (email, _) = await RegisterAndLoginAsync();

        int licenseId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var user = await db.Users.FirstAsync(u => u.Email == email);

            var issued = await licenseService.IssueNextCodeAsync(
                channel: LicenseIssueChannel.Website,
                issuedByUserId: user.Id,
                ownerUserId: user.Id,
                recipientNote: "Pro Benefits Member Test",
                externalOrderId: "ORD-BEN-001",
                issueReason: "Integration test Pro member",
                maxActiveDevices: 7,
                maxLifetimeDevices: 45,
                ipAddress: "127.0.0.1");
            licenseId = issued.Id;

            var act = await licenseService.ActivateAsync(
                issued.Code,
                "fp-benefits-member-01",
                "board-benefits-01",
                "Lenovo ThinkPad X1 Carbon",
                "pro-member-laptop",
                "127.0.0.1");
            Assert.IsTrue(act.Success);
        }

        // 1. /Benefits displays personalized Active Member hero & unlocked benefit cards
        var benefitsResponse = await Http.GetAsync("/Benefits");
        benefitsResponse.EnsureSuccessStatusCode();
        var html = await benefitsResponse.Content.ReadAsStringAsync();

        Assert.Contains("lp-benefits-hero-pro", html);
        Assert.Contains("Your AnduinOS 2 Pro Benefits", html);
        Assert.Contains("lp-benefit-card-unlocked", html);
        Assert.Contains("Unlocked", html);
        Assert.Contains($"/MyLicenses/Certificate/{licenseId}", html);
        Assert.Contains("Print My Certificate", html);
        Assert.Contains("https://www.anduinos.com/pro/offline-update-package", html);
        Assert.DoesNotContain("lp-benefits-hero-guest", html);
        Assert.DoesNotContain("benefitsRedeemCodeModal", html);

        // 2. /Dashboard also surfaces the unlocked Pro Benefits callout banner
        var dashboardResponse = await Http.GetAsync("/Dashboard");
        dashboardResponse.EnsureSuccessStatusCode();
        var dashboardHtml = await dashboardResponse.Content.ReadAsStringAsync();

        Assert.Contains("lp-benefits-callout-pro", dashboardHtml);
        Assert.Contains("Your Pro Benefits Are Unlocked", dashboardHtml);
        Assert.Contains("/Benefits", dashboardHtml);
    }

    [TestMethod]
    public async Task GetBenefitsSignedInWithOnlyRefundedLicenseDoesNotShowActiveMemberView()
    {
        var (email, _) = await RegisterAndLoginAsync();

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var user = await db.Users.FirstAsync(u => u.Email == email);

            var issued = await licenseService.IssueNextCodeAsync(
                channel: LicenseIssueChannel.Paddle,
                issuedByUserId: user.Id,
                ownerUserId: user.Id,
                recipientNote: "Refunded Member Test",
                externalOrderId: "ORD-BEN-REFUND",
                issueReason: "Integration test refunded license",
                maxActiveDevices: 7,
                maxLifetimeDevices: 45,
                ipAddress: "127.0.0.1");

            var tracked = await db.LicenseCodes.FirstAsync(c => c.Id == issued.Id);
            tracked.Status = LicenseCodeStatus.Refunded;
            await db.SaveChangesAsync();
        }

        var response = await Http.GetAsync("/Benefits");
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();

        Assert.Contains("lp-benefits-hero-guest", html);
        Assert.DoesNotContain("lp-benefits-hero-pro", html);
        Assert.DoesNotContain("lp-benefit-card-unlocked", html);
    }

    [TestMethod]
    public async Task MyLicensesAndDashboardShowReadySupportAndBenefitsLinksBeforeFirstActivation()
    {
        var (email, _) = await RegisterAndLoginAsync();

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var user = await db.Users.FirstAsync(u => u.Email == email);

            var issued = await licenseService.IssueNextCodeAsync(
                channel: LicenseIssueChannel.Gift,
                issuedByUserId: user.Id,
                ownerUserId: user.Id,
                recipientNote: "Unactivated Pro Buyer Test",
                externalOrderId: "ORD-UNACT-001",
                issueReason: "Integration test unactivated Pro buyer",
                maxActiveDevices: 7,
                maxLifetimeDevices: 45,
                ipAddress: "127.0.0.1");

            // Simulate a bound Pro license whose support clock has not started yet
            var tracked = await db.LicenseCodes.FirstAsync(c => c.Id == issued.Id);
            tracked.SupportStartAtUtc = null;
            tracked.SupportExpiresAtUtc = null;
            await db.SaveChangesAsync();
        }

        // /MyLicenses shows "Pending Activation" (not scary gray "Not Active"), Pro Benefits pill, and ISO download link
        var myLicensesResp = await Http.GetAsync("/MyLicenses");
        myLicensesResp.EnsureSuccessStatusCode();
        var myLicensesHtml = await myLicensesResp.Content.ReadAsStringAsync();
        Assert.Contains("Pending Activation", myLicensesHtml);
        Assert.Contains("Starts upon binding or first activation.", myLicensesHtml);
        Assert.Contains("href=\"/Benefits\"", myLicensesHtml);
        Assert.Contains("Download AnduinOS 2 ISO", myLicensesHtml);
        Assert.Contains("Same ISO as free AnduinOS 2", myLicensesHtml);
        Assert.DoesNotContain(">Not Active<", myLicensesHtml);

        // /Dashboard also shows "Pending Activation" instead of "Not Active"
        var dashResp = await Http.GetAsync("/Dashboard");
        dashResp.EnsureSuccessStatusCode();
        var dashHtml = await dashResp.Content.ReadAsStringAsync();
        Assert.Contains("Pending Activation", dashHtml);
        Assert.Contains("Starts upon binding or first activation.", dashHtml);
        Assert.DoesNotContain(">Not Active<", dashHtml);

        // /Benefits shows the same-ISO quick-start strip when 0 devices activated
        var benefitsResp = await Http.GetAsync("/Benefits");
        benefitsResp.EnsureSuccessStatusCode();
        var benefitsHtml = await benefitsResp.Content.ReadAsStringAsync();
        Assert.Contains("Download AnduinOS 2 ISO", benefitsHtml);
        Assert.Contains("Same ISO as free AnduinOS 2", benefitsHtml);
    }

    [TestMethod]
    public async Task BuyPageAndDashboardExposeBenefitsLink()
    {
        var buyResponse = await Http.GetAsync("/Buy");
        buyResponse.EnsureSuccessStatusCode();
        var buyHtml = await buyResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("paddleClearLocalHintBtn", buyHtml);
        Assert.DoesNotContain("paddleDeliveryResult", buyHtml);

        var benefitsResponse = await Http.GetAsync("/Benefits");
        benefitsResponse.EnsureSuccessStatusCode();
        var benefitsHtml = await benefitsResponse.Content.ReadAsStringAsync();
        Assert.Contains("Download AnduinOS 2 ISO", benefitsHtml);
        Assert.Contains("Your AnduinOS 2 Pro Activation Code is Ready", benefitsHtml);

        var dashResponse = await Http.GetAsync("/Dashboard");
        dashResponse.EnsureSuccessStatusCode();
        var dashHtml = await dashResponse.Content.ReadAsStringAsync();
        Assert.Contains("Explore Pro Benefits", dashHtml);
        Assert.Contains("href=\"/Benefits\"", dashHtml);
    }

    [TestMethod]
    public void BenefitsChineseLocalizationsResolveFromCompiledResources()
    {
        using var scope = Server!.Services.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IStringLocalizerFactory>();
        var localizer = factory.Create("Views.Benefits.Index", typeof(Startup).Assembly.GetName().Name!);

        var prevCulture = CultureInfo.CurrentCulture;
        var prevUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("zh-CN");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            Assert.AreEqual("您的 AnduinOS 2 Pro 专业版权益", localizer["Your AnduinOS 2 Pro Benefits"].Value);
            Assert.AreEqual("每周离线更新包", localizer["Offline Update Packages"].Value);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("zh-TW");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-TW");
            Assert.AreEqual("您的 AnduinOS 2 Pro 專業版權益", localizer["Your AnduinOS 2 Pro Benefits"].Value);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("zh-HK");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-HK");
            Assert.AreEqual("您的 AnduinOS 2 Pro 專業版權益", localizer["Your AnduinOS 2 Pro Benefits"].Value);
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
            CultureInfo.CurrentUICulture = prevUiCulture;
        }
    }
}
