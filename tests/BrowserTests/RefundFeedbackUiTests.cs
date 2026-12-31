using System.Text.RegularExpressions;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Commerce;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.LicenseServer.Tests.BrowserTests;

[TestClass]
public class RefundFeedbackUiTests : BrowserTestBase
{
    protected override string[] ServerArguments =>
    [
        "AppSettings:AuthProvider=Local",
        "applicationName=Aiursoft.LicenseServer"
    ];

    [TestMethod]
    public async Task RefundFeedbackPagesShowHonestCopyWithoutExaggeratedAnonymityClaims()
    {
        var captureDir = Environment.GetEnvironmentVariable("CAPTURE_UI_DIR");
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            Directory.CreateDirectory(captureDir);
        }

        await Server!.CopyAvatarFileAsync();

        const string tokenEn = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        const string tokenZh = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var now = DateTime.UtcNow;
            db.CommerceOrders.AddRange(
                new CommerceOrder
                {
                    Environment = CommerceEnvironment.Live,
                    Channel = LicenseIssueChannel.Paddle,
                    ProviderTransactionId = $"txn_055_after_en_{Guid.NewGuid():N}",
                    CustomerEmail = "after-en@example.com",
                    CustomerLocale = "en-US",
                    Status = CommerceOrderStatus.Refunded,
                    TotalMinor = 2900,
                    RefundedMinor = 2900,
                    RefundedAtUtc = now,
                    RefundFeedbackTokenHash = RefundFeedbackService.ComputeTokenHash(tokenEn),
                    RefundFeedbackTokenExpiresAtUtc = now.AddDays(30)
                },
                new CommerceOrder
                {
                    Environment = CommerceEnvironment.Live,
                    Channel = LicenseIssueChannel.Paddle,
                    ProviderTransactionId = $"txn_055_after_zh_{Guid.NewGuid():N}",
                    CustomerEmail = "after-zh@example.com",
                    CustomerLocale = "zh-CN",
                    Status = CommerceOrderStatus.Refunded,
                    TotalMinor = 2900,
                    RefundedMinor = 2900,
                    RefundedAtUtc = now,
                    RefundFeedbackTokenHash = RefundFeedbackService.ComputeTokenHash(tokenZh),
                    RefundFeedbackTokenExpiresAtUtc = now.AddDays(30)
                });
            db.RefundFeedbacks.Add(new RefundFeedback
            {
                SubmittedAtUtc = now,
                Locale = "en-US",
                ReasonTags = "account_or_portal",
                Comment = "Sample feedback entry for admin page preview."
            });
            await db.SaveChangesAsync();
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

        // 1. Public form en-US AFTER
        var setEnResp = await Page.APIRequest.PostAsync("/Culture/Set", new()
        {
            DataString = $"culture=en-US&returnUrl=%2FRefundFeedback%2F{tokenEn}",
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" },
            MaxRedirects = 0
        });
        Assert.AreEqual(302, setEnResp.Status);
        var enResp = await Page.GotoAsync($"/RefundFeedback/{tokenEn}", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        Assert.IsNotNull(enResp);
        Assert.IsTrue(enResp.Ok);
        await Expect(Page.GetByText("Optional Feedback · No Sign-In Required")).ToBeVisibleAsync();
        await Expect(Page.GetByText("No sign-in is required, and we will only reply if you leave a contact email below.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Submit Feedback" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("100% Anonymous")).ToHaveCountAsync(0);
        await Expect(Page.GetByText("never linked")).ToHaveCountAsync(0);
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(captureDir, "after-form-en-US.png"),
                FullPage = true
            });
        }

        // 2. Public form zh-CN AFTER
        var setZhResp = await Page.APIRequest.PostAsync("/Culture/Set", new()
        {
            DataString = $"culture=zh-CN&returnUrl=%2FRefundFeedback%2F{tokenZh}",
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" },
            MaxRedirects = 0
        });
        Assert.AreEqual(302, setZhResp.Status);
        var zhResp = await Page.GotoAsync($"/RefundFeedback/{tokenZh}", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        Assert.IsNotNull(zhResp);
        Assert.IsTrue(zhResp.Ok);
        await Expect(Page.GetByText("自愿反馈 · 无需登录")).ToBeVisibleAsync();
        await Expect(Page.GetByText("无需登录，只有当您在下方留下联系邮箱时我们才会回复您。")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "提交反馈" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("100% 匿名")).ToHaveCountAsync(0);
        await Expect(Page.GetByText("绝不会关联")).ToHaveCountAsync(0);
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(captureDir, "after-form-zh-CN.png"),
                FullPage = true
            });
        }

        // 3. Submit zh-CN form WITH contact email -> thank-you page must NOT call it "匿名反馈"
        await Page.Locator("#reason-account_or_portal").CheckAsync();
        await Page.Locator("#rf-contact-email").FillAsync("buyer@example.com");
        await Page.Locator("button[type=submit]").ClickAsync();
        await Expect(Page.GetByText("感谢您坦诚的反馈")).ToBeVisibleAsync();
        await Expect(Page.GetByText("您的反馈已直接送达 AnduinOS 工程团队。")).ToBeVisibleAsync();
        await Expect(Page.GetByText("您的匿名反馈")).ToHaveCountAsync(0);
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(captureDir, "after-thanks-zh-CN.png"),
                FullPage = true
            });
        }

        // 4. Admin /CommerceAdmin/RefundFeedback en-US AFTER
        await Page.GotoAsync("/Manage/Index", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));
        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));

        var setAdminResp = await Page.APIRequest.PostAsync("/Culture/Set", new()
        {
            DataString = "culture=en-US&returnUrl=%2FCommerceAdmin%2FRefundFeedback",
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" },
            MaxRedirects = 0
        });
        Assert.AreEqual(302, setAdminResp.Status);
        var adminResp = await Page.GotoAsync("/CommerceAdmin/RefundFeedback", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        Assert.IsNotNull(adminResp);
        Assert.IsTrue(adminResp.Ok);
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Refund Feedback", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Post-refund feedback submitted by customers after a full Live refund.")).ToBeVisibleAsync();
        await Expect(Page.GetByText("Physically anonymous")).ToHaveCountAsync(0);
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(captureDir, "after-admin-en-US.png"),
                FullPage = true
            });
        }

        Assert.AreEqual(0, pageErrors.Count, $"Uncaught page errors: {string.Join("; ", pageErrors)}");
        Assert.AreEqual(0, consoleErrors.Count, $"Console errors: {string.Join("; ", consoleErrors)}");
        Assert.AreEqual(0, failedRequests.Count, $"Failed network requests: {string.Join("; ", failedRequests)}");
    }
}
